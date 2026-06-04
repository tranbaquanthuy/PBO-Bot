using System;
using System.Threading;
using System.Threading.Tasks;
using PBOProtocol;

namespace PPOBot
{
    /// <summary>
    /// Dedicated route preset: "1000004 Easter Island #4".
    /// Map logic:
    /// - 1000004: heal trip → (39,30), else grind line (31,30) ↔ (31,29)
    /// - 1000002: heal trip → (87,36), else → (0,22)
    /// - 1000001: heal trip → nurse stand (36,19) and heal via NPC prompt, else → (0,29)
    /// Heal-trip threshold: party faint-or-no-PP count ≥ (teamSize - 2), clamped to at least 1.
    /// </summary>
    public static class PboEasterIsland4RouteRoutine
    {
        public const int Map1000004 = 1000004;
        public const int Map1000002 = 1000002;
        public const int Map1000001 = 1000001;

        private const int Map1000004HealTx = 39;
        private const int Map1000004HealTy = 30;
        private const int Map1000004GrindTxA = 31;
        private const int Map1000004GrindTyA = 30;
        private const int Map1000004GrindTxB = 31;
        private const int Map1000004GrindTyB = 29;

        private const int Map1000002HealTx = 87;
        private const int Map1000002HealTy = 36;
        private const int Map1000002NoHealTx = 0;
        private const int Map1000002NoHealTy = 22;

        private const int Map1000001NoHealTx = 0;
        private const int Map1000001NoHealTy = 29;
        private const int Map1000001HealStandTx = 36;
        private const int Map1000001HealStandTy = 19;
        private const int Map1000001HealNpcInteractMapId = 1000001;

        private static int ComputeHealTripThresholdTeamMinusTwo(GameClient g)
        {
            int teamSize = g?.Party?.Count ?? 0;
            int threshold = teamSize - 2;
            return threshold < 1 ? 1 : threshold;
        }

        private static bool NeedHealTripTeamMinusTwo(GameClient g)
        {
            int threshold = ComputeHealTripThresholdTeamMinusTwo(g);
            return g.GetPartyFaintOrNoPpCountForHeal() >= threshold;
        }

        private static bool TryMoveIfWalkable(GameClient g, int fromTx, int fromTy, GameDirection dir)
        {
            int toTx = fromTx, toTy = fromTy;
            dir.ApplyToCoords(ref toTx, ref toTy);
            if (!g.IsWalkableStep(fromTx, fromTy, toTx, toTy))
                return false;
            g.SendMovement(dir);
            return true;
        }

        private static void StepTowardGreedy(GameClient g, int targetTx, int targetTy, Random rand)
        {
            int tx = g.GetPlayerTileX();
            int ty = g.GetPlayerTileY();
            if (tx == targetTx && ty == targetTy)
                return;

            int startDist = Math.Abs(targetTx - tx) + Math.Abs(targetTy - ty);

            // Deterministic preference to avoid oscillation near a blocked tile:
            // - pick the walkable neighbor with the smallest resulting manhattan distance
            // - on ties, prefer moving along the dominant axis (usually X toward target)
            // - final tie-breaker: stable direction order (L,R,U,D)
            GameDirection[] dirs = { GameDirection.Left, GameDirection.Right, GameDirection.Up, GameDirection.Down };
            int bestDist = int.MaxValue;
            int bestAxisScore = int.MinValue;
            GameDirection bestDir = default;
            bool found = false;

            int dxAbs = Math.Abs(targetTx - tx);
            int dyAbs = Math.Abs(targetTy - ty);
            bool preferX = dxAbs >= dyAbs;

            for (int i = 0; i < dirs.Length; i++)
            {
                int toTx = tx, toTy = ty;
                dirs[i].ApplyToCoords(ref toTx, ref toTy);
                if (!g.IsWalkableStep(tx, ty, toTx, toTy))
                    continue;

                int dist = Math.Abs(targetTx - toTx) + Math.Abs(targetTy - toTy);
                if (dist > startDist)
                    continue; // never take a step that increases distance in greedy mode

                int axisScore;
                if (preferX)
                    axisScore = (toTx != tx) ? 2 : (toTy != ty ? 1 : 0);
                else
                    axisScore = (toTy != ty) ? 2 : (toTx != tx ? 1 : 0);

                if (!found || dist < bestDist || (dist == bestDist && axisScore > bestAxisScore))
                {
                    found = true;
                    bestDist = dist;
                    bestAxisScore = axisScore;
                    bestDir = dirs[i];
                }
            }

            if (found)
            {
                g.SendMovement(bestDir);
                return;
            }

            // Fallback: random legal step (prevents hard stalls on local minima / collision corners).
            if (rand != null)
            {
                // small shuffle, then pick first walkable
                for (int i = 0; i < dirs.Length; i++)
                {
                    int j = rand.Next(i, dirs.Length);
                    GameDirection tmp = dirs[i];
                    dirs[i] = dirs[j];
                    dirs[j] = tmp;
                }
            }
            for (int i = 0; i < dirs.Length; i++)
            {
                if (TryMoveIfWalkable(g, tx, ty, dirs[i]))
                    return;
            }
        }

        /// <summary>
        /// Prefer A* pathfinding (avoids red blocks via <see cref="GameClient.IsWalkableStep"/>),
        /// with a greedy fallback when no loaded map / no path is available.
        /// </summary>
        private static void StepToward(GameClient g, PboPathfinding pathfinding, int targetTx, int targetTy, Random rand)
        {
            if (pathfinding != null && pathfinding.TryStepOnceToward(targetTx, targetTy))
                return;
            StepTowardGreedy(g, targetTx, targetTy, rand);
        }

        private static void GrindLine1000004(GameClient g, Random rand)
        {
            int tx = g.GetPlayerTileX();
            int ty = g.GetPlayerTileY();
            if (tx == Map1000004GrindTxA && ty == Map1000004GrindTyA)
            {
                StepTowardGreedy(g, Map1000004GrindTxB, Map1000004GrindTyB, rand);
                return;
            }
            if (tx == Map1000004GrindTxB && ty == Map1000004GrindTyB)
            {
                StepTowardGreedy(g, Map1000004GrindTxA, Map1000004GrindTyA, rand);
                return;
            }

            // Outside the line: go to the nearer endpoint.
            int da = Math.Abs(Map1000004GrindTxA - tx) + Math.Abs(Map1000004GrindTyA - ty);
            int db = Math.Abs(Map1000004GrindTxB - tx) + Math.Abs(Map1000004GrindTyB - ty);
            if (da <= db)
                StepTowardGreedy(g, Map1000004GrindTxA, Map1000004GrindTyA, rand);
            else
                StepTowardGreedy(g, Map1000004GrindTxB, Map1000004GrindTyB, rand);
        }

        private static void HealLoop1000001(GameClient g, PboPathfinding pathfinding, Random rand, Action<string> log)
        {
            int tx = g.GetPlayerTileX();
            int ty = g.GetPlayerTileY();

            if (tx != Map1000001HealStandTx || ty != Map1000001HealStandTy)
            {
                StepToward(g, pathfinding, Map1000001HealStandTx, Map1000001HealStandTy, rand);
                log?.Invoke("1000001 → heal trip — toward nurse stand (36,19) from (" + tx + "," + ty + ")");
                return;
            }

            // At stand: tap NPC and answer yes. We support both "pending npc id" and the inspector fallback.
            bool tapped = g.TrySendNpcInteractionMovementTap(GameDirection.Up, cooldownMs: 0, bypassCooldown: true);

            int pendingNpcId = g.PendingYesNoNpcId;
            int pendingNpcMapId = g.PendingYesNoNpcMapId;
            if (!g.AutoYesToNpcQuestions && pendingNpcMapId == Map1000001HealNpcInteractMapId)
            {
                // Harden against stale/misparsed pending ids: on 1000001 heal prompt, use the canonical npcId for this map.
                int nid = (pendingNpcId == GameClient.Map1000001HealNpcId) ? pendingNpcId : GameClient.Map1000001HealNpcId;
                g.SendYesNoResponse(true, nid, Map1000001HealNpcInteractMapId);
                log?.Invoke("1000001 → at nurse stand — tap=" + tapped + " + SendYesNoResponse(126 Yes, npcId=" + nid + ")");
                return;
            }

            g.SendYesNoHelp(yes: true, use503InspectorFallback: true);
            log?.Invoke("1000001 → at nurse stand — tap=" + tapped + " + SendYesNoHelp(126 Yes fallback)");
        }

        public static async Task RunAsync(
            GameClient g,
            int delayMs,
            CancellationToken ct,
            Action<string> log = null,
            Action onCompleted = null,
            Random rand = null,
            Func<Task> reconnectAsync = null)
        {
            void L(string msg) => log?.Invoke(msg);

            delayMs = Math.Max(50, delayMs);

            // Prefer A* when a blaze map is loaded; falls back to greedy steps otherwise.
            PboPathfinding pathfinding = null;
            int lastMapSeen = -1;
            void EnsurePathfinding()
            {
                if (pathfinding != null)
                    return;
                try
                {
                    if (g?.LoadedBlazeMap != null)
                        pathfinding = new PboPathfinding(g, rand ?? new Random());
                }
                catch
                {
                    pathfinding = null;
                }
            }
            EnsurePathfinding();

            int prevTx = int.MinValue, prevTy = int.MinValue, unchangedTicks = 0;
            DateTime map1000002LastProgressUtc = DateTime.MinValue;
            int map1000002BestDist = int.MaxValue;
            int map1000002AnchorTx = int.MinValue, map1000002AnchorTy = int.MinValue;
            int[] map1000002HistTx = new int[12];
            int[] map1000002HistTy = new int[12];
            int map1000002HistCount = 0;
            int map1000002HistIdx = 0;
            int map1000002LoopSyncEscapes = 0;
            DateTime map1000002LastSyncEscapeUtc = DateTime.MinValue;
            DateTime map1000002LastLoopDiagUtc = DateTime.MinValue;

            int grindTick = 0;
            while (!ct.IsCancellationRequested && g != null && g.IsLoggedIn)
            {
                int m = g.CurrentMapId;
                int tx = g.GetPlayerTileX();
                int ty = g.GetPlayerTileY();
                bool healTrip = NeedHealTripTeamMinusTwo(g);
                int threshold = ComputeHealTripThresholdTeamMinusTwo(g);

                // Reset per-map watchdog state and re-enable A* after warps / after blaze map finishes loading.
                if (m != lastMapSeen)
                {
                    lastMapSeen = m;
                    prevTx = int.MinValue; prevTy = int.MinValue; unchangedTicks = 0;
                    map1000002LastProgressUtc = DateTime.MinValue;
                    map1000002BestDist = int.MaxValue;
                    map1000002AnchorTx = int.MinValue; map1000002AnchorTy = int.MinValue;
                    map1000002HistCount = 0;
                    map1000002HistIdx = 0;
                    map1000002LoopSyncEscapes = 0;
                    map1000002LastSyncEscapeUtc = DateTime.MinValue;
                    EnsurePathfinding();
                }
                else if (pathfinding == null && g?.LoadedBlazeMap != null)
                {
                    // Blaze map may load a few ticks after login / warp.
                    EnsurePathfinding();
                }

                if (tx == prevTx && ty == prevTy) unchangedTicks++;
                else { prevTx = tx; prevTy = ty; unchangedTicks = 0; }

                // If we're repeatedly stationary (often due to attempting a blocked red edge), escape once.
                if (unchangedTicks >= 6 && pathfinding != null)
                {
                    if (pathfinding.TryRandomEscapeStep())
                    {
                        unchangedTicks = 0;
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                if (m == Map1000004)
                {
                    if (healTrip)
                    {
                        StepToward(g, pathfinding, Map1000004HealTx, Map1000004HealTy, rand);
                        L("1000004 → heal trip(" + threshold + ") — toward (" + Map1000004HealTx + "," + Map1000004HealTy + ") from (" + tx + "," + ty + ")");
                    }
                    else
                    {
                        // Grind endpoints are very close; greedy is fine but still respects IsWalkableStep.
                        GrindLine1000004(g, rand);
                        if ((grindTick++ % 8) == 0)
                            L("1000004 → no heal trip(" + threshold + ") — grinding line (31,30)-(31,29) from (" + tx + "," + ty + ")");
                    }
                }
                else if (m == Map1000002)
                {
                    int ttx = healTrip ? Map1000002HealTx : Map1000002NoHealTx;
                    int tty = healTrip ? Map1000002HealTy : Map1000002NoHealTy;

                    // 1000002 jitter watchdog: if we loop inside a tiny neighborhood without making
                    // progress toward the target for ~5 seconds, reconnect (server/client desync / red edge hammer).
                    int dist = Math.Abs(ttx - tx) + Math.Abs(tty - ty);
                    DateTime now = DateTime.UtcNow;

                    // Record last N tiles so we can detect small-tile oscillation loops like:
                    // (51,19)↔(51,20)↔(52,20) for long stretches even though dist does not improve.
                    map1000002HistTx[map1000002HistIdx] = tx;
                    map1000002HistTy[map1000002HistIdx] = ty;
                    map1000002HistIdx = (map1000002HistIdx + 1) % map1000002HistTx.Length;
                    if (map1000002HistCount < map1000002HistTx.Length)
                        map1000002HistCount++;

                    if (map1000002LastProgressUtc == DateTime.MinValue)
                    {
                        map1000002LastProgressUtc = now;
                        map1000002BestDist = dist;
                        map1000002AnchorTx = tx;
                        map1000002AnchorTy = ty;
                    }
                    else
                    {
                        if (dist < map1000002BestDist)
                        {
                            map1000002BestDist = dist;
                            map1000002LastProgressUtc = now;
                            map1000002AnchorTx = tx;
                            map1000002AnchorTy = ty;
                        }
                        else
                        {
                            // Unique-tile loop detection in the recent history window.
                            int unique = 0;
                            for (int i = 0; i < map1000002HistCount; i++)
                            {
                                int ix = map1000002HistTx[i];
                                int iy = map1000002HistTy[i];
                                bool seen = false;
                                for (int j = 0; j < i; j++)
                                {
                                    if (map1000002HistTx[j] == ix && map1000002HistTy[j] == iy)
                                    {
                                        seen = true;
                                        break;
                                    }
                                }
                                if (!seen) unique++;
                            }

                            int jitter = Math.Abs(tx - map1000002AnchorTx) + Math.Abs(ty - map1000002AnchorTy);
                            bool loopingSmallSet = map1000002HistCount >= 8 && unique <= 4;
                            bool nearAnchor = jitter <= 6;
                            if ((loopingSmallSet || nearAnchor) && (now - map1000002LastProgressUtc).TotalSeconds >= 5)
                            {
                                // Diagnostics: log local neighbor feasibility (red-block / collision evidence).
                                if (map1000002LastLoopDiagUtc == DateTime.MinValue
                                    || (now - map1000002LastLoopDiagUtc).TotalMilliseconds >= 1500)
                                {
                                    map1000002LastLoopDiagUtc = now;
                                    int dHere = Math.Abs(ttx - tx) + Math.Abs(tty - ty);
                                    string D(GameDirection dir)
                                    {
                                        int nx = tx, ny = ty;
                                        dir.ApplyToCoords(ref nx, ref ny);
                                        int dNext = Math.Abs(ttx - nx) + Math.Abs(tty - ny);
                                        bool walk = g.IsWalkableStep(tx, ty, nx, ny);
                                        bool improves = dNext < dHere;
                                        return dir + "→(" + nx + "," + ny + ") walk=" + (walk ? "Y" : "N") + " d=" + dNext + (improves ? "↓" : "");
                                    }
                                    L("1000002[loop-diag] target=(" + ttx + "," + tty + ") here=(" + tx + "," + ty + ") d=" + dHere
                                      + " A*=" + (pathfinding != null ? "Y" : "N")
                                      + " {" + D(GameDirection.Left) + ", " + D(GameDirection.Right) + ", " + D(GameDirection.Up) + ", " + D(GameDirection.Down) + "}");
                                }

                                // First try a few "sync escape" steps to break local oscillation/desync.
                                // Reconnect is the last resort (slow + can re-enter the same loop).
                                bool canTrySyncEscape = map1000002LoopSyncEscapes < 3
                                    && (map1000002LastSyncEscapeUtc == DateTime.MinValue
                                        || (now - map1000002LastSyncEscapeUtc).TotalMilliseconds >= 2500);
                                if (canTrySyncEscape)
                                {
                                    map1000002LoopSyncEscapes++;
                                    map1000002LastSyncEscapeUtc = now;
                                    if (pathfinding != null)
                                    {
                                        g.PrepareNextMovementWithImmediateMapSync();
                                        bool escaped = pathfinding.TryRandomEscapeStep();
                                        L("1000002 → stuck loop near (" + map1000002AnchorTx + "," + map1000002AnchorTy + ")"
                                          + " bestDist=" + map1000002BestDist + " currentDist=" + dist
                                          + " uniqueTiles=" + unique + " histN=" + map1000002HistCount
                                          + " — sync-escape " + map1000002LoopSyncEscapes + "/3 ok=" + escaped);
                                    }
                                    else
                                    {
                                        // No pathfinding yet: do a conservative greedy escape without sync.
                                        StepTowardGreedy(g, tx + 1, ty, rand);
                                        L("1000002 → stuck loop (no pathfinder yet) — greedy escape step.");
                                    }

                                    // Reset loop window so we measure progress after the escape.
                                    map1000002LastProgressUtc = now;
                                    map1000002BestDist = dist;
                                    map1000002AnchorTx = tx;
                                    map1000002AnchorTy = ty;
                                    map1000002HistCount = 0;
                                    map1000002HistIdx = 0;

                                    await Task.Delay(Math.Max(250, delayMs), ct).ConfigureAwait(false);
                                    continue;
                                }

                                if (reconnectAsync == null)
                                    break;

                                L("1000002 → stuck loop near (" + map1000002AnchorTx + "," + map1000002AnchorTy + ")"
                                  + " bestDist=" + map1000002BestDist + " currentDist=" + dist
                                  + " uniqueTiles=" + unique + " histN=" + map1000002HistCount + " — reconnect.");
                                map1000002LastProgressUtc = now;
                                map1000002BestDist = int.MaxValue;
                                map1000002AnchorTx = int.MinValue;
                                map1000002AnchorTy = int.MinValue;
                                map1000002HistCount = 0;
                                map1000002HistIdx = 0;
                                await reconnectAsync().ConfigureAwait(false);
                                await Task.Delay(Math.Max(400, delayMs), ct).ConfigureAwait(false);
                                continue;
                            }
                        }
                    }

                    StepToward(g, pathfinding, ttx, tty, rand);
                    L("1000002 → " + (healTrip ? "heal trip" : "no heal trip") + "(" + threshold + ") — toward (" + ttx + "," + tty + ") from (" + tx + "," + ty + ")");
                }
                else if (m == Map1000001)
                {
                    if (healTrip)
                        HealLoop1000001(g, pathfinding, rand, log);
                    else
                    {
                        StepToward(g, pathfinding, Map1000001NoHealTx, Map1000001NoHealTy, rand);
                        L("1000001 → no heal trip(" + threshold + ") — toward (" + Map1000001NoHealTx + "," + Map1000001NoHealTy + ") from (" + tx + "," + ty + ")");
                    }
                }
                else
                {
                    // Unknown map for this preset: avoid spamming movement; just log occasionally.
                    if ((grindTick++ % 20) == 0)
                        L("Route EasterIsland#4: on map " + m + " at (" + tx + "," + ty + ") — waiting for warp.");
                }

                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }

            onCompleted?.Invoke();
        }
    }
}

