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

    public partial class BattleConfigureView : UserControl
    {
        private readonly PPOBot.BotClient _bot;
        private MapBottingSettings _settings;

        public BattleConfigureView(PPOBot.BotClient bot)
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
                string t = (m ?? "").Trim();
                if (t.Length == 0) continue;
                if (set.Add(t))
                    ordered.Add(t);
            }
            return ordered;
        }

        private bool IsEnabledFlag()
            => BtnPriorityEnabled != null && string.Equals((BtnPriorityEnabled.Tag as string) ?? "", "on", StringComparison.Ordinal);

        private void UpdateEnabledUi(bool enabled)
        {
            if (BtnPriorityEnabled == null) return;
            BtnPriorityEnabled.Tag = enabled ? "on" : "off";
            BtnPriorityEnabled.Content = enabled ? "Priority: ON" : "Priority: OFF";
            BtnPriorityEnabled.Background = enabled
                ? new SolidColorBrush(Color.FromRgb(0x2d, 0x5a, 0x3a))
                : new SolidColorBrush(Color.FromRgb(0x4a, 0x22, 0x28));
            BtnPriorityEnabled.Foreground = Brushes.White;
        }

        private void LoadFromStore()
        {
            _settings = MapBottingSettingsStore.LoadOrDefaults();
            UpdateEnabledUi(_settings.battlePriorityMovesEnabled);
            var moves = MapBottingSettingsStore.ParseBattlePriorityMovesOrdered(_settings.battlePriorityMovesCsv);
            LstMoves.ItemsSource = NormalizeMoveList(moves);
            LstMoves.Items.Refresh();
            ApplyCurrentToLiveClient();
        }

        private void SaveToStore()
        {
            var list = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            list = NormalizeMoveList(list);
            var s = MapBottingSettingsStore.Normalize(_settings ?? MapBottingSettings.CreateDefault());
            s.battlePriorityMovesEnabled = IsEnabledFlag();
            s.battlePriorityMovesCsv = string.Join("\n", list);
            _settings = s;
            MapBottingSettingsStore.Save(_settings);
            ApplyCurrentToLiveClient();
        }

        public void ApplyCurrentToLiveClient()
        {
            PboGameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null) return;
            try
            {
                var list = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
                g.BattlePriorityMovesEnabled = IsEnabledFlag();
                g.SetBattlePriorityMoves(list);
            }
            catch
            {
                // best-effort
            }
        }

        private void BtnPriorityEnabled_OnClick(object sender, RoutedEventArgs e)
        {
            bool now = !IsEnabledFlag();
            UpdateEnabledUi(now);
            ApplyCurrentToLiveClient();
        }

        private void BtnAddMove_OnClick(object sender, RoutedEventArgs e)
        {
            string raw = (TxtAddMove.Text ?? "").Trim();
            if (raw.Length == 0) return;
            var existing = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            existing.AddRange(MapBottingSettingsStore.ParseBattlePriorityMovesOrdered(raw));
            LstMoves.ItemsSource = NormalizeMoveList(existing);
            LstMoves.Items.Refresh();
            TxtAddMove.Text = "";
            ApplyCurrentToLiveClient();
        }

        private void BtnRemoveSelected_OnClick(object sender, RoutedEventArgs e)
        {
            string selected = (LstMoves.SelectedItem as string) ?? "";
            if (selected.Length == 0) return;
            var existing = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            existing.RemoveAll(x => string.Equals(x, selected, StringComparison.OrdinalIgnoreCase));
            LstMoves.ItemsSource = existing;
            LstMoves.Items.Refresh();
            ApplyCurrentToLiveClient();
        }

        private void BtnMoveUp_OnClick(object sender, RoutedEventArgs e)
        {
            int idx = LstMoves.SelectedIndex;
            if (idx <= 0) return;
            var list = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            if (idx >= list.Count) return;
            string t = list[idx - 1];
            list[idx - 1] = list[idx];
            list[idx] = t;
            LstMoves.ItemsSource = list;
            LstMoves.Items.Refresh();
            LstMoves.SelectedIndex = idx - 1;
            ApplyCurrentToLiveClient();
        }

        private void BtnMoveDown_OnClick(object sender, RoutedEventArgs e)
        {
            int idx = LstMoves.SelectedIndex;
            var list = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            if (idx < 0 || idx >= list.Count - 1) return;
            string t = list[idx + 1];
            list[idx + 1] = list[idx];
            list[idx] = t;
            LstMoves.ItemsSource = list;
            LstMoves.Items.Refresh();
            LstMoves.SelectedIndex = idx + 1;
            ApplyCurrentToLiveClient();
        }

        private void BtnReload_OnClick(object sender, RoutedEventArgs e) => LoadFromStore();
        private void BtnSave_OnClick(object sender, RoutedEventArgs e) => SaveToStore();
    }
}
