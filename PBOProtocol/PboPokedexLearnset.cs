using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace PBOProtocol
{
    /// <summary>
    /// Loads per-species <c>levelUpMoves</c> from <c>pbo_pokemondata.json</c> (same paths as <see cref="PboPokedexCatalog"/>).
    /// Used to infer the offered move when S→C 65 omits the name but party dex + level match after <c>Lev_Up_Mess</c> (36).
    /// </summary>
    public static class PboPokedexLearnset
    {
        private static readonly object Sync = new object();
        /// <summary>dex → (level → move names offered at that level)</summary>
        private static Dictionary<int, Dictionary<int, List<string>>> _byDex;

        private static readonly Regex DexHeader = new Regex("\"pokedexNumber\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);

        public static bool TryGetMovesAtLevel(int pokedexNum, int level, out List<string> movesAtLevel)
        {
            movesAtLevel = null;
            if (pokedexNum <= 0 || level < 1) return false;
            EnsureLoaded();
            if (!_byDex.TryGetValue(pokedexNum, out var byLevel)) return false;
            if (!byLevel.TryGetValue(level, out var list) || list == null || list.Count == 0) return false;
            movesAtLevel = list;
            return true;
        }

        /// <summary>
        /// Among moves listed for <paramref name="level"/> in the learnset, pick the one not already present in <paramref name="knownMoves"/> (by name).
        /// Fails when there are 0 or &gt;1 such moves (e.g. double level-up pair like Powder moves).
        /// </summary>
        public static bool TryGuessNewLevelUpMove(
            int pokedexNum,
            int level,
            IReadOnlyList<PboPartyMove> knownMoves,
            out string moveName,
            out string reason)
        {
            moveName = null;
            reason = null;
            if (!TryGetMovesAtLevel(pokedexNum, level, out var atLevel))
            {
                reason = "no learnset entry for dex " + pokedexNum + " at level " + level;
                return false;
            }

            var known = BuildKnownNameSet(knownMoves);
            var novel = atLevel.Where(m => !string.IsNullOrWhiteSpace(m) && !known.Contains(NormalizeMoveName(m))).ToList();
            if (novel.Count == 1)
            {
                moveName = novel[0].Trim();
                reason = "single novel move at level " + level + " vs party: '" + moveName + "'";
                return true;
            }

            if (novel.Count == 0)
                reason = "all learnset moves at level " + level + " already in party (" + string.Join(", ", atLevel) + ")";
            else
                reason = "ambiguous: " + novel.Count + " novel moves at level " + level + ": " + string.Join(", ", novel);

            return false;
        }

        /// <summary>
        /// When there is no exact <c>levelUpMoves</c> row for <paramref name="level"/> (e.g. Meowth has 1,4,8… not 5),
        /// collect moves from all learnset keys <c>&lt;= level</c> not already in <paramref name="knownMoves"/>.
        /// If several are missing, prefer the move(s) from the <b>highest</b> learn level; unambiguous only if one move name remains.
        /// </summary>
        public static bool TryGuessNovelMoveCumulativeToLevel(
            int pokedexNum,
            int level,
            IReadOnlyList<PboPartyMove> knownMoves,
            out string moveName,
            out string reason)
        {
            moveName = null;
            reason = null;
            if (pokedexNum <= 0 || level < 1) return false;
            EnsureLoaded();
            if (!_byDex.TryGetValue(pokedexNum, out var byLevel))
            {
                reason = "no learnset for dex " + pokedexNum;
                return false;
            }

            var known = BuildKnownNameSet(knownMoves);
            var novel = new List<KeyValuePair<int, string>>();
            foreach (var kv in byLevel)
            {
                if (kv.Key > level || kv.Value == null) continue;
                foreach (string mv in kv.Value)
                {
                    if (string.IsNullOrWhiteSpace(mv) || known.Contains(NormalizeMoveName(mv))) continue;
                    novel.Add(new KeyValuePair<int, string>(kv.Key, mv.Trim()));
                }
            }

            if (novel.Count == 0)
            {
                reason = "no novel moves cumulatively for levels ≤ " + level;
                return false;
            }

            int maxLv = int.MinValue;
            foreach (var n in novel)
            {
                if (n.Key > maxLv) maxLv = n.Key;
            }

            var atMax = new List<string>();
            foreach (var n in novel)
            {
                if (n.Key != maxLv) continue;
                string t = n.Value;
                bool dup = false;
                string nt = NormalizeMoveName(t);
                foreach (string a in atMax)
                {
                    if (NormalizeMoveName(a) == nt) { dup = true; break; }
                }
                if (!dup) atMax.Add(t);
            }

            if (atMax.Count == 1)
            {
                moveName = atMax[0];
                reason = "cumulative guess (highest missing learnLv≤" + level + " is L" + maxLv + "): '" + moveName + "'";
                return true;
            }

            reason = "ambiguous cumulative at learnLv " + maxLv + " (≤" + level + "): " + string.Join(", ", atMax);
            return false;
        }

        private static HashSet<string> BuildKnownNameSet(IReadOnlyList<PboPartyMove> knownMoves)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (knownMoves == null) return set;
            foreach (var m in knownMoves)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Name)) continue;
                set.Add(NormalizeMoveName(m.Name));
            }
            return set;
        }

        internal static string NormalizeMoveName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            string s = name.Trim().ToLowerInvariant();
            s = s.Replace('-', ' ').Replace('‐', ' ');
            while (s.Contains("  "))
                s = s.Replace("  ", " ");
            return s;
        }

        private static void EnsureLoaded()
        {
            if (_byDex != null) return;
            lock (Sync)
            {
                if (_byDex != null) return;
                _byDex = Load() ?? new Dictionary<int, Dictionary<int, List<string>>>();
            }
        }

        private static Dictionary<int, Dictionary<int, List<string>>> Load()
        {
            string path = null;
            foreach (var p in PboPokedexCatalog.GetCandidateJsonPaths())
            {
                if (File.Exists(p)) { path = p; break; }
            }

            if (path == null) return null;

            string text;
            try { text = File.ReadAllText(path); }
            catch { return null; }

            var map = new Dictionary<int, Dictionary<int, List<string>>>();

            foreach (Match m in DexHeader.Matches(text))
            {
                int dex = int.Parse(m.Groups[1].Value);
                if (dex <= 0) continue;
                int start = m.Index;
                Match next = DexHeader.Match(text, start + 1);
                int end = next.Success ? next.Index : text.Length;
                string chunk = text.Substring(start, end - start);
                if (!TryExtractLevelUpMovesBlock(chunk, out string inner)) continue;
                var levels = ParseLevelUpMovesObjectInner(inner);
                if (levels.Count > 0)
                    map[dex] = levels;
            }

            return map.Count > 0 ? map : null;
        }

        private static bool TryExtractLevelUpMovesBlock(string pokemonChunk, out string inner)
        {
            inner = null;
            int k = pokemonChunk.IndexOf("\"levelUpMoves\"", StringComparison.Ordinal);
            if (k < 0) return false;
            int open = pokemonChunk.IndexOf('{', k);
            if (open < 0) return false;
            int depth = 0;
            for (int i = open; i < pokemonChunk.Length; i++)
            {
                char c = pokemonChunk[i];
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        inner = pokemonChunk.Substring(open + 1, i - open - 1);
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Parse body inside <c>levelUpMoves</c> braces: <c>"12": [ "A", "B" ],</c></summary>
        private static Dictionary<int, List<string>> ParseLevelUpMovesObjectInner(string blob)
        {
            var result = new Dictionary<int, List<string>>();
            int i = 0;
            while (i < blob.Length)
            {
                while (i < blob.Length && char.IsWhiteSpace(blob[i])) i++;
                if (i >= blob.Length) break;
                if (blob[i] != '"') { i++; continue; }
                i++;
                int keyStart = i;
                while (i < blob.Length && char.IsDigit(blob[i])) i++;
                if (i == keyStart || i >= blob.Length || blob[i] != '"') continue;
                if (!int.TryParse(blob.Substring(keyStart, i - keyStart), out int level)) { i++; continue; }
                i++;
                while (i < blob.Length && blob[i] != ':') i++;
                if (i >= blob.Length) break;
                i++;
                while (i < blob.Length && char.IsWhiteSpace(blob[i])) i++;
                if (i >= blob.Length || blob[i] != '[') continue;
                i++;
                var list = new List<string>();
                while (i < blob.Length)
                {
                    while (i < blob.Length && char.IsWhiteSpace(blob[i])) i++;
                    if (i < blob.Length && blob[i] == ']')
                    {
                        i++;
                        break;
                    }
                    if (i >= blob.Length || blob[i] != '"') { i++; continue; }
                    i++;
                    int s0 = i;
                    while (i < blob.Length && blob[i] != '"') i++;
                    if (i > s0)
                        list.Add(blob.Substring(s0, i - s0));
                    if (i < blob.Length) i++;
                    while (i < blob.Length && (blob[i] == ',' || char.IsWhiteSpace(blob[i]))) i++;
                }
                if (list.Count > 0)
                    result[level] = list;
            }
            return result;
        }
    }
}
