using System;
using System.IO;
using System.Text;

namespace PPORise
{
    public class FileLogger
    {
        private const string LogsDirectory = "Logs";

        /// <summary>
        /// When true, <see cref="AppendLevelUp"/> writes to daily <c>level_up_yyyy-MM-dd.txt</c> under the account folder.
        /// Default false — main session log still receives the same lines via <see cref="Append"/>.
        /// </summary>
        public static bool LevelUpSideFileLogEnabled { get; set; }

        private readonly object _lock = new object();

        private StreamWriter _writer;
        private StreamWriter _levelUpWriter;
        private string _directory;
        private string _currentDate;
        private string _levelUpDate;

        public void OpenFile(string account)
        {
            lock (_lock)
            {
                if (!Directory.Exists(LogsDirectory))
                    Directory.CreateDirectory(LogsDirectory);
                _directory = Path.Combine(LogsDirectory, account);
                if (!Directory.Exists(_directory))
                    Directory.CreateDirectory(_directory);
                CreateStream();
                if (LevelUpSideFileLogEnabled)
                    CreateLevelUpStream();
            }
        }

        public void CloseFile()
        {
            lock (_lock)
            {
                if (_writer != null)
                {
                    _writer.Close();
                    _writer = null;
                }
                if (_levelUpWriter != null)
                {
                    _levelUpWriter.Close();
                    _levelUpWriter = null;
                }
                _directory = null;
            }
        }

        private void CreateStream()
        {
            try
            {
                if (_writer != null)
                {
                    _writer.Close();
                    _writer = null;
                }

                if (string.IsNullOrEmpty(_directory))
                    return;

                _currentDate = DateTime.Now.ToString("yyyy-MM-dd");
                string file = Path.Combine(_directory, _currentDate + ".txt");
                _writer = new StreamWriter(file, true, Encoding.Default);
                _writer.AutoFlush = true;
            }
            catch (Exception)
            {
                _writer = null;
            }
        }

        /// <summary>Daily <c>level_up_yyyy-MM-dd.txt</c> under the same account folder as the main log.</summary>
        private void CreateLevelUpStream()
        {
            try
            {
                if (_levelUpWriter != null)
                {
                    _levelUpWriter.Close();
                    _levelUpWriter = null;
                }

                if (string.IsNullOrEmpty(_directory))
                    return;

                _levelUpDate = DateTime.Now.ToString("yyyy-MM-dd");
                string file = Path.Combine(_directory, "level_up_" + _levelUpDate + ".txt");
                _levelUpWriter = new StreamWriter(file, true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                _levelUpWriter.AutoFlush = true;
            }
            catch (Exception)
            {
                _levelUpWriter = null;
            }
        }

        public void Append(string message)
        {
            lock (_lock)
            {
                if (_writer == null) return;

                string date = DateTime.Now.ToString("yyyy-MM-dd");
                if (date != _currentDate)
                {
                    CreateStream();
                    if (_writer == null) return;
                }

                _writer.WriteLine(message);
            }
        }

        /// <summary>Append a level-up trace line (caller adds timestamp if desired; usually one line per event).</summary>
        public void AppendLevelUp(string message)
        {
            if (!LevelUpSideFileLogEnabled || string.IsNullOrEmpty(message)) return;
            lock (_lock)
            {
                if (string.IsNullOrEmpty(_directory)) return;
                if (_levelUpWriter == null)
                    CreateLevelUpStream();
                if (_levelUpWriter == null) return;

                string date = DateTime.Now.ToString("yyyy-MM-dd");
                if (date != _levelUpDate)
                {
                    CreateLevelUpStream();
                    if (_levelUpWriter == null) return;
                }

                _levelUpWriter.WriteLine(message);
            }
        }
    }
}
