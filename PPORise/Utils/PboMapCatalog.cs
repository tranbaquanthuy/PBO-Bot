using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace PPORise
{
    /// <summary>
    /// Resolves server mapId to a display string from game_source_win-derived
    /// <c>Resources/map_id_to_name.tsv</c> (same layout as <c>assets/maps/{id}.blaze</c>).
    /// </summary>
    internal static class PboMapCatalog
    {
        private static Dictionary<int, string> _byId;
        private static readonly object LoadLock = new object();

        public static string GetDisplayName(int mapId)
        {
            EnsureLoaded();
            if (_byId != null && _byId.TryGetValue(mapId, out string n) && !string.IsNullOrWhiteSpace(n))
                return n.Trim();
            return null;
        }

        /// <summary>Human label: resolved name, or fallback <c>map #id</c>.</summary>
        public static string GetMapLabel(int mapId)
        {
            string n = GetDisplayName(mapId);
            return string.IsNullOrEmpty(n) ? ("map #" + mapId) : n;
        }

        private static void EnsureLoaded()
        {
            if (_byId != null) return;
            lock (LoadLock)
            {
                if (_byId != null) return;
                _byId = new Dictionary<int, string>();
                string path = FindTsvPath();
                if (path == null || !File.Exists(path)) return;

                try
                {
                    using (var sr = new StreamReader(path))
                    {
                        string line;
                        bool first = true;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (first)
                            {
                                first = false;
                                if (line.StartsWith("mapId", StringComparison.OrdinalIgnoreCase))
                                    continue;
                            }

                            int tab = line.IndexOf('\t');
                            if (tab <= 0) continue;
                            string idPart = line.Substring(0, tab).Trim();
                            if (!int.TryParse(idPart, out int id)) continue;
                            string name = tab + 1 < line.Length ? line.Substring(tab + 1).Trim() : "";
                            if (name.Length == 0) continue;
                            _byId[id] = name;
                        }
                    }
                }
                catch
                {
                    // keep empty dict; UI still shows map id / position
                }
            }
        }

        private static string FindTsvPath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string p = Path.Combine(baseDir, "Resources", "map_id_to_name.tsv");
            if (File.Exists(p)) return p;

            string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!string.IsNullOrEmpty(asmDir))
            {
                p = Path.Combine(asmDir, "Resources", "map_id_to_name.tsv");
                if (File.Exists(p)) return p;
            }

            return p;
        }
    }
}
