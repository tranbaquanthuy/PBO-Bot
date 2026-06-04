using System;
using System.Collections.Generic;
using System.Text;

namespace PBOProtocol
{
    /// <summary>
    /// Minimal protobuf field reader for parsing incoming PBO server packets.
    ///
    /// The body received from the server is: [0x00 0x01][protobuf bytes]
    /// Pass the full body bytes with offset=2 and len=body.Length-2.
    ///
    /// Ported from Java com.pbo.bot.ProtoReader.
    /// </summary>
    public class ProtoReader
    {
        private readonly byte[] _data;
        private readonly int    _start;
        private readonly int    _end;

        public ProtoReader(byte[] data, int offset, int length)
        {
            _data  = data;
            _start = offset;
            _end   = offset + length;
        }

        // ── Static factory helpers ────────────────────────────────────────────

        /// <summary>
        /// Returns the message type enum value (field 1) from a NetworkMessage body.
        /// Returns -1 if not found.
        /// </summary>
        public static int ReadTypeId(byte[] body, int offset, int length)
            => new ProtoReader(body, offset, length).ReadVarintField(1);

        // ── Field accessors ───────────────────────────────────────────────────

        /// <summary>
        /// Scans the message and returns the varint value of the first field
        /// matching <paramref name="fieldNum"/>, or -1 if not found.
        /// </summary>
        public int ReadVarintField(int fieldNum)
        {
            long v = ReadVarint64Field(fieldNum);
            if (v < 0) return -1;
            return (int)v;
        }

        /// <summary>First varint field <paramref name="fieldNum"/> as int64, or -1 if missing.</summary>
        public long ReadVarint64Field(int fieldNum)
        {
            int pos = _start;
            while (pos < _end)
            {
                if (!DecodeVarint(ref pos, out long tag)) return -1;
                int field    = (int)(tag >> 3);
                int wireType = (int)(tag & 0x07);

                if (field == fieldNum && wireType == 0)
                {
                    if (!DecodeVarint(ref pos, out long val)) return -1;
                    return val;
                }

                if (!SkipField(ref pos, wireType)) return -1;
            }
            return -1;
        }

        /// <summary>
        /// Reads the first varint for <paramref name="fieldNum"/> into an unsigned value (no signed-long overflow).
        /// Use with <c>unchecked((int)(uint)value)</c> for protobuf <c>int32</c> fields that may be negative (e.g. bag quantity delta).
        /// </summary>
        public bool TryReadUInt64VarintField(int fieldNum, out ulong value)
        {
            value = 0;
            int pos = _start;
            while (pos < _end)
            {
                if (!DecodeVarint(ref pos, out long tag)) return false;
                int field    = (int)(tag >> 3);
                int wireType = (int)(tag & 0x07);

                if (field == fieldNum && wireType == 0)
                {
                    ulong v = 0;
                    int shift = 0;
                    for (int i = pos; i < _end && shift < 64; i++)
                    {
                        long b = _data[i] & 0xFF;
                        v |= (ulong)(b & 0x7F) << shift;
                        if ((b & 0x80) == 0)
                        {
                            pos = i + 1;
                            value = v;
                            return true;
                        }
                        shift += 7;
                    }
                    return false;
                }

                if (!SkipField(ref pos, wireType)) return false;
            }
            return false;
        }

        /// <summary>
        /// Every length-delimited field in this slice (any field number), in wire order.
        /// Used to recover nested payloads when the outer tag number does not match expectations (e.g. compact S→C 125).
        /// </summary>
        public List<byte[]> ReadAllLenDelimPayloads()
        {
            var list = new List<byte[]>();
            int pos = _start;
            while (pos < _end)
            {
                if (!DecodeVarint(ref pos, out long tag)) break;
                int wireType = (int)(tag & 0x07);

                if (wireType == 2)
                {
                    if (!DecodeVarint(ref pos, out long lenVal)) break;
                    int bodyLen = (int)lenVal;
                    if (bodyLen < 0 || pos + bodyLen > _end) break;
                    var chunk = new byte[bodyLen];
                    Array.Copy(_data, pos, chunk, 0, bodyLen);
                    list.Add(chunk);
                    pos += bodyLen;
                }
                else
                {
                    if (!SkipField(ref pos, wireType)) break;
                }
            }
            return list;
        }

        /// <summary>Every length-delimited occurrence of <paramref name="fieldNum"/> (repeated fields).</summary>
        public List<byte[]> ReadAllLenDelim(int fieldNum)
        {
            var list = new List<byte[]>();
            int pos = _start;
            while (pos < _end)
            {
                if (!DecodeVarint(ref pos, out long tag)) break;
                int field    = (int)(tag >> 3);
                int wireType = (int)(tag & 0x07);

                if (field == fieldNum && wireType == 2)
                {
                    if (!DecodeVarint(ref pos, out long lenVal)) break;
                    int bodyLen = (int)lenVal;
                    if (pos + bodyLen > _end) break;
                    var chunk = new byte[bodyLen];
                    Array.Copy(_data, pos, chunk, 0, bodyLen);
                    list.Add(chunk);
                    pos += bodyLen;
                }
                else
                {
                    if (!SkipField(ref pos, wireType)) break;
                }
            }
            return list;
        }

        /// <summary>
        /// Scans and returns the raw bytes of the first length-delimited field
        /// matching <paramref name="fieldNum"/>, or null if not found.
        /// </summary>
        public byte[] ReadLenDelim(int fieldNum)
        {
            int pos = _start;
            while (pos < _end)
            {
                if (!DecodeVarint(ref pos, out long tag)) return null;
                int field    = (int)(tag >> 3);
                int wireType = (int)(tag & 0x07);

                if (field == fieldNum && wireType == 2)
                {
                    if (!DecodeVarint(ref pos, out long lenVal)) return null;
                    int bodyLen = (int)lenVal;
                    if (pos + bodyLen > _end) return null;
                    var result = new byte[bodyLen];
                    Array.Copy(_data, pos, result, 0, bodyLen);
                    return result;
                }

                if (!SkipField(ref pos, wireType)) return null;
            }
            return null;
        }

        /// <summary>
        /// Scans and returns the UTF-8 string value of the first field
        /// matching <paramref name="fieldNum"/>, or null if not found.
        /// </summary>
        public string ReadString(int fieldNum)
        {
            byte[] bytes = ReadLenDelim(fieldNum);
            return bytes == null ? null : Encoding.UTF8.GetString(bytes);
        }

        /// <summary>Returns a new ProtoReader scoped to a nested message field, or null.</summary>
        public ProtoReader Nested(int fieldNum)
        {
            byte[] inner = ReadLenDelim(fieldNum);
            return inner == null ? null : new ProtoReader(inner, 0, inner.Length);
        }

        /// <summary>
        /// If this slice begins with a varint <paramref name="fieldNum"/> equal to <paramref name="expected"/>,
        /// returns a reader for the remaining bytes; otherwise null.
        /// </summary>
        public ProtoReader ConsumeLeadingVarintFieldIf(int fieldNum, long expected)
        {
            int pos = _start;
            if (!DecodeVarint(ref pos, out long tag))
                return null;
            if ((int)(tag >> 3) != fieldNum || (int)(tag & 7) != 0)
                return null;
            if (!DecodeVarint(ref pos, out long val))
                return null;
            if (val != expected)
                return null;
            if (pos >= _end)
                return null;
            // Constructor is (data, offset, length) — not (data, offset, endIndex).
            return new ProtoReader(_data, pos, _end - pos);
        }

        /// <summary>Copies the current slice (<c>_start</c>..<c>_end</c>) into a new array.</summary>
        public byte[] ToByteArray()
        {
            int len = _end - _start;
            if (len <= 0)
                return new byte[0];
            var b = new byte[len];
            Array.Copy(_data, _start, b, 0, len);
            return b;
        }

        // ── Varint / skip helpers ─────────────────────────────────────────────

        /// <summary>
        /// Decodes a varint at <paramref name="pos"/> and advances pos past it.
        /// Returns false if the data is truncated.
        /// </summary>
        private bool DecodeVarint(ref int pos, out long value)
        {
            value = 0;
            int shift = 0;
            for (int i = pos; i < _end && i < pos + 10; i++)
            {
                long b = _data[i] & 0xFF;
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    pos = i + 1;
                    return true;
                }
                shift += 7;
            }
            return false;
        }

        private bool SkipField(ref int pos, int wireType)
        {
            switch (wireType)
            {
                case 0: // varint — must consume the whole value (incl. single-byte, e.g. 0x41)
                    return DecodeVarint(ref pos, out _);
                case 1: // 64-bit
                    pos += 8;
                    return pos <= _end;
                case 2: // length-delimited
                {
                    if (!DecodeVarint(ref pos, out long len)) return false;
                    pos += (int)len;
                    return pos <= _end;
                }
                case 5: // 32-bit
                    pos += 4;
                    return pos <= _end;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Recursively walks protobuf bytes (all length-delimited submessages) and adds every wire-type-0 varint <b>value</b>
        /// (not field tags) to <paramref name="into"/>. Used to correlate server blobs with known ids (e.g. party <c>DatabaseId</c>).
        /// </summary>
        public static void CollectAllVarintValues(byte[] data, int offset, int length, ISet<long> into)
        {
            if (data == null || into == null || length <= 0)
                return;
            int end = offset + length;
            if (offset < 0 || end > data.Length)
                return;
            int pos = offset;
            while (pos < end)
            {
                if (!DecodeVarintForWalk(data, ref pos, end, out long tag))
                    break;
                int wireType = (int)(tag & 0x07);
                switch (wireType)
                {
                    case 0:
                        if (!DecodeVarintForWalk(data, ref pos, end, out long v))
                            return;
                        into.Add(v);
                        break;
                    case 1:
                        pos += 8;
                        if (pos > end)
                            return;
                        break;
                    case 2:
                        if (!DecodeVarintForWalk(data, ref pos, end, out long lenL))
                            return;
                        int bl = (int)lenL;
                        if (bl < 0 || pos + bl > end)
                            return;
                        CollectAllVarintValues(data, pos, bl, into);
                        pos += bl;
                        break;
                    case 5:
                        pos += 4;
                        if (pos > end)
                            return;
                        break;
                    default:
                        return;
                }
            }
        }

        private static bool DecodeVarintForWalk(byte[] data, ref int pos, int end, out long value)
        {
            value = 0;
            int shift = 0;
            for (int i = pos; i < end && i < pos + 10; i++)
            {
                long b = data[i] & 0xFF;
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    pos = i + 1;
                    return true;
                }
                shift += 7;
            }
            return false;
        }

        /// <summary>
        /// Best-effort single-pass summary of top-level fields (field:wire preview), for client logs / support.
        /// Length-delimited values show size + leading hex bytes; order is wire order (duplicates possible).
        /// </summary>
        public string FormatShallowFieldDump(int maxLenDelimHexBytes = 96, int maxSbLength = 8000)
        {
            var sb = new StringBuilder();
            int pos = _start;
            bool first = true;
            while (pos < _end)
            {
                if (sb.Length >= maxSbLength)
                {
                    sb.Append(" …[trunc]");
                    break;
                }
                if (!DecodeVarint(ref pos, out long tag))
                {
                    sb.Append(first ? "[bad tag]" : " [bad tag]");
                    break;
                }
                int field = (int)(tag >> 3);
                int wireType = (int)(tag & 0x07);
                if (!first) sb.Append(' ');
                first = false;
                sb.Append('f').Append(field).Append(':');
                switch (wireType)
                {
                    case 0:
                        if (!DecodeVarint(ref pos, out long v))
                        {
                            sb.Append('?');
                            return sb.ToString();
                        }
                        sb.Append("v=").Append(v);
                        break;
                    case 1:
                        if (pos + 8 > _end)
                        {
                            sb.Append("fixed64=[trunc]");
                            return sb.ToString();
                        }
                        sb.Append("fixed64=");
                        for (int i = 0; i < 8; i++)
                        {
                            if (i > 0) sb.Append(' ');
                            sb.Append(_data[pos + i].ToString("X2"));
                        }
                        pos += 8;
                        break;
                    case 2:
                        if (!DecodeVarint(ref pos, out long lenL))
                        {
                            sb.Append('?');
                            return sb.ToString();
                        }
                        int bl = (int)lenL;
                        if (bl < 0 || pos + bl > _end)
                        {
                            sb.Append("bytes=").Append(bl).Append(" [oob]");
                            return sb.ToString();
                        }
                        sb.Append("L=").Append(bl).Append(" hex=");
                        int preview = bl < maxLenDelimHexBytes ? bl : maxLenDelimHexBytes;
                        for (int i = 0; i < preview; i++)
                        {
                            if (i > 0) sb.Append(' ');
                            sb.Append(_data[pos + i].ToString("X2"));
                        }
                        if (preview < bl) sb.Append(" …");
                        pos += bl;
                        break;
                    case 5:
                        if (pos + 4 > _end)
                        {
                            sb.Append("fixed32=[trunc]");
                            return sb.ToString();
                        }
                        sb.Append("fixed32=");
                        for (int i = 0; i < 4; i++)
                        {
                            if (i > 0) sb.Append(' ');
                            sb.Append(_data[pos + i].ToString("X2"));
                        }
                        pos += 4;
                        break;
                    default:
                        if (!SkipField(ref pos, wireType))
                        {
                            sb.Append("wt").Append(wireType).Append("=?");
                            return sb.ToString();
                        }
                        sb.Append("wt").Append(wireType).Append("=[skip]");
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
