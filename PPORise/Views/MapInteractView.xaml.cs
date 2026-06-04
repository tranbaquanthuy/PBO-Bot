using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using PPORise.Utils;
using PBOProtocol;
using PPOBot;

namespace PPORise
{
    public partial class MapInteractView : UserControl
    {
        private readonly BotClient _bot;
        private GameClient _pbo;
        private readonly DispatcherTimer _handleBattleAutoTimer;
        private int _moveDelayMs = 500;
        private int _grindRectX1 = 66, _grindRectY1 = 7, _grindRectX2 = 69, _grindRectY2 = 9;
        private Action _postVictoryCooldownHandler;
        private int _grindRectSyncEveryNSteps = 4;

        /// <summary>Last manual arrow direction — <see cref="BtnSyncNow_OnClick"/> repeats extended map+sync in this direction (was hardcoded Up).</summary>
        private GameDirection _lastManualMoveDirection = GameDirection.Up;
        private MapBottingSettings _mapBottingSettings = MapBottingSettings.CreateDefault();
        private HashSet<int> _catchDexIds = new HashSet<int>();
        private string _routePresetId = "route_204";
        private bool _healTripUseTeamMinusOne = true;
        private int _manualHealTripMinFainted = 2;
        private CancellationTokenSource _bottingCts;
        private Task _bottingTask;
        private readonly Random _routeRectRandom = new Random();
        private readonly SemaphoreSlim _martChestOpenGate = new SemaphoreSlim(1, 1);

        private const int EasterChestBronzeItemId = 880;
        private const int EasterChestSilverItemId = 881;
        private const int EasterChestGoldItemId = 882;
        /// <summary>When true, we already sent a shiny ball and are waiting for server catch result.</summary>
        private bool _shinyCatchWaiting;

        /// <summary>Number of shiny-ball throws attempted this encounter.</summary>
        private int _shinyCatchAttempts;

        /// <summary>Max shiny-ball throws before giving up and attacking (safety against infinite loops).</summary>
        private const int MaxShinyCatchAttempts = 20;
        /// <summary>One diagnostic block per wild for attack/skip vs ball choice (<see cref="TrySendHandleBattleOrItem"/>).</summary>
        private bool _catchDbgEmittedThisWildBattle;
        private bool _catchDbgShinyWaitLogged;
        private static readonly uint CatchDbgArgb = 0xFF6B9EB8;

        /// <summary>Verbose map/catch/NPC UI lines — call sites omitted in non-DEBUG builds.</summary>
        [Conditional("DEBUG")]
        private void LogMapDiagnostics(string message)
        {
            _bot.C_LogMessage(message, CatchDbgArgb);
        }

        private const int MinimapTilePx = 40;
        private const int MinimapGridW = 9;
        private const int MinimapGridH = 9;

        private static readonly Brush BrushTileUnknown = FreezeBrush(0x28, 0x2b, 0x32);
        private static readonly Brush BrushWalkable = FreezeBrush(0x2d, 0x5a, 0x3a);
        /// <summary>CollisionMain — full tile block (walls, red collision rects).</summary>
        private static readonly Brush BrushBlocked = FreezeBrush(0x4a, 0x22, 0x28);
        /// <summary>LedgeDown / LedgeLeft — thin ledge line (between rectangles), not CollisionMain.</summary>
        private static readonly Brush BrushLedge = FreezeBrush(0xb8, 0x6a, 0x2a);
        private static readonly Brush BrushPlayer = FreezeBrush(0xd4, 0xa0, 0x1a);
        /// <summary>NPC standing tile (from map <c>npcId</c> objects) — distinct from walk/ledge/block.</summary>
        private static readonly Brush BrushNpcCell = FreezeBrush(0x5c, 0x3d, 0x7a);
        private static readonly Brush BrushTileStroke = FreezeBrush(0x34, 0x3a, 0x44);
        private static readonly Brush BrushNpcOutline = FreezeBrush(0xe8, 0xa8, 0xff);
        private static readonly Brush BrushPlayerRing = FreezeBrush(0xff, 0xe8, 0x8a);

        private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }

        private int GetCurrentPartySize()
        {
            lock (_bot)
            {
                var pg = _bot.PboGame;
                if (pg != null && pg.IsLoggedIn && pg.Party != null)
                    return pg.Party.Count;
            }
            return 0;
        }

        private int GetEffectiveHealTrip()
        {
            if (_healTripUseTeamMinusOne)
            {
                int n = GetCurrentPartySize();
                int autoTrip = n - 1;
                if (autoTrip < 1) autoTrip = 1;
                if (autoTrip > 6) autoTrip = 6;
                return autoTrip;
            }
            int manual = _mapBottingSettings != null ? _mapBottingSettings.healTripMinFaintedCount : 2;
            if (!int.TryParse(TxtHealTripMinFainted.Text?.Trim(), out manual))
                manual = _mapBottingSettings != null ? _mapBottingSettings.healTripMinFaintedCount : 2;
            if (manual < 1) manual = 1;
            if (manual > 6) manual = 6;
            return manual;
        }

        private void RefreshHealTripModeUi()
        {
            int teamSize = GetCurrentPartySize();
            bool canAuto = teamSize > 1;
            if (!canAuto)
                _healTripUseTeamMinusOne = false;

            TxtHealTripMinFainted.IsEnabled = !_healTripUseTeamMinusOne;
            BtnSetHealTripMinFainted.IsEnabled = !_healTripUseTeamMinusOne;

            if (BtnHealTripTeamMinusOne != null)
            {
                BtnHealTripTeamMinusOne.IsEnabled = canAuto;
                if (!canAuto)
                    BtnHealTripTeamMinusOne.Content = "Auto: team-1 (N/A)";
                else
                    BtnHealTripTeamMinusOne.Content = _healTripUseTeamMinusOne
                        ? ("Auto: team-1 (ON) n=" + teamSize + " → " + GetEffectiveHealTrip())
                        : "Auto: team-1 (OFF)";
            }

            if (_healTripUseTeamMinusOne)
                TxtHealTripMinFainted.Text = GetEffectiveHealTrip().ToString();
            else
                TxtHealTripMinFainted.Text = _manualHealTripMinFainted.ToString();
        }

        /// <summary>Pushes <see cref="_mapBottingSettings"/> into backing fields and text boxes.</summary>
        private void ApplyMapBottingSettingsToUi()
        {
            _mapBottingSettings = MapBottingSettingsStore.Normalize(_mapBottingSettings ?? MapBottingSettings.CreateDefault());
            var s = _mapBottingSettings;
            _moveDelayMs = s.moveDelayMs;
            _grindRectX1 = s.grindRectX1;
            _grindRectY1 = s.grindRectY1;
            _grindRectX2 = s.grindRectX2;
            _grindRectY2 = s.grindRectY2;
            _grindRectSyncEveryNSteps = s.grindRectSyncEveryNSteps;
            _routePresetId = string.IsNullOrWhiteSpace(s.routePresetId) ? "route_204" : s.routePresetId;
            _healTripUseTeamMinusOne = s.healTripUseTeamMinusOne;
            _manualHealTripMinFainted = s.healTripMinFaintedCount;

            TxtMoveDelayMs.Text = s.moveDelayMs.ToString();
            TxtSyncSteps.Text = s.movementSyncEveryNSteps.ToString();
            TxtExtSyncMinMs.Text = s.extendedMovementMinIntervalMs.ToString();
            TxtExtStuckSyncSec.Text = s.extendedSyncOnlyAfterStuckSeconds.ToString();
            if (ToggleExtendedMapSync != null)
                ToggleExtendedMapSync.IsChecked = s.extendedMapSyncMovement;
            TxtGrindRectX1.Text = s.grindRectX1.ToString();
            TxtGrindRectY1.Text = s.grindRectY1.ToString();
            TxtGrindRectX2.Text = s.grindRectX2.ToString();
            TxtGrindRectY2.Text = s.grindRectY2.ToString();
            TxtGrindRectSyncSteps.Text = s.grindRectSyncEveryNSteps.ToString();
            TxtHealTripMinFainted.Text = s.healTripMinFaintedCount.ToString();
            ToggleCatchShiny.IsChecked = s.catchShinyWild;
            if (ToggleCatchSpecialForm != null)
                ToggleCatchSpecialForm.IsChecked = s.catchSpecialFormWild;
            TxtShinyBallBagSlot.Text = s.shinyBallBagSlot.ToString();
            TxtCatchDexIds.Text = s.catchWildDexIdsCsv ?? "";
            _catchDexIds = ParseCatchDexIds(TxtCatchDexIds.Text, out string normalizedDexCsv);
            TxtCatchDexIds.Text = normalizedDexCsv;

            // Route preset combo and botting label.
            if (CmbRoutePreset != null)
            {
                foreach (ComboBoxItem item in CmbRoutePreset.Items)
                {
                    if ((item.Tag as string) == _routePresetId)
                    {
                        CmbRoutePreset.SelectedItem = item;
                        break;
                    }
                }
            }
            UpdateBottingToggleLabel();
            RefreshHealTripModeUi();
        }

        /// <summary>Reads the map-tab controls, updates <see cref="_mapBottingSettings"/>, saves JSON, reapplies sync steps to a connected <see cref="GameClient"/>.</summary>
        private void PersistMapBottingSettingsFromUi()
        {
            // Catch toggles can fire Checked during InitializeComponent before the grind rect row is wired.
            if (TxtGrindRectX1 == null)
                return;

            if (_mapBottingSettings == null)
                _mapBottingSettings = MapBottingSettingsStore.LoadOrDefaults();

            int md = _moveDelayMs;
            if (int.TryParse(TxtMoveDelayMs.Text?.Trim(), out int mdTxt))
                md = mdTxt;

            int sync = _mapBottingSettings.movementSyncEveryNSteps;
            if (int.TryParse(TxtSyncSteps.Text?.Trim(), out int syncTxt))
                sync = syncTxt;

            int extSyncMs = _mapBottingSettings.extendedMovementMinIntervalMs;
            if (int.TryParse(TxtExtSyncMinMs.Text?.Trim(), out int extMsTxt))
                extSyncMs = extMsTxt;

            int stuckSyncSec = _mapBottingSettings.extendedSyncOnlyAfterStuckSeconds;
            if (int.TryParse(TxtExtStuckSyncSec.Text?.Trim(), out int stuckTxt))
                stuckSyncSec = stuckTxt;

            int x1 = _grindRectX1, y1 = _grindRectY1, x2 = _grindRectX2, y2 = _grindRectY2;
            if (int.TryParse(TxtGrindRectX1.Text?.Trim(), out int tx1)) x1 = tx1;
            if (int.TryParse(TxtGrindRectY1.Text?.Trim(), out int ty1)) y1 = ty1;
            if (int.TryParse(TxtGrindRectX2.Text?.Trim(), out int tx2)) x2 = tx2;
            if (int.TryParse(TxtGrindRectY2.Text?.Trim(), out int ty2)) y2 = ty2;

            int rSync = _grindRectSyncEveryNSteps;
            if (int.TryParse(TxtGrindRectSyncSteps.Text?.Trim(), out int rsTxt))
                rSync = rsTxt;

            int healN = _mapBottingSettings.healTripMinFaintedCount;
            if (int.TryParse(TxtHealTripMinFainted.Text?.Trim(), out int healTxt))
                healN = healTxt;
            if (_healTripUseTeamMinusOne)
                healN = _manualHealTripMinFainted;
            else
                _manualHealTripMinFainted = healN;

            int ballSlot = _mapBottingSettings.shinyBallBagSlot;
            if (int.TryParse(TxtShinyBallBagSlot.Text?.Trim(), out int bsTxt))
                ballSlot = bsTxt;

            string catchDexCsv = TxtCatchDexIds?.Text ?? string.Empty;
            _catchDexIds = ParseCatchDexIds(catchDexCsv, out string normalizedDexCsv);

            var prev = MapBottingSettingsStore.Normalize(_mapBottingSettings);
            _mapBottingSettings = MapBottingSettingsStore.Normalize(new MapBottingSettings
            {
                moveDelayMs = md,
                movementSyncEveryNSteps = sync,
                extendedMapSyncMovement = ToggleExtendedMapSync != null
                    ? ToggleExtendedMapSync.IsChecked == true
                    : prev.extendedMapSyncMovement,
                extendedMovementMinIntervalMs = extSyncMs,
                extendedSyncOnlyAfterStuckSeconds = stuckSyncSec,
                movementPacketsMinSpacingMs = prev.movementPacketsMinSpacingMs,
                grindRectX1 = x1,
                grindRectY1 = y1,
                grindRectX2 = x2,
                grindRectY2 = y2,
                grindRectSyncEveryNSteps = rSync,
                healTripMinFaintedCount = healN,
                healTripUseTeamMinusOne = _healTripUseTeamMinusOne,
                catchShinyWild = ToggleCatchShiny.IsChecked == true,
                catchSpecialFormWild = ToggleCatchSpecialForm == null
                    ? prev.catchSpecialFormWild
                    : ToggleCatchSpecialForm.IsChecked == true,
                shinyBallBagSlot = ballSlot,
                catchWildDexIdsCsv = normalizedDexCsv,
                moveLearnAllowListEnabled = prev.moveLearnAllowListEnabled,
                moveLearnAllowMovesCsv = prev.moveLearnAllowMovesCsv,
                moveForgetListEnabled = prev.moveForgetListEnabled,
                moveForgetMovesCsv = prev.moveForgetMovesCsv,
                battlePriorityMovesEnabled = prev.battlePriorityMovesEnabled,
                battlePriorityMovesCsv = prev.battlePriorityMovesCsv,
                routePresetId = _routePresetId,
                useEscapeRopeOnHealTrip = prev.useEscapeRopeOnHealTrip,
                settingsSchemaVersion = Math.Max(prev.settingsSchemaVersion, MapBottingSettingsStore.CurrentSettingsSchemaVersion)
            });
            MapBottingSettingsStore.Save(_mapBottingSettings);
            lock (_bot)
            {
                if (_bot.PboGame != null && _bot.PboGame.IsLoggedIn)
                {
                    _bot.PboGame.MovementSyncEveryNSteps = _mapBottingSettings.movementSyncEveryNSteps;
                    _bot.PboGame.ExtendedMapSyncMovementEnabled = _mapBottingSettings.extendedMapSyncMovement;
                    _bot.PboGame.ExtendedMovementMinIntervalMs = _mapBottingSettings.extendedMovementMinIntervalMs;
                    _bot.PboGame.ExtendedSyncOnlyAfterStuckSeconds = _mapBottingSettings.extendedSyncOnlyAfterStuckSeconds;
                }
            }
            ApplyMapBottingSettingsToUi();
        }

        private static HashSet<int> ParseCatchDexIds(string text, out string normalizedCsv)
        {
            List<int> ordered = MapBottingSettingsStore.ParseCatchWildDexIdsOrdered(text);
            normalizedCsv = string.Join(",", ordered);
            return new HashSet<int>(ordered);
        }

        public MapInteractView(BotClient bot)
        {
            InitializeComponent();
            _bot = bot;
            _handleBattleAutoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(850) };
            _handleBattleAutoTimer.Tick += HandleBattleAutoTimer_OnTick;
            Loaded += MapInteractView_Loaded;
            Unloaded += MapInteractView_Unloaded;
        }

        /// <summary>Turns on Handle battle and Botting when a PBO session is already logged in.</summary>
        public void EnableAutomationIfPboLoggedIn()
        {
            lock (_bot)
            {
                if (_bot.PboGame == null || !_bot.PboGame.IsLoggedIn)
                    return;
                // Default route preset on auto-start for multi-account runs.
                var name = _bot.Account?.Name ?? "";
                if (!string.IsNullOrWhiteSpace(name))
                {
                    // Use Route 204 by default for multi-account runs.
                    string desiredPreset = "route_204";
                    if (_routePresetId != desiredPreset)
                    {
                        _routePresetId = desiredPreset;
                        ApplyRoutePresetDefaults(_routePresetId);
                        UpdateBottingToggleLabel();
                        // Persist preset so UI / future sessions stay consistent.
                        PersistMapBottingSettingsFromUi();
                    }
                }
                // On login/reconnect, default this mode to ON (if team supports it).
                _healTripUseTeamMinusOne = true;
            }

            RefreshHealTripModeUi();
            PersistMapBottingSettingsFromUi();

            if (ToggleHandleBattle.IsChecked != true)
                ToggleHandleBattle.IsChecked = true;
            if (ToggleBotting.IsChecked != true)
                ToggleBotting.IsChecked = true;
        }

        private void UpdateBottingToggleLabel()
        {
            if (ToggleBotting == null)
                return;
            string label;
            switch (_routePresetId)
            {
                case "heal505_event":
                    label = "Botting (Easter Island #1)";
                    break;
                case "easter_island_4":
                    label = "Botting (Easter Island #4)";
                    break;
                case "route_204":
                    label = "Botting (Route 204)";
                    break;
                case "heal505_506":
                    label = "Botting (heal → 505→506 route)";
                    break;
                default:
                    label = "Botting (heal → 505→501 route)";
                    break;
            }
            ToggleBotting.Content = label;
        }

        private void ApplyRoutePresetDefaults(string presetId)
        {
            switch (presetId)
            {
                case "heal505_event":
                    // Event chain destination map (1000001) grind area.
                    _grindRectX1 = 29;
                    _grindRectY1 = 24;
                    _grindRectX2 = 30;
                    _grindRectY2 = 24;
                    break;
                case "easter_island_4":
                    // Easter Island #4 spawn/grind line on map 1000004.
                    _grindRectX1 = 31;
                    _grindRectY1 = 30;
                    _grindRectX2 = 31;
                    _grindRectY2 = 29;
                    break;
                case "heal505_506":
                    // Default rectangle for 506 route; login flow randomizes between configured presets.
                    _grindRectX1 = 19;
                    _grindRectY1 = 29;
                    _grindRectX2 = 20;
                    _grindRectY2 = 29;
                    break;
                case "route_204":
                    // Placeholder rectangle until dedicated Route 204 logic is implemented.
                    _grindRectX1 = 66;
                    _grindRectY1 = 7;
                    _grindRectX2 = 69;
                    _grindRectY2 = 9;
                    break;
                default:
                    // Existing 501 grass rectangle (current nurse grind route).
                    _grindRectX1 = 66;
                    _grindRectY1 = 7;
                    _grindRectX2 = 69;
                    _grindRectY2 = 9;
                    break;
            }

            TxtGrindRectX1.Text = _grindRectX1.ToString();
            TxtGrindRectY1.Text = _grindRectY1.ToString();
            TxtGrindRectX2.Text = _grindRectX2.ToString();
            TxtGrindRectY2.Text = _grindRectY2.ToString();
        }

        /// <summary>For route <c>heal505_506</c>, pick one of three configured grind rectangles on login.</summary>
        private void ApplyRandom506LoginRect()
        {
            // User-configured 506 route: keep a single fixed grind rect so botting is deterministic.
            _grindRectX1 = 19; _grindRectY1 = 29; _grindRectX2 = 20; _grindRectY2 = 29;

            TxtGrindRectX1.Text = _grindRectX1.ToString();
            TxtGrindRectY1.Text = _grindRectY1.ToString();
            TxtGrindRectX2.Text = _grindRectX2.ToString();
            TxtGrindRectY2.Text = _grindRectY2.ToString();
            _bot.C_LogMessage("[Route506] Login random grind rect: (" + _grindRectX1 + "," + _grindRectY1 + ")-(" + _grindRectX2 + "," + _grindRectY2 + ")", CatchDbgArgb);
        }

        private void CmbRoutePreset_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(CmbRoutePreset.SelectedItem is ComboBoxItem item))
                return;
            string id = item.Tag as string;
            if (string.IsNullOrWhiteSpace(id))
                return;
            _routePresetId = id;
            ApplyRoutePresetDefaults(_routePresetId);
            UpdateBottingToggleLabel();
            PersistMapBottingSettingsFromUi();
        }

        private void MapInteractView_Loaded(object sender, RoutedEventArgs e)
        {
            _bot.ClientChanged += Bot_ClientChanged;
            _bot.StateChanged += Bot_StateChanged;
            _mapBottingSettings = MapBottingSettingsStore.LoadOrDefaults();
            ApplyMapBottingSettingsToUi();
            TryAttach();
            UpdateManualMoveUi();
        }

        private void MapInteractView_Unloaded(object sender, RoutedEventArgs e)
        {
            _handleBattleAutoTimer.Stop();
            _bottingCts?.Cancel();
            _bot.ClientChanged -= Bot_ClientChanged;
            _bot.StateChanged -= Bot_StateChanged;
            Unattach();
        }

        private void Bot_StateChanged(BotClient.State s)
        {
            if (s == BotClient.State.Started)
            {
                _bottingCts?.Cancel();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // For legacy Game (PPO scripts), starting a script should turn nurse-grind Botting off.
                    // For PBO-only sessions (_bot.Game == null), keep Botting state so auto-reconnect can restore it.
                    if (_bot.Game != null && _bot.Game.IsConnected && ToggleBotting.IsChecked == true)
                        ToggleBotting.IsChecked = false;
                    UpdateManualMoveUi();
                }));
            }
            else
                Dispatcher.BeginInvoke(new Action(UpdateManualMoveUi));
        }

        private void Bot_ClientChanged()
        {
            Dispatcher.BeginInvoke(new Action(TryAttach));
        }

        private void TryAttach()
        {
            lock (_bot)
            {
                // Avoid (null == null) early-return: that skipped UpdateMapStateUi after logout, leaving stale [battle] / buttons.
                if (_bot.PboGame != null && ReferenceEquals(_bot.PboGame, _pbo)) return;
                Unattach();
                _pbo = _bot.PboGame;
                if (_pbo == null)
                {
                    _bottingCts?.Cancel();
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        ToggleBotting.IsChecked = false;
                        ApplyMapBottingSettingsToUi();
                        TxtBattleWonDelayMs.Text = "500";
                        UpdateManualMoveUi();
                    }));
                }
                if (_pbo != null)
                {
                    bool restoreMapAutomation = _bot.TryConsumePboReconnectMapAutomationRestore();
                    _mapBottingSettings = MapBottingSettingsStore.Normalize(_mapBottingSettings ?? MapBottingSettings.CreateDefault());
                    _pbo.MovementSyncEveryNSteps = _mapBottingSettings.movementSyncEveryNSteps;
                    _pbo.ExtendedMapSyncMovementEnabled = _mapBottingSettings.extendedMapSyncMovement;
                    _pbo.ExtendedMovementMinIntervalMs = _mapBottingSettings.extendedMovementMinIntervalMs;
                    _pbo.ExtendedSyncOnlyAfterStuckSeconds = _mapBottingSettings.extendedSyncOnlyAfterStuckSeconds;
                    int winDelay = _pbo.BattleWonMovementDelayMs;
                    GameClient pboRef = _pbo;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        TxtSyncSteps.Text = pboRef.MovementSyncEveryNSteps.ToString();
                        TxtBattleWonDelayMs.Text = winDelay.ToString();
                        if (restoreMapAutomation)
                        {
                            if (ToggleHandleBattle.IsChecked != true)
                                ToggleHandleBattle.IsChecked = true;
                            if (ToggleBotting.IsChecked != true)
                                ToggleBotting.IsChecked = true;
                        }
                        UpdateMapStateUi();
                    }));
                    _postVictoryCooldownHandler = () => Dispatcher.BeginInvoke(new Action(UpdateManualMoveUi));
                    _pbo.PostBattleVictoryMovementCooldownEnded += _postVictoryCooldownHandler;
                    _pbo.MapSwitched += OnMapSwitched;
                    _pbo.PlayerMoved += OnPlayerMoved;
                    _pbo.LoginSuccess += OnLoginSuccess;
                    _pbo.BattleStarted += OnBattleStarted;
                    _pbo.BattleWon += OnPboBattleWon;
                    _pbo.BattleLost += OnBattleStateMaybeChanged;
                    _pbo.BattleTied += OnBattleStateMaybeChanged;
                    _pbo.BattleForceEnded += OnBattleStateMaybeChanged;
                    _pbo.PlayerStateUpdated += OnPlayerStateUpdated;
                    _pbo.WildPokemonCatchFailed += OnWildPokemonCatchFailed;
                    _pbo.FaintSwitchRequired += OnPboFaintSwitchRequired;
                    _pbo.ShowdownActionRequested += OnShowdownActionRequested;
                    _pbo.ShowdownForceSwitchRequested += OnShowdownForceSwitchRequested;
                }
            }
            if (_pbo == null)
                UpdateMapStateUi();
        }

        private void Unattach()
        {
            if (_pbo == null) return;
            if (_postVictoryCooldownHandler != null)
            {
                _pbo.PostBattleVictoryMovementCooldownEnded -= _postVictoryCooldownHandler;
                _postVictoryCooldownHandler = null;
            }
            _pbo.MapSwitched -= OnMapSwitched;
            _pbo.PlayerMoved -= OnPlayerMoved;
            _pbo.LoginSuccess -= OnLoginSuccess;
            _pbo.BattleStarted -= OnBattleStarted;
            _pbo.BattleWon -= OnPboBattleWon;
            _pbo.BattleLost -= OnBattleStateMaybeChanged;
            _pbo.BattleTied -= OnBattleStateMaybeChanged;
            _pbo.BattleForceEnded -= OnBattleStateMaybeChanged;
            _pbo.PlayerStateUpdated -= OnPlayerStateUpdated;
            _pbo.WildPokemonCatchFailed -= OnWildPokemonCatchFailed;
            _pbo.FaintSwitchRequired -= OnPboFaintSwitchRequired;
            _pbo.ShowdownActionRequested -= OnShowdownActionRequested;
            _pbo.ShowdownForceSwitchRequested -= OnShowdownForceSwitchRequested;
            _pbo = null;
        }

        private void OnPboFaintSwitchRequired()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnPboFaintSwitchRequired));
                return;
            }

            if (ToggleHandleBattle.IsChecked != true || !CanHandleBattle())
                return;

            GameClient g;
            lock (_bot)
                g = _bot.PboGame;
            if (g == null || !g.IsInBattle)
                return;
            if (!g.TryGetFaintSwitchPartyListIndex(out int idx))
                return;
            g.SendFaintSwitch(idx);
        }

        private void OnWildPokemonCatchFailed(int pokeballId)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnWildPokemonCatchFailed(pokeballId)));
                return;
            }

            if (ToggleCatchShiny.IsChecked != true)
                return;

            _shinyCatchWaiting = false;
            _shinyCatchAttempts++;
            LogCatchDbg("shiny: catch failed (ball itemId=" + pokeballId + "), attempts=" + _shinyCatchAttempts + "/" + MaxShinyCatchAttempts);
            TrySendHandleBattleOrItem();
            UpdateManualMoveUi();
        }

        private void OnPlayerStateUpdated()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnPlayerStateUpdated));
                return;
            }

            UpdateManualMoveUi();
            UpdateMapStateUi();
        }

        private void OnBattleStateMaybeChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnBattleStateMaybeChanged));
                return;
            }

            // UpdateMapStateUi ends with UpdateManualMoveUi — refreshes [battle] + Handle battle enable.
            UpdateMapStateUi();
        }

        private void OnPboBattleWon(bool wasWild)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPboBattleWon(wasWild)));
                return;
            }
            UpdateMapStateUi();
        }

        private void OnBattleStarted(bool isWild)
        {
            if (isWild)
            {
                _shinyCatchWaiting = false;
                _shinyCatchAttempts = 0;
                _catchDbgEmittedThisWildBattle = false;
                _catchDbgShinyWaitLogged = false;
                Dispatcher.BeginInvoke(new Action(LogWildEncounterCatchConfigSnapshot));
            }
            OnBattleStateMaybeChanged();
        }

        /// <summary>
        /// Called (on the TCP packet thread) when the V2 Showdown server sends ACTION_REQUEST.
        /// Selects the best move for each requested slot and sends ACTION_RESPONSE immediately.
        /// Falls through silently if "Handle Battle" toggle is off.
        /// </summary>
        private void OnShowdownActionRequested(
            long battleId,
            List<(byte[] SlotRef, List<int> MoveIds, List<string> MoveNames, List<int> MovePps)> slots)
        {
            GameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null) return;

            // Respect the "Handle Battle" toggle — if off, do nothing (server will time out and auto-pick).
            // We intentionally do NOT check Dispatcher here; this handler runs on the TCP thread and
            // SendSdActionResponse is thread-safe (it just calls _conn.Send).
            bool handleOn;
            try
            {
                // Reading a WPF DependencyProperty from a background thread is unsafe; marshal to UI thread.
                handleOn = (bool)Dispatcher.Invoke(new Func<bool>(() => ToggleHandleBattle.IsChecked == true));
            }
            catch
            {
                handleOn = false;
            }
            if (!handleOn) return;

            // Gen9 Showdown wild: <see cref="TrySendHandleBattleOrItem"/> intentionally skips SD battles, so
            // without this branch we only ever ACTION_RESPONSE with attacks — shinies / route catch list never throw balls.
            (bool throwBall, int ballItemId, bool holdSdOnly) sdCatch;
            try
            {
                sdCatch = Dispatcher.Invoke(new Func<(bool throwBall, int ballItemId, bool holdSdOnly)>(() =>
                {
                    bool scriptStartedNow;
                    lock (_bot)
                        scriptStartedNow = _bot.Running == BotClient.State.Started;
                    if (ToggleHandleBattle.IsChecked != true || g == null || !g.IsLoggedIn || !g.IsInBattle || scriptStartedNow)
                        return (false, 0, false);

                    if (TxtCatchDexIds != null)
                        _catchDexIds = ParseCatchDexIds(TxtCatchDexIds.Text, out _);

                    int ballId = ResolveConfiguredBallItemId();
                    int ballQty = g.GetInventoryItemQuantity(ballId);
                    int wildDex = g.CurrentWildDexId;
                    bool inCatchList = wildDex > 0 && _catchDexIds.Contains(wildDex);
                    bool e5AsDex = g.AutoCatchE5StyleShowdownWilds && g.IsWildShowdownE5StyleSpeciesWild();
                    bool treatCatchListDex = inCatchList || e5AsDex;
                    bool shinyOrAlpha = g.LastWildBattleEnemyIsShiny || g.LastWildBattleEnemyIsAlpha;
                    bool catchShiny = ToggleCatchShiny.IsChecked == true;

                    if (catchShiny && shinyOrAlpha)
                    {
                        if (_shinyCatchWaiting)
                        {
                            if (!_catchDbgShinyWaitLogged)
                            {
                                LogCatchDbg("SD wild: shiny/alpha ball sent — hold ACTION_RESPONSE until catch result");
                                _catchDbgShinyWaitLogged = true;
                            }
                            return (false, 0, true);
                        }
                        if (_shinyCatchAttempts >= MaxShinyCatchAttempts)
                            return (false, 0, false);
                        if (ballQty <= 0)
                        {
                            if (!_catchDbgEmittedThisWildBattle)
                            {
                                LogCatchDbg("SD wild: shiny/alpha but ball itemId=" + ballId + " bagQty=0 — ACTION_RESPONSE attack");
                                _catchDbgEmittedThisWildBattle = true;
                            }
                            return (false, 0, false);
                        }
                        if (!_catchDbgEmittedThisWildBattle)
                        {
                            LogCatchDbg("SD wild: → SendBattleItem (shiny/alpha) itemId=" + ballId + " bagQty=" + ballQty
                                        + " wildDex=" + wildDex + " attempt=" + (_shinyCatchAttempts + 1) + "/" + MaxShinyCatchAttempts);
                            _catchDbgEmittedThisWildBattle = true;
                        }
                        _shinyCatchWaiting = true;
                        return (true, ballId, false);
                    }

                    bool catchAltForm = IsCatchSpecialFormWildEnabled()
                        && g.IsWildShowdownAlternateFormOpponent()
                        && !g.LastWildBattleEnemyIsShiny
                        && !g.LastWildBattleEnemyIsAlpha;
                    if (catchAltForm)
                    {
                        if (ballQty <= 0)
                        {
                            if (!_catchDbgEmittedThisWildBattle)
                            {
                                LogCatchDbg("SD wild: Showdown alt form (sdForm=" + g.LastWildOpponentShowdownFormIndex
                                    + " sdSpecies=" + (g.LastWildOpponentShowdownSpeciesKey ?? "?")
                                    + ") but ball itemId=" + ballId + " bagQty=0 — attack");
                                _catchDbgEmittedThisWildBattle = true;
                            }
                            return (false, 0, false);
                        }
                        if (!_catchDbgEmittedThisWildBattle)
                        {
                            LogCatchDbg("SD wild: → SendBattleItem (Showdown alt form sdForm=" + g.LastWildOpponentShowdownFormIndex
                                + " sdSpecies=" + (g.LastWildOpponentShowdownSpeciesKey ?? "?") + ") itemId="
                                + ballId + " bagQty=" + ballQty + " wildDex=" + wildDex);
                            _catchDbgEmittedThisWildBattle = true;
                        }
                        return (true, ballId, false);
                    }

                    if (wildDex > 0 && treatCatchListDex)
                    {
                        if (ballQty <= 0)
                        {
                            if (!_catchDbgEmittedThisWildBattle)
                            {
                                LogCatchDbg("SD wild: dex " + wildDex + (e5AsDex && !inCatchList ? " (e5-style auto as catch-list)" : " in catch list")
                                    + " but ball itemId=" + ballId + " bagQty=0 — attack");
                                _catchDbgEmittedThisWildBattle = true;
                            }
                            return (false, 0, false);
                        }
                        if (!_catchDbgEmittedThisWildBattle)
                        {
                            LogCatchDbg("SD wild: → SendBattleItem (" + (e5AsDex && !inCatchList ? "e5-style auto as catch-list" : "route catch list")
                                + ") itemId=" + ballId + " bagQty=" + ballQty + " wildDex=" + wildDex
                                + " sdSpecies=" + (g.LastWildOpponentShowdownSpeciesKey ?? "?") + ")");
                            _catchDbgEmittedThisWildBattle = true;
                        }
                        return (true, ballId, false);
                    }

                    if (!_catchDbgEmittedThisWildBattle)
                    {
                        if (wildDex <= 0)
                            LogCatchDbg("SD wild: wildDex=0 — cannot match CatchDexIds; attack only");
                        else if (!treatCatchListDex)
                            LogCatchDbg("SD wild: wildDex=" + wildDex + " not in CatchDexIds [" + string.Join(",", _catchDexIds) + "]"
                                + (g.AutoCatchE5StyleShowdownWilds ? "" : " (e5-style auto-catch disabled)")
                                + " — attack only (add dex or enable e5 auto / route catch CSV)");
                        _catchDbgEmittedThisWildBattle = true;
                    }

                    return (false, 0, false);
                }));
            }
            catch
            {
                sdCatch = (false, 0, false);
            }

            if (sdCatch.holdSdOnly)
                return;
            if (sdCatch.throwBall && sdCatch.ballItemId > 0)
            {
                var itemActions = new List<(byte[] SlotRef, int ItemId)>();
                foreach (var (slotRef, _, _, _) in slots)
                    itemActions.Add((slotRef, sdCatch.ballItemId));
                g.SendSdItemActionResponse(itemActions);
                return;
            }

            var actions = new List<(byte[] SlotRef, int MoveId)>();
            foreach (var (slotRef, moveIds, moveNames, movePps) in slots)
            {
                int chosenMoveId = g.GetSdPriorityMoveId(moveNames, moveIds);
                actions.Add((slotRef, chosenMoveId));
            }

            g.SendSdActionResponse(actions);
        }

        /// <summary>
        /// Called (on the TCP packet thread) when the V2 Showdown server sends a force-switch ACTION_REQUEST
        /// (i.e. one of our Pokémon fainted and we must switch in a replacement).
        /// Picks the first alive party member and sends a switch ACTION_RESPONSE immediately.
        /// Falls through silently if "Handle Battle" toggle is off.
        /// </summary>
        private void OnShowdownForceSwitchRequested(
            long battleId,
            List<(byte[] SlotRef, List<int> SwitchSlots)> forceSlots)
        {
            GameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null) return;

            bool handleOn;
            try
            {
                handleOn = (bool)Dispatcher.Invoke(new Func<bool>(() => ToggleHandleBattle.IsChecked == true));
            }
            catch
            {
                handleOn = false;
            }
            if (!handleOn) return;

            // Find the first alive party member to switch in.
            if (!g.TryGetFaintSwitchPartyListIndex(out int switchIdx))
                return; // no usable party member — let the server time out

            // Build one SdSlotAction per requested force-switch slot, all switching to the same alive member.
            var actions = new List<(byte[] SlotRef, int SwitchSlot)>();
            foreach (var (slotRef, _) in forceSlots)
                actions.Add((slotRef, switchIdx));

            g.SendSdSwitchActionResponse(actions);
        }

        private void OnLoginSuccess()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnLoginSuccess));
                return;
            }

            UpdateMapStateUi();
        }

        private void OnMapSwitched(int mapId, int posX, int posY)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnMapSwitched(mapId, posX, posY)));
                return;
            }

            UpdateMapStateUi();
        }

        private void OnPlayerMoved(int posX, int posY)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPlayerMoved(posX, posY)));
                return;
            }

            RedrawMinimap();
            MapStateText.Text = UpdateMapStateText();
        }

        private string UpdateMapStateText()
        {
            GameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null || !g.IsLoggedIn) return MapStateText.Text;

            int mid = g.CurrentMapId;
            string mapLabel = PboMapCatalog.GetMapLabel(mid);
            return mapLabel + "  ·  mapId " + mid +
                   "  ·  " + FormatPboPositionLine(g) +
                   (g.IsInBattle ? "  [battle]" : "");
        }

        private void UpdateMapStateUi()
        {
            GameClient g;
            lock (_bot)
            {
                g = _bot.PboGame;
            }

            if (g == null || !g.IsLoggedIn)
            {
                MapStateText.Text = g == null
                    ? "Not connected"
                    : "Connected — waiting for login…";
                RedrawMinimap();
                UpdateManualMoveUi();
                return;
            }

            int mid = g.CurrentMapId;
            string mapLabel = PboMapCatalog.GetMapLabel(mid);
            MapStateText.Text =
                mapLabel + "  ·  mapId " + mid +
                "  ·  " + FormatPboPositionLine(g) +
                (g.IsInBattle ? "  [battle]" : "");

            RedrawMinimap();
            UpdateManualMoveUi();
        }

        /// <summary>Tile indices (col, row) use ÷32 bands for X and Y in pixel mode; raw server pixels shown for reference.</summary>
        private static string FormatPboPositionLine(GameClient g)
        {
            int tx = g.GetPlayerTileX();
            int ty = g.GetPlayerTileY();
            return "tiles (" + tx + ", " + ty + ")";
        }

        private bool CanSendManualMove()
        {
            lock (_bot)
            {
                if (_bot.PboGame == null || !_bot.PboGame.IsLoggedIn)
                    return false;
                if (_bot.PboGame.IsInBattle)
                    return false;
                if (_bot.PboGame.IsBattleVictoryMovementCooldownActive)
                    return false;
                if (_bot.Running == BotClient.State.Started)
                    return false;
                if (ToggleBotting.IsChecked == true)
                    return false;
                return true;
            }
        }

        /// <summary>Manual attack: <see cref="GameClient.SendAttack"/> with <see cref="GameClient.GetFirstUsableAttackMoveWireSlot"/> (PP-aware; slot 0 when only Struggle).</summary>
        private bool CanHandleBattle()
        {
            lock (_bot)
            {
                if (_bot.PboGame == null || !_bot.PboGame.IsLoggedIn)
                    return false;
                if (!_bot.PboGame.IsInBattle)
                    return false;
                // Showdown V2 battles (S→C type 150 INIT/ACTION_REQUEST) do not use legacy Bat_Mov (type 6)
                // for move selection. Auto-attacking here would double-send (type 6 + type 150 ACTION_RESPONSE),
                // which can confuse the server and lead to incorrect post-battle outcomes (e.g. heal-center warp).
                if (_bot.PboGame.IsShowdownBattle)
                    return false;
                if (_bot.Running == BotClient.State.Started)
                    return false;
                return true;
            }
        }

        private string ExplainCantHandleBattle()
        {
            lock (_bot)
            {
                if (_bot.PboGame == null) return "PboGame is null";
                if (!_bot.PboGame.IsLoggedIn) return "not logged in";
                if (!_bot.PboGame.IsInBattle) return "IsInBattle=false";
                if (_bot.Running == BotClient.State.Started)
                    return "Lua/script Running=Started (Stop script to allow map Handle battle auto-actions)";
                return "unknown";
            }
        }

        private void LogCatchDbg(string line)
        {
            _bot.C_LogMessage("[CatchDbg] " + line, CatchDbgArgb);
        }

        /// <summary>Prefer live toggle; JSON catchSpecialFormWild only when toggle is absent.</summary>
        private bool IsCatchSpecialFormWildEnabled()
        {
            if (ToggleCatchSpecialForm != null)
                return ToggleCatchSpecialForm.IsChecked == true;
            return _mapBottingSettings != null && _mapBottingSettings.catchSpecialFormWild;
        }

        private void LogWildEncounterCatchConfigSnapshot()
        {
            GameClient g;
            bool scriptStarted;
            lock (_bot)
            {
                g = _bot.PboGame;
                scriptStarted = _bot.Running == BotClient.State.Started;
            }
            if (g == null) return;

            int ballId = ResolveConfiguredBallItemId();
            int ballQty = g.GetInventoryItemQuantity(ballId);
            bool handleOn = ToggleHandleBattle.IsChecked == true;
            bool bottingOn = ToggleBotting.IsChecked == true;
            bool catchShiny = ToggleCatchShiny.IsChecked == true;
            bool catchAltForm = ToggleCatchSpecialForm != null && ToggleCatchSpecialForm.IsChecked == true;
            string csv = string.Join(",", _catchDexIds);
            int sdForm = g.LastWildOpponentShowdownFormIndex;
            string sdSpecies = g.LastWildOpponentShowdownSpeciesKey;
            bool altPred = g.IsWildShowdownAlternateFormOpponent();
            LogCatchDbg("wild open — HandleBattle=" + (handleOn ? "ON" : "OFF")
                        + " BottingRoute=" + (bottingOn ? "ON" : "OFF")
                        + " ScriptStarted=" + scriptStarted
                        + " CatchDexIds=[" + csv + "]"
                        + " ballItemId=" + ballId + " bagQty=" + ballQty
                        + " CatchShinyAlpha=" + (catchShiny ? "ON" : "OFF")
                        + " CatchAltFormShowdown=" + (catchAltForm ? "ON" : "OFF")
                        + " AutoCatchE5AsDex=" + (g.AutoCatchE5StyleShowdownWilds ? "ON" : "OFF")
                        + " e5StyleWild=" + (g.IsWildShowdownE5StyleSpeciesWild() ? "yes" : "no")
                        + " wildDex=" + g.CurrentWildDexId
                        + " shiny=" + g.LastWildBattleEnemyIsShiny
                        + " alpha=" + g.LastWildBattleEnemyIsAlpha
                        + " sdForm=" + sdForm
                        + (!string.IsNullOrEmpty(sdSpecies) ? " sdSpecies=" + sdSpecies : "")
                        + " altFormPred=" + (altPred ? "yes" : "no")
                        + " (timer auto-actions require HandleBattle=ON and ScriptStarted=false)");
        }

        private void UpdateManualMoveUi()
        {
            bool move = CanSendManualMove();
            bool battle = CanHandleBattle();
            bool canUseHandleToggle;
            bool postVictoryCooldown = false;
            lock (_bot)
            {
                canUseHandleToggle = _bot.PboGame != null && _bot.PboGame.IsLoggedIn &&
                                     _bot.Running != BotClient.State.Started;
                if (_bot.PboGame != null)
                    postVictoryCooldown = _bot.PboGame.IsBattleVictoryMovementCooldownActive;
            }

            BtnMoveUp.IsEnabled = move;
            BtnMoveDown.IsEnabled = move;
            BtnMoveLeft.IsEnabled = move;
            BtnMoveRight.IsEnabled = move;
            ToggleHandleBattle.IsEnabled = canUseHandleToggle;
            ToggleBotting.IsEnabled = canUseHandleToggle;
            TxtMoveDelayMs.IsEnabled = canUseHandleToggle;
            BtnSetMoveDelay.IsEnabled = canUseHandleToggle;
            TxtBattleWonDelayMs.IsEnabled = canUseHandleToggle;
            BtnSetBattleWonDelay.IsEnabled = canUseHandleToggle;
            TxtSyncSteps.IsEnabled = canUseHandleToggle;
            BtnSetSyncSteps.IsEnabled = canUseHandleToggle;
            BtnSyncNow.IsEnabled = CanSendManualMove();
            TxtGrindRectX1.IsEnabled = canUseHandleToggle;
            TxtGrindRectY1.IsEnabled = canUseHandleToggle;
            TxtGrindRectX2.IsEnabled = canUseHandleToggle;
            TxtGrindRectY2.IsEnabled = canUseHandleToggle;
            BtnSetGrindRect.IsEnabled = canUseHandleToggle;
            TxtGrindRectSyncSteps.IsEnabled = canUseHandleToggle;
            BtnSetGrindRectSync.IsEnabled = canUseHandleToggle;

            if (!canUseHandleToggle)
                _handleBattleAutoTimer.Stop();

            int wire = 0;
            bool actQueueLeadWait = false;
            bool actQueueBatRoundWait = false;
            if (battle)
            {
                lock (_bot)
                {
                    if (_bot.PboGame != null)
                    {
                        wire = _bot.PboGame.GetAutoBattleAttackMoveWireSlot();
                        actQueueLeadWait = _bot.PboGame.IsActQueueWildWaitingForLeadAck;
                        actQueueBatRoundWait = _bot.PboGame.IsActQueueWildWaitingForBatMoveAck;
                    }
                }
            }

            string actQueueLeadSuffix = actQueueLeadWait
                ? " · queue wild: sending LEAD_SELECTION first…"
                : (actQueueBatRoundWait ? " · queue wild: waiting for server round before next move…" : "");

            if (ToggleBotting.IsChecked == true)
                ManualMoveHint.Text = "Botting route running… toggle OFF to stop";
            else if (ToggleHandleBattle.IsChecked == true && battle && ToggleCatchShiny.IsChecked == true &&
                     !_shinyCatchWaiting && _mapBottingSettings != null)
            {
                GameClient pg;
                lock (_bot) { pg = _bot.PboGame; }
                if (pg != null && (pg.LastWildBattleEnemyIsShiny || pg.LastWildBattleEnemyIsAlpha))
                    ManualMoveHint.Text = "Shiny/alpha: ball item id " + _mapBottingSettings.shinyBallBagSlot + " — then attack if catch fails" + actQueueLeadSuffix;
                else
                    ManualMoveHint.Text = "Auto-attack: wire slot " + wire + " (toggle OFF to stop)" + actQueueLeadSuffix;
            }
            else if (ToggleHandleBattle.IsChecked == true && battle)
                ManualMoveHint.Text = "Auto battle ON: catch [" + string.Join(",", _catchDexIds) + "] else attack wire " + wire + actQueueLeadSuffix;
            else if (ToggleHandleBattle.IsChecked == true && canUseHandleToggle && !battle)
                ManualMoveHint.Text = "Handle battle: ON — auto-attack when a battle starts";
            else if (battle)
                ManualMoveHint.Text = "Turn Handle battle ON to auto-attack";
            else if (postVictoryCooldown && canUseHandleToggle)
            {
                int winMs = 500;
                lock (_bot)
                {
                    if (_bot.PboGame != null)
                        winMs = _bot.PboGame.BattleWonMovementDelayMs;
                }
                ManualMoveHint.Text = "After victory — wait ~" + winMs + " ms before moving";
            }
            else if (move)
                ManualMoveHint.Text = "Click to move · delay " + _moveDelayMs + " ms (Set)";
            else
                ManualMoveHint.Text = "Stop script / botting to move manually";

            SyncHandleBattleAutoTimer();
        }

        /// <summary>When toggle is ON and <see cref="CanHandleBattle"/>, send attacks on an interval.</summary>
        private void SyncHandleBattleAutoTimer()
        {
            bool want = ToggleHandleBattle.IsChecked == true && CanHandleBattle();
            if (want)
            {
                if (!_handleBattleAutoTimer.IsEnabled)
                {
                    _handleBattleAutoTimer.Start();
                    TrySendHandleBattleOrItem();
                }
            }
            else
                _handleBattleAutoTimer.Stop();
        }

        private void HandleBattleAutoTimer_OnTick(object sender, EventArgs e)
        {
            if (ToggleHandleBattle.IsChecked != true)
            {
                _handleBattleAutoTimer.Stop();
                return;
            }

            if (!CanHandleBattle())
                return;

            TrySendHandleBattleOrItem();
        }

        private int ResolveConfiguredBallItemId()
        {
            int itemId = _mapBottingSettings != null ? _mapBottingSettings.shinyBallBagSlot : 286;
            if (int.TryParse(TxtShinyBallBagSlot.Text?.Trim(), out int idTxt))
                itemId = idTxt;
            if (itemId <= 0) itemId = 286;
            return itemId;
        }

        private void TrySendHandleBattleOrItem()
        {
            GameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null) return;

            // Showdown V2: move selection is handled by OnShowdownActionRequested → SendSdActionResponse.
            // Never send legacy battle item/attack packets here.
            if (g.IsShowdownBattle)
                return;

            // Use the live textbox value even if the user didn't click "Set".
            // This avoids silently running with a stale empty catch list (logs show CatchDexIds=[]).
            if (TxtCatchDexIds != null)
                _catchDexIds = ParseCatchDexIds(TxtCatchDexIds.Text, out _);

            if (!CanHandleBattle())
            {
                if (!_catchDbgEmittedThisWildBattle && g.IsInBattle && g.CurrentWildDexId > 0
                    && ToggleHandleBattle.IsChecked == true)
                {
                    LogCatchDbg("no auto-action: " + ExplainCantHandleBattle());
                    _catchDbgEmittedThisWildBattle = true;
                }
                return;
            }

            if (ToggleHandleBattle.IsChecked != true)
                return;

            // Preferred ball logic:
            //  1) Shiny catch (if enabled, shiny wild, and at least one configured ball in bag — or already threw this encounter).
            //  2) Species-specific catch: dex in Catch list and same ball qty > 0.
            //  3) Otherwise, normal auto-attack.

            int ballItemId = ResolveConfiguredBallItemId();
            int ballQty = g.GetInventoryItemQuantity(ballItemId);
            int wildDex = g.CurrentWildDexId;
            bool inCatchList = wildDex > 0 && _catchDexIds.Contains(wildDex);
            bool e5AsDex = g.AutoCatchE5StyleShowdownWilds && g.IsWildShowdownE5StyleSpeciesWild();
            bool treatCatchListDex = inCatchList || e5AsDex;
            bool shinyOrAlpha = g.LastWildBattleEnemyIsShiny || g.LastWildBattleEnemyIsAlpha;
            bool canTryShinyBall = ToggleCatchShiny.IsChecked == true
                                   && shinyOrAlpha
                                   && !_shinyCatchWaiting
                                   && _shinyCatchAttempts < MaxShinyCatchAttempts
                                   && ballQty > 0;
            if (ToggleCatchShiny.IsChecked == true && shinyOrAlpha)
            {
                if (_shinyCatchWaiting)
                {
                    if (!_catchDbgShinyWaitLogged)
                    {
                        LogCatchDbg("shiny: ball sent, waiting for server (catch ok/fail) — not sending attack this tick");
                        _catchDbgShinyWaitLogged = true;
                    }
                    return;
                }
                if (_shinyCatchAttempts >= MaxShinyCatchAttempts)
                {
                    if (!_catchDbgEmittedThisWildBattle)
                    {
                        LogCatchDbg("shiny: giving up after attempts=" + _shinyCatchAttempts + "/" + MaxShinyCatchAttempts + " — attacking");
                        _catchDbgEmittedThisWildBattle = true;
                    }
                    g.SendAttack(g.GetAutoBattleAttackMoveWireSlot());
                    return;
                }
                if (ballQty <= 0)
                {
                    if (!_catchDbgEmittedThisWildBattle)
                    {
                        LogCatchDbg("shiny: no balls left (itemId=" + ballItemId + ") — attacking");
                        _catchDbgEmittedThisWildBattle = true;
                    }
                    g.SendAttack(g.GetAutoBattleAttackMoveWireSlot());
                    return;
                }

                if (!_catchDbgEmittedThisWildBattle)
                {
                    LogCatchDbg("→ SendBattleItem (shiny) itemId=" + ballItemId + " bagQty=" + ballQty + " wildDex=" + wildDex
                                + " attempt=" + (_shinyCatchAttempts + 1) + "/" + MaxShinyCatchAttempts);
                    _catchDbgEmittedThisWildBattle = true;
                }
                g.SendBattleItem(ballItemId);
#if DEBUG
                Debug.WriteLine("[PBO][CatchReq] shiny send battle-item itemId=" + ballItemId + " wildDex=" + wildDex);
#endif
                _shinyCatchWaiting = true;
                return;
            }

            bool catchAltForm = IsCatchSpecialFormWildEnabled()
                && g.IsWildShowdownAlternateFormOpponent()
                && !g.LastWildBattleEnemyIsShiny
                && !g.LastWildBattleEnemyIsAlpha;
            if (catchAltForm)
            {
                if (ballQty <= 0)
                {
                    if (!_catchDbgEmittedThisWildBattle)
                    {
                        LogCatchDbg("→ SendAttack Showdown alt form (sdForm=" + g.LastWildOpponentShowdownFormIndex + " sdSpecies="
                                    + (g.LastWildOpponentShowdownSpeciesKey ?? "?") + ") but ball itemId="
                                    + ballItemId + " bagQty=0");
                        _catchDbgEmittedThisWildBattle = true;
                    }
                    g.SendAttack(g.GetAutoBattleAttackMoveWireSlot());
                    return;
                }
                if (!_catchDbgEmittedThisWildBattle)
                {
                    LogCatchDbg("→ SendBattleItem (Showdown alt form sdForm=" + g.LastWildOpponentShowdownFormIndex + " sdSpecies="
                                + (g.LastWildOpponentShowdownSpeciesKey ?? "?") + ") itemId=" + ballItemId + " bagQty=" + ballQty + " wildDex=" + wildDex);
                    _catchDbgEmittedThisWildBattle = true;
                }
                g.SendBattleItem(ballItemId);
                return;
            }

            // Non-shiny case: catch configured wild species dex IDs (Route tab Catch dex ids), or e5-style Showdown species when auto is on.
            if (wildDex > 0 && treatCatchListDex)
            {
                if (ballQty <= 0)
                {
                    if (!_catchDbgEmittedThisWildBattle)
                    {
                        LogCatchDbg("→ SendAttack wildDex=" + wildDex + (e5AsDex && !inCatchList ? " (e5-style auto as catch-list)" : " in catch list")
                            + " but ball itemId=" + ballItemId + " bagQty=0");
                        _catchDbgEmittedThisWildBattle = true;
                    }
                    g.SendAttack(g.GetAutoBattleAttackMoveWireSlot());
                    return;
                }
                if (!_catchDbgEmittedThisWildBattle)
                {
                    LogCatchDbg("→ SendBattleItem (" + (e5AsDex && !inCatchList ? "e5-style auto as catch-list" : "route catch list")
                        + ") itemId=" + ballItemId + " bagQty=" + ballQty + " wildDex=" + wildDex
                        + " sdSpecies=" + (g.LastWildOpponentShowdownSpeciesKey ?? "?") + ")");
                    _catchDbgEmittedThisWildBattle = true;
                }
                g.SendBattleItem(ballItemId);
#if DEBUG
                Debug.WriteLine("[PBO][CatchReq] configured send battle-item itemId=" + ballItemId + " wildDex=" + wildDex);
#endif
                return;
            }

            if (!_catchDbgEmittedThisWildBattle)
            {
                if (wildDex <= 0)
                    LogCatchDbg("→ SendAttack wildDex=0 (cannot match catch list [" + string.Join(",", _catchDexIds) + "]) — KO path");
                else
                    LogCatchDbg("→ SendAttack wildDex=" + wildDex + " not in catch list [" + string.Join(",", _catchDexIds) + "]"
                        + (g.AutoCatchE5StyleShowdownWilds ? "" : " (e5-style auto-catch off)")
                        + " — KO path");
                _catchDbgEmittedThisWildBattle = true;
            }
            g.SendAttack(g.GetAutoBattleAttackMoveWireSlot());
        }

        private void ToggleCatchShiny_OnChecked(object sender, RoutedEventArgs e)
            => PersistMapBottingSettingsFromUi();

        private void ToggleCatchShiny_OnUnchecked(object sender, RoutedEventArgs e)
            => PersistMapBottingSettingsFromUi();

        private void ToggleCatchSpecialForm_OnChecked(object sender, RoutedEventArgs e)
            => PersistMapBottingSettingsFromUi();

        private void ToggleCatchSpecialForm_OnUnchecked(object sender, RoutedEventArgs e)
            => PersistMapBottingSettingsFromUi();

        private void ToggleExtendedMapSync_OnChecked(object sender, RoutedEventArgs e)
            => PersistMapBottingSettingsFromUi();

        private void ToggleExtendedMapSync_OnUnchecked(object sender, RoutedEventArgs e)
            => PersistMapBottingSettingsFromUi();

        private void BtnSetShinyBallSlot_OnClick(object sender, RoutedEventArgs e)
            => PersistMapBottingSettingsFromUi();

        private void BtnSetCatchDexIds_OnClick(object sender, RoutedEventArgs e)
        {
            PersistMapBottingSettingsFromUi();
            UpdateManualMoveUi();
        }

        private void ToggleHandleBattle_OnChecked(object sender, RoutedEventArgs e)
        {
            UpdateManualMoveUi();
        }

        private void ToggleHandleBattle_OnUnchecked(object sender, RoutedEventArgs e)
        {
            _handleBattleAutoTimer.Stop();
            UpdateManualMoveUi();
        }

        private void BtnSetMoveDelay_OnClick(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtMoveDelayMs.Text?.Trim(), out int ms) || ms < 50)
                ms = 1000;
            if (ms > 120_000)
                ms = 120_000;
            _moveDelayMs = ms;
            TxtMoveDelayMs.Text = ms.ToString();
            PersistMapBottingSettingsFromUi();
            UpdateManualMoveUi();
        }

        private void BtnSetBattleWonDelay_OnClick(object sender, RoutedEventArgs e)
        {
            GameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null || !g.IsLoggedIn)
                return;
            if (!int.TryParse(TxtBattleWonDelayMs.Text?.Trim(), out int ms) || ms < 0)
                ms = 500;
            if (ms > 300_000)
                ms = 300_000;
            g.BattleWonMovementDelayMs = ms;
            TxtBattleWonDelayMs.Text = ms.ToString();
            UpdateManualMoveUi();
        }

        private void BtnSetSyncSteps_OnClick(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtSyncSteps.Text?.Trim(), out int n) || n < 2)
                n = 2;
            if (n > 999) n = 999;
            GameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g != null && g.IsLoggedIn)
            {
                g.MovementSyncEveryNSteps = n;
                // Users expect "Sync steps" to actually produce periodic extended map+sync movement.
                // If the toggle is off, N-step sync is disabled and only manual/warp extended packets occur.
                g.ExtendedMapSyncMovementEnabled = true;
                if (ToggleExtendedMapSync != null)
                    ToggleExtendedMapSync.IsChecked = true;
            }
            TxtSyncSteps.Text = n.ToString();
            PersistMapBottingSettingsFromUi();
            UpdateManualMoveUi();
        }

        private void BtnSetExtSyncOpts_OnClick(object sender, RoutedEventArgs e)
        {
            PersistMapBottingSettingsFromUi();
            UpdateManualMoveUi();
        }

        private void BtnSyncNow_OnClick(object sender, RoutedEventArgs e)
        {
            if (!CanSendManualMove())
                return;
            GameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null)
                return;
            g.TriggerSyncMovementNow(_lastManualMoveDirection);
        }

        private void BtnSetGrindRect_OnClick(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtGrindRectX1.Text?.Trim(), out int x1)) x1 = _grindRectX1;
            if (!int.TryParse(TxtGrindRectY1.Text?.Trim(), out int y1)) y1 = _grindRectY1;
            if (!int.TryParse(TxtGrindRectX2.Text?.Trim(), out int x2)) x2 = _grindRectX2;
            if (!int.TryParse(TxtGrindRectY2.Text?.Trim(), out int y2)) y2 = _grindRectY2;
            _grindRectX1 = x1;
            _grindRectY1 = y1;
            _grindRectX2 = x2;
            _grindRectY2 = y2;
            TxtGrindRectX1.Text = x1.ToString();
            TxtGrindRectY1.Text = y1.ToString();
            TxtGrindRectX2.Text = x2.ToString();
            TxtGrindRectY2.Text = y2.ToString();
            PersistMapBottingSettingsFromUi();
            UpdateManualMoveUi();
        }

        private void BtnSetGrindRectSync_OnClick(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtGrindRectSyncSteps.Text?.Trim(), out int n) || n < 1)
                n = 1;
            if (n > 999) n = 999;
            _grindRectSyncEveryNSteps = n;
            TxtGrindRectSyncSteps.Text = _grindRectSyncEveryNSteps.ToString();
            PersistMapBottingSettingsFromUi();
            UpdateManualMoveUi();
        }

        private void BtnSetHealTripMinFainted_OnClick(object sender, RoutedEventArgs e)
        {
            if (_healTripUseTeamMinusOne)
            {
                RefreshHealTripModeUi();
                return;
            }
            if (!int.TryParse(TxtHealTripMinFainted.Text?.Trim(), out int n) || n < 1)
                n = 1;
            if (n > 6) n = 6;
            _manualHealTripMinFainted = n;
            TxtHealTripMinFainted.Text = n.ToString();
            PersistMapBottingSettingsFromUi();
            UpdateManualMoveUi();
        }

        private void BtnHealTripTeamMinusOne_OnClick(object sender, RoutedEventArgs e)
        {
            int teamSize = GetCurrentPartySize();
            if (teamSize <= 1)
            {
                _healTripUseTeamMinusOne = false;
                TxtHealTripMinFainted.Text = _manualHealTripMinFainted.ToString();
                RefreshHealTripModeUi();
                return;
            }
            _healTripUseTeamMinusOne = !_healTripUseTeamMinusOne;
            if (!_healTripUseTeamMinusOne)
                TxtHealTripMinFainted.Text = _manualHealTripMinFainted.ToString();
            RefreshHealTripModeUi();
            PersistMapBottingSettingsFromUi();
            UpdateManualMoveUi();
        }

        private void ToggleBotting_OnChecked(object sender, RoutedEventArgs e)
        {
            lock (_bot)
            {
                if (_bot.PboGame == null || !_bot.PboGame.IsLoggedIn ||
                    _bot.Running == BotClient.State.Started)
                {
                    ToggleBotting.IsChecked = false;
                    return;
                }
            }

            GameClient g;
            lock (_bot) { g = _bot.PboGame; }

            if (!int.TryParse(TxtGrindRectX1.Text?.Trim(), out int rx1)) rx1 = _grindRectX1;
            if (!int.TryParse(TxtGrindRectY1.Text?.Trim(), out int ry1)) ry1 = _grindRectY1;
            if (!int.TryParse(TxtGrindRectX2.Text?.Trim(), out int rx2)) rx2 = _grindRectX2;
            if (!int.TryParse(TxtGrindRectY2.Text?.Trim(), out int ry2)) ry2 = _grindRectY2;
            if (!int.TryParse(TxtGrindRectSyncSteps.Text?.Trim(), out int rSync) || rSync < 2)
                rSync = _grindRectSyncEveryNSteps;
            if (rSync > 999) rSync = 999;
            int healTrip = GetEffectiveHealTrip();

            if (_routePresetId == "heal505_506")
                _bot.C_LogMessage("[Route506] Botting ON with grind rect: (" + rx1 + "," + ry1 + ")-(" + rx2 + "," + ry2 + ")", CatchDbgArgb);

            _bottingCts = new CancellationTokenSource();
            int delay = _moveDelayMs;
            var ct = _bottingCts.Token;
            Func<Task> map1000001StuckReloginAsync = async () =>
            {
                Account a;
                lock (_bot) { a = _bot.Account; }
                if (a == null || string.IsNullOrWhiteSpace(a.Name) || string.IsNullOrWhiteSpace(a.Password))
                {
                    _bot.C_LogMessage("[Route1000001] Reconnect skipped: missing account credentials.", CatchDbgArgb);
                    return;
                }
                try { g.Disconnect(); } catch { /* ignore */ }
                await Task.Delay(1200, ct).ConfigureAwait(false);
                try
                {
                    g.Connect(a.Name, a.Password);
                    _bot.C_LogMessage("[Route1000001] Reconnect triggered for heal watchdog.", CatchDbgArgb);
                }
                catch (Exception ex)
                {
                    _bot.C_LogMessage("[Route1000001] Reconnect failed: " + ex.Message, CatchDbgArgb);
                }
                await Task.Delay(1500, ct).ConfigureAwait(false);
            };
            _bottingTask = Task.Run(async () =>
            {
                try
                {
                    Action<string> routeLog = msg => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        ManualMoveHint.Text = msg;
                        if (!string.IsNullOrEmpty(msg) && msg.Contains("1000001"))
                            _bot.C_LogMessage("[Route1000001] " + msg, CatchDbgArgb);
                    }));
                    Action routeCompleted = () => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        ToggleBotting.IsChecked = false;
                        ManualMoveHint.Text = "Route finished. Toggle Botting again if needed.";
                        UpdateManualMoveUi();
                    }));

                    if (_routePresetId == "easter_island_4")
                    {
                        await PboEasterIsland4RouteRoutine.RunAsync(
                            g,
                            delay,
                            ct,
                            routeLog,
                            routeCompleted,
                            _bot.Rand,
                            map1000001StuckReloginAsync).ConfigureAwait(false);
                        return;
                    }

                    if (_routePresetId == "route_204")
                    {
                        await PboRoute204Routine.RunAsync(
                            g,
                            delay,
                            ct,
                            routeLog,
                            routeCompleted,
                            _bot.Rand).ConfigureAwait(false);
                        return;
                    }

                    await PboNurseGrindRoutine.RunAsync(g, delay, ct, rx1, ry1, rx2, ry2, rSync, healTrip,
                        routeLog,
                        routeCompleted,
                        _bot.Rand,
                        map1000001StuckReloginAsync,
                        _routePresetId == "heal505_506",
                        _routePresetId == "heal505_event").ConfigureAwait(false);
                }
                catch
                {
                    // e.g. task cancelled
                }
            });
            UpdateManualMoveUi();
        }

        private void ToggleBotting_OnUnchecked(object sender, RoutedEventArgs e)
        {
            _bottingCts?.Cancel();
            UpdateManualMoveUi();
        }

        private void TryManualMove(GameDirection dir)
        {
            if (!CanSendManualMove())
                return;
            GameClient g;
            lock (_bot)
            {
                g = _bot.PboGame;
            }

            if (g == null)
                return;

            int tx = g.GetPlayerTileX();
            int ty = g.GetPlayerTileY();
            int toTx = tx, toTy = ty;
            dir.ApplyToCoords(ref toTx, ref toTy);
            if (!IsStepWalkableForCurrentRoute(g, tx, ty, toTx, toTy))
            {
                string why = ExplainBlockedManualStep(g, tx, ty, toTx, toTy);
                _bot.C_LogMessage("[MapMove] blocked " + dir + " (" + tx + "," + ty + ") -> (" + toTx + "," + toTy + "): " + why, CatchDbgArgb);
                return;
            }

            _lastManualMoveDirection = dir;
            // Minimal-only taps (same cadence as bot); use "Sync now" for one extended map+sync step when needed.
            g.SendMovement(dir);
        }

        private static string ExplainBlockedManualStep(GameClient g, int fromTx, int fromTy, int toTx, int toTy)
        {
            if (g == null) return "game client unavailable";
            var blaze = g.LoadedBlazeMap;
            if (blaze == null) return "no blaze map loaded";
            if (!blaze.InBounds(toTx, toTy)) return "out of bounds";
            if (blaze.IsNpcOccupiedTile(toTx, toTy)) return "destination is NPC tile (purple)";
            if (blaze.IsLedgeBlockingStep(fromTx, fromTy, toTx, toTy)) return "one-way ledge blocks this direction";
            var kind = blaze.GetCollisionKind(toTx, toTy);
            return "collision kind=" + kind + ", step rejected by route rules";
        }

        private bool IsStepWalkableForCurrentRoute(GameClient g, int tx, int ty, int toTx, int toTy)
        {
            if (g.IsWalkableStep(tx, ty, toTx, toTy))
                return true;

            // Route 506 contains non-red collision overlays that should remain traversable.
            if (_routePresetId != "heal505_506")
                return false;

            var blaze = g.LoadedBlazeMap;
            if (blaze == null)
                return false;
            if (blaze.IsNpcOccupiedTile(toTx, toTy))
                return false;

            string kind = blaze.GetCollisionKind(toTx, toTy).ToString();
            if (string.IsNullOrWhiteSpace(kind))
                return false;

            string upper = kind.ToUpperInvariant();
            if (upper.Contains("RED") || upper.Contains("COLLISIONMAIN") || upper.Contains("BLOCK"))
                return false;
            if (upper.Contains("PINK") || upper.Contains("PURPLE") || upper.Contains("WALK") || upper.Contains("LEDGE"))
                return true;

            return false;
        }

        private void Btn1000001HealNpcInteract_OnClick(object sender, RoutedEventArgs e)
        {
            GameClient g;
            lock (_bot) { g = _bot.PboGame; }
            if (g == null || !g.IsLoggedIn)
            {
                _bot.C_LogMessage("[Route1000001] Manual nurse tap skipped: not logged in.", CatchDbgArgb);
                return;
            }

            if (g.CurrentMapId != 1000001)
            {
                _bot.C_LogMessage("[Route1000001] Manual nurse tap skipped: not on map 1000001.", CatchDbgArgb);
                return;
            }

            g.TrySendMinimalMovementBumpNoLocalApply(GameDirection.Up);
            g.TrySendNpcInteractionMovementTap(GameDirection.Up, 0, bypassCooldown: true);
            _bot.C_LogMessage("[Route1000001] Manual nurse tap sent (UP); waiting for S→C 125 prompt.", CatchDbgArgb);
        }

        private void BtnMoveUp_OnClick(object sender, RoutedEventArgs e) => TryManualMove(GameDirection.Up);
        private void BtnMoveDown_OnClick(object sender, RoutedEventArgs e) => TryManualMove(GameDirection.Down);
        private void BtnMoveLeft_OnClick(object sender, RoutedEventArgs e) => TryManualMove(GameDirection.Left);
        private void BtnMoveRight_OnClick(object sender, RoutedEventArgs e) => TryManualMove(GameDirection.Right);

        private void RedrawMinimap()
        {
            MinimapCanvas.Children.Clear();

            GameClient g;
            lock (_bot)
            {
                g = _bot.PboGame;
            }

            if (g == null || !g.IsLoggedIn)
            {
                MinimapCaption.Text = g == null
                    ? "Log in to see a tile grid around your position."
                    : "Waiting for login success…";
                return;
            }

            int mid = g.CurrentMapId;
            string mapLabel = PboMapCatalog.GetMapLabel(mid);
            var blaze = g.LoadedBlazeMap;

            // Login may send tile indices; sync (48) sends pixels — use client helper.
            int px = g.GetPlayerTileX();
            int py = g.GetPlayerTileY();

            int cx = MinimapGridW / 2;
            int cy = MinimapGridH / 2;
            int x0 = px - cx;
            int y0 = py - cy;
            int x1 = px + (MinimapGridW - 1 - cx);
            int y1 = py + (MinimapGridH - 1 - cy);

            int npcInView = 0;
            if (blaze?.NpcSpots != null)
            {
                foreach (var s in blaze.NpcSpots)
                {
                    int ix = s.TileX - x0;
                    int iy = s.TileY - y0;
                    if (ix >= 0 && iy >= 0 && ix < MinimapGridW && iy < MinimapGridH)
                        npcInView++;
                }
            }

            string blazeNote = blaze != null ? mid + ".blaze" : "no .blaze";
            string npcNote = blaze?.NpcSpots != null && blaze.NpcSpots.Count > 0
                ? "  ·  NPC " + npcInView + "/" + blaze.NpcSpots.Count
                : "";
            MinimapCaption.Text = blazeNote + npcNote +
                "  ·  green=walk  orange=ledge line  red=solid block  purple=NPC  gold=you";

            int tile = MinimapTilePx;
            double inner = tile - 1.5;

            for (int iy = 0; iy < MinimapGridH; iy++)
            {
                for (int ix = 0; ix < MinimapGridW; ix++)
                {
                    bool isPlayer = ix == cx && iy == cy;
                    int wx = x0 + ix;
                    int wy = y0 + iy;

                    Brush fill;
                    if (isPlayer)
                        fill = BrushPlayer;
                    else if (blaze == null)
                        fill = BrushTileUnknown;
                    else if (blaze.IsNpcOccupiedTile(wx, wy))
                        fill = BrushNpcCell;
                    else
                    {
                        switch (blaze.GetCollisionKind(wx, wy))
                        {
                            case PboTileCollisionKind.Walkable:
                                fill = BrushWalkable;
                                break;
                            case PboTileCollisionKind.LedgeEdge:
                                fill = BrushLedge;
                                break;
                            default:
                                fill = BrushBlocked;
                                break;
                        }
                    }

                    var cell = new Rectangle
                    {
                        Width = inner,
                        Height = inner,
                        Fill = fill,
                        Stroke = BrushTileStroke,
                        StrokeThickness = 0.5,
                        RadiusX = 1,
                        RadiusY = 1
                    };
                    Canvas.SetLeft(cell, ix * tile + 0.25);
                    Canvas.SetTop(cell, iy * tile + 0.25);
                    Panel.SetZIndex(cell, 0);
                    MinimapCanvas.Children.Add(cell);
                }
            }

            if (blaze?.NpcSpots != null)
            {
                foreach (var s in blaze.NpcSpots)
                {
                    int ix = s.TileX - x0;
                    int iy = s.TileY - y0;
                    if (ix < 0 || iy < 0 || ix >= MinimapGridW || iy >= MinimapGridH)
                        continue;

                    bool onPlayer = ix == cx && iy == cy;
                    var mark = new Rectangle
                    {
                        Width = Math.Max(4, inner - 3),
                        Height = Math.Max(4, inner - 3),
                        Fill = Brushes.Transparent,
                        Stroke = BrushNpcOutline,
                        StrokeThickness = onPlayer ? 2.5 : 1.75
                    };
                    double pad = (inner - mark.Width) / 2;
                    Canvas.SetLeft(mark, ix * tile + 0.25 + pad);
                    Canvas.SetTop(mark, iy * tile + 0.25 + pad);
                    Panel.SetZIndex(mark, 2);
                    MinimapCanvas.Children.Add(mark);
                }
            }

            var playerTop = new Rectangle
            {
                Width = Math.Max(4, inner - 4),
                Height = Math.Max(4, inner - 4),
                Fill = Brushes.Transparent,
                Stroke = BrushPlayerRing,
                StrokeThickness = 2
            };
            double pp = (inner - playerTop.Width) / 2;
            Canvas.SetLeft(playerTop, cx * tile + 0.25 + pp);
            Canvas.SetTop(playerTop, cy * tile + 0.25 + pp);
            Panel.SetZIndex(playerTop, 4);
            MinimapCanvas.Children.Add(playerTop);
        }

        private void SetMartChestButtonsEnabled(bool enabled)
        {
            if (BtnOpenBronzeEasterChest != null) BtnOpenBronzeEasterChest.IsEnabled = enabled;
            if (BtnOpenSilverEasterChest != null) BtnOpenSilverEasterChest.IsEnabled = enabled;
            if (BtnOpenGoldEasterChest != null) BtnOpenGoldEasterChest.IsEnabled = enabled;
        }

        /// <summary>
        /// After <paramref name="sendBagUse"/> runs, waits for bag count to drop (127/130) or for S→C 141 <c>Item_Use_Res_Mess</c> with <c>approved=false</c>
        /// (server rejects use — no item deltas). 141 is common when opening is not allowed on the current map/tile.
        /// </summary>
        private static async Task<(bool consumed, bool serverRejected, string rejectReason)> WaitAfterBagUseForChestOutcomeAsync(
            BotClient bot,
            GameClient initial,
            int itemId,
            int qtyBeforeOpen,
            int timeoutMs,
            Action sendBagUse)
        {
            var gate = new object();
            var rejected141 = false;
            var sawLootBox503 = false;
            string rejectReason = null;
            void OnItemUseResponse(bool approved, int respItemId, string failureReason)
            {
                if (approved)
                    return;
                if (respItemId > 0 && respItemId != itemId)
                    return;
                lock (gate)
                {
                    rejected141 = true;
                    rejectReason = failureReason ?? string.Empty;
                }
            }
            void OnLootBoxOpenedReward()
            {
                lock (gate)
                    sawLootBox503 = true;
            }

            initial.ItemUseResponseReceived += OnItemUseResponse;
            initial.LootBoxOpenedRewardReceived += OnLootBoxOpenedReward;
            try
            {
                sendBagUse();
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (DateTime.UtcNow < deadline)
                {
                    lock (gate)
                    {
                        if (rejected141)
                            return (false, true, rejectReason ?? string.Empty);
                        if (sawLootBox503)
                            return (true, false, null);
                    }

                    GameClient cur;
                    lock (bot)
                        cur = bot.PboGame;
                    if (cur == null || !ReferenceEquals(cur, initial) || !cur.IsLoggedIn)
                    {
                        initial.ClearAwaitingLootBoxRevealTap();
                        return (false, false, null);
                    }
                    if (cur.GetInventoryItemQuantity(itemId) < qtyBeforeOpen)
                        return (true, false, null);

                    await Task.Delay(45).ConfigureAwait(false);
                }

                initial.ClearAwaitingLootBoxRevealTap();
                return (false, false, null);
            }
            finally
            {
                initial.ItemUseResponseReceived -= OnItemUseResponse;
                initial.LootBoxOpenedRewardReceived -= OnLootBoxOpenedReward;
            }
        }

        private async Task OpenAllEasterChestsOfTierAsync(int itemId, string logLabel)
        {
            while (true)
            {
                GameClient g;
                lock (_bot)
                    g = _bot.PboGame;
                if (g == null || !g.IsLoggedIn)
                {
                    _bot.C_LogMessage("[Mart] " + logLabel + ": not logged in.", CatchDbgArgb);
                    return;
                }
                if (g.IsInBattle)
                {
                    _bot.C_LogMessage("[Mart] " + logLabel + ": stopped — in battle.", CatchDbgArgb);
                    return;
                }
                int before = g.GetInventoryItemQuantity(itemId);
                if (before <= 0)
                {
                    _bot.C_LogMessage("[Mart] " + logLabel + ": finished (none left).", CatchDbgArgb);
                    return;
                }
                var outcome = await WaitAfterBagUseForChestOutcomeAsync(_bot, g, itemId, before, 8000, () => g.SendBagItemUse(itemId, 2, expectLootBoxRevealAfter503: true)).ConfigureAwait(false);
                if (outcome.serverRejected)
                {
                    string r = string.IsNullOrWhiteSpace(outcome.rejectReason) ? "(no reason string)" : outcome.rejectReason.Trim();
                    _bot.C_LogMessage("[Mart] " + logLabel + ": stopped — server rejected bag use (S→C 141): " + r, CatchDbgArgb);
                    return;
                }
                if (!outcome.consumed)
                {
                    _bot.C_LogMessage("[Mart] " + logLabel + ": stopped — no inventory change and no 141 (timeout or disconnect).", CatchDbgArgb);
                    return;
                }
                await Task.Delay(120).ConfigureAwait(false);
            }
        }

        private async void BtnOpenBronzeEasterChest_OnClick(object sender, RoutedEventArgs e)
        {
            if (!await _martChestOpenGate.WaitAsync(0).ConfigureAwait(true))
                return;
            try
            {
                SetMartChestButtonsEnabled(false);
                await OpenAllEasterChestsOfTierAsync(EasterChestBronzeItemId, "Bronze Easter chest").ConfigureAwait(true);
            }
            finally
            {
                SetMartChestButtonsEnabled(true);
                _martChestOpenGate.Release();
            }
        }

        private async void BtnOpenSilverEasterChest_OnClick(object sender, RoutedEventArgs e)
        {
            if (!await _martChestOpenGate.WaitAsync(0).ConfigureAwait(true))
                return;
            try
            {
                SetMartChestButtonsEnabled(false);
                await OpenAllEasterChestsOfTierAsync(EasterChestSilverItemId, "Silver Easter chest").ConfigureAwait(true);
            }
            finally
            {
                SetMartChestButtonsEnabled(true);
                _martChestOpenGate.Release();
            }
        }

        private async void BtnOpenGoldEasterChest_OnClick(object sender, RoutedEventArgs e)
        {
            if (!await _martChestOpenGate.WaitAsync(0).ConfigureAwait(true))
                return;
            try
            {
                SetMartChestButtonsEnabled(false);
                await OpenAllEasterChestsOfTierAsync(EasterChestGoldItemId, "Gold Easter chest").ConfigureAwait(true);
            }
            finally
            {
                SetMartChestButtonsEnabled(true);
                _martChestOpenGate.Release();
            }
        }
    }
}
