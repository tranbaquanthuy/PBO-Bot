using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace PBOProtocol
{
    /// <summary>
    /// Raw TCP connection to the PBO game server.
    ///
    /// Wire format (Netty LengthFieldBasedFrameDecoder):
    ///   [4-byte big-endian int = body length] [body bytes]
    ///
    /// The body always starts with the 2-byte version prefix 0x00 0x01
    /// followed by the raw protobuf bytes.
    ///
    /// Plain TCP only — no TLS and no HTTP/WebSocket upgrade.
    /// </summary>
    public class GameConnection
    {
        // ── Server ────────────────────────────────────────────────────────────
        private const string DefaultHost = "gameserver-pbo.com";
        private const int    DefaultPort = 8000;

        private readonly string _host;
        private readonly int    _port;
        private readonly PboSocks5Settings _socks5;

        // ── Runtime ───────────────────────────────────────────────────────────
        private TcpClient     _tcp;
        private NetworkStream _stream;
        private Thread        _readThread;
        private readonly object _sendLock = new object();

        // ── Public ────────────────────────────────────────────────────────────
        public bool IsConnected { get; protected set; }

        // ── Events ────────────────────────────────────────────────────────────
        /// <summary>Fired when the TCP connection is established.</summary>
        public event Action Connected;

        /// <summary>Fired when the connection is lost or fails. Arg is null on clean close.</summary>
        public event Action<Exception> Disconnected;

        /// <summary>
        /// Fired for each complete incoming packet body
        /// (the 4-byte length header is stripped; the body still contains the 0x00 0x01 prefix).
        /// </summary>
        public event Action<byte[]> PacketReceived;

        /// <summary>
        /// Fired after a successful write, with the same body shape as <see cref="PacketReceived"/>
        /// (0x00 0x01 prefix + protobuf). Does not include the 4-byte length prefix.
        /// </summary>
        public event Action<byte[]> PacketSent;

        // ── Constructor ───────────────────────────────────────────────────────
        public GameConnection(string host = DefaultHost, int port = DefaultPort, PboSocks5Settings socks5 = null)
        {
            _host   = string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim();
            _port   = port > 0 && port <= 65535 ? port : DefaultPort;
            _socks5 = socks5;
        }

        // ── Connect ───────────────────────────────────────────────────────────
        public virtual void Connect()
        {
            try
            {
                if (_socks5 != null
                    && !string.IsNullOrWhiteSpace(_socks5.Host)
                    && _socks5.Port > 0
                    && _socks5.Port <= 65535)
                {
                    // Prefer IPv4 when DNS returns both A and AAAA — broken IPv6 routes otherwise block the SOCKS hop.
                    _tcp = OpenTcpPreferIpv4First(_socks5.Host.Trim(), _socks5.Port);
                    _stream = _tcp.GetStream();
                    PboSocks5Handshake.TunnelToTarget(_stream, _host, _port, _socks5.Username, _socks5.Password);
                }
                else
                {
                    _tcp = OpenTcpPreferIpv4First(_host, _port);
                    _stream = _tcp.GetStream();
                }

                // Helps with long idle sessions: some routers/NATs drop silent TCP; server still expects app-level ping (see Client_Upd_Req 67).
                try
                {
                    var s = _tcp.Client;
                    s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    // Windows: first probe after 30s idle, then every 10s — helps NATs; server still needs app traffic (67→68, movement).
                    TryConfigureTcpKeepAliveProbes(s);
                }
                catch
                {
                    // optional; connection still works without OS keepalive
                }
                IsConnected = true;

                _readThread = new Thread(ReadLoop) { IsBackground = true, Name = "pbo-read" };
                _readThread.Start();

                RaiseConnected();
            }
            catch (Exception ex)
            {
                IsConnected = false;
                try { _stream?.Dispose(); } catch { /* ignore */ }
                try { _tcp?.Close(); } catch { /* ignore */ }
                _stream = null;
                _tcp = null;
                Disconnected?.Invoke(ex);
            }
        }

        /// <summary>Invokes <see cref="Connected"/> (subclasses e.g. <see cref="OfflineGameConnection"/> avoid event invoke rules).</summary>
        protected void RaiseConnected() => Connected?.Invoke();

        /// <summary>Invokes <see cref="PacketSent"/> with a body shaped like TCP receive (prefix + proto).</summary>
        protected void RaisePacketSent(byte[] body) => PacketSent?.Invoke(body);

        /// <summary>Invokes <see cref="PacketReceived"/>.</summary>
        protected void RaisePacketReceived(byte[] body) => PacketReceived?.Invoke(body);

        // ── Send ──────────────────────────────────────────────────────────────
        /// <summary>
        /// Sends a pre-built wire packet (already includes 4-byte length prefix + 0x00 0x01 + proto).
        /// Use ProtoBuilder to construct packets.
        /// </summary>
        public virtual void Send(byte[] wirePacket)
        {
            if (!IsConnected || _stream == null) return;
            lock (_sendLock)
            {
                try
                {
                    _stream.Write(wirePacket, 0, wirePacket.Length);
                    _stream.Flush();
                    if (wirePacket.Length > 4)
                    {
                        int bl = wirePacket.Length - 4;
                        var body = new byte[bl];
                        Buffer.BlockCopy(wirePacket, 4, body, 0, bl);
                        RaisePacketSent(body);
                    }
                }
                catch (Exception ex)
                {
                    HandleDisconnect(ex);
                }
            }
        }

        // ── Close ─────────────────────────────────────────────────────────────
        public virtual void Close()
        {
            IsConnected = false;
            try { _tcp?.Close(); } catch { /* ignore */ }
        }

        // ── Read loop (background thread) ─────────────────────────────────────
        private void ReadLoop()
        {
            try
            {
                while (IsConnected)
                {
                    // Read the 4-byte big-endian length header
                    byte[] lenBuf = ReadExact(4);
                    if (lenBuf == null) break;

                    int msgLen = ((lenBuf[0] & 0xFF) << 24)
                               | ((lenBuf[1] & 0xFF) << 16)
                               | ((lenBuf[2] & 0xFF) <<  8)
                               |  (lenBuf[3] & 0xFF);

                    if (msgLen <= 0 || msgLen > 1_000_000)
                    {
                        Console.Error.WriteLine($"[PBO] Invalid frame length: {msgLen}");
                        break;
                    }

                    // Read the body (wire version prefix 0x00 0x01 or 0x00 0x02 + protobuf bytes)
                    byte[] body = ReadExact(msgLen);
                    if (body == null) break;

                    RaisePacketReceived(body);
                }
            }
            catch (Exception ex)
            {
                HandleDisconnect(ex);
                return;
            }

            HandleDisconnect(null);
        }

        private void HandleDisconnect(Exception ex)
        {
            if (!IsConnected) return;
            IsConnected = false;
            Disconnected?.Invoke(ex);
        }

        /// <summary>Windows <c>SIO_KEEPALIVE_VALS</c>: reduce silent TCP drop on long quiet sessions.</summary>
        private static void TryConfigureTcpKeepAliveProbes(Socket socket)
        {
            if (socket == null) return;
            try
            {
                unchecked
                {
                    const int SIO_KEEPALIVE_VALS = (int)0x98000004;
                    byte[] inBuf = new byte[12];
                    BitConverter.GetBytes(1u).CopyTo(inBuf, 0);
                    BitConverter.GetBytes(30_000u).CopyTo(inBuf, 4);
                    BitConverter.GetBytes(10_000u).CopyTo(inBuf, 8);
                    socket.IOControl(SIO_KEEPALIVE_VALS, inBuf, null);
                }
            }
            catch
            {
                // non-Windows or permission — default keepalive only
            }
        }

        private byte[] ReadExact(int count)
        {
            var buf  = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n;
                try
                {
                    n = _stream.Read(buf, read, count - read);
                }
                catch
                {
                    return null;
                }
                if (n == 0) return null;
                read += n;
            }
            return buf;
        }

        /// <summary>
        /// <see cref="TcpClient.Connect(string,int)"/> can prefer IPv6 when DNS returns AAAA first; unreachable IPv6 then blocks login.
        /// Try all resolved addresses with IPv4 first.
        /// </summary>
        private static TcpClient OpenTcpPreferIpv4First(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("host required", nameof(host));
            if (port <= 0 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));

            string h = host.Trim();
            if (IPAddress.TryParse(h, out IPAddress literal))
            {
                var single = new TcpClient(literal.AddressFamily);
                single.Connect(literal, port);
                return single;
            }

            IPAddress[] addrs = Dns.GetHostAddresses(h);
            var ordered = new List<IPAddress>(addrs.Length);
            for (int i = 0; i < addrs.Length; i++)
            {
                if (addrs[i].AddressFamily == AddressFamily.InterNetwork)
                    ordered.Add(addrs[i]);
            }
            for (int i = 0; i < addrs.Length; i++)
            {
                if (addrs[i].AddressFamily == AddressFamily.InterNetworkV6)
                    ordered.Add(addrs[i]);
            }
            if (ordered.Count == 0)
                throw new IOException("No IP addresses resolved for '" + h + "'");

            Exception last = null;
            for (int i = 0; i < ordered.Count; i++)
            {
                TcpClient attempt = null;
                try
                {
                    attempt = new TcpClient(ordered[i].AddressFamily);
                    attempt.Connect(ordered[i], port);
                    return attempt;
                }
                catch (Exception ex)
                {
                    last = ex;
                    try { attempt?.Close(); } catch { /* ignore */ }
                }
            }

            throw new IOException("TCP connect failed for '" + h + ":" + port + "'", last);
        }
    }
}
