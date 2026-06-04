using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using PBOProtocol;

namespace PPORise.Utils
{
    /// <summary>Persisted botting / manual-move options for the map tab (JSON in LocalApplicationData).</summary>
    [DataContract]
    public sealed class MapBottingSettings
    {
        [DataMember]
        public int moveDelayMs { get; set; }

        [DataMember]
        public int movementSyncEveryNSteps { get; set; }

        /// <summary>When true, N-step and grind-requested extended <c>Movement_Mess</c> (map+sync) run. Default true — minimal-only if unchecked.</summary>
        [DataMember]
        public bool extendedMapSyncMovement { get; set; }

        /// <summary>Minimum ms between extended map+sync movement pairs (server anti-spam). Default 750.</summary>
        [DataMember]
        public int extendedMovementMinIntervalMs { get; set; }

        /// <summary>0 = use N-step cadence; &gt;0 = extended sync only when tile unchanged this long (seconds), plus UI/warp/PrepareNext.</summary>
        [DataMember]
        public int extendedSyncOnlyAfterStuckSeconds { get; set; }

        /// <summary>Minimum ms between logical overworld movement steps on <see cref="GameClient"/> (real client ~<see cref="GameClient.RealClientMovementStepSpacingMsDefault"/>). 0 = no gate.</summary>
        [DataMember]
        public int movementPacketsMinSpacingMs { get; set; }

        [DataMember]
        public int grindRectX1 { get; set; }

        [DataMember]
        public int grindRectY1 { get; set; }

        [DataMember]
        public int grindRectX2 { get; set; }

        [DataMember]
        public int grindRectY2 { get; set; }

        [DataMember]
        public int grindRectSyncEveryNSteps { get; set; }

        /// <summary>Legacy field: nurse grind now uses <b>any</b> fainted for 505/501/heal routing (avoids 501↔505 warp loops). Value is still saved and shown in debug logs.</summary>
        [DataMember]
        public int healTripMinFaintedCount { get; set; }

        /// <summary>When true, heal trip threshold is computed as <c>teamSize - 1</c> (clamped), and manual heal input is disabled.</summary>
        [DataMember]
        public bool healTripUseTeamMinusOne { get; set; }

        /// <summary>With Handle battle: on wild <b>shiny</b> or <b>alpha</b>, throw ball (<see cref="shinyBallBagSlot"/> = item id) first; on <c>Poke_Cat_Fail_Mess</c> (55) then attack.</summary>
        [DataMember]
        public bool catchShinyWild { get; set; }

        /// <summary>Showdown V2 wild: auto-throw <see cref="shinyBallBagSlot"/> when <c>formIndex &gt; 0</c> and not shiny/alpha (event/alternate forms).</summary>
        [DataMember]
        public bool catchSpecialFormWild { get; set; }

        /// <summary>Ball <b>item id</b> for <c>Bat_Mov_Mes</c> <c>MoveType.ITEM</c> field 2 (e.g. 286 Poké Ball, 632 Starter Ball). JSON name kept for compatibility.</summary>
        [DataMember]
        public int shinyBallBagSlot { get; set; }

        /// <summary>Comma-separated wild dex ids to try catching in auto-handle mode (non-shiny flow).</summary>
        [DataMember]
        public string catchWildDexIdsCsv { get; set; }

        /// <summary>When true, only learn moves listed in <see cref="moveLearnAllowMovesCsv"/>.</summary>
        [DataMember]
        public bool moveLearnAllowListEnabled { get; set; }

        /// <summary>Newline/comma-separated move names to learn (e.g. "Razor Leaf"). Others are declined (459).</summary>
        [DataMember]
        public string moveLearnAllowMovesCsv { get; set; }

        /// <summary>When true, move-learn prefers replacing moves listed in <see cref="moveForgetMovesCsv"/> before using empty slots.</summary>
        [DataMember]
        public bool moveForgetListEnabled { get; set; }

        /// <summary>Newline/comma-separated move names to prefer replacing (e.g. "Growl").</summary>
        [DataMember]
        public string moveForgetMovesCsv { get; set; }

        /// <summary>When true, Handle battle prefers moves in <see cref="battlePriorityMovesCsv"/> before fallback first-usable behavior.</summary>
        [DataMember]
        public bool battlePriorityMovesEnabled { get; set; }

        /// <summary>Newline/comma-separated move names to prioritize in battle (ordered), e.g. "Pay Day".</summary>
        [DataMember]
        public string battlePriorityMovesCsv { get; set; }

        /// <summary>Named preset for nurse grind routing (e.g. "heal505_501", "heal505_506").</summary>
        [DataMember]
        public string routePresetId { get; set; }

        /// <summary>On heal trip from map 506 (505→506 route): try Escape Rope (item 107) before walking to the heal warp. Server cooldown ≈10 min; client mirrors cooldown from S→C 141.</summary>
        [DataMember]
        public bool useEscapeRopeOnHealTrip { get; set; }

        /// <summary>
        /// Bumped when defaults change so <see cref="MapBottingSettingsStore.LoadOrDefaults"/> can one-time migrate old JSON.
        /// 2 = shiny/alpha + Showdown alt-form catch default ON (2026-04).
        /// 3 = move-learn allow-list default ON (2026-04).
        /// </summary>
        [DataMember]
        public int settingsSchemaVersion { get; set; }

        public static MapBottingSettings CreateDefault()
        {
            return new MapBottingSettings
            {
                moveDelayMs = 5,
                movementSyncEveryNSteps = 5,
                extendedMapSyncMovement = true,
                extendedMovementMinIntervalMs = 750,
                extendedSyncOnlyAfterStuckSeconds = 0,
                movementPacketsMinSpacingMs = GameClient.RealClientMovementStepSpacingMsDefault,
                grindRectX1 = 66,
                grindRectY1 = 7,
                grindRectX2 = 69,
                grindRectY2 = 9,
                grindRectSyncEveryNSteps = 5,
                healTripMinFaintedCount = 2,
                healTripUseTeamMinusOne = true,
                catchShinyWild = true,
                catchSpecialFormWild = true,
                shinyBallBagSlot = 286,
                catchWildDexIdsCsv = "704,649",
                moveLearnAllowListEnabled = true,
                // Seed with common early-game learn moves (names only; ids come from S→C 66).
                moveLearnAllowMovesCsv = string.Join("\n", new[]
                {
                    "Ember",
                    "Flame Wheel",
                    "Mach Punch",
                    "Pay Day",
                    "Bite",
                    "Quick Attack",
                    "Water Gun",
                    "Aqua Jet",
                    "Take Down",
                    "Swift",
                    "Feint"
                }),
                moveForgetListEnabled = true,
                moveForgetMovesCsv = string.Join("\n", new[]
                {
                    "Fake Out",
                    "Growl"
                }),
                battlePriorityMovesEnabled = true,
                battlePriorityMovesCsv = "Pay Day",
                routePresetId = "route_204",
                useEscapeRopeOnHealTrip = true,
                settingsSchemaVersion = 3
            };
        }
    }

    public static class MapBottingSettingsStore
    {
        /// <summary>One-time migrations in <see cref="LoadOrDefaults"/> for saves below this version.</summary>
        public const int CurrentSettingsSchemaVersion = 3;

        private static readonly string[] DefaultMoveLearnAllowMoves = new[]
        {
            "Ember",
            "Flame Wheel",
            "Mach Punch",
            "Pay Day",
            "Bite",
            "Quick Attack",
            "Water Gun",
            "Aqua Jet",
            "Take Down",
            "Swift",
            "Feint"
        };

        private static readonly string[] DefaultMoveForgetMoves = new[]
        {
            "Fake Out",
            "Growl"
        };

        private static readonly string[] DefaultBattlePriorityMoves = new[]
        {
            "Pay Day"
        };

        /// <summary>
	    /// Ordered unique dex ids from the Route catch CSV (same rules as the map UI). Empty or invalid input yields an empty list.
        /// </summary>
        public static List<int> ParseCatchWildDexIdsOrdered(string catchWildDexIdsCsv)
        {
            var set = new HashSet<int>();
            var ordered = new List<int>();
            string raw = catchWildDexIdsCsv ?? string.Empty;
            string[] parts = raw.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i].Trim(), out int id)) continue;
                if (id <= 0 || id > 9999) continue;
                if (set.Add(id))
                    ordered.Add(id);
            }
            return ordered;
        }

        public static List<string> ParseMoveLearnAllowMovesOrdered(string csvOrLines)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<string>();
            string raw = csvOrLines ?? string.Empty;
            string[] parts = raw.Split(new[] { ',', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string t = (parts[i] ?? "").Trim();
                if (t.Length == 0) continue;
                if (set.Add(t))
                    ordered.Add(t);
            }
            return ordered;
        }

        public static List<string> ParseMoveForgetMovesOrdered(string csvOrLines)
            => ParseMoveLearnAllowMovesOrdered(csvOrLines);

        public static List<string> ParseBattlePriorityMovesOrdered(string csvOrLines)
            => ParseMoveLearnAllowMovesOrdered(csvOrLines);

        public static string FilePath { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PPORise",
            "map_botting_settings.json");

        public static MapBottingSettings LoadOrDefaults()
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    var d = Normalize(MapBottingSettings.CreateDefault());
                    Save(d);
                    return d;
                }

                var ser = new DataContractJsonSerializer(typeof(MapBottingSettings));
                using (var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var o = ser.ReadObject(fs) as MapBottingSettings;
                    if (o == null)
                        return Normalize(MapBottingSettings.CreateDefault());
                    var n = Normalize(o);
                    if (n.settingsSchemaVersion < CurrentSettingsSchemaVersion)
                    {
                        if (n.settingsSchemaVersion < 2)
                        {
                            n.catchShinyWild = true;
                            n.catchSpecialFormWild = true;
                        }
                        if (n.settingsSchemaVersion < 3)
                            n.moveLearnAllowListEnabled = true;
                        n.settingsSchemaVersion = CurrentSettingsSchemaVersion;
                        n = Normalize(n);
                        Save(n);
                    }
                    return n;
                }
            }
            catch
            {
                return Normalize(MapBottingSettings.CreateDefault());
            }
        }

        public static void Save(MapBottingSettings settings)
        {
            if (settings == null)
                return;
            settings = Normalize(settings);
            string dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var ser = new DataContractJsonSerializer(typeof(MapBottingSettings));
            using (var fs = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read))
                ser.WriteObject(fs, settings);
        }

        public static MapBottingSettings Normalize(MapBottingSettings s)
        {
            int md = s.moveDelayMs;
            if (md < 0) md = 0;
            if (md > 120_000) md = 120_000;

            int sync = s.movementSyncEveryNSteps;
            if (sync < 2) sync = 2;
            if (sync > 999) sync = 999;

            int extMs = s.extendedMovementMinIntervalMs;
            if (extMs <= 0) extMs = 750;
            if (extMs < 350) extMs = 350;
            if (extMs > 10_000) extMs = 10_000;

            int stuckSyncSec = s.extendedSyncOnlyAfterStuckSeconds;
            if (stuckSyncSec < 0) stuckSyncSec = 0;
            if (stuckSyncSec > 600) stuckSyncSec = 600;

            int stepPace = s.movementPacketsMinSpacingMs;
            if (stepPace < 0) stepPace = 0;
            if (stepPace > 10_000) stepPace = 10_000;

            int rSync = s.grindRectSyncEveryNSteps;
            if (rSync < 2) rSync = 2;
            if (rSync > 999) rSync = 999;

            int healN = s.healTripMinFaintedCount;
            if (healN < 1) healN = 1;
            if (healN > 6) healN = 6;

            // Legacy saves used small ints as bogus "UI slot"; wire needs catalog id (286 = Poké Ball).
            int ballSlot = s.shinyBallBagSlot;
            if (ballSlot <= 0) ballSlot = 286;

            string preset = s.routePresetId;
            if (string.IsNullOrWhiteSpace(preset))
                preset = "route_204";

            string catchSeed = string.IsNullOrWhiteSpace(s.catchWildDexIdsCsv) ? "704" : s.catchWildDexIdsCsv;
            string catchCsv = string.Join(",", ParseCatchWildDexIdsOrdered(catchSeed));

            // Migration: older settings files won't have this field → show seeded defaults in UI instead of empty.
            string allowMoves =
                string.IsNullOrWhiteSpace(s.moveLearnAllowMovesCsv)
                    ? string.Join("\n", DefaultMoveLearnAllowMoves)
                    : string.Join("\n", ParseMoveLearnAllowMovesOrdered(s.moveLearnAllowMovesCsv));

            bool hadForgetCsv = !string.IsNullOrWhiteSpace(s.moveForgetMovesCsv);
            string forgetMoves =
                hadForgetCsv
                    ? string.Join("\n", ParseMoveForgetMovesOrdered(s.moveForgetMovesCsv))
                    : string.Join("\n", DefaultMoveForgetMoves);
            bool forgetEnabled = s.moveForgetListEnabled || !hadForgetCsv;

            bool hadBattlePriorityCsv = !string.IsNullOrWhiteSpace(s.battlePriorityMovesCsv);
            string battlePriorityMoves =
                hadBattlePriorityCsv
                    ? string.Join("\n", ParseBattlePriorityMovesOrdered(s.battlePriorityMovesCsv))
                    : string.Join("\n", DefaultBattlePriorityMoves);
            bool battlePriorityEnabled = s.battlePriorityMovesEnabled || !hadBattlePriorityCsv;

            int schemaVer = s.settingsSchemaVersion;
            if (schemaVer < 0) schemaVer = 0;
            if (schemaVer > 999) schemaVer = 999;

            return new MapBottingSettings
            {
                moveDelayMs = md,
                movementSyncEveryNSteps = sync,
                extendedMapSyncMovement = s.extendedMapSyncMovement,
                extendedMovementMinIntervalMs = extMs,
                extendedSyncOnlyAfterStuckSeconds = stuckSyncSec,
                movementPacketsMinSpacingMs = stepPace,
                grindRectX1 = s.grindRectX1,
                grindRectY1 = s.grindRectY1,
                grindRectX2 = s.grindRectX2,
                grindRectY2 = s.grindRectY2,
                grindRectSyncEveryNSteps = rSync,
                healTripMinFaintedCount = healN,
                healTripUseTeamMinusOne = s.healTripUseTeamMinusOne,
                catchShinyWild = s.catchShinyWild,
                catchSpecialFormWild = s.catchSpecialFormWild,
                shinyBallBagSlot = ballSlot,
                catchWildDexIdsCsv = catchCsv,
                moveLearnAllowListEnabled = s.moveLearnAllowListEnabled,
                moveLearnAllowMovesCsv = allowMoves,
                moveForgetListEnabled = forgetEnabled,
                moveForgetMovesCsv = forgetMoves,
                battlePriorityMovesEnabled = battlePriorityEnabled,
                battlePriorityMovesCsv = battlePriorityMoves,
                routePresetId = preset,
                useEscapeRopeOnHealTrip = s.useEscapeRopeOnHealTrip,
                settingsSchemaVersion = schemaVer
            };
        }
    }
}
