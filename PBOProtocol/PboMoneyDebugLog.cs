using System;
using System.IO;
using System.Text;

namespace PBOProtocol
{
    /// <summary>
    /// Append-only UTF-8 log for money-related protocol handling (battle end, cash packets, login seed).
    /// Default path: <c>{AppBase}/logs/pbo-money-debug.log</c>. Disable with <see cref="Enabled"/> = false.
    /// </summary>
    public static class PboMoneyDebugLog
    {
        private static readonly object Gate = new object();

        /// <summary>When false, no file I/O is performed.</summary>
        public static bool Enabled { get; set; } = false;

        /// <summary>Optional override; null uses <see cref="AppDomain.CurrentDomain.BaseDirectory"/> + <c>logs/pbo-money-debug.log</c>.</summary>
        public static string LogFilePathOverride;

        private static string ResolvePath()
        {
            if (!string.IsNullOrEmpty(LogFilePathOverride))
                return LogFilePathOverride;
            string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? ".";
            return Path.Combine(baseDir, "logs", "pbo-money-debug.log");
        }

        /// <summary>First 2×<paramref name="maxBytes"/> hex chars from <paramref name="data"/> starting at <paramref name="offset"/>.</summary>
        public static string HexPreview(byte[] data, int offset, int maxBytes)
        {
            if (data == null || data.Length == 0 || offset >= data.Length) return "";
            int n = Math.Min(maxBytes, data.Length - offset);
            var sb = new StringBuilder(n * 2);
            for (int i = 0; i < n; i++)
                sb.Append(data[offset + i].ToString("X2"));
            if (data.Length - offset > n)
                sb.Append("…");
            return sb.ToString();
        }

        public static void Write(string category, string message)
        {
            if (!Enabled || string.IsNullOrEmpty(message)) return;
            try
            {
                string path = ResolvePath();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                string line = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") + "\t" + category + "\t" + message + Environment.NewLine;
                lock (Gate)
                    File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch
            {
                // never break game loop for diagnostics
            }
        }
    }
}
