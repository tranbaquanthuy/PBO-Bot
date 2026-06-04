using System;

namespace PBOProtocol
{
    /// <summary>
    /// No TCP — connects immediately and records outgoing frames via <see cref="PacketSent"/>.
    /// Use with <see cref="GameClient"/> in tests: call <see cref="InjectReceived"/> to simulate S→C bodies (0x00 0x01 prefix + protobuf).
    /// </summary>
    public sealed class OfflineGameConnection : GameConnection
    {
        public OfflineGameConnection() : base("127.0.0.1", 65534, null)
        {
        }

        public override void Connect()
        {
            IsConnected = true;
            RaiseConnected();
        }

        public override void Send(byte[] wirePacket)
        {
            if (!IsConnected || wirePacket == null || wirePacket.Length <= 4) return;
            int bl = wirePacket.Length - 4;
            var body = new byte[bl];
            Buffer.BlockCopy(wirePacket, 4, body, 0, bl);
            RaisePacketSent(body);
        }

        public override void Close()
        {
            IsConnected = false;
        }

        /// <summary>Simulate one server frame (body must start with wire version bytes e.g. <c>0x00 0x01</c>).</summary>
        public void InjectReceived(byte[] body)
        {
            if (body == null || body.Length < 2) return;
            RaisePacketReceived(body);
        }
    }
}
