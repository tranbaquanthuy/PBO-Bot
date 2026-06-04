using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Timers;
using PBOProtocol;

namespace PPOBot
{
    /// <summary>
    /// Per TCP session: append all S→C / C→S packet lines to a ring buffer; while <see cref="GameClient.IsInBattle"/>,
    /// every 5 seconds append new lines since the last flush to <c>Logs/pbo_session_packets_*.log</c>.
    /// </summary>
    public static class PboSessionPacketLogger
    {
        private const int MaxBufferedLines = 6000;
        private const int HexPreviewBytes = 96;
        private const double BattleFlushIntervalMs = 5000;
        public static bool Enabled { get; set; } = false;

        private static readonly object Gate = new object();

        private static GameClient _client;
        private static string _sessionFilePath;
        private static readonly List<string> Buffer = new List<string>();
        private static int _flushedLineCount;
        private static Timer _timer;

        /// <summary>Attach to the current PBO <see cref="GameClient"/> (call once per connection). Replaces any previous attach.</summary>
        public static void Attach(GameClient client)
        {
            if (!Enabled)
                return;
            lock (Gate)
            {
                DetachInternal();
                if (client == null) return;

                _client = client;
                try
                {
                    string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
                    Directory.CreateDirectory(dir);
                    _sessionFilePath = Path.Combine(dir, "pbo_session_packets_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log");
                    var header = new StringBuilder(256);
                    header.AppendLine("==== PBO session packet log " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " ====");
                    header.AppendLine("While in battle, new packets are appended to this file every " + (BattleFlushIntervalMs / 1000) + " s.");
                    header.AppendLine();
                    File.AppendAllText(_sessionFilePath, header.ToString(), Encoding.UTF8);
                }
                catch
                {
                    _sessionFilePath = null;
                }

                client.RawPacket += OnRecv;
                client.RawPacketSent += OnSent;

                _timer = new Timer(BattleFlushIntervalMs);
                _timer.AutoReset = true;
                _timer.Elapsed += (_, __) => FlushBattleIncremental();
                _timer.Start();
            }
        }

        public static void Detach()
        {
            lock (Gate)
            {
                DetachInternal();
            }
        }

        /// <summary>Last session file path, or null if none.</summary>
        public static string SessionLogPath
        {
            get
            {
                lock (Gate) { return _sessionFilePath; }
            }
        }

        private static void DetachInternal()
        {
            if (_timer != null)
            {
                try { _timer.Stop(); } catch { /* ignore */ }
                _timer.Dispose();
                _timer = null;
            }

            if (_client != null)
            {
                _client.RawPacket -= OnRecv;
                _client.RawPacketSent -= OnSent;
                _client = null;
            }

            Buffer.Clear();
            _flushedLineCount = 0;
            _sessionFilePath = null;
        }

        private static void OnRecv(int typeId, byte[] body)
        {
            AppendLine("S->C", typeId, body);
        }

        private static void OnSent(int typeId, byte[] body)
        {
            AppendLine("C->S", typeId, body);
        }

        private static void AppendLine(string arrow, int typeId, byte[] body)
        {
            string line;
            lock (Gate)
            {
                string name = MessageTypeNames.GetName(typeId);
                int len = body?.Length ?? 0;
                string hex = HexPreview(body);
                line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + arrow + " type=" + typeId + " " + name + " len=" + len + " " + hex;

                Buffer.Add(line);
                while (Buffer.Count > MaxBufferedLines)
                {
                    Buffer.RemoveAt(0);
                    if (_flushedLineCount > 0)
                        _flushedLineCount--;
                }
            }
        }

        private static void FlushBattleIncremental()
        {
            string path;
            List<string> chunk;
            lock (Gate)
            {
                if (_client == null || !_client.IsInBattle || string.IsNullOrEmpty(_sessionFilePath))
                    return;
                if (Buffer.Count <= _flushedLineCount)
                    return;
                chunk = Buffer.GetRange(_flushedLineCount, Buffer.Count - _flushedLineCount);
                _flushedLineCount = Buffer.Count;
                path = _sessionFilePath;
            }

            try
            {
                var sb = new StringBuilder(chunk.Count * 120 + 64);
                sb.AppendLine("---- battle flush " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " (" + chunk.Count + " new lines) ----");
                foreach (string s in chunk)
                    sb.AppendLine(s);
                sb.AppendLine();
                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // ignore disk errors
            }
        }

        private static string HexPreview(byte[] b)
        {
            if (b == null || b.Length == 0) return "hex=(empty)";
            int n = Math.Min(HexPreviewBytes, b.Length);
            var sb = new StringBuilder(n * 3 + 8);
            sb.Append("hex=");
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.AppendFormat("{0:X2}", b[i]);
            }
            if (b.Length > n) sb.Append(" …");
            return sb.ToString();
        }
    }
}
