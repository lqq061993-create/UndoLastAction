using System;
using System.Collections.Generic;
using Colossal;
using Game.Modding;

namespace UndoLastAction
{
    internal sealed class ModLocaleSource : IDictionarySource
    {
        private readonly Settings m_Settings;
        private readonly string m_Locale;
        private readonly LocaleEN m_English;
        private readonly LocaleZH m_Chinese;

        internal ModLocaleSource(Settings settings, string locale)
        {
            m_Settings = settings;
            m_Locale = locale;
            m_English = new LocaleEN(settings);
            m_Chinese = new LocaleZH(settings);
        }

        private bool IsChineseGameLocale => m_Locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        private bool UsesChinese =>
            m_Settings.Language == InterfaceLanguage.SimplifiedChinese ||
            (m_Settings.Language != InterfaceLanguage.English && IsChineseGameLocale);

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            var entries = UsesChinese
                ? m_Chinese.ReadEntries(errors, indexCounts)
                : m_English.ReadEntries(errors, indexCounts);
            foreach (var entry in entries)
                yield return entry;

            // Keep language names in the game locale so they remain recognizable after a switch.
            yield return new KeyValuePair<string, string>(
                m_Settings.GetEnumValueLocaleID(InterfaceLanguage.FollowGame), IsChineseGameLocale ? "跟随游戏" : "Follow Game");
            yield return new KeyValuePair<string, string>(
                m_Settings.GetEnumValueLocaleID(InterfaceLanguage.SimplifiedChinese), IsChineseGameLocale ? "汉语" : "Chinese");
            yield return new KeyValuePair<string, string>(
                m_Settings.GetEnumValueLocaleID(InterfaceLanguage.English), IsChineseGameLocale ? "英语" : "English");
        }

        public void Unload() { }
    }

    public sealed class LocaleEN : IDictionarySource
    {
        private readonly Settings m_Settings;

        public LocaleEN(Settings settings)
        {
            m_Settings = settings;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                { m_Settings.GetSettingsLocaleID(), "Undo Last Action" },
                { m_Settings.GetBindingMapLocaleID(), "Undo Last Action" },
                { m_Settings.GetOptionTabLocaleID(Settings.TabGeneral), "General" },
                { m_Settings.GetOptionTabLocaleID(Settings.TabHotkeys), "Keyboard shortcuts" },
                { m_Settings.GetOptionGroupLocaleID(Settings.GroupGlobalUndo), "Undo history" },
                { m_Settings.GetOptionGroupLocaleID(Settings.GroupUndo), "Bulk deletion restore categories" },
                { m_Settings.GetOptionGroupLocaleID(Settings.GroupHotkeysUndo), "Undo controls" },
                { m_Settings.GetBindingKeyLocaleID(Settings.UndoActionName), "Undo last action" },
                { m_Settings.GetBindingKeyLocaleID(Settings.RedoActionName), "Redo last action" },
                { m_Settings.GetBindingKeyLocaleID(Settings.TogglePauseUndoActionName), "Pause or resume undo" },
                { m_Settings.GetBindingKeyLocaleID(Settings.StopUndoActionName), "Stop undo" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.Language)), "Language" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.Language)), "Choose the language for this mod." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableGlobalUndo)), "Record game actions" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableGlobalUndo)), "Record supported game actions in the undo history." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableRedo)), "Enable Redo stack" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableRedo)), "Keep undone steps on a Redo stack until a new action is taken." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.CoalesceBrushStrokes)), "Coalesce brush & upgrade drags" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.CoalesceBrushStrokes)), "Merge continuous tree brush strokes and road upgrade drags into a single undo step." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackBuild)), "Record construction" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackBuild)), "Record new construction and placement." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackBulldoze)), "Record bulldozing" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackBulldoze)), "Record demolitions by the base game's bulldozer." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackUpgrade)), "Record upgrades" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackUpgrade)), "Record upgrades and replacements." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackZone)), "Record zoning" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackZone)), "Record zoning and unzoning strokes." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackTerrain)), "Record terrain" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackTerrain)), "Record terrain height brush edits." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackRelocate)), "Record building relocations" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackRelocate)), "Record in-place building and object relocations." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackAreaDistrict)), "Record districts & park areas" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackAreaDistrict)), "Record creating, reshaping, and deleting districts and park districts." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackSurfacesAndLots)), "Record surfaces, lots & spaces" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackSurfacesAndLots)), "Record creating, reshaping, and deleting surfaces, specialized industry lots, and open spaces." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackRoutes)), "Record transport routes" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackRoutes)), "Record creating, editing, and deleting bus, tram, metro, train, and cargo routes." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackRouteStyle)), "Record route colors, models & modifiers" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackRouteStyle)), "Watch the currently selected route for color, vehicle model, and route modifier changes (off by default; zero cost when off)." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackPoliciesAndNames)), "Record district policies & custom names" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackPoliciesAndNames)), "Watch the currently selected district or entity for policy toggles and custom renames (off by default; zero cost when off)." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableSpatialBuildingBatching)), "Spatial parallel building batching" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableSpatialBuildingBatching)), "Restore distant buildings (>64m apart on different streets) up to 8 per Temp wave during large bulk undos (off by default)." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableUndoToast)), "Show compact undo/redo toast" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableUndoToast)), "Show a brief, non-blocking top pill toast after Ctrl+Z / Ctrl+Y when the history panel is closed." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableRestoreDiagnostics)), "Restore checks and location" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableRestoreDiagnostics)), "Show unconfirmed targets after undo or redo and allow manual camera focus. Off by default. These checks do not stop replay." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableHistoryPreviewOverlay)), "History bounds preview overlay" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableHistoryPreviewOverlay)), "Highlight the affected world area when hovering an entry in the undo history panel (off by default)." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.MaxUndoHistorySteps)), "History length" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.MaxUndoHistorySteps)), "Keep between 1 and 20 undo steps for the current city." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableUndoProgressFx)), "Progress effects" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableUndoProgressFx)), "Animate the undo progress indicator." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.ReimportLegacySettings)), "Import old Bulk Delete settings" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.ReimportLegacySettings)), "Apply saved undo preferences and shortcuts from Bulk Delete." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoBuildings)), "Buildings" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoBuildings)), "Restore buildings when undoing a bulk deletion." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoNetworks)), "Roads and networks" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoNetworks)), "Restore roads and networks when undoing a bulk deletion." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoAreas)), "Surfaces" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoAreas)), "Restore surface areas when undoing a bulk deletion." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrees)), "Trees" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrees)), "Restore trees when undoing a bulk deletion." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoProps)), "Props" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoProps)), "Restore props when undoing a bulk deletion." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoDecals)), "Decals" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoDecals)), "Restore decals when undoing a bulk deletion." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoBinding)), "Undo last action" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoBinding)), "Undo the last action or resume a paused replay." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.RedoBinding)), "Redo last action" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.RedoBinding)), "Redo the most recently undone action (Ctrl+Y)." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.TogglePauseUndoBinding)), "Pause or resume undo" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.TogglePauseUndoBinding)), "Pause or resume the current replay." },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.StopUndoBinding)), "Stop undo" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.StopUndoBinding)), "End the current replay." },
                { m_Settings.GetOptionWarningLocaleID(nameof(Settings.ReimportLegacySettings)), "Apply saved legacy undo preferences and shortcuts to this mod?" },
                { "UndoLastAction.FilterBuildings", "Buildings" },
                { "UndoLastAction.FilterTrees", "Trees" },
                { "UndoLastAction.FilterProps", "Props" },
                { "UndoLastAction.FilterDecals", "Decals" },
                { "UndoLastAction.FilterNetworks", "Roads/Nets" },
                { "UndoLastAction.FilterAreas", "Surfaces" },
                { "UndoLastAction.UndoDisabledCompatDesc", "Undo is disabled on this game build: it has not been verified, or the rebuild components are missing." },
                { "UndoLastAction.OptOff", "OFF" },
                { "UndoLastAction.UndoGeometryOnly", "Undo rebuilds geometry, not households or simulation state." },
                { "UndoLastAction.UndoPartial", "Only part of this deletion was recorded (8,000-record snapshot limit)." },
                { "UndoLastAction.UndoPaused", "Undo paused; deletion is locked until resumed. Click Resume or Undo to continue." },
                { "UndoLastAction.UndoWaitingOwner", "Waiting for parent buildings to become ready..." },
                { "UndoLastAction.UndoRoadConflict", "Undo stopped because the road network changed. Conflicting road changes were skipped." },
                { "UndoLastAction.UndoError", "Undo stopped due to an error; remaining objects were not rebuilt. Reload your save to recover." },
                { "UndoLastAction.UndoStalled", "Creation requests submitted, but some attached objects were skipped after waiting too long for parent buildings and remain unbuilt. Reload your save to recover; actual rebuilding is not verified." },
                { "UndoLastAction.UndoSubmitted", "Requests submitted. Check access and service in the city." },
                { "UndoLastAction.UndoSubmittedPartial", "Requests submitted with omissions. Check the city." },
                { "UndoLastAction.FocusIssue", "Locate first unconfirmed target" },
                { "UndoLastAction.ModConflict", "A duplicate or legacy mod is loaded. Keep one copy and disable the old bundled version." },
                { "UndoLastAction.UndoTempConflict", "Restore stopped because the preview could not be isolated. Close other tools and check the city and history before retrying." },
                { "UndoLastAction.UndoStopped", "Undo stopped. The remaining items were not submitted for rebuild." },
                { "UndoLastAction.UndoNothingCaptured", "No undo snapshot saved for this deletion (all {0} supported object(s) failed to capture)." },
                { "UndoLastAction.UndoBtn", "Undo" },
                { "UndoLastAction.UndoPauseBtn", "Pause" },
                { "UndoLastAction.UndoStopBtn", "Stop" },
                { "UndoLastAction.UndoResumeBtn", "Resume" },
                { "UndoLastAction.UndoDismissBtn", "Dismiss" },
                { "UndoLastAction.UndoRemainingNotRebuiltLabel", "Remaining not rebuilt" },
                { "UndoLastAction.UndoProgressLabel", "Creation requests submitted" },
                { "UndoLastAction.UndoSkippedLabel", "Skipped" },
                { "UndoLastAction.UndoNotCapturedLabel", "Not captured" },
                { "UndoLastAction.UndoFinishedSummary", "Submitted {0} / {1}" },
                { "UndoLastAction.RestoreChecking", "Checking rebuilt assets…" },
                { "UndoLastAction.RestoreReview", "Some targets are still unconfirmed. You can check them in the city." },
                { "UndoLastAction.VerifyCounts", "Matched {0} · Unconfirmed {1} · Checking {2}" },
                { "UndoLastAction.OmittedStops", "Skipped stops {0}" },
                { "UndoLastAction.Verify_junction", "Road #{0} · endpoint connection" },
                { "UndoLastAction.Verify_entrance", "Building #{0} · road entrance" },
                { "UndoLastAction.Verify_stop", "Route #{0} · stop {1}" },
                { "UndoLastAction.Verify_owner", "Object #{0} · owner or attachment" },
                { "UndoLastAction.Verify_ambiguous", "Object #{0} · multiple matches" },
                { "UndoLastAction.Verify_identity", "Object #{0} · missing or changed" },
                { "UndoLastAction.UndoScopeLabel", "Undo Scope" },
                { "UndoLastAction.UndoEnableRemainingCategories", "Enable remaining categories" },
                { "UndoLastAction.UndoZeroMatchHint", "Top undo snapshot has no records matching the selected undo categories ({0} snapshot(s) queued)." },
                { "UndoLastAction.UndoScopeQuickEditHint", "Click to adjust Undo Scope in Options" },
                { "UndoLastAction.UndoBarrierTimeout", "Undo paused while waiting for the game to commit deletion. Resume to check again." },
                { "UndoLastAction.UndoProgressEffects", "Progress effects" },
                { "UndoLastAction.GlobalUndoTitle", "Undo Last Action" },
                { "UndoLastAction.GlobalUndoTopBtnTooltip", "Left-click: Open undo history panel • Right-click: Undo last action (Ctrl+Z)" },
                { "UndoLastAction.GlobalUndoEmpty", "No undo steps recorded yet." },
                { "UndoLastAction.GlobalUndoBtn", "Undo Last" },
                { "UndoLastAction.GlobalRedoBtn", "Redo" },
                { "UndoLastAction.GlobalRedoTopBtnTooltip", "Redo the most recently undone step (Ctrl+Y)" },
                { "UndoLastAction.RedoSubmitted", "Redo requests submitted." },
                { "UndoLastAction.RedoSubmittedPartial", "Redo completed with omissions (some items were skipped)." },
                { "UndoLastAction.RedoStopped", "Redo stopped. Remaining items were not re-applied." },
                { "UndoLastAction.GlobalUndoClearBtn", "Clear" },
                { "UndoLastAction.GlobalUndoTrackingLabel", "Tracking" },
                { "UndoLastAction.GlobalUndoMasterToggle", "Undo Last Action" },
                { "UndoLastAction.GlobalUndoTrackBuild", "Build" },
                { "UndoLastAction.GlobalUndoTrackBulldoze", "Bulldoze" },
                { "UndoLastAction.GlobalUndoTrackUpgrade", "Upgrade" },
                { "UndoLastAction.GlobalUndoTrackZone", "Zone" },
                { "UndoLastAction.GlobalUndoTrackTerrain", "Terrain" },
                { "UndoLastAction.GlobalUndoTrackRelocate", "Relocate" },
                { "UndoLastAction.GlobalUndoTrackAreaDistrict", "District" },
                { "UndoLastAction.GlobalUndoTrackSurfacesAndLots", "Surface" },
                { "UndoLastAction.GlobalUndoTrackRoutes", "Route" },
                { "UndoLastAction.GlobalUndoPreviewOverlay", "Preview" },
                { "UndoLastAction.GlobalUndoFocusCameraTooltip", "Focus camera on this step's location (or double-click row)" },
                { "UndoLastAction.GlobalUndoYieldingBanner", "Ctrl+Z yielded to {0}" },
                { "UndoLastAction.GlobalUndoKindBulkDelete", "Bulk Delete" },
                { "UndoLastAction.GlobalUndoKindBulldoze", "Bulldoze" },
                { "UndoLastAction.GlobalUndoKindBuild", "Build" },
                { "UndoLastAction.GlobalUndoKindUpgrade", "Upgrade / Replace" },
                { "UndoLastAction.GlobalUndoKindServiceUpgrade", "Building Upgrade" },
                { "UndoLastAction.GlobalUndoKindZone", "Zoning" },
                { "UndoLastAction.GlobalUndoKindTerrain", "Terrain" },
                { "UndoLastAction.GlobalUndoKindRelocate", "Relocate" },
                { "UndoLastAction.GlobalUndoKindDistrict", "District / Area" },
                { "UndoLastAction.GlobalUndoKindSurface", "Surface / Lot" },
                { "UndoLastAction.GlobalUndoKindRoute", "Transport Route" },
                { "UndoLastAction.GlobalUndoKindMetadata", "Style / Policy / Name" },
                { "UndoLastAction.GlobalUndoKindMixed", "Mixed Action" },
                { "UndoLastAction.GlobalUndoJumpToStepTooltip", "Undo multiple steps back through this entry" },
                { "UndoLastAction.GlobalUndoJumpConfirm", "Undo {0} steps?" },
                { "UndoLastAction.GlobalUndoConfirmBtn", "Confirm" },
                { "UndoLastAction.GlobalUndoCancelBtn", "Cancel" },
                { "UndoLastAction.GlobalUndoBatchProgress", "Batch undo: step {0} / {1}" },
                { "UndoLastAction.ToastUndone", "Undone" },
                { "UndoLastAction.ToastRedone", "Redone" },
                { "UndoLastAction.SkipReasonMissingStop", "Missing stops ({0})" },
                { "UndoLastAction.SkipReasonRoadConflict", "Road changed ({0})" },
                { "UndoLastAction.SkipReasonMovedTarget", "Target changed ({0})" },
                { "UndoLastAction.SkipReasonOccupiedLot", "Lot occupied ({0})" },
                { "UndoLastAction.GlobalUndoRoutesUnit", "routes" },
                { "UndoLastAction.GlobalUndoItemsUnit", "items" },
                { "UndoLastAction.GlobalUndoZonesUnit", "blocks" },
                { "UndoLastAction.GlobalUndoTerrainUnit", "tiles" },
                { "UndoLastAction.GlobalUndoLatestTag", "Next" },
                { "UndoLastAction.GlobalUndoTimeJustNow", "Just now" },
                { "UndoLastAction.GlobalUndoTimeSeconds", "{0}s ago" },
                { "UndoLastAction.GlobalUndoTimeMinutes", "{0}m ago" },
                { "UndoLastAction.GlobalUndoTimeHours", "{0}h ago" },

            };
        }

        public void Unload()
        {
        }
    }

    public sealed class LocaleZH : IDictionarySource
    {
        private readonly Settings m_Settings;

        public LocaleZH(Settings settings)
        {
            m_Settings = settings;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                { m_Settings.GetSettingsLocaleID(), "撤回上一步" },
                { m_Settings.GetBindingMapLocaleID(), "撤回上一步" },
                { m_Settings.GetOptionTabLocaleID(Settings.TabGeneral), "常规" },
                { m_Settings.GetOptionTabLocaleID(Settings.TabHotkeys), "快捷键" },
                { m_Settings.GetOptionGroupLocaleID(Settings.GroupGlobalUndo), "撤回历史" },
                { m_Settings.GetOptionGroupLocaleID(Settings.GroupUndo), "批量拆除恢复类别" },
                { m_Settings.GetOptionGroupLocaleID(Settings.GroupHotkeysUndo), "撤回操作" },
                { m_Settings.GetBindingKeyLocaleID(Settings.UndoActionName), "撤回上一步" },
                { m_Settings.GetBindingKeyLocaleID(Settings.RedoActionName), "重做上一步" },
                { m_Settings.GetBindingKeyLocaleID(Settings.TogglePauseUndoActionName), "暂停或继续撤回" },
                { m_Settings.GetBindingKeyLocaleID(Settings.StopUndoActionName), "停止撤回" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.Language)), "语言" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.Language)), "选择模组界面语言。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableGlobalUndo)), "记录原版操作" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableGlobalUndo)), "将支持的原版操作记入撤回历史。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableRedo)), "启用重做 (Redo)" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableRedo)), "撤回后将逆向快照保留在重做栈中，直到产生新操作。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.CoalesceBrushStrokes)), "合并连续笔刷与升级涂刷" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.CoalesceBrushStrokes)), "将连续树木笔刷涂刷和道路升级拖动合并为单步撤回记录。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackBuild)), "记录建造" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackBuild)), "记录新建和摆放操作。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackBulldoze)), "记录推土机拆除" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackBulldoze)), "记录原版推土机的拆除操作。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackUpgrade)), "记录升级替换" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackUpgrade)), "记录升级和替换操作。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackZone)), "记录分区涂刷" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackZone)), "记录绘制和擦除分区。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackTerrain)), "记录地形修改" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackTerrain)), "记录地形高度笔刷的修改操作。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackRelocate)), "记录建筑搬迁" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackRelocate)), "记录原地搬迁建筑与对象的位置与朝向修改。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackAreaDistrict)), "记录行政区与公园区域" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackAreaDistrict)), "记录行政区与公园区域（OverlayDistrict）的新建、改边界与删除。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackSurfacesAndLots)), "记录地表、产业区与空间" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackSurfacesAndLots)), "记录铺装地表、农田/矿业等专业产业区边界与开放空间的新建、改顶点与删除。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackRoutes)), "记录交通线路" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackRoutes)), "记录公交、电车、地铁、火车与货运线路的新建、站点修改与删除。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackRouteStyle)), "记录线路颜色、车型与运营参数" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackRouteStyle)), "仅在选中线路时监听颜色、车型与配额/票价参数变更（默认关闭，关闭时零开销）。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrackPoliciesAndNames)), "记录行政区政策与自定义名称" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrackPoliciesAndNames)), "仅在选中行政区或实体时监听政策开关与自定义改名（默认关闭，关闭时零开销）。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableSpatialBuildingBatching)), "批量建筑空间分桶并行恢复" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableSpatialBuildingBatching)), "大批量建筑撤回（≥6栋）时，将间距 >64m 且不共街的建筑最多 8 栋合并同波 Temp 恢复（默认关闭）。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableUndoToast)), "顶部轻量操作提示 (Toast)" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableUndoToast)), "历史面板关闭时按下 Ctrl+Z / Ctrl+Y，在顶部显示不抢焦点的轻量胶囊提示。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableRestoreDiagnostics)), "恢复核对与异常定位" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableRestoreDiagnostics)), "默认关闭。开启后，撤回或重做会提示暂未确认的对象，可手动定位。核对结果不会中断回放。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableHistoryPreviewOverlay)), "历史范围高亮预览" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableHistoryPreviewOverlay)), "鼠标悬停在撤回历史条目上时，在地图高亮显示对应操作的影响范围（默认关闭）。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.MaxUndoHistorySteps)), "历史步数" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.MaxUndoHistorySteps)), "为当前城市保留 1 至 20 步撤回记录。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.EnableUndoProgressFx)), "进度特效" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.EnableUndoProgressFx)), "为撤回进度条启用动画。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.ReimportLegacySettings)), "重新导入旧版设置" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.ReimportLegacySettings)), "从旧版「批量删除」导入已保存的撤回偏好和快捷键。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoBuildings)), "建筑" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoBuildings)), "撤回批量拆除时恢复建筑。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoNetworks)), "道路与管网" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoNetworks)), "撤回批量拆除时恢复道路与管网。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoAreas)), "地表" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoAreas)), "撤回批量拆除时恢复地表。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoTrees)), "树木" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoTrees)), "撤回批量拆除时恢复树木。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoProps)), "摆件" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoProps)), "撤回批量拆除时恢复摆件。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoDecals)), "贴花" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoDecals)), "撤回批量拆除时恢复贴花。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.UndoBinding)), "撤回上一步" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.UndoBinding)), "撤回最近一步，或继续已暂停的回放。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.RedoBinding)), "重做上一步" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.RedoBinding)), "重新应用最近被撤回的操作 (Ctrl+Y)。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.TogglePauseUndoBinding)), "暂停或继续撤回" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.TogglePauseUndoBinding)), "暂停或继续当前回放。" },
                { m_Settings.GetOptionLabelLocaleID(nameof(Settings.StopUndoBinding)), "停止撤回" },
                { m_Settings.GetOptionDescLocaleID(nameof(Settings.StopUndoBinding)), "结束当前回放。" },
                { m_Settings.GetOptionWarningLocaleID(nameof(Settings.ReimportLegacySettings)), "将旧版已保存的撤回偏好和快捷键应用到本模组？" },
                { "UndoLastAction.FilterBuildings", "建筑" },
                { "UndoLastAction.FilterTrees", "树木" },
                { "UndoLastAction.FilterProps", "摆件" },
                { "UndoLastAction.FilterDecals", "贴花" },
                { "UndoLastAction.FilterNetworks", "道路路面" },
                { "UndoLastAction.FilterAreas", "地表" },
                { "UndoLastAction.UndoDisabledCompatDesc", "当前游戏版本未验证或重建组件缺失，撤回已禁用。" },
                { "UndoLastAction.OptOff", "关" },
                { "UndoLastAction.UndoGeometryOnly", "撤回仅重建几何与部分属性，不恢复住户或模拟状态。" },
                { "UndoLastAction.UndoPartial", "此次删除仅记录了一部分（每份快照最多 8,000 条记录）。" },
                { "UndoLastAction.UndoPaused", "撤回已暂停，完成前无法继续删除；请点击继续或撤回按钮以恢复推进。" },
                { "UndoLastAction.UndoWaitingOwner", "正在等待所属建筑就绪…" },
                { "UndoLastAction.UndoRoadConflict", "路网在记录后发生变化，撤回已停止，冲突的道路未被改动。" },
                { "UndoLastAction.UndoError", "撤回异常已停止，剩余对象未重建，可读档恢复。" },
                { "UndoLastAction.UndoStalled", "创建请求已提交，但部分附属对象因等待主建筑超时被跳过且未重建，可读档恢复；其余已提交项是否重建由模拟决定，未作校验。" },
                { "UndoLastAction.UndoSubmitted", "请求已提交。请在城市中检查通行与运营情况。" },
                { "UndoLastAction.UndoSubmittedPartial", "请求已提交，部分对象跳过或未记录，请核对现场。" },
                { "UndoLastAction.FocusIssue", "定位首个待核对对象" },
                { "UndoLastAction.ModConflict", "检测到重复加载或旧版批量删除。请只启用一个来源，并停用旧版内置撤回的模组。" },
                { "UndoLastAction.UndoTempConflict", "无法确认预览对象的来源，已停止恢复。请退出其他工具，核对城市和历史记录后再试。" },
                { "UndoLastAction.UndoStopped", "撤回已停止，其余对象未提交重建。" },
                { "UndoLastAction.UndoNothingCaptured", "本次删除没有可撤回记录（{0} 个受支持对象均捕获失败，未保存新快照）。" },
                { "UndoLastAction.UndoBtn", "撤回上步" },
                { "UndoLastAction.UndoPauseBtn", "暂停" },
                { "UndoLastAction.UndoStopBtn", "停止" },
                { "UndoLastAction.UndoResumeBtn", "继续" },
                { "UndoLastAction.UndoDismissBtn", "关闭" },
                { "UndoLastAction.UndoRemainingNotRebuiltLabel", "剩余未重建" },
                { "UndoLastAction.UndoProgressLabel", "已提交重建请求" },
                { "UndoLastAction.UndoSkippedLabel", "已跳过" },
                { "UndoLastAction.UndoNotCapturedLabel", "未捕获" },
                { "UndoLastAction.UndoFinishedSummary", "已提交 {0} / {1}" },
                { "UndoLastAction.RestoreChecking", "正在核对重建对象…" },
                { "UndoLastAction.RestoreReview", "部分对象暂未确认，可在地图上核对。" },
                { "UndoLastAction.VerifyCounts", "已找到 {0} · 无法确认 {1} · 核对中 {2}" },
                { "UndoLastAction.OmittedStops", "跳过站点 {0}" },
                { "UndoLastAction.Verify_junction", "道路 #{0} 的端点连接" },
                { "UndoLastAction.Verify_entrance", "建筑 #{0} 的入口道路" },
                { "UndoLastAction.Verify_stop", "线路 #{0} 的第 {1} 个站点" },
                { "UndoLastAction.Verify_owner", "对象 #{0} 的所有者或挂接关系" },
                { "UndoLastAction.Verify_ambiguous", "对象 #{0} 有多个匹配" },
                { "UndoLastAction.Verify_identity", "对象 #{0} 未找到或已变化" },
                { "UndoLastAction.UndoScopeLabel", "撤回范围" },
                { "UndoLastAction.UndoEnableRemainingCategories", "启用剩余撤回类别" },
                { "UndoLastAction.UndoZeroMatchHint", "栈顶快照中没有匹配当前所选撤回类别的记录（队列剩余 {0} 份）。" },
                { "UndoLastAction.UndoScopeQuickEditHint", "点击前往「选项」调整可撤回资产范围" },
                { "UndoLastAction.UndoBarrierTimeout", "等待游戏提交拆除超时，撤回已暂停。继续后将重新检查提交状态。" },
                { "UndoLastAction.UndoProgressEffects", "进度特效" },
                { "UndoLastAction.GlobalUndoTitle", "撤回上一步" },
                { "UndoLastAction.GlobalUndoTopBtnTooltip", "左键：展开撤回历史面板 • 右键：直接撤回上一步 (Ctrl+Z)" },
                { "UndoLastAction.GlobalUndoEmpty", "暂无可撤回的操作记录。" },
                { "UndoLastAction.GlobalUndoBtn", "撤回上一步" },
                { "UndoLastAction.GlobalRedoBtn", "重做" },
                { "UndoLastAction.GlobalRedoTopBtnTooltip", "重做最近被撤回的一步 (Ctrl+Y)" },
                { "UndoLastAction.RedoSubmitted", "重做请求已提交。" },
                { "UndoLastAction.RedoSubmittedPartial", "重做已完成，但部分对象因冲突或环境变化被跳过。" },
                { "UndoLastAction.RedoStopped", "重做已停止，其余对象未重新应用。" },
                { "UndoLastAction.GlobalUndoClearBtn", "清空" },
                { "UndoLastAction.GlobalUndoTrackingLabel", "记录范围" },
                { "UndoLastAction.GlobalUndoMasterToggle", "撤回上一步" },
                { "UndoLastAction.GlobalUndoTrackBuild", "新建" },
                { "UndoLastAction.GlobalUndoTrackBulldoze", "单删" },
                { "UndoLastAction.GlobalUndoTrackUpgrade", "升级" },
                { "UndoLastAction.GlobalUndoTrackZone", "分区" },
                { "UndoLastAction.GlobalUndoTrackTerrain", "地形" },
                { "UndoLastAction.GlobalUndoTrackRelocate", "搬迁" },
                { "UndoLastAction.GlobalUndoTrackAreaDistrict", "区域" },
                { "UndoLastAction.GlobalUndoTrackSurfacesAndLots", "地表" },
                { "UndoLastAction.GlobalUndoTrackRoutes", "线路" },
                { "UndoLastAction.GlobalUndoPreviewOverlay", "范围预览" },
                { "UndoLastAction.GlobalUndoFocusCameraTooltip", "将镜头定位到该步操作位置（或双击条目）" },
                { "UndoLastAction.GlobalUndoYieldingBanner", "已向 {0} 自动让出 Ctrl+Z" },
                { "UndoLastAction.GlobalUndoKindBulkDelete", "批量删除" },
                { "UndoLastAction.GlobalUndoKindBulldoze", "推土机拆除" },
                { "UndoLastAction.GlobalUndoKindBuild", "新建建造" },
                { "UndoLastAction.GlobalUndoKindUpgrade", "升级 / 替换" },
                { "UndoLastAction.GlobalUndoKindServiceUpgrade", "建筑升级" },
                { "UndoLastAction.GlobalUndoKindZone", "分区涂刷" },
                { "UndoLastAction.GlobalUndoKindTerrain", "地形修改" },
                { "UndoLastAction.GlobalUndoKindRelocate", "建筑搬迁" },
                { "UndoLastAction.GlobalUndoKindDistrict", "行政区 / 区域" },
                { "UndoLastAction.GlobalUndoKindSurface", "地表 / 产业区" },
                { "UndoLastAction.GlobalUndoKindRoute", "交通线路" },
                { "UndoLastAction.GlobalUndoKindMetadata", "样式 / 政策 / 名称" },
                { "UndoLastAction.GlobalUndoKindMixed", "复合操作" },
                { "UndoLastAction.GlobalUndoJumpToStepTooltip", "连续撤回到此步（含该步）" },
                { "UndoLastAction.GlobalUndoJumpConfirm", "确认撤回前 {0} 步？" },
                { "UndoLastAction.GlobalUndoConfirmBtn", "确定" },
                { "UndoLastAction.GlobalUndoCancelBtn", "取消" },
                { "UndoLastAction.GlobalUndoBatchProgress", "连续撤回中：第 {0} / {1} 步" },
                { "UndoLastAction.ToastUndone", "已撤回" },
                { "UndoLastAction.ToastRedone", "已重做" },
                { "UndoLastAction.SkipReasonMissingStop", "站点已缺失 ({0})" },
                { "UndoLastAction.SkipReasonRoadConflict", "路网已变动 ({0})" },
                { "UndoLastAction.SkipReasonMovedTarget", "目标已变动 ({0})" },
                { "UndoLastAction.SkipReasonOccupiedLot", "地块已被占用 ({0})" },
                { "UndoLastAction.GlobalUndoRoutesUnit", "条线路" },
                { "UndoLastAction.GlobalUndoItemsUnit", "项" },
                { "UndoLastAction.GlobalUndoZonesUnit", "地块" },
                { "UndoLastAction.GlobalUndoTerrainUnit", "瓦片" },
                { "UndoLastAction.GlobalUndoLatestTag", "下一步" },
                { "UndoLastAction.GlobalUndoTimeJustNow", "刚刚" },
                { "UndoLastAction.GlobalUndoTimeSeconds", "{0}秒前" },
                { "UndoLastAction.GlobalUndoTimeMinutes", "{0}分钟前" },
                { "UndoLastAction.GlobalUndoTimeHours", "{0}小时前" },

            };
        }

        public void Unload()
        {
        }
    }
}
