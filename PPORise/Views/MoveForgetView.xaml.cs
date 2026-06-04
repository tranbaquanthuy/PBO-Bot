using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PPORise.Utils;

namespace PPORise
{
    using PboGameClient = global::PBOProtocol.GameClient;

    public partial class MoveForgetView : UserControl
    {
        private readonly PPOBot.BotClient _bot;
        private MapBottingSettings _settings;

        public MoveForgetView(PPOBot.BotClient bot)
        {
            InitializeComponent();
            _bot = bot;
            LoadFromStore();
        }

        private static List<string> NormalizeMoveList(IEnumerable<string> moves)
        {
            var ordered = new List<string>();
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in moves ?? Enumerable.Empty<string>())
            {
                var t = (m ?? "").Trim();
                if (t.Length == 0) continue;
                if (set.Add(t))
                    ordered.Add(t);
            }
            ordered.Sort(StringComparer.OrdinalIgnoreCase);
            return ordered;
        }

        private void LoadFromStore()
        {
            _settings = MapBottingSettingsStore.LoadOrDefaults();
            UpdateForgetListUi(_settings.moveForgetListEnabled);
            var moves = MapBottingSettingsStore.ParseMoveForgetMovesOrdered(_settings.moveForgetMovesCsv);
            LstMoves.ItemsSource = NormalizeMoveList(moves);
            LstMoves.Items.Refresh();
            ApplyCurrentToLiveClient();
        }

        private void SaveToStore()
        {
            var list = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            list = NormalizeMoveList(list);
            var s = MapBottingSettingsStore.Normalize(_settings ?? MapBottingSettings.CreateDefault());
            s.moveForgetListEnabled = IsForgetListEnabled();
            s.moveForgetMovesCsv = string.Join("\n", list);
            _settings = s;
            MapBottingSettingsStore.Save(_settings);
            ApplyCurrentToLiveClient();
        }

        private bool IsForgetListEnabled()
            => BtnForgetListEnabled != null && string.Equals((BtnForgetListEnabled.Tag as string) ?? "", "on", StringComparison.Ordinal);

        private void UpdateForgetListUi(bool enabled)
        {
            if (BtnForgetListEnabled == null) return;
            BtnForgetListEnabled.Tag = enabled ? "on" : "off";
            BtnForgetListEnabled.Content = enabled ? "Forget-list: ON" : "Forget-list: OFF";
            BtnForgetListEnabled.Background = enabled
                ? new SolidColorBrush(Color.FromRgb(0x2d, 0x5a, 0x3a))
                : new SolidColorBrush(Color.FromRgb(0x4a, 0x22, 0x28));
            BtnForgetListEnabled.Foreground = Brushes.White;
        }

        public void ApplyCurrentToLiveClient()
        {
            PboGameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null) return;
            try
            {
                var list = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
                g.MoveLearnForgetListEnabled = IsForgetListEnabled();
                g.SetMoveLearnForgetList(list);
            }
            catch
            {
                // best-effort UI wiring
            }
        }

        private void BtnForgetListEnabled_OnClick(object sender, RoutedEventArgs e)
        {
            bool now = !IsForgetListEnabled();
            UpdateForgetListUi(now);
            ApplyCurrentToLiveClient();
        }

        private void BtnAddMove_OnClick(object sender, RoutedEventArgs e)
        {
            var raw = (TxtAddMove.Text ?? "").Trim();
            if (raw.Length == 0) return;
            var existing = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            var add = MapBottingSettingsStore.ParseMoveForgetMovesOrdered(raw);
            existing.AddRange(add);
            var list = NormalizeMoveList(existing);
            LstMoves.ItemsSource = list;
            LstMoves.Items.Refresh();
            TxtAddMove.Text = "";
            ApplyCurrentToLiveClient();
        }

        private void BtnRemoveSelected_OnClick(object sender, RoutedEventArgs e)
        {
            var selected = (LstMoves.SelectedItem as string) ?? "";
            if (selected.Length == 0) return;
            var existing = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            existing.RemoveAll(s => string.Equals(s, selected, StringComparison.OrdinalIgnoreCase));
            var list = NormalizeMoveList(existing);
            LstMoves.ItemsSource = list;
            LstMoves.Items.Refresh();
            ApplyCurrentToLiveClient();
        }

        private void BtnReload_OnClick(object sender, RoutedEventArgs e) => LoadFromStore();
        private void BtnSave_OnClick(object sender, RoutedEventArgs e) => SaveToStore();
    }
}
