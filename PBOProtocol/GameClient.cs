using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace PBOProtocol
{
    /// <summary>How <see cref="GameClient.CurrentPosX"/> / <see cref="CurrentPosY"/> should be read against the .blaze grid.</summary>
    public enum PlayerPositionUnits
    {
        /// <summary>Infer from packets: login/map-switch may use tile indices; sync (48) forces pixels.</summary>
        Auto,
        /// <summary>Always treat stored position as world pixels (tile size from .blaze, typically 32).</summary>
        Pixels,
        /// <summary>Always treat stored position as Tiled tile column/row indices.</summary>
        Tiles
    }

    /// <summary>
    /// High-level PBO game client.  Wraps <see cref="GameConnection"/>, dispatches
    /// incoming packets by type-ID, tracks basic game state, and exposes typed events
    /// and send helpers for bot logic to consume.
    ///
    /// Packet body format (after stripping the 4-byte length prefix):
    ///   [0x00 0x01 or 0x00 0x02][protobuf bytes] — second byte is wire version (V1 vs V2).
    /// ProtoReader is always called with offset=2, length=body.Length-2.
    /// The numeric <c>type</c> in field 1 is protocol-specific: e.g. V2 type 67 is mount sync, not V1 <c>Client_Upd_Req</c>.
    /// </summary>
    public class GameClient
    {
        /// <summary>When false, login wire frames are not appended to <c>Logs/pbo_login_wire.log</c>.</summary>
        public static bool LoginWireLogEnabled { get; set; } = false;

        /// <summary>Approximate official client overworld step spacing (ms).</summary>
        public const int RealClientMovementStepSpacingMsDefault = 90;
        /// <summary>PBO <c>pokedexNumber</c> for Goomy (<c>pbo_pokemondata.json</c>).</summary>
        public const int PokedexNumGoomy = 704;
        /// <summary>Event / instance overworld map using a fixed bot grind rect (see <c>PboNurseGrindRoutine.MapEventInstance1000001</c>).</summary>
        public const int MapIdEventInstance1000001 = 1000001;
        /// <summary>Story hall map after grass gate (event route).</summary>
        public const int MapIdEventHall502 = 502;
        /// <summary>Story hall map before the event instance; access NPC teleport Yes/No lives here.</summary>
        public const int MapIdEventHall503 = 503;
        /// <summary>Nurse grind route map after corridor 505 (heal → 505 → 506); nurse routine sets <c>MovementSyncEveryNSteps</c> to <b>5</b> here like event-route maps.</summary>
        public const int MapIdRoute506 = 506;
        /// <summary>On <see cref="MapIdRoute506"/>, <see cref="ExtendedSyncSameTileReloginThreshold"/> is scaled by this factor before <see cref="Map506ExtendedSyncSameTileReloginMinSeconds"/> is applied.</summary>
        public const int Map506ExtendedSyncSameTileReloginStreakMultiplier = 3;
        /// <summary>On <see cref="MapIdRoute506"/>, same-tile <see cref="ExtendedSyncSameTileStuck"/> also requires the player tile unchanged for at least this long (seconds), matching 3× nurse wall-stuck resync patience.</summary>
        public const int Map506ExtendedSyncSameTileReloginMinSeconds = 45;
        /// <summary>Map <see cref="MapIdEventHall502"/> — bot does not step onto these tiles (server/build quirk).</summary>
        public const int Map502AvoidStepTx1 = 32, Map502AvoidStepTy1 = 17;
        /// <summary>Map <see cref="MapIdEventHall502"/> — second no-step tile (pair with <see cref="Map502AvoidStepTx1"/>).</summary>
        public const int Map502AvoidStepTx2 = 33, Map502AvoidStepTy2 = 17;
        /// <summary>Map <see cref="MapIdEventHall502"/> — west-edge column segment that warps back to grass 501 (pairs with gate <c>0,16</c>); never step <b>onto</b> these tiles from elsewhere or greedy/A* will ping-pong 501↔502.</summary>
        public const int Map502Return501WarpColumnTx = 40;
        public const int Map502Return501WarpMinTy = 15;
        public const int Map502Return501WarpMaxTy = 17;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — red collision in Tiled; bot must not step onto this tile.</summary>
        public const int Map1000001AvoidStepTx1 = 34, Map1000001AvoidStepTy1 = 24;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — second red block (pair with <see cref="Map1000001AvoidStepTx1"/>).</summary>
        public const int Map1000001AvoidStepTx2 = 35, Map1000001AvoidStepTy2 = 24;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — red block near nurse route.</summary>
        public const int Map1000001AvoidStepTx3 = 34, Map1000001AvoidStepTy3 = 18;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — force-walkable nurse stand tile.</summary>
        public const int Map1000001ForceWalkableTx1 = 35, Map1000001ForceWalkableTy1 = 18;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — force-walkable nurse stand tile.</summary>
        public const int Map1000001ForceWalkableTx2 = 36, Map1000001ForceWalkableTy2 = 19;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — pink-rectangle walkable override min X.</summary>
        public const int Map1000001PinkWalkableMinX = 0;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — pink-rectangle walkable override max X.</summary>
        public const int Map1000001PinkWalkableMaxX = 5;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — pink-rectangle walkable override min Y.</summary>
        public const int Map1000001PinkWalkableMinY = 27;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — pink-rectangle walkable override max Y.</summary>
        public const int Map1000001PinkWalkableMaxY = 30;
        /// <summary>Map <see cref="MapIdEventInstance1000001"/> — suppress same-tile relogin while interacting at nurse stands.</summary>
        public static bool IsEventInstance1000001NurseZoneSuppressSameTileRelogin(int mapId, int tx, int ty)
        {
            if (mapId != MapIdEventInstance1000001)
                return false;
            return (tx == Map1000001ForceWalkableTx1 && ty == Map1000001ForceWalkableTy1)
                || (tx == Map1000001ForceWalkableTx2 && ty == Map1000001ForceWalkableTy2)
                || (tx == 36 && ty == 18);
        }
        /// <summary>Grass map <b>501</b> — server red block missing or walkable in <c>.blaze</c>; never use as step destination (e.g. east from ~51,6 toward finale nurse).</summary>
        public const int Map501AvoidStepTx1 = 52, Map501AvoidStepTy1 = 6;
        /// <summary>Grass map <b>501</b> — second known red tile (east of <c>58,11</c> on detour row); never step onto.</summary>
        public const int Map501AvoidStepTx2 = 59, Map501AvoidStepTy2 = 11;
        /// <summary>Grass map <b>501</b> — blocked detour tile; route around via x=60 corridor.</summary>
        public const int Map501AvoidStepTx3 = 59, Map501AvoidStepTy3 = 10;
        /// <summary>Corridor map <b>505</b> — server red block on heal-trip row y=5; <c>.blaze</c> can mark it walkable so greedy/A* hammers west from ~(17,5) and stalls. Never step onto.</summary>
        public const int Map505AvoidStepTx1 = 16, Map505AvoidStepTy1 = 5;
        /// <summary>Inspector default <c>npcId</c> in compact S→C 125 for map <see cref="MapIdEventHall503"/> → <see cref="MapIdEventInstance1000001"/>.</summary>
        public const int Map503EventAccessNpcId = 10;
        /// <summary>Inspector default <c>npcMapId</c> paired with <see cref="Map503EventAccessNpcId"/>.</summary>
        public const int Map503EventAccessNpcMapId = 503;
        /// <summary>
        /// Map <b>1000002</b> — known red-block tile in the map UI that can appear walkable in <c>.blaze</c> on some exports.
        /// Never use as a step destination (prevents left/right hammer loops near the purple region).
        /// </summary>
        public const int Map1000002AvoidStepTx1 = 53, Map1000002AvoidStepTy1 = 22;
        /// <summary>
        /// S→C 125 on map <see cref="MapIdEventInstance1000001"/> (heal / Yes-No at nurse grind tile): inner field 1 <c>npcId</c>.
        /// Session capture 2026-04-16: C→S 126 used <c>npcId=9</c>, <c>npcMapId=1000001</c>.
        /// </summary>
        public const int Map1000001HealNpcId = 9;
        /// <summary>Bag item id for standard Poké Ball (<c>Bat_Mov</c> <c>MoveType.ITEM</c> field 2).</summary>
        public const int ItemIdPokeBall = 286;

        // ── Connection ────────────────────────────────────────────────────────
        private readonly GameConnection _conn;
        private string _username;
        private string _password;
        /// <summary>When non-null, <see cref="OnConnected"/> sends <c>Reg_Mes</c> instead of login.</summary>
        private PboRegisterAccountRequest _pendingRegisterRequest;
        private readonly object _handshakeLock = new object();
        private bool _postLoginHandshakeSent;

        /// <summary>Username from the last <see cref="Connect"/> call (empty string if not yet set).</summary>
        public string ConnectedUsername => _username ?? string.Empty;

        // ── Game state ────────────────────────────────────────────────────────
        public bool IsLoggedIn    { get; private set; }
        public bool IsInBattle    { get; private set; }
        public int  CurrentMapId  { get; private set; }
        public int  CurrentPosX   { get; private set; }
        public int  CurrentPosY   { get; private set; }

        /// <summary>
        /// When <see cref="PositionUnits"/> is <see cref="PlayerPositionUnits.Auto"/>, login / map switch may leave
        /// the player position as tile indices (e.g. col 27 row 52) until <c>Sync_Upd</c> (48) arrives with pixels.
        /// UI and pathfinding should use <see cref="GetPlayerTileX"/> / <see cref="GetPlayerTileY"/>.
        /// </summary>
        public bool PositionUsesTileIndices { get; private set; }

        /// <summary>Override automatic pixel vs tile detection (default <see cref="PlayerPositionUnits.Auto"/>).</summary>
        public PlayerPositionUnits PositionUnits { get; set; } = PlayerPositionUnits.Auto;

        /// <summary>Walk grid from <c>{mapId}.blaze</c> under <see cref="MapsAssetDirectory"/>, if loaded.</summary>
        public PboBlazeMap LoadedBlazeMap { get; private set; }

        /// <summary>Directory containing game <c>51.blaze</c>, <c>502.blaze</c>, … (optional). Used for collision-aware pathing.</summary>
        public string MapsAssetDirectory { get; set; }

        private readonly List<PboPartyPokemon> _party = new List<PboPartyPokemon>();
        /// <summary>Best-known max HP per DB id (max of positive <c>current</c> HP samples). Used when <c>Heal_Team_Mess</c> (33) has no payload and no battle-derived cap.</summary>
        private readonly Dictionary<long, int> _partyMaxHpHint = new Dictionary<long, int>();

        /// <summary>Server-reported max HP from NPC/PVP battle init (<c>currentPokemonMaxHp</c>) — used to set full HP after nurse heal when hints never saw full health.</summary>
        private readonly Dictionary<long, int> _partyTrueMaxHp = new Dictionary<long, int>();

        /// <summary>Last <c>YesNoQuestionMessage</c> ids for <see cref="SendYesNoResponse"/> (java bot keeps pending across dialogs).</summary>
        private int _yesNoPendingNpcId;
        private int _yesNoPendingNpcMapId;

        private DateTime _npcInteractionTapNotBeforeUtc;

        /// <summary>After C→S 128 with <see cref="SendBagItemUse"/> <c>expectLootBoxRevealAfter503</c>, next S→C 503 triggers a chest-image tap (two minimal movements).</summary>
        private volatile int _awaitingLootBoxTapForItemId;

        private readonly object _lootBoxFallbackTimerLock = new object();
        private Timer _lootBoxFallbackTapTimer;
        private Timer _lootBoxReward450Timer;
        private int _lootBoxFallbackTapGeneration;

        /// <summary>Latest <c>LevelUpMessage.levelupMoves</c> (field 5) string per Pokémon DB id — fills move name when S→C <c>Move_Learn_Req_Mess</c> is compact (no string in nested 67).</summary>
        private readonly Dictionary<long, string> _pendingLearnMoveByPokeId = new Dictionary<long, string>();

        /// <summary><c>LevelUpMessage</c> level (field 1) last seen for this DB id when field 5 listed a move — used with <see cref="_pendingLearnMoveByPokeId"/> so learnset checks use Lv 11 even if <see cref="PboPartyPokemon.Level"/> lags one packet behind S→C 65.</summary>
        private readonly Dictionary<long, int> _pendingLevelUpTargetByPokeId = new Dictionary<long, int>();

        private readonly HashSet<string> _moveLearnAllowListNorm = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _moveLearnForgetListNorm = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> _battlePriorityMovesNorm = new List<string>();

        /// <summary>After proactive C→S 65 from Lev_Up field 5, ignore redundant compact S→C 65 for this db id (server may still prompt).</summary>
        private readonly Dictionary<long, DateTime> _suppressCompact65LearnUntilUtc = new Dictionary<long, DateTime>();

        private Timer _proactiveLearnAfterLevelUpTimer;
        private readonly object _proactiveLearnTimerLock = new object();
        private long _proactiveLearnQueuedPokeId;
        private string _proactiveLearnQueuedMoveName;
        private int _proactiveLearnRescheduleCount;

        private const int ProactiveLearnAfterLevelUpDelayMs = 4000;
        /// <summary>After C→S 450, first reschedule for Lev_Up proactive learn (often superseded by <see cref="ProactiveLearnAfterNotBattling451DelayMs"/> when S→C 451 arrives).</summary>
        private const int ProactiveLearnAfterBattleDialogClosedMs = 450;
        /// <summary>
        /// After S→C <c>SetPlayerNotBattling</c> (451), delay before the proactive learn timer runs — real client sends C→S 65 much later than 450+quiet.
        /// Example: <c>untitled/logs/pbo-inspector-20260330_092630.log</c> 451 @ 09:30:04.607 then C→S 65 Taunt @ 09:30:08.084 (~3.48s).
        /// </summary>
        private const int ProactiveLearnAfterNotBattling451DelayMs = 3200;
        /// <summary>
        /// After the main proactive timer fires in overworld, wait this long before C→S 65 so fast route wilds do not
        /// start the next battle in the same second (server may drop learn). See logs: Aerial Ace / Take Down sent then immediate SD INIT.
        /// </summary>
        private const int ProactiveLearnOverworldQuietBeforeSendMs = 550;
        private const int ProactiveLearnBattleRescheduleMs = 2000;
        private const int ProactiveLearnSuppressCompact65Seconds = 12;
        private const int ProactiveLearnMaxBattleReschedules = 24;

        private int _money;

        // ── Inventory (PBO bag) ────────────────────────────────────────────
        private readonly Dictionary<long, int> _inventoryByItemId = new Dictionary<long, int>();
        private readonly List<PboInventoryItem> _inventoryItems = new List<PboInventoryItem>();
        public IReadOnlyList<PboInventoryItem> InventoryItems => _inventoryItems;

        /// <summary>Bag quantity for <paramref name="itemId"/> from login + <c>Item_Rec_Mess</c> / <c>Item_Qua_Chang_Mess</c>; <c>0</c> if absent.</summary>
        public int GetInventoryItemQuantity(long itemId)
        {
            if (itemId <= 0) return 0;
            return _inventoryByItemId.TryGetValue(itemId, out int q) ? q : 0;
        }

        /// <summary>Wild encounters of <paramref name="pokedexNum"/> this login session; <c>0</c> if none.</summary>
        public bool TryGetSessionWildEncounterCount(int pokedexNum, out int count)
        {
            return _sessionWildEncountersByDex.TryGetValue(pokedexNum, out count);
        }

        public event Action InventoryUpdated;

        /// <summary>S→C <c>Item_Use_Res_Mess</c> (141) after overworld bag use — args: approved, itemId, failureReason. When <c>approved</c> is false there is usually no 127/130 bag delta (wrong map / conditions).</summary>
        public event Action<bool, int, string> ItemUseResponseReceived;
        /// <summary>S→C <c>LootBoxOpenedRewardMess</c> (503) observed after bag use.</summary>
        public event Action LootBoxOpenedRewardReceived;

        /// <summary>Which battle type started last (18 / 42 / 7) — used to send the correct post-battle C→S ack so the server clears public “battling” for other players.</summary>
        private enum PboBattleSessionKind { None, Wild, NpcTrainer, Pvp }

        private PboBattleSessionKind _battleSessionKind;

        /// <summary>Set after S→C <c>Ranked_Pvp_Request</c> (314) until real battle init (7/18/42/738/739), matchmaking failure (315/317/318/343/348), or server clears battling (451/453).</summary>
        private volatile bool _rankedPvpMatchOfferPending;

        /// <summary>True while the ranked match-offer dialog is active (see <c>Ranked_Pvp_Request</c> / 314).</summary>
        public bool HasPendingRankedPvpMatchOffer => _rankedPvpMatchOfferPending;

        /// <summary>Party list index of the active battler from last wild/NPC/PVP init (<c>ourPokeIndex</c>), or -1 if unknown. Showdown-era battles require move packets to match this Pokémon, not just “first alive in list order”.</summary>
        private int _battleOurPartyListIndex = -1;

        /// <summary>
        /// True when this wild battle was opened by large S→C <c>Act_Que_Rem_Mess</c> (150) without <c>Wild_Bat_Init_Mess</c> (18).
        /// Those sessions may grant EXP (37) without a timely <c>Batt_Vic_Mess</c> (12); we can end the battle there so auto-attack stops and <c>450</c> is sent.
        /// </summary>
        private bool _wildBattleFromActQueueRem150;

        /// <summary>
        /// Act-queue wild (S→C 150 without type 18): the final S→C 150 blob can carry prize money as a top-level varint field <b>4</b>
        /// (inspector shows e.g. "... 20 01 ..." or "... 20 05 ..."). Cache it until victory closes via S→C 37.
        /// </summary>
        private int _actQueuePendingPrizeMoney;

        /// <summary>
        /// Showdown V2: some flows also carry prize money on the outer type 150 envelope (varint field <b>4</b>).
        /// Cache it until <see cref="HandleSdBattleEnd"/>.
        /// </summary>
        private int _sdPendingPrizeMoney;

        /// <summary>
        /// Last S→C <c>Exp_Gain_Mess</c> (37) <c>partyNum</c> while in act-queue wild — that slot was the active battler.
        /// The next queue wild open uses this instead of scanning 150 for DB ids (which often matches a bench mon last and breaks <c>Bat_Mov</c>).
        /// </summary>
        private int _actQueueWildLastExpPartyListIndex = -1;

        /// <summary>Deferred <see cref="ProtoBuilder.BuildBattleLeadSelectionPacket"/> for act-queue wild (S→C 150 without 18) so party index can settle from follow-up 150 blobs.</summary>
        private Timer _actQueueWildLeadAckTimer;
        private readonly object _actQueueWildLeadAckTimerLock = new object();

        private const int ActQueueWildLeadAckDelayMs = 320;

        /// <summary>After C→S <c>MOVE_LEAD_SELECTION</c> (Bat_Mov 7) for this act-queue wild session; server drops other <c>Bat_Mov</c> until then.</summary>
        private bool _actQueueWildLeadAckSent;

        /// <summary>
        /// Act-queue wild co-op: after C→S attack/item/run/switch, hold further <c>Bat_Mov</c> until S→C traffic shows the round advanced.
        /// The map UI timer (~850 ms) otherwise spams type 6 and the battle engine can stall (one Bite should end the fight).
        /// </summary>
        private bool _actQueueWildBatMoveAwaitingServer;

        private DateTime _actQueueWildBatMoveSentUtc;

        private const int ActQueueWildBatMoveAckTimeoutMs = 4500;

        /// <summary>Ignore rapid S→C echoes right after our own <c>Bat_Mov</c> when releasing <see cref="_actQueueWildBatMoveAwaitingServer"/>.</summary>
        private const int ActQueueWildBatMoveReleaseDebounceMs = 220;

        // ── Showdown Battle V2 state (S→C type 150 with 00 02 wire header) ─────
        /// <summary>True while a Showdown-protocol wild battle (V2 type 150 INIT received) is in progress.</summary>
        private bool _sdBattleActive;
        /// <summary><c>ShowdownBattleMessage.InitMessage.battleId</c> — echoed in every ACTION_RESPONSE.</summary>
        private long _sdBattleId;
        /// <summary><c>ShowdownBattleMessage.InitMessage.localParticipantIndex</c> (0-based) — which participant slot this client controls.</summary>
        private int _sdLocalParticipantIndex = -1;
        /// <summary>Set when an ACTION_REQUEST is pending and the bot has not yet sent a response.</summary>
        private bool _sdActionRequestPending;
        /// <summary>Last Showdown ACTION_REQUEST id handled (for duplicate suppression on repeated server retries).</summary>
        private long _sdLastActionRequestBattleId;
        private int _sdLastActionRequestId;
        /// <summary>Fallback duplicate key when server uses actionRequestId=0: raw actionRequestMessage bytes for current pending round.</summary>
        private string _sdLastActionRequestSignature;
        /// <summary>True once we already sent one ACTION_RESPONSE for the current pending round; cleared on EVENT_STREAM.</summary>
        private bool _sdActionResponseSentForPendingRequest;
        /// <summary>
        /// Count of C→S ACTION_RESPONSE packets sent from the pending-duplicate path (same S→C ACTION_REQUEST payload while still pending).
        /// Initial answer uses <see cref="SendSdActionResponse"/> and does not increment this. Non-gen9 caps at 1 extra resend; gen9 wild uses <see cref="SdGen9WildDuplicateResendMax"/>.
        /// </summary>
        private int _sdDuplicateActionResponseResendCount;
        /// <summary>
        /// gen9 wild: max <b>extra</b> C→S ACTION_RESPONSEs for duplicate S→C ACTION_REQUEST before EVENT_STREAM (initial send is separate).
        /// Map 1000001 often sends <b>three</b> identical frames; answering only twice stalls the round. Need <b>2</b> extras (3 C→S total).
        /// Wrong heal-warp was addressed by keeping full <c>SdMoveOption</c> wire order (incl. disabled / 0-PP slots) and correct gen9 indices;
        /// <see cref="SdGen9WildSecondDupMinGapMs"/> / <see cref="SdGen9WildThirdMinMsFromFirstResponse"/> still pace the 3rd C→S to reduce burst races with <c>EVENT_STREAM</c>.
        /// </summary>
        private const int SdGen9WildDuplicateResendMax = 2;
        /// <summary>gen9 wild: min ms after the <b>previous</b> ACTION_RESPONSE before the <b>3rd</b> C→S (2nd duplicate-path resend).</summary>
        private const int SdGen9WildSecondDupMinGapMs = 420;
        /// <summary>gen9 wild: min ms after the <b>first</b> C→S ACTION_RESPONSE of the round before allowing the 3rd C→S (stretches triple-send over human-scale timing).</summary>
        private const int SdGen9WildThirdMinMsFromFirstResponse = 620;
        /// <summary>UTC timestamp of the last sent ACTION_RESPONSE for current pending round.</summary>
        private DateTime _sdActionResponseSentUtc = DateTime.MinValue;
        /// <summary>UTC of first C→S ACTION_RESPONSE (or switch response) for current pending Showdown round — used for gen9 3rd-send pacing.</summary>
        private DateTime _sdFirstSdActionResponseRoundUtc = DateTime.MinValue;
        private const int SdActionResponseRetryMs = 1200;
        private const int SdActionResponseMaxRetries = 2;
        /// <summary>Reject Showdown BATTLE_END / envelope values that are clearly not Pokédollar rewards (e.g. battleId mis-read as field 4).</summary>
        private const int ShowdownWildPrizeMoneyAbsurdMax = 200_000;
        private Timer _sdActionResponseRetryTimer;
        /// <summary>gen9 only: defers 3rd C→S ACTION_RESPONSE until pacing constants are satisfied.</summary>
        private Timer _sdGen9SecondDupTimer;
        private readonly object _sdActionResponseRetryLock = new object();
        private List<(byte[] SlotRef, int MoveId)>     _sdLastSentActions       = new List<(byte[] SlotRef, int MoveId)>();
        private List<(byte[] SlotRef, int SwitchSlot)> _sdLastSentSwitchActions  = new List<(byte[] SlotRef, int SwitchSlot)>();
        private bool _sdLastSentWasSwitch;
        private int _sdActionResponseRetryCount;
        /// <summary>Last showdown format from INIT (e.g. gen9pbowildbattle).</summary>
        private string _sdFormat = string.Empty;
        /// <summary>
        /// First slot's <c>SdMoveOption.moveId</c> list from the latest ACTION_REQUEST (PBO move ids).
        /// <see cref="AdaptGen9PboWildBattleWireMoveIds"/> maps chosen id → <b>0-based</b> <c>SdMoveAction.moveId</c> for gen9pbowildbattle (S→C <c>showdownIndex</c> is 1-based per row).
        /// </summary>
        private List<int> _sdPendingGen9FirstSlotMoveIds;
        /// <summary>Parallel <c>SdMoveOption.pp</c> for <see cref="_sdPendingGen9FirstSlotMoveIds"/> when counts match; else null.</summary>
        private List<int> _sdPendingFirstSlotPps;
        /// <summary>Per-offer-row <b>1-based</b> slot label from S→C <c>SdMoveOption.showdownIndex</c> (field 10) or <c>i+1</c>; <see cref="AdaptGen9PboWildBattleWireMoveIds"/> subtracts 1 for the actual C→S varint.</summary>
        private List<int> _sdPendingGen9FirstSlotWireNums;
        /// <summary>First slot move names from the latest ACTION_REQUEST (trace / diagnostics only).</summary>
        private List<string> _sdPendingFirstSlotMoveNames;

        // Written on the packet thread, read from UI (DispatcherTimer / BeginInvoke). Volatile avoids stale 0/false when deciding catch vs attack.
        private volatile int _currentWildDexId;
        private volatile int _currentWildLevel;
        private volatile bool _lastWildBattleEnemyIsShiny;
        private volatile bool _lastWildBattleEnemyIsAlpha;

        /// <summary>Dex id / NPC species id of the current wild battle opponent, or 0 when not in a wild battle.</summary>
        public int CurrentWildDexId => _currentWildDexId;

        /// <summary>Level of the current wild opponent from <c>WildBattleInitMessage.pokeLevel</c> (field 2).</summary>
        public int CurrentWildLevel => _currentWildLevel;

        /// <summary>Set from <c>WildBattleInitMessage.isShiny</c> (field 9); cleared on trainer/PVP init and battle end.</summary>
        public bool LastWildBattleEnemyIsShiny => _lastWildBattleEnemyIsShiny;

        /// <summary>Set from <c>WildBattleInitMessage.isAlpha</c> (field 14); cleared on trainer/PVP init and battle end.</summary>
        public bool LastWildBattleEnemyIsAlpha => _lastWildBattleEnemyIsAlpha;

        /// <summary>
        /// V1 <c>WildBattleInitMessage.wildPokemonStatus</c> (field 18) — wire value is <c>MiscStatusType</c> (battle/status flags in <c>NetworkProtocol.proto</c>), <b>not</b> a cosmetic form id.
        /// <c>-1</c> if unknown or Showdown-only wild (no type 18 init).
        /// </summary>
        public int LastWildInitWildPokemonMiscStatusOrdinal => _lastWildInitWildPokemonMiscStatusOrdinal;

        /// <summary>
        /// Showdown V2 opponent <c>SdSwitchAppearance.formIndex</c> (field 7) from INIT when <c>isWild</c>; <c>-1</c> if absent or legacy type 18 wild.
        /// Non-zero often indicates an alternate form; compare with game <c>pbo_pokemondata.json</c> <c>otherFormes</c> / <c>isForm</c> for that species.
        /// </summary>
        public int LastWildOpponentShowdownFormIndex => _lastWildOpponentShowdownFormIndex;

        /// <summary>Showdown V2 opponent <c>SdSwitchAppearance.species</c> (field 2) when present — may differ from dex name for event/custome sets.</summary>
        public string LastWildOpponentShowdownSpeciesKey => _lastWildOpponentShowdownSpeciesKey;

        /// <summary>
        /// Resolved wild form display name for catch matching (e.g. <c>Altaria-E5</c>): prefer species key suffix
        /// like <c>altariae5</c> from Showdown INIT, fallback to <see cref="LastWildOpponentShowdownFormIndex"/> as <c>-E#</c>.
        /// When no form hint exists, returns base species display from dex.
        /// </summary>
        public string LastWildOpponentResolvedCatchFormName
            => BuildWildCatchFormName(_currentWildDexId, _lastWildOpponentShowdownSpeciesKey, _lastWildOpponentShowdownFormIndex);

        /// <summary>
        /// True when wild opponent matches session special-form rules: e5-style Showdown species key
        /// (<c>...e5</c> or <c>...eN</c> event suffix) or <c>SdSwitchAppearance.formIndex</c> <b>&gt; 0</b>.
        /// </summary>
        public bool IsWildShowdownAlternateFormOpponent()
            => IsWildShowdownAlternateForm(_lastWildOpponentShowdownSpeciesKey, _lastWildOpponentShowdownFormIndex);

        /// <summary>
        /// When <b>true</b> (default), e5-style Showdown wilds are ball-targeted like dex IDs in the route catch list (rare event spawns).
        /// </summary>
        public bool AutoCatchE5StyleShowdownWilds { get; set; } = true;

        /// <summary>Event / custom Showdown set: literal <c>...e5</c> or <c>marker e + digits</c> suffix (e.g. <c>breloome5</c>).</summary>
        public bool IsWildShowdownE5StyleSpeciesWild()
        {
            string sk = _lastWildOpponentShowdownSpeciesKey;
            if (HasShowdownE5Suffix(sk)) return true;
            return TryExtractEventFormSuffixFromSpeciesKey(sk, out int s) && s > 0;
        }

        /// <summary>
        /// True when Showdown species key explicitly ends with <c>e5</c> (for example <c>breloome5</c>),
        /// regardless of <see cref="LastWildOpponentShowdownFormIndex"/> value.
        /// </summary>
        public bool IsWildShowdownE5SpeciesOpponent()
            => HasShowdownE5Suffix(_lastWildOpponentShowdownSpeciesKey);

        private volatile int _lastWildInitWildPokemonMiscStatusOrdinal = -1;
        private volatile int _lastWildOpponentShowdownFormIndex = -1;
        private string _lastWildOpponentShowdownSpeciesKey;

        /// <summary>Per dex: wild encounters this login session (incremented on each <c>Wild_Bat_Init_Mess</c>).</summary>
        private readonly Dictionary<int, int> _sessionWildEncountersByDex = new Dictionary<int, int>();

        /// <summary>Wild battles where the opponent was shiny this session.</summary>
        public int SessionWildShinyEncounterCount { get; private set; }

        /// <summary>Wild battles where the opponent was alpha this session.</summary>
        public int SessionWildAlphaEncounterCount { get; private set; }

        /// <summary>
        /// Showdown V2 wild battles counted as special form this session: e5-style species key or <c>formIndex &gt; 0</c>.
        /// </summary>
        public int SessionWildSpecialFormEncounterCount { get; private set; }

        /// <summary>When true, periodic N-step and grind-requested extended <c>Movement_Mess</c> (map + sync) may run. Default <b>true</b> (map tab JSON may override); warp / manual resync still use <see cref="PrepareNextMovementWithImmediateMapSync"/> (bypass).</summary>
        public bool ExtendedMapSyncMovementEnabled { get; set; } = true;

        /// <summary>Every Nth logical movement step uses extended <c>Movement_Mess</c> (map + sync) when <see cref="ExtendedMapSyncMovementEnabled"/> is true. Default 4; set from UI.</summary>
        private int _movementSyncEveryNSteps = 4; // min 2 via property setter

        /// <summary>After this many logical <see cref="SendMovement"/> calls, the next step uses map+sync. Minimum <b>2</b> — value <c>1</c> made every step extended (unlike the real client) and caused desync spam.</summary>
        public int MovementSyncEveryNSteps
        {
            get => _movementSyncEveryNSteps;
            set => _movementSyncEveryNSteps = value < 2 ? 2 : (value > 999 ? 999 : value);
        }

        private int _stepsSinceExtendedSync;
        /// <summary>Last wire direction sent as minimal or extended <c>Movement_Mess</c> in the current overworld segment. <c>-1</c> = no prior wire — next minimal is a <b>single</b> frame; after that, a different wire sends the double burst.</summary>
        private int _lastMinimalMovementWire = -1;
        private bool _forceExtendedNextMovement;
        /// <summary>Next extended map+sync may run even if <see cref="ExtendedMovementMinIntervalMs"/> has not elapsed — only for manual UI / explicit resync, not grind.</summary>
        private bool _bypassExtendedSyncThrottleOnce;

        private int _extendedMovementMinIntervalMs = 750;

        /// <summary>Minimum wall-clock gap between extended (map+sync) <c>Movement_Mess</c> pairs. Higher values reduce server-side anti-spam risk (default 750 ms).</summary>
        public int ExtendedMovementMinIntervalMs
        {
            get => _extendedMovementMinIntervalMs;
            set
            {
                if (value < 350) value = 350;
                if (value > 10_000) value = 10_000;
                _extendedMovementMinIntervalMs = value;
            }
        }

        /// <summary>
        /// When <b>0</b> (default), periodic extended map+sync uses <see cref="MovementSyncEveryNSteps"/> (real-client-like).
        /// When <b>&gt; 0</b>, skip N-step periodic sync; send extended only for <see cref="PrepareNextMovementAsExtendedSync"/> / UI / warp,
        /// or when the player tile has not changed for this many seconds (anti-spam / server-tolerant grind).
        /// </summary>
        public int ExtendedSyncOnlyAfterStuckSeconds
        {
            get => _extendedSyncOnlyAfterStuckSeconds;
            set
            {
                if (value < 0) value = 0;
                if (value > 600) value = 600;
                _extendedSyncOnlyAfterStuckSeconds = value;
            }
        }

        private int _extendedSyncOnlyAfterStuckSeconds;

        private int _extendedStuckTrackTx = int.MinValue;
        private int _extendedStuckTrackTy;
        private DateTime _extendedStuckSinceUtc = DateTime.MinValue;

        private int _extendedSyncSameTileReloginThreshold = 10;
        private int _extendedSyncSameTileStreak;
        private int _extendedSyncSameTileLastTx = int.MinValue;
        private int _extendedSyncSameTileLastTy;
        private DateTime _extendedSyncMap506SameTileAnchorUtc = DateTime.MinValue;

        /// <summary>
        /// When <b>&gt; 0</b>, <see cref="ExtendedSyncSameTileStuck"/> fires after this many consecutive extended map+sync
        /// <see cref="SendMovement"/> steps where <see cref="GetPlayerTileX"/>/<c>Y</c> after local apply match the previous extended-sync tile (e.g. wall / desync). <b>0</b> disables. Default <b>10</b>.
        /// On map <see cref="MapIdRoute506"/>, the effective streak count is multiplied by <see cref="Map506ExtendedSyncSameTileReloginStreakMultiplier"/> and the tile must be held for at least <see cref="Map506ExtendedSyncSameTileReloginMinSeconds"/> seconds.
        /// </summary>
        public int ExtendedSyncSameTileReloginThreshold
        {
            get => _extendedSyncSameTileReloginThreshold;
            set => _extendedSyncSameTileReloginThreshold = value < 0 ? 0 : (value > 999 ? 999 : value);
        }

        /// <summary>After a battle victory (<see cref="BattleWon"/>), movement packets are suppressed until this instant (UTC).</summary>
        private DateTime _movementAllowedAfterBattleVictoryUtc = DateTime.MinValue;

        private Timer _postVictoryMovementCooldownTimer;
        private Timer _sdPostBattleAckTimer;
        private readonly object _sdPostBattleAckLock = new object();

        /// <summary>Earliest UTC time another extended (map+sync) movement may be sent. Reduces disconnects from chatty bots.</summary>
        private DateTime _extendedSyncNotBeforeUtc = DateTime.MinValue;

        /// <summary>Serializes cadence fields (<see cref="_stepsSinceExtendedSync"/>, force-sync flags, minimal burst wire) across UI, grind tasks, and timers.</summary>
        private readonly object _movementCadenceLock = new object();

        /// <summary>Optional periodic extended <c>Movement_Mess</c> (map id) without updating local coords — mirrors real client idle traffic; default off.</summary>
        private Timer _idleKeepAliveTimer;
        private readonly object _idleKeepAliveLock = new object();
        private bool _idleKeepAliveEnabled;
        private int _idleKeepAliveIntervalMs = 90_000;

        /// <summary>When true and logged in, sends wire-only extended movement every <see cref="IdleKeepAliveIntervalMs"/> (not in battle, map known).</summary>
        public bool IdleKeepAliveEnabled
        {
            get => _idleKeepAliveEnabled;
            set
            {
                if (_idleKeepAliveEnabled == value) return;
                _idleKeepAliveEnabled = value;
                RestartIdleKeepAliveTimer();
            }
        }

        /// <summary>Period for idle keepalive; clamped 10s–600s. Default 90s.</summary>
        public int IdleKeepAliveIntervalMs
        {
            get => _idleKeepAliveIntervalMs;
            set
            {
                int v = value < 10_000 ? 10_000 : (value > 600_000 ? 600_000 : value);
                _idleKeepAliveIntervalMs = v;
                RestartIdleKeepAliveTimer();
            }
        }

        /// <summary>When true (default), answer S→C <c>Move_Learn_Req_Mess</c> (65) with real-client-parity C→S <b>65</b> + nested <b>67</b> (move, party, slot, bank action); otherwise sends ignore (459). Server confirms with S→C <b>66</b>.</summary>
        public bool AutoAcceptMoveLearnInFreeSlot { get; set; } = true;

        /// <summary>
        /// When true (default), after <c>Lev_Up_Mess</c> (36) field 5 names a move, send C→S <b>65</b> + nested <b>67</b> after a short delay once not in battle.
        /// Official client does this <b>without</b> waiting for S→C 65 (see <c>untitled/logs/pbo-inspector-20260330_092630.log</c> Taunt / Flame Wheel). Reduces reliance on compact S→C 65 and wrong-slot learn guesses.
        /// </summary>
        public bool ProactiveMoveLearnAfterLevelUpEnabled { get; set; } = true;

        /// <summary>
        /// When true, the bot only learns moves that appear in <see cref="_moveLearnAllowListNorm"/> (normalized names).
        /// Moves not on the list are declined (C→S 459) so grinding continues.
        /// </summary>
        public bool MoveLearnAllowListEnabled { get; set; } = true;

        /// <summary>
        /// When true, move-learn prefers replacing moves in <see cref="_moveLearnForgetListNorm"/> before using empty slots.
        /// </summary>
        public bool MoveLearnForgetListEnabled { get; set; } = true;

        /// <summary>When true, auto-battle chooses first matching move from <see cref="_battlePriorityMovesNorm"/> if usable.</summary>
        public bool BattlePriorityMovesEnabled { get; set; } = true;

        /// <summary>When true (default), send <c>Poke_Evo_Req_Mess</c> (64) after <c>EvolutionPossibleMess</c> (39) for the matching party index.</summary>
        public bool AutoAcceptEvolution { get; set; } = true;

        /// <summary>
        /// When true (default), answers <c>Yes_No_Ques_Mess</c> (125) with YES. Evolution confirmation is handled by <see cref="AutoAcceptEvolution"/> on type 39 — do not rely on echoing S→C type 64.
        /// </summary>
        public bool AutoYesToNpcQuestions { get; set; } = true;

        /// <summary>
        /// Cash on hand: seeded from <c>LoginSuccessMessage</c> (field 8), then adjusted from
        /// <c>Batt_Vic_Mess</c> (12) nested <c>BattleVictoryMessage</c> field 1 (prize added),
        /// <c>Cash_Rec_Mess</c> (151) nested <c>CashReceivedMessage</c> field 1 (amount received — used after some wins e.g. act-queue wild),
        /// and <c>Batt_Loss_Mess</c> (13) nested <c>BattleLossMessage</c> field 1 (money lost).
        /// When <see cref="PboMoneyDebugLog.Enabled"/> is true, updates are appended to <c>logs/pbo-money-debug.log</c> (under the app base directory).
        /// </summary>
        public int Money => _money;

        /// <summary>Last prize from type 12 (field 13) or last cash delta from type 151 (<c>CashReceivedMessage.cash</c>), whichever updated most recently.</summary>
        public int LastBattleMoneyReward { get; private set; }

        /// <summary>Act-queue wild (150, no 18): true until the first C→S LEAD_SELECTION (Bat_Mov 7) is sent — <see cref="SendAttack"/> is a no-op until then so the server does not ignore moves.</summary>
        public bool IsActQueueWildWaitingForLeadAck
            => _wildBattleFromActQueueRem150 && IsInBattle && !_actQueueWildLeadAckSent;

        /// <summary>Act-queue wild: LEAD sent but last attack/item/run/switch not yet released by server traffic (auto-battle should not spam).</summary>
        public bool IsActQueueWildWaitingForBatMoveAck
            => _wildBattleFromActQueueRem150 && IsInBattle && _actQueueWildLeadAckSent && _actQueueWildBatMoveAwaitingServer;

        /// <summary>True when the current battle is using the V2 Showdown protocol (S→C type 150 INIT, format "gen9pbowildbattle").</summary>
        public bool IsShowdownBattle => _sdBattleActive;

        /// <summary>True when a V2 Showdown ACTION_REQUEST is pending and the bot has not yet responded.</summary>
        public bool IsShowdownActionRequestPending => _sdActionRequestPending;

        /// <summary>
        /// <c>LoginMessage.macAddress</c> sent on the last <see cref="Connect"/> — <see cref="ProtoBuilder.DeriveMacAddressForUsername"/> for the username (stable per account).
        /// </summary>
        public string LoginMacAddressUsed { get; private set; } = string.Empty;

        /// <summary>Party from login and updates (<c>Our_Poke_Mess</c> 27, HP sync 560).</summary>
        public IReadOnlyList<PboPartyPokemon> Party => _party;

        /// <summary>
        /// Max HP for UI (<c>current / max</c>): <see cref="_partyTrueMaxHp"/> from NPC/PVP battle init when known,
        /// otherwise <see cref="_partyMaxHpHint"/>. Returns <c>0</c> if neither is available yet.
        /// </summary>
        public int GetPartyMaxHpForDisplay(long databaseId)
        {
            if (databaseId <= 0) return 0;
            if (_partyTrueMaxHp.TryGetValue(databaseId, out int trueMax) && trueMax > 0)
                return trueMax;
            if (_partyMaxHpHint.TryGetValue(databaseId, out int hint) && hint > 0)
                return hint;
            return 0;
        }

        // ── Events ────────────────────────────────────────────────────────────
        public event Action                                      LoginSuccess;
        public event Action<string>                              LoginFailed;        // reason string
        /// <summary>S→C <c>Reg_Succ_Mess</c> (29): nested <c>regSuccessMessage</c> field 30 — echoed username and password.</summary>
        public event Action<string, string>                      RegistrationSucceeded;
        /// <summary>S→C <c>Reg_Fail_Mes</c> (21): nested <c>registrationFailure</c> field 22 — server error code (field 1).</summary>
        public event Action<int>                                 RegistrationFailed;
        public event Action<Exception>                           ConnectionClosed;

        /// <summary>Fired after TCP connect, immediately before the login packet is sent.</summary>
        public event Action                                      TcpConnected;

        /// <summary>Fired when Swit_Map_Mess (31) arrives. Args: mapId, posX, posY.</summary>
        public event Action<int, int, int>                       MapSwitched;

        /// <summary>Fired after a movement packet is sent and the local position is updated. Args: posX, posY.</summary>
        public event Action<int, int>                            PlayerMoved;

        /// <summary>Fired on Wild_Bat_Init_Mess (18) or Npc_Batt_Init_Mess (42).</summary>
        public event Action<bool>                                BattleStarted;      // isWild

        /// <summary>Fired on <c>Poke_Cat_Fail_Mess</c> (55) — arg: <c>pokeballId</c> from <c>PokemonCatchFailMessage</c>.</summary>
        public event Action<int>                                 WildPokemonCatchFailed;

        /// <summary><paramref name="wildBattleEnded"/> is true when the win was wild (type 12 or catch type 56), not NPC/PVP.</summary>
        public event Action<bool>                               BattleWon;          // Batt_Vic_Mess (12) or Poke_Cat_Succ_Mess (56)
        public event Action                                      BattleLost;         // Batt_Loss_Mess (13)
        public event Action                                      BattleTied;         // Batt_Tie_Mess (15)
        public event Action                                      BattleForceEnded;   // ForceEndBattleMessage (453)

        /// <summary>Fired on Swi_Req_Mess (14) — active pokemon fainted, must switch.</summary>
        public event Action                                      FaintSwitchRequired;

        /// <summary>Fired on Heal_Team_Mess (33).</summary>
        public event Action                                      HealTeamReceived;

        /// <summary>Fired on Yes_No_Ques_Mess (125). Args: npcId, npcMapId.</summary>
        public event Action<int, int>                            YesNoQuestion;

        /// <summary>Fired on Move_Learn_Req_Mess (65). Args: pokemonId, moveName, moveBankAction.</summary>
        public event Action<long, string, int>                   MoveLearnRequest;

        /// <summary>Fired on <c>Poke_Evo_Req_Mess</c> (64). Arg: server <c>partyNum</c> (field 1), or -1 if missing.</summary>
        public event Action<int>                                 PokemonEvolutionOffered;

        /// <summary>Fired on Client_Upd_Req_Mess (67).</summary>
        public event Action                                      ClientUpdateRequest;

        /// <summary>Fired when <see cref="BattleWonMovementDelayMs"/> has elapsed after a victory and movement is allowed again.</summary>
        public event Action                                      PostBattleVictoryMovementCooldownEnded;

        /// <summary>Fired on Mov_Req_Mess (30) — server requests a movement update.</summary>
        public event Action                                      MovementRequest;

        /// <summary>
        /// Fired when the V2 Showdown battle system sends an ACTION_REQUEST (type 150, sub-type 2).
        /// Args: <c>battleId</c> and a list of slot actions — each entry holds the raw <c>SdSlotRef</c> bytes
        /// (pass back unchanged in the response) and the available PBO move ids for that slot.
        /// Subscriber must call <see cref="SendSdActionResponse"/> with the chosen move ids.
        /// </summary>
        public event Action<long, List<(byte[] SlotRef, List<int> MoveIds, List<string> MoveNames, List<int> MovePps)>> ShowdownActionRequested;

        /// <summary>
        /// Fired when a V2 Showdown battle force-switches the player's fainted Pokémon (type 150, sub-type 2
        /// with <c>isForcedSwitch=1</c> in the slot request). Args: <c>battleId</c> and a list of slot entries —
        /// each carrying the raw <c>SdSlotRef</c> bytes and the available party indices the server will accept
        /// as switch targets (empty list = use <see cref="TryGetFaintSwitchPartyListIndex"/> as fallback).
        /// Subscriber must call <see cref="SendSdSwitchActionResponse"/> with the chosen party slot index.
        /// </summary>
        public event Action<long, List<(byte[] SlotRef, List<int> SwitchSlots)>> ShowdownForceSwitchRequested;

        /// <summary>Fired for every incoming packet with (typeId, body).</summary>
        public event Action<int, byte[]>                         RawPacket;

        /// <summary>Fired for every outgoing packet after it is written (typeId, body).</summary>
        public event Action<int, byte[]>                         RawPacketSent;

        /// <summary>High-level trace lines for UI/file log (battle sends, move learn). Prefix with tag in message is the subscriber’s job or use <c>[PBO][tag]</c> in text.</summary>
        public event Action<string>                              ClientTrace;

        /// <summary>When true, emit <see cref="ClientTrace"/> for each battle <c>Bat_Mov_Mes</c> send. Release builds default off (see constructor).</summary>
        public bool BattleSendTraceEnabled { get; set; } = true;

        /// <summary>
        /// When true, emit verbose move-learn diagnostics via <see cref="ClientTrace"/> with <c>[DBG]</c> prefix.
        /// Summary lines (S→C 65 summary, accept/decline, S→C 66 party update, level-up move hint) are always emitted regardless of this flag.
        /// Release builds default off (see constructor).
        /// </summary>
        public bool MoveLearnTraceEnabled { get; set; } = true;

        /// <summary>
        /// When true, on each S→C 65 emit <see cref="ClientTrace"/> lines tagged <c>[DIAG]</c>: shallow protobuf field dump, full message hex (after 0x00 0x01 prefix), and party snapshot including pending learn / level-up targets.
        /// Release builds default off (see constructor).
        /// </summary>
        public bool MoveLearnDiagSnapshotEnabled { get; set; } = true;

        /// <summary>When true, emit <see cref="ClientTrace"/> for <c>Lev_Up_Mess</c> (36): species, new level, and optional move names from field 5. Release builds default off (see constructor).</summary>
        public bool LevelUpTraceEnabled { get; set; } = true;

        /// <summary>When move name is missing on S→C 65 and <c>Lev_Up_Mess</c> (36) did not carry move strings in field 5, infer from <c>pbo_pokemondata.json</c> <c>levelUpMoves</c> using party <see cref="PboPartyPokemon.PokedexNum"/> and <see cref="PboPartyPokemon.Level"/> vs known move names.</summary>
        public bool MoveLearnGuessFromLearnsetEnabled { get; set; } = true;

        /// <summary>
        /// Delay before <see cref="SendMovement"/> / idle map+sync traffic after <c>Batt_Vic_Mess</c> (12). Default 500 ms; clamped when applied (0–300000).
        /// </summary>
        public int BattleWonMovementDelayMs { get; set; } = 500;

        /// <summary>True while <see cref="BattleWonMovementDelayMs"/> has not elapsed since the last battle victory.</summary>
        public bool IsBattleVictoryMovementCooldownActive
            => DateTime.UtcNow < _movementAllowedAfterBattleVictoryUtc;

        /// <summary>Money/party/battle flags changed (login, Our_Poke, HP sync, battle end, SetPlayerNotBattling 451).</summary>
        public event Action                                      PlayerStateUpdated;

        /// <summary>When true, <see cref="ExtendedSyncMovement"/> is raised for each extended map+sync step (verbose). Release builds default off (see constructor).</summary>
        public bool ExtendedSyncMovementLogEnabled { get; set; } = true;

        /// <summary>Fired when a logical move sends extended <c>Movement_Mess</c> (map + sync fields), before the 2 wire packets.</summary>
        public event Action<string>                               ExtendedSyncMovement;

        /// <summary>Fired when <see cref="ExtendedSyncSameTileReloginThreshold"/> consecutive extended map+sync moves end on the same tile (tile X, tile Y).</summary>
        public event Action<int, int>                             ExtendedSyncSameTileStuck;

        // ── Constructor ───────────────────────────────────────────────────────
        public GameClient(GameConnection connection)
        {
            _conn = connection ?? throw new ArgumentNullException("connection");
#if !DEBUG
            BattleSendTraceEnabled = false;
            MoveLearnTraceEnabled = false;
            MoveLearnDiagSnapshotEnabled = false;
            LevelUpTraceEnabled = false;
            ExtendedSyncMovementLogEnabled = false;
#endif
            _conn.Connected    += OnConnected;
            _conn.Disconnected += OnDisconnected;
            _conn.PacketReceived += OnPacketReceived;
            _conn.PacketSent += OnPacketSentBody;
        }

        private void EmitClientTrace(string tag, string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            ClientTrace?.Invoke("[PBO][" + tag + "] " + message);
        }

        /// <summary>Display name from <c>pbo_pokemondata.json</c>, or <c>#dex</c>, or <c>Pokémon</c> when <paramref name="pokedexNum"/> is 0.</summary>
        public static string FormatPokedexSpeciesDisplayName(int pokedexNum)
        {
            if (pokedexNum > 0 && PboPokedexCatalog.TryGetName(pokedexNum, out string nm) && !string.IsNullOrEmpty(nm))
                return nm;
            return pokedexNum > 0 ? ("#" + pokedexNum) : "Pokémon";
        }

        private static bool TryExtractEventFormSuffixFromSpeciesKey(string speciesKey, out int suffixNumber)
        {
            suffixNumber = 0;
            if (string.IsNullOrWhiteSpace(speciesKey))
                return false;

            int end = speciesKey.Length - 1;
            int startDigits = end;
            while (startDigits >= 0 && char.IsDigit(speciesKey[startDigits]))
                startDigits--;
            if (startDigits == end || startDigits < 0)
                return false;

            char marker = char.ToLowerInvariant(speciesKey[startDigits]);
            if (marker != 'e')
                return false;

            if (!int.TryParse(speciesKey.Substring(startDigits + 1, end - startDigits), out int parsed) || parsed <= 0)
                return false;

            suffixNumber = parsed;
            return true;
        }

        private static bool HasShowdownE5Suffix(string speciesKey)
        {
            if (string.IsNullOrWhiteSpace(speciesKey))
                return false;
            return speciesKey.EndsWith("e5", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsWildShowdownAlternateForm(string speciesKey, int formIndex)
        {
            if (HasShowdownE5Suffix(speciesKey))
                return true;
            if (TryExtractEventFormSuffixFromSpeciesKey(speciesKey, out int suffix) && suffix > 0)
                return true;
            return formIndex > 0;
        }

        private static string BuildWildCatchFormName(int pokedexNum, string speciesKey, int formIndex)
        {
            string baseName = FormatPokedexSpeciesDisplayName(pokedexNum);
            if (TryExtractEventFormSuffixFromSpeciesKey(speciesKey, out int suffix) && suffix > 0)
                return baseName + "-E" + suffix;
            if (formIndex > 0)
                return baseName + "-E" + formIndex;
            return baseName;
        }

        private static string FormatSpeciesFromDex(int pokedexNum) => FormatPokedexSpeciesDisplayName(pokedexNum);

        private string FormatPartyMonSpeciesForLog(long databaseId)
        {
            if (databaseId <= 0) return "Pokémon (id not resolved)";
            for (int i = 0; i < _party.Count; i++)
            {
                if (_party[i].DatabaseId != databaseId) continue;
                return FormatSpeciesFromDex(_party[i].PokedexNum);
            }
            return "Pokémon db id " + databaseId;
        }

        private static string HexPreview(byte[] body, int start, int maxLen)
        {
            if (body == null || start < 0 || start >= body.Length) return "";
            int n = Math.Min(maxLen, body.Length - start);
            var sb = new StringBuilder(n * 3);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(body[start + i].ToString("X2"));
            }
            if (start + n < body.Length) sb.Append(" …");
            return sb.ToString();
        }

        private void EmitMoveLearnDbg(string message)
        {
            if (MoveLearnTraceEnabled && !string.IsNullOrEmpty(message))
                EmitClientTrace("MoveLearn", "[DBG] " + message);
        }

        private static string FormatMoveBankActionDbg(int moveBankAction)
        {
            switch (moveBankAction)
            {
                case 1:  return "1=BANK_MOVE_ADD";
                case 2:  return "2=BANK_MOVE_IGNORE";
                case 3:  return "3=BANK_HAS_EMPTY_SLOTS";
                case 4:  return "4=MOVE_BANK_LEVEL_ZERO_NO_SLOTS";
                case 5:  return "5=BANK_NO_MOVE_TO_REPLACE";
                case 6:  return "6=BANK_ALREADY_HAS_MOVE";
                default: return moveBankAction + "=(see proto MoveBankUpdateAction)";
            }
        }

        private static string FormatPartyMonLearnSnapshot(PboPartyPokemon mon)
        {
            if (mon == null) return "(null)";
            var sb = new StringBuilder(160);
            sb.Append("dex=").Append(mon.PokedexNum).Append(" lvl=").Append(mon.Level).Append(" partySlot=").Append(mon.Slot).Append(" dbId=").Append(mon.DatabaseId);
            sb.Append(" moves[");
            if (mon.Moves != null)
            {
                for (int i = 0; i < mon.Moves.Count; i++)
                {
                    var m = mon.Moves[i];
                    if (i > 0) sb.Append(' ');
                    if (m == null) { sb.Append("(null)"); continue; }
                    sb.Append("s").Append(m.SlotNum).Append(":id").Append(m.MoveId).Append(":'").Append(m.Name ?? "").Append('\'');
                }
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>Full party + <see cref="_pendingLearnMoveByPokeId"/> / <see cref="_pendingLevelUpTargetByPokeId"/> for S→C 65 support logs.</summary>
        private string FormatFullPartyLearnDiagSnapshot()
        {
            var sb = new StringBuilder(_party.Count * 180 + 32);
            sb.Append("count=").Append(_party.Count);
            for (int i = 0; i < _party.Count; i++)
            {
                var p = _party[i];
                sb.Append(" | [").Append(i).Append("] ").Append(FormatPartyMonLearnSnapshot(p));
                if (_pendingLearnMoveByPokeId.TryGetValue(p.DatabaseId, out string pend) && !string.IsNullOrWhiteSpace(pend))
                    sb.Append(" pendingMove='").Append(pend).Append('\'');
                if (_pendingLevelUpTargetByPokeId.TryGetValue(p.DatabaseId, out int tgt) && tgt > 0)
                    sb.Append(" pendingLv=").Append(tgt);
            }
            return sb.ToString();
        }

        private void EmitMoveLearn65Diag(byte[] body)
        {
            if (!MoveLearnDiagSnapshotEnabled || body == null) return;
            int dataOff = body.Length > 2 ? 2 : 0;
            int dataLen = Math.Max(0, body.Length - dataOff);
            EmitClientTrace("MoveLearn", "[DIAG] S→C 65 raw: totalBytes=" + body.Length + " protoAfterPrefix=" + dataLen);
            if (dataLen > 0)
            {
                try
                {
                    string fields = new ProtoReader(body, dataOff, dataLen).FormatShallowFieldDump(128, 12000);
                    EmitClientTrace("MoveLearn", "[DIAG] S→C 65 shallowFieldDump: " + fields);
                }
                catch (Exception ex)
                {
                    EmitClientTrace("MoveLearn", "[DIAG] S→C 65 shallowFieldDump failed: " + ex.Message);
                }
                const int hexChunk = 48;
                for (int i = 0; i < dataLen; i += hexChunk)
                {
                    string hx = HexPreview(body, dataOff + i, Math.Min(hexChunk, dataLen - i));
                    EmitClientTrace("MoveLearn", "[DIAG] S→C 65 hex offset+" + i + ": " + hx);
                }
            }
            try
            {
                EmitClientTrace("MoveLearn", "[DIAG] party snapshot: " + FormatFullPartyLearnDiagSnapshot());
            }
            catch (Exception ex)
            {
                EmitClientTrace("MoveLearn", "[DIAG] party snapshot failed: " + ex.Message);
            }
        }

        // ── Public API ────────────────────────────────────────────────────────

        /// <summary>Connects to the server and sends the login packet.</summary>
        public void Connect(string username, string password)
        {
            _pendingRegisterRequest = null;
            _username = username;
            _password = password;
            LoginMacAddressUsed = ProtoBuilder.DeriveMacAddressForUsername(username);
            IsLoggedIn = false;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            _rankedPvpMatchOfferPending = false;
            CurrentMapId = 0;
            CurrentPosX  = 0;
            CurrentPosY  = 0;
            PositionUsesTileIndices = false;
            LoadedBlazeMap = null;
            _party.Clear();
            _partyMaxHpHint.Clear();
            _partyTrueMaxHp.Clear();
            _yesNoPendingNpcId = 0;
            _yesNoPendingNpcMapId = 0;
            _npcInteractionTapNotBeforeUtc = DateTime.MinValue;
            DisposeLootBoxScheduledTimers();
            _lootBoxFallbackTapGeneration = 0;
            _awaitingLootBoxTapForItemId = 0;
            _pendingLearnMoveByPokeId.Clear();
            _pendingLevelUpTargetByPokeId.Clear();
            _suppressCompact65LearnUntilUtc.Clear();
            CancelProactiveLearnTimer();
            CancelActQueueWildLeadAckTimer();
            _actQueueWildLastExpPartyListIndex = -1;
            _actQueueWildLeadAckSent = false;
            _money = 0;
            PboMoneyDebugLog.Write("Session", "Connect: money cleared to 0");
            _battleSessionKind = PboBattleSessionKind.None;
            ResetBattlePartySlotHint();
            ClearInventory();
            lock (_handshakeLock)
            {
                _postLoginHandshakeSent = false;
            }
            _stepsSinceExtendedSync = 0;
            _lastMinimalMovementWire = -1;
            _forceExtendedNextMovement = false;
            _bypassExtendedSyncThrottleOnce = false;
            _extendedSyncNotBeforeUtc = DateTime.MinValue;
            _extendedStuckTrackTx = int.MinValue;
            _extendedStuckSinceUtc = DateTime.UtcNow;
            ResetExtendedSyncSameTileStreakTracking();
            _conn.Connect();
        }

        /// <summary>
        /// Opens the TCP connection and sends <c>Reg_Mes</c> (type 2) instead of login.
        /// Listen for <see cref="RegistrationSucceeded"/> (type 29 / field 30) or <see cref="RegistrationFailed"/> (type 21 / field 22).
        /// Call <see cref="Connect"/> for a normal session after disconnecting, or reuse this connection only if your flow allows.
        /// </summary>
        public void ConnectToRegister(PboRegisterAccountRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (!request.IsValid)
                throw new ArgumentException("Register requires non-empty username, password, and email.", nameof(request));

            _pendingRegisterRequest = request;
            _username = request.UserName.Trim();
            _password = request.Password;
            LoginMacAddressUsed = ProtoBuilder.DeriveMacAddressForUsername(_username);
            IsLoggedIn = false;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            _rankedPvpMatchOfferPending = false;
            CurrentMapId = 0;
            CurrentPosX = 0;
            CurrentPosY = 0;
            PositionUsesTileIndices = false;
            LoadedBlazeMap = null;
            _party.Clear();
            _partyMaxHpHint.Clear();
            _partyTrueMaxHp.Clear();
            _yesNoPendingNpcId = 0;
            _yesNoPendingNpcMapId = 0;
            _npcInteractionTapNotBeforeUtc = DateTime.MinValue;
            DisposeLootBoxScheduledTimers();
            _lootBoxFallbackTapGeneration = 0;
            _awaitingLootBoxTapForItemId = 0;
            _pendingLearnMoveByPokeId.Clear();
            _pendingLevelUpTargetByPokeId.Clear();
            _suppressCompact65LearnUntilUtc.Clear();
            CancelProactiveLearnTimer();
            CancelActQueueWildLeadAckTimer();
            _actQueueWildLastExpPartyListIndex = -1;
            _actQueueWildLeadAckSent = false;
            _money = 0;
            PboMoneyDebugLog.Write("Session", "ConnectToRegister: money cleared to 0");
            _battleSessionKind = PboBattleSessionKind.None;
            ResetBattlePartySlotHint();
            ClearInventory();
            lock (_handshakeLock)
            {
                _postLoginHandshakeSent = false;
            }
            _stepsSinceExtendedSync = 0;
            _lastMinimalMovementWire = -1;
            _forceExtendedNextMovement = false;
            _bypassExtendedSyncThrottleOnce = false;
            _extendedSyncNotBeforeUtc = DateTime.MinValue;
            _extendedStuckTrackTx = int.MinValue;
            _extendedStuckSinceUtc = DateTime.UtcNow;
            ResetExtendedSyncSameTileStreakTracking();
            _conn.Connect();
        }

        private void ResetMinimalMovementBurstPairing() => _lastMinimalMovementWire = -1;

        private void ResetExtendedSyncSameTileStreakTracking()
        {
            _extendedSyncSameTileStreak = 0;
            _extendedSyncSameTileLastTx = int.MinValue;
            _extendedSyncSameTileLastTy = 0;
            _extendedSyncMap506SameTileAnchorUtc = DateTime.MinValue;
        }

        public void Disconnect() => _conn.Close();

        private void ClearInventory()
        {
            _inventoryByItemId.Clear();
            _inventoryItems.Clear();
        }

        private void RebuildInventoryItems()
        {
            _inventoryItems.Clear();
            foreach (var kv in _inventoryByItemId)
                _inventoryItems.Add(new PboInventoryItem(kv.Key, kv.Value));

            // Keep UI stable between updates.
            _inventoryItems.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));
        }

        private void NotifyInventoryUpdated()
            => InventoryUpdated?.Invoke();

        /// <summary>
        /// Walkability in the same units as <see cref="CurrentPosX"/> / <see cref="CurrentPosY"/>
        /// (see <see cref="PositionUsesTileIndices"/>). For A* on tiles use <see cref="IsWalkableTile"/>.
        /// </summary>
        public bool IsTileWalkable(int x, int y)
        {
            if (LoadedBlazeMap == null) return true;
            return PositionUsesTileIndices
                ? LoadedBlazeMap.IsWalkable(x, y)
                : LoadedBlazeMap.IsWalkablePixel(x, y);
        }

        public bool IsWalkableTile(int tx, int ty)
        {
            if (LoadedBlazeMap == null) return true;
            var m = LoadedBlazeMap;
            if (m.MapId == MapIdEventInstance1000001
                && m.InBounds(tx, ty)
                && ((tx == Map1000001ForceWalkableTx1 && ty == Map1000001ForceWalkableTy1)
                    || (tx == Map1000001ForceWalkableTx2 && ty == Map1000001ForceWalkableTy2)
                    || (tx >= Map1000001PinkWalkableMinX && tx <= Map1000001PinkWalkableMaxX
                        && ty >= Map1000001PinkWalkableMinY && ty <= Map1000001PinkWalkableMaxY)))
                return true;
            if (!m.IsWalkable(tx, ty))
            {
                // Route 506 map paints pink/purple editor rectangles that are server-walkable.
                // Treat those as walkable by default for both manual movement and script pathfinding.
                if (m.MapId != MapIdRoute506)
                    return false;
            }
            if (m.MapId == 501
                && ((tx == Map501AvoidStepTx1 && ty == Map501AvoidStepTy1)
                    || (tx == Map501AvoidStepTx2 && ty == Map501AvoidStepTy2)
                    || (tx == Map501AvoidStepTx3 && ty == Map501AvoidStepTy3)))
                return false;
            if (m.MapId == 505 && tx == Map505AvoidStepTx1 && ty == Map505AvoidStepTy1)
                return false;
            if (m.MapId == MapIdEventInstance1000001
                && ((tx == Map1000001AvoidStepTx1 && ty == Map1000001AvoidStepTy1)
                    || (tx == Map1000001AvoidStepTx2 && ty == Map1000001AvoidStepTy2)
                    || (tx == Map1000001AvoidStepTx3 && ty == Map1000001AvoidStepTy3)))
                return false;
            return true;
        }

        /// <summary>
        /// When true (event route), map <b>503</b> only ignores <c>CollisionMain</c> for steps — pink / story walls are server-walkable but often still red in <c>.blaze</c>. Map <b>502</b> always uses full <c>CollisionMain</c> (avoid red rectangles). Ledges and bounds are still enforced on 503.
        /// Cleared when botting stops; see <c>PboNurseGrindRoutine</c> preset <c>heal505_event</c>.
        /// </summary>
        public bool RelaxedCollisionEventDungeon502503 { get; set; }

        /// <summary>
        /// One orthogonal step between tile cells: no <c>CollisionMain</c> block on the destination, destination not an NPC tile (<see cref="PboBlazeMap.IsNpcOccupiedTile"/>), and no one-way ledge blocking entry (see <see cref="PboBlazeMap.IsWalkableStep"/>).
        /// Map <b>501</b>: destinations on <c>LedgeDown</c>/<c>LedgeLeft</c> (orange in the map UI) are rejected so routing goes around thin ledge paint; <see cref="Map501AvoidStepTx1"/>,<see cref="Map501AvoidStepTy1"/> and <see cref="Map501AvoidStepTx2"/>,<see cref="Map501AvoidStepTy2"/> reject known red tiles not in <c>.blaze</c>.
        /// Map <b>502</b>: destinations <see cref="Map502AvoidStepTx1"/>,<see cref="Map502AvoidStepTy1"/> and <see cref="Map502AvoidStepTx2"/>,<see cref="Map502AvoidStepTy2"/> are never used as step targets; column <see cref="Map502Return501WarpColumnTx"/> for <c>y</c> in <see cref="Map502Return501WarpMinTy"/>..<see cref="Map502Return501WarpMaxTy"/> is the return warp to grass 501.
        /// Map <b>1000001</b>: destinations <see cref="Map1000001AvoidStepTx1"/>,<see cref="Map1000001AvoidStepTy1"/> and <see cref="Map1000001AvoidStepTx2"/>,<see cref="Map1000001AvoidStepTy2"/> (red blocks in map UI).
        /// Map <b>505</b>: destination <see cref="Map505AvoidStepTx1"/>,<see cref="Map505AvoidStepTy1"/> (server red on heal corridor row y=5, often missing in <c>.blaze</c>).
        /// Coordinates are Tiled tile indices (same as <see cref="IsWalkableTile"/>).
        /// </summary>
        public bool IsWalkableStep(int fromTx, int fromTy, int toTx, int toTy)
        {
            if (LoadedBlazeMap == null) return true;
            var m = LoadedBlazeMap;
            if (RelaxedCollisionEventDungeon502503 && m.MapId == 503)
            {
                if (!m.InBounds(toTx, toTy)) return false;
                if (m.IsLedgeBlockingStep(fromTx, fromTy, toTx, toTy)) return false;
                return true;
            }
            bool blazeStep = m.IsWalkableStep(fromTx, fromTy, toTx, toTy);
            if (!blazeStep
                && m.MapId == MapIdEventInstance1000001
                && Math.Abs(toTx - fromTx) + Math.Abs(toTy - fromTy) == 1
                && m.InBounds(toTx, toTy)
                && ((toTx == Map1000001ForceWalkableTx1 && toTy == Map1000001ForceWalkableTy1)
                    || (toTx == Map1000001ForceWalkableTx2 && toTy == Map1000001ForceWalkableTy2)
                    || (toTx >= Map1000001PinkWalkableMinX && toTx <= Map1000001PinkWalkableMaxX
                        && toTy >= Map1000001PinkWalkableMinY && toTy <= Map1000001PinkWalkableMaxY)))
                blazeStep = true;
            if (!blazeStep
                && m.MapId == MapIdRoute506
                && Math.Abs(toTx - fromTx) + Math.Abs(toTy - fromTy) == 1
                && m.InBounds(toTx, toTy)
                && !m.IsNpcOccupiedTile(toTx, toTy)
                && !m.IsLedgeBlockingStep(fromTx, fromTy, toTx, toTy))
            {
                // Route 506: pink/purple rectangles are walkable in the live game but often blocked in .blaze.
                blazeStep = true;
            }
            if (!blazeStep)
                return false;
            if (m.MapId == 501 && m.IsLedgeMarkedTile(toTx, toTy))
                return false;
            if (m.MapId == 501
                && ((toTx == Map501AvoidStepTx1 && toTy == Map501AvoidStepTy1)
                    || (toTx == Map501AvoidStepTx2 && toTy == Map501AvoidStepTy2)
                    || (toTx == Map501AvoidStepTx3 && toTy == Map501AvoidStepTy3)))
                return false;
            if (m.MapId == MapIdEventHall502
                && ((toTx == Map502AvoidStepTx1 && toTy == Map502AvoidStepTy1)
                    || (toTx == Map502AvoidStepTx2 && toTy == Map502AvoidStepTy2)
                    || (toTx == Map502Return501WarpColumnTx && toTy >= Map502Return501WarpMinTy && toTy <= Map502Return501WarpMaxTy)))
                return false;
            if (m.MapId == MapIdEventInstance1000001
                && ((toTx == Map1000001AvoidStepTx1 && toTy == Map1000001AvoidStepTy1)
                    || (toTx == Map1000001AvoidStepTx2 && toTy == Map1000001AvoidStepTy2)
                    || (toTx == Map1000001AvoidStepTx3 && toTy == Map1000001AvoidStepTy3)))
                return false;
            if (m.MapId == 1000002 && toTx == Map1000002AvoidStepTx1 && toTy == Map1000002AvoidStepTy1)
                return false;
            if (m.MapId == 505 && toTx == Map505AvoidStepTx1 && toTy == Map505AvoidStepTy1)
                return false;
            return true;
        }

        /// <summary>
        /// Tiled column index. In pixel mode: <c>worldPixelX / TileWidth</c> (default tile width 32 → divide by 32).
        /// In tile-index mode: <see cref="CurrentPosX"/> is already a column.
        /// </summary>
        public int GetPlayerTileX()
        {
            var m = LoadedBlazeMap;
            if (m == null)
                return PositionUsesTileIndices ? CurrentPosX : CurrentPosX / 32;
            return PositionUsesTileIndices ? CurrentPosX : m.PixelToTileX(CurrentPosX);
        }

        /// <summary>
        /// Tiled row index. In pixel mode: <see cref="PboBlazeMap.PixelToTileY"/> (world Y, bottom origin, then mapped to Tiled rows).
        /// In tile-index mode: <see cref="CurrentPosY"/> is already a row.
        /// </summary>
        public int GetPlayerTileY()
        {
            var m = LoadedBlazeMap;
            if (m == null)
                return PositionUsesTileIndices ? CurrentPosY : CurrentPosY / 32;
            return PositionUsesTileIndices ? CurrentPosY : m.PixelToTileY(CurrentPosY);
        }

        private void TryReloadBlazeMap()
        {
            LoadedBlazeMap = null;
            int mid = CurrentMapId;
            if (mid <= 0 || string.IsNullOrWhiteSpace(MapsAssetDirectory)) return;
            try
            {
                string dir = MapsAssetDirectory.Trim();
                string fp = Path.Combine(dir, mid + ".blaze");
                if (PboBlazeMap.TryLoadFile(fp, mid, out PboBlazeMap m))
                    LoadedBlazeMap = m;
            }
            catch
            {
                // keep null
            }
        }

        /// <param name="authoritativePixelsFromSync">True for Sync_Upd (48); server uses pixel coords there.</param>
        private void RefreshPositionUnits(bool authoritativePixelsFromSync, int posX, int posY)
        {
            switch (PositionUnits)
            {
                case PlayerPositionUnits.Pixels:
                    PositionUsesTileIndices = false;
                    return;
                case PlayerPositionUnits.Tiles:
                    PositionUsesTileIndices = true;
                    return;
                default:
                    if (authoritativePixelsFromSync)
                    {
                        PositionUsesTileIndices = false;
                        return;
                    }

                    var m = LoadedBlazeMap;
                    if (m == null)
                    {
                        PositionUsesTileIndices = false;
                        return;
                    }

                    int tw = m.TileWidth, th = m.TileHeight;
                    bool aligned = posX % tw == 0 && posY % th == 0;
                    bool largePixel = posX >= tw || posY >= th;
                    bool pixelLike = aligned && (largePixel || (posX == 0 && posY == 0));
                    bool inTileBounds = posX >= 0 && posY >= 0 && posX < m.Width && posY < m.Height;
                    PositionUsesTileIndices = inTileBounds && !pixelLike;
                    return;
            }
        }

        // ── Send helpers ──────────────────────────────────────────────────────

        public void SendMovement(GameDirection dir)
        {
            if (IsPostBattleVictoryMovementBlocked())
                return;
            bool ext = SendMovementPackets(dir, CurrentMapId);
            ApplyMovementLocally(dir);
            if (ext)
                RaiseExtendedSyncMovementLog(dir, CurrentMapId);
        }

        /// <summary>
        /// Movement with map/door context: <paramref name="doorTargetMapId"/> non-zero uses that map id (warp);
        /// zero uses <see cref="CurrentMapId"/>.
        /// </summary>
        public void SendMovement(GameDirection dir, int doorTargetMapId)
        {
            if (IsPostBattleVictoryMovementBlocked())
                return;
            int mapForPacket = doorTargetMapId != 0 ? doorTargetMapId : CurrentMapId;
            bool ext = SendMovementPackets(dir, mapForPacket);
            ApplyMovementLocally(dir);
            if (ext)
                RaiseExtendedSyncMovementLog(dir, mapForPacket);
        }

        /// <summary>
        /// Single <c>Movement_Mess</c> with inner fields 4–5 set (inspector: opens NPC Yes/No on map 503 access). Does not apply local tile movement.
        /// </summary>
        /// <param name="bypassCooldown">When true, ignores anti-spam cooldown (Map UI manual tap).</param>
        public bool TrySendNpcInteractionMovementTap(GameDirection dir, int cooldownMs = 2000, bool bypassCooldown = false)
        {
            if (IsPostBattleVictoryMovementBlocked())
                return false;
            DateTime now = DateTime.UtcNow;
            if (!bypassCooldown && now < _npcInteractionTapNotBeforeUtc)
                return false;
            if (!bypassCooldown)
                _npcInteractionTapNotBeforeUtc = now.AddMilliseconds(Math.Max(100, cooldownMs));
            _conn.Send(ProtoBuilder.BuildMovementPacketNpcInteractionTap(dir.ToWire()));
            return true;
        }

        /// <summary>
        /// Single minimal <c>Movement_Mess</c> (inner direction only — no fields 4–5). Does not apply local tile movement.
        /// Inspector on map <see cref="MapIdEventInstance1000001"/> heal: C→S type 5 often shows inner length 2 (<c>08 XX</c>) before S→C 125, unlike map 503 access inner 4–5 tap.
        /// </summary>
        public bool TrySendMinimalMovementBumpNoLocalApply(GameDirection dir, int cooldownMs = 2000, bool bypassCooldown = false)
        {
            if (IsPostBattleVictoryMovementBlocked())
                return false;
            DateTime now = DateTime.UtcNow;
            if (!bypassCooldown && now < _npcInteractionTapNotBeforeUtc)
                return false;
            if (!bypassCooldown)
                _npcInteractionTapNotBeforeUtc = now.AddMilliseconds(Math.Max(100, cooldownMs));
            _conn.Send(ProtoBuilder.BuildMovementPacket(dir.ToWire()));
            return true;
        }

        /// <summary>Npc id from the last S→C 125 handled (0 if parse failed before auto-yes).</summary>
        public int PendingYesNoNpcId => _yesNoPendingNpcId;

        /// <summary>Npc map id from the last S→C 125 handled (0 if parse failed).</summary>
        public int PendingYesNoNpcMapId => _yesNoPendingNpcMapId;

        /// <summary>
        /// Sends <c>Yes_No_Ques_Resp_Mess</c> (126) using pending ids from the last 125, or when <paramref name="use503InspectorFallback"/> is true
        /// uses inspector fallbacks: map <see cref="MapIdEventHall503"/> → <see cref="Map503EventAccessNpcId"/> / <see cref="Map503EventAccessNpcMapId"/>;
        /// map <see cref="MapIdEventInstance1000001"/> → <see cref="Map1000001HealNpcId"/> / <see cref="MapIdEventInstance1000001"/>.
        /// </summary>
        public void SendYesNoHelp(bool yes = true, bool use503InspectorFallback = true)
        {
            int nid = _yesNoPendingNpcId;
            int mid = _yesNoPendingNpcMapId;
            if (nid <= 0 || mid <= 0)
            {
                if (!use503InspectorFallback)
                    return;
                if (CurrentMapId == MapIdEventHall503)
                {
                    nid = Map503EventAccessNpcId;
                    mid = Map503EventAccessNpcMapId;
                }
                else if (CurrentMapId == MapIdEventInstance1000001)
                {
                    nid = Map1000001HealNpcId;
                    mid = MapIdEventInstance1000001;
                }
                else
                    return;
            }
            SendYesNoResponse(yes, nid, mid);
        }

        /// <summary>Forces the next <see cref="SendMovement"/> to prefer extended map+sync when <see cref="ExtendedMapSyncMovementEnabled"/> and <see cref="ExtendedMovementMinIntervalMs"/> allow.</summary>
        public void PrepareNextMovementAsExtendedSync()
        {
            lock (_movementCadenceLock)
            {
                if (!ExtendedMapSyncMovementEnabled)
                    return;
                _forceExtendedNextMovement = true;
            }
        }

        /// <summary>Next step uses extended map+sync immediately (bypasses inter-sync throttle once). Use for manual map UI, warp tiles, and first step after map load — not for every grind tick.</summary>
        public void PrepareNextMovementWithImmediateMapSync()
        {
            lock (_movementCadenceLock)
            {
                _forceExtendedNextMovement = true;
                _bypassExtendedSyncThrottleOnce = true;
            }
        }

        /// <summary>
        /// Clears <see cref="PrepareNextMovementAsExtendedSync"/> / <see cref="PrepareNextMovementWithImmediateMapSync"/> flags without sending.
        /// Nurse grind calls this once per loop tick so a stale UI “sync next” preference cannot make every step extended.
        /// </summary>
        public void CancelPendingMovementExtendedOverride()
        {
            lock (_movementCadenceLock)
            {
                _forceExtendedNextMovement = false;
                _bypassExtendedSyncThrottleOnce = false;
            }
        }

        /// <summary>One logical move in <paramref name="dir"/> using extended map+sync immediately (for manual resync).</summary>
        public void TriggerSyncMovementNow(GameDirection dir = GameDirection.Up)
        {
            PrepareNextMovementWithImmediateMapSync();
            SendMovement(dir);
        }

        /// <summary>
        /// <see cref="ExtendedMapSyncMovementEnabled"/>: when true (default), periodic N-step or grind-flag extended <c>Movement_Mess</c> (map + sync only). When false, those are off; <see cref="PrepareNextMovementWithImmediateMapSync"/> still sends extended once (warp / map UI via <c>_bypassExtendedSyncThrottleOnce</c>).
        /// Minimal-only path: <b>two</b> identical packets when the wire direction <i>changes</i> from a known prior wire; <b>one</b> when continuing the same direction or first minimal after reset (<c>_lastMinimalMovementWire &lt; 0</c>).
        /// Throttle: if extended is due but inside <see cref="ExtendedMovementMinIntervalMs"/>, sends minimal-only and retries later.
        /// <see cref="ExtendedSyncOnlyAfterStuckSeconds"/> &gt; 0 changes periodic eligibility to same-tile dwell time (only when extended sync is enabled).
        /// </summary>
        private bool SendMovementPackets(GameDirection dir, int mapForPacket)
        {
            DateTime now = DateTime.UtcNow;

            bool useExtended;
            int syncEveryN;
            lock (_movementCadenceLock)
            {
                if (_movementSyncEveryNSteps < 2)
                    _movementSyncEveryNSteps = 2;
                else if (_movementSyncEveryNSteps > 999)
                    _movementSyncEveryNSteps = 999;
                syncEveryN = _movementSyncEveryNSteps;

                int tileX = GetPlayerTileX();
                int tileY = GetPlayerTileY();
                if (_extendedStuckTrackTx == int.MinValue || tileX != _extendedStuckTrackTx || tileY != _extendedStuckTrackTy)
                {
                    _extendedStuckTrackTx = tileX;
                    _extendedStuckTrackTy = tileY;
                    _extendedStuckSinceUtc = now;
                }

                int stuckSec = _extendedSyncOnlyAfterStuckSeconds;
                bool stuckOnly = stuckSec > 0;
                bool stuckLongEnough = stuckOnly && (now - _extendedStuckSinceUtc).TotalSeconds >= stuckSec;
                bool forceExtended = _forceExtendedNextMovement;

                if (!stuckOnly)
                    _stepsSinceExtendedSync++;

                bool periodicEligible = stuckOnly ? stuckLongEnough : (_stepsSinceExtendedSync >= syncEveryN);
                bool wantPeriodicExtended = ExtendedMapSyncMovementEnabled && periodicEligible;
                bool wantForceExtended = ExtendedMapSyncMovementEnabled && forceExtended;
                bool wantExtended = mapForPacket > 0 && (wantPeriodicExtended || wantForceExtended || _bypassExtendedSyncThrottleOnce);
                useExtended = wantExtended && (_bypassExtendedSyncThrottleOnce || now >= _extendedSyncNotBeforeUtc);

                if (useExtended)
                {
                    _stepsSinceExtendedSync = 0;
                    _forceExtendedNextMovement = false;
                    _bypassExtendedSyncThrottleOnce = false;
                    _extendedSyncNotBeforeUtc = now.AddMilliseconds(_extendedMovementMinIntervalMs);
                    if (stuckOnly && stuckLongEnough && !forceExtended)
                        _extendedStuckSinceUtc = now;
                }
                else if (wantExtended && !useExtended)
                {
                    if (!stuckOnly)
                        _stepsSinceExtendedSync--;
                }

                int wire = dir.ToWire();
                byte[] minimal = ProtoBuilder.BuildMovementPacket(wire);
                if (useExtended)
                {
                    _conn.Send(ProtoBuilder.BuildMovementPacketWithMapContext(wire, mapForPacket));
                    _lastMinimalMovementWire = wire;
                }
                else
                {
                    // Double burst only when changing direction from a known prior wire — not on cold start (-1).
                    // Official client: first Movement_Mess after login = single; 1→2 = two frames ~1 ms apart.
                    bool directionChanged = _lastMinimalMovementWire >= 0 && _lastMinimalMovementWire != wire;
                    if (directionChanged)
                    {
                        _conn.Send(minimal);
                        _conn.Send(minimal);
                    }
                    else
                        _conn.Send(minimal);
                    _lastMinimalMovementWire = wire;
                    if (!ExtendedMapSyncMovementEnabled)
                        _forceExtendedNextMovement = false;
                }
            }

            return useExtended;
        }

        private void RaiseExtendedSyncMovementLog(GameDirection dir, int mapForPacket)
        {
            int tx = GetPlayerTileX();
            int ty = GetPlayerTileY();
            int n = _movementSyncEveryNSteps < 2 ? 2 : _movementSyncEveryNSteps;
            if (ExtendedSyncMovementLogEnabled)
                ExtendedSyncMovement?.Invoke("[Move] Sync movement (map+sync + tap) " + dir.ToLabel() + "  mapId=" + mapForPacket + "  tiles (" + tx + ", " + ty + ")  syncEveryN=" + n);

            int thBase = _extendedSyncSameTileReloginThreshold;
            if (thBase <= 0)
                return;
            if (IsEventInstance1000001NurseZoneSuppressSameTileRelogin(mapForPacket, tx, ty))
            {
                ResetExtendedSyncSameTileStreakTracking();
                return;
            }

            bool map506 = mapForPacket == MapIdRoute506;
            int th = thBase;
            if (map506)
            {
                long scaled = (long)thBase * Map506ExtendedSyncSameTileReloginStreakMultiplier;
                th = scaled > 999 ? 999 : (int)scaled;
            }

            if (_extendedSyncSameTileLastTx == int.MinValue || tx != _extendedSyncSameTileLastTx || ty != _extendedSyncSameTileLastTy)
            {
                _extendedSyncSameTileLastTx = tx;
                _extendedSyncSameTileLastTy = ty;
                _extendedSyncSameTileStreak = 1;
                _extendedSyncMap506SameTileAnchorUtc = map506 ? DateTime.UtcNow : DateTime.MinValue;
                return;
            }
            _extendedSyncSameTileStreak++;
            if (_extendedSyncSameTileStreak < th)
                return;

            if (map506)
            {
                if (_extendedSyncMap506SameTileAnchorUtc == DateTime.MinValue)
                    _extendedSyncMap506SameTileAnchorUtc = DateTime.UtcNow;
                if ((DateTime.UtcNow - _extendedSyncMap506SameTileAnchorUtc).TotalSeconds < Map506ExtendedSyncSameTileReloginMinSeconds)
                    return;
            }

            ResetExtendedSyncSameTileStreakTracking();
            string suffix506 = map506 ? " (map 506: streak×" + Map506ExtendedSyncSameTileReloginStreakMultiplier + " + ≥" + Map506ExtendedSyncSameTileReloginMinSeconds + "s on tile)" : "";
            EmitClientTrace("Move", "Extended map+sync same tile x" + th + " at (" + tx + ", " + ty + ") — stuck relogin suggested." + suffix506);
            ExtendedSyncSameTileStuck?.Invoke(tx, ty);
        }

        private void ApplyMovementLocally(GameDirection dir)
        {
            int step = 1;
            if (!PositionUsesTileIndices)
            {
                int tw = LoadedBlazeMap?.TileWidth ?? 32;
                int th = LoadedBlazeMap?.TileHeight ?? 32;
                step = dir == GameDirection.Up || dir == GameDirection.Down ? th : tw;
            }

            int nx = CurrentPosX;
            int ny = CurrentPosY;
            // World pixels: PBO/LibGDX uses Y=0 at map bottom and Y up. Screen-style (Y down) uses the opposite delta.
            bool yUpFromBottom = !PositionUsesTileIndices && (LoadedBlazeMap?.WorldPixelYOriginBottom ?? true);
            switch (dir)
            {
                case GameDirection.Up:    ny += yUpFromBottom ? step : -step; break;
                case GameDirection.Down:  ny += yUpFromBottom ? -step : step; break;
                case GameDirection.Left:  nx -= step; break;
                case GameDirection.Right: nx += step; break;
            }
            CurrentPosX = nx;
            CurrentPosY = ny;
            PlayerMoved?.Invoke(nx, ny);
        }

        /// <summary>
        /// Sends <c>Bat_Mov_Mes</c> attack for wire slot 0–3. PP on the lead party snapshot is decremented locally by 1 for that slot —
        /// the server rarely sends fresh move PP after wild battles (560 only syncs HP), so without this <see cref="GetFirstUsableAttackMoveWireSlot"/>
        /// would keep picking an “empty” first slot until relogin.
        /// </summary>
        public void SendAttack(int slot)
        {
            if (_wildBattleFromActQueueRem150 && !_actQueueWildLeadAckSent)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "Bat_Mov ATTACK skipped — act-queue wild: waiting for LEAD_SELECTION (server ignores moves before it)");
                return;
            }
            if (ShouldBlockActQueueWildDuplicateBatMov("ATTACK"))
                return;
            if (BattleSendTraceEnabled)
            {
                if (TryDescribeAttackWireSlot(slot, out string monName, out string moveName, out int moveSlotNum))
                    EmitClientTrace("Battle", monName + " used " + moveName + " (Slot move: " + moveSlotNum + ")");
                else
                    EmitClientTrace("Battle", "Active Pokemon used attack (Slot move: " + (slot + 1) + ")");
            }
            if (BattleSendTraceEnabled)
                EmitClientTrace("BatOut", "C→S type 6 Bat_Mov ATTACK wireSlot=" + slot + " moveType=" + ProtoBuilder.MoveAttack);
            _conn.Send(ProtoBuilder.BuildAttackPacket(slot));
            NoteActQueueWildBattleMoveCommitted();
            ApplyLocalLeadMovePpSpend(slot);
        }

        /// <summary>
        /// Send a Showdown Battle V2 ACTION_RESPONSE for the pending ACTION_REQUEST.
        /// <paramref name="actions"/>: one entry per slot that was listed in the request; each entry carries
        /// the raw <c>SdSlotRef</c> bytes from the request and the chosen PBO move id (logical id from
        /// <c>SdMoveOption</c>; <see cref="AdaptGen9PboWildBattleWireMoveIds"/> rewrites slot 0 for gen9pbowildbattle).
        /// Party PP: only from <see cref="SyncLeadPartyPpFromShowdownFirstSlot"/> on each S→C ACTION_REQUEST (server snapshot for the turn).
        /// Do not decrement locally here — that made the lead’s PP look 1 below the current offer (e.g. Tackle shows 34 while the request still lists 35)
        /// and was easy to misread as “used Water Gun at 0 PP” next to a depleted second slot.
        /// Does nothing if <see cref="IsShowdownBattle"/> is false or no action request is pending.
        /// </summary>
        public void SendSdActionResponse(List<(byte[] SlotRef, int MoveId)> actions)
        {
            if (!_sdBattleActive || !_sdActionRequestPending)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "SendSdActionResponse: skipped — sdBattleActive=" + _sdBattleActive + " pending=" + _sdActionRequestPending);
                return;
            }
            if (_sdActionResponseSentForPendingRequest)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "[SD-ARQ] SendSdActionResponse skipped — already sent this round (use duplicate S→C resend path) battleId=" + _sdBattleId);
                return;
            }
            SanitizeSdSlot0MoveAgainstPendingRequest(actions);
            List<(byte[] SlotRef, int MoveId)> wireActions = AdaptGen9PboWildBattleWireMoveIds(actions);
            _sdActionResponseSentForPendingRequest = true;
            _sdFirstSdActionResponseRoundUtc = DateTime.UtcNow;
            _sdActionResponseSentUtc = DateTime.UtcNow;
            _sdActionResponseRetryCount = 0;
            _sdLastSentActions = CloneSdActions(wireActions);
            if (BattleSendTraceEnabled)
            {
                int offeredN = _sdPendingGen9FirstSlotMoveIds?.Count ?? 0;
                int slot0RefLen = wireActions.Count > 0 && wireActions[0].SlotRef != null ? wireActions[0].SlotRef.Length : 0;
                var moveDesc = new System.Text.StringBuilder();
                bool gen9Fmt = string.Equals(_sdFormat, "gen9pbowildbattle", StringComparison.OrdinalIgnoreCase);
                for (int i = 0; i < wireActions.Count; i++)
                {
                    var (slotRef, wId) = wireActions[i];
                    moveDesc.Append(" moveId=").Append(wId);
                    int dbId = (actions != null && i < actions.Count) ? actions[i].MoveId : 0;
                    if (gen9Fmt && i == 0 && dbId > 0)
                    {
                        var offers = _sdPendingGen9FirstSlotMoveIds;
                        var names = _sdPendingFirstSlotMoveNames;
                        if (offers != null && names != null)
                        {
                            int ix = -1;
                            for (int k = 0; k < offers.Count; k++)
                            {
                                if (offers[k] == dbId)
                                {
                                    ix = k;
                                    break;
                                }
                            }
                            if (ix >= 0 && ix < names.Count)
                                moveDesc.Append(" row=").Append(ix).Append(" '").Append(names[ix]).Append("'");
                        }
                        moveDesc.Append(" dbId=").Append(dbId);
                    }
                    else if (dbId > 0 && dbId != wId)
                        moveDesc.Append("(logical=").Append(dbId).Append(")");
                }
                EmitClientTrace("BatOut", "[SD-ARQ] C→S ACTION_RESPONSE battleId=" + _sdBattleId + " format=" + _sdFormat
                    + " gen9OfferedMoves=" + offeredN + " slot0RefLen=" + slot0RefLen + moveDesc
                    + (gen9Fmt ? " [gen9: packet moveId is 0-based; row 0 → 0]" : ""));
            }
            _conn.Send(ProtoBuilder.BuildSdActionResponsePacket(_sdBattleId, wireActions));
            ScheduleSdActionResponseRetry();
        }

        /// <summary>
        /// gen9pbowildbattle: <c>SdMoveAction.moveId</c> on the wire is <b>0-based</b> (0 = first <c>SdMoveOption</c> row). S→C <c>showdownIndex</c> (field 10) is <b>1-based</b>; we map row → that label then <c>label−1</c> for the packet. Not the PBO move db id.
        /// Only <b>slot 0</b> is adapted (wild singles); additional slots pass <paramref name="actions"/> through unchanged.
        /// </summary>
        private List<(byte[] SlotRef, int MoveId)> AdaptGen9PboWildBattleWireMoveIds(List<(byte[] SlotRef, int MoveId)> actions)
        {
            if (actions == null || actions.Count == 0)
                return actions;
            if (!string.Equals(_sdFormat, "gen9pbowildbattle", StringComparison.OrdinalIgnoreCase))
                return actions;
            var offered = _sdPendingGen9FirstSlotMoveIds;
            if (offered == null || offered.Count == 0)
                return actions;

            var adapted = new List<(byte[] SlotRef, int MoveId)>(actions.Count);
            for (int s = 0; s < actions.Count; s++)
            {
                var (slotRef, logicalMoveId) = actions[s];
                if (s != 0)
                {
                    adapted.Add((slotRef, logicalMoveId));
                    continue;
                }
                // Struggle / "no usable moves" sentinel (moveId 0).
                if (logicalMoveId == 0)
                {
                    int wOneBased = 1;
                    var wn0 = _sdPendingGen9FirstSlotWireNums;
                    if (wn0 != null && wn0.Count > 0 && wn0[0] > 0)
                        wOneBased = wn0[0];
                    if (wOneBased < 1) wOneBased = 1;
                    adapted.Add((slotRef, wOneBased - 1)); // packet is 0-based
                    continue;
                }
                int idx = -1;
                for (int i = 0; i < offered.Count; i++)
                {
                    if (offered[i] > 0 && offered[i] == logicalMoveId)
                    {
                        idx = i;
                        break;
                    }
                }
                if (idx < 0)
                {
                    for (int i = 0; i < offered.Count; i++)
                    {
                        if (offered[i] <= 0) continue;
                        if (!IsPendingSdSlotRowUsable(i)) continue;
                        idx = i;
                        break;
                    }
                }
                if (idx < 0)
                    idx = 0;
                int wireOneBased = idx + 1;
                var wnums = _sdPendingGen9FirstSlotWireNums;
                if (wnums != null && idx >= 0 && idx < wnums.Count && wnums[idx] > 0)
                    wireOneBased = wnums[idx];
                if (wireOneBased < 1) wireOneBased = 1;
                adapted.Add((slotRef, wireOneBased - 1)); // official client: SdMoveAction.moveId is 0-based
            }
            return adapted;
        }

        /// <summary>
        /// Assigns <c>j+1</c> for each row with <c>showdownIndex</c> ≤0 (missing / -1 from <see cref="ProtoReader.ReadVarintField"/>).
        /// If the server repeats the same positive index on multiple rows, every logical move would map to one C→S wire slot — use row order instead.
        /// </summary>
        private static void NormalizeGen9ShowdownWireSlots(List<int> moveWireNums)
        {
            if (moveWireNums == null || moveWireNums.Count == 0)
                return;
            for (int j = 0; j < moveWireNums.Count; j++)
            {
                if (moveWireNums[j] <= 0)
                    moveWireNums[j] = j + 1;
            }
            var seen = new HashSet<int>();
            bool clash = false;
            foreach (int w in moveWireNums)
            {
                if (!seen.Add(w))
                {
                    clash = true;
                    break;
                }
            }
            if (!clash)
                return;
            for (int j = 0; j < moveWireNums.Count; j++)
                moveWireNums[j] = j + 1;
        }

        /// <summary>
        /// True if pending ACTION_REQUEST row <paramref name="i"/> has PP &gt; 0 (server list) or unknown PP with party &gt; 0.
        /// </summary>
        private bool IsPendingSdSlotRowUsable(int i)
        {
            var ids = _sdPendingGen9FirstSlotMoveIds;
            if (ids == null || i < 0 || i >= ids.Count || ids[i] <= 0)
                return false;
            if (_sdPendingFirstSlotPps != null && i < _sdPendingFirstSlotPps.Count)
                return _sdPendingFirstSlotPps[i] > 0;
            return TryGetLeadPartyPpForMoveId(ids[i], out int pp) && pp > 0;
        }

        /// <summary>
        /// Ensures slot 0 logical <c>moveId</c> matches a usable row in the last S→C ACTION_REQUEST. If the id is missing,
        /// has 0 PP, or is stale (e.g. Water Gun after it dropped off the offer list), replace with the first usable id.
        /// Avoids gen9 wrong <c>SdMoveAction.moveId</c> (0-based wire) vs the chosen logical move — that desync can produce bad C→S turns and server recovery (heal center).
        /// </summary>
        private void SanitizeSdSlot0MoveAgainstPendingRequest(List<(byte[] SlotRef, int MoveId)> actions)
        {
            if (actions == null || actions.Count == 0)
                return;
            var ids = _sdPendingGen9FirstSlotMoveIds;
            if (ids == null || ids.Count == 0)
                return;
            int chosen = actions[0].MoveId;
            if (chosen <= 0)
                return;

            for (int i = 0; i < ids.Count; i++)
            {
                if (ids[i] != chosen)
                    continue;
                if (IsPendingSdSlotRowUsable(i))
                    return;
                break;
            }

            for (int i = 0; i < ids.Count; i++)
            {
                if (!IsPendingSdSlotRowUsable(i))
                    continue;
                byte[] sr = actions[0].SlotRef;
                actions[0] = (sr, ids[i]);
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "[SD-ARQ] slot0 coerced moveId " + chosen + " → " + ids[i] + " (not usable vs pending S→C request)");
                return;
            }
        }

        /// <summary>
        /// Send a Showdown Battle V2 switch ACTION_RESPONSE for a force-switch (isForcedSwitch) pending request.
        /// <paramref name="actions"/>: one entry per slot from <see cref="ShowdownForceSwitchRequested"/>; each
        /// carries the raw <c>SdSlotRef</c> from the request and the chosen 0-based party list index to send out.
        /// Does nothing if no force-switch request is pending.
        /// </summary>
        public void SendSdSwitchActionResponse(List<(byte[] SlotRef, int SwitchSlot)> actions)
        {
            if (!_sdBattleActive || !_sdActionRequestPending)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "SendSdSwitchActionResponse: skipped — sdBattleActive=" + _sdBattleActive + " pending=" + _sdActionRequestPending);
                return;
            }
            if (_sdActionResponseSentForPendingRequest)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "[SD-ARQ] SendSdSwitchActionResponse skipped — already sent this round battleId=" + _sdBattleId);
                return;
            }
            _sdActionResponseSentForPendingRequest = true;
            _sdFirstSdActionResponseRoundUtc = DateTime.UtcNow;
            _sdActionResponseSentUtc = DateTime.UtcNow;
            _sdActionResponseRetryCount = 0;
            _sdLastSentWasSwitch = true;
            _sdLastSentSwitchActions = CloneSdSwitchActions(actions);
            _sdLastSentActions = new List<(byte[] SlotRef, int MoveId)>(); // clear move cache
            if (BattleSendTraceEnabled)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("[SD-ARQ] C→S SWITCH_RESPONSE battleId=").Append(_sdBattleId).Append(" format=").Append(_sdFormat);
                foreach (var (_, slot) in actions)
                    sb.Append(" switchSlot=").Append(slot);
                EmitClientTrace("BatOut", sb.ToString());
            }
            _conn.Send(ProtoBuilder.BuildSdSwitchActionResponsePacket(_sdBattleId, actions));
            ScheduleSdActionResponseRetry();
        }

        private static List<(byte[] SlotRef, int MoveId)> CloneSdActions(List<(byte[] SlotRef, int MoveId)> actions)
        {
            var cloned = new List<(byte[] SlotRef, int MoveId)>(actions?.Count ?? 0);
            if (actions == null) return cloned;
            foreach (var (slotRef, moveId) in actions)
            {
                byte[] sr = slotRef == null ? new byte[0] : (byte[])slotRef.Clone();
                cloned.Add((sr, moveId));
            }
            return cloned;
        }

        private static List<(byte[] SlotRef, int SwitchSlot)> CloneSdSwitchActions(List<(byte[] SlotRef, int SwitchSlot)> actions)
        {
            var cloned = new List<(byte[] SlotRef, int SwitchSlot)>(actions?.Count ?? 0);
            if (actions == null) return cloned;
            foreach (var (slotRef, slot) in actions)
            {
                byte[] sr = slotRef == null ? new byte[0] : (byte[])slotRef.Clone();
                cloned.Add((sr, slot));
            }
            return cloned;
        }

        /// <summary>
        /// Clears retry timer and last-sent ACTION_RESPONSE state so a superseding S→C ACTION_REQUEST can be answered.
        /// </summary>
        private void ClearSdActionResponseRetryAndSentState()
        {
            _sdActionResponseSentForPendingRequest = false;
            _sdDuplicateActionResponseResendCount = 0;
            _sdActionResponseSentUtc = DateTime.MinValue;
            _sdFirstSdActionResponseRoundUtc = DateTime.MinValue;
            _sdActionResponseRetryCount = 0;
            _sdLastSentWasSwitch = false;
            _sdLastSentActions = new List<(byte[] SlotRef, int MoveId)>();
            _sdLastSentSwitchActions = new List<(byte[] SlotRef, int SwitchSlot)>();
            lock (_sdActionResponseRetryLock)
            {
                _sdActionResponseRetryTimer?.Dispose();
                _sdActionResponseRetryTimer = null;
                _sdGen9SecondDupTimer?.Dispose();
                _sdGen9SecondDupTimer = null;
            }
        }

        private void ScheduleSdActionResponseRetry()
        {
            lock (_sdActionResponseRetryLock)
            {
                _sdActionResponseRetryTimer?.Dispose();
                _sdActionResponseRetryTimer = null;

                // Wild gen9: server duplicates ACTION_REQUEST (reqId=0); we may send one immediate resend in
                // HandleSdActionRequest. Timer retry ~1200ms later becomes a third identical ACTION_RESPONSE; server
                // can treat that as an invalid extra turn and warp to heal (same UX as party wipe in real client).
                if (string.Equals(_sdFormat, "gen9pbowildbattle", StringComparison.OrdinalIgnoreCase))
                {
                    if (BattleSendTraceEnabled)
                        EmitClientTrace("Battle", "[SD-ARQ] timer retry off for gen9pbowildbattle (avoid heal-warp from extra ACTION_RESPONSE)");
                    return;
                }

                _sdActionResponseRetryTimer = new Timer(_ =>
                {
                    try
                    {
                        if (!_sdBattleActive || !_sdActionRequestPending || !_sdActionResponseSentForPendingRequest)
                            return;
                        if (_sdActionResponseRetryCount >= SdActionResponseMaxRetries)
                            return;

                        _sdActionResponseRetryCount++;
                        if (_sdLastSentWasSwitch)
                        {
                            if (_sdLastSentSwitchActions == null || _sdLastSentSwitchActions.Count == 0)
                                return;
                            _conn.Send(ProtoBuilder.BuildSdSwitchActionResponsePacket(_sdBattleId, _sdLastSentSwitchActions));
                            if (BattleSendTraceEnabled)
                                EmitClientTrace("BatOut", "[SD-ARQ] C→S SWITCH_RESPONSE timer retry #" + _sdActionResponseRetryCount + " battleId=" + _sdBattleId);
                        }
                        else
                        {
                            if (_sdLastSentActions == null || _sdLastSentActions.Count == 0)
                                return;
                            _conn.Send(ProtoBuilder.BuildSdActionResponsePacket(_sdBattleId, _sdLastSentActions));
                            if (BattleSendTraceEnabled)
                                EmitClientTrace("BatOut", "[SD-ARQ] C→S ACTION_RESPONSE timer retry #" + _sdActionResponseRetryCount + " battleId=" + _sdBattleId);
                        }
                    }
                    catch
                    {
                        // ignore
                    }
                    finally
                    {
                        // Keep retrying on timer until EVENT_STREAM or max retries.
                        ScheduleSdActionResponseRetry();
                    }
                }, null, SdActionResponseRetryMs, Timeout.Infinite);
            }
        }

        /// <summary>Ms to wait before 3rd C→S (2nd duplicate-path resend); 0 = ok immediately.</summary>
        private int Gen9ComputeThirdDupDeferMs()
        {
            double elapsedMs = _sdActionResponseSentUtc == DateTime.MinValue
                ? SdGen9WildSecondDupMinGapMs
                : (DateTime.UtcNow - _sdActionResponseSentUtc).TotalMilliseconds;
            int needFromPrev = 0;
            if (elapsedMs + 0.5 < SdGen9WildSecondDupMinGapMs)
                needFromPrev = SdGen9WildSecondDupMinGapMs - (int)Math.Ceiling(elapsedMs);
            int needFromFirst = 0;
            if (_sdFirstSdActionResponseRoundUtc != DateTime.MinValue)
            {
                double fromFirst = (DateTime.UtcNow - _sdFirstSdActionResponseRoundUtc).TotalMilliseconds;
                if (fromFirst + 0.5 < SdGen9WildThirdMinMsFromFirstResponse)
                    needFromFirst = SdGen9WildThirdMinMsFromFirstResponse - (int)Math.Ceiling(fromFirst);
            }
            return Math.Max(needFromPrev, needFromFirst);
        }

        /// <summary>gen9: send 2nd duplicate-path ACTION_RESPONSE after <paramref name="delayMs"/> if still pending with same battle/signature.</summary>
        private void ScheduleGen9SecondDupResend(int delayMs, long battleId, string reqSig)
        {
            if (delayMs < 1) delayMs = 1;
            lock (_sdActionResponseRetryLock)
            {
                _sdGen9SecondDupTimer?.Dispose();
                _sdGen9SecondDupTimer = new Timer(_ => Gen9SecondDupResendTimerFired(battleId, reqSig), null, delayMs, Timeout.Infinite);
            }
            if (BattleSendTraceEnabled)
                EmitClientTrace("Battle", "[SD-ARQ] gen9 3rd C→S paced — scheduled in " + delayMs + "ms battleId=" + battleId);
        }

        private void Gen9SecondDupResendTimerFired(long expectedBattleId, string expectedReqSig)
        {
            bool rescheduled = false;
            try
            {
                if (_conn == null || !_conn.IsConnected)
                    return;
                if (!_sdBattleActive || !_sdActionRequestPending || !_sdActionResponseSentForPendingRequest)
                    return;
                if (expectedBattleId > 0 && _sdBattleId != expectedBattleId)
                    return;
                if (!string.IsNullOrEmpty(expectedReqSig)
                    && !string.Equals(_sdLastActionRequestSignature, expectedReqSig, StringComparison.Ordinal))
                    return;
                if (_sdDuplicateActionResponseResendCount >= SdGen9WildDuplicateResendMax)
                    return;

                int deferMs = Gen9ComputeThirdDupDeferMs();
                if (deferMs > 0)
                {
                    ScheduleGen9SecondDupResend(Math.Max(deferMs, 1), expectedBattleId, expectedReqSig);
                    rescheduled = true;
                    return;
                }

                if (_sdLastSentWasSwitch)
                {
                    if (_sdLastSentSwitchActions == null || _sdLastSentSwitchActions.Count == 0)
                        return;
                    _sdDuplicateActionResponseResendCount++;
                    _sdActionResponseSentUtc = DateTime.UtcNow;
                    _conn.Send(ProtoBuilder.BuildSdSwitchActionResponsePacket(_sdBattleId, _sdLastSentSwitchActions));
                    if (BattleSendTraceEnabled)
                        EmitClientTrace("BatOut", "[SD-ARQ] C→S SWITCH_RESPONSE resend (gen9 gap-deferred) battleId=" + _sdBattleId
                            + " dupIdx=" + _sdDuplicateActionResponseResendCount + "/" + SdGen9WildDuplicateResendMax);
                }
                else
                {
                    if (_sdLastSentActions == null || _sdLastSentActions.Count == 0)
                        return;
                    _sdDuplicateActionResponseResendCount++;
                    _sdActionResponseSentUtc = DateTime.UtcNow;
                    _conn.Send(ProtoBuilder.BuildSdActionResponsePacket(_sdBattleId, _sdLastSentActions));
                    if (BattleSendTraceEnabled)
                        EmitClientTrace("BatOut", "[SD-ARQ] C→S ACTION_RESPONSE resend (gen9 gap-deferred) battleId=" + _sdBattleId
                            + " dupIdx=" + _sdDuplicateActionResponseResendCount + "/" + SdGen9WildDuplicateResendMax + " [move]");
                }
            }
            catch
            {
                // ignore
            }
            finally
            {
                if (!rescheduled)
                {
                    lock (_sdActionResponseRetryLock)
                    {
                        _sdGen9SecondDupTimer?.Dispose();
                        _sdGen9SecondDupTimer = null;
                    }
                }
            }
        }

        private bool TryDescribeAttackWireSlot(int wireSlot, out string monName, out string moveName, out int moveSlotNum)
        {
            monName = "Active Pokemon";
            moveName = "Attack";
            moveSlotNum = wireSlot + 1;
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead == null)
                return false;
            monName = FormatSpeciesFromDex(lead.PokedexNum);
            if (lead.Moves == null || lead.Moves.Count == 0)
                return false;
            var perWire = new PboPartyMove[4];
            FillPartyMovesPerBattleWire(lead.Moves, perWire);
            if (wireSlot < 0 || wireSlot > 3)
                return false;
            var m = perWire[wireSlot];
            if (m == null)
                return false;
            if (!string.IsNullOrWhiteSpace(m.Name))
                moveName = m.Name.Trim();
            if (m.SlotNum >= 1 && m.SlotNum <= 4)
                moveSlotNum = m.SlotNum;
            return true;
        }

        private void ApplyLocalLeadMovePpSpendByMoveId(int moveId)
        {
            if (moveId <= 0)
                return;
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null || lead.Moves.Count == 0)
                return;

            PboPartyMove spent = null;
            for (int i = 0; i < lead.Moves.Count; i++)
            {
                var m = lead.Moves[i];
                if (m != null && m.MoveId == moveId && m.Pp > 0)
                {
                    spent = m;
                    break;
                }
            }
            if (spent == null)
                return;

            var newMoves = new List<PboPartyMove>(lead.Moves.Count);
            foreach (var m in lead.Moves)
            {
                if (ReferenceEquals(m, spent) && m.Pp > 0)
                    newMoves.Add(new PboPartyMove(m.MoveId, m.Name, m.Pp - 1, m.MaxPp, m.SlotNum));
                else
                    newMoves.Add(m);
            }

            var updated = new PboPartyPokemon(lead.DatabaseId, lead.PokedexNum, lead.Slot, lead.Level, lead.CurrentHp, newMoves, lead.CurrentExp, lead.ExpForNextLevel, lead.HeldItemId, lead.IsShiny, lead.IsAlpha);
            UpsertPartyMember(updated);
            RaisePlayerStateUpdated();
        }

        /// <summary>
        /// Copies <c>SdMoveOption</c> PP from Showdown slot 0 into the current battling lead's <see cref="PboPartyPokemon.Moves"/>.
        /// Called for each S→C ACTION_REQUEST so <see cref="LeadHasAnyUsableMovePp"/>, Team UI, and post-battle routing see fresh values
        /// even when <c>Our_Poke_Mess</c> is delayed. Moves not listed (e.g. depleted and dropped from the request) get <c>Pp=0</c>
        /// unless only one move is offered while the lead still has multiple listed moves (skip zeroing — likely Encore / choice lock).
        /// Wild singles only (slot 0); Struggle-only sentinel (<c>moveId</c> 0 only) does nothing.
        /// </summary>
        private void SyncLeadPartyPpFromShowdownFirstSlot(List<int> moveIds, List<string> moveNames, List<int> movePps)
        {
            if (moveIds == null || moveIds.Count == 0)
                return;
            int positiveRows = 0;
            for (int i = 0; i < moveIds.Count; i++)
            {
                if (moveIds[i] > 0)
                    positiveRows++;
            }
            if (positiveRows == 0)
                return;

            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null || lead.Moves.Count == 0)
                return;

            var byMoveId = new Dictionary<int, int>();
            var byNormName = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < moveIds.Count; i++)
            {
                int id = moveIds[i];
                if (id <= 0)
                    continue;
                int pp = 0;
                if (movePps != null && i < movePps.Count)
                    pp = Math.Max(0, movePps[i]);
                byMoveId[id] = pp;
                if (moveNames != null && i < moveNames.Count)
                {
                    string norm = PboPokedexLearnset.NormalizeMoveName(moveNames[i]);
                    if (!string.IsNullOrEmpty(norm))
                        byNormName[norm] = pp;
                }
            }

            bool encoreOrSingleChoiceRisk = positiveRows == 1 && lead.Moves.Count > 1;

            var newMoves = new List<PboPartyMove>(lead.Moves.Count);
            foreach (var m in lead.Moves)
            {
                int newPp = m.Pp;
                bool matched = false;
                if (m.MoveId > 0 && byMoveId.TryGetValue(m.MoveId, out int ppId))
                {
                    newPp = ppId;
                    matched = true;
                }
                else
                {
                    string mn = PboPokedexLearnset.NormalizeMoveName(m.Name);
                    if (!string.IsNullOrEmpty(mn) && byNormName.TryGetValue(mn, out int ppNm))
                    {
                        newPp = ppNm;
                        matched = true;
                    }
                }
                if (!matched && !encoreOrSingleChoiceRisk)
                    newPp = 0;
                newMoves.Add(new PboPartyMove(m.MoveId, m.Name, newPp, m.MaxPp, m.SlotNum));
            }

            var updated = new PboPartyPokemon(lead.DatabaseId, lead.PokedexNum, lead.Slot, lead.Level, lead.CurrentHp, newMoves, lead.CurrentExp, lead.ExpForNextLevel, lead.HeldItemId, lead.IsShiny, lead.IsAlpha);
            UpsertPartyMember(updated);
            RaisePlayerStateUpdated();
        }

        /// <summary><c>Bat_Mov_Mes</c> item — wire field 2 = ball <b>item id</b> (e.g. 286 Poké Ball, 632 Starter Ball), not battle-bag UI slot.</summary>
        public void SendBattleItem(int itemId)
        {
            if (_wildBattleFromActQueueRem150 && !_actQueueWildLeadAckSent)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "Bat_Mov ITEM skipped — act-queue wild: waiting for LEAD_SELECTION");
                return;
            }
            if (ShouldBlockActQueueWildDuplicateBatMov("ITEM"))
                return;
            if (itemId < 0) itemId = 0;
            if (BattleSendTraceEnabled)
                EmitClientTrace("BatOut", "C→S type 6 Bat_Mov ITEM itemId=" + itemId + " moveType=" + ProtoBuilder.MoveItem);
            _conn.Send(ProtoBuilder.BuildBattleItemPacket(itemId));
            NoteActQueueWildBattleMoveCommitted();
        }

        /// <summary>
        /// Showdown V2 catch/item action: sends C→S type 150 ACTION_RESPONSE with
        /// <c>SdSlotAction.itemAction</c> (field 5), one entry per requested slot ref.
        /// Required for <c>gen9pbowildbattle</c>; legacy type 6 item packets are ignored there.
        /// </summary>
        public void SendSdItemActionResponse(List<(byte[] SlotRef, int ItemId)> actions)
        {
            if (actions == null || actions.Count == 0 || _conn == null || !_conn.IsConnected)
                return;
            var pkt = ProtoBuilder.BuildSdItemActionResponsePacket(_sdBattleId, actions);
            _conn.Send(pkt);

            _sdActionRequestPending = true;
            _sdActionResponseSentForPendingRequest = true;
            _sdActionResponseSentUtc = DateTime.UtcNow;
            _sdLastSentWasSwitch = false;
            _sdLastSentActions = null;
            _sdLastSentSwitchActions = null;
            _sdActionResponseRetryCount = 0;
            _sdDuplicateActionResponseResendCount = 0;

            if (BattleSendTraceEnabled)
            {
                string itemNote = actions.Count > 0 ? (" itemId=" + actions[0].ItemId) : string.Empty;
                EmitClientTrace("BatOut", "[SD-ARQ] C→S ITEM_ACTION_RESPONSE battleId=" + _sdBattleId + " slots=" + actions.Count + itemNote + " format=" + (_sdFormat ?? ""));
            }
            ScheduleSdActionResponseRetry();
        }

        /// <summary>
        /// <see cref="SendAttack"/> wire id (0–3) matching real client / <c>Bat_Mov_Mes</c> field 2.
        /// Picks the first battle wire with PP &gt; 0 on the lead (see <see cref="FillPartyMovesPerBattleWire"/>).
        /// If every mapped slot has 0 PP (Struggle), returns <c>0</c>.
        /// </summary>
        public int GetFirstUsableAttackMoveWireSlot()
        {
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null || lead.Moves.Count == 0)
                return 0;

            var perWire = new PboPartyMove[4];
            FillPartyMovesPerBattleWire(lead.Moves, perWire);
            for (int wire = 0; wire < 4; wire++)
            {
                if (perWire[wire] != null && perWire[wire].Pp > 0)
                    return wire;
            }

            return 0;
        }

        /// <summary>
        /// Auto-battle selector: if <see cref="BattlePriorityMovesEnabled"/> and a configured move name is usable on the lead,
        /// returns that wire slot first; otherwise falls back to <see cref="GetFirstUsableAttackMoveWireSlot"/>.
        /// </summary>
        public int GetAutoBattleAttackMoveWireSlot()
        {
            if (!BattlePriorityMovesEnabled || _battlePriorityMovesNorm.Count == 0)
                return GetFirstUsableAttackMoveWireSlot();

            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null || lead.Moves.Count == 0)
                return GetFirstUsableAttackMoveWireSlot();

            var perWire = new PboPartyMove[4];
            FillPartyMovesPerBattleWire(lead.Moves, perWire);
            for (int p = 0; p < _battlePriorityMovesNorm.Count; p++)
            {
                string want = _battlePriorityMovesNorm[p];
                if (string.IsNullOrWhiteSpace(want)) continue;
                for (int wire = 0; wire < 4; wire++)
                {
                    var mv = perWire[wire];
                    if (mv == null || mv.Pp <= 0) continue;
                    string n = PboPokedexLearnset.NormalizeMoveName(mv.Name);
                    if (!string.IsNullOrEmpty(n) && n == want)
                        return wire;
                }
            }
            return GetFirstUsableAttackMoveWireSlot();
        }

        /// <summary>
        /// Showdown V2 move picker: scans <paramref name="moveNames"/> (from <c>SdMoveOption.name</c>) against
        /// <see cref="_battlePriorityMovesNorm"/> in priority order, returning the matching <c>moveId</c>.
        /// Skips options with <c>PP &lt;= 0</c> using <paramref name="movePps"/> when present for that index; if the server
        /// omits PP for a row (<c>movePps</c> shorter than <paramref name="moveIds"/>), uses the lead's party
        /// <c>Pp</c> for that <c>moveId</c> (kept in sync by <see cref="SyncLeadPartyPpFromShowdownFirstSlot"/>).
        /// Never returns a positive <c>moveId</c> that is known depleted — avoids invalid C→S choices and heal-warp.
        /// If no usable attack remains, returns <c>0</c> (Struggle path).
        /// </summary>
        public int GetSdPriorityMoveId(List<string> moveNames, List<int> moveIds, List<int> movePps = null)
        {
            if (moveIds == null || moveIds.Count == 0) return 0;

            bool PpAllowsUse(int i)
            {
                if (i < 0 || i >= moveIds.Count)
                    return false;
                int mid = moveIds[i];
                if (mid <= 0)
                    return true;
                if (movePps != null && i < movePps.Count)
                    return movePps[i] > 0;
                return TryGetLeadPartyPpForMoveId(mid, out int partyPp) && partyPp > 0;
            }

            if (BattlePriorityMovesEnabled && _battlePriorityMovesNorm.Count > 0 && moveNames != null)
            {
                foreach (string want in _battlePriorityMovesNorm)
                {
                    if (string.IsNullOrWhiteSpace(want)) continue;
                    for (int i = 0; i < moveNames.Count && i < moveIds.Count; i++)
                    {
                        if (!PpAllowsUse(i)) continue;
                        string norm = PboPokedexLearnset.NormalizeMoveName(moveNames[i]);
                        if (!string.IsNullOrEmpty(norm) && norm == want && moveIds[i] > 0)
                            return moveIds[i];
                    }
                }
            }
            for (int i = 0; i < moveIds.Count; i++)
            {
                if (!PpAllowsUse(i)) continue;
                if (moveIds[i] > 0) return moveIds[i];
            }
            return 0;
        }

        /// <summary>Lead battler's current <c>Pp</c> for <paramref name="moveId"/> from <see cref="_party"/> (Showdown sync / Our_Poke).</summary>
        private bool TryGetLeadPartyPpForMoveId(int moveId, out int pp)
        {
            pp = 0;
            if (moveId <= 0)
                return false;
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null)
                return false;
            foreach (var m in lead.Moves)
            {
                if (m != null && m.MoveId == moveId)
                {
                    pp = m.Pp;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Picks a 0-based party index for Showdown force-switch: prefer first living slot in <paramref name="serverAllowedZeroBased"/> when provided.
        /// </summary>
        public bool TryPickFirstLivingShowdownSwitchTarget(List<int> serverAllowedZeroBased, out int partyListIndex)
        {
            partyListIndex = -1;
            if (_party.Count == 0)
                return false;
            SortPartyBySlot();
            if (serverAllowedZeroBased != null)
            {
                foreach (int t in serverAllowedZeroBased)
                {
                    if (t >= 0 && t < _party.Count && _party[t].CurrentHp > 0)
                    {
                        partyListIndex = t;
                        return true;
                    }
                }
            }
            return TryGetFaintSwitchPartyListIndex(out partyListIndex);
        }

        /// <summary>Active battler from server init (<c>ourPokeIndex</c>) when known; else first party member with HP &gt; 0 after <see cref="SortPartyBySlot"/>.</summary>
        public PboPartyPokemon GetLeadPartyPokemonForManualBattle()
        {
            if (_party.Count == 0)
                return null;
            SortPartyBySlot();
            int idx = _battleOurPartyListIndex;
            if (idx >= 0 && idx < _party.Count && _party[idx].CurrentHp > 0)
                return _party[idx];
            foreach (var p in _party)
            {
                if (p.CurrentHp > 0)
                    return p;
            }
            return null;
        }

        /// <summary>True if any party member has <c>CurrentHp &gt; 0</c> (after slot sort).</summary>
        public bool PartyHasAnyLivingMember()
        {
            if (_party.Count == 0)
                return false;
            SortPartyBySlot();
            foreach (var p in _party)
            {
                if (p.CurrentHp > 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// When <see cref="_battleOurPartyListIndex"/> points at a Pokémon with <c>CurrentHp &lt;= 0</c> but another member is alive,
        /// sends <see cref="SendFaintSwitch"/> (covers missed or delayed S→C <c>Swi_Req_Mess</c> / HP sync). Returns true to skip attacking this tick.
        /// Returns true when the tracked slot is dead and there is no living switch target (whole party dead — do not send moves).
        /// </summary>
        public bool TryProactiveFaintSwitchIfTrackedLeadDead()
        {
            if (!IsInBattle || _party.Count == 0)
                return false;
            SortPartyBySlot();
            int idx = _battleOurPartyListIndex;
            if (idx < 0 || idx >= _party.Count)
                return false;
            if (_party[idx].CurrentHp > 0)
                return false;
            if (!TryGetFaintSwitchPartyListIndex(out int switchIdx))
                return true;
            SendFaintSwitch(switchIdx);
            return true;
        }

        /// <summary>
        /// Places each <see cref="PboPartyMove"/> into battle wire 0–3 for <see cref="SendAttack"/>. Pass 1 uses
        /// <see cref="MoveSlotNumToWireIndex"/>; pass 2 places unmapped moves into the first free wire (sorted by <c>SlotNum</c>).
        /// Stops Struggle when moves 2/4 still have PP but <c>slotNum</c> did not map to wires 0–3.
        /// </summary>
        private static void FillPartyMovesPerBattleWire(IReadOnlyList<PboPartyMove> moves, PboPartyMove[] perWire)
        {
            for (int i = 0; i < 4; i++)
                perWire[i] = null;
            if (moves == null || moves.Count == 0)
                return;

            var ordered = new List<PboPartyMove>(moves.Count);
            foreach (var m in moves)
                ordered.Add(m);

            // Compatibility for reports where moves 2 and 3 are swapped by slot number (1,3,2,4).
            // In that shape, preserve source order for the first four battle wires.
            if (HasKnownSwappedMiddleSlotPattern(ordered))
            {
                for (int i = 0; i < 4 && i < ordered.Count; i++)
                    perWire[i] = ordered[i];
                return;
            }

            ordered.Sort((a, b) => a.SlotNum.CompareTo(b.SlotNum));

            var unassigned = new List<PboPartyMove>();
            foreach (var m in ordered)
            {
                int w = MoveSlotNumToWireIndex(m.SlotNum);
                if (w >= 0 && w <= 3 && perWire[w] == null)
                    perWire[w] = m;
                else
                    unassigned.Add(m);
            }

            foreach (var m in unassigned)
            {
                for (int w = 0; w < 4; w++)
                {
                    if (perWire[w] == null)
                    {
                        perWire[w] = m;
                        break;
                    }
                }
            }
        }

        /// <summary>Maps <c>PokemonMoveMessage.slotNum</c> to <c>SendAttack</c> id (0–3).</summary>
        private static int MoveSlotNumToWireIndex(int slotNum)
        {
            if (slotNum >= 1 && slotNum <= 4)
                return slotNum - 1;
            if (slotNum >= 5 && slotNum <= 8)
                return slotNum - 5;
            if (slotNum >= 0 && slotNum <= 3)
                return slotNum;
            return -1;
        }

        private static bool HasKnownSwappedMiddleSlotPattern(IReadOnlyList<PboPartyMove> moves)
        {
            if (moves == null || moves.Count < 4) return false;
            return moves[0]?.SlotNum == 1 &&
                   moves[1]?.SlotNum == 3 &&
                   moves[2]?.SlotNum == 2 &&
                   moves[3]?.SlotNum == 4;
        }

        /// <summary>PP at battle wire 0 after <see cref="FillPartyMovesPerBattleWire"/>.</summary>
        public int GetLeadFirstMoveWire0Pp()
        {
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null) return -1;
            var perWire = new PboPartyMove[4];
            FillPartyMovesPerBattleWire(lead.Moves, perWire);
            return perWire[0] != null ? perWire[0].Pp : -1;
        }

        /// <summary>Battle wire 0: <c>Pp == MaxPp</c> and <c>MaxPp &gt; 0</c>.</summary>
        public bool IsLeadFirstMoveWire0PpFull()
        {
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null) return false;
            var perWire = new PboPartyMove[4];
            FillPartyMovesPerBattleWire(lead.Moves, perWire);
            var m = perWire[0];
            return m != null && m.MaxPp > 0 && m.Pp == m.MaxPp;
        }

        /// <summary>
        /// Lead has at least one <see cref="PboPartyPokemon.Moves"/> entry (from login / Our_Poke). If false, PP-based routing cannot be trusted.
        /// </summary>
        public bool LeadHasParsedMoves()
        {
            var lead = GetLeadPartyPokemonForManualBattle();
            return lead?.Moves != null && lead.Moves.Count > 0;
        }

        /// <summary>
        /// True if the lead (first <see cref="PboPartyPokemon.Slot"/> with <see cref="PboPartyPokemon.CurrentHp"/> &gt; 0) has at least one move with <c>Pp &gt; 0</c>.
        /// True when no move list is present (unknown — do not treat as “out of PP”). False when every listed move has 0 PP (Struggle only).
        /// </summary>
        public bool LeadHasAnyUsableMovePp()
        {
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null || lead.Moves.Count == 0)
                return true;
            foreach (var m in lead.Moves)
            {
                if (m.Pp > 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True if some <b>living</b> party member has a non-empty move list and every listed move has <c>Pp &lt;= 0</c> (same idea as <see cref="LeadHasAnyUsableMovePp"/> but for any slot).
        /// Members with no moves list are skipped (unknown PP). Used for map 501 grind → nurse when any bench mon is drained.
        /// </summary>
        public bool PartyHasAnyLivingMemberWithoutUsableMovePp()
        {
            if (_party.Count == 0)
                return false;
            SortPartyBySlot();
            foreach (var p in _party)
            {
                if (p.CurrentHp <= 0)
                    continue;
                if (p.Moves == null || p.Moves.Count == 0)
                    continue;
                bool any = false;
                foreach (var m in p.Moves)
                {
                    if (m != null && m.Pp > 0)
                    {
                        any = true;
                        break;
                    }
                }
                if (!any)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Number of party members that are either fainted (<c>CurrentHp &lt;= 0</c>) or alive but have a non-empty moves list where all moves have <c>Pp &lt;= 0</c>.
        /// Used by nurse grind to apply the Heal trip threshold across HP and PP crises.
        /// </summary>
        public int GetPartyFaintOrNoPpCountForHeal()
        {
            if (_party.Count == 0)
                return 0;
            SortPartyBySlot();
            int n = 0;
            foreach (var p in _party)
            {
                if (p.CurrentHp <= 0)
                {
                    n++;
                    continue;
                }
                if (p.Moves == null || p.Moves.Count == 0)
                    continue;
                bool anyUsable = false;
                foreach (var m in p.Moves)
                {
                    if (m != null && m.Pp > 0)
                    {
                        anyUsable = true;
                        break;
                    }
                }
                if (!anyUsable)
                    n++;
            }
            return n;
        }

        /// <summary>
        /// After nurse / <c>Heal_Team_Mess</c>: every lead move with <c>MaxPp &gt; 0</c> has full <c>Pp</c>. False if no moves listed.
        /// </summary>
        public bool IsLeadAllListedMovesPpFull()
        {
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null || lead.Moves.Count == 0)
                return false;
            foreach (var m in lead.Moves)
            {
                if (m.MaxPp <= 0)
                    continue;
                if (m.Pp != m.MaxPp)
                    return false;
            }
            return true;
        }

        /// <summary>True if the lowest party <see cref="PboPartyPokemon.Slot"/> (first slot in roster order) has 0 HP.</summary>
        public bool IsFirstPartySlotFainted()
        {
            if (_party.Count == 0)
                return false;
            SortPartyBySlot();
            return _party[0].CurrentHp <= 0;
        }

        /// <summary>True if any roster member has <c>CurrentHp &lt;= 0</c> (after slot sort).</summary>
        public bool PartyHasAnyFainted()
        {
            if (_party.Count == 0)
                return false;
            SortPartyBySlot();
            foreach (var p in _party)
            {
                if (p.CurrentHp <= 0)
                    return true;
            }
            return false;
        }

        /// <summary>Number of party members with <c>CurrentHp &lt;= 0</c> (after slot sort).</summary>
        public int GetPartyFaintedCount()
        {
            if (_party.Count == 0)
                return 0;
            SortPartyBySlot();
            int n = 0;
            foreach (var p in _party)
            {
                if (p.CurrentHp <= 0)
                    n++;
            }
            return n;
        }

        /// <summary>
        /// Every party member has HP &gt; 0 and, when a cap exists (<see cref="_partyTrueMaxHp"/> from NPC/PVP init
        /// or <see cref="_partyMaxHpHint"/>), <c>CurrentHp</c> is at least that cap. Members with neither cap are only required to be alive.
        /// </summary>
        public bool PartyAllLivingHpAtKnownMax()
        {
            if (_party.Count == 0)
                return false;
            SortPartyBySlot();
            foreach (var p in _party)
            {
                if (p.CurrentHp <= 0)
                    return false;
                int cap = 0;
                if (_partyTrueMaxHp.TryGetValue(p.DatabaseId, out int trueMax) && trueMax > 0)
                    cap = trueMax;
                else if (_partyMaxHpHint.TryGetValue(p.DatabaseId, out int hint) && hint > 0)
                    cap = hint;
                if (cap > 0 && p.CurrentHp < cap)
                    return false;
            }
            return true;
        }

        private void ApplyLocalLeadMovePpSpend(int wireSlot)
        {
            if (wireSlot < 0 || wireSlot > 3)
                return;
            var lead = GetLeadPartyPokemonForManualBattle();
            if (lead?.Moves == null || lead.Moves.Count == 0)
                return;
            var perWire = new PboPartyMove[4];
            FillPartyMovesPerBattleWire(lead.Moves, perWire);
            var spent = perWire[wireSlot];
            if (spent == null || spent.Pp <= 0)
                return;

            var newMoves = new List<PboPartyMove>(lead.Moves.Count);
            foreach (var m in lead.Moves)
            {
                if (ReferenceEquals(m, spent) && m.Pp > 0)
                    newMoves.Add(new PboPartyMove(m.MoveId, m.Name, m.Pp - 1, m.MaxPp, m.SlotNum));
                else
                    newMoves.Add(m);
            }

            var updated = new PboPartyPokemon(lead.DatabaseId, lead.PokedexNum, lead.Slot, lead.Level, lead.CurrentHp, newMoves, lead.CurrentExp, lead.ExpForNextLevel, lead.HeldItemId, lead.IsShiny, lead.IsAlpha);
            UpsertPartyMember(updated);
            RaisePlayerStateUpdated();
        }

        public void SendFaintSwitch(int slot)
        {
            if (_wildBattleFromActQueueRem150 && !_actQueueWildLeadAckSent)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "Bat_Mov FAINT_SWITCH skipped — act-queue wild: waiting for LEAD_SELECTION");
                return;
            }
            if (ShouldBlockActQueueWildDuplicateBatMov("FAINT_SWITCH"))
                return;
            if (BattleSendTraceEnabled)
                EmitClientTrace("BatOut", "C→S type 6 Bat_Mov FAINT_SWITCH slot=" + slot + " moveType=" + ProtoBuilder.MoveFaintSwitch);
            _conn.Send(ProtoBuilder.BuildFaintSwitchPacket(slot));
            NoteActQueueWildBattleMoveCommitted();
        }

        /// <summary>
        /// Party list index (after <see cref="SortPartyBySlot"/>) of a living member to switch to after faint — same index space as wild init field 5 / lead selection.
        /// </summary>
        public bool TryGetFaintSwitchPartyListIndex(out int partyListIndex)
        {
            partyListIndex = -1;
            if (_party.Count == 0)
                return false;
            SortPartyBySlot();
            long activeDb = 0;
            int idx = _battleOurPartyListIndex;
            if (idx >= 0 && idx < _party.Count)
                activeDb = _party[idx].DatabaseId;
            else
            {
                foreach (var p in _party)
                {
                    if (p.CurrentHp > 0)
                    {
                        activeDb = p.DatabaseId;
                        break;
                    }
                }
            }

            for (int i = 0; i < _party.Count; i++)
            {
                if (_party[i].CurrentHp <= 0)
                    continue;
                if (activeDb > 0 && _party[i].DatabaseId == activeDb)
                    continue;
                partyListIndex = i;
                return true;
            }
            return false;
        }

        public void SendRun()
        {
            if (_wildBattleFromActQueueRem150 && !_actQueueWildLeadAckSent)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "Bat_Mov RUN skipped — act-queue wild: waiting for LEAD_SELECTION");
                return;
            }
            if (ShouldBlockActQueueWildDuplicateBatMov("RUN"))
                return;
            if (BattleSendTraceEnabled)
                EmitClientTrace("BatOut", "C→S type 6 Bat_Mov RUN moveType=" + ProtoBuilder.MoveRun);
            _conn.Send(ProtoBuilder.BuildRunPacket());
            NoteActQueueWildBattleMoveCommitted();
        }

        public void SendYesNoResponse(bool yes, int npcId, int npcMapId)
            => _conn.Send(ProtoBuilder.BuildYesNoResponsePacket(yes, npcId, npcMapId));

        public void SendBattleDialogClosed()
            => _conn.Send(ProtoBuilder.BuildBattleDialogClosedPacket());

        public void SendNpcBattleOverAck()
            => _conn.Send(ProtoBuilder.BuildNpcBattleOverAckPacket());

        public void SendMapLoadComplete()
            => _conn.Send(ProtoBuilder.BuildMapLoadCompletePacket());

        public void SendClientUpdateResponse(bool needsUpdate = false)
            => _conn.Send(ProtoBuilder.BuildClientUpdateResponsePacket(needsUpdate));

        /// <param name="declineReason">Short reason for UI/log summary line (optional).</param>
        public void SendIgnoreMovLearn(long pokemonId, string moveName, int moveBankAction, string declineReason = null)
        {
            EmitClientTrace("MoveLearn", "C→S 459 IgnoreLearnable pokemonId=" + pokemonId + " move='" + (moveName ?? "") + "' moveBankAction=" + moveBankAction);
            string who = FormatPartyMonSpeciesForLog(pokemonId);
            string mv = string.IsNullOrWhiteSpace(moveName) ? "(unknown move)" : moveName.Trim();
            string r = string.IsNullOrWhiteSpace(declineReason) ? "" : (" — " + declineReason.Trim());
            EmitClientTrace("MoveLearn", "Declined learning move '" + mv + "' for " + who + r);
            _conn.Send(ProtoBuilder.BuildIgnoreMoveLearnPacket(pokemonId, moveName, moveBankAction));
            _pendingLearnMoveByPokeId.Remove(pokemonId);
            _pendingLevelUpTargetByPokeId.Remove(pokemonId);
        }

        // ── Connection event handlers ─────────────────────────────────────────

        private void OnConnected()
        {
            TcpConnected?.Invoke();
            if (_pendingRegisterRequest != null)
            {
                var req = _pendingRegisterRequest;
                byte[] wire = ProtoBuilder.BuildRegisterPacket(
                    req.UserName,
                    req.Password,
                    req.EmailAddress,
                    req.Gender,
                    req.Skin,
                    req.Eyes,
                    req.Hair,
                    req.Shirt,
                    req.Pants,
                    req.Shoe);
                EmitClientTrace("Register", "C→S Reg_Mes (type " + ProtoBuilder.TypeRegister + ") user='" + req.UserName + "' emailLen=" + (req.EmailAddress != null ? req.EmailAddress.Length : 0));
                _conn.Send(wire);
                return;
            }

            byte[] loginWire = ProtoBuilder.BuildLoginPacket(_username, _password);
            AppendLoginWireLog(_username, loginWire);
            _conn.Send(loginWire);
        }

        /// <summary>
        /// Writes the exact TCP login frame to <c>Logs/pbo_login_wire.log</c> (under the app base directory)
        /// so it can be compared to a capture from the real client. Password is only present inside the hex.
        /// </summary>
        private static void AppendLoginWireLog(string username, byte[] wire)
        {
            if (!LoginWireLogEnabled) return;
            if (wire == null || wire.Length == 0) return;

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (string.IsNullOrEmpty(baseDir))
                    baseDir = ".";

                string dir = Path.Combine(baseDir, "Logs");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "pbo_login_wire.log");

                var sb = new StringBuilder(256 + wire.Length * 3);
                sb.AppendLine("==== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " ====");
                sb.Append("username=").Append(username ?? "").AppendLine();
                sb.Append("wire_len=").Append(wire.Length).AppendLine();
                sb.Append("wire_hex=").Append(ToHexSpaced(wire)).AppendLine();

                if (wire.Length > 4)
                {
                    int bodyLen = wire.Length - 4;
                    sb.Append("body_len=").Append(bodyLen).AppendLine();
                    sb.Append("body_hex=");
                    for (int i = 4; i < wire.Length; i++)
                    {
                        if (i > 4) sb.Append(' ');
                        sb.AppendFormat("{0:X2}", wire[i]);
                    }
                    sb.AppendLine();
                }

                sb.AppendLine();
                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // never block connect on logging
            }
        }

        private static string ToHexSpaced(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            var sb = new StringBuilder(data.Length * 3);
            for (int i = 0; i < data.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.AppendFormat("{0:X2}", data[i]);
            }
            return sb.ToString();
        }

        private void OnDisconnected(Exception ex)
        {
            StopIdleKeepAliveTimer();
            CancelActQueueWildLeadAckTimer();
            _actQueueWildLastExpPartyListIndex = -1;
            _actQueueWildLeadAckSent = false;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            LoginMacAddressUsed = string.Empty;
            _pendingRegisterRequest = null;
            IsLoggedIn = false;
            IsInBattle = false;
            _rankedPvpMatchOfferPending = false;
            _battleSessionKind = PboBattleSessionKind.None;
            LoadedBlazeMap = null;
            _party.Clear();
            _partyMaxHpHint.Clear();
            _partyTrueMaxHp.Clear();
            _yesNoPendingNpcId = 0;
            _yesNoPendingNpcMapId = 0;
            _npcInteractionTapNotBeforeUtc = DateTime.MinValue;
            DisposeLootBoxScheduledTimers();
            _lootBoxFallbackTapGeneration = 0;
            _awaitingLootBoxTapForItemId = 0;
            _pendingLearnMoveByPokeId.Clear();
            _pendingLevelUpTargetByPokeId.Clear();
            _suppressCompact65LearnUntilUtc.Clear();
            CancelProactiveLearnTimer();
            _money = 0;
            PboMoneyDebugLog.Write("Session", "Disconnected: money cleared to 0 (ex=" + (ex != null ? ex.GetType().Name : "null") + ")");
            _currentWildDexId = 0;
            _currentWildLevel = 0;
            _lastWildBattleEnemyIsShiny = false;
            _lastWildBattleEnemyIsAlpha = false;
            _lastWildInitWildPokemonMiscStatusOrdinal = -1;
            _lastWildOpponentShowdownFormIndex = -1;
            _lastWildOpponentShowdownSpeciesKey = null;
            ResetBattlePartySlotHint();
            _forceExtendedNextMovement = false;
            _bypassExtendedSyncThrottleOnce = false;
            ResetExtendedSyncSameTileStreakTracking();
            ClearInventory();
            ConnectionClosed?.Invoke(ex);
        }

        private void RestartIdleKeepAliveTimer()
        {
            lock (_idleKeepAliveLock)
            {
                _idleKeepAliveTimer?.Dispose();
                _idleKeepAliveTimer = null;
                if (!_idleKeepAliveEnabled || !_conn.IsConnected || !IsLoggedIn) return;
                int ms = _idleKeepAliveIntervalMs;
                if (ms < 10_000) ms = 10_000;
                if (ms > 600_000) ms = 600_000;
                _idleKeepAliveTimer = new Timer(_ => IdleKeepAliveCallback(), null, ms, ms);
            }
        }

        private void StopIdleKeepAliveTimer()
        {
            lock (_idleKeepAliveLock)
            {
                _idleKeepAliveTimer?.Dispose();
                _idleKeepAliveTimer = null;
            }
        }

        private void IdleKeepAliveCallback()
        {
            try
            {
                if (!_conn.IsConnected || !IsLoggedIn || IsInBattle || CurrentMapId <= 0) return;
                SendIdleKeepAliveMovementWireOnly();
            }
            catch
            {
                // ignore
            }
        }

        /// <summary>Extended map+sync movement only (see <see cref="SendMovementPackets"/> extended branch); does not call <see cref="ApplyMovementLocally"/> — use <c>Sync_Upd</c> (48) as authority.</summary>
        private void SendIdleKeepAliveMovementWireOnly()
        {
            if (!ExtendedMapSyncMovementEnabled)
                return;
            if (IsPostBattleVictoryMovementBlocked())
                return;
            DateTime now = DateTime.UtcNow;
            lock (_movementCadenceLock)
            {
                if (now < _extendedSyncNotBeforeUtc)
                    return;
                int wire = GameDirection.Up.ToWire();
                _conn.Send(ProtoBuilder.BuildMovementPacketWithMapContext(wire, CurrentMapId));
                _lastMinimalMovementWire = wire;
                _stepsSinceExtendedSync = 0;
                _extendedSyncNotBeforeUtc = now.AddMilliseconds(_extendedMovementMinIntervalMs);
            }
        }

        // ── Packet dispatcher ─────────────────────────────────────────────────

        /// <summary>Second byte of the body after the stripped TCP length: <see cref="ProtoBuilder.WireVersionV1"/> or <see cref="ProtoBuilder.WireVersionV2"/>.</summary>
        private static int GetWireVersion(byte[] body)
        {
            if (body == null || body.Length < 2 || body[0] != 0) return ProtoBuilder.WireVersionV1;
            return body[1];
        }

        private void OnPacketSentBody(byte[] body)
        {
            if (body == null || body.Length < 3) return;

            int typeId = ProtoReader.ReadTypeId(body, 2, body.Length - 2);
            if (typeId < 0) return;

            RawPacketSent?.Invoke(typeId, body);
        }

        private void OnPacketReceived(byte[] body)
        {
            if (body == null || body.Length < 3) return; // need at least 0x00 0x01 + 1 proto byte

            int typeId = ProtoReader.ReadTypeId(body, 2, body.Length - 2);
            if (typeId < 0) return;

            RawPacket?.Invoke(typeId, body);

            switch (typeId)
            {
                case 28:
                    // V2 type 28 = VolatileItemDropMess (NetworkMessageV2) — same numeric id as V1 Login_Succ_Mess.
                    if (GetWireVersion(body) == ProtoBuilder.WireVersionV2)
                        HandleVolatileItemDropV2(body);
                    else
                        HandleLoginSuccess(body);
                    break;
                case 22: HandleLoginFailed(body);      break;
                case 21:
                    if (_pendingRegisterRequest != null && GetWireVersion(body) == ProtoBuilder.WireVersionV1)
                        HandleRegistrationFailed(body);
                    break;
                case 29:
                    if (_pendingRegisterRequest != null && GetWireVersion(body) == ProtoBuilder.WireVersionV1)
                        HandleRegistrationSuccess(body);
                    break;
                case 31: HandleSwitchMap(body);        break;
                case 18: HandleWildBattleInit(body);   break;
                case 42: HandleNpcBattleInit(body);    break;
                case  7: HandlePvpBattleInit(body);    break;
                case 738: HandlePvpInitWithLeadPicking(body); break; // PvpInitWithLeadPickingMess — field 617
                case 739: HandlePvpInitAfterLeadSelection(body); break; // PvpInitAfterLeadSelectionMess — field 618
                case 271: HandleSharedBattleMessage(body); break;       // Shared_Battle_Mess — UI battle line (field 253)
                case 12: HandleBattleVictory(body);    break;
                case 13: HandleBattleLoss(body);       break;
                case 15: HandleBattleTie(body);        break;
                case 14: HandleFaintSwitch(body);      break;
                case 52:
                case 53:
                case 69:
                case 70:
                    EnsureInBattleFromAuxiliaryTraffic();
                    break;
                case 150:
                    // V2 header (00 02) = ShowdownBattleMess; V1 header (00 01) = Act_Que_Rem_Mess.
                    if (GetWireVersion(body) == ProtoBuilder.WireVersionV2)
                        HandleShowdownBattleV2(body);
                    else
                        HandleActQueueRemoveWildBattleDriver(body);
                    break;
                case 33: HandleHealTeam(body);         break;
                case 125: HandleYesNoQuestion(body);   break;
                case 65: HandleMoveLearnRequest(body); break;
                case 66: HandleMoveLearnAcceptIngest(body); break;
                case 39: HandleEvolutionPossible(body); break;
                case 64: HandleEvolveRequest(body); break;
                case 63: HandleEvolveSuccess(body); break;
                case 67:
                    // V1 only: Client_Upd_Req_Mess → reply 68. V2 type 67 is EnemyMountUpdateMess — wrong to answer with V1 68 (would be misread as ShinyTrackerDataRequestMess).
                    if (GetWireVersion(body) == ProtoBuilder.WireVersionV1)
                        HandleClientUpdateRequest();
                    break;
                case 30: HandleMovementRequest();      break;
                case 48: HandleSyncUpdate(body);         break;
                case 44: /* Map_Load_Comp_Mess — server echo, ignore */ break;
                case 45: /* Ack_Map_Loading_Mess — server-to-client only */ break;
                case 453: HandleForceEndBattle();      break;
                case 451: HandleSetPlayerNotBattling(); break;
                case  20: HandleFleeSuccess();         break;
                case  27: HandleOurPokemonMessage(body); break;
                case 560: HandleHpSyncAfterBattle(body); break;
                case 37: HandleExpGained(body); break;
                case 151: HandleCashReceived(body); break; // Cash_Rec_Mess — CashReceivedMessage (field 152)
                case 36: HandleLevelUp(body); break;
                case 55: HandlePokemonCatchFail(body); break;
                case 56: HandlePokemonCatchSuccess(body); break;
                case 127: HandleItemReceived(body); break;              // Item_Rec_Mess
                case 130: HandleItemQuantityChanged(body); break;      // Item_Qua_Chang_Mess
                case 141: HandleItemUseResponse(body); break;          // Item_Use_Res_Mess — approve/reject + reason (no bag delta on reject)
                case 503: HandleLootBoxOpenedReward(body); break;      // LootBoxOpenedRewardMess — chest UI; real client then sends two minimal type 5 taps
                case 478: HandleDroppedItemReceived(body); break;       // DroppedItemReceivedMess → field 427
                case 381: HandlePartyPokemonSwapResponse(body); break; // PartyPokemonSwapResponseMess
                case 159: HandleHoldItemChangeResponse(body); break;     // Hold_Item_Cha_Req_Res_Mess
                case 161: HandleHoldItemRemovalResponse(body); break;   // Hold_Item_Rem_Req_Res_Mess
                case 314: HandleRankedPvpMatchOffer(body); break;       // Ranked_Pvp_Request — ladder match-offer UI (before 738/7)
                case 315: // Ranked_Pvp_Not_Found
                case 317: // Ranked_Invalid_Team
                case 318: // Already_Looking_For_Ranked
                case 343: // Ranked_Clause_Viol_Mess
                case 348: // Ranked_Not_Active_Mess
                    ClearRankedPvpMatchOfferAsDeclinedOrFailed();
                    break;
                // All other types are silently ignored; RawPacket listeners can handle them.
            }
        }

        private void RaisePlayerStateUpdated()
        {
            PlayerStateUpdated?.Invoke();
        }

        private static List<PboPartyMove> ParsePartyMoves(byte[] inner)
        {
            var list = new List<PboPartyMove>();
            if (inner == null || inner.Length == 0) return list;
            var root = new ProtoReader(inner, 0, inner.Length);
            var blobs = root.ReadAllLenDelim(4);
            var rows = new List<(int moveId, int pp, int maxPp, string name, int slotRaw)>(blobs.Count);
            foreach (byte[] b in blobs)
            {
                if (b == null || b.Length == 0) continue;
                var m = new ProtoReader(b, 0, b.Length);
                int moveId = Math.Max(0, m.ReadVarintField(1));
                int pp = Math.Max(0, m.ReadVarintField(2));
                int maxPp = Math.Max(0, m.ReadVarintField(3));
                string name = m.ReadString(4) ?? "";
                int slotRaw = Math.Max(0, m.ReadVarintField(6));
                rows.Add((moveId, pp, maxPp, name, slotRaw));
            }
            // When any move uses slot 0, field 6 is 0-based (0–3); C→S learn nested 67 field 3 and S→C 66 use 1–4.
            // Otherwise keep raw (already 1–4 on some payloads) so we do not double-map.
            bool zeroBasedWire = false;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].slotRaw == 0) { zeroBasedWire = true; break; }
            }
            for (int i = 0; i < rows.Count; i++)
            {
                var t = rows[i];
                int slotNum = t.slotRaw;
                if (zeroBasedWire && slotNum >= 0 && slotNum < 4)
                    slotNum++;
                list.Add(new PboPartyMove(t.moveId, t.name, t.pp, t.maxPp, slotNum));
            }
            return list;
        }

        private static bool TryParseOurPokemonMessage(byte[] inner, out PboPartyPokemon poke)
        {
            poke = null;
            if (inner == null || inner.Length == 0) return false;
            var r = new ProtoReader(inner, 0, inner.Length);
            long id = r.ReadVarint64Field(1);
            if (id < 0) return false;
            int dex   = Math.Max(0, r.ReadVarintField(2));
            int slot  = Math.Max(0, r.ReadVarintField(5));
            int level = Math.Max(0, r.ReadVarintField(19));
            int hp    = Math.Max(0, r.ReadVarintField(20));
            int curExp = r.ReadVarintField(6);
            int expNext = r.ReadVarintField(7);
            int heldItemId = Math.Max(0, r.ReadVarintField(16));
            bool isShiny = r.ReadVarintField(11) == 1;
            bool isAlpha = r.ReadVarintField(27) == 1;
            var moves = ParsePartyMoves(inner);
            poke = new PboPartyPokemon(id, dex, slot, level, hp, moves, curExp, expNext, heldItemId, isShiny, isAlpha);
            return true;
        }

        private void SortPartyBySlot()
        {
            _party.Sort((a, b) => a.Slot.CompareTo(b.Slot));
        }

        /// <summary>Level for <c>pbo_pokemondata.json</c> learnset lookup: party level, bumped by <see cref="_pendingLevelUpTargetByPokeId"/> after Lev_Up field 5 (avoids matching at Lv 10 when Quick Attack is the Lv 11 row).</summary>
        private int GetEffectiveLevelForLearnsetGuess(PboPartyPokemon mon)
        {
            if (mon == null) return 1;
            int lv = mon.Level < 1 ? 1 : mon.Level;
            if (_pendingLevelUpTargetByPokeId.TryGetValue(mon.DatabaseId, out int tgt) && tgt > lv)
                lv = tgt;
            return lv;
        }

        /// <summary>True if <paramref name="pendingMoveName"/> appears on the <c>levelUpMoves</c> row for <paramref name="pokedexNum"/> at <paramref name="level"/> (ignores whether the party already knows the move).</summary>
        private static bool PendingLearnMoveNameOnSpeciesLevelRow(int pokedexNum, int level, string pendingMoveName)
        {
            if (pokedexNum <= 0 || level < 1 || string.IsNullOrWhiteSpace(pendingMoveName)) return false;
            if (!PboPokedexLearnset.TryGetMovesAtLevel(pokedexNum, level, out var row)) return false;
            string pn = PboPokedexLearnset.NormalizeMoveName(pendingMoveName);
            for (int i = 0; i < row.Count; i++)
            {
                string mv = row[i];
                if (string.IsNullOrWhiteSpace(mv)) continue;
                if (PboPokedexLearnset.NormalizeMoveName(mv) == pn) return true;
            }
            return false;
        }

        /// <summary><c>NetworkMessage.partyPokemonSwapResponseMessage</c> (proto field 344).</summary>
        private const int FieldPartyPokemonSwapResponse = 344;

        /// <summary><c>PartyPokemonSwapResponseMess</c> (381): apply <c>newParty</c> slot assignments so UI / grind lead order match the server.</summary>
        private void HandlePartyPokemonSwapResponse(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(FieldPartyPokemonSwapResponse);
                if (inner == null) return;
                if (inner.ReadVarintField(1) != 1) return;
                var slotBlobs = inner.ReadAllLenDelim(2);
                if (slotBlobs == null || slotBlobs.Count == 0) return;

                var newSlots = new List<KeyValuePair<long, int>>();
                for (int s = 0; s < slotBlobs.Count; s++)
                {
                    byte[] slotBlob = slotBlobs[s];
                    if (slotBlob == null || slotBlob.Length == 0) continue;
                    var pr = new ProtoReader(slotBlob, 0, slotBlob.Length);
                    long pid = pr.ReadVarint64Field(1);
                    int newSlot = pr.ReadVarintField(2);
                    if (pid < 0 || newSlot < 0) continue;
                    newSlots.Add(new KeyValuePair<long, int>(pid, newSlot));
                }
                if (newSlots.Count == 0) return;

                SortPartyBySlot();
                var oldSlotById = new Dictionary<long, int>();
                for (int i = 0; i < _party.Count; i++)
                {
                    var p = _party[i];
                    oldSlotById[p.DatabaseId] = p.Slot;
                }

                for (int i = 0; i < newSlots.Count; i++)
                    ApplyPartySlotNumber(newSlots[i].Key, newSlots[i].Value);
                SortPartyBySlot();

                EmitPartySwapConfirmedTrace(newSlots, oldSlotById);
                RaisePlayerStateUpdated();
            }
            catch
            {
                // ignore malformed
            }
        }

        private void ApplyPartyHeldItem(long databaseId, int heldItemId)
        {
            if (databaseId <= 0) return;
            if (heldItemId < 0) heldItemId = 0;
            for (int i = 0; i < _party.Count; i++)
            {
                var p = _party[i];
                if (p.DatabaseId != databaseId) continue;
                _party[i] = new PboPartyPokemon(
                    p.DatabaseId, p.PokedexNum, p.Slot, p.Level, p.CurrentHp, p.Moves,
                    p.CurrentExp, p.ExpForNextLevel, heldItemId, p.IsShiny, p.IsAlpha);
                return;
            }
        }

        private void HandleHoldItemChangeResponse(byte[] body)
        {
            try
            {
                var inner = new ProtoReader(body, 2, body.Length - 2).Nested(159);
                if (inner == null) return;
                if (inner.ReadVarintField(1) != 1) return;
                int itemId = inner.ReadVarintField(2);
                long pokeId = inner.ReadVarint64Field(3);
                if (pokeId <= 0 || itemId <= 0) return;
                PboPartyPokemon monBefore = FindPartyMonByDatabaseId(pokeId);
                string who = FormatPartySpeciesName(monBefore);
                string itemLabel = PboItemCatalog.TryGetName(itemId, out string inm) && !string.IsNullOrWhiteSpace(inm)
                    ? (inm + " (" + itemId + ")")
                    : ("itemId " + itemId);
                ApplyPartyHeldItem(pokeId, itemId);
                EmitClientTrace("HoldItem", "Equipped " + itemLabel + " on " + who + " (pokemonId=" + pokeId + ").");
                RaisePlayerStateUpdated();
            }
            catch
            {
                // ignore malformed
            }
        }

        private void HandleHoldItemRemovalResponse(byte[] body)
        {
            try
            {
                var inner = new ProtoReader(body, 2, body.Length - 2).Nested(161);
                if (inner == null) return;
                if (inner.ReadVarintField(1) != 1) return;
                long pokeId = inner.ReadVarint64Field(2);
                if (pokeId <= 0) return;
                PboPartyPokemon monBefore = FindPartyMonByDatabaseId(pokeId);
                int returnedId = monBefore?.HeldItemId ?? 0;
                string who = FormatPartySpeciesName(monBefore);
                ApplyPartyHeldItem(pokeId, 0);
                if (returnedId > 0)
                {
                    string itemLabel = PboItemCatalog.TryGetName(returnedId, out string rn) && !string.IsNullOrWhiteSpace(rn)
                        ? (rn + " (" + returnedId + ")")
                        : ("itemId " + returnedId);
                    EmitClientTrace("HoldItem", "Returned " + itemLabel + " from " + who + " to bag (pokemonId=" + pokeId + ").");
                }
                else
                    EmitClientTrace("HoldItem", "Removed held item from " + who + " (pokemonId=" + pokeId + ").");
                RaisePlayerStateUpdated();
            }
            catch
            {
                // ignore malformed
            }
        }

        private static string FormatPartySpeciesName(PboPartyPokemon p)
        {
            if (p == null) return "?";
            string n = PboPokedexCatalog.TryGetName(p.PokedexNum, out string nm) && !string.IsNullOrEmpty(nm)
                ? nm
                : ("Dex#" + p.PokedexNum);
            if (p.IsShiny) n += " ★";
            if (p.IsAlpha) n += " A";
            return n;
        }

        /// <summary>Party slot in logs as 1-based party position (server wire uses 0-based <see cref="PboPartyPokemon.Slot"/>).</summary>
        private static int PartySlotDisplay1Based(int wireSlot)
        {
            return wireSlot < 0 ? 0 : wireSlot + 1;
        }

        private PboPartyPokemon FindPartyMonByDatabaseId(long databaseId)
        {
            for (int i = 0; i < _party.Count; i++)
            {
                if (_party[i].DatabaseId == databaseId)
                    return _party[i];
            }
            return null;
        }

        private void EmitPartySwapConfirmedTrace(List<KeyValuePair<long, int>> newSlots, Dictionary<long, int> oldSlotById)
        {
            var changed = new List<KeyValuePair<long, int>>();
            for (int i = 0; i < newSlots.Count; i++)
            {
                long id = newSlots[i].Key;
                int ns = newSlots[i].Value;
                if (!oldSlotById.TryGetValue(id, out int os) || os == ns) continue;
                changed.Add(newSlots[i]);
            }
            if (changed.Count == 0) return;

            if (changed.Count == 2)
            {
                long id0 = changed[0].Key, id1 = changed[1].Key;
                int on0 = oldSlotById[id0], nn0 = changed[0].Value;
                int on1 = oldSlotById[id1], nn1 = changed[1].Value;
                var m0 = FindPartyMonByDatabaseId(id0);
                var m1 = FindPartyMonByDatabaseId(id1);
                string n0 = FormatPartySpeciesName(m0);
                string n1 = FormatPartySpeciesName(m1);
                EmitClientTrace("PartySwap", "Switched " + n0 + " (party " + PartySlotDisplay1Based(on0) + "→" + PartySlotDisplay1Based(nn0) + ") with " + n1 + " (party " + PartySlotDisplay1Based(on1) + "→" + PartySlotDisplay1Based(nn1) + ").");
                return;
            }

            var sb = new StringBuilder();
            sb.Append("Party order updated:");
            for (int i = 0; i < changed.Count; i++)
            {
                long id = changed[i].Key;
                int nn = changed[i].Value;
                int on = oldSlotById[id];
                var m = FindPartyMonByDatabaseId(id);
                sb.Append(" ").Append(FormatPartySpeciesName(m)).Append(" (")
                    .Append(PartySlotDisplay1Based(on)).Append("→").Append(PartySlotDisplay1Based(nn)).Append(")");
                if (i < changed.Count - 1) sb.Append(" ·");
            }
            sb.Append(".");
            EmitClientTrace("PartySwap", sb.ToString());
        }

        private void ApplyPartySlotNumber(long databaseId, int newSlotNum)
        {
            for (int i = 0; i < _party.Count; i++)
            {
                if (_party[i].DatabaseId != databaseId) continue;
                var p = _party[i];
                _party[i] = new PboPartyPokemon(p.DatabaseId, p.PokedexNum, newSlotNum, p.Level, p.CurrentHp, p.Moves, p.CurrentExp, p.ExpForNextLevel, p.HeldItemId, p.IsShiny, p.IsAlpha);
                return;
            }
        }

        /// <summary>
        /// Request party reorder: <c>PartyPokeSwapRequestMess</c> (380). Server answers with 381 / follower 278 may follow.
        /// </summary>
        public void SendPartyPokeSwap(long poke1DatabaseId, long poke2DatabaseId)
        {
            byte[] pkt = ProtoBuilder.BuildPartyPokeSwapPacket(poke1DatabaseId, poke2DatabaseId);
            if (pkt == null) return;
            _conn.Send(pkt);
        }

        /// <summary>Equip a bag item (catalog id) onto a party member (<c>Hold_Item_Cha_Req_Mess</c> / 158).</summary>
        public void SendHoldItemChangeRequest(int itemId, long pokemonDatabaseId)
        {
            byte[] pkt = ProtoBuilder.BuildHoldItemChangeRequestPacket(itemId, pokemonDatabaseId);
            if (pkt == null) return;
            _conn.Send(pkt);
        }

        /// <summary>Remove held item from a party member (<c>Hold_Item_Rem_Req_Mess</c> / 160).</summary>
        public void SendHoldItemRemovalRequest(long pokemonDatabaseId)
        {
            byte[] pkt = ProtoBuilder.BuildHoldItemRemovalRequestPacket(pokemonDatabaseId);
            if (pkt == null) return;
            _conn.Send(pkt);
        }

        private void DisposeLootBoxScheduledTimers()
        {
            lock (_lootBoxFallbackTimerLock)
            {
                _lootBoxFallbackTapTimer?.Dispose();
                _lootBoxFallbackTapTimer = null;
                _lootBoxReward450Timer?.Dispose();
                _lootBoxReward450Timer = null;
            }
        }

        /// <summary>Stops fallback timer and clears pending loot-box state (invalidates scheduled fallback via <see cref="_lootBoxFallbackTapGeneration"/>).</summary>
        private void CancelLootBoxRevealExpectation()
        {
            DisposeLootBoxScheduledTimers();
            _lootBoxFallbackTapGeneration++;
            _awaitingLootBoxTapForItemId = 0;
        }

        private void ScheduleLootBoxFallbackTap(int itemId)
        {
            lock (_lootBoxFallbackTimerLock)
            {
                _lootBoxFallbackTapTimer?.Dispose();
                _lootBoxFallbackTapTimer = null;
                int genSnapshot = _lootBoxFallbackTapGeneration;
                _lootBoxFallbackTapTimer = new Timer(_ =>
                {
                    try
                    {
                        OnLootBoxFallbackTapTimer(genSnapshot, itemId);
                    }
                    catch
                    {
                        // ignore
                    }
                }, null, 1000, Timeout.Infinite);
            }
        }

        private void OnLootBoxFallbackTapTimer(int capturedGeneration, int itemId)
        {
            lock (_lootBoxFallbackTimerLock)
            {
                _lootBoxFallbackTapTimer?.Dispose();
                _lootBoxFallbackTapTimer = null;
            }

            if (capturedGeneration != _lootBoxFallbackTapGeneration)
                return;
            if (_awaitingLootBoxTapForItemId != itemId)
                return;
            EmitClientTrace("Bag", "Loot box: no S→C 503 before fallback window — sending chest reveal tap (same as tapping chest image)");
            SendLootBoxChestRevealTap();
            _awaitingLootBoxTapForItemId = 0;
            _lootBoxFallbackTapGeneration++;
            ScheduleLootBoxRewardOverlayDismiss450();
        }

        /// <summary>Overworld bag use (<c>Bag_Item_Use_mess</c> / 128). Loot-style chests: server may send <c>LootBoxOpenedRewardMess</c> (503); set <paramref name="expectLootBoxRevealAfter503"/> so we auto-send the chest-image tap after 503 or after a short fallback if 503 never arrives on this link.</summary>
        public void SendBagItemUse(int itemId, int innerField5 = 2, bool expectLootBoxRevealAfter503 = false)
        {
            if (_conn == null || !_conn.IsConnected || !IsLoggedIn || IsInBattle)
                return;
            if (expectLootBoxRevealAfter503)
            {
                CancelLootBoxRevealExpectation();
                _awaitingLootBoxTapForItemId = itemId;
            }
            byte[] pkt = ProtoBuilder.BuildBagItemUsePacket(itemId, innerField5);
            _conn.Send(pkt);
            EmitClientTrace("Bag", "C→S type 128 Bag_Item_Use itemId=" + itemId + " inner5=" + innerField5 + (expectLootBoxRevealAfter503 ? " expect503LootBoxTap=1" : ""));
            if (pkt != null && pkt.Length > 4)
            {
                var wireWithoutLen = new byte[pkt.Length - 4];
                Buffer.BlockCopy(pkt, 4, wireWithoutLen, 0, wireWithoutLen.Length);
                EmitClientTrace("Bag", "C→S type 128 wire(afterLen)=" + ToHexSpaced(wireWithoutLen));
            }
            if (expectLootBoxRevealAfter503)
                ScheduleLootBoxFallbackTap(itemId);
        }

        /// <summary>
        /// Real client “tap” on the chest image after <c>LootBoxOpenedRewardMess</c> (503): two minimal <c>Movement_Mess</c> in on-screen DOWN direction (wire 4).
        /// Capture: <c>untitled/logs/pbo-inspector-20260416_115610.log</c> after C→S 128.
        /// Does not apply local tile movement. Intentionally allows while <see cref="IsInBattle"/> — chest overlay can appear in odd states; skipping the tap was causing no 127/130.
        /// </summary>
        public void SendLootBoxChestRevealTap()
        {
            if (_conn == null || !_conn.IsConnected || !IsLoggedIn)
                return;
            int w = GameDirection.Down.ToWire();
            byte[] pkt = ProtoBuilder.BuildMovementPacket(w);
            _conn.Send(pkt);
            _conn.Send(pkt);
            EmitClientTrace("Bag", "C→S type 5 x2 minimal Movement_Mess (loot box chest image tap) wire=" + w);
        }

        /// <summary>After chest-image tap, send <c>BattleDialogClosed</c> (450) once — real client dismisses reward overlay; does not call proactive-learn reschedule.</summary>
        private void ScheduleLootBoxRewardOverlayDismiss450()
        {
            lock (_lootBoxFallbackTimerLock)
            {
                _lootBoxReward450Timer?.Dispose();
                _lootBoxReward450Timer = null;
                int genSnapshot = _lootBoxFallbackTapGeneration;
                _lootBoxReward450Timer = new Timer(_ =>
                {
                    try
                    {
                        OnLootBoxReward450Timer(genSnapshot);
                    }
                    catch
                    {
                        // ignore
                    }
                }, null, 220, Timeout.Infinite);
            }
        }

        private void OnLootBoxReward450Timer(int capturedGeneration)
        {
            lock (_lootBoxFallbackTimerLock)
            {
                _lootBoxReward450Timer?.Dispose();
                _lootBoxReward450Timer = null;
            }

            if (capturedGeneration != _lootBoxFallbackTapGeneration)
                return;
            if (_conn == null || !_conn.IsConnected || !IsLoggedIn)
                return;
            byte[] pkt = ProtoBuilder.BuildBattleDialogClosedPacket();
            if (pkt == null)
                return;
            _conn.Send(pkt);
            EmitClientTrace("Bag", "C→S type 450 BattleDialogClosed (loot box reward overlay dismiss)");
        }

        /// <summary>Clears the pending loot-box tap correlation (e.g. Mart wait timed out before S→C 503).</summary>
        public void ClearAwaitingLootBoxRevealTap() => CancelLootBoxRevealExpectation();

        private void UpsertPartyMember(PboPartyPokemon p)
        {
            for (int i = 0; i < _party.Count; i++)
            {
                if (_party[i].DatabaseId != p.DatabaseId) continue;
                int prevHp = _party[i].CurrentHp;
                if (p.CurrentHp <= 0 && prevHp > 0)
                    NotePartyHpSample(p.DatabaseId, prevHp);
                NotePartyHpSample(p.DatabaseId, p.CurrentHp);
                _party[i] = p;
                SortPartyBySlot();
                return;
            }
            NotePartyHpSample(p.DatabaseId, p.CurrentHp);
            _party.Add(p);
            SortPartyBySlot();
        }

        private void ApplyPartyHp(long databaseId, int currHp)
        {
            if (currHp <= 0)
            {
                for (int i = 0; i < _party.Count; i++)
                {
                    if (_party[i].DatabaseId != databaseId) continue;
                    int was = _party[i].CurrentHp;
                    if (was > 0)
                        NotePartyHpSample(databaseId, was);
                    break;
                }
            }
            NotePartyHpSample(databaseId, currHp);
            for (int i = 0; i < _party.Count; i++)
            {
                if (_party[i].DatabaseId != databaseId) continue;
                _party[i].SetCurrentHp(currHp);
                return;
            }
        }

        /// <summary>Track upper bound on max HP from snapshots (login / Our_Poke / HP sync). Ignores <c>&lt;= 0</c> so faint does not pin the heal hint at zero.</summary>
        private void NotePartyHpSample(long databaseId, int hp)
        {
            if (hp <= 0) return;
            if (!_partyMaxHpHint.TryGetValue(databaseId, out int prev) || hp > prev)
                _partyMaxHpHint[databaseId] = hp;
        }

        /// <summary>Stores battle init <c>currentPokemonMaxHp</c> (NPC/PVP) and raises <see cref="_partyMaxHpHint"/> so nurse heal can reach full HP without an embedded party.</summary>
        private void NotePartyTrueMaxHp(long databaseId, int maxHp)
        {
            if (databaseId <= 0 || maxHp <= 0) return;
            if (!_partyTrueMaxHp.TryGetValue(databaseId, out int prev) || maxHp > prev)
                _partyTrueMaxHp[databaseId] = maxHp;
            NotePartyHpSample(databaseId, maxHp);
        }

        /// <summary><c>Heal_Team_Mess</c> (33): <c>HealTeamMessage</c> is often empty — restore PP to max and HP to <see cref="_partyTrueMaxHp"/> / <see cref="_partyMaxHpHint"/>. Merges embedded <c>OurPokemonMessage</c> blobs first when the server sends them.</summary>
        private void ApplyHealTeamEffects()
        {
            for (int i = 0; i < _party.Count; i++)
            {
                var p = _party[i];
                int targetHp = p.CurrentHp;
                if (_partyTrueMaxHp.TryGetValue(p.DatabaseId, out int trueMax) && trueMax > targetHp)
                    targetHp = trueMax;
                if (_partyMaxHpHint.TryGetValue(p.DatabaseId, out int hint) && hint > targetHp)
                    targetHp = hint;

                // Empty heal payload + no battle/login max: faint (0 HP) stayed 0. Nurse/PC still restores — avoid stuck 0 / ? UI.
                if (targetHp <= 0)
                {
                    if (_partyTrueMaxHp.TryGetValue(p.DatabaseId, out int tm) && tm > 0)
                        targetHp = tm;
                    else if (_partyMaxHpHint.TryGetValue(p.DatabaseId, out int hm) && hm > 0)
                        targetHp = hm;
                    else
                        targetHp = 1;
                }

                var newMoves = new List<PboPartyMove>();
                foreach (var m in p.Moves)
                    newMoves.Add(new PboPartyMove(m.MoveId, m.Name, m.MaxPp, m.MaxPp, m.SlotNum));

                _party[i] = new PboPartyPokemon(p.DatabaseId, p.PokedexNum, p.Slot, p.Level, targetHp, newMoves, p.CurrentExp, p.ExpForNextLevel, p.HeldItemId, p.IsShiny, p.IsAlpha);
                NotePartyHpSample(p.DatabaseId, targetHp);
            }
            SortPartyBySlot();
        }

        /// <summary><c>Our_Poke_Mess</c> — single <c>OurPokemonMessage</c> in field 28.</summary>
        private void HandleOurPokemonMessage(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                byte[] inner = r.ReadLenDelim(28);
                if (inner == null || !TryParseOurPokemonMessage(inner, out var p)) return;
                UpsertPartyMember(p);
                if (IsInBattle && _wildBattleFromActQueueRem150 && _actQueueWildLeadAckSent)
                    TryReleaseActQueueWildBatMoveAwaiting(ActQueueWildBatMoveReleaseDebounceMs, "S→C 27");
                RaisePlayerStateUpdated();
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary><c>Cash_Rec_Mess</c> (151): nested field 152 <c>CashReceivedMessage</c> — <c>cash</c> amount received (battle payouts, etc.).</summary>
        private void HandleCashReceived(byte[] body)
        {
            int before = _money;
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(152);
                if (inner == null)
                {
                    PboMoneyDebugLog.Write("Cash151", "no nested 152 money=" + before + " hex=" + PboMoneyDebugLog.HexPreview(body, 2, 64));
                    return;
                }
                int cash = inner.ReadVarintField(1);
                if (cash <= 0)
                {
                    PboMoneyDebugLog.Write("Cash151", "cash<=0 raw=" + cash + " money=" + before);
                    return;
                }
                LastBattleMoneyReward = cash;
                _money += cash;
                PboMoneyDebugLog.Write("Cash151", "+" + cash + " before=" + before + " after=" + _money);
                RaisePlayerStateUpdated();
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "S→C 151 Cash_Rec_Mess +" + cash + " → Money=" + _money);
            }
            catch (Exception ex)
            {
                PboMoneyDebugLog.Write("Cash151", "exception " + ex.GetType().Name + " before=" + before);
            }
        }

        /// <summary><c>Exp_Gain_Mess</c> (37): nested field 38 <c>ExpGainedMessage</c> (<c>exp</c>, <c>partyNum</c>) — usually after each battle participant gets EXP.</summary>
        private void HandleExpGained(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(38);
                if (inner == null) return;
                int delta = inner.ReadVarintField(1);
                int partyNum = inner.ReadVarintField(2);
                if (delta <= 0 || partyNum < 0) return;
                SortPartyBySlot();
                if (partyNum >= _party.Count) return;
                var p = _party[partyNum];
                EmitClientTrace("Battle", FormatSpeciesFromDex(p.PokedexNum) + " gained " + delta + " EXP");
                if (p.CurrentExp < 0 || p.ExpForNextLevel <= 0) return;
                int next = p.CurrentExp + delta;
                _party[partyNum] = new PboPartyPokemon(p.DatabaseId, p.PokedexNum, p.Slot, p.Level, p.CurrentHp, p.Moves, next, p.ExpForNextLevel, p.HeldItemId, p.IsShiny, p.IsAlpha);
                RaisePlayerStateUpdated();

                if (IsInBattle && _wildBattleFromActQueueRem150)
                    TryReleaseActQueueWildBatMoveAwaiting(0, "S→C 37");

                if (IsInBattle
                    && _battleSessionKind == PboBattleSessionKind.Wild
                    && _wildBattleFromActQueueRem150
                    && delta > 0)
                {
                    _actQueueWildLastExpPartyListIndex = partyNum;
                    CompleteWildVictoryFromActQueueExpGrant();
                }
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary>
        /// Act-queue wild (150, no 18): server may send <c>Exp_Gain</c> (37) without <c>Batt_Vic</c> (12). Mirror victory cleanup so UI stops attacking and <c>450</c> runs.
        /// </summary>
        private void CompleteWildVictoryFromActQueueExpGrant()
        {
            CancelActQueueWildLeadAckTimer();
            if (_actQueuePendingPrizeMoney > 0)
            {
                int before = _money;
                int cash = _actQueuePendingPrizeMoney;
                _actQueuePendingPrizeMoney = 0;
                LastBattleMoneyReward = cash;
                _money += cash;
                PboMoneyDebugLog.Write("ActQ150Prize", "+" + cash + " before=" + before + " after=" + _money);
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "Act-queue wild (150): prize +" + cash + " → Money=" + _money);
            }
            else
            {
                PboMoneyDebugLog.Write("ActQ37Victory",
                    "Victory closed via S→C 37 only (no S→C 12 Batt_Vic / 151 Cash_Rec in this flow, and no prize on 150 field 4) — money=" + _money);
            }
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            ResetMinimalMovementBurstPairing();
            AcknowledgeBattleUiClosedToServer();
            SchedulePostVictoryMovementCooldown();
            BattleWon?.Invoke(true);
            RaisePlayerStateUpdated();
            try
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "Act-queue wild (150): S→C Exp_Gain (37) — treated as victory (IsInBattle=false, battle UI ack)");
            }
            catch
            {
                // ignore
            }
        }

        /// <summary><c>Lev_Up_Mess</c> (36): nested field 37 <c>LevelUpMessage</c> — level, <c>currExp</c>, <c>expForNextLevel</c>, <c>pokemonId</c>.</summary>
        private void HandleLevelUp(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(37);
                if (inner == null) return;
                int level = inner.ReadVarintField(1);
                int currExp = inner.ReadVarintField(2);
                int expNext = inner.ReadVarintField(3);
                long pokeId = inner.ReadVarint64Field(4);
                if (pokeId < 0) return;
                if (level < 1) level = 1;
                var levelUpMoveStrings = new List<string>();
                foreach (byte[] mvBlob in inner.ReadAllLenDelim(5))
                {
                    if (mvBlob == null || mvBlob.Length == 0) continue;
                    string offered = Encoding.UTF8.GetString(mvBlob);
                    if (string.IsNullOrWhiteSpace(offered)) continue;
                    string t = offered.Trim();
                    levelUpMoveStrings.Add(t);
                    _pendingLearnMoveByPokeId[pokeId] = t;
                    _pendingLevelUpTargetByPokeId[pokeId] = level;
                }
                SortPartyBySlot();
                for (int i = 0; i < _party.Count; i++)
                {
                    if (_party[i].DatabaseId != pokeId) continue;
                    var p = _party[i];
                    if (LevelUpTraceEnabled)
                    {
                        string species = FormatSpeciesFromDex(p.PokedexNum);
                        int prevLv = p.Level;
                        string line = prevLv > 0 && prevLv != level
                            ? species + " leveled up from " + prevLv + " to " + level
                            : species + " leveled up to " + level;
                        if (levelUpMoveStrings.Count > 0)
                            line += " — move(s) on wire: " + string.Join(", ", levelUpMoveStrings);
                        EmitClientTrace("LevelUp", line);
                    }
                    if (levelUpMoveStrings.Count > 0)
                    {
                        string species = FormatSpeciesFromDex(p.PokedexNum);
                        EmitClientTrace("MoveLearn", "Move(s) named on level-up (type 36) for " + species + ": " + string.Join(", ", levelUpMoveStrings)
                            + " — will send proactive C→S 65 (official client; not only on compact S→C 65).");
                    }
                    int ce = currExp >= 0 ? currExp : p.CurrentExp;
                    int en = expNext >= 0 ? expNext : p.ExpForNextLevel;
                    _partyTrueMaxHp.Remove(pokeId);
                    _party[i] = new PboPartyPokemon(p.DatabaseId, p.PokedexNum, p.Slot, level, p.CurrentHp, p.Moves, ce, en, p.HeldItemId, p.IsShiny, p.IsAlpha);
                    RaisePlayerStateUpdated();
                    if (levelUpMoveStrings.Count > 0)
                        ScheduleProactiveLearnAfterLevelUp(pokeId, levelUpMoveStrings[levelUpMoveStrings.Count - 1]);
                    return;
                }

                if (LevelUpTraceEnabled)
                {
                    string extra = levelUpMoveStrings.Count > 0 ? (" — move(s) on wire: " + string.Join(", ", levelUpMoveStrings)) : "";
                    EmitClientTrace("LevelUp", "Pokémon db id " + pokeId + " leveled up to " + level + " (party not matched yet; UI level may update on Our_Poke)" + extra);
                }
                if (levelUpMoveStrings.Count > 0)
                {
                    EmitClientTrace("MoveLearn", "Move(s) named on level-up (type 36) for db id " + pokeId + ": " + string.Join(", ", levelUpMoveStrings)
                        + " — party not matched yet; scheduling proactive C→S 65 when possible.");
                    ScheduleProactiveLearnAfterLevelUp(pokeId, levelUpMoveStrings[levelUpMoveStrings.Count - 1]);
                }
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary><c>HpSyncAfterBattleMess</c> (560) — field 489, repeated <c>HpSyncMessage</c> (currHp, id). Move PP is not included; PP is refreshed from <c>Our_Poke_Mess</c> (27) when the server sends it, and kept consistent between those updates by <see cref="ApplyLocalLeadMovePpSpend"/> after <see cref="SendAttack"/>.</summary>
        private void HandleHpSyncAfterBattle(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var sync = r.Nested(489);
                if (sync == null) return;
                foreach (byte[] blob in sync.ReadAllLenDelim(1))
                {
                    var m = new ProtoReader(blob, 0, blob.Length);
                    int hp = m.ReadVarintField(1);
                    long id = m.ReadVarint64Field(2);
                    if (hp < 0 || id < 0) continue;
                    ApplyPartyHp(id, hp);
                }
                RaisePlayerStateUpdated();
                if (IsInBattle && _wildBattleFromActQueueRem150)
                    TryReleaseActQueueWildBatMoveAwaiting(0, "S→C 560");
            }
            catch
            {
                // ignore
            }
        }

        /// <summary><c>SetPlayerNotBattlingOnClientMessage</c> (451) — server clears battle flag after dialogs.</summary>
        private void HandleSetPlayerNotBattling()
        {
            CancelActQueueWildLeadAckTimer();
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            _rankedPvpMatchOfferPending = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            _battleSessionKind = PboBattleSessionKind.None;
            // Victory/catch already sent 450; captures often show 451 ~200–300 ms later while
            // <see cref="SchedulePostVictoryMovementCooldown"/> still blocks <see cref="SendMovement"/> for up to
            // <see cref="BattleWonMovementDelayMs"/> — bot looked "stuck" after 450 until the timer fired.
            bool hadVictoryMovementCooldown = IsBattleVictoryMovementCooldownActive;
            ClearPostVictoryMovementCooldown();
            if (hadVictoryMovementCooldown)
                PostBattleVictoryMovementCooldownEnded?.Invoke();
            RaisePlayerStateUpdated();
            // Proactive Lev_Up → C→S 65: inspector shows learn ~3.5s after 451, not ~0.5s after 450; reschedule from here so the server accepts learn.
            RescheduleProactiveLearnSoonAfterNotBattling451();
        }

        /// <summary><c>Flee_Suc_Mes</c> (20) — escaped wild battle.</summary>
        private void HandleFleeSuccess()
        {
            CancelActQueueWildLeadAckTimer();
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            _rankedPvpMatchOfferPending = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            AcknowledgeBattleUiClosedToServer();
            RaisePlayerStateUpdated();
        }

        // ── Individual message handlers ───────────────────────────────────────

        private void HandleLoginSuccess(byte[] body)
        {
            IsLoggedIn = true;
            // Clear local battle flags; server may immediately send Showdown BATTLE_RECONNECT (150/6) or wild/NPC/PVP init if still in battle.
            // Stale IsInBattle=true after relogin caused stuck UI; false negative is fixed by handling BATTLE_RECONNECT + pending ACTION_REQUEST.
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            _rankedPvpMatchOfferPending = false;
            _battleSessionKind = PboBattleSessionKind.None;
            ResetBattlePartySlotHint();
            ClearPostVictoryMovementCooldown();
            ResetSessionEncounterStats();
            // Login_Succ_Mess carries map + tile in NetworkMessage.loginSuccessMessage (field 29).
            // Swit_Map_Mess (31) may arrive much later (e.g. only on warp); seed state here so UI/bots see a map immediately.
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var login = r.Nested(29);
                if (login != null)
                {
                    int posX = login.ReadVarintField(4);
                    int posY = login.ReadVarintField(5);
                    int mapId = login.ReadVarintField(6);
                    if (mapId > 0)
                    {
                        CurrentMapId = mapId;
                        _stepsSinceExtendedSync = 0;
                        ResetMinimalMovementBurstPairing();
                        _forceExtendedNextMovement = false;
                        _bypassExtendedSyncThrottleOnce = false;
                        ResetExtendedSyncSameTileStreakTracking();
                    }
                    if (posX >= 0)
                        CurrentPosX = posX;
                    if (posY >= 0)
                        CurrentPosY = posY;
                    if (mapId > 0)
                        MapSwitched?.Invoke(CurrentMapId, CurrentPosX, CurrentPosY);

                    int money = login.ReadVarintField(8);
                    if (money >= 0)
                    {
                        _money = money;
                        PboMoneyDebugLog.Write("Login", "LoginSuccess field8 money=" + money + " applied");
                    }
                    else
                        PboMoneyDebugLog.Write("Login", "LoginSuccess field8 money=" + money + " not applied (<0)");
            _party.Clear();
            _partyMaxHpHint.Clear();
            _partyTrueMaxHp.Clear();
            _yesNoPendingNpcId = 0;
            _yesNoPendingNpcMapId = 0;
            _pendingLearnMoveByPokeId.Clear();
            _pendingLevelUpTargetByPokeId.Clear();
            _suppressCompact65LearnUntilUtc.Clear();
            CancelProactiveLearnTimer();
            foreach (byte[] blob in login.ReadAllLenDelim(9))
                    {
                        if (TryParseOurPokemonMessage(blob, out var p))
                        {
                            _party.Add(p);
                            NotePartyHpSample(p.DatabaseId, p.CurrentHp);
                        }
                    }
                    SortPartyBySlot();

                    // LoginSuccessMessage.items (field 10) — full bag snapshot (ItemMessage: itemId=1, quantity=2).
                    // Incremental deltas use Item_Rec_Mess (127) / Item_Qua_Chang_Mess (130) only after this.
                    _inventoryByItemId.Clear();
                    foreach (byte[] blob in login.ReadAllLenDelim(10))
                    {
                        if (blob == null || blob.Length == 0) continue;
                        var im = new ProtoReader(blob, 0, blob.Length);
                        long itemId = im.ReadVarint64Field(1);
                        int quantity = im.ReadVarintField(2);
                        if (itemId < 0) continue;
                        if (quantity > 0)
                            _inventoryByItemId[itemId] = quantity;
                    }
                    RebuildInventoryItems();
#if DEBUG
                    Debug.WriteLine("[PBO] LoginSuccess: inventory slot types=" + _inventoryByItemId.Count + " (from login field 10).");
#endif
                }
            }
            catch
            {
                // keep IsLoggedIn; map may still arrive on type 31
            }

            TryReloadBlazeMap();
            RefreshPositionUnits(authoritativePixelsFromSync: false, CurrentPosX, CurrentPosY);

            LoginSuccess?.Invoke();
            RaisePlayerStateUpdated();
            // Some item packets can arrive slightly before Login_Succ_Mess; refresh the UI after login.
            NotifyInventoryUpdated();
            // Trade handshake (115) + chat subscribe (117) — no artificial delay (avoids blocking / timing issues vs server).
            SendPostLoginHandshakeIfNeeded();
            RestartIdleKeepAliveTimer();
        }

        /// <summary>Applies ItemMessage-style quantity as a signed bag delta (same uint32 reinterpret as <c>Item_Rec_Mess</c>).</summary>
        private void ApplyItemMessageDeltaToInventory(long itemId, int delta, string traceCategory)
        {
            if (itemId < 0 || delta == 0) return;

            long prev = 0;
            if (_inventoryByItemId.TryGetValue(itemId, out int prev32))
                prev = prev32;
            long next = prev + delta;
            if (next <= 0)
                _inventoryByItemId.Remove(itemId);
            else if (next > int.MaxValue)
                _inventoryByItemId[itemId] = int.MaxValue;
            else
                _inventoryByItemId[itemId] = (int)next;

            string itemLabel = PboItemCatalog.TryGetName(itemId, out string nm) && !string.IsNullOrWhiteSpace(nm)
                ? (nm + " (" + itemId + ")")
                : ("itemId " + itemId);
            int now = GetInventoryItemQuantity(itemId);
            if (delta > 0)
                EmitClientTrace(traceCategory, "Received " + itemLabel + " +" + delta + " (in bag: " + now + ").");
            else
                EmitClientTrace(traceCategory, "Bag " + itemLabel + " " + delta + " (in bag: " + now + ").");

            RebuildInventoryItems();
            NotifyInventoryUpdated();
        }

        /// <summary>V2 <c>VolatileItemDropMess</c> (wire type 28) — NetworkMessageV2 field 24; wild / battle material drops.</summary>
        private void HandleVolatileItemDropV2(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var drop = r.Nested(24);
                if (drop == null) return;
                long itemId = drop.ReadVarint64Field(1);
                if (itemId < 0) return;
                if (!drop.TryReadUInt64VarintField(2, out ulong qRaw)) return;
                int delta = unchecked((int)(uint)qRaw);
                ApplyItemMessageDeltaToInventory(itemId, delta, "Loot");
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary>V1 <c>DroppedItemReceivedMess</c> (478) — <c>droppedItemReceivedMessage</c> field 427 → ItemMessage.</summary>
        private void HandleDroppedItemReceived(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var dropped = r.Nested(427);
                var inner = dropped?.Nested(1);
                if (inner == null) return;
                long itemId = inner.ReadVarint64Field(1);
                if (itemId < 0) return;
                if (!inner.TryReadUInt64VarintField(2, out ulong qRaw)) return;
                int delta = unchecked((int)(uint)qRaw);
                ApplyItemMessageDeltaToInventory(itemId, delta, "Loot");
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary>
        /// Item_Rec_Mess (127) — appears right after login and also after battle/loot.
        ///
        /// Observed protobuf structure from captures (body after 00 01):
        ///   08 7F            → field 1 = 127 (type id)
        ///   8A 08            → field 17 (len‑delim), length = 0x07
        ///   0A 05            → inner field 1 (len‑delim), length = 5
        ///   08 9E 02         → inner‑inner field 1 = itemId (varint)
        ///   10 03            → inner‑inner field 2 = quantityDelta (varint)
        ///
        /// So layout is: NetworkMessage field 17 → ItemRewardMessage field 1 → { id=1, delta=2 }.
        /// </summary>
        /// <summary>Parses nested <c>ItemUseResponseMessage</c> (proto field 143); live captures also nest it under field 31.</summary>
        private static bool TryParseItemUseResponseInner(byte[] inner, out bool approved, out int itemId, out string failureReason)
        {
            approved = false;
            itemId = 0;
            failureReason = null;
            if (inner == null || inner.Length < 2)
                return false;
            var m = new ProtoReader(inner, 0, inner.Length);
            int ap = m.ReadVarintField(1);
            if (ap < 0 || ap > 1)
                return false;
            approved = ap != 0;
            int id = m.ReadVarintField(2);
            if (id >= 0)
                itemId = id;
            failureReason = m.ReadString(4) ?? string.Empty;
            return true;
        }

        private void HandleItemUseResponse(byte[] body)
        {
            if (body == null || body.Length < 8)
                return;
            try
            {
                int payOff = 2;
                int payLen = body.Length - 2;
                byte[] inner = new ProtoReader(body, payOff, payLen).ReadLenDelim(31);
                if (inner == null || inner.Length == 0)
                    inner = new ProtoReader(body, payOff, payLen).ReadLenDelim(143);
                if (inner == null || inner.Length == 0)
                {
                    foreach (byte[] blob in new ProtoReader(body, payOff, payLen).ReadAllLenDelimPayloads())
                    {
                        if (blob == null || blob.Length < 2)
                            continue;
                        if (TryParseItemUseResponseInner(blob, out _, out _, out _))
                        {
                            inner = blob;
                            break;
                        }
                    }
                }
                if (inner == null || inner.Length == 0)
                    return;
                if (!TryParseItemUseResponseInner(inner, out bool appr, out int id, out string fail))
                    return;
                if (!appr && _awaitingLootBoxTapForItemId > 0 && (id <= 0 || id == _awaitingLootBoxTapForItemId))
                    CancelLootBoxRevealExpectation();
                string failDisp = string.IsNullOrEmpty(fail) ? "—" : fail;
                EmitClientTrace("Bag", "S→C type 141 Item_Use_Res approved=" + appr + " itemId=" + id + " reason=" + failDisp);
                ItemUseResponseReceived?.Invoke(appr, id, fail ?? string.Empty);
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary>S→C <c>LootBoxOpenedRewardMess</c> (503) after bag chest use — must follow with the same two minimal movement packets the real client sends to tap the chest image.</summary>
        private void HandleLootBoxOpenedReward(byte[] body)
        {
            int pending = _awaitingLootBoxTapForItemId;
            if (pending <= 0)
                return;
            EmitClientTrace("Bag", "S→C type 503 LootBoxOpenedRewardMess (bodyLen=" + (body?.Length ?? 0) + ") → auto chest reveal tap + reward dismiss for pending itemId=" + pending);
            // Chest use is accepted when 503 arrives. Some links delay/omit immediate 127/130,
            // so apply a local -1 consume now to keep Inventory tab and loop control in sync.
            ApplyItemMessageDeltaToInventory(pending, -1, "Bag");
            LootBoxOpenedRewardReceived?.Invoke();
            CancelLootBoxRevealExpectation();
            SendLootBoxChestRevealTap();
            ScheduleLootBoxRewardOverlayDismiss450();
        }

        private void HandleItemReceived(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                ProtoReader inner = null;
                byte[] reward = r.ReadLenDelim(17);
                if (reward != null && reward.Length > 0)
                {
                    inner = new ProtoReader(reward, 0, reward.Length).Nested(1);
                    if (inner == null)
                    {
                        // Some servers embed ItemMessage directly in field 17 (no extra LD wrapper).
                        var flat = new ProtoReader(reward, 0, reward.Length);
                        long flatId = flat.ReadVarint64Field(1);
                        if (flatId > 0 && flat.TryReadUInt64VarintField(2, out ulong flatQ))
                        {
                            ApplyItemMessageDeltaToInventory(flatId, unchecked((int)(uint)flatQ), "Loot");
                            return;
                        }
                    }
                }
                if (inner == null)
                {
                    // Alternate wire: ItemRecievedMessage (proto field 129) → ItemMessage.
                    byte[] rec = r.ReadLenDelim(129);
                    if (rec != null && rec.Length > 0)
                    {
                        inner = new ProtoReader(rec, 0, rec.Length).Nested(1);
                        if (inner == null)
                        {
                            var flatR = new ProtoReader(rec, 0, rec.Length);
                            long flatId = flatR.ReadVarint64Field(1);
                            if (flatId > 0 && flatR.TryReadUInt64VarintField(2, out ulong flatQ))
                            {
                                ApplyItemMessageDeltaToInventory(flatId, unchecked((int)(uint)flatQ), "Loot");
                                return;
                            }
                        }
                    }
                }
                if (inner == null) return;

                long itemId = inner.ReadVarint64Field(1);
                if (itemId < 0) return;
                if (!inner.TryReadUInt64VarintField(2, out ulong qRaw)) return;
                int delta = unchecked((int)(uint)qRaw);
                ApplyItemMessageDeltaToInventory(itemId, delta, "Loot");
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary>
        /// Item_Qua_Chang_Mess (130) — sets absolute inventory quantity after sell/consume/etc.
        ///
        /// Captured layout mirrors type 127 shape but in field 20:
        ///   08 82 01          -> field 1 = 130 (type)
        ///   A2 08 07          -> field 20 (len=7)
        ///   0A 05             -> inner field 1 (len=5)
        ///   08 9D 01          -> itemId
        ///   10 00             -> new quantity
        /// </summary>
        private void HandleItemQuantityChanged(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var change = r.Nested(20);
                ProtoReader inner = change?.Nested(1);
                if (inner == null)
                {
                    var ch132 = new ProtoReader(body, 2, body.Length - 2).Nested(132);
                    inner = ch132?.Nested(1);
                }
                if (inner == null) return;

                long itemId = inner.ReadVarint64Field(1);
                int quantity = inner.ReadVarintField(2);
                if (itemId < 0 || quantity < 0) return;

                if (quantity == 0)
                    _inventoryByItemId.Remove(itemId);
                else
                    _inventoryByItemId[itemId] = quantity;

                RebuildInventoryItems();
                NotifyInventoryUpdated();
            }
            catch
            {
                // ignore malformed
            }
        }

        private void SendPostLoginHandshakeIfNeeded()
        {
            try
            {
                lock (_handshakeLock)
                {
                    if (!IsLoggedIn || _postLoginHandshakeSent) return;
                    _postLoginHandshakeSent = true;
                }

                long ms = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                _conn.Send(ProtoBuilder.BuildPostLoginTradeHandshakePacket(ms));
                _conn.Send(ProtoBuilder.BuildChatDirectSubscribePacket());
            }
            catch
            {
                // ignore handshake failures (e.g. disconnect during send)
            }
        }

        private void HandleLoginFailed(byte[] body)
        {
            var r = new ProtoReader(body, 2, body.Length - 2);
            // field 2 of the outer NetworkMessage is the login-fail payload
            var inner = r.Nested(2);
            string reason = inner?.ReadString(1) ?? "Unknown";
            IsLoggedIn = false;
            LoadedBlazeMap = null;
            StopIdleKeepAliveTimer();
            LoginFailed?.Invoke(reason);
        }

        private void HandleRegistrationSuccess(byte[] body)
        {
            _pendingRegisterRequest = null;
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                ProtoReader inner = r.Nested(30);
                string u = inner?.ReadString(1) ?? string.Empty;
                string p = inner?.ReadString(2) ?? string.Empty;
                RegistrationSucceeded?.Invoke(u, p);
            }
            catch
            {
                RegistrationSucceeded?.Invoke(string.Empty, string.Empty);
            }
        }

        private void HandleRegistrationFailed(byte[] body)
        {
            _pendingRegisterRequest = null;
            var r = new ProtoReader(body, 2, body.Length - 2);
            ProtoReader inner = r.Nested(22);
            int id = inner?.ReadVarintField(1) ?? -1;
            RegistrationFailed?.Invoke(id);
        }

        private void HandleSwitchMap(byte[] body)
        {
            // Swit_Map_Mess: outer field 32 = nested map-switch message
            //   inner field 1 = posX, field 2 = posY, field 3 = mapId
            var r = new ProtoReader(body, 2, body.Length - 2);
            var inner = r.Nested(32);
            if (inner == null) return;

            int posX  = inner.ReadVarintField(1);
            int posY  = inner.ReadVarintField(2);
            int mapId = inner.ReadVarintField(3);

            if (mapId > 0)
            {
                CurrentMapId = mapId;
                _stepsSinceExtendedSync = 0;
                ResetMinimalMovementBurstPairing();
                _forceExtendedNextMovement = false;
                _bypassExtendedSyncThrottleOnce = false;
                _extendedStuckTrackTx = int.MinValue;
                _extendedStuckSinceUtc = DateTime.UtcNow;
                ResetExtendedSyncSameTileStreakTracking();
            }
            if (posX >= 0) CurrentPosX  = posX;
            if (posY >= 0) CurrentPosY  = posY;

            // After a map switch the client must acknowledge loading
            SendMapLoadComplete();

            TryReloadBlazeMap();
            RefreshPositionUnits(authoritativePixelsFromSync: false, CurrentPosX, CurrentPosY);

            Debug.WriteLine("[PBO] Swit_Map_Mess (31): mapId=" + CurrentMapId + " world px=(" + CurrentPosX + ", " + CurrentPosY + ") — Map_Load_Comp_Mess (44) sent.");

            MapSwitched?.Invoke(CurrentMapId, CurrentPosX, CurrentPosY);
            PlayerMoved?.Invoke(CurrentPosX, CurrentPosY);
        }

        private void HandleSyncUpdate(byte[] body)
        {
            // Sync_Upd_Mess (type 48): server sends authoritative confirmed position.
            // Outer field 50 is a nested message with field 1 = posX (pixel), field 2 = posY (pixel).
            // Example hex (after 00 01 version bytes): 08 30 92 03 06 08 E0 06 10 E0 02
            //   → field 50 nested, inner: field1=864 (posX), field2=352 (posY)
            var r = new ProtoReader(body, 2, body.Length - 2);
            var inner = r.Nested(50);
            if (inner == null) return;

            int posX = inner.ReadVarintField(1);
            int posY = inner.ReadVarintField(2);

            // Ignore degenerate (0,0). World Y may be 0 at map bottom — must use >= 0, not > 0.
            if (posX <= 0 && posY <= 0) return;

            int nx = CurrentPosX;
            int ny = CurrentPosY;
            if (posX >= 0) nx = posX;
            if (posY >= 0) ny = posY;

            bool changed = nx != CurrentPosX || ny != CurrentPosY;
            CurrentPosX = nx;
            CurrentPosY = ny;

            RefreshPositionUnits(authoritativePixelsFromSync: true, CurrentPosX, CurrentPosY);

            if (changed)
                PlayerMoved?.Invoke(CurrentPosX, CurrentPosY);
        }

        private void HandlePokemonCatchFail(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                byte[] nested = r.ReadLenDelim(57);
                if (nested == null || nested.Length == 0) return;
                var m = new ProtoReader(nested, 0, nested.Length);
                int ballId = m.ReadVarintField(1);
                if (ballId < 0) return;
                WildPokemonCatchFailed?.Invoke(ballId);
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary>
        /// <c>Poke_Cat_Succ_Mess</c> (56): wild catch succeeded. Captures show no <c>Batt_Vic_Mess</c> (12); client sends 450, then server sends 451.
        /// </summary>
        private void HandlePokemonCatchSuccess(byte[] body)
        {
            _ = body;
            if (!IsInBattle)
                return;
            CancelActQueueWildLeadAckTimer();
            PboMoneyDebugLog.Write("Catch56", "Poke_Cat_Succ: no money field here; payout may be S→C 12 or 151. money=" + _money);
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            _rankedPvpMatchOfferPending = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            ResetMinimalMovementBurstPairing();
            AcknowledgeBattleUiClosedToServer();
            SchedulePostVictoryMovementCooldown();
            BattleWon?.Invoke(true);
            RaisePlayerStateUpdated();
        }

        private void ClearWildShinyEncounterFlag()
        {
            _lastWildBattleEnemyIsShiny = false;
            _lastWildBattleEnemyIsAlpha = false;
            _currentWildLevel = 0;
            _lastWildInitWildPokemonMiscStatusOrdinal = -1;
            _lastWildOpponentShowdownFormIndex = -1;
            _lastWildOpponentShowdownSpeciesKey = null;
        }

        private void ResetBattlePartySlotHint()
        {
            _battleOurPartyListIndex = -1;
        }

        private void CancelActQueueWildLeadAckTimer()
        {
            lock (_actQueueWildLeadAckTimerLock)
            {
                _actQueueWildLeadAckTimer?.Dispose();
                _actQueueWildLeadAckTimer = null;
            }
        }

        private void ResetActQueueWildBatMoveAwaiting()
        {
            _actQueueWildBatMoveAwaitingServer = false;
            // Also clear Showdown V2 state — both systems share the same battle session lifecycle.
            _sdBattleActive          = false;
            _sdActionRequestPending  = false;
            _sdActionResponseSentForPendingRequest = false;
            _sdActionResponseSentUtc = DateTime.MinValue;
            _sdBattleId              = 0;
            _sdLocalParticipantIndex = -1;
            _sdFormat                = string.Empty;
            lock (_sdActionResponseRetryLock)
            {
                _sdActionResponseRetryTimer?.Dispose();
                _sdActionResponseRetryTimer = null;
                _sdGen9SecondDupTimer?.Dispose();
                _sdGen9SecondDupTimer = null;
            }
            _sdActionResponseRetryCount = 0;
            _sdLastSentActions = new List<(byte[] SlotRef, int MoveId)>();
            _sdLastSentWasSwitch = false;
            _sdLastSentSwitchActions = new List<(byte[] SlotRef, int SwitchSlot)>();
            _sdPendingGen9FirstSlotMoveIds = null;
            _sdPendingFirstSlotPps = null;
            _sdPendingGen9FirstSlotWireNums = null;
            _sdPendingFirstSlotMoveNames = null;
            _sdDuplicateActionResponseResendCount = 0;
            _sdFirstSdActionResponseRoundUtc = DateTime.MinValue;
        }

        private bool ShouldBlockActQueueWildDuplicateBatMov(string verb)
        {
            if (!_wildBattleFromActQueueRem150 || !_actQueueWildLeadAckSent || !_actQueueWildBatMoveAwaitingServer)
                return false;
            double elapsed = (DateTime.UtcNow - _actQueueWildBatMoveSentUtc).TotalMilliseconds;
            if (elapsed >= ActQueueWildBatMoveAckTimeoutMs)
            {
                ResetActQueueWildBatMoveAwaiting();
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "Act-queue wild: Bat_Mov ack timeout (" + (int)elapsed + " ms) — allowing next " + verb);
                return false;
            }
            if (BattleSendTraceEnabled)
                EmitClientTrace("Battle", "Bat_Mov " + verb + " skipped — act-queue wild: waiting for server round (~" + (int)elapsed + " ms since last Bat_Mov)");
            return true;
        }

        private void NoteActQueueWildBattleMoveCommitted()
        {
            if (!_wildBattleFromActQueueRem150 || !_actQueueWildLeadAckSent)
                return;
            _actQueueWildBatMoveAwaitingServer = true;
            _actQueueWildBatMoveSentUtc = DateTime.UtcNow;
        }

        private void TryReleaseActQueueWildBatMoveAwaiting(int minMsSinceOwnBatMov, string traceTag)
        {
            if (!_actQueueWildBatMoveAwaitingServer)
                return;
            double ms = (DateTime.UtcNow - _actQueueWildBatMoveSentUtc).TotalMilliseconds;
            if (ms < minMsSinceOwnBatMov)
                return;
            ResetActQueueWildBatMoveAwaiting();
            if (BattleSendTraceEnabled)
                EmitClientTrace("Battle", "Act-queue wild: next Bat_Mov allowed (" + traceTag + ", " + (int)ms + " ms since send)");
        }

        /// <summary>
        /// Queue-driven wild battles may omit <c>Wild_Bat_Init_Mess</c> (18); server still expects a <c>Bat_Mov</c> with <see cref="ProtoBuilder.MoveLeadSelection"/> before turns (same role as <c>shouldConfirmBattleActions</c> on type 18). Delay allows a second S→C 150 to refine <see cref="_battleOurPartyListIndex"/>.
        /// </summary>
        private void ScheduleActQueueWildBattleLeadSelectionAck()
        {
            CancelActQueueWildLeadAckTimer();
            lock (_actQueueWildLeadAckTimerLock)
            {
                _actQueueWildLeadAckTimer = new Timer(_ =>
                {
                    try
                    {
                        lock (_actQueueWildLeadAckTimerLock)
                        {
                            _actQueueWildLeadAckTimer?.Dispose();
                            _actQueueWildLeadAckTimer = null;
                        }
                        if (!IsInBattle || !_wildBattleFromActQueueRem150 || !_conn.IsConnected)
                            return;
                        int ackSlot = (_battleOurPartyListIndex >= 0 && _battleOurPartyListIndex < 6)
                            ? _battleOurPartyListIndex
                            : 0;
                        if (BattleSendTraceEnabled)
                            EmitClientTrace("BatOut", "C→S type 6 Bat_Mov LEAD_SELECTION (act-queue wild S→C 150) id=" + ackSlot);
                        _conn.Send(ProtoBuilder.BuildBattleLeadSelectionPacket(ackSlot));
                        _actQueueWildLeadAckSent = true;
                    }
                    catch
                    {
                        // ignore
                    }
                }, null, ActQueueWildLeadAckDelayMs, Timeout.Infinite);
            }
        }

        private void HandleWildBattleInit(byte[] body)
        {
            CancelActQueueWildLeadAckTimer();
            _actQueueWildLastExpPartyListIndex = -1;
            _rankedPvpMatchOfferPending = false;
            _battleSessionKind = PboBattleSessionKind.Wild;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = true;
            ResetBattlePartySlotHint();
            _lastWildBattleEnemyIsShiny = false;
            _lastWildBattleEnemyIsAlpha = false;
            _currentWildDexId = 0;
            _currentWildLevel = 0;
            _lastWildInitWildPokemonMiscStatusOrdinal = -1;
            _lastWildOpponentShowdownFormIndex = -1;
            _lastWildOpponentShowdownSpeciesKey = null;
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(19);
                if (inner != null)
                {
                    // WildBattleInitMessage.pokedexNum is field 1 in NetworkProtocol.proto.
                    // Keep field 2 fallback for tolerance if a server build differs.
                    int dexId = inner.ReadVarintField(1);
                    if (dexId <= 0)
                        dexId = inner.ReadVarintField(2);
                    if (dexId > 0)
                        _currentWildDexId = dexId;
                    int level = inner.ReadVarintField(2);
                    if (level > 0)
                        _currentWildLevel = level;
                    int ourIdx = inner.ReadVarintField(5);
                    if (ourIdx >= 0 && ourIdx < 6)
                        _battleOurPartyListIndex = ourIdx;
                    int shiny = inner.ReadVarintField(9);
                    _lastWildBattleEnemyIsShiny = shiny == 1;
                    // optional bool shouldConfirmBattleActions = 13 — newer builds: server may block turns until client acks (real UI tap).
                    int mustConfirm = inner.ReadVarintField(13);
                    int alpha = inner.ReadVarintField(14);
                    _lastWildBattleEnemyIsAlpha = alpha == 1;
                    _lastWildInitWildPokemonMiscStatusOrdinal = inner.ReadVarintField(18);
                    // WildBattleInitMessage.hpSyncMessage — current HP per party id at battle start (no max HP for wild in this message).
                    foreach (byte[] blob in inner.ReadAllLenDelim(10))
                    {
                        var m = new ProtoReader(blob, 0, blob.Length);
                        int hp = m.ReadVarintField(1);
                        long id = m.ReadVarint64Field(2);
                        if (id > 0 && hp >= 0)
                            ApplyPartyHp(id, hp);
                    }

                    if (mustConfirm == 1)
                    {
                        int ackSlot = (_battleOurPartyListIndex >= 0 && _battleOurPartyListIndex < 6)
                            ? _battleOurPartyListIndex
                            : 0;
                        if (BattleSendTraceEnabled)
                            EmitClientTrace("BatOut", "C→S type 6 Bat_Mov LEAD_SELECTION (wild shouldConfirmBattleActions) id=" + ackSlot);
                        _conn.Send(ProtoBuilder.BuildBattleLeadSelectionPacket(ackSlot));
                    }
                }
            }
            catch
            {
                // ignore malformed
            }
            RecordSessionWildEncounter();
            BattleStarted?.Invoke(true);
            RaisePlayerStateUpdated();
        }

        private void RecordSessionWildEncounter()
        {
            int dex = _currentWildDexId;
            if (dex > 0)
            {
                if (_sessionWildEncountersByDex.TryGetValue(dex, out int n))
                    _sessionWildEncountersByDex[dex] = n + 1;
                else
                    _sessionWildEncountersByDex[dex] = 1;
            }
            if (_lastWildBattleEnemyIsShiny)
                SessionWildShinyEncounterCount++;
            if (_lastWildBattleEnemyIsAlpha)
                SessionWildAlphaEncounterCount++;
            if (IsWildShowdownAlternateForm(_lastWildOpponentShowdownSpeciesKey, _lastWildOpponentShowdownFormIndex))
                SessionWildSpecialFormEncounterCount++;
        }

        private void ResetSessionEncounterStats()
        {
            _sessionWildEncountersByDex.Clear();
            SessionWildShinyEncounterCount = 0;
            SessionWildAlphaEncounterCount = 0;
            SessionWildSpecialFormEncounterCount = 0;
        }

        private void HandleNpcBattleInit(byte[] body)
        {
            CancelActQueueWildLeadAckTimer();
            _actQueueWildLastExpPartyListIndex = -1;
            _rankedPvpMatchOfferPending = false;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            _battleSessionKind = PboBattleSessionKind.NpcTrainer;
            IsInBattle = true;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(43);
                if (inner != null)
                {
                    int totalHp = inner.ReadVarintField(4);
                    int maxHp = inner.ReadVarintField(5);
                    int ourIdx = inner.ReadVarintField(8);
                    if (ourIdx >= 0 && ourIdx < 6)
                        _battleOurPartyListIndex = ourIdx;
                    SortPartyBySlot();
                    if (ourIdx >= 0 && ourIdx < _party.Count && maxHp > 0)
                    {
                        long dbId = _party[ourIdx].DatabaseId;
                        NotePartyTrueMaxHp(dbId, maxHp);
                        if (totalHp >= 0)
                            NotePartyHpSample(dbId, totalHp);
                    }
                    foreach (byte[] blob in inner.ReadAllLenDelim(15))
                    {
                        var m = new ProtoReader(blob, 0, blob.Length);
                        int hp = m.ReadVarintField(1);
                        long id = m.ReadVarint64Field(2);
                        if (id > 0 && hp >= 0)
                            ApplyPartyHp(id, hp);
                    }
                }
            }
            catch
            {
                // ignore malformed
            }
            BattleStarted?.Invoke(false);
            RaisePlayerStateUpdated();
        }

        private void HandlePvpBattleInit(byte[] body)
        {
            CancelActQueueWildLeadAckTimer();
            _actQueueWildLastExpPartyListIndex = -1;
            _rankedPvpMatchOfferPending = false;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            _battleSessionKind = PboBattleSessionKind.Pvp;
            IsInBattle = true;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(8);
                if (inner != null)
                {
                    int totalHp = inner.ReadVarintField(4);
                    int maxHp = inner.ReadVarintField(5);
                    int ourIdx = inner.ReadVarintField(8);
                    if (ourIdx >= 0 && ourIdx < 6)
                        _battleOurPartyListIndex = ourIdx;
                    SortPartyBySlot();
                    if (ourIdx >= 0 && ourIdx < _party.Count && maxHp > 0)
                    {
                        long dbId = _party[ourIdx].DatabaseId;
                        NotePartyTrueMaxHp(dbId, maxHp);
                        if (totalHp >= 0)
                            NotePartyHpSample(dbId, totalHp);
                    }
                    foreach (byte[] blob in inner.ReadAllLenDelim(15))
                    {
                        var m = new ProtoReader(blob, 0, blob.Length);
                        int hp = m.ReadVarintField(1);
                        long id = m.ReadVarint64Field(2);
                        if (id > 0 && hp >= 0)
                            ApplyPartyHp(id, hp);
                    }
                }
            }
            catch
            {
                // ignore malformed
            }
            BattleStarted?.Invoke(false);
            RaisePlayerStateUpdated();
        }

        /// <summary><c>PvpInitWithLeadPickingMess</c> (738): nested <c>pvpInitWithLeadPickingMessage</c> field <b>617</b> — lead-pick phase; HP blobs field <b>8</b>.</summary>
        private void HandlePvpInitWithLeadPicking(byte[] body)
        {
            _rankedPvpMatchOfferPending = false;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            _battleSessionKind = PboBattleSessionKind.Pvp;
            IsInBattle = true;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(617);
                if (inner != null)
                {
                    foreach (byte[] blob in inner.ReadAllLenDelim(8))
                    {
                        var m = new ProtoReader(blob, 0, blob.Length);
                        int hp = m.ReadVarintField(1);
                        long id = m.ReadVarint64Field(2);
                        if (id > 0 && hp >= 0)
                            ApplyPartyHp(id, hp);
                    }
                    SortPartyBySlot();
                }
            }
            catch
            {
                // ignore malformed
            }
            BattleStarted?.Invoke(false);
            RaisePlayerStateUpdated();
        }

        /// <summary><c>PvpInitAfterLeadSelectionMess</c> (739): nested <c>pvpInitAfterLeadSelectionMessage</c> field <b>618</b> — fields 3/4/5 = current HP, max HP, <c>ourPokeIndex</c> (not the same layout as legacy type 7).</summary>
        private void HandlePvpInitAfterLeadSelection(byte[] body)
        {
            _rankedPvpMatchOfferPending = false;
            bool notifyBattleStarted = !IsInBattle;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            _battleSessionKind = PboBattleSessionKind.Pvp;
            IsInBattle = true;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(618);
                if (inner != null)
                {
                    int totalHp = inner.ReadVarintField(3);
                    int maxHp = inner.ReadVarintField(4);
                    int ourIdx = inner.ReadVarintField(5);
                    if (ourIdx >= 0 && ourIdx < 6)
                        _battleOurPartyListIndex = ourIdx;
                    SortPartyBySlot();
                    if (ourIdx >= 0 && ourIdx < _party.Count && maxHp > 0)
                    {
                        long dbId = _party[ourIdx].DatabaseId;
                        NotePartyTrueMaxHp(dbId, maxHp);
                        if (totalHp >= 0)
                            NotePartyHpSample(dbId, totalHp);
                    }
                }
            }
            catch
            {
                // ignore malformed
            }
            if (notifyBattleStarted)
                BattleStarted?.Invoke(false);
            RaisePlayerStateUpdated();
        }

        /// <summary><c>Shared_Battle_Mess</c> (271): nested <c>sharedBattleMessage</c> field <b>253</b> — server/user-visible battle banner text.</summary>
        private void HandleSharedBattleMessage(byte[] body)
        {
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(253);
                if (inner != null)
                {
                    string msg = inner.ReadString(1);
                    if (!string.IsNullOrEmpty(msg))
                        EmitClientTrace("Battle", "Shared battle message: " + msg);
                }
                if (IsInBattle && _wildBattleFromActQueueRem150)
                    TryReleaseActQueueWildBatMoveAwaiting(ActQueueWildBatMoveReleaseDebounceMs, "S→C 271");
            }
            catch
            {
                // ignore
            }
        }

        /// <summary>
        /// Real client dismisses UI and tells the server; without this, <c>IsInBattle</c> may clear locally from type 12
        /// but other players still see you battling until the server gets <c>450</c> (wild / PvP dialog) or <c>452</c> (NPC).
        /// </summary>
        private void AcknowledgeBattleUiClosedToServer()
        {
            try
            {
                switch (_battleSessionKind)
                {
                    case PboBattleSessionKind.Wild:
                    case PboBattleSessionKind.Pvp:
                        SendBattleDialogClosed();
                        RescheduleProactiveLearnSoonAfterBattleDialogClose();
                        break;
                    case PboBattleSessionKind.NpcTrainer:
                        SendNpcBattleOverAck();
                        break;
                }
            }
            catch
            {
                // keep local state even if send fails
            }
            finally
            {
                _battleSessionKind = PboBattleSessionKind.None;
            }
        }

        /// <summary>
        /// <c>Batt_Vic_Mess</c> (12): nested <c>battleVictoryMessage</c> field <b>13</b> — money (prize), exp, map pos.
        /// This is the server win confirmation; <c>IsInBattle</c> is cleared here so “Handle battle” disables immediately.
        /// We then send <c>450</c> (wild or PvP) or <c>452</c> (NPC) so the server updates everyone’s “not battling” view.
        /// Sequence in captures: often 560 HP sync → 12 victory → client 450 → 75 → 451 not battling.
        /// </summary>
        private void HandleBattleVictory(byte[] body)
        {
            CancelActQueueWildLeadAckTimer();
            int moneyBefore = _money;
            bool inBattleBefore = IsInBattle;
            int wireVer = GetWireVersion(body);
            LastBattleMoneyReward = 0;
            int prizeRead = 0;
            bool hadNested13 = false;
            string parseNote = "ok";
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(13);
                hadNested13 = inner != null;
                if (inner != null)
                {
                    prizeRead = inner.ReadVarintField(1);
                    if (prizeRead > 0)
                    {
                        LastBattleMoneyReward = prizeRead;
                        _money += prizeRead;
                    }
                }
            }
            catch (Exception ex)
            {
                parseNote = ex.GetType().Name;
            }

            PboMoneyDebugLog.Write("BattVic12",
                "wireV=" + wireVer
                + " moneyBefore=" + moneyBefore
                + " IsInBattleBefore=" + inBattleBefore
                + " nested13=" + hadNested13
                + " prizeField1=" + prizeRead
                + " moneyAfter=" + _money
                + " LastBattleMoneyReward=" + LastBattleMoneyReward
                + " parse=" + parseNote
                + " hex=" + PboMoneyDebugLog.HexPreview(body, 2, 96));

            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting(); // also clears _sdBattleActive/_sdActionRequestPending
            if (!IsInBattle)
            {
                // Already ended (e.g. Exp_Gain path for act-queue wild); merge prize only, no second 450/BattleWon.
                RaisePlayerStateUpdated();
                return;
            }

            bool wasWild = _battleSessionKind == PboBattleSessionKind.Wild;
            IsInBattle = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            ResetMinimalMovementBurstPairing();

            AcknowledgeBattleUiClosedToServer();

            SchedulePostVictoryMovementCooldown();

            BattleWon?.Invoke(wasWild);
            RaisePlayerStateUpdated();
        }

        /// <summary><c>Batt_Loss_Mess</c> (13): nested <c>battleLossMessage</c> field <b>14</b> — optional <c>moneyLoss</c>.</summary>
        private void HandleBattleLoss(byte[] body)
        {
            CancelActQueueWildLeadAckTimer();
            int moneyBefore = _money;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            ResetMinimalMovementBurstPairing();
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(14);
                if (inner != null)
                {
                    int lost = inner.ReadVarintField(1);
                    if (lost > 0)
                        _money = Math.Max(0, _money - lost);
                    PboMoneyDebugLog.Write("BattLoss13", "nested14=yes moneyLoss=" + lost + " before=" + moneyBefore + " after=" + _money);
                }
                else
                    PboMoneyDebugLog.Write("BattLoss13", "nested14=no before=" + moneyBefore + " after=" + _money);
            }
            catch (Exception ex)
            {
                PboMoneyDebugLog.Write("BattLoss13", "exception " + ex.GetType().Name + " before=" + moneyBefore);
            }

            AcknowledgeBattleUiClosedToServer();

            BattleLost?.Invoke();
            RaisePlayerStateUpdated();
        }

        private void HandleBattleTie(byte[] body)
        {
            CancelActQueueWildLeadAckTimer();
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            ResetMinimalMovementBurstPairing();
            AcknowledgeBattleUiClosedToServer();
            BattleTied?.Invoke();
            RaisePlayerStateUpdated();
        }

        /// <summary>S→C <c>Ranked_Pvp_Request</c> (314): ladder shows accept/decline before <c>PvpInitWithLeadPickingMess</c> (738).</summary>
        private void HandleRankedPvpMatchOffer(byte[] body)
        {
            _ = body;
            _rankedPvpMatchOfferPending = true;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            _battleSessionKind = PboBattleSessionKind.Pvp;
            bool wasInBattle = IsInBattle;
            IsInBattle = true;
            if (!wasInBattle)
                BattleStarted?.Invoke(false);
            RaisePlayerStateUpdated();
            try
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "S→C 314 Ranked_Pvp_Request — IsInBattle=true (match offer UI)");
            }
            catch
            {
                // ignore
            }
        }

        /// <summary>Clears ranked offer state from S→C matchmaking failure / rules messages (315, 317, 318, 343, 348).</summary>
        private void ClearRankedPvpMatchOfferAsDeclinedOrFailed()
        {
            if (!_rankedPvpMatchOfferPending)
                return;
            CancelActQueueWildLeadAckTimer();
            _rankedPvpMatchOfferPending = false;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            _battleSessionKind = PboBattleSessionKind.None;
            ResetBattlePartySlotHint();
            RaisePlayerStateUpdated();
        }

        // ── Showdown Battle V2 (S→C type 150, wire header 00 02) ──────────────

        /// <summary>
        /// Routes V2 type 150 <c>ShowdownBattleMessage</c> sub-types (see jar <c>ShowdownBattleMessage.Type</c>):
        ///   1 = INIT             — open battle, store battleId / localParticipantIndex, fire <see cref="BattleStarted"/>.
        ///   2 = ACTION_REQUEST   — server wants moves; fire <see cref="ShowdownActionRequested"/> so UI can respond.
        ///   4 = EVENT_STREAM     — round resolved; clear pending flag.
        ///   5 = BATTLE_END       — battle over; clear state, send 450, fire <see cref="BattleWon"/>.
        ///   6 = BATTLE_RECONNECT — resume after relogin (<c>battleReconnectMessage</c> field 7); apply <c>initData</c> + optional <c>pendingAction</c>.
        ///
        /// Outer NetworkMessage field 130 (<c>showdownBattleMessage</c>) is parsed here.
        /// All captures have wire version 2 (<c>00 02</c> prefix) for type 150 in the new co-op wild system.
        /// </summary>
        private void HandleShowdownBattleV2(byte[] body)
        {
            if (body == null || body.Length < 4)
                return;
            try
            {
                var outerReader = new ProtoReader(body, 2, body.Length - 2);
                // Some captures carry prize money on the outer NetworkMessage envelope (varint field 4).
                // Do not stash uncapped values — field 4 can mirror battleId-sized ints on other 150 subtypes.
                int prizeOuter = outerReader.ReadVarintField(4);
                if (prizeOuter > 0 && IsPlausibleShowdownPrizeMoney(prizeOuter, battleIdForComparison: 0))
                    _sdPendingPrizeMoney = prizeOuter;
                byte[] sdMsgBytes = outerReader.ReadLenDelim(ProtoBuilder.FieldShowdownBattleMessage);
                if (sdMsgBytes == null || sdMsgBytes.Length == 0)
                    return;

                var sdReader = new ProtoReader(sdMsgBytes, 0, sdMsgBytes.Length);
                int sdType = sdReader.ReadVarintField(1);  // ShowdownBattleMessage.type

                switch (sdType)
                {
                    case 1: // INIT
                        HandleSdInit(sdMsgBytes);
                        break;
                    case 2: // ACTION_REQUEST
                        HandleSdActionRequest(sdMsgBytes);
                        break;
                    case 4: // EVENT_STREAM — round resolved; clear pending so next ACTION_REQUEST is accepted
                        double sdEvtMsSinceSend = _sdActionResponseSentUtc == DateTime.MinValue
                            ? -1
                            : (DateTime.UtcNow - _sdActionResponseSentUtc).TotalMilliseconds;
                        bool sdEvtHadPending = _sdActionRequestPending;
                        int sdEvtMapId = CurrentMapId;
                        _sdActionRequestPending = false;
                        _sdActionResponseSentForPendingRequest = false;
                        _sdActionResponseSentUtc = DateTime.MinValue;
                        _sdLastActionRequestSignature = null;
                        _sdLastActionRequestId = 0; // new round must not match previous turn's reqId duplicate guard
                        lock (_sdActionResponseRetryLock)
                        {
                            _sdActionResponseRetryTimer?.Dispose();
                            _sdActionResponseRetryTimer = null;
                            _sdGen9SecondDupTimer?.Dispose();
                            _sdGen9SecondDupTimer = null;
                        }
                        _sdActionResponseRetryCount = 0;
                        _sdLastSentActions = new List<(byte[] SlotRef, int MoveId)>();
                        _sdPendingGen9FirstSlotMoveIds = null;
                        _sdPendingFirstSlotPps = null;
                        _sdPendingGen9FirstSlotWireNums = null;
                        _sdPendingFirstSlotMoveNames = null;
                        _sdDuplicateActionResponseResendCount = 0;
                        _sdFirstSdActionResponseRoundUtc = DateTime.MinValue;
                        if (BattleSendTraceEnabled)
                        {
                            string msTxt = sdEvtMsSinceSend < 0 ? "n/a" : sdEvtMsSinceSend.ToString("F0");
                            EmitClientTrace("Battle", "[SD-EVT] EVENT_STREAM mapId=" + sdEvtMapId + " hadPending=" + sdEvtHadPending
                                + " msSinceLastActionSend=" + msTxt + " battleId=" + _sdBattleId);
                        }
                        break;
                    case 5: // BATTLE_END
                        HandleSdBattleEnd(sdMsgBytes);
                        break;
                    case 6: // BATTLE_RECONNECT — server resumes Showdown session (e.g. after disconnect/relogin)
                        HandleSdBattleReconnect(sdMsgBytes);
                        break;
                    default:
                        if (BattleSendTraceEnabled)
                            EmitClientTrace("Battle", "S→C 150 V2 SD unknown subtype=" + sdType + " (ignored)");
                        break;
                }
            }
            catch (Exception ex)
            {
                try { EmitClientTrace("Battle", "HandleShowdownBattleV2 exception: " + ex.GetType().Name + " " + ex.Message); } catch { }
            }
        }

        /// <summary>
        /// Parse V2 <c>InitMessage</c> (<c>NetworkProtocolV2</c>): repeated <c>SdBattleParticipant</c> field 9,
        /// nested <c>activePokemon</c> field 7 → <c>SdSwitchAppearance</c> pokedex field 6, level 3, shiny 5, alpha 15.
        /// Picks the participant on the other side from <paramref name="localParticipantIndex"/> (or first with a valid active slot if index unknown).
        /// </summary>
        private static bool TryParseShowdownInitOpponentWild(
            byte[] initBytes, int localParticipantIndex,
            out int pokedexNum, out int level, out bool shiny, out bool alpha,
            out int formIndex, out string speciesKey)
        {
            pokedexNum = 0;
            level = 0;
            shiny = false;
            alpha = false;
            formIndex = -1;
            speciesKey = null;
            if (initBytes == null || initBytes.Length == 0) return false;
            if (localParticipantIndex < 0)
                return false; // without local index we cannot distinguish opponent from your active Pokémon in the participant list

            var root = new ProtoReader(initBytes, 0, initBytes.Length);
            List<byte[]> parts = root.ReadAllLenDelim(9);
            if (parts == null || parts.Count == 0) return false;

            int localSide = -1;
            foreach (byte[] pb in parts)
            {
                if (pb == null || pb.Length == 0) continue;
                var pr = new ProtoReader(pb, 0, pb.Length);
                int pi = pr.ReadVarintField(1);
                if (pi == localParticipantIndex)
                {
                    localSide = pr.ReadVarintField(2);
                    break;
                }
            }

            foreach (byte[] pb in parts)
            {
                if (pb == null || pb.Length == 0) continue;
                var pr = new ProtoReader(pb, 0, pb.Length);
                int pIdx = pr.ReadVarintField(1);
                int side = pr.ReadVarintField(2);
                bool takeOpponent = localSide >= 0 ? side != localSide : pIdx != localParticipantIndex;
                if (!takeOpponent) continue;

                byte[] ap = pr.ReadLenDelim(7);
                if (ap == null || ap.Length == 0) continue;
                var ar = new ProtoReader(ap, 0, ap.Length);
                int dex = ar.ReadVarintField(6);
                int lv = ar.ReadVarintField(3);
                if (dex > 0) pokedexNum = dex;
                if (lv > 0) level = lv;
                shiny = ar.ReadVarintField(5) == 1;
                alpha = ar.ReadVarintField(15) == 1;
                string sk = ar.ReadString(2);
                if (!string.IsNullOrEmpty(sk))
                    speciesKey = sk;
                int fi = ar.ReadVarintField(7);
                if (fi >= 0)
                    formIndex = fi;
                else if (!string.IsNullOrEmpty(speciesKey) && TryExtractEventFormSuffixFromSpeciesKey(speciesKey, out int suffix) && suffix > 0)
                    formIndex = suffix; // fallback for wild SD packets that omit formIndex but include species keys like "...e5"
                if (pokedexNum > 0 || level > 0 || shiny || alpha || formIndex >= 0 || !string.IsNullOrEmpty(speciesKey)) return true;
            }

            return false;
        }

        /// <summary>Applies <c>InitMessage</c> bytes from INIT (field 2) or <c>BattleReconnectMessage.initData</c> (field 2).</summary>
        private void ApplySdInitFromInitMessage(byte[] initBytes)
        {
            if (initBytes == null || initBytes.Length == 0)
                return;

            var initReader = new ProtoReader(initBytes, 0, initBytes.Length);
            long battleId   = initReader.ReadVarint64Field(1);
            string format   = initReader.ReadString(2) ?? "?";
            int isWildFlag  = new ProtoReader(initBytes, 0, initBytes.Length).ReadVarintField(4);
            int localParticipantIdx = initReader.ReadVarintField(10);

            _sdBattleId              = battleId;
            _sdLocalParticipantIndex = localParticipantIdx;
            _sdFormat                = format ?? string.Empty;
            _sdBattleActive          = true;
            _sdActionRequestPending  = false;

            // Act_Que_Rem_Mess (large S→C 150) can set IsInBattle before SD INIT; ACTION_REQUEST can also arm battle first.
            // In those cases we must still parse INIT for shiny/alpha/dex or catch logic sees stale false.
            bool wasAlreadyInBattle = IsInBattle;
            if (!wasAlreadyInBattle)
            {
                _rankedPvpMatchOfferPending = false;
                _battleSessionKind = PboBattleSessionKind.Wild;
                ResetBattlePartySlotHint();
                _currentWildDexId = 0;
                ClearWildShinyEncounterFlag();
                if (isWildFlag == 1 && TryParseShowdownInitOpponentWild(initBytes, localParticipantIdx, out int wDex, out int wLv, out bool wShiny, out bool wAlpha, out int wForm, out string wSpecies))
                {
                    if (wDex > 0) _currentWildDexId = wDex;
                    if (wLv > 0) _currentWildLevel = wLv;
                    _lastWildBattleEnemyIsShiny = wShiny;
                    _lastWildBattleEnemyIsAlpha = wAlpha;
                    _lastWildOpponentShowdownFormIndex = wForm;
                    _lastWildOpponentShowdownSpeciesKey = wSpecies;
                }
                RecordSessionWildEncounter();
                IsInBattle = true;
                BattleStarted?.Invoke(true);
            }
            else if (isWildFlag == 1)
            {
                ClearWildShinyEncounterFlag();
                if (TryParseShowdownInitOpponentWild(initBytes, localParticipantIdx, out int wDex2, out int wLv2, out bool wShiny2, out bool wAlpha2, out int wForm2, out string wSpecies2))
                {
                    if (wDex2 > 0) _currentWildDexId = wDex2;
                    if (wLv2 > 0) _currentWildLevel = wLv2;
                    _lastWildBattleEnemyIsShiny = wShiny2;
                    _lastWildBattleEnemyIsAlpha = wAlpha2;
                    _lastWildOpponentShowdownFormIndex = wForm2;
                    _lastWildOpponentShowdownSpeciesKey = wSpecies2;
                }
                RecordSessionWildEncounter();
            }
            SyncPartyHpFromShowdownInitLocalParty(initBytes);
            RaisePlayerStateUpdated();
        }

        /// <summary>
        /// <c>InitMessage.localParty</c> (field 11, repeated <c>SdBattlePokemonPrivate</c>): <c>databaseId</c> field 22, <c>currentHp</c> 9, <c>maxHp</c> 10 per <c>NetworkProtocolV2</c> jar.
        /// Showdown wild often skips type 18 <c>WildBattleInitMessage</c> HP blobs — without this, <see cref="_party"/> stays at pre-battle HP and faint/switch/heal logic disagrees with the server.
        /// </summary>
        private void SyncPartyHpFromShowdownInitLocalParty(byte[] initBytes)
        {
            if (initBytes == null || initBytes.Length == 0 || _party.Count == 0)
                return;
            int n = 0;
            try
            {
                var root = new ProtoReader(initBytes, 0, initBytes.Length);
                foreach (byte[] blob in root.ReadAllLenDelim(11))
                {
                    if (blob == null || blob.Length == 0) continue;
                    var pr = new ProtoReader(blob, 0, blob.Length);
                    long dbId = pr.ReadVarint64Field(22);
                    int curHp = pr.ReadVarintField(9);
                    int maxHp = pr.ReadVarintField(10);
                    if (dbId <= 0 || curHp < 0)
                        continue;
                    ApplyPartyHp(dbId, curHp);
                    if (maxHp > 0)
                        NotePartyTrueMaxHp(dbId, maxHp);
                    n++;
                }
            }
            catch
            {
                // ignore malformed localParty
            }
            if (n > 0 && BattleSendTraceEnabled)
                EmitClientTrace("Battle", "[SD-INIT] party HP from localParty n=" + n);
        }

        /// <summary>
        /// <c>ShowdownBattleMessage.battleEndMessage</c> field 6 → <c>BattleEndMessage.partySync</c> repeated field 6 (<c>SdPartyHpSync</c>: <c>databaseId</c> 5, <c>currentHp</c> 2, <c>maxHp</c> 3).
        /// </summary>
        private void TrySyncPartyHpFromSdBattleEndMessage(byte[] showdownInnerBytes)
        {
            if (showdownInnerBytes == null || showdownInnerBytes.Length == 0 || _party.Count == 0)
                return;
            int n = 0;
            try
            {
                byte[] endMsg = new ProtoReader(showdownInnerBytes, 0, showdownInnerBytes.Length).ReadLenDelim(6);
                if (endMsg == null || endMsg.Length == 0)
                    return;
                var er = new ProtoReader(endMsg, 0, endMsg.Length);
                foreach (byte[] syn in er.ReadAllLenDelim(6))
                {
                    if (ApplySdPartyHpSyncFromBlob(syn))
                        n++;
                }
            }
            catch
            {
                // ignore
            }
            if (n > 0 && BattleSendTraceEnabled)
                EmitClientTrace("Battle", "[SD-END] partySync HP entries=" + n);
        }

        /// <returns>True if a party row was updated.</returns>
        private bool ApplySdPartyHpSyncFromBlob(byte[] blob)
        {
            if (blob == null || blob.Length == 0)
                return false;
            try
            {
                var m = new ProtoReader(blob, 0, blob.Length);
                long dbId = m.ReadVarint64Field(5);
                int hp = m.ReadVarintField(2);
                int maxHp = m.ReadVarintField(3);
                if (dbId <= 0 || hp < 0)
                    return false;
                ApplyPartyHp(dbId, hp);
                if (maxHp > 0)
                    NotePartyTrueMaxHp(dbId, maxHp);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void HandleSdInit(byte[] sdMsgBytes)
        {
            // ShowdownBattleMessage.initMessage = field 2
            var sdReader = new ProtoReader(sdMsgBytes, 0, sdMsgBytes.Length);
            byte[] initBytes = sdReader.ReadLenDelim(2);
            if (initBytes == null || initBytes.Length == 0)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "S→C 150 V2 SD INIT: missing initMessage field 2 — ignored");
                return;
            }

            ApplySdInitFromInitMessage(initBytes);

            var tr = new ProtoReader(initBytes, 0, initBytes.Length);
            long battleId = tr.ReadVarint64Field(1);
            string format = tr.ReadString(2) ?? "?";
            int localParticipantIdx = tr.ReadVarintField(10);
            if (BattleSendTraceEnabled)
                EmitClientTrace("Battle",
                    "S→C 150 V2 SD INIT battleId=" + battleId
                    + " format=" + format
                    + " localParticipantIdx=" + localParticipantIdx);
        }

        /// <summary>
        /// <c>ShowdownBattleMessage.Type.BATTLE_RECONNECT</c> (6): <c>battleReconnectMessage</c> field 7 — sent when the client
        /// reconnects while a Showdown battle is still open. Without this, <see cref="HandleLoginSuccess"/> clears battle state
        /// and the bot treats the session as overworld (movement / grind runs while the server still has an active battle).
        /// </summary>
        private void HandleSdBattleReconnect(byte[] sdMsgBytes)
        {
            if (sdMsgBytes == null || sdMsgBytes.Length == 0)
                return;

            byte[] recon = new ProtoReader(sdMsgBytes, 0, sdMsgBytes.Length).ReadLenDelim(7);
            if (recon == null || recon.Length == 0)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "S→C 150 V2 SD BATTLE_RECONNECT: missing battleReconnectMessage field 7 — ignored");
                return;
            }

            var rr = new ProtoReader(recon, 0, recon.Length);
            long reconnectBattleId = rr.ReadVarint64Field(1);
            byte[] initData = rr.ReadLenDelim(2);
            byte[] pendingAction = rr.ReadLenDelim(8);

            bool hadInit = initData != null && initData.Length > 0;
            if (hadInit)
                ApplySdInitFromInitMessage(initData);
            else if (reconnectBattleId > 0)
            {
                _sdBattleId = reconnectBattleId;
                _sdBattleActive = true;
                _sdActionRequestPending = false;
                if (!IsInBattle)
                {
                    _rankedPvpMatchOfferPending = false;
                    _battleSessionKind = PboBattleSessionKind.Wild;
                    ResetBattlePartySlotHint();
                    _currentWildDexId = 0;
                    ClearWildShinyEncounterFlag();
                    IsInBattle = true;
                    BattleStarted?.Invoke(true);
                    RaisePlayerStateUpdated();
                }
            }

            if (pendingAction != null && pendingAction.Length > 0)
            {
                byte[] wrapped = ProtoBuilder.BuildShowdownBattleInnerActionRequestEnvelope(pendingAction);
                HandleSdActionRequest(wrapped);
            }

            if (BattleSendTraceEnabled)
                EmitClientTrace("Battle", "S→C 150 V2 SD BATTLE_RECONNECT battleId(top)=" + reconnectBattleId
                    + " hadInit=" + hadInit + " hadPendingAction=" + (pendingAction != null && pendingAction.Length > 0)
                    + " mapId=" + CurrentMapId);
        }

        /// <summary>Compact hex prefix + length for ACTION_REQUEST payload correlation with packet captures.</summary>
        private static string FormatSdActionRequestPayloadHint(byte[] reqBytes)
        {
            if (reqBytes == null || reqBytes.Length == 0)
                return "empty";
            int n = reqBytes.Length < 8 ? reqBytes.Length : 8;
            var sb = new System.Text.StringBuilder(n * 2 + 24);
            for (int i = 0; i < n; i++)
                sb.Append(reqBytes[i].ToString("X2"));
            sb.Append("…len=").Append(reqBytes.Length);
            return sb.ToString();
        }

        private void HandleSdActionRequest(byte[] sdMsgBytes)
        {
            // ShowdownBattleMessage.actionRequestMessage = field 3
            var sdReader = new ProtoReader(sdMsgBytes, 0, sdMsgBytes.Length);
            byte[] reqBytes = sdReader.ReadLenDelim(3);
            if (reqBytes == null || reqBytes.Length == 0)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "S→C 150 V2 SD ACTION_REQUEST: missing actionRequestMessage — ignored");
                return;
            }

            var reqReader = new ProtoReader(reqBytes, 0, reqBytes.Length);
            long battleId = reqReader.ReadVarint64Field(1);
            // participantIndex (field 2), actionRequestId (field 4) — informational only
            int actionRequestId = reqReader.ReadVarintField(4);
            string reqSig = Convert.ToBase64String(reqBytes);

            if (BattleSendTraceEnabled)
            {
                bool pendingSameBattle = _sdActionRequestPending && battleId > 0 && _sdLastActionRequestBattleId == battleId;
                EmitClientTrace("Battle", "[SD-ARQ] recv payloadHint=" + FormatSdActionRequestPayloadHint(reqBytes)
                    + " battleId=" + battleId + " reqId=" + actionRequestId + " pendingSameBattle=" + pendingSameBattle
                    + " sdFormat=" + _sdFormat + " mapId=" + CurrentMapId);
            }

            // Core guard: once we have a pending request for this battle, do not answer another request
            // until EVENT_STREAM clears the pending flag. Wild servers can resend request frames rapidly;
            // extra responses are redundant and may be interpreted as duplicate turns.
            if (_sdActionRequestPending
                && battleId > 0
                && _sdLastActionRequestBattleId == battleId)
            {
                bool samePayload = string.IsNullOrEmpty(_sdLastActionRequestSignature)
                    || string.Equals(_sdLastActionRequestSignature, reqSig, StringComparison.Ordinal);
                if (!samePayload)
                {
                    // Server replaced the pending turn (e.g. move list changed after PP burn). Answering the old
                    // payload or retrying stale wire indices loses the round and can trigger heal-center warp.
                    if (BattleSendTraceEnabled)
                        EmitClientTrace("Battle", "[SD-ARQ] supersedes pending (payload changed) battleId=" + battleId
                            + " newHint=" + FormatSdActionRequestPayloadHint(reqBytes)
                            + " prevSigLen=" + (_sdLastActionRequestSignature?.Length ?? 0));
                    ClearSdActionResponseRetryAndSentState();
                    // Fall through — parse and fire a fresh ACTION_REQUEST.
                }
                else
                {
                    double elapsedMs = (DateTime.UtcNow - _sdActionResponseSentUtc).TotalMilliseconds;
                    bool canResendWire = _sdLastSentWasSwitch
                        ? (_sdLastSentSwitchActions != null && _sdLastSentSwitchActions.Count > 0)
                        : (_sdLastSentActions != null && _sdLastSentActions.Count > 0);
                    if (BattleSendTraceEnabled)
                        EmitClientTrace("Battle", "[SD-ARQ] pendingDup branch battleId=" + battleId + " samePayload=1 responseSent="
                            + _sdActionResponseSentForPendingRequest + " canResendWire=" + canResendWire
                            + " elapsedSinceSendMs=" + elapsedMs.ToString("F0") + " timerRetryCount=" + _sdActionResponseRetryCount
                            + " lastWasSwitch=" + _sdLastSentWasSwitch);
                    // Server may resend the same ACTION_REQUEST before EVENT_STREAM (gen9 event map: especially after PP burn).
                    // Cap auto-resends via <see cref="SdGen9WildDuplicateResendMax"/> — 0 stalls; multiple extras risk heal warp / racing EVENT_STREAM.
                    // gen9 post-cap immediate retry stays off.
                    if (canResendWire && _sdActionResponseSentForPendingRequest)
                    {
                        int dupCap = string.Equals(_sdFormat, "gen9pbowildbattle", StringComparison.OrdinalIgnoreCase)
                            ? SdGen9WildDuplicateResendMax
                            : 1;
                        if (_sdDuplicateActionResponseResendCount < dupCap)
                        {
                            bool gen9WildDupPath = string.Equals(_sdFormat, "gen9pbowildbattle", StringComparison.OrdinalIgnoreCase);
                            if (gen9WildDupPath && _sdDuplicateActionResponseResendCount >= 1)
                            {
                                int deferMs = Gen9ComputeThirdDupDeferMs();
                                if (deferMs > 0)
                                {
                                    ScheduleGen9SecondDupResend(Math.Max(deferMs, 1), battleId, reqSig);
                                    return;
                                }
                            }

                            _sdDuplicateActionResponseResendCount++;
                            if (_sdLastSentWasSwitch)
                                _conn.Send(ProtoBuilder.BuildSdSwitchActionResponsePacket(_sdBattleId, _sdLastSentSwitchActions));
                            else
                                _conn.Send(ProtoBuilder.BuildSdActionResponsePacket(_sdBattleId, _sdLastSentActions));
                            _sdActionResponseSentUtc = DateTime.UtcNow;
                            if (BattleSendTraceEnabled)
                                EmitClientTrace("BatOut", "[SD-ARQ] C→S ACTION_RESPONSE resend (duplicate S→C ACTION_REQUEST) battleId=" + _sdBattleId
                                    + " dupResendIdx=" + _sdDuplicateActionResponseResendCount + "/" + dupCap
                                    + (_sdLastSentWasSwitch ? " [switch]" : " [move]"));
                            return;
                        }
                        if (BattleSendTraceEnabled)
                            EmitClientTrace("Battle", "[SD-ARQ] pendingDup — duplicate-path resends exhausted (maxExtra=" + dupCap
                                + " alreadySent=" + _sdDuplicateActionResponseResendCount + "), try spaced retry if eligible battleId=" + battleId);
                    }
                    bool gen9WildFmt = string.Equals(_sdFormat, "gen9pbowildbattle", StringComparison.OrdinalIgnoreCase);
                    if (canResendWire
                        && elapsedMs >= 300
                        && !gen9WildFmt
                        && _sdActionResponseRetryCount < SdActionResponseMaxRetries)
                    {
                        _sdActionResponseRetryCount++;
                        _sdActionResponseSentUtc = DateTime.UtcNow;
                        if (_sdLastSentWasSwitch)
                            _conn.Send(ProtoBuilder.BuildSdSwitchActionResponsePacket(_sdBattleId, _sdLastSentSwitchActions));
                        else
                            _conn.Send(ProtoBuilder.BuildSdActionResponsePacket(_sdBattleId, _sdLastSentActions));
                        if (BattleSendTraceEnabled)
                            EmitClientTrace("BatOut", "[SD-ARQ] C→S ACTION_RESPONSE immediate retry #" + _sdActionResponseRetryCount
                                + (_sdLastSentWasSwitch ? " [switch]" : " [move]") + " battleId=" + _sdBattleId);
                    }
                    else if (BattleSendTraceEnabled)
                    {
                        EmitClientTrace("Battle", "[SD-ARQ] ignored while pending battleId=" + battleId + " reqId=" + actionRequestId
                            + " responseSent=" + _sdActionResponseSentForPendingRequest + " canResendWire=" + canResendWire
                            + " elapsedSinceSendMs=" + elapsedMs.ToString("F0") + " payloadHint=" + FormatSdActionRequestPayloadHint(reqBytes));
                    }
                    return;
                }
            }

            // Server may resend the same request id rapidly. Avoid sending duplicate identical responses.
            if (battleId > 0 && actionRequestId > 0
                && _sdLastActionRequestBattleId == battleId
                && _sdLastActionRequestId == actionRequestId
                && !string.IsNullOrEmpty(_sdLastActionRequestSignature)
                && string.Equals(_sdLastActionRequestSignature, reqSig, StringComparison.Ordinal))
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "[SD-ARQ] duplicate ignored (reqId>0, same id+payload) battleId=" + battleId + " reqId=" + actionRequestId);
                return;
            }
            // Some wild sessions use requestId=0 for every ACTION_REQUEST. In that case, suppress duplicate
            // requests while the current round is still pending if the raw request payload is unchanged.
            if (actionRequestId <= 0
                && _sdActionRequestPending
                && battleId > 0
                && _sdLastActionRequestBattleId == battleId
                && string.Equals(_sdLastActionRequestSignature, reqSig, StringComparison.Ordinal))
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "[SD-ARQ] duplicate ignored (reqId=0, same payload, not pendingSameBattle branch) battleId=" + battleId
                        + " hint=" + FormatSdActionRequestPayloadHint(reqBytes));
                return;
            }

            // Parse repeated SdSlotActionRequest (field 3)
            var slotReqBlobList = reqReader.ReadAllLenDelim(3);
            var slots      = new List<(byte[] SlotRef, List<int> MoveIds, List<string> MoveNames, List<int> MovePps)>();
            var forceSlots = new List<(byte[] SlotRef, List<int> SwitchSlots)>();
            List<int> firstMoveSlotWireNums = null;

            foreach (byte[] slotReqBytes in slotReqBlobList)
            {
                if (slotReqBytes == null || slotReqBytes.Length == 0) continue;
                var slotReqReader = new ProtoReader(slotReqBytes, 0, slotReqBytes.Length);

                // SdSlotActionRequest.slot (field 1) = raw SdSlotRef — echo back in response
                byte[] slotRef = slotReqReader.ReadLenDelim(1) ?? new byte[0];

                // SdSlotActionRequest field 3: real client API name `mustSwitch` (we treat as forced-switch / must-switch).
                bool isForcedSwitch = slotReqReader.ReadVarintField(3) == 1;

                if (isForcedSwitch)
                {
                    // SdSlotActionRequest.switchTargets (field 5, repeated SdSwitchOption): available party slots
                    var switchOptBytes = slotReqReader.ReadAllLenDelim(5);
                    var switchSlots = new List<int>();
                    foreach (byte[] ssb in switchOptBytes)
                    {
                        if (ssb == null || ssb.Length == 0) continue;
                        var sr = new ProtoReader(ssb, 0, ssb.Length);
                        int sIdx = sr.ReadVarintField(1); // SdSwitchOption.slotIndex (0-based party position)
                        if (sIdx >= 0) switchSlots.Add(sIdx);
                    }
                    forceSlots.Add((slotRef, switchSlots));
                    continue; // do not attempt move parsing for a force-switch slot
                }

                // SdSlotActionRequest.moves (field 4, repeated SdMoveOption)
                var slotMoveBytes = slotReqReader.ReadAllLenDelim(4);
                var moveIds   = new List<int>();
                var moveNames = new List<string>();
                var movePps   = new List<int>();
                var moveWireNums = new List<int>();
                // Preserve one list entry per repeated SdMoveOption in wire order. S→C showdownIndex (field 10) when > 0
                // else i+1 is 1-based per row; AdaptGen9 sends (that − 1) as 0-based SdMoveAction.moveId on C→S.
                foreach (byte[] moveOptBytes in slotMoveBytes)
                {
                    if (moveOptBytes == null || moveOptBytes.Length == 0) continue;
                    var moveReader = new ProtoReader(moveOptBytes, 0, moveOptBytes.Length);
                    int mId   = moveReader.ReadVarintField(1);
                    string mn = moveReader.ReadString(2) ?? "";
                    int rawPp = moveReader.ReadVarintField(3);
                    int dis   = moveReader.ReadVarintField(6); // 1 = disabled (still occupies a wire slot)
                    int sdIdx = (int)moveReader.ReadVarintField(10); // 1-based slot label for this row (packet uses −1)
                    if (mId <= 0)
                        continue;
                    int effectivePp = (dis == 1) ? 0 : Math.Max(0, rawPp);
                    moveIds.Add(mId);
                    moveNames.Add(mn);
                    movePps.Add(effectivePp);
                    moveWireNums.Add(sdIdx);
                }

                // If every move was disabled (e.g. Struggle-only), include a sentinel moveId=0
                if (moveIds.Count == 0)
                {
                    moveIds.Add(0);
                    moveWireNums.Add(1);
                }
                else
                    NormalizeGen9ShowdownWireSlots(moveWireNums);

                slots.Add((slotRef, moveIds, moveNames, movePps));
                if (firstMoveSlotWireNums == null)
                    firstMoveSlotWireNums = new List<int>(moveWireNums);
            }

            bool isForceSwitch = forceSlots.Count > 0;

            if (!isForceSwitch && slots.Count == 0)
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "S→C 150 V2 SD ACTION_REQUEST: no slot requests parsed — ignored");
                return;
            }

            _sdPendingGen9FirstSlotMoveIds = null;
            _sdPendingFirstSlotPps = null;
            _sdPendingGen9FirstSlotWireNums = null;
            _sdPendingFirstSlotMoveNames = null;
            if (!isForceSwitch && slots.Count > 0 && slots[0].MoveIds != null && slots[0].MoveIds.Count > 0)
            {
                _sdPendingGen9FirstSlotMoveIds = new List<int>(slots[0].MoveIds);
                var pps = slots[0].MovePps;
                if (pps != null && pps.Count == slots[0].MoveIds.Count)
                    _sdPendingFirstSlotPps = new List<int>(pps);
                if (firstMoveSlotWireNums != null && firstMoveSlotWireNums.Count == slots[0].MoveIds.Count)
                    _sdPendingGen9FirstSlotWireNums = new List<int>(firstMoveSlotWireNums);
                var mns = slots[0].MoveNames;
                if (mns != null && mns.Count == slots[0].MoveIds.Count)
                    _sdPendingFirstSlotMoveNames = new List<string>(mns);
            }

            if (!isForceSwitch && slots.Count > 0)
                SyncLeadPartyPpFromShowdownFirstSlot(slots[0].MoveIds, slots[0].MoveNames, slots[0].MovePps);

            // Store battleId (may differ from INIT battleId if server restarts — use the latest)
            if (battleId > 0) _sdBattleId = battleId;
            if (battleId > 0 && actionRequestId > 0)
            {
                _sdLastActionRequestBattleId = battleId;
                _sdLastActionRequestId = actionRequestId;
            }
            if (battleId > 0)
            {
                _sdLastActionRequestBattleId = battleId;
                _sdLastActionRequestSignature = reqSig;
            }

            // Ensure IsInBattle in case INIT was missed (server tolerance)
            if (!IsInBattle)
            {
                _sdBattleActive    = true;
                _battleSessionKind = PboBattleSessionKind.Wild;
                ResetBattlePartySlotHint();
                IsInBattle = true;
                BattleStarted?.Invoke(true);
                RaisePlayerStateUpdated();
            }

            _sdActionRequestPending = true;
            _sdActionResponseSentForPendingRequest = false;
            _sdDuplicateActionResponseResendCount = 0;
            _sdActionResponseSentUtc = DateTime.MinValue;
            _sdFirstSdActionResponseRoundUtc = DateTime.MinValue;

            if (BattleSendTraceEnabled)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("[SD-ARQ] parsed S→C ACTION_REQUEST battleId=").Append(battleId)
                  .Append(" reqId=").Append(actionRequestId)
                  .Append(" payloadHint=").Append(FormatSdActionRequestPayloadHint(reqBytes));
                if (isForceSwitch)
                {
                    sb.Append(" FORCE-SWITCH forceSlots=").Append(forceSlots.Count);
                    foreach (var (sr, sw) in forceSlots)
                        sb.Append(" [switchTargets: ").Append(string.Join(",", sw)).Append("]");
                }
                else
                {
                    sb.Append(" slots=").Append(slots.Count);
                    foreach (var (sr, mIds, mNames, mPps) in slots)
                    {
                        sb.Append(" [slot moves: ").Append(string.Join(",", mNames));
                        if (mPps != null && mPps.Count > 0)
                            sb.Append(" pp:").Append(string.Join(",", mPps));
                        if (mIds != null && mIds.Count > 0)
                            sb.Append(" dbIds:").Append(string.Join(",", mIds));
                        sb.Append("]");
                    }
                    if (firstMoveSlotWireNums != null && firstMoveSlotWireNums.Count > 0)
                        sb.Append(" sdOfferSlot1Based:").Append(string.Join(",", firstMoveSlotWireNums));
                }
                EmitClientTrace("Battle", sb.ToString());
            }

            if (isForceSwitch)
                ShowdownForceSwitchRequested?.Invoke(_sdBattleId, forceSlots);
            else
                ShowdownActionRequested?.Invoke(_sdBattleId, slots);
        }

        private void HandleSdBattleEnd(byte[] sdMsgBytes)
        {
            int mapAtBattleEnd = CurrentMapId;
            bool pendingSnap = _sdActionRequestPending;
            if (BattleSendTraceEnabled)
                EmitClientTrace("Battle", "[SD-END] S→C BATTLE_END mapId=" + mapAtBattleEnd + " battleId=" + _sdBattleId
                    + " pendingBeforeClear=" + pendingSnap + " sdMsgLen=" + (sdMsgBytes?.Length ?? 0));

            if (IsInBattle)
                TrySyncPartyHpFromSdBattleEndMessage(sdMsgBytes);

            long battleIdSnap = _sdBattleId;
            int pendingEnvelope = _sdPendingPrizeMoney;
            _sdPendingPrizeMoney = 0;

            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting(); // clears _sdBattleActive, _sdBattleId, etc.

            if (!IsInBattle)
            {
                RaisePlayerStateUpdated();
                return;
            }

            bool wasWild = _battleSessionKind == PboBattleSessionKind.Wild;
            IsInBattle = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            ResetMinimalMovementBurstPairing();

            int prize = 0;
            if (pendingEnvelope > 0 && IsPlausibleShowdownPrizeMoney(pendingEnvelope, battleIdSnap))
                prize = pendingEnvelope;
            if (prize <= 0)
                TryExtractShowdownPrizeFromBattleEnd(sdMsgBytes, battleIdSnap, out prize);
            if (prize > 0 && !IsPlausibleShowdownPrizeMoney(prize, battleIdSnap))
                prize = 0;
            if (prize > 0)
            {
                int before = _money;
                int cash = prize;
                if (!IsPlausibleShowdownPrizeMoney(cash, battleIdSnap))
                    cash = 0;
                if (cash <= 0)
                {
                    if (BattleSendTraceEnabled)
                        EmitClientTrace("Battle", "S→C 150 SD prize ignored (failed sanity) raw=" + prize + " battleIdSnap=" + battleIdSnap);
                }
                else
                {
                    LastBattleMoneyReward = cash;
                    _money += cash;
                    PboMoneyDebugLog.Write("Sd150Prize", "+" + cash + " before=" + before + " after=" + _money);
                    if (BattleSendTraceEnabled)
                        EmitClientTrace("Battle", "S→C 150 SD prize +" + cash + " → Money=" + _money);
                }
            }

            // Showdown V2: real client still sends the "battle dialog closed" ack (450) sometimes, but not necessarily
            // immediately on BATTLE_END. If we send it too early, the server may interpret it as a blackout/forfeit
            // and warp to heal. If we never send it, the server may keep other clients seeing us "in battle".
            // Strategy: delay 450 and only send it if we remain on the same map shortly after BATTLE_END.
            ScheduleShowdownPostBattleAckIfStillOnSameMap(CurrentMapId);
            SchedulePostVictoryMovementCooldown();

            BattleWon?.Invoke(wasWild);
            RaisePlayerStateUpdated();
        }

        /// <summary>
        /// Filters bogus prize parses (e.g. <paramref name="battleIdForComparison"/> read as money, or battleId-sized field 4 on BATTLE_END).
        /// </summary>
        private static bool IsPlausibleShowdownPrizeMoney(int amount, long battleIdForComparison)
        {
            if (amount <= 0) return false;
            if (amount > ShowdownWildPrizeMoneyAbsurdMax) return false;
            if (battleIdForComparison > 0 && amount == battleIdForComparison) return false;
            return true;
        }

        private static bool TryExtractShowdownPrizeFromBattleEnd(byte[] sdMsgBytes, long battleIdSnap, out int prize)
        {
            prize = 0;
            if (sdMsgBytes == null || sdMsgBytes.Length == 0)
                return false;
            try
            {
                var sd = new ProtoReader(sdMsgBytes, 0, sdMsgBytes.Length);

                // Do not read top-level ShowdownBattleMessage field 4 as prize: on BATTLE_END it is often battleId-sized
                // (same wrong value as +battleId$ in logs), not Pokédollars.

                // Primary path (confirmed from pbo-inspector-20260411 log):
                // ShowdownBattleMessage.battleEndMessage = field 6; prize = battleEndMessage.field 4.
                // Example 230-byte BATTLE_END: battleEndMessage.field4=1; 236-byte: field4=6.
                byte[] battleEndMsg = sd.ReadLenDelim(6);
                if (battleEndMsg != null && battleEndMsg.Length > 0)
                {
                    var endReader = new ProtoReader(battleEndMsg, 0, battleEndMsg.Length);
                    int f4 = endReader.ReadVarintField(4);
                    if (f4 > 0 && IsPlausibleShowdownPrizeMoney(f4, battleIdSnap)) { prize = f4; return true; }
                    // Also check field 1 in case the schema differs on another server build.
                    int f1 = endReader.ReadVarintField(1);
                    if (f1 > 0 && IsPlausibleShowdownPrizeMoney(f1, battleIdSnap)) { prize = f1; return true; }
                }

                // Fallback: some older builds nest BATTLE_END details under ShowdownBattleMessage field 5.
                byte[] endInner = sd.ReadLenDelim(5);
                if (endInner != null && endInner.Length > 0)
                {
                    var inner = new ProtoReader(endInner, 0, endInner.Length);
                    int f1 = inner.ReadVarintField(1);
                    if (f1 > 0 && IsPlausibleShowdownPrizeMoney(f1, battleIdSnap)) { prize = f1; return true; }
                    int f4 = inner.ReadVarintField(4);
                    if (f4 > 0 && IsPlausibleShowdownPrizeMoney(f4, battleIdSnap)) { prize = f4; return true; }
                }
            }
            catch
            {
                // ignore parse errors
            }
            return false;
        }

        private void ScheduleShowdownPostBattleAckIfStillOnSameMap(int mapIdAtEnd)
        {
            if (BattleSendTraceEnabled)
                EmitClientTrace("Battle", "[SD-END] schedule type 450 check in 650ms if still mapId=" + mapIdAtEnd);
            lock (_sdPostBattleAckLock)
            {
                _sdPostBattleAckTimer?.Dispose();
                _sdPostBattleAckTimer = null;
                _sdPostBattleAckTimer = new Timer(_ =>
                {
                    try
                    {
                        lock (_sdPostBattleAckLock)
                        {
                            _sdPostBattleAckTimer?.Dispose();
                            _sdPostBattleAckTimer = null;
                        }

                        // If the server already switched maps (e.g. blackout/heal interior), do not send 450.
                        if (!IsLoggedIn)
                        {
                            if (BattleSendTraceEnabled)
                                EmitClientTrace("Battle", "[SD-END] type 450 skipped — not logged in");
                            return;
                        }
                        if (IsInBattle)
                        {
                            if (BattleSendTraceEnabled)
                                EmitClientTrace("Battle", "[SD-END] type 450 skipped — still IsInBattle");
                            return;
                        }
                        if (CurrentMapId != mapIdAtEnd)
                        {
                            if (BattleSendTraceEnabled)
                                EmitClientTrace("Battle", "[SD-END] type 450 skipped — map changed expected=" + mapIdAtEnd + " current=" + CurrentMapId);
                            return;
                        }

                        // Wild/PvP only; NPC battles use 452 (handled elsewhere).
                        if (BattleSendTraceEnabled)
                            EmitClientTrace("BatOut", "[SD-END] C→S type 450 BattleDialogClosed (post-Showdown delay)");
                        SendBattleDialogClosed();
                        RescheduleProactiveLearnSoonAfterBattleDialogClose();
                        _battleSessionKind = PboBattleSessionKind.None;
                    }
                    catch
                    {
                        // ignore
                    }
                }, null, 650, Timeout.Infinite);
            }
        }

        /// <summary>
        /// <c>Act_Que_Rem_Mess</c> (150): some wild sessions (e.g. co-op) stream battle state here without <c>Wild_Bat_Init_Mess</c> (18).
        /// Large S→C payloads match post-battle <c>450</c>/<c>451</c> flow in captures; tiny 150s are ignored to limit false positives.
        /// </summary>
        private void HandleActQueueRemoveWildBattleDriver(byte[] body)
        {
            if (body == null || body.Length < 90)
                return;

            // Cache prize money if present on the outer 150 envelope (varint field 4).
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                int prize = r.ReadVarintField(4);
                if (prize > 0)
                    _actQueuePendingPrizeMoney = prize;
            }
            catch
            {
                // ignore parse errors
            }
            // While already in an act-queue wild battle, keep refining active battler from large 150 blobs (first packet may list many party ids).
            if (IsInBattle && _wildBattleFromActQueueRem150 && _battleSessionKind == PboBattleSessionKind.Wild)
            {
                TryResolveOurPartyListIndexFromActQueuePayload(body, applyLastExpPartyPreference: false);
                TryReleaseActQueueWildBatMoveAwaiting(ActQueueWildBatMoveReleaseDebounceMs, "S→C 150");
            }
            if (IsInBattle)
                return;
            _rankedPvpMatchOfferPending = false;
            _battleSessionKind = PboBattleSessionKind.Wild;
            ResetBattlePartySlotHint();
            ClearWildShinyEncounterFlag();
            _wildBattleFromActQueueRem150 = true;
            _actQueueWildLeadAckSent = false;
            ResetActQueueWildBatMoveAwaiting();
            TryResolveOurPartyListIndexFromActQueuePayload(body, applyLastExpPartyPreference: true);
            IsInBattle = true;
            ScheduleActQueueWildBattleLeadSelectionAck();
            BattleStarted?.Invoke(true);
            RaisePlayerStateUpdated();
            try
            {
                if (BattleSendTraceEnabled)
                    EmitClientTrace("Battle", "S→C 150 Act_Que_Rem_Mess — IsInBattle=true (wild-style queue; no type 18)");
            }
            catch
            {
                // ignore
            }
        }

        /// <param name="applyLastExpPartyPreference">On queue wild <b>open</b>, prefer <see cref="_actQueueWildLastExpPartyListIndex"/> (from S→C 37) if still alive — avoids picking the wrong party slot when many DB ids appear in the 150 blob.</param>
        private void TryResolveOurPartyListIndexFromActQueuePayload(byte[] body, bool applyLastExpPartyPreference)
        {
            if (body == null || body.Length <= 2 || _party.Count == 0)
                return;
            try
            {
                var vars = new HashSet<long>();
                ProtoReader.CollectAllVarintValues(body, 2, body.Length - 2, vars);
                SortPartyBySlot();
                int pref = _actQueueWildLastExpPartyListIndex;
                if (applyLastExpPartyPreference
                    && pref >= 0
                    && pref < _party.Count
                    && _party[pref].CurrentHp > 0)
                {
                    _battleOurPartyListIndex = pref;
                    if (BattleSendTraceEnabled)
                    {
                        EmitClientTrace("Battle",
                            "Act_Que_Rem 150: active battler from last S→C 37 Exp partyNum → partyListIdx=" + pref
                            + " dbId=" + _party[pref].DatabaseId);
                    }
                    return;
                }

                // Smallest party list index among DB ids in the payload (was: last match — tended to pick a bench mon).
                int best = -1;
                for (int i = 0; i < _party.Count; i++)
                {
                    long id = _party[i].DatabaseId;
                    if (id <= 0 || !vars.Contains(id))
                        continue;
                    if (_party[i].CurrentHp <= 0)
                        continue;
                    if (best < 0 || i < best)
                        best = i;
                }
                if (best < 0)
                    return;
                _battleOurPartyListIndex = best;
                if (BattleSendTraceEnabled)
                {
                    EmitClientTrace("Battle",
                        "Act_Que_Rem 150: resolved active battler partyListIdx=" + best
                        + " dbId=" + _party[best].DatabaseId);
                }
            }
            catch
            {
                // ignore
            }
        }

        /// <summary>
        /// Some sessions send mid-battle S→C (switch prompt, stat/HP lines) without repeating Wild/NPC/PVP init;
        /// keep <see cref="IsInBattle"/> aligned with the real client.
        /// </summary>
        private void EnsureInBattleFromAuxiliaryTraffic()
        {
            if (IsInBattle) return;
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = true;
            BattleStarted?.Invoke(false);
            RaisePlayerStateUpdated();
        }

        private void HandleFaintSwitch(byte[] body)
        {
            _ = body;
            EnsureInBattleFromAuxiliaryTraffic();
            FaintSwitchRequired?.Invoke();
        }

        private void HandleHealTeam(byte[] body)
        {
            // healTeamMessage = NetworkMessage field 34 (not root 28/9 — 9 is hpChangeForAtkMessage on this oneof).
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                byte[] healInner = r.ReadLenDelim(34);
                if (healInner != null && healInner.Length > 0)
                    IngestOurPokemonBlobsFromHealInner(healInner);

                // Tolerance: single OurPokemon at root field 28 (ourPokemonMessage), if present.
                byte[] one = r.ReadLenDelim(28);
                if (one != null && TryParseOurPokemonMessage(one, out var single))
                    UpsertPartyMember(single);

                ApplyHealTeamEffects();
            }
            catch
            {
                // ignore malformed; still notify
            }

            HealTeamReceived?.Invoke();
            RaisePlayerStateUpdated();
        }

        /// <summary>Scans inner <c>HealTeamMessage</c> bytes for length-delimited blobs that decode as <c>OurPokemonMessage</c> (layout matches login party field 9, but field number varies by server build).</summary>
        private void IngestOurPokemonBlobsFromHealInner(byte[] healInner)
        {
            for (int field = 1; field <= 20; field++)
            {
                foreach (byte[] blob in new ProtoReader(healInner, 0, healInner.Length).ReadAllLenDelim(field))
                {
                    if (blob == null || blob.Length < 8) continue;
                    if (TryParseOurPokemonMessage(blob, out var p))
                        UpsertPartyMember(p);
                }
            }
        }

        private void HandleYesNoQuestion(byte[] body)
        {
            // Yes_No_Ques_Mess (125): canonical yesNoQuestionMessage = field 127; compact captures nest under other tags — scan LD payloads + remainder after leading 125.
            if (body == null || body.Length < 6)
                return;

            _yesNoPendingNpcId = 0;
            _yesNoPendingNpcMapId = 0;

            int payOff = 2;
            int payLen = body.Length - 2;
            TryIngestYesNoQuestionPayload(body, payOff, payLen);

            YesNoQuestion?.Invoke(_yesNoPendingNpcId, _yesNoPendingNpcMapId);
            if (!AutoYesToNpcQuestions)
                return;
            if (_yesNoPendingNpcId > 0 && _yesNoPendingNpcMapId > 0)
                SendYesNoResponse(true, _yesNoPendingNpcId, _yesNoPendingNpcMapId);
            else if (CurrentMapId == MapIdEventHall503)
                SendYesNoResponse(true, Map503EventAccessNpcId, Map503EventAccessNpcMapId);
            else if (CurrentMapId == MapIdEventInstance1000001)
                SendYesNoResponse(true, Map1000001HealNpcId, MapIdEventInstance1000001);
        }

        private static bool TryParseYesNoQuestionMessageInner(byte[] inner, out int npcId, out int npcMapId)
        {
            npcId = 0;
            npcMapId = 0;
            if (inner == null || inner.Length < 3)
                return false;
            var q = new ProtoReader(inner, 0, inner.Length);
            npcId = q.ReadVarintField(1);
            npcMapId = q.ReadVarintField(4);
            return npcId > 0 && npcMapId > 0;
        }

        /// <summary>
        /// Depth-first on length-delimited chunks. Must not treat outer network field 1 (= 125 type) as <c>npcId</c> —
        /// strip that discriminator before <see cref="TryParseYesNoQuestionMessageInner"/> on the outer bytes.
        /// </summary>
        private static bool TryFindYesNoQuestionRecursive(byte[] data, int depth, out int npcId, out int npcMapId)
        {
            npcId = 0;
            npcMapId = 0;
            if (data == null || data.Length < 3 || depth > 8)
                return false;

            var after125 = new ProtoReader(data, 0, data.Length).ConsumeLeadingVarintFieldIf(1, 125);
            if (after125 != null)
            {
                byte[] rest = after125.ToByteArray();
                if (TryParseYesNoQuestionMessageInner(rest, out npcId, out npcMapId))
                    return true;
                if (rest.Length >= 3 && TryFindYesNoQuestionRecursive(rest, depth + 1, out npcId, out npcMapId))
                    return true;
            }
            else if (TryParseYesNoQuestionMessageInner(data, out npcId, out npcMapId))
                return true;

            foreach (byte[] sub in new ProtoReader(data, 0, data.Length).ReadAllLenDelimPayloads())
            {
                if (TryFindYesNoQuestionRecursive(sub, depth + 1, out npcId, out npcMapId))
                    return true;
            }

            return false;
        }

        /// <summary>Last resort: any aligned sub-window where <see cref="TryParseYesNoQuestionMessageInner"/> succeeds (handles malformed outer framing).</summary>
        private static bool TryScanYesNoQuestionInnerWindow(byte[] data, out int npcId, out int npcMapId)
        {
            npcId = 0;
            npcMapId = 0;
            if (data == null || data.Length < 6)
                return false;
            int n = data.Length;
            for (int i = 0; i < n; i++)
            {
                if (data[i] != 0x08)
                    continue;
                int max = Math.Min(32, n - i);
                for (int w = 6; w <= max; w++)
                {
                    if (TryParseYesNoQuestionMessageInner(CopyByteRange(data, i, w), out npcId, out npcMapId))
                        return true;
                }
            }
            return false;
        }

        private static byte[] CopyByteRange(byte[] src, int offset, int length)
        {
            var b = new byte[length];
            Array.Copy(src, offset, b, 0, length);
            return b;
        }

        private bool TryIngestYesNoQuestionPayload(byte[] body, int offset, int length)
        {
            var inner127 = new ProtoReader(body, offset, length).ReadLenDelim(127);
            if (inner127 != null && inner127.Length > 0 && TryParseYesNoQuestionMessageInner(inner127, out int a, out int b))
            {
                if (a > 0) _yesNoPendingNpcId = a;
                if (b > 0) _yesNoPendingNpcMapId = b;
                return true;
            }

            var slice = new byte[length];
            Array.Copy(body, offset, slice, 0, length);
            if (TryFindYesNoQuestionRecursive(slice, 0, out int id, out int mapId))
            {
                if (id > 0) _yesNoPendingNpcId = id;
                if (mapId > 0) _yesNoPendingNpcMapId = mapId;
                return true;
            }

            if (TryScanYesNoQuestionInnerWindow(slice, out id, out mapId))
            {
                if (id > 0) _yesNoPendingNpcId = id;
                if (mapId > 0) _yesNoPendingNpcMapId = mapId;
                return true;
            }

            return false;
        }

        private void HandleMoveLearnAcceptIngest(byte[] body)
        {
            if (GetWireVersion(body) != ProtoBuilder.WireVersionV1)
                return;
            EmitMoveLearnDbg("S→C 66 ingest: bodyLen=" + (body?.Length ?? 0));
            string beforeName = null;
            int beforeId = 0;
            if (body != null && body.Length > 4)
                TryPeekMoveLearnAcceptPayload(body, out beforeId, out beforeName);
            PboMoveLearnIdCache.IngestFromMoveLearnAccept(body);
            TryApplyMoveLearnAcceptToParty(body);
            if (!string.IsNullOrEmpty(beforeName) && beforeId > 0)
                EmitClientTrace("MoveLearn", "S→C 66 Move_Learn_Req_Acc — moveId=" + beforeId + " name='" + beforeName + "' (name→id cache for future prompts)");
        }

        /// <summary>
        /// Applies S→C 66 (<c>MoveLearnRequestAcceptMessage</c>) to local party immediately so UI reflects
        /// learned/replaced moves without waiting for a later full Our_Poke update.
        /// </summary>
        private void TryApplyMoveLearnAcceptToParty(byte[] body)
        {
            if (body == null || body.Length < 6) return;
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                byte[] inner = r.ReadLenDelim(68);
                if (inner == null || inner.Length == 0) return;

                var acc = new ProtoReader(inner, 0, inner.Length);
                int rawPartyNum = acc.ReadVarintField(2);
                byte[] moveBlob = acc.ReadLenDelim(1);
                if (moveBlob == null || moveBlob.Length == 0) return;

                var m = new ProtoReader(moveBlob, 0, moveBlob.Length);
                int moveId = Math.Max(0, m.ReadVarintField(1));
                int pp = Math.Max(0, m.ReadVarintField(2));
                int maxPp = Math.Max(0, m.ReadVarintField(3));
                string name = m.ReadString(4) ?? "";
                int slotNum = Math.Max(0, m.ReadVarintField(6));
                if (slotNum <= 0) return;

                SortPartyBySlot();
                int idx = -1;
                bool oneBasedFallback = false;
                if (rawPartyNum >= 0 && rawPartyNum < _party.Count)
                {
                    idx = rawPartyNum;
                }
                else if (rawPartyNum >= 1 && rawPartyNum <= _party.Count)
                {
                    idx = rawPartyNum - 1;
                    oneBasedFallback = true;
                }
                if (idx < 0 || idx >= _party.Count) return;

                var mon = _party[idx];
                if (mon == null) return;
                var updated = new List<PboPartyMove>();
                if (mon.Moves != null)
                {
                    foreach (var mv in mon.Moves)
                        updated.Add(mv);
                }

                bool replaced = false;
                for (int i = 0; i < updated.Count; i++)
                {
                    if (updated[i] == null) continue;
                    if (updated[i].SlotNum != slotNum) continue;
                    updated[i] = new PboPartyMove(moveId, name, pp, maxPp, slotNum);
                    replaced = true;
                    break;
                }
                if (!replaced)
                    updated.Add(new PboPartyMove(moveId, name, pp, maxPp, slotNum));
                updated.Sort((a, b) => a.SlotNum.CompareTo(b.SlotNum));

                _party[idx] = new PboPartyPokemon(mon.DatabaseId, mon.PokedexNum, mon.Slot, mon.Level, mon.CurrentHp, updated, mon.CurrentExp, mon.ExpForNextLevel, mon.HeldItemId, mon.IsShiny, mon.IsAlpha);
                RaisePlayerStateUpdated();

                string species = FormatSpeciesFromDex(mon.PokedexNum);
                string action = replaced ? "replaced move in" : "learned move in";
                EmitClientTrace("MoveLearn", "Server confirmed (S→C 66): " + species + " " + action + " slot " + slotNum + ": '" + name + "'");
                EmitClientTrace("MoveLearn", "Party updated from S→C 66: partyNum(raw=" + rawPartyNum + ", resolved=" + idx + (oneBasedFallback ? ", 1-based fallback" : "") + ") move='" + name + "' moveId=" + moveId + " pp=" + pp + "/" + maxPp + " slotNum=" + slotNum);
            }
            catch
            {
                // best-effort UI sync only
            }
        }

        /// <summary>Best-effort parse of nested 68 / move blob for trace (same layout as <see cref="PboMoveLearnIdCache"/>).</summary>
        private static void TryPeekMoveLearnAcceptPayload(byte[] body, out int moveId, out string name)
        {
            moveId = 0;
            name = null;
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                byte[] inner = r.ReadLenDelim(68);
                if (inner == null || inner.Length == 0) return;
                var acc = new ProtoReader(inner, 0, inner.Length);
                byte[] moveBlob = acc.ReadLenDelim(1);
                if (moveBlob == null || moveBlob.Length == 0) return;
                var m = new ProtoReader(moveBlob, 0, moveBlob.Length);
                moveId = m.ReadVarintField(1);
                name = m.ReadString(4);
            }
            catch
            {
                moveId = 0;
                name = null;
            }
        }

        private static bool IsPartyMoveSlotOccupied(PboPartyPokemon mon, int slotNum)
        {
            if (mon?.Moves == null) return false;
            foreach (var m in mon.Moves)
            {
                if (m.SlotNum != slotNum) continue;
                // Empty battle slots are sometimes sent as PokemonMoveMessage placeholders (id 0, no name).
                if (m.MoveId <= 0 && string.IsNullOrEmpty(m.Name))
                    return false;
                return true;
            }
            return false;
        }

        /// <summary>First battle slot 1–4 not present in <paramref name="mon"/>.Moves, or -1 if full.</summary>
        private static int FindFirstFreePartyMoveSlot(PboPartyPokemon mon)
        {
            if (mon == null) return -1;
            for (int s = 1; s <= 4; s++)
            {
                if (!IsPartyMoveSlotOccupied(mon, s))
                    return s;
            }
            return -1;
        }

        private static int FindPartyMoveSlotByName(PboPartyPokemon mon, string moveName)
        {
            if (mon?.Moves == null || string.IsNullOrWhiteSpace(moveName)) return -1;
            foreach (var m in mon.Moves)
            {
                if (m.Name != null && m.Name.Equals(moveName.Trim(), StringComparison.OrdinalIgnoreCase))
                    return m.SlotNum;
            }
            return -1;
        }

        private int FindForgetListMoveSlot(PboPartyPokemon mon)
        {
            if (!MoveLearnForgetListEnabled || mon?.Moves == null || _moveLearnForgetListNorm.Count == 0)
                return -1;
            int best = -1;
            foreach (var m in mon.Moves)
            {
                if (m == null || m.SlotNum < 1 || m.SlotNum > 4) continue;
                if (m.MoveId <= 0 && string.IsNullOrWhiteSpace(m.Name)) continue;
                string n = PboPokedexLearnset.NormalizeMoveName(m.Name);
                if (string.IsNullOrEmpty(n)) continue;
                if (_moveLearnForgetListNorm.Contains(n))
                {
                    if (best < 0 || m.SlotNum < best)
                        best = m.SlotNum;
                }
            }
            return best;
        }

        /// <summary><c>EvolutionPossibleMess</c> (39): field 40 → <c>databaseId</c> (2); client confirms with <c>Poke_Evo_Req_Mess</c> (64).</summary>
        private void HandleEvolutionPossible(byte[] body)
        {
            if (GetWireVersion(body) != ProtoBuilder.WireVersionV1)
                return;
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(40);
                if (inner == null) return;
                long dbId = inner.ReadVarint64Field(2);
                if (dbId < 0 || !AutoAcceptEvolution || !_conn.IsConnected) return;
                SortPartyBySlot();
                for (int i = 0; i < _party.Count; i++)
                {
                    if (_party[i].DatabaseId != dbId) continue;
                    _conn.Send(ProtoBuilder.BuildPokemonEvolveRequestPacket(i));
                    return;
                }
            }
            catch
            {
                // ignore malformed
            }
        }

        private void HandleEvolveSuccess(byte[] body)
        {
            // Poke_Evo_Succ_Mess (63): field 65 = PokemonEvolveSuccessMessage → field 1 = OurPokemonMessage.
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var succ = r.Nested(65);
                if (succ == null) return;
                byte[] inner = succ.ReadLenDelim(1);
                if (inner == null || !TryParseOurPokemonMessage(inner, out var p)) return;
                UpsertPartyMember(p);
                RaisePlayerStateUpdated();
            }
            catch
            {
                // ignore malformed
            }
        }

        private void HandleEvolveRequest(byte[] body)
        {
            // Poke_Evo_Req_Mess (64): field 66 = PokemonEvolveRequestMessage → field 1 = partyNum. Do not C→S echo type 64 (breaks evolution). Confirmation is Yes_No (125) when applicable — see AutoYesToNpcQuestions.
            try
            {
                var r = new ProtoReader(body, 2, body.Length - 2);
                var inner = r.Nested(66);
                int partyNum = inner?.ReadVarintField(1) ?? -1;
                PokemonEvolutionOffered?.Invoke(partyNum);
            }
            catch
            {
                // ignore malformed
            }
        }

        /// <summary>
        /// Compact S→C 65 may leave <paramref name="moveName"/> empty and report a <paramref name="partyNum"/> that does not match
        /// the Pokémon that just leveled (<see cref="_pendingLearnMoveByPokeId"/>). Pick the party slot whose pending move matches
        /// learnset at current level (exact row first, then cumulative) so we do not fill the wrong move (e.g. Grotle Curse vs Buizel Quick Attack).
        /// </summary>
        private bool TryAdoptMoveLearnMonFromPendingLevelUps(ref PboPartyPokemon mon, ref int resolvedPartyNum, ref bool oneBasedPartyFallback, ref long pokemonDbId, ref string moveName)
        {
            if (!string.IsNullOrWhiteSpace(moveName)) return false;
            var candIdx = new List<int>();
            var candPend = new List<string>();
            for (int i = 0; i < _party.Count; i++)
            {
                if (_pendingLearnMoveByPokeId.TryGetValue(_party[i].DatabaseId, out string p) && !string.IsNullOrWhiteSpace(p))
                {
                    candIdx.Add(i);
                    candPend.Add(p.Trim());
                }
            }
            if (candIdx.Count == 0) return false;

            int adoptIdx = -1;
            string adoptMove = null;

            // Lev_Up field 5 names the move; catalog row at post-level may include it even when TryGuessNewLevelUpMove fails
            // (move already in party from tutor/egg, or ambiguous novel count). Wrong-party S→C 65 must still attach to that species.
            int bestRow = -1;
            string bestRowPend = null;
            for (int c = 0; c < candIdx.Count; c++)
            {
                int idx = candIdx[c];
                string pend = candPend[c];
                var pkmn = _party[idx];
                int effLv = GetEffectiveLevelForLearnsetGuess(pkmn);
                if (PendingLearnMoveNameOnSpeciesLevelRow(pkmn.PokedexNum, effLv, pend))
                {
                    if (bestRow < 0 || idx < bestRow)
                    {
                        bestRow = idx;
                        bestRowPend = pend;
                    }
                }
            }
            if (bestRow >= 0)
            {
                adoptIdx = bestRow;
                adoptMove = bestRowPend;
            }
            else
            {
                int bestExact = -1;
                string bestExactPend = null;
                for (int c = 0; c < candIdx.Count; c++)
                {
                    int idx = candIdx[c];
                    string pend = candPend[c];
                    var pkmn = _party[idx];
                    int effLv = GetEffectiveLevelForLearnsetGuess(pkmn);
                    if (PboPokedexLearnset.TryGuessNewLevelUpMove(pkmn.PokedexNum, effLv, pkmn.Moves, out string g, out _) &&
                        string.Equals(g.Trim(), pend, StringComparison.OrdinalIgnoreCase))
                    {
                        if (bestExact < 0 || idx < bestExact)
                        {
                            bestExact = idx;
                            bestExactPend = pend;
                        }
                    }
                }
                if (bestExact >= 0)
                {
                    adoptIdx = bestExact;
                    adoptMove = bestExactPend;
                }
                else
                {
                    int bestCum = -1;
                    string bestCumPend = null;
                    for (int c = 0; c < candIdx.Count; c++)
                    {
                        int idx = candIdx[c];
                        string pend = candPend[c];
                        var pkmn = _party[idx];
                        int effLv = GetEffectiveLevelForLearnsetGuess(pkmn);
                        if (PboPokedexLearnset.TryGuessNovelMoveCumulativeToLevel(pkmn.PokedexNum, effLv, pkmn.Moves, out string g, out _) &&
                            string.Equals(g.Trim(), pend, StringComparison.OrdinalIgnoreCase))
                        {
                            if (bestCum < 0 || idx < bestCum)
                            {
                                bestCum = idx;
                                bestCumPend = pend;
                            }
                        }
                    }
                    if (bestCum >= 0)
                    {
                        adoptIdx = bestCum;
                        adoptMove = bestCumPend;
                    }
                }
            }

            if (adoptIdx < 0 && candIdx.Count == 1)
            {
                adoptIdx = candIdx[0];
                adoptMove = candPend[0];
            }

            if (adoptIdx < 0) return false;

            mon = _party[adoptIdx];
            resolvedPartyNum = adoptIdx;
            oneBasedPartyFallback = false;
            pokemonDbId = mon.DatabaseId;
            moveName = adoptMove;
            return true;
        }

        private void CancelProactiveLearnTimer()
        {
            lock (_proactiveLearnTimerLock)
            {
                _proactiveLearnAfterLevelUpTimer?.Dispose();
                _proactiveLearnAfterLevelUpTimer = null;
                _proactiveLearnQueuedPokeId = 0;
                _proactiveLearnQueuedMoveName = null;
                _proactiveLearnRescheduleCount = 0;
            }
        }

        public void SetMoveLearnAllowList(IEnumerable<string> moveNames)
        {
            _moveLearnAllowListNorm.Clear();
            if (moveNames == null) return;
            foreach (var nm in moveNames)
            {
                if (string.IsNullOrWhiteSpace(nm)) continue;
                string n = PboPokedexLearnset.NormalizeMoveName(nm);
                if (string.IsNullOrEmpty(n)) continue;
                _moveLearnAllowListNorm.Add(n);
            }
        }

        public List<string> GetMoveLearnAllowList()
        {
            var list = new List<string>(_moveLearnAllowListNorm.Count);
            foreach (var m in _moveLearnAllowListNorm)
                list.Add(m);
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public void SetMoveLearnForgetList(IEnumerable<string> moveNames)
        {
            _moveLearnForgetListNorm.Clear();
            if (moveNames == null) return;
            foreach (var nm in moveNames)
            {
                if (string.IsNullOrWhiteSpace(nm)) continue;
                string n = PboPokedexLearnset.NormalizeMoveName(nm);
                if (string.IsNullOrEmpty(n)) continue;
                _moveLearnForgetListNorm.Add(n);
            }
        }

        public List<string> GetMoveLearnForgetList()
        {
            var list = new List<string>(_moveLearnForgetListNorm.Count);
            foreach (var m in _moveLearnForgetListNorm)
                list.Add(m);
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public void SetBattlePriorityMoves(IEnumerable<string> moveNames)
        {
            _battlePriorityMovesNorm.Clear();
            if (moveNames == null) return;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var nm in moveNames)
            {
                if (string.IsNullOrWhiteSpace(nm)) continue;
                string n = PboPokedexLearnset.NormalizeMoveName(nm);
                if (string.IsNullOrEmpty(n)) continue;
                if (seen.Add(n))
                    _battlePriorityMovesNorm.Add(n);
            }
        }

        public List<string> GetBattlePriorityMoves()
            => new List<string>(_battlePriorityMovesNorm);

        private bool IsMoveAllowedToLearn(string moveName)
        {
            if (!MoveLearnAllowListEnabled) return true;
            if (string.IsNullOrWhiteSpace(moveName)) return false;
            if (_moveLearnAllowListNorm.Count == 0) return false;
            string n = PboPokedexLearnset.NormalizeMoveName(moveName);
            return !string.IsNullOrEmpty(n) && _moveLearnAllowListNorm.Contains(n);
        }

        private void RescheduleProactiveLearnSoonAfterBattleDialogClose()
            => RescheduleProactiveLearnWithDelay(ProactiveLearnAfterBattleDialogClosedMs);

        /// <summary>Queued Lev_Up proactive learn: arm timer from S→C 451 (see <see cref="ProactiveLearnAfterNotBattling451DelayMs"/>).</summary>
        private void RescheduleProactiveLearnSoonAfterNotBattling451()
            => RescheduleProactiveLearnWithDelay(ProactiveLearnAfterNotBattling451DelayMs);

        private void RescheduleProactiveLearnWithDelay(int delayMs)
        {
            if (!ProactiveMoveLearnAfterLevelUpEnabled || !AutoAcceptMoveLearnInFreeSlot) return;
            if (delayMs < 1)
                delayMs = 1;
            lock (_proactiveLearnTimerLock)
            {
                if (_proactiveLearnQueuedPokeId <= 0 || string.IsNullOrWhiteSpace(_proactiveLearnQueuedMoveName))
                    return;
                _proactiveLearnAfterLevelUpTimer?.Dispose();
                _proactiveLearnRescheduleCount = 0;
                _proactiveLearnAfterLevelUpTimer = new Timer(ProactiveLearnTimerCallback, null, delayMs, Timeout.Infinite);
            }
        }

        /// <summary>Official client sends C→S 65 after <c>Lev_Up</c> field 5 without waiting for S→C 65; delay lets battle end + 450/451 run first.</summary>
        private void ScheduleProactiveLearnAfterLevelUp(long pokeId, string moveName)
        {
            if (pokeId <= 0 || string.IsNullOrWhiteSpace(moveName)) return;
            if (!ProactiveMoveLearnAfterLevelUpEnabled || !AutoAcceptMoveLearnInFreeSlot) return;
            moveName = moveName.Trim();
            lock (_proactiveLearnTimerLock)
            {
                _proactiveLearnAfterLevelUpTimer?.Dispose();
                _proactiveLearnAfterLevelUpTimer = null;
                _proactiveLearnQueuedPokeId = pokeId;
                _proactiveLearnQueuedMoveName = moveName;
                _proactiveLearnRescheduleCount = 0;
                _proactiveLearnAfterLevelUpTimer = new Timer(ProactiveLearnTimerCallback, null, ProactiveLearnAfterLevelUpDelayMs, Timeout.Infinite);
            }
        }

        private void ProactiveLearnTimerCallback(object state)
        {
            try
            {
                long pokeId;
                string moveName;
                lock (_proactiveLearnTimerLock)
                {
                    pokeId = _proactiveLearnQueuedPokeId;
                    moveName = _proactiveLearnQueuedMoveName;
                }
                if (pokeId <= 0 || string.IsNullOrWhiteSpace(moveName) || !IsLoggedIn)
                {
                    CancelProactiveLearnTimer();
                    return;
                }
                if (!ProactiveMoveLearnAfterLevelUpEnabled || !AutoAcceptMoveLearnInFreeSlot)
                {
                    CancelProactiveLearnTimer();
                    return;
                }

                if (IsInBattle)
                {
                    int n;
                    lock (_proactiveLearnTimerLock)
                    {
                        _proactiveLearnRescheduleCount++;
                        n = _proactiveLearnRescheduleCount;
                        _proactiveLearnAfterLevelUpTimer?.Dispose();
                        _proactiveLearnAfterLevelUpTimer = n > ProactiveLearnMaxBattleReschedules
                            ? null
                            : new Timer(ProactiveLearnTimerCallback, null, ProactiveLearnBattleRescheduleMs, Timeout.Infinite);
                    }
                    if (n > ProactiveLearnMaxBattleReschedules)
                    {
                        EmitClientTrace("MoveLearn", "Proactive C→S 65 after level-up: stopped rescheduling (still in battle) — dbId=" + pokeId + " move='" + moveName + "'");
                        CancelProactiveLearnTimer();
                    }
                    return;
                }

                SortPartyBySlot();
                int partyIdx = -1;
                for (int i = 0; i < _party.Count; i++)
                {
                    if (_party[i].DatabaseId != pokeId) continue;
                    partyIdx = i;
                    break;
                }
                if (partyIdx < 0)
                {
                    EmitClientTrace("MoveLearn", "Proactive C→S 65 after level-up: dbId=" + pokeId + " not in party — skipped");
                    CancelProactiveLearnTimer();
                    return;
                }

                PboPartyPokemon mon = _party[partyIdx];
                int freeSlot = FindFirstFreePartyMoveSlot(mon);
                int forgetSlot = FindForgetListMoveSlot(mon);
                int targetSlot = freeSlot >= 1 ? freeSlot : forgetSlot;
                if (targetSlot < 0)
                {
                    EmitClientTrace("MoveLearn", "Proactive C→S 65 after level-up: no free move slot for " + FormatSpeciesFromDex(mon.PokedexNum) + " — wait for S→C 65 replace flow");
                    CancelProactiveLearnTimer();
                    return;
                }

                if (!IsMoveAllowedToLearn(moveName))
                {
                    EmitClientTrace("MoveLearn", "Proactive C→S 65 after level-up: declined by allow-list — move='" + moveName + "' dbId=" + pokeId);
                    CancelProactiveLearnTimer();
                    return;
                }

                bool usingFreeSlot = freeSlot >= 1 && targetSlot == freeSlot;
                int wireBankActionProactive = usingFreeSlot ? 5 : 4;
                byte[] pkt = ProtoBuilder.BuildMoveLearnClientChoicePacket(moveName, partyIdx, targetSlot, wireBankActionProactive);
                if (pkt == null)
                {
                    CancelProactiveLearnTimer();
                    return;
                }

                lock (_proactiveLearnTimerLock)
                {
                    _proactiveLearnAfterLevelUpTimer?.Dispose();
                    _proactiveLearnAfterLevelUpTimer = new Timer(
                        ProactiveLearnQuietSendCallback,
                        null,
                        ProactiveLearnOverworldQuietBeforeSendMs,
                        Timeout.Infinite);
                }
            }
            catch (Exception ex)
            {
                EmitClientTrace("MoveLearn", "Proactive learn after level-up failed: " + ex.Message);
                CancelProactiveLearnTimer();
            }
        }

        /// <summary>Second phase: actually send C→S 65 after <see cref="ProactiveLearnOverworldQuietBeforeSendMs"/> quiet in overworld.</summary>
        private void ProactiveLearnQuietSendCallback(object state)
        {
            try
            {
                long pokeId;
                string moveName;
                lock (_proactiveLearnTimerLock)
                {
                    pokeId = _proactiveLearnQueuedPokeId;
                    moveName = _proactiveLearnQueuedMoveName;
                }
                if (pokeId <= 0 || string.IsNullOrWhiteSpace(moveName) || !IsLoggedIn)
                {
                    CancelProactiveLearnTimer();
                    return;
                }
                if (!ProactiveMoveLearnAfterLevelUpEnabled || !AutoAcceptMoveLearnInFreeSlot)
                {
                    CancelProactiveLearnTimer();
                    return;
                }

                if (IsInBattle)
                {
                    int n;
                    lock (_proactiveLearnTimerLock)
                    {
                        _proactiveLearnRescheduleCount++;
                        n = _proactiveLearnRescheduleCount;
                        _proactiveLearnAfterLevelUpTimer?.Dispose();
                        _proactiveLearnAfterLevelUpTimer = n > ProactiveLearnMaxBattleReschedules
                            ? null
                            : new Timer(ProactiveLearnTimerCallback, null, ProactiveLearnBattleRescheduleMs, Timeout.Infinite);
                    }
                    if (n > ProactiveLearnMaxBattleReschedules)
                    {
                        EmitClientTrace("MoveLearn", "Proactive C→S 65 after level-up: stopped rescheduling (still in battle after quiet) — dbId=" + pokeId + " move='" + moveName + "'");
                        CancelProactiveLearnTimer();
                    }
                    else if (MoveLearnTraceEnabled)
                        EmitClientTrace("MoveLearn", "Proactive learn quiet phase: battle started — reschedule dbId=" + pokeId + " move='" + moveName + "'");
                    return;
                }

                SortPartyBySlot();
                int partyIdx = -1;
                for (int i = 0; i < _party.Count; i++)
                {
                    if (_party[i].DatabaseId != pokeId) continue;
                    partyIdx = i;
                    break;
                }
                if (partyIdx < 0)
                {
                    EmitClientTrace("MoveLearn", "Proactive C→S 65 after quiet: dbId=" + pokeId + " not in party — skipped");
                    CancelProactiveLearnTimer();
                    return;
                }

                PboPartyPokemon mon = _party[partyIdx];
                int freeSlot = FindFirstFreePartyMoveSlot(mon);
                int forgetSlot = FindForgetListMoveSlot(mon);
                int targetSlot = freeSlot >= 1 ? freeSlot : forgetSlot;
                if (targetSlot < 0)
                {
                    EmitClientTrace("MoveLearn", "Proactive C→S 65 after quiet: no move slot for " + FormatSpeciesFromDex(mon.PokedexNum) + " — wait for S→C 65 replace flow");
                    CancelProactiveLearnTimer();
                    return;
                }

                if (!IsMoveAllowedToLearn(moveName))
                {
                    EmitClientTrace("MoveLearn", "Proactive C→S 65 after quiet: declined by allow-list — move='" + moveName + "' dbId=" + pokeId);
                    CancelProactiveLearnTimer();
                    return;
                }

                bool usingFreeSlot = freeSlot >= 1 && targetSlot == freeSlot;
                int wireBankActionProactive = usingFreeSlot ? 5 : 4;
                byte[] pkt = ProtoBuilder.BuildMoveLearnClientChoicePacket(moveName, partyIdx, targetSlot, wireBankActionProactive);
                if (pkt == null)
                {
                    CancelProactiveLearnTimer();
                    return;
                }

                _suppressCompact65LearnUntilUtc[pokeId] = DateTime.UtcNow.AddSeconds(ProactiveLearnSuppressCompact65Seconds);
                _conn.Send(pkt);
                _pendingLearnMoveByPokeId.Remove(pokeId);
                _pendingLevelUpTargetByPokeId.Remove(pokeId);

                string who = FormatSpeciesFromDex(mon.PokedexNum);
                string plan = usingFreeSlot ? ("free slot " + targetSlot) : ("replace slot " + targetSlot + (forgetSlot >= 1 ? " (forget-list)" : ""));
                EmitClientTrace("MoveLearn", "Proactive C→S 65 after Lev_Up field 5: move='" + moveName + "' partyIdx=" + partyIdx + " slot=" + targetSlot + " (" + plan + ") moveBankAction=" + wireBankActionProactive + " dbId=" + pokeId + " (" + who + ") — await S→C 66");
                CancelProactiveLearnTimer();
            }
            catch (Exception ex)
            {
                EmitClientTrace("MoveLearn", "Proactive learn quiet send failed: " + ex.Message);
                CancelProactiveLearnTimer();
            }
        }

        private bool ShouldSuppressCompact65ForPoke(long databaseId)
        {
            if (databaseId <= 0) return false;
            if (!_suppressCompact65LearnUntilUtc.TryGetValue(databaseId, out DateTime until)) return false;
            if (DateTime.UtcNow >= until)
            {
                _suppressCompact65LearnUntilUtc.Remove(databaseId);
                return false;
            }
            return true;
        }

        private void HandleMoveLearnRequest(byte[] body)
        {
            // Move_Learn_Req_Mess (65): nested <c>MoveLearnRequestMessage</c> in field 67 (wire tag varint 0x9A 0x04 in inspector hex).
            // Live server sometimes omits 67 and sends party/slot/action as top-level varint fields 2–4 (see logs/cursor/PBO-move-learn-evolve-20260330.md).
            try
            {
                EmitMoveLearn65Diag(body);
                if (!TryUnpackMoveLearnRequest(body, out string moveName, out int partyNum, out int slotNumHint, out int moveBankAction, out string moveBankMoveToReplace, out int moveIdField1))
                {
                    string hx = body != null && body.Length > 2
                        ? HexPreview(body, 2, Math.Min(64, body.Length - 2))
                        : "";
                    EmitClientTrace("MoveLearn", "S→C 65 Move_Learn_Req — unpack failed protoHex(afterPrefix)=" + hx);
                    EmitMoveLearnDbg("unpack failed bodyLen=" + (body?.Length ?? 0));
                    return;
                }

                EmitMoveLearnDbg("unpack ok: moveName='" + (moveName ?? "") + "' partyNum(raw)=" + partyNum + " slotHint=" + slotNumHint + " " + FormatMoveBankActionDbg(moveBankAction) + " field1MoveId=" + moveIdField1 + " replace='" + (moveBankMoveToReplace ?? "") + "' partyCount=" + _party.Count);

                SortPartyBySlot();
                PboPartyPokemon mon = null;
                int resolvedPartyNum = partyNum;
                bool oneBasedPartyFallback = false;
                if (partyNum >= 0 && partyNum < _party.Count)
                {
                    mon = _party[partyNum];
                }
                else if (partyNum >= 1 && partyNum <= _party.Count)
                {
                    // Some servers/situations appear to report party index as 1-based.
                    resolvedPartyNum = partyNum - 1;
                    mon = _party[resolvedPartyNum];
                    oneBasedPartyFallback = true;
                }
                long pokemonDbId = mon?.DatabaseId ?? 0;

                EmitMoveLearnDbg("party resolve: mode=" + (oneBasedPartyFallback ? "1-based→idx " + resolvedPartyNum : "0-based idx " + resolvedPartyNum) + " " + FormatPartyMonLearnSnapshot(mon) + " faintedCount=" + GetPartyFaintedCount());

                // Prefer TryAdopt before binding moveName to the wire-resolved mon. Otherwise duplicate species (e.g. two Buizel L11
                // both with pending "Quick Attack"): filling from _party[4]'s pending skips TryAdopt and C→S targets index 4 even when
                // the battle leveled slot 1 — server partyNum can match the "other" duplicate.
                bool filledMoveFromPendingLevUp = false;
                if (string.IsNullOrWhiteSpace(moveName) && TryAdoptMoveLearnMonFromPendingLevelUps(ref mon, ref resolvedPartyNum, ref oneBasedPartyFallback, ref pokemonDbId, ref moveName))
                {
                    EmitMoveLearnDbg("reassigned learn target from Lev_Up pending (S→C partyNum did not match receiver): idx=" + resolvedPartyNum + " move='" + moveName + "' " + FormatPartyMonLearnSnapshot(mon));
                    EmitClientTrace("MoveLearn", "Learn target fixed from level-up pending: party idx " + resolvedPartyNum + " move='" + moveName + "' (S→C 65 partyNum did not match receiver).");
                }
                else if (string.IsNullOrWhiteSpace(moveName) && mon != null && _pendingLearnMoveByPokeId.TryGetValue(mon.DatabaseId, out string pend))
                {
                    moveName = pend;
                    filledMoveFromPendingLevUp = true;
                }
                if (filledMoveFromPendingLevUp)
                    EmitMoveLearnDbg("moveName from _pendingLearnMoveByPokeId (Lev_Up field 5): '" + (moveName ?? "") + "' dbId=" + pokemonDbId);

                if (pokemonDbId > 0 && ShouldSuppressCompact65ForPoke(pokemonDbId))
                {
                    if (MoveLearnTraceEnabled)
                        EmitClientTrace("MoveLearn", "S→C 65 ignored — proactive C→S 65 already sent from Lev_Up for dbId=" + pokemonDbId + " (grace " + ProactiveLearnSuppressCompact65Seconds + "s).");
                    return;
                }

                if (MoveLearnTraceEnabled && moveIdField1 > 0)
                {
                    if (!string.IsNullOrWhiteSpace(moveName))
                        EmitClientTrace("MoveLearn", "S→C 65 field1 moveId=" + moveIdField1 + " → name='" + moveName + "' (id cache)");
                    else
                        EmitClientTrace("MoveLearn", "S→C 65 field1 moveId=" + moveIdField1 + " — no name in id cache yet (needs S→C 66 ingest or Seed)");
                }

                if (string.IsNullOrWhiteSpace(moveName) && mon != null && MoveLearnGuessFromLearnsetEnabled)
                {
                    string learnGuess;
                    string learnNote = null;
                    string cumNote = null;
                    int effLv = GetEffectiveLevelForLearnsetGuess(mon);
                    if (PboPokedexLearnset.TryGuessNewLevelUpMove(mon.PokedexNum, effLv, mon.Moves, out learnGuess, out learnNote))
                    {
                        moveName = learnGuess;
                        if (MoveLearnTraceEnabled)
                        {
                            string cat = "";
                            if (PboPokedexCatalog.TryGetName(mon.PokedexNum, out string sp) && !string.IsNullOrEmpty(sp))
                                cat = " catalogSpecies='" + sp + "'";
                            EmitClientTrace("MoveLearn", "filled move from pokedex levelUpMoves: " + learnNote + cat);
                        }
                    }
                    else if (PboPokedexLearnset.TryGuessNovelMoveCumulativeToLevel(mon.PokedexNum, effLv, mon.Moves, out learnGuess, out cumNote))
                    {
                        moveName = learnGuess;
                        if (MoveLearnTraceEnabled)
                        {
                            string cat = "";
                            if (PboPokedexCatalog.TryGetName(mon.PokedexNum, out string sp) && !string.IsNullOrEmpty(sp))
                                cat = " catalogSpecies='" + sp + "'";
                            EmitClientTrace("MoveLearn", "filled move from pokedex cumulative learnset: " + cumNote + cat);
                        }
                    }
                    else if (MoveLearnTraceEnabled && mon.PokedexNum > 0)
                    {
                        string cat = "";
                        if (PboPokedexCatalog.TryGetName(mon.PokedexNum, out string sp) && !string.IsNullOrEmpty(sp))
                            cat = " catalogSpecies='" + sp + "'";
                        string tail = (learnNote ?? "") + (string.IsNullOrWhiteSpace(cumNote) ? "" : (string.IsNullOrWhiteSpace(learnNote) ? cumNote : "; " + cumNote));
                        EmitClientTrace("MoveLearn", "pokedex learnset (exact + cumulative failed): " + tail + " dex=" + mon.PokedexNum + " level=" + mon.Level + " effLearnLv=" + effLv + cat);
                    }
                }

                string rep = string.IsNullOrEmpty(moveBankMoveToReplace) ? "" : (" replace='" + moveBankMoveToReplace + "'");
                string pn = oneBasedPartyFallback
                    ? (" raw=" + partyNum + " resolved=" + resolvedPartyNum + " (1-based fallback)")
                    : (" raw=" + partyNum + " resolved=" + resolvedPartyNum);
                EmitClientTrace("MoveLearn", "S→C 65 Move_Learn_Req — move='" + (moveName ?? "") + "' partyNum" + pn + " slotHint=" + slotNumHint + " moveBankAction=" + moveBankAction + rep + " pokemonDbId=" + pokemonDbId + " partySlotResolved=" + (mon != null));

                MoveLearnRequest?.Invoke(pokemonDbId, moveName ?? "", moveBankAction);

                // Debug hint for troubleshooting specific moves like Pay Day.
                if (!string.IsNullOrWhiteSpace(moveName))
                    Debug.WriteLine("[PBO] Move learn request: pokemonId=" + pokemonDbId + " move='" + moveName + "' action=" + moveBankAction);

                const int BankMoveIgnore = 2;
                const int BankHasEmptySlots = 3;
                const int BankNoMoveToReplace = 5;
                const int BankAlreadyHasMove = 6;

                if (!AutoAcceptMoveLearnInFreeSlot || mon == null)
                {
                    EmitClientTrace("MoveLearn", "No auto-reply sent — AutoAcceptMoveLearnInFreeSlot=" + AutoAcceptMoveLearnInFreeSlot + " monResolved=" + (mon != null) + " (handle move learn manually or enable auto-accept).");
                    EmitMoveLearnDbg("exit early: no C→S 65/459 — AutoAcceptMoveLearnInFreeSlot=" + AutoAcceptMoveLearnInFreeSlot + " monResolved=" + (mon != null) + " learnGuessEnabled=" + MoveLearnGuessFromLearnsetEnabled);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(moveName) && !IsMoveAllowedToLearn(moveName))
                {
                    EmitClientTrace("MoveLearn", "Sending decline (459): move '" + moveName + "' not in allow-list.");
                    SendIgnoreMovLearn(pokemonDbId, moveName ?? "", BankMoveIgnore, "not in allow-list");
                    return;
                }

                if (moveBankAction == BankAlreadyHasMove || moveBankAction == BankMoveIgnore)
                {
                    EmitClientTrace("MoveLearn", "Sending decline (459): server move-bank action already has / ignore.");
                    EmitMoveLearnDbg("459: server signaled " + FormatMoveBankActionDbg(moveBankAction));
                    SendIgnoreMovLearn(pokemonDbId, moveName ?? "", BankMoveIgnore, "server move-bank already has / ignore");
                    return;
                }

                int normalizedSlotHint = slotNumHint == 0 ? 1 : slotNumHint;
                int freeSlot = FindFirstFreePartyMoveSlot(mon);
                int forgetSlot = FindForgetListMoveSlot(mon);
                int targetSlot;
                // Prefer learning into an empty slot; use forget-list replace only when the moveset is full.
                if (freeSlot >= 1)
                {
                    targetSlot = (normalizedSlotHint >= 1 && normalizedSlotHint <= 4 && !IsPartyMoveSlotOccupied(mon, normalizedSlotHint))
                        ? normalizedSlotHint
                        : freeSlot;
                }
                else if (forgetSlot >= 1)
                {
                    targetSlot = forgetSlot;
                }
                else
                {
                    targetSlot = normalizedSlotHint >= 1 && normalizedSlotHint <= 4 ? normalizedSlotHint : -1;
                    if (targetSlot < 0 && !string.IsNullOrWhiteSpace(moveBankMoveToReplace))
                        targetSlot = FindPartyMoveSlotByName(mon, moveBankMoveToReplace);
                    if (targetSlot < 0)
                    {
                        EmitClientTrace("MoveLearn", "Sending decline (459): full moveset and no replace target.");
                        EmitMoveLearnDbg("459: full moveset firstFree=-1 slotHint=" + slotNumHint + " replace='" + (moveBankMoveToReplace ?? "") + "'");
                        SendIgnoreMovLearn(pokemonDbId, moveName ?? "", BankMoveIgnore, "full moveset, no replace target");
                        return;
                    }
                }

                EmitMoveLearnDbg("slot plan: forgetSlot=" + forgetSlot + " firstFreeMoveSlot=" + freeSlot + " targetMoveSlot=" + targetSlot + " slotHintRaw=" + slotNumHint + " slotHintNormalized=" + normalizedSlotHint);

                if (moveBankAction != 1 && moveBankAction != BankHasEmptySlots && moveBankAction != BankNoMoveToReplace &&
                    moveBankAction != 4 /* MOVE_BANK_LEVEL_ZERO_NO_SLOTS */ && moveBankAction != -1)
                {
                    EmitClientTrace("MoveLearn", "No bot reply: moveBankAction=" + moveBankAction + " not auto-handled.");
                    EmitMoveLearnDbg("exit: moveBankAction " + FormatMoveBankActionDbg(moveBankAction) + " not in handled set {1,3,4,5,-1} — no 459, no 65");
                    return;
                }

                string learnKey = string.IsNullOrWhiteSpace(moveName) ? moveBankMoveToReplace : moveName;
                if (string.IsNullOrWhiteSpace(learnKey))
                {
                    Debug.WriteLine("[PBO] Move learn: no move name (compact packet?) — ensure level-up ingested field 5 or nested 67.");
                    EmitClientTrace("MoveLearn", "Sending decline (459): could not resolve move name (check level-up field 5 / S→C 65 / id cache).");
                    EmitMoveLearnDbg("459: unresolved move name field1MoveId=" + moveIdField1 + " pendingDict=" + (mon != null && _pendingLearnMoveByPokeId.ContainsKey(mon.DatabaseId)) + " " + FormatPartyMonLearnSnapshot(mon));
                    SendIgnoreMovLearn(pokemonDbId, "", BankMoveIgnore, "could not resolve move name");
                    return;
                }

                string trimmedLearn = learnKey.Trim();
                // C→S learn choice matches real client: type 65 + nested 67 (move name, party, slot, bank action) — not type 66.
                // See untitled/logs/pbo-inspector-*.log (e.g. 092630: Taunt / Pay Day; 171203: Pay Day).
                string wireName = !string.IsNullOrWhiteSpace(moveName) ? moveName.Trim() : trimmedLearn;
                if (!IsMoveAllowedToLearn(wireName))
                {
                    EmitClientTrace("MoveLearn", "Sending decline (459): move '" + wireName + "' not in allow-list.");
                    SendIgnoreMovLearn(pokemonDbId, wireName, BankMoveIgnore, "not in allow-list");
                    return;
                }
                // Mirror official client semantics observed in inspector:
                // - replace/overwrite an existing move slot => action 4
                // - learn into an empty slot => action 5
                // Compact S→C 65 often carries action 4 even when client should answer with 5.
                // Decide by chosen target slot vs current free slot, not only forget-list hit.
                bool usingFreeSlot = freeSlot >= 1 && targetSlot == freeSlot;
                int wireBankAction = usingFreeSlot ? 5 : 4;
                int wireSlot = targetSlot <= 0 ? 0 : (targetSlot > 4 ? 3 : (targetSlot - 1));
                EmitMoveLearnDbg("build choice: wireName='" + wireName + "' C→S partyIndex=" + resolvedPartyNum + " targetSlotInternal=" + targetSlot + " targetSlotWire=" + wireSlot + " freeSlot=" + freeSlot + " usingFreeSlot=" + usingFreeSlot + " wireBankAction=" + wireBankAction + " (" + FormatMoveBankActionDbg(moveBankAction < 0 ? 4 : moveBankAction) + ")");
                byte[] choice = ProtoBuilder.BuildMoveLearnClientChoicePacket(wireName, resolvedPartyNum, wireSlot, wireBankAction);
                if (choice == null)
                {
                    EmitClientTrace("MoveLearn", "Sending decline (459): failed to build C→S 65 learn choice (empty move name?).");
                    EmitMoveLearnDbg("459: BuildMoveLearnClientChoicePacket null (empty wire name?)");
                    SendIgnoreMovLearn(pokemonDbId, wireName, BankMoveIgnore, "failed to build learn choice packet");
                }
                else
                {
                    EmitMoveLearnDbg("sending C→S 65 choice packet len=" + choice.Length + " bytes");
                    EmitMoveLearnDbg("C→S 65 choice packet hex=" + ToHexSpaced(choice));
                    if (choice.Length > 2)
                        EmitMoveLearnDbg("C→S 65 proto(after 00 01)=" + HexPreview(choice, 2, choice.Length - 2));
                    EmitClientTrace("MoveLearn", "C→S 65 learn choice: move='" + wireName + "' partyIdx=" + resolvedPartyNum + " moveSlotWire=" + wireSlot + " moveSlotInternal=" + targetSlot + " moveBankAction=" + wireBankAction + " (raw partyNum=" + partyNum + ").");
                    string who = mon != null ? FormatSpeciesFromDex(mon.PokedexNum) : FormatPartyMonSpeciesForLog(pokemonDbId);
                    EmitClientTrace("MoveLearn", "Accepted move '" + wireName + "' for " + who + " — sent C→S 65 (await S→C 66 to confirm in party).");
                    _conn.Send(choice);
                    if (mon != null)
                    {
                        _pendingLearnMoveByPokeId.Remove(mon.DatabaseId);
                        _pendingLevelUpTargetByPokeId.Remove(mon.DatabaseId);
                    }
                }
            }
            catch (Exception ex)
            {
                EmitClientTrace("MoveLearn", "S→C 65 handler exception: " + ex.GetType().Name + " — " + ex.Message);
                EmitMoveLearnDbg("exception: " + ex.GetType().Name + " — " + ex.Message);
            }
        }

        private static void ParseMoveLearnInner(byte[] inner, out string moveName, out int partyNum, out int slotNumHint, out int moveBankAction, out string moveBankMoveToReplace, out int moveIdField1)
        {
            moveName = null;
            moveBankMoveToReplace = null;
            moveIdField1 = -1;
            partyNum = slotNumHint = moveBankAction = -1;
            if (inner == null || inner.Length == 0) return;
            var ir = new ProtoReader(inner, 0, inner.Length);
            moveName = ir.ReadString(1);
            int moveIdWire = ir.ReadVarintField(1);
            moveIdField1 = moveIdWire;
            if (string.IsNullOrWhiteSpace(moveName) && moveIdWire > 0 && PboMoveLearnIdCache.TryGetNameByMoveId(moveIdWire, out string fromId))
                moveName = fromId;
            partyNum = ir.ReadVarintField(2);
            slotNumHint = ir.ReadVarintField(3);
            moveBankAction = ir.ReadVarintField(4);
            moveBankMoveToReplace = ir.ReadString(5);
        }

        private static bool TryUnpackMoveLearnRequest(byte[] body, out string moveName, out int partyNum, out int slotNumHint, out int moveBankAction, out string moveBankMoveToReplace, out int moveIdField1)
        {
            moveName = null;
            moveBankMoveToReplace = null;
            moveIdField1 = -1;
            partyNum = slotNumHint = moveBankAction = -1;
            if (body == null || body.Length < 4) return false;

            int dataOff = 2;
            int dataLen = body.Length - 2;

            byte[] nest = new ProtoReader(body, dataOff, dataLen).ReadLenDelim(67);
            if (nest != null)
            {
                ParseMoveLearnInner(nest, out moveName, out partyNum, out slotNumHint, out moveBankAction, out moveBankMoveToReplace, out moveIdField1);
                if (partyNum >= 0) return true;
            }

            nest = new ProtoReader(body, dataOff, dataLen).ReadLenDelim(19);
            if (nest != null)
            {
                ParseMoveLearnInner(nest, out moveName, out partyNum, out slotNumHint, out moveBankAction, out moveBankMoveToReplace, out moveIdField1);
                if (partyNum >= 0) return true;
            }

            // S→C 65 compact: `MoveLearnRequestMessage` in outer field 57 (varint tag 458 = 0xCA 0x03). Inner uses same field numbers as 67 (2–4);
            // field 1 may be a varint (e.g. 08 03) rather than move name string — name comes from level-up / cache.
            nest = new ProtoReader(body, dataOff, dataLen).ReadLenDelim(57);
            if (nest != null)
            {
                ParseMoveLearnInner(nest, out moveName, out partyNum, out slotNumHint, out moveBankAction, out moveBankMoveToReplace, out moveIdField1);
                if (partyNum >= 0 && moveBankAction >= 0) return true;
            }

            var flat = new ProtoReader(body, dataOff, dataLen);
            partyNum = flat.ReadVarintField(2);
            slotNumHint = flat.ReadVarintField(3);
            moveBankAction = flat.ReadVarintField(4);
            moveBankMoveToReplace = flat.ReadString(5);
            moveName = flat.ReadString(1);
            int moveIdTop = flat.ReadVarintField(1);
            moveIdField1 = moveIdTop;
            if (string.IsNullOrWhiteSpace(moveName) && moveIdTop > 0 && PboMoveLearnIdCache.TryGetNameByMoveId(moveIdTop, out string nameById))
                moveName = nameById;
            // Field 3 (slot hint) may be omitted on compact 65; treat missing as -1 and use FindFirstFreePartyMoveSlot.
            return partyNum >= 0 && moveBankAction >= 0;
        }

        private void ClearPostVictoryMovementCooldown()
        {
            _movementAllowedAfterBattleVictoryUtc = DateTime.MinValue;
            _postVictoryMovementCooldownTimer?.Dispose();
            _postVictoryMovementCooldownTimer = null;
        }

        /// <summary>After a win, restart the N-step extended-sync counter and queue one immediate map+sync on the next move when periodic sync is enabled.</summary>
        private void PrimeMovementSyncAfterBattleVictory()
        {
            lock (_movementCadenceLock)
                _stepsSinceExtendedSync = 0;
            if (ExtendedMapSyncMovementEnabled)
                PrepareNextMovementWithImmediateMapSync();
        }

        private void SchedulePostVictoryMovementCooldown()
        {
            _postVictoryMovementCooldownTimer?.Dispose();
            _postVictoryMovementCooldownTimer = null;

            int ms = BattleWonMovementDelayMs;
            if (ms < 0) ms = 0;
            if (ms > 300_000) ms = 300_000;

            _movementAllowedAfterBattleVictoryUtc = DateTime.UtcNow.AddMilliseconds(ms);
            PrimeMovementSyncAfterBattleVictory();
            if (ms <= 0)
            {
                PostBattleVictoryMovementCooldownEnded?.Invoke();
                return;
            }

            _postVictoryMovementCooldownTimer = new Timer(_ =>
            {
                try
                {
                    _postVictoryMovementCooldownTimer?.Dispose();
                    _postVictoryMovementCooldownTimer = null;
                    PostBattleVictoryMovementCooldownEnded?.Invoke();
                }
                catch
                {
                    // ignore
                }
            }, null, ms, Timeout.Infinite);
        }

        private bool IsPostBattleVictoryMovementBlocked()
            => DateTime.UtcNow < _movementAllowedAfterBattleVictoryUtc;

        private void HandleClientUpdateRequest()
        {
            // V1 only: Client_Upd_Req_Mess (67). Answer with Client_Upd_Res_Mess (68). Do not call for V2-framed type 67 (mount update).
            SendClientUpdateResponse(false);
            ClientUpdateRequest?.Invoke();
        }

        private void HandleMovementRequest()
        {
            MovementRequest?.Invoke();
        }

        private void HandleForceEndBattle()
        {
            CancelActQueueWildLeadAckTimer();
            _wildBattleFromActQueueRem150 = false;
            ResetActQueueWildBatMoveAwaiting();
            IsInBattle = false;
            _rankedPvpMatchOfferPending = false;
            ClearWildShinyEncounterFlag();
            ResetBattlePartySlotHint();
            ResetMinimalMovementBurstPairing();
            _battleSessionKind = PboBattleSessionKind.None;
            BattleForceEnded?.Invoke();
            RaisePlayerStateUpdated();
        }
    }
}
