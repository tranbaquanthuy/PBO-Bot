using System;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using PBOProtocol;
using PPOBot;

namespace PPORise
{
    public partial class DebugLogView : UserControl
    {
        /// <summary>When false, do not subscribe to <see cref="GameClient.RawPacket"/> / <see cref="GameClient.RawPacketSent"/> (avoids dispatcher work per packet).</summary>
        private const bool WireDebugUiSubscriptionsEnabled = false;

        private readonly BotClient _bot;
        private GameClient _pbo;
        private const int MaxLines = 1000;
        private const int HexPreviewBytes = 96;

        public ObservableCollection<string> LogLines { get; } = new ObservableCollection<string>();

        public DebugLogView(BotClient bot)
        {
            InitializeComponent();
            _bot = bot;
            DataContext = this;
            LogList.ItemsSource = LogLines;
            Loaded += DebugLogView_Loaded;
            Unloaded += DebugLogView_Unloaded;
        }

        private void DebugLogView_Loaded(object sender, RoutedEventArgs e)
        {
            _bot.ClientChanged += Bot_ClientChanged;
            TryAttach();
        }

        private void DebugLogView_Unloaded(object sender, RoutedEventArgs e)
        {
            _bot.ClientChanged -= Bot_ClientChanged;
            Unattach();
        }

        private void Bot_ClientChanged()
        {
            Dispatcher.BeginInvoke(new Action(TryAttach));
        }

        private void TryAttach()
        {
            lock (_bot)
            {
                if (_bot.PboGame != null && ReferenceEquals(_bot.PboGame, _pbo)) return;
                Unattach();
                _pbo = _bot.PboGame;
                if (_pbo != null && WireDebugUiSubscriptionsEnabled)
                {
                    _pbo.RawPacket += OnRecv;
                    _pbo.RawPacketSent += OnSend;
                }
            }
        }

        private void Unattach()
        {
            if (_pbo == null) return;
            _pbo.RawPacket -= OnRecv;
            _pbo.RawPacketSent -= OnSend;
            _pbo = null;
        }

        private void OnRecv(int typeId, byte[] body)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnRecv(typeId, body)));
                return;
            }

            if (ChkRecv.IsChecked != true) return;
            AppendLine("RECV", typeId, body);
        }

        private void OnSend(int typeId, byte[] body)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnSend(typeId, body)));
                return;
            }

            if (ChkSend.IsChecked != true) return;
            AppendLine("SEND", typeId, body);
        }

        private void AppendLine(string direction, int typeId, byte[] body)
        {
            string name = MessageTypeNames.GetName(typeId);
            int len = body?.Length ?? 0;
            string hex = HexPreview(body, HexPreviewBytes);
            string ts = DateTime.Now.ToString("HH:mm:ss.fff");
            LogLines.Add("[" + ts + "] " + direction + "  type=" + typeId + " " + name + "  len=" + len + "  " + hex);

            while (LogLines.Count > MaxLines)
                LogLines.RemoveAt(0);

            if (LogList.Items.Count > 0)
                LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
        }

        private static string HexPreview(byte[] b, int maxBytes)
        {
            if (b == null || b.Length == 0) return "hex=(empty)";
            int n = Math.Min(maxBytes, b.Length);
            var sb = new StringBuilder(n * 3 + 16);
            sb.Append("hex=");
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.AppendFormat("{0:X2}", b[i]);
            }
            if (b.Length > maxBytes) sb.Append(" …");
            return sb.ToString();
        }

        private void BtnClear_OnClick(object sender, RoutedEventArgs e)
        {
            LogLines.Clear();
        }
    }
}
