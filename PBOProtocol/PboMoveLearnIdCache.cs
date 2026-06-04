using System;
using System.Collections.Generic;

namespace PBOProtocol
{
    /// <summary>
    /// Remembers <c>moveName → (moveId, pp, maxPp)</c> from <c>Move_Learn_Req_Acc_Mess</c> (66) so we can build accept packets (grows over time). Seeded with PBO ids from captures where they differ from other dexes.
    /// </summary>
    internal static class PboMoveLearnIdCache
    {
        private static readonly object Lock = new object();
        /// <summary>Keys are display names from seeds / S→C 66 ingest — lookups are case-insensitive.</summary>
        private static readonly Dictionary<string, Entry> Map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        /// <summary>S→C 65 sometimes sends field 1 as move <b>id</b> (varint) instead of name — first canonical name wins per id.</summary>
        private static readonly Dictionary<int, string> IdToName = new Dictionary<int, string>();

        private struct Entry
        {
            public int MoveId;
            public int Pp;
            public int MaxPp;
        }

        static PboMoveLearnIdCache()
        {
            Seed("Ember", 220, 25, 25); // live S→C Move_Learn_Req_Acc_Mess capture (PBO move id ≠ national 52)
            Seed("Flame Wheel", 262, 25, 25); // S→C type 66 capture 2026-03-30
            Seed("Mach Punch", 406, 30, 30);  // ibid.
            // Common utility moves — ids must match PBO server (see S→C 66 ingest); Ember uses 220 not Showdown slot.
            Seed("Pay Day", 6, 20, 20); // aligns with many internal tables; override if S→C 66 shows a different id
            Seed("Bite", 44, 25, 25);
            Seed("Quick Attack", 98, 30, 30); // reference MOVE_IDS [98,"Quick Attack"]; verify vs live S→C 66 if needed
            Seed("Water Gun", 55, 25, 25); // reference MOVE_IDS [55,"Water Gun"]; verify vs live S→C 66 if needed
            Seed("Aqua Jet", 453, 20, 20); // reference MOVE_IDS [453,"Aqua Jet"]; verify vs live S→C 66 if needed
            Seed("Take Down", 36, 20, 20); // reference MOVE_IDS [36,"Take Down"]; verify vs live S→C 66 if learn/UI mismatches
            Seed("Swift", 129, 20, 20); // common national id in reference MOVE_IDS; verify vs live S→C 66 — PBO may differ (see Ember)
            Seed("Feint", 226, 10, 10); // Meowth L4 etc.; pokeapi-style id — correct from S→C 66 if learn fails
        }

        private static void Seed(string name, int id, int pp, int maxPp)
        {
            if (string.IsNullOrEmpty(name) || id <= 0) return;
            Map[name] = new Entry { MoveId = id, Pp = pp, MaxPp = maxPp };
            if (!IdToName.ContainsKey(id))
                IdToName[id] = name;
        }

        public static void IngestFromMoveLearnAccept(byte[] body)
        {
            if (body == null || body.Length < 4) return;
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                byte[] inner = r.ReadLenDelim(68);
                if (inner == null || inner.Length == 0) return;
                var acc = new ProtoReader(inner, 0, inner.Length);
                byte[] moveBlob = acc.ReadLenDelim(1);
                if (moveBlob == null || moveBlob.Length == 0) return;
                var m = new ProtoReader(moveBlob, 0, moveBlob.Length);
                int moveId = m.ReadVarintField(1);
                int pp = m.ReadVarintField(2);
                int maxPp = m.ReadVarintField(3);
                string name = m.ReadString(4);
                if (string.IsNullOrEmpty(name) || moveId <= 0) return;
                name = name.Trim();
                lock (Lock)
                {
                    Map[name] = new Entry { MoveId = moveId, Pp = Math.Max(1, pp), MaxPp = Math.Max(1, maxPp) };
                    IdToName[moveId] = name;
                }
            }
            catch
            {
                // best-effort cache
            }
        }

        /// <summary>True if we have a non‑guess id for <paramref name="moveName"/>.</summary>
        public static bool TryGet(string moveName, out int moveId, out int pp, out int maxPp)
            => TryGet(moveName, out moveId, out pp, out maxPp, out _);

        /// <summary>Like <see cref="TryGet"/>; when successful, <paramref name="canonicalName"/> is the cache key to send on the wire (casing / hyphenation).</summary>
        public static bool TryGet(string moveName, out int moveId, out int pp, out int maxPp, out string canonicalName)
        {
            moveId = 0;
            pp = 20;
            maxPp = 20;
            canonicalName = null;
            if (string.IsNullOrWhiteSpace(moveName))
                return false;
            string t = moveName.Trim();
            lock (Lock)
            {
                foreach (var kv in Map)
                {
                    if (string.Equals(kv.Key, t, StringComparison.OrdinalIgnoreCase))
                    {
                        canonicalName = kv.Key;
                        moveId = kv.Value.MoveId;
                        pp = kv.Value.Pp;
                        maxPp = kv.Value.MaxPp;
                        return true;
                    }
                }

                string norm = PboPokedexLearnset.NormalizeMoveName(t);
                if (string.IsNullOrEmpty(norm)) return false;

                foreach (var kv in Map)
                {
                    if (PboPokedexLearnset.NormalizeMoveName(kv.Key) != norm) continue;
                    canonicalName = kv.Key;
                    moveId = kv.Value.MoveId;
                    pp = kv.Value.Pp;
                    maxPp = kv.Value.MaxPp;
                    return true;
                }
            }
            return false;
        }

        /// <summary>Resolve wire move id from compact S→C 65 (field 1 varint) to canonical display name for C→S 65/67.</summary>
        public static bool TryGetNameByMoveId(int moveId, out string canonicalName)
        {
            canonicalName = null;
            if (moveId <= 0) return false;
            lock (Lock)
                return IdToName.TryGetValue(moveId, out canonicalName);
        }
    }
}
