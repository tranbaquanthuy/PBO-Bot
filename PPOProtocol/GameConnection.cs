using System;

namespace PPOProtocol
{
#pragma warning disable 0067
    /// <summary>
    /// Placeholder only. This fork uses PBOProtocol.GameConnection for all gameplay traffic.
    /// Legacy GameClient code still references this type for compile-time compatibility.
    /// </summary>
    public class GameConnection
    {
        public string Cookies { get; set; }
        public string DeviceId { get; } = Guid.NewGuid().ToString("N");
        public bool IsConnected { get; private set; }

        public event Action Connected;
        public event Action<Exception> Disconnected;
        public event Action<string> PacketReceived;
        public event Action<SfsPacket> SfsBinaryReceived;

        public GameConnection()
        {
        }

        public GameConnection(int socksVersion, string socksHost, int socksPort,
            string socksUser, string socksPass)
        {
        }

        public void Connect()
        {
            // Intentionally no remote connection — use PBOProtocol for TCP.
        }

        public void SendBinary(byte[] data)
        {
        }

        public void Send(string packet)
        {
        }

        public void Close(Exception ex = null)
        {
            IsConnected = false;
        }

        public void Update()
        {
        }
    }
#pragma warning restore 0067
}
