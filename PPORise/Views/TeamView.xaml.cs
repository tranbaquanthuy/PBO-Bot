using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using PBOProtocol;
using PPOBot;
using PPOProtocol;

// ReSharper disable once CheckNamespace
namespace PPORise
{
    /// <summary>One row in the merged team grid (PBO + PPO).</summary>
    public sealed class TeamGridRow
    {
        public string ColId { get; }
        public string ColName { get; }
        public string ColLevel { get; }
        public string ColHp { get; }
        public string ColPosition { get; }
        public string ColUid { get; }
        /// <summary>PBO: <c>cur/next</c> EXP; PPO: <c>—</c>.</summary>
        public string ColExp { get; }
        /// <summary>PBO held item: name + id; PPO shows existing held-item text when available.</summary>
        public string ColItem { get; }
        /// <summary>Move names + PP; shown in tooltip (from PBO <c>OurPokemonMessage</c> or PPO <see cref="Pokemon.Moves"/>).</summary>
        public string MovesTooltip { get; }
        public Pokemon PpoPokemon { get; }

        /// <summary>PBO party database id for held-item actions; <c>0</c> when row is PPO or placeholder.</summary>
        public long PboPartyDbId { get; }

        /// <summary>PBO held item catalog id; <c>0</c> if none.</summary>
        public int PboHeldItemId { get; }

        /// <summary>True when the Item column should offer remove-held-item UI (PBO only).</summary>
        public bool PboHasHeldItem => PboHeldItemId > 0;

        private TeamGridRow(
            string colId,
            string colName,
            string colLevel,
            string colHp,
            string colPosition,
            string colUid,
            string colExp,
            string colItem,
            string movesTooltip,
            Pokemon ppoPokemon,
            long pboPartyDbId = 0,
            int pboHeldItemId = 0)
        {
            ColId = colId ?? "";
            ColName = colName ?? "";
            ColLevel = colLevel ?? "";
            ColHp = colHp ?? "";
            ColPosition = colPosition ?? "";
            ColUid = colUid ?? "";
            ColExp = string.IsNullOrEmpty(colExp) ? "—" : colExp;
            ColItem = string.IsNullOrEmpty(colItem) ? "—" : colItem;
            MovesTooltip = string.IsNullOrWhiteSpace(movesTooltip) ? "Moves: —" : movesTooltip;
            PpoPokemon = ppoPokemon;
            PboPartyDbId = pboPartyDbId;
            PboHeldItemId = pboHeldItemId;
        }

        public static TeamGridRow FromPbo(PboPartyPokemon p, int maxHpForDisplay)
        {
            string hpCol = maxHpForDisplay > 0
                ? p.CurrentHp + " / " + maxHpForDisplay
                : p.CurrentHp + " / ?";
            string name = PboPokedexCatalog.TryGetName(p.PokedexNum, out string n)
                ? n
                : ("Dex#" + p.PokedexNum);
            if (p.IsShiny) name += " ★";
            if (p.IsAlpha) name += " A";
            string held = "—";
            if (p.HeldItemId > 0)
            {
                held = PboItemCatalog.TryGetName(p.HeldItemId, out string itemName) && !string.IsNullOrWhiteSpace(itemName)
                    ? (itemName + " (" + p.HeldItemId + ")")
                    : ("Item#" + p.HeldItemId);
            }
            string tip = PboPartyMove.FormatMoveList(p.Moves) + p.FormatExpTooltipLine();
            if (p.HeldItemId > 0)
                tip += "\n\nHeld item: " + held;
            return new TeamGridRow(
                p.PokedexNum.ToString(),
                name,
                p.Level.ToString(),
                hpCol,
                p.Slot.ToString(),
                p.DatabaseId.ToString(),
                p.FormatExpColumn(),
                held,
                tip,
                null,
                p.DatabaseId,
                p.HeldItemId);
        }

        public static TeamGridRow FromPpo(Pokemon pk)
        {
            string name = pk.Name ?? ("#" + pk.Id);
            if (pk.IsShiny) name += " ★";
            return new TeamGridRow(
                pk.Id.ToString(),
                name,
                pk.Level.ToString(),
                pk.Health,
                pk.Uid.ToString(),
                pk.UniqueId.ToString(),
                "—",
                string.IsNullOrWhiteSpace(pk.ItemHeld) ? "—" : pk.ItemHeld,
                FormatPpoMoves(pk),
                pk);
        }

        /// <summary>Single non-data row (offline / empty party).</summary>
        public static TeamGridRow EmptyNotice(string tooltip)
        {
            return new TeamGridRow("—", "—", "—", "—", "—", "—", "—", "—", tooltip, null);
        }

        private static string FormatPpoMoves(Pokemon pk)
        {
            if (pk.Moves == null || pk.Moves.Length == 0)
                return "Moves: (none)";
            var sb = new StringBuilder();
            for (int i = 0; i < pk.Moves.Length; i++)
            {
                var m = pk.Moves[i];
                if (m == null) continue;
                string n = m.Name ?? ("#" + m.Id);
                sb.AppendLine(n + "  " + m.PP);
            }
            return sb.ToString().TrimEnd();
        }
    }

    public partial class TeamView : UserControl
    {
        private readonly BotClient _bot;
        private Point _startPoint;
        private Pokemon _selectedPokemon;
        private TeamGridRow _heldItemPopupRow;
        public MainWindow MainWindow { get; }

        public TeamView(BotClient bot, MainWindow mWin)
        {
            InitializeComponent();
            _bot = bot;
            MainWindow = mWin;
        }

        private static TeamGridRow RowFromContainer(ListView list, ListViewItem listViewItem)
        {
            if (listViewItem == null) return null;
            return list.ItemContainerGenerator.ItemFromContainer(listViewItem) as TeamGridRow;
        }

        private const string DragFmtPboPartyDbId = "PboPartyDbId";

        private void List_MouseMove(object sender, MouseEventArgs e)
        {
            Dispatcher.InvokeAsync(delegate
            {
                Point mousePos = e.GetPosition(null);
                Vector diff = _startPoint - mousePos;

                if (e.LeftButton != MouseButtonState.Pressed ||
                    (Math.Abs(diff.X) <= SystemParameters.MinimumHorizontalDragDistance &&
                     Math.Abs(diff.Y) <= SystemParameters.MinimumVerticalDragDistance))
                    return;

                var listViewItem = FindAnchestor<ListViewItem>((DependencyObject)e.OriginalSource);
                var row = RowFromContainer(UnifiedTeamListView, listViewItem);
                if (row == null) return;

                if (row.PpoPokemon != null)
                {
                    var dragData = new DataObject("Pokemon", row.PpoPokemon);
                    DragDrop.DoDragDrop(listViewItem, dragData, DragDropEffects.Move);
                    return;
                }

                if (!TryGetPboDragDatabaseId(row, out long dbId)) return;
                var pboDrag = new DataObject(DragFmtPboPartyDbId, dbId);
                DragDrop.DoDragDrop(listViewItem, pboDrag, DragDropEffects.Move);
            });
        }

        /// <summary>True if <paramref name="row"/> is a logged-in PBO party member (<see cref="TeamGridRow.ColUid"/> = database id).</summary>
        private bool TryGetPboDragDatabaseId(TeamGridRow row, out long databaseId)
        {
            databaseId = 0;
            if (row == null || row.PpoPokemon != null) return false;
            if (!long.TryParse(row.ColUid, out long id) || id <= 0) return false;
            global::PBOProtocol.GameClient pbo;
            lock (_bot) { pbo = _bot.PboGame; }
            if (pbo == null || !pbo.IsLoggedIn) return false;
            var party = pbo.Party;
            for (int i = 0; i < party.Count; i++)
            {
                if (party[i].DatabaseId == id)
                {
                    databaseId = id;
                    return true;
                }
            }
            return false;
        }

        private static T FindAnchestor<T>(DependencyObject current) where T : DependencyObject
        {
            do
            {
                if (current is T)
                    return (T)current;
                current = VisualTreeHelper.GetParent(current);
            }
            while (current != null);
            return null;
        }

        private void List_Drop(object sender, DragEventArgs e)
        {
            Dispatcher.InvokeAsync(delegate
            {
                var listViewItem = FindAnchestor<ListViewItem>((DependencyObject)e.OriginalSource);
                var destRow = RowFromContainer(UnifiedTeamListView, listViewItem);
                if (destRow == null) return;

                if (e.Data.GetDataPresent("Pokemon"))
                {
                    var sourcePokemon = (Pokemon)e.Data.GetData("Pokemon");
                    if (destRow.PpoPokemon == null) return;
                    lock (_bot)
                    {
                        if (_bot.Game != null)
                            _bot.Game.SwapPokemon(sourcePokemon.Uid, destRow.PpoPokemon.Uid);
                    }
                    return;
                }

                if (!e.Data.GetDataPresent(DragFmtPboPartyDbId)) return;
                object raw = e.Data.GetData(DragFmtPboPartyDbId);
                long srcId = raw is long l ? l : Convert.ToInt64(raw);
                if (!TryGetPboDragDatabaseId(destRow, out long destId) || srcId == destId) return;
                lock (_bot)
                {
                    global::PBOProtocol.GameClient pbo = _bot.PboGame;
                    if (pbo != null && pbo.IsLoggedIn)
                        pbo.SendPartyPokeSwap(srcId, destId);
                }
            });
        }

        private void List_DragEnter(object sender, DragEventArgs e)
        {
            Dispatcher.InvokeAsync(delegate
            {
                bool ok = e.Data.GetDataPresent("Pokemon") || e.Data.GetDataPresent(DragFmtPboPartyDbId);
                if (!ok || sender == e.Source)
                    e.Effects = DragDropEffects.None;
            });
        }

        private void List_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            Dispatcher.InvokeAsync(delegate
            {
                var r = UnifiedTeamListView.SelectedItem as TeamGridRow;
                if (r?.PpoPokemon != null)
                    _selectedPokemon = r.PpoPokemon;
                else
                    _selectedPokemon = null;
            });
        }

        private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (_selectedPokemon is null) return;
            Dispatcher.InvokeAsync(delegate
            {
                Pokemon pokemon = _selectedPokemon;
                lock (_bot)
                {
                    if (_bot.Game is null || !_bot.Game.IsConnected) return;
                    var contextMenu = new ContextMenu();
                    if (!string.IsNullOrEmpty(pokemon.ItemHeld))
                    {
                        var takeItem = new MenuItem { Header = "Take " + pokemon.ItemHeld };
                        takeItem.Click += MenuItemTakeItem_Click;
                        contextMenu.Items.Add(takeItem);
                    }

                    if (_bot.Game.Items.Count > 0)
                    {
                        var giveItem = new MenuItem { Header = "Give item" };
                        var useItem = new MenuItem { Header = "Use item" };
                        foreach (var i in _bot.Game.Items.Where(x => x.IsEquipAble()).OrderBy(x => x.Name))
                            giveItem.Items.Add(i.Name);
                        foreach (var i in _bot.Game.Items.Where(x => !x.IsEquipAble()).OrderBy(x => x.Name))
                            useItem.Items.Add(i.Name);

                        useItem.Click += UseItem_Click;
                        giveItem.Click += MenuItemGiveItem_Click;
                        if (giveItem.Items.Count > 0)
                            contextMenu.Items.Add(giveItem);
                        contextMenu.Items.Add(useItem);
                    }

                    UnifiedTeamListView.ContextMenu = contextMenu;
                }
            });
        }

        private void MenuItemGiveItem_Click(object sender, RoutedEventArgs e)
        {
            Dispatcher.InvokeAsync(delegate
            {
                var row = UnifiedTeamListView.SelectedItem as TeamGridRow;
                if (row?.PpoPokemon == null) return;
                var pokemon = row.PpoPokemon;
                string itemName = ((MenuItem)e.OriginalSource).Header.ToString();
                lock (_bot)
                {
                    InventoryItem item = _bot.Game.Items.Find(i => i.Name == itemName);
                    if (item != null)
                        _bot.Game.GiveItemToPokemon(pokemon.Uid, item.Uid);
                }
            });
        }

        private void MenuItemTakeItem_Click(object sender, RoutedEventArgs e)
        {
            Dispatcher.InvokeAsync(delegate
            {
                var row = UnifiedTeamListView.SelectedItem as TeamGridRow;
                if (row?.PpoPokemon == null) return;
                lock (_bot)
                {
                    _bot.Game.TakeItemFromPokemon(row.PpoPokemon.Uid);
                }
            });
        }

        private void UseItem_Click(object sender, RoutedEventArgs e)
        {
            Dispatcher.InvokeAsync(delegate
            {
                var row = UnifiedTeamListView.SelectedItem as TeamGridRow;
                if (row?.PpoPokemon == null) return;
                var itemName = ((MenuItem)e.OriginalSource).Header.ToString();
                lock (_bot)
                {
                    var item = _bot.Game.Items.Find(i => i.Name == itemName);
                    if (item != null)
                        _bot.Game.UseItem(item.Name, row.PpoPokemon.Uid);
                }
            });
        }

        public static void UpdateColumnWidths(GridView gridView)
        {
            if (gridView == null) return;
            foreach (var column in gridView.Columns)
            {
                if (double.IsNaN(column.Width))
                {
                    column.Width = 0;
                    column.Width = double.NaN;
                }
            }
        }

        private void UnifiedTeamListView_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _startPoint = e.GetPosition(null);
            var listViewItem = FindAnchestor<ListViewItem>((DependencyObject)e.OriginalSource);
            var gridHeader = FindAnchestor<GridViewColumnHeader>((DependencyObject)e.OriginalSource);
            var view = FindAnchestor<ScrollBar>((DependencyObject)e.OriginalSource);
            if (listViewItem is null && view is null && gridHeader is null)
                MainWindow.DragMove();
        }

        private void HeldItemCell_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!(sender is FrameworkElement fe) || !(fe.DataContext is TeamGridRow row))
                return;
            if (row.PboPartyDbId <= 0 || row.PboHeldItemId <= 0)
                return;
            e.Handled = true;
            _heldItemPopupRow = row;
            HeldItemActionPopup.PlacementTarget = fe;
            HeldItemActionPopup.IsOpen = true;
        }

        private void HeldItemRemove_Click(object sender, RoutedEventArgs e)
        {
            HeldItemActionPopup.IsOpen = false;
            TeamGridRow row = _heldItemPopupRow;
            _heldItemPopupRow = null;
            if (row == null || row.PboPartyDbId <= 0)
                return;
            lock (_bot)
            {
                global::PBOProtocol.GameClient pbo = _bot.PboGame;
                if (pbo != null && pbo.IsLoggedIn)
                    pbo.SendHoldItemRemovalRequest(row.PboPartyDbId);
            }
        }

        private void HeldItemCancel_Click(object sender, RoutedEventArgs e)
        {
            HeldItemActionPopup.IsOpen = false;
            _heldItemPopupRow = null;
        }

        public void RefreshUnifiedTeam()
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (_bot)
                {
                    var rows = new List<TeamGridRow>();
                    var pbo = _bot.PboGame;
                    bool pboIn = pbo != null && pbo.IsLoggedIn;
                    bool ppoIn = _bot.Game != null;
                    var pboPartySnapshot = pboIn ? SnapshotPboParty(pbo) : new PboPartyPokemon[0];

                    var parts = new List<string>();
                    if (pboIn)
                        parts.Add("PBO $" + pbo.Money + " · " + pboPartySnapshot.Length + " Pokémon");
                    if (ppoIn)
                        parts.Add("PPO · " + _bot.Game.Team.Count + " Pokémon");
                    TeamSummaryBar.Text = parts.Count > 0
                        ? string.Join("   |   ", parts)
                        : "Team — offline";

                    if (pboIn)
                    {
                        foreach (var p in pboPartySnapshot)
                            rows.Add(TeamGridRow.FromPbo(p, pbo.GetPartyMaxHpForDisplay(p.DatabaseId)));
                        if (pboPartySnapshot.Length == 0)
                            rows.Add(TeamGridRow.EmptyNotice("No PBO party in login snapshot yet."));
                    }

                    if (ppoIn)
                    {
                        foreach (var pk in _bot.Game.Team.OrderBy(x => x.Uid))
                            rows.Add(TeamGridRow.FromPpo(pk));
                    }

                    if (rows.Count == 0)
                        rows.Add(TeamGridRow.EmptyNotice("Log in to PBO and/or PPO."));

                    UnifiedTeamListView.ItemsSource = rows;
                    if (UnifiedTeamListView.View is GridView gv)
                        UpdateColumnWidths(gv);
                }
            });
        }

        /// <summary>
        /// Copies PBO party without enumerating the live backing list, avoiding
        /// "Collection was modified" exceptions when network updates race UI refresh.
        /// </summary>
        private static PboPartyPokemon[] SnapshotPboParty(global::PBOProtocol.GameClient pbo)
        {
            if (pbo == null)
                return new PboPartyPokemon[0];

            for (int attempt = 0; attempt < 4; attempt++)
            {
                var live = pbo.Party;
                if (live == null)
                    return new PboPartyPokemon[0];

                int n = live.Count;
                var copy = new PboPartyPokemon[n];
                bool retry = false;
                for (int i = 0; i < n; i++)
                {
                    try
                    {
                        copy[i] = live[i];
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        retry = true;
                        break;
                    }
                }

                if (!retry)
                    return copy;
            }

            return new PboPartyPokemon[0];
        }

        /// <summary>Backward-compatible name for PBO money/party refresh.</summary>
        public void RefreshPboParty() => RefreshUnifiedTeam();
    }
}
