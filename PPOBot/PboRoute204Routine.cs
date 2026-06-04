using System;
using System.Threading;
using System.Threading.Tasks;
using PBOProtocol;

namespace PPOBot
{
    /// <summary>
    /// Route preset: "Route 204".
    /// Heal trip threshold is dynamic: faint-or-no-PP count >= (teamSize - 1), clamped to at least 1.
    ///
    /// Map logic:
    /// - 509:
    ///   - no heal trip: grind line (19,50) <-> (21,50)
    ///   - heal trip: go to (16,79); if stuck there, nudge Up then Down.
    /// - 507:
    ///   - no heal trip: go to (58,0)
    ///   - heal trip: go to (66,39); if stuck there, nudge Down with sync then Up.
    /// - 5070001:
    ///   - no heal trip: go to (12,25)
    ///   - heal trip: hold at (12,16) until S->C Heal_Team_Mess (33)
    ///     ("[Heal] Team restored — HP & PP"), and if stuck there before heal, nudge Down with sync then Up.
    /// </summary>
    public static class PboRoute204Routine
    {
        public const int Map509 = 509;
        public const int Map507 = 507;
        public const int Map5070001 = 5070001;

        private const int Map509GrindAx = 19;
        private const int Map509GrindAy = 50;
        private const int Map509GrindBx = 21;
        private const int Map509GrindBy = 50;
        private const int Map509HealTx = 16;
        private const int Map509HealTy = 79;

        private const int Map507NoHealTx = 58;
        private const int Map507NoHealTy = 0;
        private const int Map507HealTx = 66;
        private const int Map507HealTy = 39;

        private const int Map5070001NoHealTx = 12;
        private const int Map5070001NoHealTy = 25;
        private const int Map5070001HealTx = 12;
        private const int Map5070001HealTy = 16;

        private const int AnchorStuckTicks = 6;

        private static int ComputeHealTripThresholdTeamMinusOne(GameClient g)
        {
            int teamSize = g?.Party?.Count ?? 0;
            int threshold = teamSize - 1;
            if (threshold < 1) threshold = 1;
            return threshold;
        }

        private static bool NeedHealTripTeamMinusOne(GameClient g)
            => g.GetPartyFaintOrNoPpCountForHeal() >= ComputeHealTripThresholdTeamMinusOne(g);

        private static int Dist(int x1, int y1, int x2, int y2)
            => Math.Abs(x1 - x2) + Math.Abs(y1 - y2);

        private static void StepTowardGreedy(GameClient g, int targetTx, int targetTy)
        {
            int tx = g.GetPlayerTileX();
            int ty = g.GetPlayerTileY();
            if (tx == targetTx && ty == targetTy)
                return;

            int dx = targetTx - tx;
            int dy = targetTy - ty;

            // Prefer dominant axis first, then alternate axis.
            GameDirection[] dirs;
            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                dirs = new[]
                {
                    dx < 0 ? GameDirection.Left : GameDirection.Right,
                    dy < 0 ? GameDirection.Up : GameDirection.Down,
                    dx < 0 ? GameDirection.Right : GameDirection.Left,
                    dy < 0 ? GameDirection.Down : GameDirection.Up
                };
            }
            else
            {
                dirs = new[]
                {
                    dy < 0 ? GameDirection.Up : GameDirection.Down,
                    dx < 0 ? GameDirection.Left : GameDirection.Right,
                    dy < 0 ? GameDirection.Down : GameDirection.Up,
                    dx < 0 ? GameDirection.Right : GameDirection.Left
                };
            }

            for (int i = 0; i < dirs.Length; i++)
            {
                int nx = tx, ny = ty;
                dirs[i].ApplyToCoords(ref nx, ref ny);
                if (g.IsWalkableStep(tx, ty, nx, ny))
                {
                    g.SendMovement(dirs[i]);
                    return;
                }
            }
        }

        private static void StepToward(GameClient g, PboPathfinding pathfinding, int targetTx, int targetTy)
        {
            if (pathfinding != null && pathfinding.TryStepOnceToward(targetTx, targetTy))
                return;
            StepTowardGreedy(g, targetTx, targetTy);
        }

        private static async Task SyncNudgeDownThenUp(GameClient g, int delayMs, CancellationToken ct)
        {
            g.PrepareNextMovementWithImmediateMapSync();
            g.SendMovement(GameDirection.Down);
            await Task.Delay(Math.Max(80, delayMs / 3), ct).ConfigureAwait(false);
            g.SendMovement(GameDirection.Up);
        }

        private static async Task NudgeUpThenDown(GameClient g, int delayMs, CancellationToken ct)
        {
            g.SendMovement(GameDirection.Up);
            await Task.Delay(Math.Max(80, delayMs / 3), ct).ConfigureAwait(false);
            g.SendMovement(GameDirection.Down);
        }

        public static async Task RunAsync(
            GameClient g,
            int delayMs,
            CancellationToken ct,
            Action<string> log = null,
            Action onCompleted = null,
            Random rand = null)
        {
            delayMs = Math.Max(50, delayMs);
            void L(string msg) => log?.Invoke(msg);

            bool healedOn5070001 = false;
            void OnHealTeam()
            {
                healedOn5070001 = true;
                L("5070001: Heal_Team_Mess received (team restored).");
            }

            g.HealTeamReceived += OnHealTeam;
            L("Route 204 started.");

            int lastMap = int.MinValue;
            int lastTx = int.MinValue;
            int lastTy = int.MinValue;
            int unchanged = 0;
            int grindTick = 0;
            PboPathfinding pathfinding = null;

            void EnsurePathfinding()
            {
                if (pathfinding != null) return;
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

            try
            {
                while (!ct.IsCancellationRequested && g != null && g.IsLoggedIn)
                {
                    int mapId = g.CurrentMapId;
                    int tx = g.GetPlayerTileX();
                    int ty = g.GetPlayerTileY();
                    bool healTrip = NeedHealTripTeamMinusOne(g);
                    int healTripThreshold = ComputeHealTripThresholdTeamMinusOne(g);

                    if (mapId != lastMap)
                    {
                        lastMap = mapId;
                        unchanged = 0;
                        lastTx = tx;
                        lastTy = ty;
                        pathfinding = null;
                        EnsurePathfinding();
                        if (mapId != Map5070001)
                            healedOn5070001 = false;
                    }
                    else
                    {
                        if (pathfinding == null)
                            EnsurePathfinding();
                        if (tx == lastTx && ty == lastTy) unchanged++;
                        else
                        {
                            unchanged = 0;
                            lastTx = tx;
                            lastTy = ty;
                        }
                    }

                    if (mapId == Map509)
                    {
                        if (!healTrip)
                        {
                            // Grind line 19,50 <-> 21,50
                            if (tx == Map509GrindAx && ty == Map509GrindAy)
                                StepToward(g, pathfinding, Map509GrindBx, Map509GrindBy);
                            else if (tx == Map509GrindBx && ty == Map509GrindBy)
                                StepToward(g, pathfinding, Map509GrindAx, Map509GrindAy);
                            else
                            {
                                int da = Dist(tx, ty, Map509GrindAx, Map509GrindAy);
                                int db = Dist(tx, ty, Map509GrindBx, Map509GrindBy);
                                if (da <= db) StepToward(g, pathfinding, Map509GrindAx, Map509GrindAy);
                                else StepToward(g, pathfinding, Map509GrindBx, Map509GrindBy);
                            }
                            if ((grindTick++ % 8) == 0)
                                L("509: no heal trip(" + healTripThreshold + ") — grinding 19,50 <-> 21,50");
                        }
                        else
                        {
                            if (tx == Map509HealTx && ty == Map509HealTy && unchanged >= AnchorStuckTicks)
                            {
                                L("509: stuck at heal anchor (16,79) — nudge Up then Down.");
                                await NudgeUpThenDown(g, delayMs, ct).ConfigureAwait(false);
                                unchanged = 0;
                            }
                            else
                            {
                                StepToward(g, pathfinding, Map509HealTx, Map509HealTy);
                                if ((grindTick++ % 8) == 0)
                                    L("509: heal trip(" + healTripThreshold + ") — toward 16,79");
                            }
                        }
                    }
                    else if (mapId == Map507)
                    {
                        if (!healTrip)
                        {
                            StepToward(g, pathfinding, Map507NoHealTx, Map507NoHealTy);
                            if ((grindTick++ % 8) == 0)
                                L("507: no heal trip(" + healTripThreshold + ") — toward 58,1");
                        }
                        else
                        {
                            if (tx == Map507HealTx && ty == Map507HealTy && unchanged >= AnchorStuckTicks)
                            {
                                L("507: stuck at heal anchor (66,39) — sync Down then Up.");
                                await SyncNudgeDownThenUp(g, delayMs, ct).ConfigureAwait(false);
                                unchanged = 0;
                            }
                            else
                            {
                                StepToward(g, pathfinding, Map507HealTx, Map507HealTy);
                                if ((grindTick++ % 8) == 0)
                                    L("507: heal trip(" + healTripThreshold + ") — toward 66,39");
                            }
                        }
                    }
                    else if (mapId == Map5070001)
                    {
                        if ((grindTick % 8) == 0)
                        {
                            int healCount = g.GetPartyFaintOrNoPpCountForHeal();
                            L("5070001: healCount=" + healCount + " threshold=" + healTripThreshold + " healTrip=" + healTrip
                                + " healedMsg=" + healedOn5070001 + " pos=(" + tx + "," + ty + ")");
                        }

                        if (!healTrip)
                        {
                            StepToward(g, pathfinding, Map5070001NoHealTx, Map5070001NoHealTy);
                            if ((grindTick++ % 8) == 0)
                                L("5070001: no heal trip(" + healTripThreshold + ") — toward 12,25");
                        }
                        else
                        {
                            if (tx != Map5070001HealTx || ty != Map5070001HealTy)
                            {
                                StepToward(g, pathfinding, Map5070001HealTx, Map5070001HealTy);
                                if ((grindTick++ % 8) == 0)
                                    L("5070001: heal trip(" + healTripThreshold + ") — toward 12,16");
                            }
                            else
                            {
                                if (!healedOn5070001 && unchanged >= AnchorStuckTicks)
                                {
                                    L("5070001: waiting at 12,16 without Heal_Team_Mess — sync Down then Up.");
                                    await SyncNudgeDownThenUp(g, delayMs, ct).ConfigureAwait(false);
                                    unchanged = 0;
                                }
                                else if (!healedOn5070001 && (grindTick++ % 8) == 0)
                                {
                                    L("5070001: holding 12,16 and waiting for Heal_Team_Mess (33)...");
                                }
                            }
                        }
                    }
                    else
                    {
                        if ((grindTick++ % 12) == 0)
                            L("Route204: map " + mapId + " (" + tx + "," + ty + ") — waiting for route maps 509/507/5070001.");
                    }

                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                g.HealTeamReceived -= OnHealTeam;
            }

            onCompleted?.Invoke();
        }
    }
}
