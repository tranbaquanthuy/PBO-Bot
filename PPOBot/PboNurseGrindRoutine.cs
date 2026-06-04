using System;
using System.Threading;
using System.Threading.Tasks;
using PBOProtocol;

namespace PPOBot
{
    /// <summary>
    /// Heal interior (5050001): nurse when <see cref="GameClient.PartyHasAnyFainted"/> <b>or</b> lead has no usable move PP (same faint rule as corridor — avoids 501↔505 warp ping-pong when <c>healTripMinFaintedCount</c> was &gt; 1 on grass but one bench mon is already fainted). PP full → (12,26) + step to 505; else oscillate (12,16). <c>healTripMinFaintedCount</c> is kept for API/ UI and debug logs only.
    /// On 505: after heal (all alive, HP at known max, lead PP full), first steps move <see cref="GameDirection.Down"/> until tile Y ≥ <see cref="CorridorWestClearTileY"/>.
    /// East band: Y &lt; 8 cannot walk west — align row 8+, extended-sync, then west. Map <b>505</b> heal row y=5: server red at (16,5) may be walkable in <c>.blaze</c> — <see cref="GameClient.Map505AvoidStepTx1"/> + <see cref="StepToward505CorridorTarget"/> down-detour before west. Grass 501 grind + finales.
    /// Preset <c>heal505_event</c> (Map tab Route): same heal/505/501 as grass route, then map 501 gate <see cref="EventRoute501GateTx"/>,<see cref="EventRoute501GateTy"/> → 502 → (<see cref="EventRoute502TargetTx"/>,<see cref="EventRoute502TargetTy"/> or, when faint/PP nurse trip: <see cref="EventRoute502HealTripTargetTx"/>,<see cref="EventRoute502HealTripTargetTy"/>) → map 503 (<see cref="EventRoute503AccessDialogTx"/>,<see cref="EventRoute503AccessDialogTy"/> or heal trip: <see cref="EventRoute503HealTripAccessDialogTx"/>,<see cref="EventRoute503HealTripAccessDialogTy"/>) — NPC tap + Yes → map 1000001; on 1000001 with heal trip, hold <see cref="Map1000001EventHealTripNpcTx"/>,<see cref="Map1000001EventHealTripNpcTy"/> and same tap + Yes (503 inspector fallback). Optional <see cref="MapEventInterior5030001"/> if reached by other warps; <see cref="GameClient.RelaxedCollisionEventDungeon502503"/> relaxes <c>CollisionMain</c> on <b>503</b> only (502 uses full red collision). Map 501 pathing avoids ledge layers (orange). Map 1000001: <see cref="GameClient.IsWalkableStep"/> skips red blocks at <see cref="GameClient.Map1000001AvoidStepTx1"/>,<see cref="GameClient.Map1000001AvoidStepTy1"/> and <see cref="GameClient.Map1000001AvoidStepTx2"/>,<see cref="GameClient.Map1000001AvoidStepTy2"/>.
    /// Pass a non-null <paramref name="pathfindingRandom"/> so perimeter grinding uses <see cref="PboPathfinding"/> (A* + axis fallback). On map 501, if the tile does not change for <see cref="Grass501StuckThresholdTicks"/> loop iterations, a random legal step clears “red block” / one-line stalls before replanning. Same threshold while <b>map 506</b> is outside the configured grind rectangle (spawn can be far from a small rect).
    /// 505→501 warp often drops on <see cref="MapExitWarpTx"/>,<see cref="MapExitWarpTy"/> (77,5); (77,4) north is solid — first-tick resync must not hard-code <see cref="GameDirection.Up"/>.
    /// <b>Map 501 grass</b> grind stops when <b>any</b> party member is fainted (<see cref="GameClient.PartyHasAnyFainted"/>) <b>or</b> <b>any living</b> member has no usable PP on listed moves (<see cref="GameClient.PartyHasAnyLivingMemberWithoutUsableMovePp"/>). Corridor / heal interior / <see cref="MapRoute506"/> use the same <b>any faint</b> rule for nurse pathing (plus lead / any-slot PP as coded). Finale target: east nurse <see cref="FinaleFirstSlotFaintHealTx"/>,<see cref="FinaleFirstSlotFaintHealTy"/> unless the trip is <b>bench-only faints</b> (any faint on bench and first slot still alive) — then <see cref="MapExitWarpTx"/>,<see cref="MapExitWarpTy"/>. Wire0 PP unknown still uses 2-tick confirm → exit warp.
    /// </summary>
    public static class PboNurseGrindRoutine
    {
        /// <summary>
        /// Optional comma-separated usernames from env <c>PBO_HEAL505_TO506_ACCOUNTS</c> — those logins use
        /// heal → 505 → 506 even when the Map tab passes <c>heal505_event</c> (<c>routeEventDungeon502Chain</c>).
        /// </summary>
        private static string[] _heal505To506Accounts;

        private static bool AccountDefaultsToHeal505To506Route(GameClient g)
        {
            string u = g.ConnectedUsername;
            if (string.IsNullOrEmpty(u))
                return false;
            string[] list = _heal505To506Accounts;
            if (list == null)
            {
                string raw = Environment.GetEnvironmentVariable("PBO_HEAL505_TO506_ACCOUNTS");
                if (string.IsNullOrWhiteSpace(raw))
                {
                    _heal505To506Accounts = Array.Empty<string>();
                    return false;
                }
                list = raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < list.Length; i++)
                    list[i] = list[i].Trim();
                _heal505To506Accounts = list;
            }
            for (int i = 0; i < list.Length; i++)
            {
                if (u.Equals(list[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public const int MapHealInterior = 5050001;
        public const int MapCorridor = 505;
        public const int MapGrass = 501;
        public const int MapRoute506 = 506;

        /// <summary>Event / instance map — nurse-route logic does not apply; grind a fixed tile line only.</summary>
        public const int MapEventInstance1000001 = 1000001;
        public const int MapEventInstance1000010 = 1000010;
        public const int MapEventInstance1000002 = 1000002;
        /// <summary>Event / instance map — when no heal trip, path to <see cref="Map1000005NoHealTargetTx"/>,<see cref="Map1000005NoHealTargetTy"/>.</summary>
        public const int MapEventInstance1000005 = 1000005;
        public const int Map1000001GrindX1 = 29;
        public const int Map1000001GrindY1 = 25;
        public const int Map1000001GrindX2 = 30;
        public const int Map1000001GrindY2 = 25;

        /// <summary>Event dungeon hall maps after grass 501 — map 502 uses .blaze red collision; map 503 relaxes <c>CollisionMain</c> when <see cref="GameClient.RelaxedCollisionEventDungeon502503"/>.</summary>
        public const int MapEventHall502 = 502;
        public const int MapEventHall503 = 503;
        /// <summary>Interior reached from map 503 warp (<c>503.blaze</c> warp tile ~21,16 → spawn ~15,27).</summary>
        public const int MapEventInterior5030001 = 5030001;

        /// <summary>On map 501, walk here then warp to <see cref="MapEventHall502"/> (event route preset).</summary>
        public const int EventRoute501GateTx = 0;
        public const int EventRoute501GateTy = 16;
        /// <summary>On map 502, navigation target before warping to <see cref="MapEventHall503"/> when <b>not</b> on heal/PP trip. Steps never target (32,17)/(33,17) — <see cref="GameClient.Map502AvoidStepTx1"/>.</summary>
        public const int EventRoute502TargetTx = 16;
        public const int EventRoute502TargetTy = 7;
        /// <summary>On map 502 heal trip only: if east of this X, path here first (interior waypoint — <b>not</b> a warp tile); then path to <see cref="EventRoute502TargetTx"/>,<see cref="EventRoute502TargetTy"/> for the real 502→503 warp bump. Avoids column 40 (return warp to 501) and avoids “at target” bump oscillation on this tile.</summary>
        public const int EventRoute502HealTripTargetTx = 36;
        public const int EventRoute502HealTripTargetTy = 16;
        /// <summary>On map 503, NPC access dialog tile (Yes/No warp to <see cref="MapEventInstance1000001"/>) when <b>not</b> on heal trip.</summary>
        public const int EventRoute503AccessDialogTx = 37;
        public const int EventRoute503AccessDialogTy = 33;
        /// <summary>On map 503, access tile while heal trip is active.</summary>
        public const int EventRoute503HealTripAccessDialogTx = 33;
        public const int EventRoute503HealTripAccessDialogTy = 46;
        /// <summary>On <see cref="MapEventInstance1000001"/> heal-trip: NPC position for nurse interaction.</summary>
        public const int Map1000001EventHealTripNpcTx = 36;
        public const int Map1000001EventHealTripNpcTy = 18;
        /// <summary>Primary nurse stand tile on 1000001 (interact Right toward NPC 36,18).</summary>
        public const int Map1000001EventHealTripInteractStandTx = 35;
        public const int Map1000001EventHealTripInteractStandTy = 18;
        /// <summary>Secondary nurse stand tile on 1000001 (interact Up toward NPC 36,18).</summary>
        public const int Map1000001EventHealTripInteractStand2Tx = 36;
        public const int Map1000001EventHealTripInteractStand2Ty = 19;
        public const int Map1000010NoHealTargetTx = 5;
        public const int Map1000010NoHealTargetTy = 9;
        public const int Map1000002NoHealTargetTx = 87;
        public const int Map1000002NoHealTargetTy = 36;
        public const int Map1000005NoHealTargetTx = 5;
        public const int Map1000005NoHealTargetTy = 8;
        /// <summary>While holding this tile, repeat NPC tap + <see cref="GameClient.SendYesNoHelp"/> at most this often (ms) — same as Map UI “NPC Yes” fallback on map 503.</summary>
        public const int EventRoute503AccessNpcTapIntervalMs = 1100;
        public const int EventRouteSyncEveryNSteps = 5;

        /// <summary>On <see cref="MapEventInstance1000001"/>, when player is <b>outside</b> the configured grind rect: if tile stays within <see cref="Map1000001StuckJitterManhattan"/> of the anchor this many ticks, run optional stuck-relogin (pathing to rect / warp desync). Ignored while inside the grind rect.</summary>
        public const int Map1000001StuckReloginAfterUnchangedTicks = 10;
        /// <summary>Outside grind rect on 1000001: also relogin after this many seconds in the jitter neighborhood (1-tile ping-pong).</summary>
        public const int Map1000001StuckReloginWallClockSeconds = 90;
        /// <summary>Manhattan distance from stuck anchor still counts as “no escape” (e.g. 45↔46 from desync = 1).</summary>
        public const int Map1000001StuckJitterManhattan = 2;
        /// <summary>Map <see cref="MapEventInstance1000001"/> — tile box (~48,30 / 46,32) where extended game-Down can repeat with no position change; after this many unchanged ticks, send 2× <see cref="GameClient.TriggerSyncMovementNow"/> Down then <see cref="RunAsync"/> stuck relogin if still stuck.</summary>
        public const int Map1000001HotspotDownRecoveryMinTx = 46, Map1000001HotspotDownRecoveryMaxTx = 48;
        public const int Map1000001HotspotDownRecoveryMinTy = 30, Map1000001HotspotDownRecoveryMaxTy = 32;
        public const int Map1000001HotspotDownRecoveryUnchangedTicks = 4;

        public static bool IsMap1000001HotspotDownRecoveryTile(int tx, int ty)
        {
            return tx >= Map1000001HotspotDownRecoveryMinTx && tx <= Map1000001HotspotDownRecoveryMaxTx
                && ty >= Map1000001HotspotDownRecoveryMinTy && ty <= Map1000001HotspotDownRecoveryMaxTy;
        }
        /// <summary>Map <see cref="MapGrass"/> — stuck-relogin tick and wall-clock thresholds are <b>3×</b> <see cref="Map1000001StuckReloginAfterUnchangedTicks"/> / <see cref="Map1000001StuckReloginWallClockSeconds"/> so 501 is more tolerant than 1000001.</summary>
        public const int Map501StuckReloginAfterUnchangedTicks = Map1000001StuckReloginAfterUnchangedTicks * 3;
        public const int Map501StuckReloginWallClockSeconds = Map1000001StuckReloginWallClockSeconds * 3;
        public const int Map501StuckJitterManhattan = 2;
        /// <summary>Legacy warp tile to <see cref="MapEventInterior5030001"/> (<c>503.blaze</c> ~21,16) — not the heal505_event primary path.</summary>
        public const int EventRoute503WarpTx = 21;
        public const int EventRoute503WarpTy = 16;
        /// <summary>Weak north bias on <see cref="MapEventInterior5030001"/> after warp (refine if your build differs).</summary>
        public const int EventRoute5030001NorthHintTx = 15;
        public const int EventRoute5030001NorthHintTy = 10;

        /// <summary>506 — heal/PP trip anchor; extended <see cref="GameDirection.Up"/> from here warps toward corridor <see cref="MapCorridor"/>.</summary>
        public const int Map506HealCorridorTx = 24;
        public const int Map506HealCorridorTy = 36;

        public const int HealAnchorTx = 12;
        public const int HealAnchorTy = 16;
        public const int HealExitWhenWire0FullTx = 12;
        public const int HealExitWhenWire0FullTy = 26;

        /// <summary>5050001 — first party slot 0 HP: walk to nurse/heal (move north from deep rows e.g. 25).</summary>
        public const int HealInteriorFaintNurseTx = 12;
        public const int HealInteriorFaintNurseTy = 17;

        /// <summary>5050001 — bot ticks stuck at <see cref="HealAnchorTx"/>,<see cref="HealAnchorTy"/> while still needing nurse — step Down a few times then re-path.</summary>
        public const int HealInterior505AnchorStuckRecoveryTicks = 6;
        /// <summary>5050001 — bot ticks on nurse tile with heal still needed before Down nudge (see session: extended sync same-tile relogin at anchor).</summary>
        public const int HealInterior505NurseNoHealRecoveryTicks = 8;
        /// <summary>5050001 — Down steps for nurse / anchor stuck recovery (then path Up back to nurse).</summary>
        public const int HealInterior505StuckDownNudgeSteps = 3;

        public const int MapExitWarpTx = 77;
        public const int MapExitWarpTy = 5;

        /// <summary>501 — first party slot fainted: walk here for heal / nurse (not the same as <see cref="MapExitWarpTy"/> PP-parse fallback).</summary>
        public const int FinaleFirstSlotFaintHealTx = 80;
        public const int FinaleFirstSlotFaintHealTy = 6;

        /// <summary>501 east-nurse finale: column for scripted detour (e.g. at 51,6 — avoid red east on row 6).</summary>
        public const int Map501FinaleDetourColX = 51;
        /// <summary>On <see cref="Map501FinaleDetourColX"/>, from this Y inclusive step <see cref="GameDirection.Down"/> until <see cref="Map501FinaleDetourRowY"/>.</summary>
        public const int Map501FinaleDetourColMinY = 6;
        /// <summary>501 east-nurse finale: after column descent, step <see cref="GameDirection.Right"/> on this row through <see cref="Map501FinaleDetourEndX"/>.</summary>
        public const int Map501FinaleDetourRowY = 12;
        public const int Map501FinaleDetourEndX = 60;
        /// <summary>501 east-nurse finale: above <see cref="Map501FinaleDetourRowY"/> — step Down to row 12 (east to <see cref="GameClient.Map501AvoidStepTx2"/>,<see cref="GameClient.Map501AvoidStepTy2"/> is red).</summary>
        public const int Map501FinaleDetourAlignDownTx = 58;
        public const int Map501FinaleDetourAlignDownFromY = 11;

        public const int CorridorPpEnoughTx = 0;
        public const int CorridorPpEnoughTy = 9;

        public const int CorridorPpDetourTx = 14;
        public const int CorridorPpDetourTy = 7;

        /// <summary>Map 505 tile toward healer / map 501 when any party member is fainted.</summary>
        public const int CorridorHealerApproachTx = 14;
        public const int CorridorHealerApproachTy = 5;

        public const int CorridorWestClearTileY = 8;

        public const int CorridorEastBandMinX = 12;

        /// <summary>501 grass / 506 approach-to-grind-rect: if tile unchanged <b>or</b> L1 distance to the rect does not improve for this many bot ticks (~<see cref="RunAsync"/> delays), force a random legal step before A*/greedy (506 catches east/west ping-pong).</summary>
        public const int Grass501StuckThresholdTicks = 5;
        public const int Corridor505HardLoopThresholdTicks = 10;
        /// <summary>After this many stuck ticks / warp-row attempts, extended sync then wait (ms) before resuming.</summary>
        public const int Corridor505HardLoopPauseMs = 10000;

        /// <summary>505 / 501 / heal interior: if <see cref="GameClient.GetPlayerTileX"/>/<c>Y</c> are unchanged for this many seconds, send extended map+sync (see <see cref="GameClient.TriggerSyncMovementNow"/>).</summary>
        public const int NurseGrindWallStuckResyncSeconds = 15;
        /// <summary>On <see cref="MapRoute506"/>, wall-stuck extended sync uses <b>3×</b> <see cref="NurseGrindWallStuckResyncSeconds"/> so heal-trip / approach tiles do not spam resync.</summary>
        public const int NurseGrindWallStuckResyncSecondsMap506 = NurseGrindWallStuckResyncSeconds * 3;

        public static void BuildRectPerimeter(int x1, int y1, int x2, int y2, out int[] xs, out int[] ys)
        {
            int minX = x1 < x2 ? x1 : x2;
            int maxX = x1 < x2 ? x2 : x1;
            int minY = y1 < y2 ? y1 : y2;
            int maxY = y1 < y2 ? y2 : y1;

            if (minX == maxX && minY == maxY)
            {
                xs = new[] { minX };
                ys = new[] { minY };
                return;
            }
            if (minX == maxX)
            {
                xs = new[] { minX, minX };
                ys = new[] { minY, maxY };
                return;
            }
            if (minY == maxY)
            {
                xs = new[] { minX, maxX };
                ys = new[] { minY, minY };
                return;
            }
            xs = new[] { minX, maxX, maxX, minX };
            ys = new[] { minY, minY, maxY, maxY };
        }

        public static async Task RunAsync(
            GameClient g,
            int delayMs,
            CancellationToken ct,
            int grindRectX1,
            int grindRectY1,
            int grindRectX2,
            int grindRectY2,
            int grindRectSyncEveryNSteps,
            int healTripMinFaintedCount = 1,
            Action<string> log = null,
            Action onCompleted = null,
            Random pathfindingRandom = null,
            Func<Task> map1000001StuckReloginAsync = null,
            bool routeTo506 = false,
            bool routeEventDungeon502Chain = false)
        {
            void L(string msg)
            {
                if (log != null) log(msg);
                else System.Diagnostics.Debug.WriteLine("[PboNurseGrind] " + msg);
            }

            delayMs = Math.Max(50, delayMs);
            _ = grindRectSyncEveryNSteps; // legacy API; rect periodic map+sync removed (use GameClient.ExtendedMapSyncMovementEnabled if needed).
            healTripMinFaintedCount = healTripMinFaintedCount < 1 ? 1 : (healTripMinFaintedCount > 6 ? 6 : healTripMinFaintedCount);
            if (AccountDefaultsToHeal505To506Route(g))
            {
                routeEventDungeon502Chain = false;
                routeTo506 = true;
                L("Account '" + g.ConnectedUsername + "' → nurse route heal→505→506 (502/503/1000001 event chain off)");
            }
            else if (routeEventDungeon502Chain)
                routeTo506 = false;

            // Heal trip (HP/PP) for 505 / 5050001 / 506: count party members that are fainted or alive with no usable PP; heal when count ≥ healTripMinFaintedCount.
            bool FaintNeedsHealTrip()
                => g.GetPartyFaintOrNoPpCountForHeal() >= healTripMinFaintedCount;

            // PP-only recovery: lead has parsed moves and zero usable PP (Struggle scenario).
            bool LeadNeedsPpRecovery()
                => g.LeadHasParsedMoves() && !g.LeadHasAnyUsableMovePp();

            // Map 501: grind stops when faint-or-no-PP count ≥ healTripMinFaintedCount (HP 0 or all listed moves at 0 PP).
            bool Recovery501StopGrinding()
                => g.GetPartyFaintOrNoPpCountForHeal() >= healTripMinFaintedCount;

            // true → east nurse (80,6); false → exit warp (77,5) for bench-only faint trip (lead alive).
            bool Finale501UseEastNurse()
                => !(g.PartyHasAnyFainted() && !g.IsFirstPartySlotFainted());

            BuildRectPerimeter(grindRectX1, grindRectY1, grindRectX2, grindRectY2, out int[] grassRectX, out int[] grassRectY);
            int grindMinX = grindRectX1 < grindRectX2 ? grindRectX1 : grindRectX2;
            int grindMaxX = grindRectX1 > grindRectX2 ? grindRectX1 : grindRectX2;
            int grindMinY = grindRectY1 < grindRectY2 ? grindRectY1 : grindRectY2;
            int grindMaxY = grindRectY1 > grindRectY2 ? grindRectY1 : grindRectY2;
            int grindUnstickMinX = grindMinX - 2;
            int grindUnstickMaxX = grindMaxX + 2;
            int grindUnstickMinY = grindMinY - 2;
            int grindUnstickMaxY = grindMaxY + 2;

            PboPathfinding pathfinding = pathfindingRandom != null ? new PboPathfinding(g, pathfindingRandom) : null;

            int lastMap = -1;
            bool grass501EntrySynced = false;
            bool grassGrinding = false;
            bool grassFinale = false;
            bool grassFinaleFirstSlotFaintHeal = false;
            bool grassFinaleSynced = false;
            // Event route: once we've been on 1000001, stop auto-pathing to 501 gate or 501↔502 return warps loop forever.
            bool routeEventDungeon502ChainReached1000001 = false;
            bool healVerticalToggle = false;
            int heal505InteriorAnchorApproachTicks = 0;
            int heal505InteriorNurseNoHealTicks = 0;
            int grassRectIndex = 0;
            int wire0PpUnknownConfirmTicks = 0;
            bool corridor505DetourWaitLogged = false;
            bool corridor505EnoughWaitLogged = false;
            bool corridor505HealerApproachWaitLogged = false;
            bool corridor505ExitWestSynced = false;
            bool corridor505EntrySouthAlignPending = false;
            bool healFullExitWarpStepSent = false;
            int corridor505PrevTx = int.MinValue;
            int corridor505PrevTy = int.MinValue;
            int corridor505StationaryTicks = 0;
            // 505→506 warp row: ticks while on (21–23,0) — stationary counter fails if y oscillates 0↔1.
            int corridor505WarpRowConsecutiveTicks = 0;
            int grass501PrevTx = int.MinValue;
            int grass501PrevTy = int.MinValue;
            int grass501StationaryTicks = 0;
            int route506ApproachPrevTx = int.MinValue;
            int route506ApproachPrevTy = int.MinValue;
            int route506ApproachPrevPrevTx = int.MinValue;
            int route506ApproachPrevPrevTy = int.MinValue;
            int route506ApproachTwoTileOscillationTicks = 0;
            int route506ApproachStationaryTicks = 0;
            int route506RoamPrevTx = int.MinValue;
            int route506RoamPrevTy = int.MinValue;
            int route506RoamStationaryTicks = 0;
            // Best L1 distance to closest point on grind rect while approaching 506; detects E/W oscillation with no net progress.
            int route506ApproachBestManhattan = int.MaxValue;
            int route506ApproachNoManhattanProgressTicks = 0;
            bool routineNurseWallStuckInitialized = false;
            int routineNurseWallStuckTx = int.MinValue;
            int routineNurseWallStuckTy = int.MinValue;
            DateTime routineNurseWallStuckSinceUtc = DateTime.UtcNow;
            DateTime route503AccessLastNpcTapUtc = DateTime.MinValue;
            DateTime map1000001HealTripNpcTapUtc = DateTime.MinValue;
            DateTime map1000001HealResyncLeftUtc = DateTime.MinValue;
            DateTime map1000001HealReconnectUtc = DateTime.MinValue;
            DateTime map1000001HealStandIdleSinceUtc = DateTime.MinValue;
            int map1000001HealReconnectAttempts = 0;
            int map1000001HealNoPromptCycles = 0;
            int map1000001HealNoPromptQuickRetries = 0;
            bool map1000001PreferStand1 = false; // false => prefer (36,19), true => prefer (35,18)
            int map1000001HealApproachPrevTx = int.MinValue;
            int map1000001HealApproachPrevTy = int.MinValue;
            DateTime map1000001HealApproachStuckSinceUtc = DateTime.MinValue;
            int map1000001HealIdlePrevTx = int.MinValue;
            int map1000001HealIdlePrevTy = int.MinValue;
            DateTime map1000001HealIdleSinceUtc = DateTime.MinValue;
            int map1000001StuckUnchangedTicks = 0;
            int map1000001StuckAnchorTx = int.MinValue;
            int map1000001StuckAnchorTy = int.MinValue;
            DateTime map1000001StuckRegionSinceUtc = DateTime.MinValue;
            int map501StuckUnchangedTicks = 0;
            int map501StuckAnchorTx = int.MinValue;
            int map501StuckAnchorTy = int.MinValue;
            DateTime map501StuckRegionSinceUtc = DateTime.MinValue;
            int map1000001HotspotPrevTx = int.MinValue;
            int map1000001HotspotPrevTy = int.MinValue;
            int map1000001HotspotUnchangedTicks = 0;
            int map1000001HotspotDownRecoverTx = int.MinValue;
            int map1000001HotspotDownRecoverTy = int.MinValue;
            int map1000001HotspotDownsSent = 0;
            int map1000001CornerEscapeStep = 0;
            int map1000001CornerEscapeCycles = 0;
            DateTime map1000001CornerEscapeLastMoveUtc = DateTime.MinValue;
            DateTime map1000001CornerEscapeLastRelogUtc = DateTime.MinValue;
            int initialMovementSyncEveryNSteps = g.MovementSyncEveryNSteps;
            bool initialExtendedMapSyncMovementEnabled = g.ExtendedMapSyncMovementEnabled;

            try
            {
                while (!ct.IsCancellationRequested && g != null && g.IsLoggedIn)
                {
                    int tickDelayMs = delayMs;
                    if (g.CurrentMapId == MapEventInstance1000001)
                    {
                        int p = g.Party.Count;
                        int notUsable = g.GetPartyFaintOrNoPpCountForHeal();
                        int fainted = g.GetPartyFaintedCount();
                        bool preTickHealTrip1000001 = p >= 2 && (notUsable >= p - 1 || fainted >= p - 1);
                        if (preTickHealTrip1000001 && tickDelayMs < 500)
                            tickDelayMs = 500;
                    }
                    await Task.Delay(tickDelayMs, ct).ConfigureAwait(false);

                    // Drop stale PrepareNext* flags so a one-off UI sync / reconnect artifact cannot force map+sync on every step.
                    g.CancelPendingMovementExtendedOverride();

                    if (g.IsInBattle)
                        continue;

                    int m = g.CurrentMapId;
                    int tx = g.GetPlayerTileX();
                    int ty = g.GetPlayerTileY();
                    if (m != MapHealInterior)
                    {
                        heal505InteriorAnchorApproachTicks = 0;
                        heal505InteriorNurseNoHealTicks = 0;
                    }
                    int wantedSyncSteps = (m == MapGrass || m == MapEventHall502 || m == MapEventHall503 || m == MapRoute506)
                        ? EventRouteSyncEveryNSteps
                        : initialMovementSyncEveryNSteps;
                    if (g.MovementSyncEveryNSteps != wantedSyncSteps)
                        g.MovementSyncEveryNSteps = wantedSyncSteps;

                    if (m != MapEventInstance1000001)
                    {
                        map1000001StuckUnchangedTicks = 0;
                        map1000001StuckAnchorTx = int.MinValue;
                        map1000001StuckAnchorTy = int.MinValue;
                        map1000001StuckRegionSinceUtc = DateTime.MinValue;
                        map1000001HealTripNpcTapUtc = DateTime.MinValue;
                        map1000001HotspotPrevTx = int.MinValue;
                        map1000001HotspotPrevTy = int.MinValue;
                        map1000001HotspotUnchangedTicks = 0;
                        map1000001HotspotDownRecoverTx = int.MinValue;
                        map1000001HotspotDownRecoverTy = int.MinValue;
                        map1000001HotspotDownsSent = 0;
                    }

                    if (m != MapGrass)
                    {
                        map501StuckUnchangedTicks = 0;
                        map501StuckAnchorTx = int.MinValue;
                        map501StuckAnchorTy = int.MinValue;
                        map501StuckRegionSinceUtc = DateTime.MinValue;
                    }

                    if (m != lastMap)
                    {
                        if (lastMap == MapHealInterior)
                            healFullExitWarpStepSent = false;
                        if (m == MapCorridor)
                        {
                            corridor505DetourWaitLogged = false;
                            corridor505EnoughWaitLogged = false;
                            corridor505HealerApproachWaitLogged = false;
                            corridor505ExitWestSynced = false;
                            corridor505EntrySouthAlignPending = true;
                            corridor505PrevTx = int.MinValue;
                            corridor505PrevTy = int.MinValue;
                            corridor505StationaryTicks = 0;
                            corridor505WarpRowConsecutiveTicks = 0;
                        }
                        if (m == MapGrass && lastMap != MapGrass)
                        {
                            grass501EntrySynced = false;
                            grassGrinding = false;
                            grassFinale = false;
                            grassFinaleFirstSlotFaintHeal = false;
                            grassFinaleSynced = false;
                            grassRectIndex = 0;
                            wire0PpUnknownConfirmTicks = 0;
                            grass501PrevTx = int.MinValue;
                            grass501PrevTy = int.MinValue;
                            grass501StationaryTicks = 0;
                        }
                        if (m == MapRoute506 && lastMap != MapRoute506)
                        {
                            route506ApproachPrevTx = int.MinValue;
                            route506ApproachPrevTy = int.MinValue;
                            route506ApproachPrevPrevTx = int.MinValue;
                            route506ApproachPrevPrevTy = int.MinValue;
                            route506ApproachTwoTileOscillationTicks = 0;
                            route506ApproachStationaryTicks = 0;
                            route506RoamPrevTx = int.MinValue;
                            route506RoamPrevTy = int.MinValue;
                            route506RoamStationaryTicks = 0;
                            route506ApproachBestManhattan = int.MaxValue;
                            route506ApproachNoManhattanProgressTicks = 0;
                        }
                        routineNurseWallStuckInitialized = false;
                        lastMap = m;
                    }

                    // Event hall / instance: any faint (or lead PP crisis) forces heal routing even when healTripMinFaintedCount is
                    // higher than faint count (e.g. UI "6" with 5 fainted) — otherwise spawn on 1000001 outside grind rect trips
                    // stuck-relogin every ~10 ticks while never pathing to the nurse tile.
                    bool onEventDungeonForHealRouting = routeEventDungeon502Chain
                        && (m == MapEventHall502 || m == MapEventHall503 || m == MapEventInterior5030001 || m == MapEventInstance1000001);
                    bool event502503HealTrip = routeEventDungeon502Chain && (FaintNeedsHealTrip() || LeadNeedsPpRecovery()
                        || (onEventDungeonForHealRouting && g.PartyHasAnyFainted()));
                    int partyN1000001 = g.Party.Count;
                    int notUsable1000001 = g.GetPartyFaintOrNoPpCountForHeal();
                    int fainted1000001 = g.GetPartyFaintedCount();
                    // Map 1000001 strict heal rule: only heal when not-usable/fainted >= teamSize-1.
                    bool healTripActive1000001 = partyN1000001 >= 2
                        && (notUsable1000001 >= partyN1000001 - 1 || fainted1000001 >= partyN1000001 - 1);
                    // Do not require event-route latch here; on reconnect/login directly into 1000001
                    // we still must heal when strict team-1 condition is met.
                    bool heal1000001NurseOrRope = m == MapEventInstance1000001 && healTripActive1000001;
                    bool at503EventAccessHold = routeEventDungeon502Chain && m == MapEventHall503
                        && ((event502503HealTrip && tx == EventRoute503HealTripAccessDialogTx && ty == EventRoute503HealTripAccessDialogTy)
                            || (!event502503HealTrip && tx == EventRoute503AccessDialogTx && ty == EventRoute503AccessDialogTy));
                    bool at1000001EventHealNpcHold = m == MapEventInstance1000001
                        && heal1000001NurseOrRope
                        && ((tx == Map1000001EventHealTripInteractStandTx && ty == Map1000001EventHealTripInteractStandTy)
                            || (tx == Map1000001EventHealTripInteractStand2Tx && ty == Map1000001EventHealTripInteractStand2Ty));
                    bool atEventNurseNpcHoldTile = at503EventAccessHold || at1000001EventHealNpcHold;
                    bool eventDungeonMaps = routeEventDungeon502Chain &&
                        (m == MapEventHall502 || m == MapEventHall503 || m == MapEventInterior5030001);
                    // 5050001: while we still need the nurse, do not hammer TriggerSyncMovementNow on (12,16)/(12,17) — it
                    // fights NPC interaction and trips GameClient extended-sync same-tile relogin.
                    bool needs505InteriorHeal = m == MapHealInterior && (FaintNeedsHealTrip() || LeadNeedsPpRecovery());
                    bool at505HealInteriorNoResyncTile = needs505InteriorHeal
                        && ((tx == HealAnchorTx && ty == HealAnchorTy)
                            || (tx == HealInteriorFaintNurseTx && ty == HealInteriorFaintNurseTy));
                    // Do not resync-move on 503 / 1000001 heal-NPC hold tiles — TriggerSyncMovementNow would wander off.
                    if (!atEventNurseNpcHoldTile && !at505HealInteriorNoResyncTile && (m == MapHealInterior || m == MapCorridor || m == MapGrass || m == MapRoute506 || m == MapEventInstance1000001 || m == MapEventInstance1000005 || eventDungeonMaps))
                    {
                        int wallStuckResyncSec = m == MapRoute506 ? NurseGrindWallStuckResyncSecondsMap506 : NurseGrindWallStuckResyncSeconds;
                        if (!routineNurseWallStuckInitialized || tx != routineNurseWallStuckTx || ty != routineNurseWallStuckTy)
                        {
                            routineNurseWallStuckTx = tx;
                            routineNurseWallStuckTy = ty;
                            routineNurseWallStuckSinceUtc = DateTime.UtcNow;
                            routineNurseWallStuckInitialized = true;
                        }
                        else if ((DateTime.UtcNow - routineNurseWallStuckSinceUtc).TotalSeconds >= wallStuckResyncSec)
                        {
                            L("map " + m + " → tile (" + tx + "," + ty + ") unchanged ≥" + wallStuckResyncSec + "s — extended sync (TriggerSyncMovementNow Up)");
                            g.TriggerSyncMovementNow(GameDirection.Up);
                            routineNurseWallStuckSinceUtc = DateTime.UtcNow;
                        }
                    }
                    else if (!atEventNurseNpcHoldTile)
                        routineNurseWallStuckInitialized = false;

                    if (m == MapHealInterior)
                    {
                        bool faintHealTrip = FaintNeedsHealTrip();
                        bool ppCrisis = LeadNeedsPpRecovery();
                        bool nurseTrip = faintHealTrip || ppCrisis;
                        bool firstSlotFaint = g.IsFirstPartySlotFainted();
                        bool ppAllFull = g.IsLeadAllListedMovesPpFull();
#if DEBUG
                        L($"[DBG] map={m} heal_interior pos=({tx},{ty}) faintHealTrip={faintHealTrip} ppCrisis(noUsablePp)={ppCrisis} nurseTrip={nurseTrip} firstSlotFaint={firstSlotFaint} faintedCount={g.GetPartyFaintedCount()}/{healTripMinFaintedCount} allMovesPpFull={ppAllFull} atFaintNurse={tx == HealInteriorFaintNurseTx && ty == HealInteriorFaintNurseTy} atAnchor={tx == HealAnchorTx && ty == HealAnchorTy} atExitCell={tx == HealExitWhenWire0FullTx && ty == HealExitWhenWire0FullTy}");
#endif

                        if (!nurseTrip)
                        {
                            heal505InteriorAnchorApproachTicks = 0;
                            heal505InteriorNurseNoHealTicks = 0;
                        }

                        if (nurseTrip)
                        {
                            healFullExitWarpStepSent = false;
                            if (tx != HealInteriorFaintNurseTx || ty != HealInteriorFaintNurseTy)
                                heal505InteriorNurseNoHealTicks = 0;

                            if (tx == HealAnchorTx && ty == HealAnchorTy)
                            {
                                heal505InteriorAnchorApproachTicks++;
                                if (heal505InteriorAnchorApproachTicks >= HealInterior505AnchorStuckRecoveryTicks)
                                {
                                    heal505InteriorAnchorApproachTicks = 0;
                                    L("5050001 → stuck at anchor (" + HealAnchorTx + "," + HealAnchorTy + ") while needing nurse — Down x" + HealInterior505StuckDownNudgeSteps + " then re-approach");
                                    for (int i = 0; i < HealInterior505StuckDownNudgeSteps; i++)
                                    {
                                        g.SendMovement(GameDirection.Down);
                                        await Task.Delay(Math.Max(100, tickDelayMs / 3), ct).ConfigureAwait(false);
                                    }
                                    continue;
                                }
                            }
                            else
                                heal505InteriorAnchorApproachTicks = 0;

                            if (tx != HealInteriorFaintNurseTx || ty != HealInteriorFaintNurseTy)
                            {
                                StepToward(g, pathfinding, HealInteriorFaintNurseTx, HealInteriorFaintNurseTy, false);
                                string why = faintHealTrip && ppCrisis
                                    ? ("fainted " + g.GetPartyFaintedCount() + "/" + healTripMinFaintedCount + " + no usable PP")
                                    : (faintHealTrip
                                        ? ("fainted " + g.GetPartyFaintedCount() + "/" + healTripMinFaintedCount)
                                        : "no usable move PP on lead");
                                L("5050001 → nurse trip (" + why + ") — toward (" + HealInteriorFaintNurseTx + "," + HealInteriorFaintNurseTy + ") from (" + tx + "," + ty + ")");
                            }
                            else
                            {
                                heal505InteriorAnchorApproachTicks = 0;
                                _ = g.TrySendNpcInteractionMovementTap(GameDirection.Up, EventRoute503AccessNpcTapIntervalMs, bypassCooldown: false)
                                    || g.TrySendNpcInteractionMovementTap(GameDirection.Up, 0, bypassCooldown: true);
                                heal505InteriorNurseNoHealTicks++;
                                if (heal505InteriorNurseNoHealTicks >= HealInterior505NurseNoHealRecoveryTicks)
                                {
                                    heal505InteriorNurseNoHealTicks = 0;
                                    L("5050001 → nurse tile no Heal_Team after " + HealInterior505NurseNoHealRecoveryTicks + " ticks — Down x" + HealInterior505StuckDownNudgeSteps + " then re-approach Up");
                                    for (int i = 0; i < HealInterior505StuckDownNudgeSteps; i++)
                                    {
                                        g.SendMovement(GameDirection.Down);
                                        await Task.Delay(Math.Max(100, tickDelayMs / 3), ct).ConfigureAwait(false);
                                    }
                                    g.PrepareNextMovementWithImmediateMapSync();
                                    g.SendMovement(GameDirection.Up);
                                }
                            }
                        }
                        else if (ppAllFull)
                        {
                            if (tx != HealExitWhenWire0FullTx || ty != HealExitWhenWire0FullTy)
                            {
                                healFullExitWarpStepSent = false;
                                StepToward(g, pathfinding, HealExitWhenWire0FullTx, HealExitWhenWire0FullTy, false);
                                L("5050001 → all moves PP full → toward (" + HealExitWhenWire0FullTx + "," + HealExitWhenWire0FullTy + ") for map 505");
                            }
                            else if (!healFullExitWarpStepSent)
                            {
                                g.SendMovement(GameDirection.Down);
                                healFullExitWarpStepSent = true;
                                L("5050001 → step from exit tile (expect warp to 505)");
                            }
                        }
                        else
                        {
                            healFullExitWarpStepSent = false;
                            if (tx != HealAnchorTx || ty != HealAnchorTy)
                            {
                                StepToward(g, pathfinding, HealAnchorTx, HealAnchorTy, false);
                                L("5050001 → toward anchor (" + HealAnchorTx + "," + HealAnchorTy + ") from (" + tx + "," + ty + ")");
                            }
                            else
                            {
                                g.SendMovement(healVerticalToggle ? GameDirection.Up : GameDirection.Down);
                                healVerticalToggle = !healVerticalToggle;
                                L("5050001 → vertical warp toward 505");
                            }
                        }
                    }
                    else if (m == MapCorridor)
                    {
                        if (corridor505PrevTx == int.MinValue)
                        {
                            corridor505PrevTx = tx;
                            corridor505PrevTy = ty;
                            corridor505StationaryTicks = 0;
                        }
                        else if (tx == corridor505PrevTx && ty == corridor505PrevTy)
                            corridor505StationaryTicks++;
                        else
                        {
                            corridor505StationaryTicks = 0;
                            corridor505PrevTx = tx;
                            corridor505PrevTy = ty;
                        }

                        // Prevent infinite spam when the server rejects a move (tile unchanged).
                        // Common failure: trying to walk "off the map" near y=0, or collision not represented in .blaze.
                        if (corridor505StationaryTicks >= Grass501StuckThresholdTicks)
                        {
                            if (corridor505StationaryTicks >= Corridor505HardLoopThresholdTicks)
                            {
                                g.PrepareNextMovementWithImmediateMapSync();
                                g.SendMovement(GameDirection.Up);
                                L("505 → hard loop at (" + tx + "," + ty + ") for " + corridor505StationaryTicks
                                  + " ticks — extended sync + Up, pause " + Corridor505HardLoopPauseMs + "ms");
                                corridor505StationaryTicks = 0;
                                corridor505WarpRowConsecutiveTicks = 0;
                                await Task.Delay(Corridor505HardLoopPauseMs, ct).ConfigureAwait(false);
                                continue;
                            }

                            corridor505StationaryTicks = 0;
                            g.PrepareNextMovementWithImmediateMapSync();
                            bool escaped = false;
                            // When heading to 506 and stuck at the top-edge warp row, try Up first
                            // (extended sync + Up triggers the warp). Otherwise try Right/Down/Left.
                            GameDirection[] escapeDirs = (ty == 0 && tx >= 21 && tx <= 23 && routeTo506)
                                ? new[] { GameDirection.Up, GameDirection.Right, GameDirection.Left }
                                : new[] { GameDirection.Right, GameDirection.Down, GameDirection.Left };
                            foreach (GameDirection d in escapeDirs)
                            {
                                int nx = tx, ny = ty;
                                d.ApplyToCoords(ref nx, ref ny);
                                if (d != GameDirection.Up && g.LoadedBlazeMap != null && !g.IsWalkableStep(tx, ty, nx, ny))
                                    continue;
                                g.SendMovement(d);
                                L("505 → stuck at (" + tx + "," + ty + ") — extended sync + escape step " + d.ToLabel());
                                escaped = true;
                                break;
                            }
                            if (escaped)
                                continue;
                        }

                        bool faintHealTrip = FaintNeedsHealTrip();
                        bool firstSlotFaint = g.IsFirstPartySlotFainted();
                        bool ppEnough505 = g.LeadHasAnyUsableMovePp();
                        bool healFreshParty = !faintHealTrip && g.PartyAllLivingHpAtKnownMax() && g.IsLeadAllListedMovesPpFull();
                        bool entrySouthAlign = corridor505EntrySouthAlignPending && healFreshParty && ty < CorridorWestClearTileY;
                        string corridorBranch = faintHealTrip ? "healer_14_5" : (!ppEnough505 ? "pp_detour_14_7" : "grass_exit_0_9");
#if DEBUG
                        L($"[DBG] map={m} corridor pos=({tx},{ty}) branch={corridorBranch} entrySouthAlignPending={corridor505EntrySouthAlignPending} entryAlign={entrySouthAlign} healFreshParty={healFreshParty} faintHealTrip={faintHealTrip} firstSlotFaint={firstSlotFaint} faintedCount={g.GetPartyFaintedCount()}/{healTripMinFaintedCount} ppEnough={ppEnough505} parsedMoves={g.LeadHasParsedMoves()}");
#endif

                        // Route 505→506:
                        // - If we need a heal trip (faints) OR are out of usable PP, go to healer tile (14,8) on map 505.
                        // - Otherwise, head to the 506 entrance (22,0).
                        // This keeps the "heal trip" trigger identical to the 505→501 route, while
                        // letting the route selection control where we grind next.
                        if (routeTo506)
                        {
                            bool needHealOrNoPp = faintHealTrip || !ppEnough505;
                            if (needHealOrNoPp)
                            {
                                corridor505WarpRowConsecutiveTicks = 0;
                                // Use the same healer tile as the classic 505→501 route: (14,5).
                                int healTx = 14;
                                int healTy = 5;
                                StepToward505CorridorTarget(g, pathfinding, healTx, healTy, ref corridor505ExitWestSynced);
                                L("505 → route 505→506, heal/PP trip → toward healer (" + healTx + "," + healTy + ")");
                                continue;
                            }

                            // Otherwise, go to 506 entrance.
                            // At the warp tile (21-23, y=0), force extended-sync + Up so the server
                            // registers the map-edge press and transitions to map 506.
                            // Do NOT send Down here — that bounces the player to (21,1) and back,
                            // keeping the stuck counter at zero while making no warp progress.
                            if (ty == 0 && tx >= 21 && tx <= 23)
                            {
                                corridor505WarpRowConsecutiveTicks++;
                                if (corridor505WarpRowConsecutiveTicks >= Corridor505HardLoopThresholdTicks)
                                {
                                    L("505 → warp row (" + tx + "," + ty + ") " + corridor505WarpRowConsecutiveTicks
                                      + " ticks without leaving 505 — extended sync + Up, pause " + Corridor505HardLoopPauseMs + "ms");
                                    g.PrepareNextMovementWithImmediateMapSync();
                                    g.SendMovement(GameDirection.Up);
                                    corridor505WarpRowConsecutiveTicks = 0;
                                    await Task.Delay(Corridor505HardLoopPauseMs, ct).ConfigureAwait(false);
                                    continue;
                                }

                                g.PrepareNextMovementWithImmediateMapSync();
                                g.SendMovement(GameDirection.Up);
                                L("505 → at 506 warp entrance (" + tx + "," + ty + ") — extended sync + Up to trigger warp.");
                                continue;
                            }

                            corridor505WarpRowConsecutiveTicks = 0;
                            int targetTx = 21;
                            int targetTy = 0;
                            StepToward505CorridorTarget(g, pathfinding, targetTx, targetTy, ref corridor505ExitWestSynced);
                            L("505 → route 505→506, toward entrance (" + targetTx + "," + targetTy + ")");
                            continue;
                        }

                        if (entrySouthAlign)
                        {
                            corridor505ExitWestSynced = false;
                            g.SendMovement(GameDirection.Down);
                            L("505 → just entered, party healthy — Down until ty≥" + CorridorWestClearTileY + " (now ty=" + ty + ")");
                        }
                        else
                        {
                            if (corridor505EntrySouthAlignPending)
                            {
                                if (healFreshParty && ty >= CorridorWestClearTileY)
                                    corridor505EntrySouthAlignPending = false;
                                else if (!healFreshParty)
                                    corridor505EntrySouthAlignPending = false;
                            }

                            if (faintHealTrip)
                            {
                                corridor505DetourWaitLogged = false;
                                corridor505EnoughWaitLogged = false;
                                if (tx != CorridorHealerApproachTx || ty != CorridorHealerApproachTy)
                                {
                                    corridor505HealerApproachWaitLogged = false;
                                    StepToward505CorridorTarget(g, pathfinding, CorridorHealerApproachTx, CorridorHealerApproachTy, ref corridor505ExitWestSynced);
                                    L("505 → heal trip (fainted " + g.GetPartyFaintedCount() + "/" + healTripMinFaintedCount + ") → toward healer map approach (" + CorridorHealerApproachTx + "," + CorridorHealerApproachTy + ")");
                                }
                                else if (!corridor505HealerApproachWaitLogged)
                                {
                                    corridor505HealerApproachWaitLogged = true;
                                    L("505 → at healer approach (" + CorridorHealerApproachTx + "," + CorridorHealerApproachTy + ") — step or interact for nurse / map 501");
                                }
                            }
                            else if (!ppEnough505)
                            {
                                corridor505EnoughWaitLogged = false;
                                corridor505HealerApproachWaitLogged = false;
                                corridor505ExitWestSynced = false;
                                if (tx != CorridorPpDetourTx || ty != CorridorPpDetourTy)
                                {
                                    corridor505DetourWaitLogged = false;
                                    StepToward(g, pathfinding, CorridorPpDetourTx, CorridorPpDetourTy, false);
                                    L("505 → no usable move PP left → toward (" + CorridorPpDetourTx + "," + CorridorPpDetourTy + ")");
                                }
                                else if (!corridor505DetourWaitLogged)
                                {
                                    corridor505DetourWaitLogged = true;
                                    L("505 → at (" + CorridorPpDetourTx + "," + CorridorPpDetourTy + ") — restore PP, then route continues");
                                }
                            }
                            else
                            {
                                corridor505DetourWaitLogged = false;
                                corridor505HealerApproachWaitLogged = false;
                                if (tx != CorridorPpEnoughTx || ty != CorridorPpEnoughTy)
                                {
                                    corridor505EnoughWaitLogged = false;
                                    StepToward505CorridorTarget(g, pathfinding, CorridorPpEnoughTx, CorridorPpEnoughTy, ref corridor505ExitWestSynced);
                                    L("505 → usable move PP ok → toward grass exit (" + CorridorPpEnoughTx + "," + CorridorPpEnoughTy + ")");
                                }
                                else if (!corridor505EnoughWaitLogged)
                                {
                                    corridor505EnoughWaitLogged = true;
                                    L("505 → at (" + CorridorPpEnoughTx + "," + CorridorPpEnoughTy + ") — step or interact to map 501");
                                }
                            }
                        }
                    }
                    else if (m == MapGrass)
                    {
                        if (map1000001StuckReloginAsync != null)
                        {
                            DateTime now501Stuck = DateTime.UtcNow;
                            if (map501StuckAnchorTx == int.MinValue)
                            {
                                map501StuckAnchorTx = tx;
                                map501StuckAnchorTy = ty;
                                map501StuckRegionSinceUtc = now501Stuck;
                                map501StuckUnchangedTicks = 0;
                            }
                            else
                            {
                                int manh501 = Math.Abs(tx - map501StuckAnchorTx) + Math.Abs(ty - map501StuckAnchorTy);
                                if (manh501 > Map501StuckJitterManhattan)
                                {
                                    map501StuckAnchorTx = tx;
                                    map501StuckAnchorTy = ty;
                                    map501StuckRegionSinceUtc = now501Stuck;
                                    map501StuckUnchangedTicks = 0;
                                }
                                else
                                {
                                    map501StuckUnchangedTicks++;
                                    double wall501Sec = (now501Stuck - map501StuckRegionSinceUtc).TotalSeconds;
                                    bool tick501 = map501StuckUnchangedTicks >= Map501StuckReloginAfterUnchangedTicks;
                                    bool wall501Trip = wall501Sec >= Map501StuckReloginWallClockSeconds;
                                    if (tick501 || wall501Trip)
                                    {
                                        L("501 → near anchor (" + map501StuckAnchorTx + "," + map501StuckAnchorTy + ") pos=(" + tx + "," + ty
                                          + ") ticks=" + map501StuckUnchangedTicks + " wallClock=" + (int)wall501Sec + "s — stuck recovery (relogin)");
                                        map501StuckUnchangedTicks = 0;
                                        map501StuckAnchorTx = int.MinValue;
                                        map501StuckAnchorTy = int.MinValue;
                                        map501StuckRegionSinceUtc = DateTime.MinValue;
                                        await map1000001StuckReloginAsync().ConfigureAwait(false);
                                        continue;
                                    }
                                }
                            }
                        }

                        if (grass501PrevTx == int.MinValue)
                        {
                            grass501PrevTx = tx;
                            grass501PrevTy = ty;
                            grass501StationaryTicks = 0;
                        }
                        else if (tx == grass501PrevTx && ty == grass501PrevTy)
                            grass501StationaryTicks++;
                        else
                        {
                            grass501StationaryTicks = 0;
                            grass501PrevTx = tx;
                            grass501PrevTy = ty;
                        }

                        bool unstick501 = grass501StationaryTicks >= Grass501StuckThresholdTicks;
                        if (grass501StationaryTicks == Grass501StuckThresholdTicks)
                            L("501 → tile (" + tx + "," + ty + ") unchanged " + grass501StationaryTicks + " ticks — unstick (random legal step before replan)");

#if DEBUG
                        L($"[DBG] map={m} grass pos=({tx},{ty}) entrySynced={grass501EntrySynced} grinding={grassGrinding} finale={grassFinale} firstSlotFaintFinale={grassFinaleFirstSlotFaintHeal} anyFaint501={g.PartyHasAnyFainted()} firstSlotFaint={g.IsFirstPartySlotFainted()} faintedCount={g.GetPartyFaintedCount()} (505min={healTripMinFaintedCount}) leadPpOk={g.LeadHasAnyUsableMovePp()} anySlotNoPp501={g.PartyHasAnyLivingMemberWithoutUsableMovePp()} wire0Pp={g.GetLeadFirstMoveWire0Pp()}");
#endif

                        if (routeEventDungeon502Chain && !routeEventDungeon502ChainReached1000001
                            && !Recovery501StopGrinding() && !grassFinale)
                        {
                            if (!grass501EntrySynced)
                            {
                                Send501FirstExtendedResync(g, tx, ty, L, "501 → event route entry resync");
                                grass501EntrySynced = true;
                            }
                            else if (tx != EventRoute501GateTx || ty != EventRoute501GateTy)
                            {
                                StepToward(g, pathfinding, EventRoute501GateTx, EventRoute501GateTy, unstick501);
                                L("501 → event route toward gate (" + EventRoute501GateTx + "," + EventRoute501GateTy + ") from (" + tx + "," + ty + ")");
                            }
                            else
                            {
                                bool bumped = false;
                                foreach (GameDirection d in new[] { GameDirection.Up, GameDirection.Down, GameDirection.Left, GameDirection.Right })
                                {
                                    int nx = tx, ny = ty;
                                    d.ApplyToCoords(ref nx, ref ny);
                                    if (g.IsWalkableStep(tx, ty, nx, ny))
                                    {
                                        g.SendMovement(d);
                                        L("501 → at event gate — step " + d.ToLabel() + " (warp bump)");
                                        bumped = true;
                                        break;
                                    }
                                }
                                if (!bumped)
                                {
                                    g.PrepareNextMovementWithImmediateMapSync();
                                    g.SendMovement(GameDirection.Up);
                                    L("501 → at event gate — extended sync + Up (warp)");
                                }
                            }
                            continue;
                        }

                        if (!grass501EntrySynced)
                        {
                            Send501FirstExtendedResync(g, tx, ty, L, "501 → entry resync before grind");
                            grass501EntrySynced = true;
                        }
                        else if (Recovery501StopGrinding() && !grassFinale)
                        {
                            grassFinale = true;
                            grassFinaleFirstSlotFaintHeal = Finale501UseEastNurse();
                            grassGrinding = true;
                            wire0PpUnknownConfirmTicks = 0;
                            L("501 → FINALE after map entry: anyFaint=" + g.PartyHasAnyFainted() + " faintedCount=" + g.GetPartyFaintedCount()
                              + " firstSlotFaint=" + g.IsFirstPartySlotFainted()
                              + " anySlotNoPp=" + g.PartyHasAnyLivingMemberWithoutUsableMovePp() + " leadUsablePp=" + g.LeadHasAnyUsableMovePp() + " parsedMoves=" + g.LeadHasParsedMoves());
                            L(grassFinaleFirstSlotFaintHeal
                                ? "501 → toward east nurse (" + FinaleFirstSlotFaintHealTx + "," + FinaleFirstSlotFaintHealTy + ")"
                                : "501 → toward map exit warp (" + MapExitWarpTx + "," + MapExitWarpTy + ") — bench faints, lead alive");
                        }
                        else if (!grassGrinding)
                        {
                            grassGrinding = true;
                            grassRectIndex = 0;
                            wire0PpUnknownConfirmTicks = 0;
                            L("501 → grinding until any faint or any living slot out of usable PP — parsedMoves=" + g.LeadHasParsedMoves());
                        }
                        else if (!grassFinale)
                        {
                            if (Recovery501StopGrinding())
                            {
                                grassFinale = true;
                                grassFinaleFirstSlotFaintHeal = Finale501UseEastNurse();
                                wire0PpUnknownConfirmTicks = 0;
                                L("501 → FINALE: anyFaint=" + g.PartyHasAnyFainted() + " faintedCount=" + g.GetPartyFaintedCount()
                                  + " firstSlotFaint=" + g.IsFirstPartySlotFainted()
                                  + " anySlotNoPp=" + g.PartyHasAnyLivingMemberWithoutUsableMovePp() + " leadUsablePp=" + g.LeadHasAnyUsableMovePp());
                                L(grassFinaleFirstSlotFaintHeal
                                    ? "501 → toward east nurse (" + FinaleFirstSlotFaintHealTx + "," + FinaleFirstSlotFaintHealTy + ")"
                                    : "501 → toward map exit warp (" + MapExitWarpTx + "," + MapExitWarpTy + ") — bench faints, lead alive");
                            }
                            else if (g.LeadHasParsedMoves() && g.GetLeadFirstMoveWire0Pp() < 0)
                            {
                                wire0PpUnknownConfirmTicks++;
                                if (wire0PpUnknownConfirmTicks >= 2)
                                {
                                    grassFinale = true;
                                    grassFinaleFirstSlotFaintHeal = false;
                                    wire0PpUnknownConfirmTicks = 0;
                                    L("501 → FINALE: no wire0 PP parsed (confirmed) — map warp (" + MapExitWarpTx + "," + MapExitWarpTy + ")");
                                }
                                else
                                    L("501 → wire0 PP unknown (confirm " + wire0PpUnknownConfirmTicks + "/2) — still on grind rect");
                            }
                            else
                            {
                                wire0PpUnknownConfirmTicks = 0;
                            }

                            if (!grassFinale)
                            {
                                int rtx = grassRectX[grassRectIndex];
                                int rty = grassRectY[grassRectIndex];
                                if (tx == rtx && ty == rty)
                                {
                                    grassRectIndex = (grassRectIndex + 1) % grassRectX.Length;
                                    rtx = grassRectX[grassRectIndex];
                                    rty = grassRectY[grassRectIndex];
                                }

                                StepTowardGrind(g, pathfinding, rtx, rty, unstick501, grindUnstickMinX, grindUnstickMaxX, grindUnstickMinY, grindUnstickMaxY);
                                int w0 = g.GetLeadFirstMoveWire0Pp();
                                string ppNote = !g.LeadHasParsedMoves() ? " PP=?" : (w0 < 0 ? " wire0=?" : (" wire0=" + w0));
                                L("501 → rect → (" + rtx + "," + rty + ")" + ppNote);
                            }
                        }
                        else
                        {
                            int finX;
                            int finY;
                            bool atFinale;
                            if (grassFinaleFirstSlotFaintHeal)
                            {
                                finX = FinaleFirstSlotFaintHealTx;
                                finY = FinaleFirstSlotFaintHealTy;
                                atFinale = tx == finX && ty == finY;
                            }
                            else
                            {
                                finX = MapExitWarpTx;
                                finY = MapExitWarpTy;
                                atFinale = tx == finX && ty == finY;
                            }

                            if (!grassFinaleSynced)
                            {
                                string finMsg = grassFinaleFirstSlotFaintHeal
                                    ? "501 → resync before finale path → faint heal (" + FinaleFirstSlotFaintHealTx + "," + FinaleFirstSlotFaintHealTy + ")"
                                    : "501 → resync before finale path → map warp (" + finX + "," + finY + ")";
                                Send501FirstExtendedResync(g, tx, ty, L, finMsg);
                                grassFinaleSynced = true;
                            }
                            else if (!atFinale)
                            {
                                StepToward501EastFinaleAvoidRow9Block(g, pathfinding, finX, finY, unstick501);
                                L("501 → toward finale at (" + tx + "," + ty + ")");
                            }
                            else
                            {
                                if (grassFinaleFirstSlotFaintHeal)
                                    L("Finished at faint heal (" + tx + "," + ty + ") — Botting will turn off");
                                else
                                    L("Finished at map warp (" + finX + "," + finY + ") — Botting will turn off");
                                onCompleted?.Invoke();
                                return;
                            }
                        }
                    }
                    else if (routeEventDungeon502Chain && m == MapEventHall502)
                    {
                        int exit502x = EventRoute502TargetTx;
                        int exit502y = EventRoute502TargetTy;
                        int healWpX = EventRoute502HealTripTargetTx;
                        int healWpY = EventRoute502HealTripTargetTy;

                        if (event502503HealTrip && tx > healWpX
                            && (tx != healWpX || ty != healWpY))
                        {
                            StepToward(g, pathfinding, healWpX, healWpY, false);
                            L("502 → heal trip — toward east-safe waypoint (" + healWpX + "," + healWpY + ") from (" + tx + "," + ty + ")");
                        }
                        else if (tx != exit502x || ty != exit502y)
                        {
                            StepToward(g, pathfinding, exit502x, exit502y, false);
                            L("502 → event route toward exit (" + exit502x + "," + exit502y + ") from (" + tx + "," + ty + ")"
                              + (event502503HealTrip ? " [heal trip]" : "") + " (map 502)");
                        }
                        else
                        {
                            bool bumped = false;
                            foreach (GameDirection d in new[] { GameDirection.Up, GameDirection.Down, GameDirection.Left, GameDirection.Right })
                            {
                                int nx = tx, ny = ty;
                                d.ApplyToCoords(ref nx, ref ny);
                                if (g.IsWalkableStep(tx, ty, nx, ny))
                                {
                                    g.SendMovement(d);
                                    L("502 → at exit (" + exit502x + "," + exit502y + ") — step " + d.ToLabel() + " (warp bump)");
                                    bumped = true;
                                    break;
                                }
                            }
                            if (!bumped)
                            {
                                g.PrepareNextMovementWithImmediateMapSync();
                                g.SendMovement(GameDirection.Up);
                                L("502 → at exit (" + exit502x + "," + exit502y + ") — extended sync + Up (warp)");
                            }
                        }
                    }
                    else if (routeEventDungeon502Chain && m == MapEventHall503)
                    {
                        int t503x = event502503HealTrip ? EventRoute503HealTripAccessDialogTx : EventRoute503AccessDialogTx;
                        int t503y = event502503HealTrip ? EventRoute503HealTripAccessDialogTy : EventRoute503AccessDialogTy;
                        if (tx != t503x || ty != t503y)
                        {
                            route503AccessLastNpcTapUtc = DateTime.MinValue;
                            StepToward(g, pathfinding, t503x, t503y, false);
                            L("503 → event route toward access (" + t503x + "," + t503y + ") from (" + tx + "," + ty + ")"
                              + (event502503HealTrip ? " [heal trip]" : "") + " (pink walls: relaxed collision)");
                        }
                        else
                        {
                            // Hold access tile: throttled NPC tap then C→S 126 (SendYesNoHelp = Map “NPC Yes”, pending ids or 503 inspector fallback).
                            DateTime nowTap = DateTime.UtcNow;
                            if (route503AccessLastNpcTapUtc == DateTime.MinValue
                                || (nowTap - route503AccessLastNpcTapUtc).TotalMilliseconds >= EventRoute503AccessNpcTapIntervalMs)
                            {
                                route503AccessLastNpcTapUtc = nowTap;
                                bool tapped = g.TrySendNpcInteractionMovementTap(GameDirection.Up, EventRoute503AccessNpcTapIntervalMs, bypassCooldown: true);
                                g.SendYesNoHelp(yes: true, use503InspectorFallback: true);
                                L("503 → access tile — NPC tap=" + tapped + " + SendYesNoHelp(126 Yes)");
                            }
                        }
                    }
                    else if (routeEventDungeon502Chain && m == MapEventInterior5030001)
                    {
                        if (tx != EventRoute5030001NorthHintTx || ty != EventRoute5030001NorthHintTy)
                        {
                            StepToward(g, pathfinding, EventRoute5030001NorthHintTx, EventRoute5030001NorthHintTy, false);
                            L("5030001 → toward (" + EventRoute5030001NorthHintTx + "," + EventRoute5030001NorthHintTy + ") from (" + tx + "," + ty + ") — adjust constants if exit differs");
                        }
                        else
                        {
                            if (pathfinding != null && pathfinding.TryRandomEscapeStep())
                                L("5030001 → at north hint — random legal step (find warp to event map)");
                            else
                            {
                                g.SendMovement(GameDirection.Up);
                                L("5030001 → at north hint — fallback Up (no pathfinder / no escape)");
                            }
                        }
                    }
                    else if (m == MapEventInstance1000001)
                    {
                        if (routeEventDungeon502Chain)
                            routeEventDungeon502ChainReached1000001 = true;
                        if (!heal1000001NurseOrRope)
                        {
                            map1000001HealTripNpcTapUtc = DateTime.MinValue;
                            map1000001HealReconnectUtc = DateTime.MinValue;
                            map1000001HealStandIdleSinceUtc = DateTime.MinValue;
                            map1000001HealReconnectAttempts = 0;
                            map1000001HealNoPromptCycles = 0;
                            map1000001HealNoPromptQuickRetries = 0;
                            map1000001PreferStand1 = false;
                            map1000001HealApproachPrevTx = int.MinValue;
                            map1000001HealApproachPrevTy = int.MinValue;
                            map1000001HealApproachStuckSinceUtc = DateTime.MinValue;
                            map1000001HealIdlePrevTx = int.MinValue;
                            map1000001HealIdlePrevTy = int.MinValue;
                            map1000001HealIdleSinceUtc = DateTime.MinValue;
                            if (g.ExtendedMapSyncMovementEnabled != initialExtendedMapSyncMovementEnabled)
                                g.ExtendedMapSyncMovementEnabled = initialExtendedMapSyncMovementEnabled;
                        }
                        if (heal1000001NurseOrRope)
                        {
                            // Heal-trip nurse loop: disable periodic extended sync noise; keep pure interact/reconnect loop.
                            if (g.ExtendedMapSyncMovementEnabled)
                                g.ExtendedMapSyncMovementEnabled = false;

                            // Global heal-mode idle watchdog: if no tile movement for 30s anywhere in 1000001 while heal is active,
                            // reconnect and re-enter nurse flow.
                            DateTime nowHealIdle = DateTime.UtcNow;
                            if (map1000001HealIdlePrevTx != tx || map1000001HealIdlePrevTy != ty)
                            {
                                map1000001HealIdlePrevTx = tx;
                                map1000001HealIdlePrevTy = ty;
                                map1000001HealIdleSinceUtc = nowHealIdle;
                            }
                            else if (map1000001HealIdleSinceUtc != DateTime.MinValue
                                && (nowHealIdle - map1000001HealIdleSinceUtc).TotalSeconds >= 30
                                && map1000001StuckReloginAsync != null
                                && (map1000001HealReconnectUtc == DateTime.MinValue
                                    || (nowHealIdle - map1000001HealReconnectUtc).TotalMilliseconds >= 6000))
                            {
                                map1000001HealReconnectUtc = nowHealIdle;
                                map1000001HealIdleSinceUtc = DateTime.MinValue;
                                map1000001HealTripNpcTapUtc = DateTime.MinValue;
                                L("1000001 → heal mode idle 30s (any tile) — reconnect safeguard.");
                                await map1000001StuckReloginAsync().ConfigureAwait(false);
                                continue;
                            }

                            // Support both valid nurse stand tiles:
                            // - (36,19): interact Up
                            // - (35,18): interact Right
                            bool atStand1 = tx == Map1000001EventHealTripInteractStandTx && ty == Map1000001EventHealTripInteractStandTy;
                            bool atStand2 = tx == Map1000001EventHealTripInteractStand2Tx && ty == Map1000001EventHealTripInteractStand2Ty;
                            bool atInteractTile = atStand1 || atStand2;

                            if (!atInteractTile)
                            {
                                map1000001HealTripNpcTapUtc = DateTime.MinValue;
                                map1000001HealStandIdleSinceUtc = DateTime.MinValue;
                                map1000001HealReconnectAttempts = 0;
                                map1000001HealNoPromptQuickRetries = 0;
                                int htx, hty;
                                if (map1000001PreferStand1)
                                {
                                    htx = Map1000001EventHealTripInteractStandTx;
                                    hty = Map1000001EventHealTripInteractStandTy;
                                }
                                else
                                {
                                    htx = Map1000001EventHealTripInteractStand2Tx;
                                    hty = Map1000001EventHealTripInteractStand2Ty;
                                }
                                StepToward(g, pathfinding, htx, hty, false);
                                L("1000001 → heal trip — toward nurse stand (" + htx + "," + hty + ") from (" + tx + "," + ty + ")");

                                DateTime nowApproach = DateTime.UtcNow;
                                if (map1000001HealApproachPrevTx == tx && map1000001HealApproachPrevTy == ty)
                                {
                                    if (map1000001HealApproachStuckSinceUtc == DateTime.MinValue)
                                        map1000001HealApproachStuckSinceUtc = nowApproach;
                                    else if ((nowApproach - map1000001HealApproachStuckSinceUtc).TotalSeconds >= 5)
                                    {
                                        int targetX = Map1000001EventHealTripInteractStand2Tx;
                                        int targetY = Map1000001EventHealTripInteractStand2Ty;
                                        bool nudged = false;

                                        if (tx < targetX)
                                        {
                                            g.PrepareNextMovementWithImmediateMapSync();
                                            g.SendMovement(GameDirection.Right);
                                            nudged = true;
                                        }
                                        else if (tx > targetX)
                                        {
                                            g.PrepareNextMovementWithImmediateMapSync();
                                            g.SendMovement(GameDirection.Left);
                                            nudged = true;
                                        }
                                        else if (ty < targetY)
                                        {
                                            g.PrepareNextMovementWithImmediateMapSync();
                                            g.SendMovement(GameDirection.Down);
                                            nudged = true;
                                        }
                                        else if (ty > targetY)
                                        {
                                            g.PrepareNextMovementWithImmediateMapSync();
                                            g.SendMovement(GameDirection.Up);
                                            nudged = true;
                                        }

                                        if (nudged)
                                            L("1000001 → heal approach stuck 5s — forced synced nudge toward (36,19).");
                                        map1000001HealApproachStuckSinceUtc = nowApproach;
                                    }
                                }
                                else
                                {
                                    map1000001HealApproachPrevTx = tx;
                                    map1000001HealApproachPrevTy = ty;
                                    map1000001HealApproachStuckSinceUtc = nowApproach;
                                }
                            }
                            else
                            {
                                map1000001HealApproachPrevTx = int.MinValue;
                                map1000001HealApproachPrevTy = int.MinValue;
                                map1000001HealApproachStuckSinceUtc = DateTime.MinValue;
                                DateTime nowTap100 = DateTime.UtcNow;
                                if (map1000001HealStandIdleSinceUtc == DateTime.MinValue)
                                    map1000001HealStandIdleSinceUtc = nowTap100;
                                else if ((nowTap100 - map1000001HealStandIdleSinceUtc).TotalSeconds >= 30
                                    && map1000001StuckReloginAsync != null
                                    && (map1000001HealReconnectUtc == DateTime.MinValue
                                        || (nowTap100 - map1000001HealReconnectUtc).TotalMilliseconds >= 6000))
                                {
                                    map1000001HealReconnectUtc = nowTap100;
                                    map1000001HealTripNpcTapUtc = DateTime.MinValue;
                                    map1000001HealStandIdleSinceUtc = DateTime.MinValue;
                                    L("1000001 → at 36,19 with no heal progress for 30s — reconnect safeguard.");
                                    await map1000001StuckReloginAsync().ConfigureAwait(false);
                                    continue;
                                }
                                GameDirection interactDir = atStand2 ? GameDirection.Up : GameDirection.Right;

                                // Always send explicit interaction tap on stand tiles (manual-button parity).
                                bool tapped = g.TrySendNpcInteractionMovementTap(interactDir, 0, bypassCooldown: true);
                                bool bumped = false;
                                if (map1000001HealTripNpcTapUtc == DateTime.MinValue
                                    || (nowTap100 - map1000001HealTripNpcTapUtc).TotalMilliseconds >= EventRoute503AccessNpcTapIntervalMs)
                                {
                                    map1000001HealTripNpcTapUtc = nowTap100;
                                    bumped = g.TrySendMinimalMovementBumpNoLocalApply(interactDir, EventRoute503AccessNpcTapIntervalMs, bypassCooldown: true);
                                }

                                int pendingNpcId = g.PendingYesNoNpcId;
                                int pendingNpcMapId = g.PendingYesNoNpcMapId;
                                bool sentYes = false;
                                if (pendingNpcId > 0 && pendingNpcMapId == GameClient.MapIdEventInstance1000001 && !g.AutoYesToNpcQuestions)
                                {
                                    g.SendYesNoResponse(true, pendingNpcId, pendingNpcMapId);
                                    sentYes = true;
                                    map1000001HealStandIdleSinceUtc = nowTap100;
                                    map1000001HealReconnectAttempts = 0;
                                    map1000001HealNoPromptQuickRetries = 0;
                                }
                                else if ((nowTap100 - map1000001HealResyncLeftUtc).TotalMilliseconds >= 3000)
                                {
                                    bool standIdleRetryWindow = map1000001HealStandIdleSinceUtc != DateTime.MinValue
                                        && (nowTap100 - map1000001HealStandIdleSinceUtc).TotalSeconds >= 3;
                                    if (standIdleRetryWindow && map1000001HealNoPromptQuickRetries < 3)
                                    {
                                        map1000001HealNoPromptQuickRetries++;
                                        map1000001HealResyncLeftUtc = nowTap100;
                                        g.PrepareNextMovementWithImmediateMapSync();
                                        g.TriggerSyncMovementNow(interactDir);

                                        // Every second quick retry, alternate stand tile.
                                        if (map1000001HealNoPromptQuickRetries % 2 == 0)
                                        {
                                            map1000001PreferStand1 = !map1000001PreferStand1;
                                            int altTx = map1000001PreferStand1
                                                ? Map1000001EventHealTripInteractStandTx
                                                : Map1000001EventHealTripInteractStand2Tx;
                                            int altTy = map1000001PreferStand1
                                                ? Map1000001EventHealTripInteractStandTy
                                                : Map1000001EventHealTripInteractStand2Ty;
                                            StepToward(g, pathfinding, altTx, altTy, false);
                                            L("1000001 → no 125 yet — quick retry " + map1000001HealNoPromptQuickRetries
                                                + "/3 (sync + switch stand to " + altTx + "," + altTy + ").");
                                        }
                                        else
                                        {
                                            L("1000001 → no 125 yet — quick retry " + map1000001HealNoPromptQuickRetries
                                                + "/3 (sync/reposition at current stand).");
                                        }
                                        continue;
                                    }

                                    // Do not reconnect immediately on first nurse contact; only escalate after sustained
                                    // no-prompt idle at stand so NPC taps get enough chance to produce S→C 125.
                                    bool standIdleLongEnough = map1000001HealStandIdleSinceUtc != DateTime.MinValue
                                        && (nowTap100 - map1000001HealStandIdleSinceUtc).TotalSeconds >= 10;
                                    if (standIdleLongEnough
                                        && map1000001StuckReloginAsync != null
                                        && (map1000001HealReconnectUtc == DateTime.MinValue
                                            || (nowTap100 - map1000001HealReconnectUtc).TotalMilliseconds >= 6000))
                                    {
                                        map1000001HealNoPromptCycles++;
                                        if (map1000001HealNoPromptCycles <= 2)
                                        {
                                            // Try the alternate stand before reconnecting.
                                            map1000001PreferStand1 = !map1000001PreferStand1;
                                            map1000001HealTripNpcTapUtc = DateTime.MinValue;
                                            map1000001HealStandIdleSinceUtc = DateTime.MinValue;
                                            map1000001HealNoPromptQuickRetries = 0;
                                            int altTx = map1000001PreferStand1
                                                ? Map1000001EventHealTripInteractStandTx
                                                : Map1000001EventHealTripInteractStand2Tx;
                                            int altTy = map1000001PreferStand1
                                                ? Map1000001EventHealTripInteractStandTy
                                                : Map1000001EventHealTripInteractStand2Ty;
                                            StepToward(g, pathfinding, altTx, altTy, false);
                                            L("1000001 → no 125 at stand — switching to alternate nurse stand (cycle "
                                              + map1000001HealNoPromptCycles + "/2) before reconnect.");
                                            continue;
                                        }

                                        map1000001HealReconnectAttempts++;
                                        if (map1000001HealReconnectAttempts >= 5)
                                        {
                                            map1000001HealReconnectAttempts = 0;
                                            map1000001HealNoPromptCycles = 0;
                                            map1000001HealNoPromptQuickRetries = 0;
                                            map1000001HealResyncLeftUtc = nowTap100;
                                            g.PrepareNextMovementWithImmediateMapSync();
                                            g.TriggerSyncMovementNow(GameDirection.Up);
                                            L("1000001 → no heal progress after 5 reconnect loops — force resync and continue heal loop.");
                                        }
                                        else
                                        {
                                            map1000001HealReconnectUtc = nowTap100;
                                            map1000001HealTripNpcTapUtc = DateTime.MinValue; // re-arm immediate tap on return/login
                                            map1000001HealResyncLeftUtc = nowTap100;
                                            map1000001HealNoPromptCycles = 0;
                                            map1000001HealNoPromptQuickRetries = 0;
                                            L("1000001 → no 125 yet at nurse stand (idle>=10s) — reconnect attempt " + map1000001HealReconnectAttempts + "/5.");
                                            await map1000001StuckReloginAsync().ConfigureAwait(false);
                                        }
                                        continue;
                                    }
                                }
                                L("1000001 → stand (" + tx + "," + ty + ") dir=" + interactDir.ToLabel() + " tap=" + tapped + " bump=" + bumped
                                  + (sentYes ? " + 126 Yes (pending 125)" : " (waiting for 125/auto-yes/33)"));
                            }
                            continue;
                        }

                        // Hard escape for left pink-strip corner (x=0, y=27..30): deterministic steps with reconnect fallback.
                        if (tx == 0 && ty >= 27 && ty <= 30)
                        {
                            var escapeSeq = new[] { GameDirection.Right, GameDirection.Right, GameDirection.Down, GameDirection.Up };
                            DateTime nowCorner = DateTime.UtcNow;
                            if (map1000001CornerEscapeLastMoveUtc == DateTime.MinValue
                                || (nowCorner - map1000001CornerEscapeLastMoveUtc).TotalMilliseconds >= Math.Max(250, delayMs))
                            {
                                GameDirection d = escapeSeq[map1000001CornerEscapeStep];
                                int nx = tx, ny = ty;
                                d.ApplyToCoords(ref nx, ref ny);
                                bool likelyWalkable = g.IsWalkableStep(tx, ty, nx, ny);
                                if (likelyWalkable || d == GameDirection.Right)
                                {
                                    if (d == GameDirection.Right)
                                        g.PrepareNextMovementWithImmediateMapSync();
                                    g.SendMovement(d);
                                    L("1000001 → corner escape (x=0 strip): step " + d.ToLabel()
                                      + " (seq " + (map1000001CornerEscapeStep + 1) + "/" + escapeSeq.Length + ")");
                                }
                                else
                                {
                                    L("1000001 → corner escape (x=0 strip): blocked " + d.ToLabel()
                                      + " (seq " + (map1000001CornerEscapeStep + 1) + "/" + escapeSeq.Length + ")");
                                }
                                map1000001CornerEscapeLastMoveUtc = nowCorner;
                                map1000001CornerEscapeStep = (map1000001CornerEscapeStep + 1) % escapeSeq.Length;
                                if (map1000001CornerEscapeStep == 0)
                                    map1000001CornerEscapeCycles++;
                            }

                            if (map1000001CornerEscapeCycles >= 3
                                && heal1000001NurseOrRope
                                && map1000001StuckReloginAsync != null
                                && (map1000001CornerEscapeLastRelogUtc == DateTime.MinValue
                                    || (nowCorner - map1000001CornerEscapeLastRelogUtc).TotalMilliseconds >= 7000))
                            {
                                map1000001CornerEscapeLastRelogUtc = nowCorner;
                                map1000001CornerEscapeStep = 0;
                                map1000001CornerEscapeCycles = 0;
                                map1000001CornerEscapeLastMoveUtc = DateTime.MinValue;
                                L("1000001 → corner escape (x=0 strip): retries exhausted — reconnect fallback.");
                                await map1000001StuckReloginAsync().ConfigureAwait(false);
                            }
                            continue;
                        }
                        else
                        {
                            map1000001CornerEscapeStep = 0;
                            map1000001CornerEscapeCycles = 0;
                            map1000001CornerEscapeLastMoveUtc = DateTime.MinValue;
                        }

                        bool in1000001Grind =
                            tx >= Math.Min(grindMinX, grindMaxX) && tx <= Math.Max(grindMinX, grindMaxX) &&
                            ty >= Math.Min(grindMinY, grindMaxY) && ty <= Math.Max(grindMinY, grindMaxY);
                        // Roaming inside the configured grind box: do not relogin on tile jitter / slow wild cycles.
                        if (in1000001Grind)
                        {
                            map1000001StuckUnchangedTicks = 0;
                            map1000001StuckAnchorTx = int.MinValue;
                            map1000001StuckAnchorTy = int.MinValue;
                            map1000001StuckRegionSinceUtc = DateTime.MinValue;
                            map1000001HotspotPrevTx = int.MinValue;
                            map1000001HotspotPrevTy = int.MinValue;
                            map1000001HotspotUnchangedTicks = 0;
                            map1000001HotspotDownRecoverTx = int.MinValue;
                            map1000001HotspotDownRecoverTy = int.MinValue;
                            map1000001HotspotDownsSent = 0;
                        }
                        else
                        {
                            // Fainted / no usable lead PP on event map: never stuck-relogin here — nurse path should run; relogin loop
                            // only burns MapSwitched UI and strands the party outside the grind rect.
                            if (routeEventDungeon502Chain
                                && (g.PartyHasAnyFainted() || (g.LeadHasParsedMoves() && !g.LeadHasAnyUsableMovePp())))
                            {
                                map1000001StuckUnchangedTicks = 0;
                                map1000001StuckAnchorTx = int.MinValue;
                                map1000001StuckAnchorTy = int.MinValue;
                                map1000001StuckRegionSinceUtc = DateTime.MinValue;
                                map1000001HotspotPrevTx = int.MinValue;
                                map1000001HotspotPrevTy = int.MinValue;
                                map1000001HotspotUnchangedTicks = 0;
                                map1000001HotspotDownRecoverTx = int.MinValue;
                                map1000001HotspotDownRecoverTy = int.MinValue;
                                map1000001HotspotDownsSent = 0;
                            }
                            else
                            {
                            DateTime nowStuck = DateTime.UtcNow;
                            if (map1000001StuckAnchorTx == int.MinValue)
                            {
                                map1000001StuckAnchorTx = tx;
                                map1000001StuckAnchorTy = ty;
                                map1000001StuckRegionSinceUtc = nowStuck;
                                map1000001StuckUnchangedTicks = 0;
                            }
                            else
                            {
                                int manhFromAnchor = Math.Abs(tx - map1000001StuckAnchorTx) + Math.Abs(ty - map1000001StuckAnchorTy);
                                if (manhFromAnchor > Map1000001StuckJitterManhattan)
                                {
                                    map1000001StuckAnchorTx = tx;
                                    map1000001StuckAnchorTy = ty;
                                    map1000001StuckRegionSinceUtc = nowStuck;
                                    map1000001StuckUnchangedTicks = 0;
                                }
                                else
                                {
                                    map1000001StuckUnchangedTicks++;
                                    double wallSec = (nowStuck - map1000001StuckRegionSinceUtc).TotalSeconds;
                                    bool tickTrip = map1000001StuckUnchangedTicks >= Map1000001StuckReloginAfterUnchangedTicks;
                                    bool wallTrip = wallSec >= Map1000001StuckReloginWallClockSeconds;
                                    if (tickTrip || wallTrip)
                                    {
                                        if (heal1000001NurseOrRope && map1000001StuckReloginAsync != null)
                                        {
                                            L("1000001 → near anchor (" + map1000001StuckAnchorTx + "," + map1000001StuckAnchorTy + ") pos=(" + tx + "," + ty
                                              + ") ticks=" + map1000001StuckUnchangedTicks + " wallClock=" + (int)wallSec + "s — stuck recovery (relogin)");
                                            map1000001StuckUnchangedTicks = 0;
                                            map1000001StuckAnchorTx = int.MinValue;
                                            map1000001StuckAnchorTy = int.MinValue;
                                            map1000001StuckRegionSinceUtc = DateTime.MinValue;
                                            await map1000001StuckReloginAsync().ConfigureAwait(false);
                                            continue;
                                        }
                                        L("1000001 → stuck near anchor — reconnect disabled outside heal trip.");
                                        map1000001StuckUnchangedTicks = 0;
                                        map1000001StuckAnchorTx = int.MinValue;
                                        map1000001StuckAnchorTy = int.MinValue;
                                        map1000001StuckRegionSinceUtc = DateTime.MinValue;
                                    }
                                }
                            }
                            }
                        }

                        if (!in1000001Grind && heal1000001NurseOrRope && map1000001StuckReloginAsync != null)
                        {
                            bool allow1000001HotspotRelogin = !(routeEventDungeon502Chain
                                && (g.PartyHasAnyFainted()
                                    || (g.LeadHasParsedMoves() && !g.LeadHasAnyUsableMovePp())));

                            if (map1000001HotspotDownsSent == 2)
                            {
                                int rtx = map1000001HotspotDownRecoverTx;
                                int rty = map1000001HotspotDownRecoverTy;
                                map1000001HotspotDownsSent = 0;
                                map1000001HotspotDownRecoverTx = int.MinValue;
                                map1000001HotspotDownRecoverTy = int.MinValue;
                                if (rtx != int.MinValue && tx == rtx && ty == rty && allow1000001HotspotRelogin)
                                {
                                    L("1000001 → hotspot (" + rtx + "," + rty + ") — 2× sync Down, tile unchanged — stuck recovery (relogin)");
                                    map1000001StuckUnchangedTicks = 0;
                                    map1000001StuckAnchorTx = int.MinValue;
                                    map1000001StuckAnchorTy = int.MinValue;
                                    map1000001StuckRegionSinceUtc = DateTime.MinValue;
                                    map1000001HotspotPrevTx = int.MinValue;
                                    map1000001HotspotPrevTy = int.MinValue;
                                    map1000001HotspotUnchangedTicks = 0;
                                    await map1000001StuckReloginAsync().ConfigureAwait(false);
                                    continue;
                                }
                                map1000001HotspotPrevTx = tx;
                                map1000001HotspotPrevTy = ty;
                                map1000001HotspotUnchangedTicks = 0;
                            }
                            else if (map1000001HotspotDownsSent == 1)
                            {
                                if (tx != map1000001HotspotDownRecoverTx || ty != map1000001HotspotDownRecoverTy
                                    || !IsMap1000001HotspotDownRecoveryTile(tx, ty))
                                {
                                    map1000001HotspotDownsSent = 0;
                                    map1000001HotspotDownRecoverTx = int.MinValue;
                                    map1000001HotspotDownRecoverTy = int.MinValue;
                                    map1000001HotspotPrevTx = tx;
                                    map1000001HotspotPrevTy = ty;
                                    map1000001HotspotUnchangedTicks = 0;
                                }
                                else if (allow1000001HotspotRelogin)
                                {
                                    map1000001StuckUnchangedTicks = 0;
                                    map1000001StuckAnchorTx = int.MinValue;
                                    map1000001StuckRegionSinceUtc = DateTime.MinValue;
                                    map1000001HotspotDownsSent = 2;
                                    g.TriggerSyncMovementNow(GameDirection.Down);
                                    L("1000001 → hotspot (" + tx + "," + ty + ") — sync Down #2 of 2");
                                    continue;
                                }
                                else
                                {
                                    map1000001HotspotDownsSent = 0;
                                    map1000001HotspotDownRecoverTx = int.MinValue;
                                    map1000001HotspotDownRecoverTy = int.MinValue;
                                    map1000001HotspotPrevTx = int.MinValue;
                                    map1000001HotspotUnchangedTicks = 0;
                                }
                            }
                            else if (IsMap1000001HotspotDownRecoveryTile(tx, ty))
                            {
                                if (!allow1000001HotspotRelogin)
                                {
                                    map1000001HotspotPrevTx = int.MinValue;
                                    map1000001HotspotPrevTy = int.MinValue;
                                    map1000001HotspotUnchangedTicks = 0;
                                }
                                else
                                {
                                    if (map1000001HotspotPrevTx == int.MinValue || tx != map1000001HotspotPrevTx || ty != map1000001HotspotPrevTy)
                                    {
                                        map1000001HotspotPrevTx = tx;
                                        map1000001HotspotPrevTy = ty;
                                        map1000001HotspotUnchangedTicks = 0;
                                    }
                                    else
                                        map1000001HotspotUnchangedTicks++;

                                    if (map1000001HotspotUnchangedTicks >= Map1000001HotspotDownRecoveryUnchangedTicks)
                                    {
                                        map1000001HotspotDownRecoverTx = tx;
                                        map1000001HotspotDownRecoverTy = ty;
                                        map1000001HotspotDownsSent = 1;
                                        map1000001HotspotUnchangedTicks = 0;
                                        map1000001StuckUnchangedTicks = 0;
                                        map1000001StuckAnchorTx = int.MinValue;
                                        map1000001StuckRegionSinceUtc = DateTime.MinValue;
                                        g.TriggerSyncMovementNow(GameDirection.Down);
                                        L("1000001 → hotspot (" + tx + "," + ty + ") — sync Down #1 of 2 (then relogin if still stuck)");
                                        continue;
                                    }
                                }
                            }
                            else
                            {
                                map1000001HotspotPrevTx = int.MinValue;
                                map1000001HotspotPrevTy = int.MinValue;
                                map1000001HotspotUnchangedTicks = 0;
                                if (map1000001HotspotDownsSent == 1)
                                {
                                    map1000001HotspotDownsSent = 0;
                                    map1000001HotspotDownRecoverTx = int.MinValue;
                                    map1000001HotspotDownRecoverTy = int.MinValue;
                                }
                            }
                        }

                        // Map 1000001 simple grind zone when heal trip is not active.
                        int gx1 = 29, gy1 = 24, gx2 = 30, gy2 = 24;
                        int routeTx = g.GetPlayerTileX();
                        int routeTy = g.GetPlayerTileY();
                        bool inside =
                            routeTx >= Math.Min(gx1, gx2) && routeTx <= Math.Max(gx1, gx2) &&
                            routeTy >= Math.Min(gy1, gy2) && routeTy <= Math.Max(gy1, gy2);
                        if (!inside)
                        {
                            int tcx = Math.Max(Math.Min(gx1, gx2), Math.Min(Math.Max(gx1, gx2), routeTx));
                            int tcy = Math.Max(Math.Min(gy1, gy2), Math.Min(Math.Max(gy1, gy2), routeTy));
                            StepToward(g, pathfinding, tcx, tcy, false);
                            L("1000001 → toward event grind (" + gx1 + "," + gy1 + ")-(" + gx2 + "," + gy2 + ") → step to (" + tcx + "," + tcy + ") from (" + routeTx + "," + routeTy + ")");
                        }
                        else
                        {
                            if (!Try506RoamStepInsideGrindRect(g, pathfinding,
                                    Math.Min(gx1, gx2), Math.Max(gx1, gx2), Math.Min(gy1, gy2), Math.Max(gy1, gy2), true))
                                L("1000001 → roam: no in-box step from (" + routeTx + "," + routeTy + ")");
                        }
                    }
                    else if (m == MapEventInstance1000010)
                    {
                        bool needHealTrip = FaintNeedsHealTrip() || LeadNeedsPpRecovery();
                        if (!needHealTrip)
                        {
                            if (tx != Map1000010NoHealTargetTx || ty != Map1000010NoHealTargetTy)
                            {
                                StepToward(g, pathfinding, Map1000010NoHealTargetTx, Map1000010NoHealTargetTy, false);
                                L("1000010 → no heal trip — toward (" + Map1000010NoHealTargetTx + "," + Map1000010NoHealTargetTy + ") from (" + tx + "," + ty + ")");
                            }
                            else
                                L("1000010 → at no-heal target (" + tx + "," + ty + ")");
                            continue;
                        }
                    }
                    else if (m == MapEventInstance1000002)
                    {
                        bool needHealTrip = FaintNeedsHealTrip() || LeadNeedsPpRecovery();
                        if (!needHealTrip)
                        {
                            if (tx != Map1000002NoHealTargetTx || ty != Map1000002NoHealTargetTy)
                            {
                                StepToward(g, pathfinding, Map1000002NoHealTargetTx, Map1000002NoHealTargetTy, false);
                                L("1000002 → no heal trip — toward (" + Map1000002NoHealTargetTx + "," + Map1000002NoHealTargetTy + ") from (" + tx + "," + ty + ")");
                            }
                            else
                                L("1000002 → at no-heal target (" + tx + "," + ty + ")");
                            continue;
                        }
                    }
                    else if (m == MapEventInstance1000005)
                    {
                        bool needHealTrip = FaintNeedsHealTrip() || LeadNeedsPpRecovery();
                        if (!needHealTrip)
                        {
                            if (tx != Map1000005NoHealTargetTx || ty != Map1000005NoHealTargetTy)
                            {
                                StepToward(g, pathfinding, Map1000005NoHealTargetTx, Map1000005NoHealTargetTy, false);
                                L("1000005 → no heal trip — toward (" + Map1000005NoHealTargetTx + "," + Map1000005NoHealTargetTy + ") from (" + tx + "," + ty + ")");
                            }
                            else
                                L("1000005 → at no-heal target (" + tx + "," + ty + ")");
                            continue;
                        }
                    }
                    else if (m == MapRoute506)
                    {
                        // Map 506 logic:
                        // - Avoid red/purple blocks via existing pathfinding / walkability.
                        // - If team does not need heal: move into the configured grind rectangle (same as map tab) and roam.
                        // - Else (need heal or out of PP): move to 24,36.
                        bool needHealTrip = FaintNeedsHealTrip();
                        int routeTx = g.GetPlayerTileX();
                        int routeTy = g.GetPlayerTileY();

                        if (needHealTrip)
                        {
                            route506ApproachPrevTx = int.MinValue;
                            route506ApproachPrevTy = int.MinValue;
                            route506ApproachPrevPrevTx = int.MinValue;
                            route506ApproachPrevPrevTy = int.MinValue;
                            route506ApproachTwoTileOscillationTicks = 0;
                            route506ApproachStationaryTicks = 0;
                            route506ApproachBestManhattan = int.MaxValue;
                            route506ApproachNoManhattanProgressTicks = 0;
                            // Already at warp tile: StepToward is a no-op and the bot would sit forever with no packets.
                            // Extended + Up (per live 506): warp toward corridor 505.
                            if (routeTx == Map506HealCorridorTx && routeTy == Map506HealCorridorTy)
                            {
                                g.PrepareNextMovementWithImmediateMapSync();
                                g.SendMovement(GameDirection.Up);
                                L("506 → at heal warp (" + Map506HealCorridorTx + "," + Map506HealCorridorTy + ") — extended Up to map " + MapCorridor);
                                continue;
                            }
                            StepToward(g, pathfinding, Map506HealCorridorTx, Map506HealCorridorTy, false);
                            L("506 → need heal/PP → toward (" + Map506HealCorridorTx + "," + Map506HealCorridorTy + ")");
                        }
                        else
                        {
                            // Entrance back to 505 is rectangle 24,35–26,36. When we do NOT need heal
                            // and we find ourselves in that band, bias movement upward first so we
                            // climb out of the warp zone before any lateral moves.
                            if (routeTy <= 36 && routeTy >= 35 && routeTx >= 24 && routeTx <= 26)
                            {
                                int wzX = routeTx, wzY = routeTy;
                                if (g.IsWalkableStep(wzX, wzY, wzX, wzY - 1))
                                {
                                    g.SendMovement(GameDirection.Up);
                                    L("506 → avoid entrance warp zone (24,35–26,36) — step Up to clear before roaming.");
                                    continue;
                                }
                                // Up blocked (collision / desync): do not spin forever on one tile.
                                g.PrepareNextMovementWithImmediateMapSync();
                                bool warpEsc = false;
                                foreach (GameDirection d in new[] { GameDirection.Left, GameDirection.Right, GameDirection.Down })
                                {
                                    int nx = wzX, ny = wzY;
                                    d.ApplyToCoords(ref nx, ref ny);
                                    if (g.IsWalkableStep(wzX, wzY, nx, ny))
                                    {
                                        g.SendMovement(d);
                                        L("506 → warp zone: Up blocked — extended sync + step " + d.ToLabel() + " from (" + wzX + "," + wzY + ")");
                                        warpEsc = true;
                                        break;
                                    }
                                }
                                if (warpEsc)
                                    continue;
                                g.SendMovement(GameDirection.Down);
                                L("506 → warp zone: no .blaze walkable neighbor — fallback Down from (" + wzX + "," + wzY + ")");
                                continue;
                            }

                            // Stay within configured grind rectangle (grindMin/Max from map-tab rect).
                            int gx1 = grindMinX, gy1 = grindMinY, gx2 = grindMaxX, gy2 = grindMaxY;
                            bool inside =
                                routeTx >= gx1 && routeTx <= gx2 &&
                                routeTy >= gy1 && routeTy <= gy2;
                            if (!inside)
                            {
                                // Closest tile on the grind rect (not only center): A* tie-break / detour can pick L/R while
                                // a straight dominant-axis step (usually Up from y≫gy2) still reduces L1 — that caused 10,28↔11,28 ping-pong.
                                int tcx = Math.Max(gx1, Math.Min(gx2, routeTx));
                                int tcy = Math.Max(gy1, Math.Min(gy2, routeTy));

                                // Pink block band (506-specific): tiles x=[23..27], y=33 are server-blocked but absent from
                                // .blaze, so IsWalkableStep says north is open on those columns. When south of the band and
                                // heading east (tcx > routeTx), force Right each tick until past x=27 — bypasses the loop
                                // where preferred-cardinal picks Up (blaze-walkable), server rejects, and the slide logic
                                // oscillates ±1 because every column appears equally valid in .blaze.
                                if (routeTy >= 33 && routeTy <= 35 && routeTx >= 23 && routeTx <= 27 && tcx > routeTx)
                                {
                                    int nxtX = routeTx + 1;
                                    if (g.IsWalkableStep(routeTx, routeTy, nxtX, routeTy))
                                    {
                                        g.SendMovement(GameDirection.Right);
                                        L("506 → pink block bypass: step Right from (" + routeTx + "," + routeTy + ") to x=" + nxtX + " (band x=23-27 y=33 not in .blaze)");
                                        route506ApproachStationaryTicks = 0;
                                        route506ApproachTwoTileOscillationTicks = 0;
                                        route506ApproachBestManhattan = int.MaxValue;
                                        route506ApproachNoManhattanProgressTicks = 0;
                                        continue;
                                    }
                                }

                                // Detect A↔B ping-pong (e.g. 26,34 ↔ 27,34) even when Manhattan occasionally improves.
                                bool twoTileOscillation = false;
                                if (route506ApproachPrevTx == int.MinValue)
                                {
                                    route506ApproachPrevTx = routeTx;
                                    route506ApproachPrevTy = routeTy;
                                    route506ApproachPrevPrevTx = int.MinValue;
                                    route506ApproachPrevPrevTy = int.MinValue;
                                    route506ApproachTwoTileOscillationTicks = 0;
                                }
                                else
                                {
                                    twoTileOscillation =
                                        route506ApproachPrevPrevTx == routeTx &&
                                        route506ApproachPrevPrevTy == routeTy &&
                                        (route506ApproachPrevTx != routeTx || route506ApproachPrevTy != routeTy);
                                    route506ApproachTwoTileOscillationTicks = twoTileOscillation
                                        ? route506ApproachTwoTileOscillationTicks + 1
                                        : 0;
                                    route506ApproachPrevPrevTx = route506ApproachPrevTx;
                                    route506ApproachPrevPrevTy = route506ApproachPrevTy;
                                    route506ApproachPrevTx = routeTx;
                                    route506ApproachPrevTy = routeTy;
                                }

                                if (route506ApproachTwoTileOscillationTicks >= 2)
                                {
                                    if (Try506SlideAlongRowTowardNorthGap(g, tcx, tcy, gx1, gx2, L, requireDifferentColumn: true))
                                    {
                                        L("506 → toward rect: detected A↔B oscillation, forcing row-slide to break loop");
                                        route506ApproachTwoTileOscillationTicks = 0;
                                        route506ApproachStationaryTicks = 0;
                                        route506ApproachBestManhattan = int.MaxValue;
                                        route506ApproachNoManhattanProgressTicks = 0;
                                        continue;
                                    }
                                    if (Try506ApproachDetourStep(g, gx1, gy1, gx2, gy2))
                                    {
                                        L("506 → toward rect: detected A↔B oscillation, forcing detour step");
                                        route506ApproachTwoTileOscillationTicks = 0;
                                        route506ApproachStationaryTicks = 0;
                                        route506ApproachBestManhattan = int.MaxValue;
                                        route506ApproachNoManhattanProgressTicks = 0;
                                        continue;
                                    }
                                }

                                // Pink NPC / missing collision can make .blaze think "north" is open on this column while the server
                                // blocks; we then never slide to a clear column. Also L1 can improve every other tick on 26↔27 loops.
                                bool tryForceNorthGapSlide =
                                    route506ApproachTwoTileOscillationTicks >= 1 ||
                                    route506ApproachStationaryTicks >= 2 ||
                                    route506ApproachNoManhattanProgressTicks >= 3;
                                if (tryForceNorthGapSlide &&
                                    Try506SlideAlongRowTowardNorthGap(g, tcx, tcy, gx1, gx2, L, requireDifferentColumn: true))
                                {
                                    route506ApproachStationaryTicks = 0;
                                    route506ApproachBestManhattan = int.MaxValue;
                                    route506ApproachNoManhattanProgressTicks = 0;
                                    continue;
                                }

                                if (Try506PreferredCardinalTowardClamp(g, tcx, tcy))
                                {
                                    route506ApproachStationaryTicks = 0;
                                    route506ApproachBestManhattan = int.MaxValue;
                                    route506ApproachNoManhattanProgressTicks = 0;
                                    continue;
                                }

                                // LedgeDown (and similar) often blocks north from the whole south row except at a gap — A* may
                                // ping-pong L/R on adjacent tiles. Scan the row for any column where north is legal, then walk there.
                                if (Try506SlideAlongRowTowardNorthGap(g, tcx, tcy, gx1, gx2, L))
                                {
                                    route506ApproachStationaryTicks = 0;
                                    route506ApproachBestManhattan = int.MaxValue;
                                    route506ApproachNoManhattanProgressTicks = 0;
                                    continue;
                                }

                                int manhattanToRect = Math.Abs(routeTx - tcx) + Math.Abs(routeTy - tcy);
                                if (manhattanToRect < route506ApproachBestManhattan)
                                {
                                    route506ApproachBestManhattan = manhattanToRect;
                                    route506ApproachNoManhattanProgressTicks = 0;
                                }
                                else
                                    route506ApproachNoManhattanProgressTicks++;

                                // Far from a small grind rect, A*/greedy can repeat one step the server rejects — mirror 501 unstick.
                                if (route506ApproachPrevTx == int.MinValue)
                                {
                                    route506ApproachPrevTx = routeTx;
                                    route506ApproachPrevTy = routeTy;
                                    route506ApproachStationaryTicks = 0;
                                }
                                else if (routeTx == route506ApproachPrevTx && routeTy == route506ApproachPrevTy)
                                    route506ApproachStationaryTicks++;
                                else
                                {
                                    route506ApproachStationaryTicks = 0;
                                    route506ApproachPrevTx = routeTx;
                                    route506ApproachPrevTy = routeTy;
                                }

                                bool unstick506Approach = route506ApproachStationaryTicks >= Grass501StuckThresholdTicks
                                    || route506ApproachNoManhattanProgressTicks >= Grass501StuckThresholdTicks;
                                if (route506ApproachStationaryTicks == Grass501StuckThresholdTicks)
                                    L("506 → toward rect: tile (" + routeTx + "," + routeTy + ") unchanged " + route506ApproachStationaryTicks + " ticks — random unstick before replan");
                                if (route506ApproachNoManhattanProgressTicks == Grass501StuckThresholdTicks)
                                    L("506 → toward rect: L1 to nearest (" + tcx + "," + tcy + ") stuck at " + manhattanToRect + " for " + route506ApproachNoManhattanProgressTicks + " ticks (e.g. east/west ping-pong) — unstick before replan");

                                if (unstick506Approach)
                                {
                                    // forceUnstick without grind box used full-map TryRandomEscapeStep — could step west/south
                                    // outside the configured rect (e.g. (29,22)→(28,22) or (29,23)→(29,24)) then ping-pong back.
                                    StepToward(g, pathfinding, tcx, tcy, true, grindUnstickBox: true, unstickMinX: gx1, unstickMaxX: gx2, unstickMinY: gy1, unstickMaxY: gy2);
                                    route506ApproachNoManhattanProgressTicks = 0;
                                }
                                else if (Try506ApproachDetourStep(g, gx1, gy1, gx2, gy2))
                                    L("506 → approach: step toward rect blocked — detour (ledge/wall)");
                                else
                                    StepToward(g, pathfinding, tcx, tcy, false);
                                L("506 → toward grind rect nearest (" + tcx + "," + tcy + ")  box [" + gx1 + "," + gy1 + "]–[" + gx2 + "," + gy2 + "]");
                            }
                            else
                            {
                                route506ApproachPrevTx = int.MinValue;
                                route506ApproachPrevTy = int.MinValue;
                                route506ApproachPrevPrevTx = int.MinValue;
                                route506ApproachPrevPrevTy = int.MinValue;
                                route506ApproachTwoTileOscillationTicks = 0;
                                route506ApproachStationaryTicks = 0;
                                route506ApproachBestManhattan = int.MaxValue;
                                route506ApproachNoManhattanProgressTicks = 0;
                                if (route506RoamPrevTx == int.MinValue)
                                {
                                    route506RoamPrevTx = routeTx;
                                    route506RoamPrevTy = routeTy;
                                    route506RoamStationaryTicks = 0;
                                }
                                else if (routeTx == route506RoamPrevTx && routeTy == route506RoamPrevTy)
                                    route506RoamStationaryTicks++;
                                else
                                {
                                    route506RoamPrevTx = routeTx;
                                    route506RoamPrevTy = routeTy;
                                    route506RoamStationaryTicks = 0;
                                }

                                if (route506RoamStationaryTicks >= Corridor505HardLoopThresholdTicks)
                                {
                                    L("506 → roam in rect: tile (" + routeTx + "," + routeTy + ") unchanged "
                                      + route506RoamStationaryTicks + " ticks — extended sync + pause "
                                      + Corridor505HardLoopPauseMs + "ms");
                                    g.PrepareNextMovementWithImmediateMapSync();
                                    g.TriggerSyncMovementNow(GameDirection.Up);
                                    route506RoamStationaryTicks = 0;
                                    await Task.Delay(Corridor505HardLoopPauseMs, ct).ConfigureAwait(false);
                                    continue;
                                }

                                if (route506RoamStationaryTicks >= 3)
                                {
                                    g.PrepareNextMovementWithImmediateMapSync();
                                    bool forced = false;
                                    if (routeTx >= gx2 && g.IsWalkableStep(routeTx, routeTy, routeTx - 1, routeTy))
                                    {
                                        g.SendMovement(GameDirection.Left);
                                        forced = true;
                                    }
                                    else if (routeTx <= gx1 && g.IsWalkableStep(routeTx, routeTy, routeTx + 1, routeTy))
                                    {
                                        g.SendMovement(GameDirection.Right);
                                        forced = true;
                                    }
                                    else if (Try506RoamStepInsideGrindRect(g, pathfinding, gx1, gx2, gy1, gy2, allowBoundedRandom: false))
                                        forced = true;

                                    if (forced)
                                    {
                                        L("506 → roam in rect: tile unchanged " + route506RoamStationaryTicks + " ticks at (" + routeTx + "," + routeTy + ") — forced opposite in-box step");
                                        route506RoamStationaryTicks = 0;
                                        continue;
                                    }
                                }
                                // Simple local roam: try a small step within the rectangle.
                                // Special case: a 1-row 2-tile rect (e.g. 19,29–20,29) should just bounce between those two tiles.
                                // Avoid any “random unstick” behavior so it never wanders to other tiles.
                                if (gy1 == gy2 && gx2 == gx1 + 1)
                                {
                                    if (routeTx == gx1 && g.IsWalkableStep(routeTx, routeTy, gx2, routeTy))
                                        g.SendMovement(GameDirection.Right);
                                    else if (routeTx == gx2 && g.IsWalkableStep(routeTx, routeTy, gx1, routeTy))
                                        g.SendMovement(GameDirection.Left);
                                    else if (!Try506RoamStepInsideGrindRect(g, pathfinding, gx1, gx2, gy1, gy2, allowBoundedRandom: false))
                                        L("506 → roam in rect: 2-tile row but no in-box .blaze step from (" + routeTx + "," + routeTy + ")");
                                    continue;
                                }

                                int toTx = routeTx, toTy = routeTy;
                                int midY = gy1 + (gy2 - gy1) / 2;
                                // Thin rects (e.g. two rows y=29–30): midY == gy1, so the old logic treated the north row
                                // as "mid" and only tried lateral moves — never Down into the second row first. On a corner
                                // like (15,29) with Right NPC/collision blocked, that devolved to pathfind / unstick and
                                // could hammer Left off the west edge. Prefer stepping off the north/south rim when
                                // multi-row and the in-rect vertical step is walkable.
                                if (gy2 > gy1)
                                {
                                    if (routeTy == gy1 && g.IsWalkableStep(routeTx, routeTy, routeTx, routeTy + 1))
                                        toTy = routeTy + 1;
                                    else if (routeTy == gy2 && g.IsWalkableStep(routeTx, routeTy, routeTx, routeTy - 1))
                                        toTy = routeTy - 1;
                                }
                                if (toTx == routeTx && toTy == routeTy)
                                {
                                    if (routeTy < midY)
                                    {
                                        int ny = routeTy + 1;
                                        if (ny <= gy2)
                                            toTy = ny;
                                    }
                                    else if (routeTy > midY)
                                    {
                                        int ny = routeTy - 1;
                                        if (ny >= gy1)
                                            toTy = ny;
                                    }
                                    else if (routeTx > gx1 && g.IsWalkableStep(routeTx, routeTy, routeTx - 1, routeTy))
                                        toTx = routeTx - 1;
                                    else if (routeTx < gx2 && g.IsWalkableStep(routeTx, routeTy, routeTx + 1, routeTy))
                                        toTx = routeTx + 1;
                                }

                                bool roamDestInBox = toTx >= gx1 && toTx <= gx2 && toTy >= gy1 && toTy <= gy2;

                                // No chosen offset (mid-row + laterals blocked, etc.): toTx/toTy stay on current tile — never send a fake vertical step.
                                if (toTx == routeTx && toTy == routeTy)
                                {
                                    if (!Try506RoamStepInsideGrindRect(g, pathfinding, gx1, gx2, gy1, gy2, true))
                                        L("506 → roam in rect: no in-box .blaze step from (" + routeTx + "," + routeTy + ") — check collision / sync");
                                }
                                else if (roamDestInBox && g.IsWalkableStep(routeTx, routeTy, toTx, toTy))
                                {
                                    if (toTx != routeTx)
                                        g.SendMovement(toTx > routeTx ? GameDirection.Right : GameDirection.Left);
                                    else
                                        g.SendMovement(toTy > routeTy ? GameDirection.Down : GameDirection.Up);
                                }
                                else
                                {
                                    // Planned nudge rejected (.blaze vs server): stay inside the grind box — do not full-map A*
                                    // (would e.g. step Up out of the rect toward center x, then the server rejects and the tile never changes).
                                    if (!Try506RoamStepInsideGrindRect(g, pathfinding, gx1, gx2, gy1, gy2, true))
                                        L("506 → roam in rect: blocked plan + no in-box fallback from (" + routeTx + "," + routeTy + ")");
                                }
                            }
                        }
                    }
                    else
                    {
#if DEBUG
                        L($"[DBG] map={m} idle pos=({tx},{ty}) (expected {MapHealInterior}, {MapCorridor}, {MapGrass}, {MapRoute506}, or {MapEventInstance1000001} for botting"
                          + (routeEventDungeon502Chain ? $", or event chain {MapEventHall502}/{MapEventHall503}/{MapEventInterior5030001}" : "")
                          + ")");
#endif
                        L("Idle — mapId=" + m + " (start bot on heal map 5050001 or event map " + MapEventInstance1000001 + ")");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                L("Cancelled.");
            }
            finally
            {
                if (g != null && g.IsLoggedIn && g.MovementSyncEveryNSteps != initialMovementSyncEveryNSteps)
                    g.MovementSyncEveryNSteps = initialMovementSyncEveryNSteps;
                if (g != null && g.IsLoggedIn && g.ExtendedMapSyncMovementEnabled != initialExtendedMapSyncMovementEnabled)
                    g.ExtendedMapSyncMovementEnabled = initialExtendedMapSyncMovementEnabled;
            }
        }

        /// <summary>
        /// Single step staying inside the grind rectangle. Never uses full-map <see cref="PboPathfinding.TryStepOnceToward"/> —
        /// that can pick e.g. <see cref="GameDirection.Up"/> off the north rim to route around an east block, leaving the box
        /// in .blaze while the server rejects the move (tile unchanged, endless Up in logs).
        /// </summary>
        private static bool Try506RoamStepInsideGrindRect(GameClient g, PboPathfinding pf, int gx1, int gx2, int gy1, int gy2, bool allowBoundedRandom)
        {
            int px = g.GetPlayerTileX();
            int py = g.GetPlayerTileY();
            bool InBox(int tx, int ty) => tx >= gx1 && tx <= gx2 && ty >= gy1 && ty <= gy2;

            bool TrySend(GameDirection d, int tx, int ty)
            {
                if (!InBox(tx, ty) || !g.IsWalkableStep(px, py, tx, ty)) return false;
                g.SendMovement(d);
                return true;
            }

            if (gy2 > gy1)
            {
                if (py == gy1 && TrySend(GameDirection.Down, px, py + 1)) return true;
                if (py == gy2 && TrySend(GameDirection.Up, px, py - 1)) return true;
            }

            int cx = (gx1 + gx2) / 2;
            int cy = (gy1 + gy2) / 2;
            if (px < cx && TrySend(GameDirection.Right, px + 1, py)) return true;
            if (px > cx && TrySend(GameDirection.Left, px - 1, py)) return true;
            if (py < cy && TrySend(GameDirection.Down, px, py + 1)) return true;
            if (py > cy && TrySend(GameDirection.Up, px, py - 1)) return true;

            foreach (GameDirection d in new[] { GameDirection.Right, GameDirection.Left, GameDirection.Down, GameDirection.Up })
            {
                int tx = px, ty = py;
                d.ApplyToCoords(ref tx, ref ty);
                if (TrySend(d, tx, ty)) return true;
            }

            if (allowBoundedRandom && pf != null && g.LoadedBlazeMap != null &&
                pf.TryRandomEscapeStepBounded(gx1, gx2, gy1, gy2, allowUnboundedFallback: false))
                return true;
            return false;
        }

        /// <summary>
        /// One step on the dominant axis toward the clamp target (tcx,tcy) when <see cref="GameClient.IsWalkableStep"/> agrees.
        /// Runs before A*/greedy in 506 approach so we do not oscillate laterally while north/south (or east/west) is still free.
        /// </summary>
        private static bool Try506PreferredCardinalTowardClamp(GameClient g, int tcx, int tcy)
        {
            int px = g.GetPlayerTileX();
            int py = g.GetPlayerTileY();
            if (px == tcx && py == tcy)
                return false;
            int adx = Math.Abs(px - tcx);
            int ady = Math.Abs(py - tcy);
            bool vertFirst = ady >= adx;
            for (int pass = 0; pass < 2; pass++)
            {
                bool tryVertical = (pass == 0) == vertFirst;
                if (tryVertical)
                {
                    if (py > tcy && g.IsWalkableStep(px, py, px, py - 1))
                    {
                        g.SendMovement(GameDirection.Up);
                        return true;
                    }
                    if (py < tcy && g.IsWalkableStep(px, py, px, py + 1))
                    {
                        g.SendMovement(GameDirection.Down);
                        return true;
                    }
                }
                else
                {
                    if (px < tcx && g.IsWalkableStep(px, py, px + 1, py))
                    {
                        g.SendMovement(GameDirection.Right);
                        return true;
                    }
                    if (px > tcx && g.IsWalkableStep(px, py, px - 1, py))
                    {
                        g.SendMovement(GameDirection.Left);
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// When north toward the grind box is blocked on this column (e.g. <c>LedgeDown</c> on the tile above) but another
        /// column on the same row allows <see cref="GameClient.IsWalkableStep"/>(x,py → x,py-1), step left/right toward the
        /// nearest such x (tie-break: closer to <paramref name="tcx"/>).
        /// <paramref name="requireDifferentColumn"/>: only consider <c>x ≠</c> current column and skip the "north already
        /// open here" early exit — use after stalls when .blaze disagrees with live collision (NPC pink blocks on 506).
        /// </summary>
        private static bool Try506SlideAlongRowTowardNorthGap(GameClient g, int tcx, int tcy, int gx1, int gx2, Action<string> log, bool requireDifferentColumn = false)
        {
            var map = g.LoadedBlazeMap;
            if (map == null) return false;
            int px = g.GetPlayerTileX();
            int py = g.GetPlayerTileY();
            if (py <= tcy) return false;
            if (!requireDifferentColumn && g.IsWalkableStep(px, py, px, py - 1)) return false;

            int w = map.Width;
            int bestX = int.MaxValue;
            int bestDist = int.MaxValue;
            int bestTie = int.MaxValue;
            for (int x = 0; x < w; x++)
            {
                if (requireDifferentColumn && x == px) continue;
                if (!g.IsWalkableStep(x, py, x, py - 1)) continue;
                int d = Math.Abs(x - px);
                int tie = Math.Abs(x - tcx);
                if (d < bestDist || (d == bestDist && tie < bestTie))
                {
                    bestDist = d;
                    bestTie = tie;
                    bestX = x;
                }
            }
            if (bestX == int.MaxValue) return false;
            if (bestX < px)
            {
                if (!g.IsWalkableStep(px, py, px - 1, py)) return false;
                g.SendMovement(GameDirection.Left);
                if (log != null)
                    log("506 → approach: north blocked at (" + px + "," + py + ") — slide Left toward climbable column x=" + bestX + " (grind x " + gx1 + "–" + gx2 + ")");
                return true;
            }
            if (bestX > px)
            {
                if (!g.IsWalkableStep(px, py, px + 1, py)) return false;
                g.SendMovement(GameDirection.Right);
                if (log != null)
                    log("506 → approach: north blocked at (" + px + "," + py + ") — slide Right toward climbable column x=" + bestX + " (grind x " + gx1 + "–" + gx2 + ")");
                return true;
            }
            return false;
        }

        /// <summary>
        /// When the straight step toward the closest tile on the grind rect is blocked (ledge, NPC, collision),
        /// take one orthogonal step along the obstacle so pathfinding can find a gap (common south of a thin rect on 506).
        /// Tile Y: smaller = north; <see cref="GameDirection.Up"/> decreases Y.
        /// </summary>
        private static bool Try506ApproachDetourStep(GameClient g, int gx1, int gy1, int gx2, int gy2)
        {
            if (g.LoadedBlazeMap == null) return false;
            int px = g.GetPlayerTileX();
            int py = g.GetPlayerTileY();
            int tcx = Math.Max(gx1, Math.Min(gx2, px));
            int tcy = Math.Max(gy1, Math.Min(gy2, py));

            if (py > tcy && !g.IsWalkableStep(px, py, px, py - 1))
            {
                if (px > tcx && g.IsWalkableStep(px, py, px - 1, py)) { g.SendMovement(GameDirection.Left); return true; }
                if (px < tcx && g.IsWalkableStep(px, py, px + 1, py)) { g.SendMovement(GameDirection.Right); return true; }
                if (g.IsWalkableStep(px, py, px - 1, py)) { g.SendMovement(GameDirection.Left); return true; }
                if (g.IsWalkableStep(px, py, px + 1, py)) { g.SendMovement(GameDirection.Right); return true; }
                return false;
            }

            if (py < tcy && !g.IsWalkableStep(px, py, px, py + 1))
            {
                if (px > tcx && g.IsWalkableStep(px, py, px - 1, py)) { g.SendMovement(GameDirection.Left); return true; }
                if (px < tcx && g.IsWalkableStep(px, py, px + 1, py)) { g.SendMovement(GameDirection.Right); return true; }
                if (g.IsWalkableStep(px, py, px - 1, py)) { g.SendMovement(GameDirection.Left); return true; }
                if (g.IsWalkableStep(px, py, px + 1, py)) { g.SendMovement(GameDirection.Right); return true; }
                return false;
            }

            if (px < tcx && !g.IsWalkableStep(px, py, px + 1, py))
            {
                if (py > tcy && g.IsWalkableStep(px, py, px, py - 1)) { g.SendMovement(GameDirection.Up);   return true; }
                if (py < tcy && g.IsWalkableStep(px, py, px, py + 1)) { g.SendMovement(GameDirection.Down); return true; }
                if (g.IsWalkableStep(px, py, px, py - 1)) { g.SendMovement(GameDirection.Up);   return true; }
                if (g.IsWalkableStep(px, py, px, py + 1)) { g.SendMovement(GameDirection.Down); return true; }
                return false;
            }

            if (px > tcx && !g.IsWalkableStep(px, py, px - 1, py))
            {
                if (py > tcy && g.IsWalkableStep(px, py, px, py - 1)) { g.SendMovement(GameDirection.Up);   return true; }
                if (py < tcy && g.IsWalkableStep(px, py, px, py + 1)) { g.SendMovement(GameDirection.Down); return true; }
                if (g.IsWalkableStep(px, py, px, py - 1)) { g.SendMovement(GameDirection.Up);   return true; }
                if (g.IsWalkableStep(px, py, px, py + 1)) { g.SendMovement(GameDirection.Down); return true; }
                return false;
            }

            return false;
        }

        // ──────────────────────────────────────────────────────────────────────────────────
        // Shared movement helpers used by all map branches
        // ──────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// General-purpose single step toward (<paramref name="x"/>,<paramref name="y"/>).
        /// When <paramref name="forceUnstick"/> is true, fires a random escape step first so
        /// A*/greedy does not re-attempt a server-rejected tile.
        /// <paramref name="grindUnstickBox"/>: bound the random escape step to the grind
        /// rectangle so an unstick on a small rect cannot wander outside it.
        /// </summary>
        private static void StepToward(
            GameClient g, PboPathfinding pf, int x, int y, bool forceUnstick,
            bool grindUnstickBox = false,
            int unstickMinX = 0, int unstickMaxX = 0,
            int unstickMinY = 0, int unstickMaxY = 0)
        {
            int px = g.GetPlayerTileX();
            int py = g.GetPlayerTileY();
            if (px == x && py == y) return;

            if (forceUnstick && pf != null && g.LoadedBlazeMap != null)
            {
                bool escaped = grindUnstickBox
                    ? pf.TryRandomEscapeStepBounded(unstickMinX, unstickMaxX, unstickMinY, unstickMaxY, allowUnboundedFallback: true)
                    : pf.TryRandomEscapeStep();
                if (escaped) return;
            }

            if (pf != null && g.LoadedBlazeMap != null)
            {
                if (pf.TryStepOnceToward(x, y)) return;
            }

            // Greedy fallback — same preference order as before, but only if IsWalkableStep allows the edge
            // (avoids hammering server-only red tiles missing from .blaze).
            int dx = x - px;
            int dy = y - py;
            bool TryGreedy(GameDirection dir)
            {
                int nx = px, ny = py;
                dir.ApplyToCoords(ref nx, ref ny);
                if (!g.IsWalkableStep(px, py, nx, ny)) return false;
                g.SendMovement(dir);
                return true;
            }
            if (Math.Abs(dy) >= Math.Abs(dx))
            {
                if      (dy < 0 && TryGreedy(GameDirection.Up)) return;
                else if (dy > 0 && TryGreedy(GameDirection.Down)) return;
                else if (dx < 0 && TryGreedy(GameDirection.Left)) return;
                else if (dx > 0 && TryGreedy(GameDirection.Right)) return;
            }
            else
            {
                if      (dx < 0 && TryGreedy(GameDirection.Left)) return;
                else if (dx > 0 && TryGreedy(GameDirection.Right)) return;
                else if (dy < 0 && TryGreedy(GameDirection.Up)) return;
                else if (dy > 0 && TryGreedy(GameDirection.Down)) return;
            }
        }

        /// <summary>
        /// Step toward grind perimeter tile with bounded unstick (keeps random escape inside
        /// the grind region ± 2-tile margin supplied by the caller).
        /// </summary>
        private static void StepTowardGrind(
            GameClient g, PboPathfinding pf, int x, int y, bool forceUnstick,
            int unstickMinX, int unstickMaxX, int unstickMinY, int unstickMaxY)
        {
            StepToward(g, pf, x, y, forceUnstick,
                grindUnstickBox: true,
                unstickMinX: unstickMinX, unstickMaxX: unstickMaxX,
                unstickMinY: unstickMinY, unstickMaxY: unstickMaxY);
        }

        /// <summary>
        /// Prepare extended map+sync for first step on map 501 (grass) without hard-coding
        /// a direction — (77,4) north is solid so Up would stall; the caller's next grind step
        /// picks the direction.
        /// </summary>
        private static void Send501FirstExtendedResync(GameClient g, int tx, int ty, Action<string> log, string msg)
        {
            g.PrepareNextMovementWithImmediateMapSync();
            log?.Invoke(msg + " pos=(" + tx + "," + ty + ")");
        }

        /// <summary>
        /// Step toward the finale target on map 501 while avoiding the solid row-9 block at
        /// tiles (78–80, 9).  When the player is on row 9 in that x-band, step Up or Down
        /// off the row first before resuming normal pathfinding.
        /// East-nurse finale (<see cref="FinaleFirstSlotFaintHealTx"/>,<see cref="FinaleFirstSlotFaintHealTy"/>): scripted detour
        /// (51,6)→(51,12)→(60,12) then A*/greedy toward the nurse (avoids red at 52,6 and similar).
        /// </summary>
        private static void StepToward501EastFinaleAvoidRow9Block(
            GameClient g, PboPathfinding pf, int x, int y, bool forceUnstick)
        {
            int px = g.GetPlayerTileX();
            int py = g.GetPlayerTileY();
            if (py == 9 && px >= 78 && px <= 80)
            {
                // Row 9 is solid in this x-band — step off it first.
                if (g.IsWalkableStep(px, py, px, py - 1))
                    g.SendMovement(GameDirection.Up);
                else if (g.IsWalkableStep(px, py, px, py + 1))
                    g.SendMovement(GameDirection.Down);
                else
                    StepToward(g, pf, x, y, forceUnstick);
                return;
            }

            bool eastNurseFinale = x == FinaleFirstSlotFaintHealTx && y == FinaleFirstSlotFaintHealTy;
            if (eastNurseFinale)
            {
                if (px == Map501FinaleDetourAlignDownTx && py == Map501FinaleDetourAlignDownFromY)
                {
                    if (g.IsWalkableStep(px, py, px, py + 1))
                    {
                        g.SendMovement(GameDirection.Down);
                        return;
                    }
                }
                if (px == Map501FinaleDetourColX && py >= Map501FinaleDetourColMinY && py < Map501FinaleDetourRowY)
                {
                    if (g.IsWalkableStep(px, py, px, py + 1))
                    {
                        g.SendMovement(GameDirection.Down);
                        return;
                    }
                }
                if (py == Map501FinaleDetourRowY && px >= Map501FinaleDetourColX && px < Map501FinaleDetourEndX)
                {
                    if (g.IsWalkableStep(px, py, px + 1, py))
                    {
                        g.SendMovement(GameDirection.Right);
                        return;
                    }
                }
            }

            StepToward(g, pf, x, y, forceUnstick);
        }

        /// <summary>
        /// Move toward a target on map 505 corridor with east-band alignment and west-exit
        /// extended sync.
        /// <list type="bullet">
        ///   <item>East band (x ≥ <see cref="CorridorEastBandMinX"/>, y &lt; <see cref="CorridorWestClearTileY"/>):
        ///     cannot walk west yet — step Down first to align to a clear row.</item>
        ///   <item>First move toward the west exit: flag extended map+sync so the warp tile
        ///     registers correctly.</item>
        /// </list>
        /// </summary>
        private static void StepToward505CorridorTarget(
            GameClient g, PboPathfinding pf, int targetX, int targetY, ref bool exitWestSynced)
        {
            int px = g.GetPlayerTileX();
            int py = g.GetPlayerTileY();

            // Shallow row y=5 toward healer / PP tiles west of the player: server blocks (16,5) while .blaze may allow it
            // (see GameClient.Map505AvoidStepTx1). If west is rejected but Down opens, align to y≥6 then pathfind west.
            if (g.CurrentMapId == MapCorridor && py == 5 && targetY == 5 && targetX < px
                && !g.IsWalkableStep(px, py, px - 1, py)
                && g.IsWalkableStep(px, py, px, py + 1))
            {
                g.SendMovement(GameDirection.Down);
                exitWestSynced = false;
                return;
            }

            // East-band rule: heading west but still in high-x / low-y zone — align south first.
            if (targetX <= CorridorEastBandMinX && px >= CorridorEastBandMinX && py < CorridorWestClearTileY)
            {
                g.SendMovement(GameDirection.Down);
                exitWestSynced = false;
                return;
            }

            // First step heading west out of the corridor: use extended sync to register warp.
            if (targetX <= CorridorEastBandMinX && !exitWestSynced)
            {
                g.PrepareNextMovementWithImmediateMapSync();
                exitWestSynced = true;
            }

            StepToward(g, pf, targetX, targetY, false);
        }
    }
}
   