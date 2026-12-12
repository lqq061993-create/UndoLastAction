using Colossal.UI.Binding;
using Game.UI;

namespace UndoLastAction
{
    public sealed class UndoUISystem : UISystemBase
    {
        private const string Group = "undolastaction";
        private bool m_PanelOpen;
        private bool m_WasAvailable;
        private ValueBinding<bool> m_CanUseBinding;
        private ValueBinding<bool> m_OptUndoFxBinding;
        private ValueBinding<bool> m_WhiteGlass;
        private ValueBinding<bool> m_CompatCanUndoBinding;
        private ValueBinding<bool> m_UndoBusyBinding;
        private ValueBinding<string> m_UndoNoticeBinding;
        private ValueBinding<string> m_UndoFinishedNoticeBinding;
        private ValueBinding<bool> m_CanFocusIssue;
        private ValueBinding<bool> m_ModConflict;
        private ValueBinding<string> m_RestoreVerification;
        private ValueBinding<bool> m_CanUndoBinding;
        private ValueBinding<bool> m_UndoInProgressBinding;
        private ValueBinding<int> m_UndoNextCountBinding;
        private ValueBinding<int> m_UndoRestoredCountBinding;
        private ValueBinding<int> m_UndoTotalCountBinding;
        private ValueBinding<int> m_UndoNotCapturedCountBinding;
        private ValueBinding<bool> m_UndoIncludeBuildingsBinding;
        private ValueBinding<bool> m_UndoIncludeNetworksBinding;
        private ValueBinding<bool> m_UndoIncludeAreasBinding;
        private ValueBinding<bool> m_UndoIncludeTreesBinding;
        private ValueBinding<bool> m_UndoIncludePropsBinding;
        private ValueBinding<bool> m_UndoIncludeDecalsBinding;
        private ValueBinding<int> m_UndoCountBuildingsBinding;
        private ValueBinding<int> m_UndoCountNetworksBinding;
        private ValueBinding<int> m_UndoCountAreasBinding;
        private ValueBinding<int> m_UndoCountTreesBinding;
        private ValueBinding<int> m_UndoCountPropsBinding;
        private ValueBinding<int> m_UndoCountDecalsBinding;
        private ValueBinding<int> m_UndoHistoryDepthBinding;
        private ValueBinding<int> m_UndoSkippedCountBinding;
        private ValueBinding<bool> m_UndoZeroMatchBinding;
        private ValueBinding<int> m_UndoFinishedRestoredCountBinding;
        private ValueBinding<int> m_UndoFinishedSkippedCountBinding;
        private ValueBinding<int> m_UndoFinishedTotalCountBinding;
        private ValueBinding<int> m_UndoFinishedNotCapturedCountBinding;
        private ValueBinding<int> m_UndoCaptureFailedCountBinding;
        private ValueBinding<bool> m_GlobalUndoEnabledBinding;
        private ValueBinding<bool> m_GlobalUndoTrackBuildBinding;
        private ValueBinding<bool> m_GlobalUndoTrackBulldozeBinding;
        private ValueBinding<bool> m_GlobalUndoTrackUpgradeBinding;
        private ValueBinding<bool> m_GlobalUndoTrackZoneBinding;
        private ValueBinding<bool> m_GlobalUndoTrackTerrainBinding;
        private ValueBinding<bool> m_GlobalUndoTrackRelocateBinding;
        private ValueBinding<bool> m_GlobalUndoTrackAreaDistrictBinding;
        private ValueBinding<bool> m_GlobalUndoTrackSurfacesBinding;
        private ValueBinding<bool> m_GlobalUndoTrackRoutesBinding;
        private ValueBinding<bool> m_OptUndoToastBinding;
        private ValueBinding<bool> m_GlobalUndoPreviewOverlayBinding;
        private ValueBinding<int> m_UndoToastSeqBinding;
        private ValueBinding<bool> m_UndoToastIsRedoBinding;
        private ValueBinding<string> m_UndoToastKindBinding;
        private ValueBinding<string> m_UndoToastLabelBinding;
        private ValueBinding<string> m_UndoToastSkipReasonBinding;
        private ValueBinding<int> m_BatchUndoCurrentBinding;
        private ValueBinding<int> m_BatchUndoTotalBinding;
        private ValueBinding<bool> m_OptSpatialBatchingBinding;
        private ValueBinding<bool> m_GlobalUndoTrackRouteStyleBinding;
        private ValueBinding<bool> m_GlobalUndoTrackPoliciesAndNamesBinding;
        private ValueBinding<int> m_GlobalUndoTerrainMemKbBinding;
        private ValueBinding<bool> m_GlobalUndoYieldingBinding;
        private ValueBinding<string> m_GlobalUndoYieldingToolBinding;
        private ValueBinding<string> m_GlobalUndoActiveKindBinding;
        private ValueBinding<string> m_GlobalUndoTopKindBinding;
        private ValueBinding<int> m_GlobalUndoTopCountBinding;
        private ValueBinding<string> m_GlobalUndoHistoryJsonBinding;
        private ValueBinding<bool> m_GlobalUndoPanelOpenBinding;
        private ValueBinding<bool> m_CanRedoBinding;
        private ValueBinding<int> m_RedoHistoryDepthBinding;
        private ValueBinding<string> m_RedoTopKindBinding;
        private ValueBinding<int> m_RedoTopCountBinding;
        private ValueBinding<bool> m_GlobalUndoActiveIsRedoBinding;
        private ValueBinding<bool> m_GlobalUndoRedoEnabledBinding;
        private ValueBinding<bool> m_GlobalUndoCoalesceBrushBinding;


        protected override void OnCreate()
        {
            base.OnCreate();
            AddBinding(m_CanUseBinding = new ValueBinding<bool>(Group, "canUse", false));
            AddBinding(m_WhiteGlass = new ValueBinding<bool>(Group, "whiteGlass", Mod.Settings?.UseWhiteGlass ?? true));
            AddBinding(m_OptUndoFxBinding = new ValueBinding<bool>(Group, "optUndoFx", false));
            AddBinding(m_CompatCanUndoBinding = new ValueBinding<bool>(Group, "compatCanUndo", false));
            AddBinding(m_UndoBusyBinding = new ValueBinding<bool>(Group, "undoBusy", false));
            AddBinding(m_UndoNoticeBinding = new ValueBinding<string>(Group, "undoNotice", ""));
            AddBinding(m_ModConflict = new ValueBinding<bool>(Group, "modConflict", false));
            AddBinding(m_CanFocusIssue = new ValueBinding<bool>(Group, "canFocusIssue", false));
            AddBinding(new TriggerBinding(Group, "focusRestoreIssue", () => Mod.Replay?.FocusRestoreIssue()));
            AddBinding(m_RestoreVerification = new ValueBinding<string>(Group, "restoreVerification", ""));
            AddBinding(m_UndoFinishedNoticeBinding = new ValueBinding<string>(Group, "undoFinishedNotice", ""));
            AddBinding(m_CanUndoBinding = new ValueBinding<bool>(Group, "canUndo", false));
            AddBinding(m_UndoInProgressBinding = new ValueBinding<bool>(Group, "undoInProgress", false));
            AddBinding(m_UndoNextCountBinding = new ValueBinding<int>(Group, "undoNextCount", 0));
            AddBinding(m_UndoRestoredCountBinding = new ValueBinding<int>(Group, "undoRestoredCount", 0));
            AddBinding(m_UndoTotalCountBinding = new ValueBinding<int>(Group, "undoTotalCount", 0));
            AddBinding(m_UndoNotCapturedCountBinding = new ValueBinding<int>(Group, "undoNotCapturedCount", 0));
            AddBinding(m_UndoIncludeBuildingsBinding = new ValueBinding<bool>(Group, "undoIncludeBuildings", true));
            AddBinding(m_UndoIncludeNetworksBinding = new ValueBinding<bool>(Group, "undoIncludeNetworks", true));
            AddBinding(m_UndoIncludeAreasBinding = new ValueBinding<bool>(Group, "undoIncludeAreas", true));
            AddBinding(m_UndoIncludeTreesBinding = new ValueBinding<bool>(Group, "undoIncludeTrees", true));
            AddBinding(m_UndoIncludePropsBinding = new ValueBinding<bool>(Group, "undoIncludeProps", true));
            AddBinding(m_UndoIncludeDecalsBinding = new ValueBinding<bool>(Group, "undoIncludeDecals", true));
            AddBinding(m_UndoCountBuildingsBinding = new ValueBinding<int>(Group, "undoCountBuildings", 0));
            AddBinding(m_UndoCountNetworksBinding = new ValueBinding<int>(Group, "undoCountNetworks", 0));
            AddBinding(m_UndoCountAreasBinding = new ValueBinding<int>(Group, "undoCountAreas", 0));
            AddBinding(m_UndoCountTreesBinding = new ValueBinding<int>(Group, "undoCountTrees", 0));
            AddBinding(m_UndoCountPropsBinding = new ValueBinding<int>(Group, "undoCountProps", 0));
            AddBinding(m_UndoCountDecalsBinding = new ValueBinding<int>(Group, "undoCountDecals", 0));
            AddBinding(m_UndoHistoryDepthBinding = new ValueBinding<int>(Group, "undoHistoryDepth", 0));
            AddBinding(m_UndoSkippedCountBinding = new ValueBinding<int>(Group, "undoSkippedCount", 0));
            AddBinding(m_UndoZeroMatchBinding = new ValueBinding<bool>(Group, "undoZeroMatch", false));
            AddBinding(m_UndoFinishedRestoredCountBinding = new ValueBinding<int>(Group, "undoFinishedRestoredCount", 0));
            AddBinding(m_UndoFinishedSkippedCountBinding = new ValueBinding<int>(Group, "undoFinishedSkippedCount", 0));
            AddBinding(m_UndoFinishedTotalCountBinding = new ValueBinding<int>(Group, "undoFinishedTotalCount", 0));
            AddBinding(m_UndoFinishedNotCapturedCountBinding = new ValueBinding<int>(Group, "undoFinishedNotCapturedCount", 0));
            AddBinding(m_UndoCaptureFailedCountBinding = new ValueBinding<int>(Group, "undoCaptureFailedCount", 0));
            AddBinding(m_GlobalUndoEnabledBinding = new ValueBinding<bool>(Group, "globalUndoEnabled", true));
            AddBinding(m_GlobalUndoTrackBuildBinding = new ValueBinding<bool>(Group, "globalUndoTrackBuild", true));
            AddBinding(m_GlobalUndoTrackBulldozeBinding = new ValueBinding<bool>(Group, "globalUndoTrackBulldoze", true));
            AddBinding(m_GlobalUndoTrackUpgradeBinding = new ValueBinding<bool>(Group, "globalUndoTrackUpgrade", true));
            AddBinding(m_GlobalUndoTrackZoneBinding = new ValueBinding<bool>(Group, "globalUndoTrackZone", true));
            AddBinding(m_GlobalUndoTrackTerrainBinding = new ValueBinding<bool>(Group, "globalUndoTrackTerrain", true));
            AddBinding(m_GlobalUndoTrackRelocateBinding = new ValueBinding<bool>(Group, "globalUndoTrackRelocate", true));
            AddBinding(m_GlobalUndoTrackAreaDistrictBinding = new ValueBinding<bool>(Group, "globalUndoTrackAreaDistrict", true));
            AddBinding(m_GlobalUndoTrackSurfacesBinding = new ValueBinding<bool>(Group, "globalUndoTrackSurfacesAndLots", true));
            AddBinding(m_GlobalUndoTrackRoutesBinding = new ValueBinding<bool>(Group, "globalUndoTrackRoutes", true));
            AddBinding(m_OptUndoToastBinding = new ValueBinding<bool>(Group, "optUndoToast", true));
            AddBinding(m_GlobalUndoPreviewOverlayBinding = new ValueBinding<bool>(Group, "globalUndoPreviewOverlay", false));
            AddBinding(m_UndoToastSeqBinding = new ValueBinding<int>(Group, "undoToastSeq", 0));
            AddBinding(m_UndoToastIsRedoBinding = new ValueBinding<bool>(Group, "undoToastIsRedo", false));
            AddBinding(m_UndoToastKindBinding = new ValueBinding<string>(Group, "undoToastKind", "none"));
            AddBinding(m_UndoToastLabelBinding = new ValueBinding<string>(Group, "undoToastLabel", string.Empty));
            AddBinding(m_UndoToastSkipReasonBinding = new ValueBinding<string>(Group, "undoToastSkipReason", string.Empty));
            AddBinding(m_BatchUndoCurrentBinding = new ValueBinding<int>(Group, "batchUndoCurrent", 0));
            AddBinding(m_BatchUndoTotalBinding = new ValueBinding<int>(Group, "batchUndoTotal", 0));
            AddBinding(m_OptSpatialBatchingBinding = new ValueBinding<bool>(Group, "optSpatialBatching", false));
            AddBinding(m_GlobalUndoTrackRouteStyleBinding = new ValueBinding<bool>(Group, "globalUndoTrackRouteStyle", false));
            AddBinding(m_GlobalUndoTrackPoliciesAndNamesBinding = new ValueBinding<bool>(Group, "globalUndoTrackPoliciesAndNames", false));
            AddBinding(m_GlobalUndoTerrainMemKbBinding = new ValueBinding<int>(Group, "globalUndoTerrainMemKB", 0));
            AddBinding(m_GlobalUndoYieldingBinding = new ValueBinding<bool>(Group, "globalUndoYielding", false));
            AddBinding(m_GlobalUndoYieldingToolBinding = new ValueBinding<string>(Group, "globalUndoYieldingTool", string.Empty));
            AddBinding(m_GlobalUndoActiveKindBinding = new ValueBinding<string>(Group, "globalUndoActiveKind", "none"));
            AddBinding(m_GlobalUndoTopKindBinding = new ValueBinding<string>(Group, "globalUndoTopKind", "none"));
            AddBinding(m_GlobalUndoTopCountBinding = new ValueBinding<int>(Group, "globalUndoTopCount", 0));
            AddBinding(m_GlobalUndoHistoryJsonBinding = new ValueBinding<string>(Group, "globalUndoHistoryJson", "[]"));
            AddBinding(m_GlobalUndoPanelOpenBinding = new ValueBinding<bool>(Group, "globalUndoPanelOpen", false));
            AddBinding(m_CanRedoBinding = new ValueBinding<bool>(Group, "canRedo", false));
            AddBinding(m_RedoHistoryDepthBinding = new ValueBinding<int>(Group, "redoHistoryDepth", 0));
            AddBinding(m_RedoTopKindBinding = new ValueBinding<string>(Group, "redoTopStepKind", "none"));
            AddBinding(m_RedoTopCountBinding = new ValueBinding<int>(Group, "redoTopStepCount", 0));
            AddBinding(m_GlobalUndoActiveIsRedoBinding = new ValueBinding<bool>(Group, "globalUndoActiveIsRedo", false));
            AddBinding(m_GlobalUndoRedoEnabledBinding = new ValueBinding<bool>(Group, "globalUndoRedoEnabled", true));
            AddBinding(m_GlobalUndoCoalesceBrushBinding = new ValueBinding<bool>(Group, "globalUndoCoalesceBrush", true));
            AddBinding(new TriggerBinding(Group, "undo", () => Mod.Replay?.RequestUndo()));
            AddBinding(new TriggerBinding(Group, "redo", () => Mod.Replay?.RequestRedo()));
            AddBinding(new TriggerBinding(Group, "cancelUndo", () => Mod.Replay?.Pause()));
            AddBinding(new TriggerBinding(Group, "stopUndo", () => Mod.Replay?.Stop()));
            AddBinding(new TriggerBinding(Group, "dismissUndoNotice", DismissNotice));
            AddBinding(new TriggerBinding(Group, "clearGlobalUndoHistory", ClearHistory));
            AddBinding(new TriggerBinding(Group, "toggleGlobalUndoPanel", () => SetPanelOpen(!m_PanelOpen)));
            AddBinding(new TriggerBinding<bool>(Group, "setGlobalUndoPanelOpen", SetPanelOpen));
            AddBinding(new TriggerBinding<bool>(Group, "setInputBlocked", inputBlocked =>
            {
                if (Mod.Replay != null) Mod.Replay.InputBlocked = m_WasAvailable && inputBlocked;
            }));
            AddBinding(new TriggerBinding<int>(Group, "focusHistoryStep", stepId => Mod.Replay?.FocusHistoryStep(stepId)));
            AddBinding(new TriggerBinding<int>(Group, "hoverHistoryStep", stepId => Mod.Replay?.SetHoveredHistoryStep(stepId)));
            AddBinding(new TriggerBinding<int>(Group, "undoToHistoryStep", stepId => Mod.Replay?.RequestUndoToStep(stepId)));
            AddBinding(new TriggerBinding<string, bool>(Group, "setOption", SetOption));
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            UndoReplaySystem replay = World.GetExistingSystemManaged<UndoReplaySystem>();
            bool canUse = replay?.CanUse == true && Compatibility.CanAccessUi;
            if (!canUse && !m_WasAvailable) return;
            m_WasAvailable = canUse;
            m_CanUseBinding.Update(canUse);
            if (!canUse)
            {
                m_PanelOpen = false;
                if (replay != null)
                {
                    replay.InputBlocked = false;
                    replay.SetHoveredHistoryStep(-1);
                }
            }

            UndoAssetMask selectedCategories = canUse ? replay.SelectedCategories : UndoAssetMask.All;
            var undoUi = canUse ? replay.History.GetSelectiveUiSnapshot(selectedCategories, replay.Snapshots) : default;
            UndoAssetMask undoMaskUi = undoUi.HasActiveUndo ? undoUi.EffectiveMask : selectedCategories;
            bool canUndo = canUse && replay.CanStart && undoUi.CanUndo;
            bool betweenSteps = canUse && replay.HasActiveBatchUndo && !undoUi.HasActiveUndo;
            bool undoInProgress = undoUi.IsInProgress || betweenSteps;
            bool undoBusy = undoUi.HasActiveUndo || betweenSteps;
            int undoNext = undoUi.NextCount;
            int undoRestored = undoBusy ? undoUi.RestoredCount : 0;
            int undoSkipped = undoBusy ? undoUi.SkippedCount : 0;
            int undoTotal = undoBusy ? undoUi.ActiveTotalCount : 0;
            string undoNotice = undoUi.Notice ?? string.Empty;
            string undoFinishedNotice = undoUi.FinishedNotice ?? string.Empty;
            string verification = canUse && undoFinishedNotice.Length > 0 ? replay.History.Remaps.Verification : string.Empty;
            if (verification.Length > 0 && (undoFinishedNotice == "UndoSubmitted" || undoFinishedNotice == "RedoSubmitted" ||
                undoFinishedNotice == "UndoSubmittedPartial" || undoFinishedNotice == "RedoSubmittedPartial"))
            {
                if (replay.History.Remaps.HasPending) undoFinishedNotice = "RestoreChecking";
                else if (replay.History.Remaps.NeedsReview) undoFinishedNotice = "RestoreReview";
            }
            m_RestoreVerification.Update(verification);
            m_ModConflict.Update(canUse && LoadedMods.HasConflict);
            m_CanFocusIssue.Update(verification.Length > 0 && replay.History.Remaps.IssuePosition.HasValue);
            int undoNotCaptured = undoUi.NotCapturedCount;
            int undoHistoryDepth = undoUi.HistoryDepth;
            bool undoZeroMatch = undoUi.ZeroMatch;
            m_WhiteGlass.Update(Mod.Settings?.UseWhiteGlass ?? true);
            m_OptUndoFxBinding.Update(canUse && Mod.Settings?.EnableUndoProgressFx == true);
            m_CompatCanUndoBinding.Update(canUse && Compatibility.CanReplay);
            m_UndoIncludeBuildingsBinding.Update((undoMaskUi & UndoAssetMask.Buildings) != 0);
            m_UndoIncludeNetworksBinding.Update((undoMaskUi & UndoAssetMask.Networks) != 0);
            m_UndoIncludeAreasBinding.Update((undoMaskUi & UndoAssetMask.Areas) != 0);
            m_UndoIncludeTreesBinding.Update((undoMaskUi & UndoAssetMask.Trees) != 0);
            m_UndoIncludePropsBinding.Update((undoMaskUi & UndoAssetMask.Props) != 0);
            m_UndoIncludeDecalsBinding.Update((undoMaskUi & UndoAssetMask.Decals) != 0);
            m_UndoBusyBinding.Update(undoBusy);
            m_UndoNoticeBinding.Update(undoNotice);
            m_UndoFinishedNoticeBinding.Update(undoFinishedNotice);
            m_CanUndoBinding.Update(canUndo);
            m_UndoInProgressBinding.Update(undoInProgress);
            m_UndoNextCountBinding.Update(undoNext);
            m_UndoRestoredCountBinding.Update(undoRestored);
            m_UndoTotalCountBinding.Update(undoTotal);
            m_UndoNotCapturedCountBinding.Update(undoNotCaptured);
            m_UndoCountBuildingsBinding.Update(canUse ? undoUi.Counts.Buildings : 0);
            m_UndoCountNetworksBinding.Update(canUse ? undoUi.Counts.Networks : 0);
            m_UndoCountAreasBinding.Update(canUse ? undoUi.Counts.Areas : 0);
            m_UndoCountTreesBinding.Update(canUse ? undoUi.Counts.Trees : 0);
            m_UndoCountPropsBinding.Update(canUse ? undoUi.Counts.Props : 0);
            m_UndoCountDecalsBinding.Update(canUse ? undoUi.Counts.Decals : 0);
            m_UndoHistoryDepthBinding.Update(undoHistoryDepth);
            m_UndoSkippedCountBinding.Update(undoSkipped);
            m_UndoZeroMatchBinding.Update(undoZeroMatch);
            m_UndoFinishedRestoredCountBinding.Update(undoUi.FinishedRestoredCount);
            m_UndoFinishedSkippedCountBinding.Update(undoUi.FinishedSkippedCount);
            m_UndoFinishedTotalCountBinding.Update(undoUi.FinishedTotalCount);
            m_UndoFinishedNotCapturedCountBinding.Update(undoUi.FinishedNotCapturedCount);
            m_UndoCaptureFailedCountBinding.Update(canUse ? undoUi.CaptureFailedCount : 0);

            GlobalUndoUiState globalUndoUi = canUse ? replay.History.GetGlobalUiState(replay.Tools, selectedCategories) : default;
            m_GlobalUndoEnabledBinding.Update(!canUse || globalUndoUi.GlobalUndoEnabled);
            m_GlobalUndoTrackBuildBinding.Update(!canUse || globalUndoUi.TrackBuild);
            m_GlobalUndoTrackBulldozeBinding.Update(!canUse || globalUndoUi.TrackBulldoze);
            m_GlobalUndoTrackUpgradeBinding.Update(!canUse || globalUndoUi.TrackUpgrade);
            m_GlobalUndoTrackZoneBinding.Update(!canUse || globalUndoUi.TrackZone);
            m_GlobalUndoTrackTerrainBinding.Update(!canUse || globalUndoUi.TrackTerrain);
            m_GlobalUndoTrackRelocateBinding.Update(!canUse || globalUndoUi.TrackRelocate);
            m_GlobalUndoTrackAreaDistrictBinding.Update(!canUse || globalUndoUi.TrackAreaDistrict);
            m_GlobalUndoTrackSurfacesBinding.Update(!canUse || globalUndoUi.TrackSurfacesAndLots);
            m_GlobalUndoTrackRoutesBinding.Update(!canUse || globalUndoUi.TrackRoutes);
            m_OptUndoToastBinding.Update(!canUse || globalUndoUi.UndoToastEnabled);
            m_GlobalUndoPreviewOverlayBinding.Update(canUse && globalUndoUi.PreviewOverlayEnabled);
            m_UndoToastSeqBinding.Update(canUse ? globalUndoUi.ToastSeq : 0);
            m_UndoToastIsRedoBinding.Update(canUse && globalUndoUi.ToastIsRedo);
            m_UndoToastKindBinding.Update(canUse ? (globalUndoUi.ToastKind ?? "none") : "none");
            m_UndoToastLabelBinding.Update(canUse ? (globalUndoUi.ToastLabel ?? string.Empty) : string.Empty);
            m_UndoToastSkipReasonBinding.Update(canUse ? (globalUndoUi.ToastSkipReason ?? string.Empty) : string.Empty);
            m_BatchUndoCurrentBinding.Update(canUse && replay.HasActiveBatchUndo ? replay.BatchUndoCurrent : 0);
            m_BatchUndoTotalBinding.Update(canUse && replay.HasActiveBatchUndo ? replay.BatchUndoTotal : 0);
            m_OptSpatialBatchingBinding.Update(canUse && globalUndoUi.SpatialBuildingBatchingEnabled);
            m_GlobalUndoTrackRouteStyleBinding.Update(canUse && globalUndoUi.TrackRouteStyle);
            m_GlobalUndoTrackPoliciesAndNamesBinding.Update(canUse && globalUndoUi.TrackPoliciesAndNames);
            m_GlobalUndoTerrainMemKbBinding.Update(canUse ? globalUndoUi.TerrainMemoryKB : 0);
            m_GlobalUndoYieldingBinding.Update(canUse && globalUndoUi.ExternalToolYielding);
            m_GlobalUndoYieldingToolBinding.Update(canUse ? (globalUndoUi.ExternalToolName ?? string.Empty) : string.Empty);
            m_GlobalUndoActiveKindBinding.Update(canUse ? (globalUndoUi.ActiveStepKind ?? "none") : "none");
            m_GlobalUndoTopKindBinding.Update(canUse ? (globalUndoUi.TopStepKind ?? "none") : "none");
            m_GlobalUndoTopCountBinding.Update(canUse ? globalUndoUi.TopStepCount : 0);
            m_GlobalUndoHistoryJsonBinding.Update(canUse ? (globalUndoUi.HistoryJson ?? "[]") : "[]");
            m_GlobalUndoPanelOpenBinding.Update(m_PanelOpen);
            m_CanRedoBinding.Update(canUse && replay.CanStart && globalUndoUi.CanRedo);
            m_RedoHistoryDepthBinding.Update(canUse ? globalUndoUi.RedoHistoryDepth : 0);
            m_RedoTopKindBinding.Update(canUse ? (globalUndoUi.RedoTopStepKind ?? "none") : "none");
            m_RedoTopCountBinding.Update(canUse ? globalUndoUi.RedoTopStepCount : 0);
            m_GlobalUndoActiveIsRedoBinding.Update(canUse && globalUndoUi.ActiveIsRedo);
            m_GlobalUndoRedoEnabledBinding.Update(!canUse || globalUndoUi.RedoEnabled);
            m_GlobalUndoCoalesceBrushBinding.Update(!canUse || globalUndoUi.CoalesceBrushStrokes);
        }

        private void SetPanelOpen(bool open)
        {
            m_PanelOpen = open && m_WasAvailable && Mod.Replay?.CanUse == true;
            if (!m_PanelOpen)
            {
                Mod.Replay?.SetHoveredHistoryStep(-1);
            }
            m_GlobalUndoPanelOpenBinding.Update(m_PanelOpen);
        }

        private static void DismissNotice()
        {
            var replay = Mod.Replay;
            if (replay != null) replay.History.DismissFinishedNotice(replay.Snapshots);
        }

        private static void ClearHistory()
        {
            var replay = Mod.Replay;
            if (replay?.CanUse == true && !replay.HasPendingWrites)
                replay.History.ClearHistory(replay.Snapshots);
        }

        private static void SetOption(string key, bool value)
        {
            var settings = Mod.Settings;
            if (settings == null || Mod.Replay?.CanUse != true) return;
            switch (key)
            {
                case "whiteGlass": settings.UseWhiteGlass = value; break;
                case "enableUndoProgressFx": settings.EnableUndoProgressFx = value; break;
                case "globalUndoEnabled": settings.EnableGlobalUndo = value; break;
                case "enableRedo": settings.EnableRedo = value; break;
                case "coalesceBrushStrokes": settings.CoalesceBrushStrokes = value; break;
                case "undoTrackBuild": settings.UndoTrackBuild = value; break;
                case "undoTrackBulldoze": settings.UndoTrackBulldoze = value; break;
                case "undoTrackUpgrade": settings.UndoTrackUpgrade = value; break;
                case "undoTrackZone": settings.UndoTrackZone = value; break;
                case "undoTrackTerrain": settings.UndoTrackTerrain = value; break;
                case "undoTrackRelocate": settings.UndoTrackRelocate = value; break;
                case "undoTrackAreaDistrict": settings.UndoTrackAreaDistrict = value; break;
                case "undoTrackSurfacesAndLots": settings.UndoTrackSurfacesAndLots = value; break;
                case "undoTrackRoutes": settings.UndoTrackRoutes = value; break;
                case "undoTrackRouteStyle": settings.UndoTrackRouteStyle = value; break;
                case "undoTrackPoliciesAndNames": settings.UndoTrackPoliciesAndNames = value; break;
                case "enableSpatialBuildingBatching": settings.EnableSpatialBuildingBatching = value; break;
                case "enableUndoToast": settings.EnableUndoToast = value; break;
                case "enableHistoryPreviewOverlay":
                    settings.EnableHistoryPreviewOverlay = value;
                    if (!value) Mod.Replay?.SetHoveredHistoryStep(-1);
                    break;
                case "undoBuildings": settings.UndoBuildings = value; break;
                case "undoNetworks": settings.UndoNetworks = value; break;
                case "undoAreas": settings.UndoAreas = value; break;
                case "undoTrees": settings.UndoTrees = value; break;
                case "undoProps": settings.UndoProps = value; break;
                case "undoDecals": settings.UndoDecals = value; break;
                default: return;
            }
            settings.ApplyAndSave();
        }
    }
}
