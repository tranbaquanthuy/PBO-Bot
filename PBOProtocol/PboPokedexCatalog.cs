using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace PBOProtocol
{
    /// <summary>
    /// Loads dex id/name mapping from game-source pokedex JSON (pokedex/pokemondata.json).
    /// Also builds national → PBO wire dex (see <see cref="CatchListEntryMatchesWireDex"/>) from <c>nintendoPokedexNumber</c>.
    /// </summary>
    public static class PboPokedexCatalog
    {
        private static readonly object Sync = new object();
        private static Dictionary<int, string> _byDex;
        /// <summary>National dex (Bulbapedia) → PBO <c>pokedexNumber</c> on wild battle wire. Populated when JSON lists both numbers.</summary>
        private static Dictionary<int, int> _nationalToWireDex;

        private static readonly Regex DexRegex = new Regex("\"pokedexNumber\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex NintendoDexRegex = new Regex("\"nintendoPokedexNumber\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex NameRegex = new Regex("\"name\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);

        public static bool TryGetName(int dexId, out string name)
        {
            EnsureLoaded();
            return _byDex.TryGetValue(dexId, out name);
        }

        /// <summary>
        /// Route catch list CSV uses integer ids; wild <see cref="GameClient.CurrentWildDexId"/> is PBO <c>pokedexNumber</c>.
        /// Returns true if <paramref name="catchListDexOrNational"/> equals <paramref name="wildWireDex"/>,
        /// or if the catalog maps a national dex entry to that wire id (e.g. Grookey national 810 → wire 1088).
        /// </summary>
        public static bool CatchListEntryMatchesWireDex(int catchListDexOrNational, int wildWireDex)
        {
            if (catchListDexOrNational <= 0 || wildWireDex <= 0)
                return false;
            if (catchListDexOrNational == wildWireDex)
                return true;
            EnsureLoaded();
            return _nationalToWireDex != null
                   && _nationalToWireDex.TryGetValue(catchListDexOrNational, out int wire) && wire == wildWireDex;
        }

        private static void EnsureLoaded()
        {
            if (_byDex != null) return;
            lock (Sync)
            {
                if (_byDex != null) return;
                var loaded = LoadFromJson();
                _byDex = loaded.Names ?? new Dictionary<int, string>();
                _nationalToWireDex = loaded.NationalToWire ?? new Dictionary<int, int>();
            }
        }

        private struct CatalogLoadResult
        {
            public Dictionary<int, string> Names;
            public Dictionary<int, int> NationalToWire;
        }

        private static CatalogLoadResult LoadFromJson()
        {
            foreach (var path in GetCandidatePaths())
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var map = new Dictionary<int, string>();
                    var nationalToWire = new Dictionary<int, int>();
                    int pendingDex = -1;
                    int pendingNational = -1;
                    foreach (string line in File.ReadLines(path))
                    {
                        var dexMatch = DexRegex.Match(line);
                        if (dexMatch.Success)
                        {
                            if (int.TryParse(dexMatch.Groups[1].Value, out int dex) && dex > 0)
                            {
                                pendingDex = dex;
                                pendingNational = -1;
                            }
                            continue;
                        }

                        var nintendoMatch = NintendoDexRegex.Match(line);
                        if (nintendoMatch.Success && pendingDex > 0)
                        {
                            if (int.TryParse(nintendoMatch.Groups[1].Value, out int nat) && nat > 0)
                                pendingNational = nat;
                            continue;
                        }

                        if (pendingDex > 0)
                        {
                            var nameMatch = NameRegex.Match(line);
                            if (nameMatch.Success)
                            {
                                string name = (nameMatch.Groups[1].Value ?? string.Empty).Trim();
                                if (name.Length > 0)
                                    map[pendingDex] = name;
                                if (pendingNational > 0)
                                    nationalToWire[pendingNational] = pendingDex;
                                pendingDex = -1;
                                pendingNational = -1;
                            }
                        }
                    }

                    if (map.Count > 0)
                        return new CatalogLoadResult { Names = map, NationalToWire = nationalToWire };
                }
                catch
                {
                    // try next candidate path
                }
            }
            return default;
        }

        /// <summary>Same search paths used to load <c>pbo_pokemondata.json</c> (dex names, learnsets).</summary>
        public static IEnumerable<string> GetCandidateJsonPaths() => GetCandidatePaths();

        private static IEnumerable<string> GetCandidatePaths()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? ".";
            string cwd = Directory.GetCurrentDirectory();
            yield return Path.Combine(baseDir, "pbo_pokemondata.json");
            yield return Path.Combine(cwd, "pbo_pokemondata.json");
            yield return Path.Combine(baseDir, "PBOProtocol", "pbo_pokemondata.json");
            yield return Path.Combine(cwd, "PBOProtocol", "pbo_pokemondata.json");
        }
    }
}
