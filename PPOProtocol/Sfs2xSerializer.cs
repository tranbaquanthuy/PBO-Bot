using System;
using System.Collections.Generic;

namespace PPOProtocol
{
    /// <summary>Long-string wrapper retained for legacy <see cref="GameClient"/> code paths.</summary>
    public class SfsText
    {
        public string Value { get; }
        public SfsText(string value) { Value = value ?? ""; }
    }

    public class SfsPacket
    {
        public byte Controller { get; set; }
        public short Action { get; set; }
        public Dictionary<string, object> Params { get; set; }
    }

    /// <summary>Stubs only; legacy packet shape kept for unused GameClient references. Gameplay uses PBOProtocol.</summary>
    public static class Sfs2xSerializer
    {
        public const string GameVersion = "0.0.0";

        private static readonly byte[] EmptyBytes = new byte[0];

        public static byte[] BuildHandshake() => EmptyBytes;

        public static byte[] BuildLogin(string zone, string username, string password, string deviceId,
            string aphValue = null) => EmptyBytes;

        public static byte[] BuildExtensionRequest(string cmdName, int roomId,
            Dictionary<string, object> cmdParams) => EmptyBytes;

        public static byte[] EncodePacket(byte controller, short action, Dictionary<string, object> p)
            => EmptyBytes;

        public static SfsPacket DecodePacket(byte[] data, int offset, int count)
            => throw new NotSupportedException("Legacy decode disabled; use PBOProtocol.");
    }
}
