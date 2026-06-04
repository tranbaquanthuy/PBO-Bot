using System;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using PBOProtocol;
using PPOBot;

namespace PPORise
{
    /// <summary>
    /// Map / packet debug: raw <see cref="GameClient.RawPacket"/> and <see cref="GameClient.MapSwitched"/>.
    /// On warp (e.g. stepping off map edge): server sends <c>Swit_Map_Mess</c> (31) with new mapId + spawn world px;
    /// <see cref="GameClient"/> already replies with <c>Map_Load_Comp_Mess</c> (44). Watch for type 48 sync after.
    /// </summary>
    public partial class MapDebugView : UserControl
    {
        /// <summary>When false, do not subscribe to <see cref="GameClient.RawPacket"/> / <see cref="GameClient.MapSwitched"/> (avoids dispatcher work per packet).</summary>
        private const bool WireDebugUiSubscriptionsEnabled = false;

        private readonly BotClient _bot;
        private GameClient _pbo;
        private const int MaxLines = 500;

        public ObservableCollection<string> LogLines { get; } = new ObservableCollection<string>();

        private static readonly int[] MapRelatedTypes = { 4, 5, 31, 43, 44, 45 };

        public MapDebugView(BotClient bot)
        {
            InitializeComponent();
            _bot = bot;
            DataContext = this;
            LogList.ItemsSource = LogLines;
            Loaded += MapDebugView_Loaded;
            Unloaded += MapDebugView_Unloaded;
        }

        private void MapDebugView_Loaded(object sender, RoutedEventArgs e)
        {
            _bot.ClientChanged += Bot_ClientChanged;
            TryAttach();
        }

        private void MapDebugView_Unloaded(object sender, RoutedEventArgs e)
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
                    _pbo.RawPacket += OnRawPacket;
                    _pbo.MapSwitched += OnMapSwitched;
                }
            }
        }

        private void Unattach()
        {
            if (_pbo == null) return;
            _pbo.RawPacket -= OnRawPacket;
            _pbo.MapSwitched -= OnMapSwitched;
            _pbo = null;
        }

        private static bool IsMapRelatedType(int typeId)
        {
            for (int i = 0; i < MapRelatedTypes.Length; i++)
            {
                if (MapRelatedTypes[i] == typeId) return true;
            }
            return false;
        }

        private void OnRawPacket(int typeId, byte[] body)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnRawPacket(typeId, body)));
                return;
            }

            bool mapOnly = ChkMapOnly.IsChecked == true;
            if (mapOnly && !IsMapRelatedType(typeId)) return;

            string name = MessageTypeNames.GetName(typeId);
            int len = body?.Length ?? 0;
            string hex = HexPreview(body, 64);
            AppendLine($"type={typeId} {name}  len={len}  {hex}");
        }

        private void OnMapSwitched(int mapId, int posX, int posY)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnMapSwitched(mapId, posX, posY)));
                return;
            }

            string label = PboMapCatalog.GetMapLabel(mapId);
            int tx = _pbo != null ? _pbo.GetPlayerTileX() : posX;
            int ty = _pbo != null ? _pbo.GetPlayerTileY() : posY;
            AppendLine(">>> MapSwitched (31): " + label + "  mapId=" + mapId + "  tiles (" + tx + ", " + ty + ")  server (" + posX + ", " + posY + ")  — type 44 ack sent; sync (48) may follow");
        }

        private void AppendLine(string line)
        {
            string ts = DateTime.Now.ToString("HH:mm:ss.fff");
            LogLines.Add("[" + ts + "] " + line);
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
