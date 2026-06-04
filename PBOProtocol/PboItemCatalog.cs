using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PBOProtocol
{
    /// <summary>
    /// Loads PBO item id/name mappings from item/items.csv exported from the game jar.
    /// </summary>
    public static class PboItemCatalog
    {
        private static readonly object Sync = new object();
        private static Dictionary<long, string> _byId;

        public static bool TryGetName(long itemId, out string name)
        {
            EnsureLoaded();
            return _byId.TryGetValue(itemId, out name);
        }

        private static void EnsureLoaded()
        {
            if (_byId != null) return;
            lock (Sync)
            {
                if (_byId != null) return;
                _byId = LoadFromCsv() ?? new Dictionary<long, string>();
            }
        }

        private static Dictionary<long, string> LoadFromCsv()
        {
            foreach (var path in GetCandidatePaths())
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var map = new Dictionary<long, string>();
                    using (var sr = new StreamReader(path, Encoding.UTF8))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            var cols = ParseCsvLine(line);
                            if (cols.Count < 4) continue;
                            if (!long.TryParse(cols[3], out long id) || id <= 0) continue;
                            string itemName = (cols[0] ?? string.Empty).Trim();
                            if (itemName.Length == 0) continue;
                            map[id] = itemName;
                        }
                    }
                    if (map.Count > 0)
                        return map;
                }
                catch
                {
                    // try next candidate path
                }
            }
            return null;
        }

        private static IEnumerable<string> GetCandidatePaths()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? ".";
            string cwd = Directory.GetCurrentDirectory();
            yield return Path.Combine(baseDir, "pbo_items.csv");
            yield return Path.Combine(cwd, "pbo_items.csv");
            yield return Path.Combine(baseDir, "PBOProtocol", "pbo_items.csv");
            yield return Path.Combine(cwd, "PBOProtocol", "pbo_items.csv");
        }

        private static List<string> ParseCsvLine(string line)
        {
            var cols = new List<string>();
            var sb = new StringBuilder(line.Length);
            bool inQuotes = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                    continue;
                }

                if (c == ',' && !inQuotes)
                {
                    cols.Add(sb.ToString());
                    sb.Length = 0;
                }
                else
                {
                    sb.Append(c);
                }
            }

            cols.Add(sb.ToString());
            return cols;
        }
    }
}
