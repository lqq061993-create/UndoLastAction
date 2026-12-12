using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Settings;
using Game.Input;
using UndoLastAction;

internal static class PolicyTests
{
    private sealed class HistoryItem : IGlobalUndoHistoryItem
    {
        public long TerrainBytes => 0;
        public bool HasNonTerrainPayload => true;
        public void EvictTerrain() { }
    }

    private static int s_Assertions;

    public static int Main()
    {
        VerifyHistory();
        VerifyCaptureAndKeys();
        VerifySettings();
        VerifySettingsLocalization();
        VerifyUi();
        Console.WriteLine($"UndoLastAction: {s_Assertions} assertions passed.");
        return 0;
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        s_Assertions++;
    }

    private static void VerifyHistory()
    {
        var history = new GlobalUndoHistoryStack<HistoryItem>(10, 0);
        var first = new HistoryItem();
        var second = new HistoryItem();
        history.Push(first);
        history.Push(second);
        Check(history.Peek() == second, "History is last-in, first-out.");
        history.SetMaxDepth(0);
        Check(history.Count == 1 && history.Pop() == second, "History shrinks from the oldest end and has a minimum of one.");
        history.SetMaxDepth(200);
        Check(history.MaxDepth == 20, "History maximum is twenty.");
        history.Push(first);
        history.Clear();
        Check(history.Peek() == null, "Clearing history removes all steps.");
    }

    private static void VerifyCaptureAndKeys()
    {
        var options = GlobalUndoTrackOptions.AllEnabled;
        Check(GlobalUndoPolicy.ShouldCaptureForTool(options, "Bulldoze Tool", "", false), "Vanilla capture.");
        Check(!GlobalUndoPolicy.ShouldCaptureForTool(options, "Bulldoze Tool", "", true), "Ignore replay callbacks.");
        Check(!GlobalUndoPolicy.ShouldCaptureForTool(options, "Marquee Delete", "", false), "Ignore explicit-tool callbacks.");
        Check(!GlobalUndoPolicy.ShouldCaptureForTool(options, "Move It", "", false), "Ignore external undo tools.");
        Check(GlobalUndoPolicy.ShouldYieldCtrlZ("Move It", ""), "Move It receives its own shortcut.");
        Check(!GlobalUndoPolicy.CanUseHotkeys(true, true, false, false), "Text input receives its shortcut.");
        Check(!GlobalUndoPolicy.CanUseHotkeys(true, false, true, false), "An active dialog receives its shortcut.");
        Check(!GlobalUndoPolicy.CanUseHotkeys(true, false, false, true), "External tools receive their shortcut.");
        Check(GlobalUndoPolicy.CanUseHotkeys(true, false, false, false), "Undo is enabled in the normal focused state.");
        Check(Compatibility.Classify(true, false) == CompatibilityTier.PreviewOnly &&
            Compatibility.Classify(false, true) == CompatibilityTier.Unavailable &&
            Compatibility.Classify(true, true) == CompatibilityTier.Verified, "Compatibility requires matching symbols and MVID.");

        var coalescer = new StrokeCoalescerState(3);
        coalescer.RecordApply("Terrain Tool", isBrushing: true, currentFrame: 100);
        Check(!coalescer.ShouldFinalize("Terrain Tool", isBrushing: true, appliedThisFrame: false, currentFrame: 112),
            "Active brush stroke stays coalesced within the brush window.");
        Check(coalescer.ShouldFinalize("Terrain Tool", isBrushing: true, appliedThisFrame: false, currentFrame: 113),
            "Active brush tool finalizes after exceeding the brush idle window even when ToolBaseSystem.brushing stays true.");

        Check(GlobalUndoPolicy.CanCoalesceStroke("Terrain Tool", false, false) &&
            GlobalUndoPolicy.CanCoalesceStroke("Zone Tool", false, false),
            "Terrain and Zone always allow stroke coalescing.");
        Check(GlobalUndoPolicy.CanCoalesceStroke("Object Tool", true, true) &&
            GlobalUndoPolicy.CanCoalesceStroke("Upgrade Tool", false, true) &&
            !GlobalUndoPolicy.CanCoalesceStroke("Object Tool", true, false) &&
            !GlobalUndoPolicy.CanCoalesceStroke("Upgrade Tool", false, false),
            "Object brush and Upgrade tool coalescing follow the CoalesceBrushStrokes setting.");
        Check(!GlobalUndoPolicy.CanCoalesceStroke("Object Tool", false, true) &&
            !GlobalUndoPolicy.CanCoalesceStroke("Net Tool", false, true) &&
            !GlobalUndoPolicy.CanCoalesceStroke("Bulldoze Tool", false, true),
            "Discrete clicks in Object, Net, and Bulldoze tools stay separate undo steps.");

        Check(GlobalUndoPolicy.IsAreaToolId("Area Tool") && !GlobalUndoPolicy.IsAreaToolId("Net Tool"),
            "Area tool detection recognizes CS2 Area Tool.");
        Check(GlobalUndoPolicy.ClassifyActionKind("Object Tool", false, false, false, false, false, false, hasRelocate: true, hasAreaDistrict: false) == GlobalUndoActionKind.Relocate &&
            GlobalUndoPolicy.ClassifyActionKind("Object Tool", false, false, false, false, false, true, hasRelocate: true, hasAreaDistrict: false) == GlobalUndoActionKind.Relocate &&
            GlobalUndoPolicy.ClassifyActionKind("Area Tool", false, false, false, false, false, false, hasRelocate: false, hasAreaDistrict: true) == GlobalUndoActionKind.District,
            "Relocate (with optional incidental terrain) and District classify cleanly.");
        Check(GlobalUndoPolicy.FormatActionKindCode(GlobalUndoActionKind.Relocate) == "relocate" &&
            GlobalUndoPolicy.FormatActionKindCode(GlobalUndoActionKind.District) == "district",
            "FormatActionKindCode formats relocate and district.");
        var optsNoRelocate = GlobalUndoTrackOptions.AllEnabled;
        optsNoRelocate.TrackRelocate = false;
        var optsNoDistrict = GlobalUndoTrackOptions.AllEnabled;
        optsNoDistrict.TrackAreaDistrict = false;
        Check(!GlobalUndoPolicy.IsKindTracked(optsNoRelocate, GlobalUndoActionKind.Relocate) &&
            GlobalUndoPolicy.IsKindTracked(optsNoRelocate, GlobalUndoActionKind.District) &&
            !GlobalUndoPolicy.IsKindTracked(optsNoDistrict, GlobalUndoActionKind.District) &&
            GlobalUndoPolicy.IsKindTracked(optsNoDistrict, GlobalUndoActionKind.Relocate),
            "TrackRelocate and TrackAreaDistrict toggles isolate Relocate and District tracking.");
        var phases = GlobalUndoPolicy.PlanExecutionPhases(true, true, true, hasInPlaceObjectsOrAreas: true, true, true);
        int delIdx = phases.IndexOf(GlobalUndoExecutionPhase.RestoringDeleted);
        int inPlaceObjIdx = phases.IndexOf(GlobalUndoExecutionPhase.RestoringInPlaceObjectsAndAreas);
        int zoneIdx = phases.IndexOf(GlobalUndoExecutionPhase.RestoringZoneAndTerrain);
        Check(inPlaceObjIdx > delIdx && inPlaceObjIdx < zoneIdx,
            "RestoringInPlaceObjectsAndAreas executes after RestoringDeleted and before RestoringZoneAndTerrain.");
    }

    private static void VerifySettings()
    {
        var current = new Settings(null);
        RegisterShortcut(Settings.UndoActionName, "z");
        RegisterShortcut(Settings.TogglePauseUndoActionName, "");
        RegisterShortcut(Settings.StopUndoActionName, "");
        current.UndoBinding = new ProxyBinding { action = "UndoMarqueeDelete", path = "x", modifiers = 1 };
        LegacySettingsMigrator.RestoreShortcuts(current, current);
        Check(current.UndoBinding.action == Settings.UndoActionName && current.UndoBinding.path == "x",
            "An existing custom shortcut survives the action rename.");

        int reads = 0;
        AssetDatabase.global.OnLoad = (name, target, fallback) =>
        {
            reads++;
            var legacy = (Settings)target;
            Check(name == "MarqueeDelete" && ((Settings)fallback).MaxUndoHistorySteps == 10,
                "Legacy decoding uses the normal history default.");
            // Real .coc files can omit the unchanged history field entirely.
            legacy.Language = InterfaceLanguage.SimplifiedChinese;
            legacy.UndoTrackBuild = false;
            legacy.UndoBuildings = false;
            legacy.EnableUndoProgressFx = true;
            legacy.UndoTrackTerrain = true;
            legacy.UndoBinding = new ProxyBinding { action = "UndoMarqueeDelete", path = "z", modifiers = 3 };
            legacy.TogglePauseUndoBinding = new ProxyBinding { action = "TogglePauseUndo", path = "p" };
            legacy.StopUndoBinding = new ProxyBinding { action = "StopMarqueeUndo", path = "" };
        };

        LegacySettingsMigrator.ImportOnce(null, current);
        Check(current.LegacyImportComplete && !current.UndoTrackBuild && !current.UndoBuildings && current.EnableUndoProgressFx,
            "Imports saved prefs when the history field is absent.");
        Check(current.UndoTrackTerrain && current.MaxUndoHistorySteps == 10 && current.Language == InterfaceLanguage.SimplifiedChinese,
            "Terrain tracking migrates cleanly, default history survives, and language migrates.");
        Check(current.UndoBinding.action == Settings.UndoActionName && current.UndoBinding.path == "z" &&
            current.UndoBinding.modifiers == 3, "The registered undo action receives the old path and modifiers.");
        Check(current.TogglePauseUndoBinding.action == Settings.TogglePauseUndoActionName &&
            current.TogglePauseUndoBinding.path == "p", "Pause uses the registered action.");
        Check(current.StopUndoBinding.action == Settings.StopUndoActionName &&
            current.StopUndoBinding.path == "", "An explicitly unbound shortcut is preserved.");
        current.UndoBuildings = true;
        LegacySettingsMigrator.ImportOnce(null, current);
        Check(reads == 1 && current.UndoBuildings, "Automatic migration runs once and preserves later edits.");
        current.ReimportLegacySettings = true;
        Check(reads == 2 && !current.UndoBuildings, "Reimport recovers users already marked as migrated.");

        AssetDatabase.global.OnLoad = null;
        current.MaxUndoHistorySteps = 4;
        current.Language = InterfaceLanguage.English;
        LegacySettingsMigrator.Import(null, current);
        Check(current.MaxUndoHistorySteps == 4 && current.Language == InterfaceLanguage.English &&
            current.TogglePauseUndoBinding.path == "p", "Missing legacy content leaves current values intact.");
    }

    private static void RegisterShortcut(string action, string path)
    {
        InputManager.instance.Actions.Add(action, new ProxyAction(new ProxyBinding { action = action, path = path }));
    }

    private static void VerifySettingsLocalization()
    {
        var settings = new Settings(null);
        IDictionarySource[] sources = { new LocaleEN(settings), new LocaleZH(settings) };
        foreach (IDictionarySource source in sources)
        {
            var entries = source.ReadEntries(null, null).ToDictionary(entry => entry.Key, entry => entry.Value);
            void Verify(string key) => Check(entries.TryGetValue(key, out string text) && !string.IsNullOrWhiteSpace(text),
                $"Missing localized settings entry: {key}");
            Verify(settings.GetSettingsLocaleID());
            Verify(settings.GetBindingMapLocaleID());
            foreach (string tab in new[] { Settings.TabGeneral, Settings.TabHotkeys })
                Verify(settings.GetOptionTabLocaleID(tab));
            foreach (string group in new[] { Settings.GroupGlobalUndo, Settings.GroupUndo, Settings.GroupHotkeysUndo })
                Verify(settings.GetOptionGroupLocaleID(group));
            foreach (PropertyInfo property in typeof(Settings).GetProperties())
            {
                if (!property.IsDefined(typeof(SettingsUISectionAttribute), false)) continue;
                Verify(settings.GetOptionLabelLocaleID(property.Name));
                Verify(settings.GetOptionDescLocaleID(property.Name));
            }
            Verify(settings.GetOptionWarningLocaleID(nameof(Settings.ReimportLegacySettings)));
            foreach (string action in new[] { Settings.UndoActionName, Settings.RedoActionName, Settings.TogglePauseUndoActionName, Settings.StopUndoActionName })
                Verify(settings.GetBindingKeyLocaleID(action));
        }
    }

    private static void VerifyUi()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        string bindings = File.ReadAllText(Path.Combine(root, "ui/src/mods/bindings.ts"));
        string entry = File.ReadAllText(Path.Combine(root, "ui/src/index.tsx"));
        string hud = File.ReadAllText(Path.Combine(root, "ui/src/mods/global-undo-hud.tsx"));
        Check(!hud.Contains("MutationObserver") && hud.Contains("clearInterval(dialogTimer)"),
            "Dialog tracking is independent of city HUD mutations and cleans up its timer.");
        string ui = File.ReadAllText(Path.Combine(root, "ui/src/mods/undo-ui.tsx"));
        Check(bindings.Contains("GROUP = \"undolastaction\"") && bindings.Contains("globalUndoTrackTerrain") &&
            bindings.Contains("globalUndoTrackRelocate") && bindings.Contains("globalUndoTrackAreaDistrict") &&
            bindings.Contains("canRedo") && bindings.Contains("redoHistoryDepth") &&
            !bindings.Contains("marqueedelete") && !bindings.Contains("filterBuildings") && !bindings.Contains("colorPalette"),
            "Bindings are isolated to this mod and expose terrain, relocate, district tracking and Redo state.");
        Check(hud.Contains("GlobalUndoTrackTerrain") && hud.Contains("GlobalUndoTrackRelocate") &&
            hud.Contains("GlobalUndoTrackAreaDistrict") && hud.Contains("globalUndo.trackRelocate") &&
            hud.Contains("globalUndo.trackAreaDistrict") && hud.Contains("globalUndo.trackRoutes") &&
            hud.Contains("entry.tiles") && hud.Contains("entry.relocates") && hud.Contains("entry.districts") &&
            hud.Contains("entry.routes") && hud.Contains("entry.hasBounds") &&
            hud.Contains("focusHistoryStep") && hud.Contains("hoverHistoryStep") &&
            hud.Contains("GlobalRedoBtn") && hud.Contains("redoLastAction"),
            "Global undo HUD exposes relocate/district/route tracking, bounds focus/hover, Redo button, and reads serialized counts.");
        Check(entry.Contains("append(\"GameTopLeft\"") && entry.Contains("append(\"Game\"") &&
            !entry.Contains("extend("), "UI mounts only the independent HUD.");
        Check(ui.Contains("Creation requests submitted") && ui.Contains("UndoStalled") &&
            ui.Contains("UndoRoadConflict") && ui.Contains("Not captured") && ui.Contains("Skipped"),
            "The UI distinguishes submission, missing records, skipped records, conflicts and timeouts.");

        // Milestone 3 policy checks: Route tracking, phase planning, JSON serialization, and preview overlay default OFF
        var routeOpts = GlobalUndoTrackOptions.AllEnabled;
        Check(GlobalUndoPolicy.IsRouteToolId("Route Tool") && !GlobalUndoPolicy.IsRouteToolId("Object Tool"),
            "IsRouteToolId matches Route Tool cleanly.");
        Check(GlobalUndoPolicy.ClassifyActionKind("Route Tool", false, false, false, false, false, false, false, false, hasRoute: true) == GlobalUndoActionKind.Route,
            "Pure route edit classifies as GlobalUndoActionKind.Route.");
        Check(GlobalUndoPolicy.IsKindTracked(in routeOpts, GlobalUndoActionKind.Route),
            "Route kind is tracked when TrackRoutes is true.");
        routeOpts.TrackRoutes = false;
        Check(!GlobalUndoPolicy.IsKindTracked(in routeOpts, GlobalUndoActionKind.Route),
            "Route kind is suppressed when TrackRoutes is false.");
        var routePhases = GlobalUndoPolicy.PlanExecutionPhases(false, true, false, true, false, false, hasRoutes: true);
        Check(routePhases.IndexOf(GlobalUndoExecutionPhase.RestoringDeleted) >= 0 &&
              routePhases.IndexOf(GlobalUndoExecutionPhase.RestoringRoutes) > routePhases.IndexOf(GlobalUndoExecutionPhase.RestoringDeleted),
            "RestoringRoutes executes after RestoringDeleted so rebuilt transit stops exist first.");
        string routeJson = GlobalUndoPolicy.SerializeHistoryJson(new[]
        {
            new GlobalUndoStepSummary { StepId = 7, Kind = GlobalUndoActionKind.Route, ToolId = "Route Tool", ItemCount = 1, RouteCount = 1, HasBounds = true }
        });
        Check(routeJson.Contains("\"kind\":\"route\"") && routeJson.Contains("\"routes\":1") && routeJson.Contains("\"hasBounds\":true"),
            "SerializeHistoryJson emits route kind, route count, and hasBounds flag.");
        var defaultSettings = new Settings(null);
        Check(!defaultSettings.EnableRestoreDiagnostics, "restore diagnostics default off for new and legacy settings");
        defaultSettings.EnableRestoreDiagnostics = true;
        defaultSettings.SetDefaults();
        Check(!defaultSettings.EnableRestoreDiagnostics, "reset disables restore diagnostics");
        Check(defaultSettings.UndoTrackRoutes && !defaultSettings.EnableHistoryPreviewOverlay,
            "Settings defaults enable UndoTrackRoutes and keep EnableHistoryPreviewOverlay off by default.");

        // Stage 1 (v1.1) policy checks: SurfaceArea, ServiceUpgrade, Toast, Area/LineTool coalescing, Third-Party mods
        Check(defaultSettings.UndoTrackSurfacesAndLots && defaultSettings.EnableUndoToast,
            "Settings defaults enable UndoTrackSurfacesAndLots and EnableUndoToast.");
        var s1Opts = GlobalUndoTrackOptions.AllEnabled;
        Check(GlobalUndoPolicy.ClassifyActionKind("Area Tool", false, false, false, false, false, false, false, false, hasRoute: false, hasSurfaceArea: true) == GlobalUndoActionKind.SurfaceArea,
            "Pure surface/lot edit classifies as GlobalUndoActionKind.SurfaceArea.");
        Check(GlobalUndoPolicy.ClassifyActionKind("Object Tool", true, false, false, false, false, false, false, false, hasRoute: false, hasSurfaceArea: false, hasOnlyServiceUpgrade: true) == GlobalUndoActionKind.ServiceUpgrade,
            "Pure building upgrade creation classifies as GlobalUndoActionKind.ServiceUpgrade.");
        Check(GlobalUndoPolicy.FormatActionKindCode(GlobalUndoActionKind.SurfaceArea) == "surface" &&
              GlobalUndoPolicy.FormatActionKindCode(GlobalUndoActionKind.ServiceUpgrade) == "service_upgrade",
            "FormatActionKindCode emits 'surface' and 'service_upgrade'.");
        Check(GlobalUndoPolicy.IsKindTracked(in s1Opts, GlobalUndoActionKind.SurfaceArea),
            "SurfaceArea is tracked when TrackSurfacesAndLots is true.");
        s1Opts.TrackSurfacesAndLots = false;
        Check(!GlobalUndoPolicy.IsKindTracked(in s1Opts, GlobalUndoActionKind.SurfaceArea),
            "SurfaceArea is suppressed when TrackSurfacesAndLots is false.");
        Check(GlobalUndoPolicy.CanCoalesceStroke("Area Tool", isBrushing: false, coalesceBrushStrokes: true) &&
              !GlobalUndoPolicy.CanCoalesceStroke("Area Tool", isBrushing: false, coalesceBrushStrokes: false),
            "Area Tool coalesces vertex drags when coalesceBrushStrokes is enabled.");
        Check(GlobalUndoPolicy.RecognizeThirdPartyBuildMod("Anarchy Tool", "") == ThirdPartyBuildModKind.Anarchy &&
              GlobalUndoPolicy.RecognizeThirdPartyBuildMod("Line Tool", "") == ThirdPartyBuildModKind.LineTool &&
              GlobalUndoPolicy.RecognizeThirdPartyBuildMod("Road Builder", "") == ThirdPartyBuildModKind.RoadBuilder &&
              GlobalUndoPolicy.RecognizeThirdPartyBuildMod("Find It", "") == ThirdPartyBuildModKind.FindIt &&
              GlobalUndoPolicy.RecognizeThirdPartyBuildMod("Plop the Growables", "") == ThirdPartyBuildModKind.PlopTheGrowables &&
              GlobalUndoPolicy.RecognizeThirdPartyBuildMod("Move It", "") == ThirdPartyBuildModKind.None,
            "RecognizeThirdPartyBuildMod identifies supported build mods while leaving Move It in external-yield group.");
        Check(GlobalUndoPolicy.CanCoalesceStroke("Line Tool", isBrushing: false, coalesceBrushStrokes: true),
            "Line Tool coalesces continuous placements when coalesceBrushStrokes is enabled.");
        string s1Json = GlobalUndoPolicy.SerializeHistoryJson(new[]
        {
            new GlobalUndoStepSummary
            {
                StepId = 11,
                Kind = GlobalUndoActionKind.SurfaceArea,
                ToolId = "Area Tool",
                ItemCount = 2,
                SurfaceAreaCount = 2,
                HasBounds = true,
                PrimaryLabel = "Concrete Surface",
            }
        });
        Check(s1Json.Contains("\"kind\":\"surface\"") && s1Json.Contains("\"surfaces\":2") && s1Json.Contains("\"label\":\"Concrete Surface\""),
            "SerializeHistoryJson emits surface kind, surfaces count, and primary label.");
        Check(bindings.Contains("globalUndoTrackSurfacesAndLots") && bindings.Contains("optUndoToast") &&
              bindings.Contains("undoToastSeq") && bindings.Contains("undoToastLabel") && bindings.Contains("undoToastSkipReason"),
            "UI bindings expose surface tracking and Toast/skip-reason state.");
        Check(hud.Contains("GlobalUndoTrackSurfacesAndLots") && hud.Contains("entry.surfaces") &&
              hud.Contains("entry.label") && hud.Contains("formatSkipReasons") && hud.Contains("toastPill"),
            "Global undo HUD renders surface chip, asset labels, skip reasons, and compact Toast pill.");

        // Stage 2 (v1.2) policy checks: off-by-default opt-in toggles, Metadata phase, compact terrain sub-rects, Jump-to-Step HUD
        Check(!defaultSettings.EnableSpatialBuildingBatching &&
              !defaultSettings.UndoTrackRouteStyle &&
              !defaultSettings.UndoTrackPoliciesAndNames,
            "Stage 2 opt-in features (SpatialBuildingBatching, RouteStyle, PoliciesAndNames) default to false.");
        var s2Opts = GlobalUndoTrackOptions.AllEnabled;
        Check(GlobalUndoPolicy.ClassifyActionKind("Info Panel", false, false, false, false, false, false, false, false, hasMetadata: true) == GlobalUndoActionKind.Metadata &&
              GlobalUndoPolicy.FormatActionKindCode(GlobalUndoActionKind.Metadata) == "metadata" &&
              GlobalUndoPolicy.IsKindTracked(in s2Opts, GlobalUndoActionKind.Metadata),
            "Pure metadata edit classifies as GlobalUndoActionKind.Metadata ('metadata').");
        s2Opts.TrackRouteStyle = false;
        s2Opts.TrackPoliciesAndNames = false;
        Check(!GlobalUndoPolicy.IsKindTracked(in s2Opts, GlobalUndoActionKind.Metadata),
            "Metadata kind is suppressed when both RouteStyle and PoliciesAndNames toggles are false.");
        var metaPhases = GlobalUndoPolicy.PlanExecutionPhases(false, false, false, false, false, false, false, hasMetadata: true);
        Check(metaPhases.Count == 1 && metaPhases[0] == GlobalUndoExecutionPhase.RestoringMetadata,
            "PlanExecutionPhases emits RestoringMetadata cleanly.");

        // Compact terrain sub-rect memory reduction & First-Write-Wins union check
        var patch = new TerrainPatchData(256, 256);
        var key0 = new TerrainTileKey(0, 0);
        Check(patch.TryCaptureSubRectFromSampler(key0, 10, 19, 10, 19, (x, z) => (ushort)(1000 + x + z)) &&
              patch.EstimatedBytes == 10 * 10 * 2 && patch.EstimatedBytes < TerrainTileLogic.BytesPerTile / 4,
            "Compact terrain sub-rect stores only the 10x10 dirty slice (200 bytes vs 8192 bytes full tile).");
        Check(patch.TryCaptureSubRectFromSampler(key0, 15, 29, 10, 24, (x, z) => (ushort)(5000 + x + z)) &&
              patch.Tiles[key0].Width == 20 && patch.Tiles[key0].Height == 15 &&
              patch.Tiles[key0].Pixels[0] == 1020 && // (10,10) preserved from first write!
              patch.Tiles[key0].Pixels[19] == 5039,  // (29,10) newly sampled!
            "Expanding terrain sub-rect preserves prior pre-stroke pixels (First-Write-Wins) and samples only newly exposed pixels.");
        Check(bindings.Contains("batchUndoCurrent") && bindings.Contains("batchUndoTotal") &&
              bindings.Contains("undoToHistoryStep") && bindings.Contains("optSpatialBatching") &&
              bindings.Contains("globalUndoTrackRouteStyle") && bindings.Contains("globalUndoTrackPoliciesAndNames"),
            "UI bindings expose Jump-to-Step batch progress and Stage 2 opt-in settings.");
        Check(hud.Contains("undoToHistoryStep") && hud.Contains("jumpConfirmRow") &&
              hud.Contains("batchProgressPill") && hud.Contains("GlobalUndoKindMetadata"),
            "Global undo HUD exposes Jump-to-Step inline confirmation, batch progress pill, and Metadata kind.");
    }
}

namespace UndoLastAction
{
    internal static class StatusLogger
    {
        internal static void Write(string message) { }
    }
}
