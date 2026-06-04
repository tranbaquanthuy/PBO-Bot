using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PBOProtocol
{
    /// <summary>Minimal synchronous SOCKS5 client (CONNECT with IPv4 / IPv6 / domain ATYP). No UDP associate.</summary>
    internal static class PboSocks5Handshake
    {
        /// <summary>After <paramref name="stream"/> is connected to the SOCKS proxy, complete handshake and CONNECT to <paramref name="targetHost"/>:<paramref name="targetPort"/>.</summary>
        public static void TunnelToTarget(NetworkStream stream, string targetHost, int targetPort, string username, string password)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (string.IsNullOrWhiteSpace(targetHost)) throw new ArgumentException("target host required", nameof(targetHost));
            if (targetPort <= 0 || targetPort > 65535) throw new ArgumentOutOfRangeException(nameof(targetPort));

            bool wantAuth = !string.IsNullOrEmpty(username);
            if (wantAuth)
            {
                byte[] greet = { 0x05, 0x02, 0x00, 0x02 };
                WriteAll(stream, greet);
            }
            else
            {
                byte[] greet = { 0x05, 0x01, 0x00 };
                WriteAll(stream, greet);
            }

            byte[] meth = ReadExact(stream, 2);
            if (meth[0] != 0x05)
                throw new IOException("SOCKS5: bad version in method selection");
            if (meth[1] == 0xFF)
                throw new IOException("SOCKS5: no acceptable auth methods (0xFF)");
            if (meth[1] == 0x02)
            {
                if (string.IsNullOrEmpty(username))
                    throw new IOException("SOCKS5: proxy requires username/password");
                SendUserPassAuth(stream, username, password);
            }
            else if (meth[1] != 0x00)
                throw new IOException("SOCKS5: unsupported auth method " + meth[1]);

            // CONNECT: use domain name (ATYP 0x03) for hostnames so the proxy resolves DNS and IPv6-only targets work.
            SendSocks5ConnectRequest(stream, targetHost.Trim(), targetPort);

            byte[] head = ReadExact(stream, 4);
            if (head[0] != 0x05)
                throw new IOException("SOCKS5: bad version in reply");
            if (head[1] != 0x00)
                throw new IOException("SOCKS5: CONNECT failed, rep=" + head[1]);
            int atyp = head[3];
            int skip;
            if (atyp == 0x01) skip = 4 + 2;
            else if (atyp == 0x03)
            {
                byte[] nbuf = ReadExact(stream, 1);
                skip = (nbuf[0] & 0xFF) + 2;
            }
            else if (atyp == 0x04)
                skip = 16 + 2;
            else
                throw new IOException("SOCKS5: unknown ATYP " + atyp);
            if (skip > 0)
                ReadExact(stream, skip);
        }

        private static void SendSocks5ConnectRequest(NetworkStream stream, string targetHost, int targetPort)
        {
            byte[] req;
            if (IPAddress.TryParse(targetHost, out IPAddress ip))
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    byte[] addr = ip.GetAddressBytes();
                    if (addr.Length != 4)
                        throw new IOException("SOCKS5: invalid IPv4 address bytes");
                    req = new byte[10];
                    req[0] = 0x05;
                    req[1] = 0x01;
                    req[2] = 0x00;
                    req[3] = 0x01;
                    Buffer.BlockCopy(addr, 0, req, 4, 4);
                    req[8] = (byte)(targetPort >> 8);
                    req[9] = (byte)(targetPort & 0xFF);
                }
                else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    byte[] addr = ip.GetAddressBytes();
                    if (addr.Length != 16)
                        throw new IOException("SOCKS5: invalid IPv6 address bytes");
                    req = new byte[22];
                    req[0] = 0x05;
                    req[1] = 0x01;
                    req[2] = 0x00;
                    req[3] = 0x04;
                    Buffer.BlockCopy(addr, 0, req, 4, 16);
                    req[20] = (byte)(targetPort >> 8);
                    req[21] = (byte)(targetPort & 0xFF);
                }
                else
                    throw new IOException("SOCKS5: unsupported address family for target");
            }
            else
            {
                byte[] fqdn = Encoding.UTF8.GetBytes(targetHost);
                if (fqdn.Length == 0 || fqdn.Length > 255)
                    throw new IOException("SOCKS5: target host must be 1–255 UTF-8 bytes for domain CONNECT");
                req = new byte[7 + fqdn.Length];
                req[0] = 0x05;
                req[1] = 0x01;
                req[2] = 0x00;
                req[3] = 0x03;
                req[4] = (byte)fqdn.Length;
                Buffer.BlockCopy(fqdn, 0, req, 5, fqdn.Length);
                int o = 5 + fqdn.Length;
                req[o++] = (byte)(targetPort >> 8);
                req[o++] = (byte)(targetPort & 0xFF);
            }

            WriteAll(stream, req);
        }

        private static void SendUserPassAuth(NetworkStream stream, string username, string password)
        {
            byte[] u = Encoding.UTF8.GetBytes(username);
            byte[] p = Encoding.UTF8.GetBytes(password ?? string.Empty);
            if (u.Length > 255 || p.Length > 255)
                throw new IOException("SOCKS5: username/password too long");
            var buf = new byte[3 + u.Length + p.Length];
            int i = 0;
            buf[i++] = 0x01;
            buf[i++] = (byte)u.Length;
            Array.Copy(u, 0, buf, i, u.Length);
            i += u.Length;
            buf[i++] = (byte)p.Length;
            Array.Copy(p, 0, buf, i, p.Length);
            i += p.Length;
            WriteAll(stream, buf, i);
            byte[] authRep = ReadExact(stream, 2);
            if (authRep[0] != 0x01 || authRep[1] != 0x00)
                throw new IOException("SOCKS5: user/password rejected");
        }

        private static void WriteAll(NetworkStream stream, byte[] buf, int len = -1)
        {
            if (len < 0) len = buf.Length;
            stream.Write(buf, 0, len);
            stream.Flush();
        }

        private static byte[] ReadExact(NetworkStream stream, int count)
        {
            var buf = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buf, read, count - read);
                if (n == 0)
                    throw new IOException("SOCKS5: unexpected EOF");
                read += n;
            }
            return buf;
        }
    }
}
