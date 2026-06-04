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

    public partial class MoveLearnView : UserControl
    {
        private readonly PPOBot.BotClient _bot;
        private MapBottingSettings _settings;

        public MoveLearnView(PPOBot.BotClient bot)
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
            UpdateAllowListUi(_settings.moveLearnAllowListEnabled);
            var moves = MapBottingSettingsStore.ParseMoveLearnAllowMovesOrdered(_settings.moveLearnAllowMovesCsv);
            LstMoves.ItemsSource = NormalizeMoveList(moves);
            LstMoves.Items.Refresh();
            ApplyToLiveClient();
        }

        private void SaveToStore()
        {
            var list = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            list = NormalizeMoveList(list);
            var s = MapBottingSettingsStore.Normalize(_settings ?? MapBottingSettings.CreateDefault());
            s.moveLearnAllowListEnabled = IsAllowListEnabled();
            s.moveLearnAllowMovesCsv = string.Join("\n", list);
            _settings = s;
            MapBottingSettingsStore.Save(_settings);
            ApplyToLiveClient();
        }

        private bool IsAllowListEnabled()
            => BtnAllowListEnabled != null && string.Equals((BtnAllowListEnabled.Tag as string) ?? "", "on", StringComparison.Ordinal);

        private void UpdateAllowListUi(bool enabled)
        {
            if (BtnAllowListEnabled == null) return;
            BtnAllowListEnabled.Tag = enabled ? "on" : "off";
            BtnAllowListEnabled.Content = enabled ? "Allow-list: ON" : "Allow-list: OFF";
            BtnAllowListEnabled.Background = enabled
                ? new SolidColorBrush(Color.FromRgb(0x2d, 0x5a, 0x3a)) // green-ish
                : new SolidColorBrush(Color.FromRgb(0x4a, 0x22, 0x28)); // red-ish
            BtnAllowListEnabled.Foreground = Brushes.White;
        }

        private void ApplyToLiveClient()
        {
            PboGameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null) return;
            try
            {
                var list = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
                g.MoveLearnAllowListEnabled = IsAllowListEnabled();
                g.SetMoveLearnAllowList(list);
            }
            catch
            {
                // best-effort UI wiring
            }
        }

        private void BtnAllowListEnabled_OnClick(object sender, RoutedEventArgs e)
        {
            bool now = !IsAllowListEnabled();
            UpdateAllowListUi(now);
            ApplyToLiveClient();
        }

        private void BtnAddMove_OnClick(object sender, RoutedEventArgs e)
        {
            var raw = (TxtAddMove.Text ?? "").Trim();
            if (raw.Length == 0) return;

            var existing = (LstMoves.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string>();
            var add = MapBottingSettingsStore.ParseMoveLearnAllowMovesOrdered(raw);
            existing.AddRange(add);
            var list = NormalizeMoveList(existing);
            LstMoves.ItemsSource = list;
            LstMoves.Items.Refresh();
            TxtAddMove.Text = "";
            ApplyToLiveClient();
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
            ApplyToLiveClient();
        }

        private void BtnReload_OnClick(object sender, RoutedEventArgs e) => LoadFromStore();
        private void BtnSave_OnClick(object sender, RoutedEventArgs e) => SaveToStore();

        public void SetAllowListEnabled(bool enabled)
        {
            UpdateAllowListUi(enabled);
            ApplyToLiveClient();
        }

        /// <summary>Pushes the current Move Learn UI (allow toggle + list) to <see cref="PBOProtocol.GameClient"/> after PBO connect/reconnect.</summary>
        public void SyncAllowListToLiveGameClient() => ApplyToLiveClient();
    }
}

