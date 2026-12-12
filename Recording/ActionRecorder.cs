using System;
using System.Collections.Generic;
using Colossal.Collections;
using Colossal.Mathematics;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Game.Zones;
using ZoneCell = Game.Zones.Cell;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private readonly GlobalUndoHistoryStack<GlobalUndoTransaction> m_History =
            new GlobalUndoHistoryStack<GlobalUndoTransaction>(GlobalUndoPolicy.DefaultHistoryDepth, TerrainTileLogic.DefaultMemoryBudgetBytes);
        private readonly GlobalUndoHistoryStack<GlobalUndoTransaction> m_RedoStack =
            new GlobalUndoHistoryStack<GlobalUndoTransaction>(GlobalUndoPolicy.DefaultHistoryDepth, TerrainTileLogic.DefaultMemoryBudgetBytes);
        private readonly StrokeCoalescerState m_Coalescer = new StrokeCoalescerState();

        private readonly EntityRemapTable m_EntityRemaps = new EntityRemapTable();
        internal EntityRemapTable Remaps => m_EntityRemaps;

        private GlobalUndoTransaction m_OpenStroke;
        private int m_PreApplyFrame = -1;
        private int m_PostApplyFrame = -1;
        internal bool HasPendingPreApplyForFrame(int frame) =>
            m_OpenStroke != null && m_PreApplyFrame == frame && m_PostApplyFrame != frame;
        private int m_NextStepId = 1;
        private int m_HistoryRevision = 1;
        private string m_CachedHistoryJson = "[]";
        private int m_CachedHistoryJsonRevision = -1;

        // Active replay state machine
        public static GlobalUndoTrackOptions ReadTrackOptions()
        {
            Settings s = Mod.Settings;
            if (s == null)
            {
                return GlobalUndoTrackOptions.AllEnabled;
            }
            return new GlobalUndoTrackOptions
            {
                Enabled = s.EnableGlobalUndo,
                TrackBuild = s.UndoTrackBuild,
                TrackBulldoze = s.UndoTrackBulldoze,
                TrackUpgrade = s.UndoTrackUpgrade,
                TrackZone = s.UndoTrackZone,
                TrackTerrain = s.UndoTrackTerrain,
                TrackRelocate = s.UndoTrackRelocate,
                TrackAreaDistrict = s.UndoTrackAreaDistrict,
                TrackSurfacesAndLots = s.UndoTrackSurfacesAndLots,
                TrackRoutes = s.UndoTrackRoutes,
                TrackRouteStyle = s.UndoTrackRouteStyle,
                TrackPoliciesAndNames = s.UndoTrackPoliciesAndNames,
                CoalesceBrushStrokes = s.CoalesceBrushStrokes,
            };
        }

        private void SyncHistoryDepthLimit()
        {
            int limit = Mod.Settings != null
                ? GlobalUndoPolicy.ClampHistoryDepth(Mod.Settings.MaxUndoHistorySteps)
                : GlobalUndoPolicy.DefaultHistoryDepth;
            bool changed = false;
            if (m_History.MaxDepth != limit)
            {
                int prevCount = m_History.Count;
                m_History.SetMaxDepth(limit);
                if (m_History.Count != prevCount) changed = true;
            }
            if (m_RedoStack.MaxDepth != limit)
            {
                int prevRedo = m_RedoStack.Count;
                m_RedoStack.SetMaxDepth(limit);
                if (m_RedoStack.Count != prevRedo) changed = true;
            }
            if (changed)
            {
                MarkHistoryChanged();
            }
        }

        private void MarkHistoryChanged()
        {
            m_HistoryRevision++;
        }
        public void ClearHistory(SnapshotReplay deletionUndo)
        {
            m_OpenStroke = null;
            m_PreApplyFrame = -1;
            m_Coalescer.Reset();
            m_History.Clear();
            m_RedoStack.Clear();
            m_PostApplyFrame = -1;
            m_EntityRemaps.Clear();
            m_PendingInPlaceRefreshNetPositions.Clear();
            m_PendingInPlaceRefreshBuildings.Clear();
            ClearActiveReplayState(deletionUndo, clearHistory: true);
            m_Notice = string.Empty;
            m_CaptureFailedCount = 0;
            ClearFinishedNotice();
            MarkHistoryChanged();
        }

        public void PushBulkDelete(SnapshotReplay.DetachedSnapshot snapshot, string source = "Bulk Delete")
        {
            FlushOpenStroke();
            ClearFinishedNotice();

            if (snapshot == null)
            {
                return;
            }

            if (snapshot.TotalCount <= 0)
            {
                if (snapshot.NotCaptured.Total > 0)
                {
                    m_CaptureFailedCount = snapshot.NotCaptured.Total;
                    m_Notice = "UndoNothingCaptured";
                }
                else
                {
                    m_CaptureFailedCount = 0;
                    RefreshIdleNotice();
                }
                return;
            }

            var tx = new GlobalUndoTransaction
            {
                StepId = m_NextStepId++,
                Kind = GlobalUndoActionKind.BulkDelete,
                SourceToolId = source,
                CreatedUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                DeletedSnapshot = snapshot,
            };
            PushTransactionInternal(tx);
            if (tx.CreatedEntities.Count > 0 || tx.InPlaceNetPatches.Count > 0 ||
                tx.PreservedSplitRefreshTargets.Count > 0 || tx.RelocatePatches.Count > 0 ||
                (tx.DeletedSnapshot != null && tx.DeletedSnapshot.Counts.Networks > 0))
            {
                StatusLogger.Write(
                    $"[State: undo-capture, Step: {tx.StepId}, Tool: {tx.SourceToolId}, Kind: {tx.Kind}, " +
                    $"Created: {tx.CreatedEntities.Count}, Deleted: {tx.DeletedCount}, " +
                    $"InPlace: {tx.InPlaceNetPatches.Count}, Relocate: {tx.RelocatePatches.Count}, " +
                    $"SplitRefresh: {tx.PreservedSplitRefreshTargets.Count}]");
            }
        }

        private void PushTransactionInternal(GlobalUndoTransaction tx)
        {
            if (tx == null || !tx.HasAnyPayload)
            {
                return;
            }

            if (!tx.Bounds.HasBounds)
            {
                tx.Bounds = ComputeTransactionBounds(tx);
            }
            if (string.IsNullOrEmpty(tx.PrimaryLabel))
            {
                tx.PrimaryLabel = ActionLabelResolver.ResolveTransactionLabel(tx);
            }
            tx.ClearTransientState();
            SyncHistoryDepthLimit();
            m_CaptureFailedCount = 0;
            ClearFinishedNotice();
            m_History.Push(tx);
            // Standard editor semantics: any new player action invalidates the Redo stack.
            m_RedoStack.Clear();
            RefreshIdleNotice();
            MarkHistoryChanged();
        }

        private void RefreshIdleNotice()
        {
            if (m_ActiveTx != null)
            {
                return;
            }

            GlobalUndoTransaction top = m_History.Peek();
            if (top == null)
            {
                m_Notice = string.Empty;
                return;
            }

            if (top.DeletedSnapshot != null && top.DeletedSnapshot.TotalCount > 0)
            {
                m_Notice = top.DeletedSnapshot.Truncated ? "UndoPartial" : "UndoGeometryOnly";
            }
            else if (top.TerrainPatch != null && top.TerrainPatch.Truncated)
            {
                m_Notice = "UndoPartial";
            }
            else
            {
                m_Notice = string.Empty;
            }
        }

        internal GlobalUndoTransaction PeekTopTransaction() => m_History.Peek();
        internal GlobalUndoTransaction PeekTopRedoTransaction() => m_RedoStack.Peek();

        internal int StepIdAtDepth(int depth) => m_History.GetNewestAt(depth).StepId;

        internal int CountStepsToUndoThrough(int targetStepId)
        {
            if (targetStepId <= 0) return 0;
            for (int i = 0; i < m_History.Count; i++)
            {
                GlobalUndoTransaction tx = m_History.GetNewestAt(i);
                if (tx != null && tx.StepId == targetStepId)
                {
                    return i + 1;
                }
            }
            return 0;
        }

        internal bool TryGetStepBounds(int stepId, out GlobalUndoActionKind kind, out ActionBounds bounds)
        {
            kind = GlobalUndoActionKind.None;
            bounds = default;
            if (stepId <= 0) return false;

            if (m_OpenStroke != null && m_OpenStroke.StepId == stepId)
            {
                kind = ClassifyTransactionKind(m_OpenStroke);
                bounds = m_OpenStroke.Bounds.HasBounds ? m_OpenStroke.Bounds : ComputeTransactionBounds(m_OpenStroke);
                return bounds.HasBounds;
            }

            if (m_ActiveTx != null && m_ActiveTx.StepId == stepId)
            {
                kind = m_ActiveTx.Kind;
                bounds = m_ActiveTx.Bounds;
                return bounds.HasBounds;
            }

            for (int i = 0; i < m_History.Count; i++)
            {
                GlobalUndoTransaction tx = m_History.GetNewestAt(i);
                if (tx != null && tx.StepId == stepId)
                {
                    kind = tx.Kind;
                    bounds = tx.Bounds;
                    return bounds.HasBounds;
                }
            }

            return false;
        }

        private static GlobalUndoActionKind ClassifyTransactionKind(GlobalUndoTransaction tx)
        {
            bool hasCreated = tx.CreatedEntities.Count > 0;
            bool hasDeleted = tx.DeletedSnapshot != null && tx.DeletedSnapshot.TotalCount > 0;
            bool hasIncidental = tx.HasRoadBuildReconciliation ||
                (hasCreated && !tx.HasSemanticUpgradeOrReplace && tx.InPlaceNetPatches.Count > 0);
            bool hasSemanticUpgrade = tx.HasSemanticUpgradeOrReplace ||
                (!hasIncidental && tx.InPlaceNetPatches.Count > 0);

            return GlobalUndoPolicy.ClassifyActionKind(
                tx.SourceToolId,
                hasCreated: hasCreated,
                hasDeleted: hasDeleted,
                hasSemanticUpgradeOrReplace: hasSemanticUpgrade,
                hasIncidentalNetAdjustment: hasIncidental,
                hasZone: tx.ZoneChanges.Count > 0,
                hasTerrain: tx.TerrainPatch != null && tx.TerrainPatch.TileCount > 0,
                hasRelocate: tx.RelocatePatches.Count > 0,
                hasAreaDistrict: tx.DistrictOnlyCount > 0,
                hasRoute: tx.RouteChanges.Count > 0,
                hasSurfaceArea: tx.SurfaceAreaCount > 0,
                hasOnlyServiceUpgrade: tx.HasOnlyServiceUpgradeCreated,
                hasMetadata: tx.MetadataChanges.Count > 0);
        }

        public void FlushOpenStroke()
        {
            if (m_OpenStroke == null)
            {
                m_Coalescer.Reset();
                m_PreApplyFrame = -1;
                return;
            }

            GlobalUndoTransaction tx = m_OpenStroke;
            m_OpenStroke = null;
            m_Coalescer.Reset();
            m_PreApplyFrame = -1;

            GlobalUndoTrackOptions opts = ReadTrackOptions();
            tx.Kind = ClassifyTransactionKind(tx);

            if (tx.Kind == GlobalUndoActionKind.None || !tx.HasAnyPayload)
            {
                return;
            }

            if (!GlobalUndoPolicy.IsKindTracked(in opts, tx.Kind))
            {
                return;
            }

            PushTransactionInternal(tx);
            if (tx.CreatedEntities.Count > 0 || tx.InPlaceNetPatches.Count > 0 ||
                tx.PreservedSplitRefreshTargets.Count > 0 || tx.RelocatePatches.Count > 0 ||
                (tx.DeletedSnapshot != null && tx.DeletedSnapshot.Counts.Networks > 0))
            {
                StatusLogger.Write(
                    $"[State: undo-capture, Step: {tx.StepId}, Tool: {tx.SourceToolId}, Kind: {tx.Kind}, " +
                    $"Created: {tx.CreatedEntities.Count}, Deleted: {tx.DeletedCount}, " +
                    $"InPlace: {tx.InPlaceNetPatches.Count}, Relocate: {tx.RelocatePatches.Count}, " +
                    $"SplitRefresh: {tx.PreservedSplitRefreshTargets.Count}]");
            }
        }

        public void TickCoalescer(ToolSystem toolSystem, int currentFrame)
        {
            SyncHistoryDepthLimit();
            if (m_OpenStroke == null)
            {
                return;
            }

            string toolId = toolSystem?.activeTool?.toolID ?? string.Empty;
            bool isBrushing = toolSystem?.activeTool != null && toolSystem.activeTool.brushing;
            bool appliedThisFrame = m_PreApplyFrame == currentFrame;

            if (m_Coalescer.ShouldFinalize(toolId, isBrushing, appliedThisFrame, currentFrame))
            {
                FlushOpenStroke();
            }
        }

        public void OnPreApply(
            EntityManager em,
            ToolSystem toolSystem,
            SnapshotReplay deletionUndo,
            EntityQuery tempQuery,
            EntityQuery zoneTempQuery)
        {
            OnPreApply(em, toolSystem, deletionUndo, tempQuery, zoneTempQuery, default(EntityQuery), null);
        }

        public void OnPreApply(
            EntityManager em,
            ToolSystem toolSystem,
            SnapshotReplay deletionUndo,
            EntityQuery tempQuery,
            EntityQuery zoneTempQuery,
            EntityQuery brushTempQuery,
            TerrainSystem terrainSystem)
        {
            if (HasActiveUndo || !Compatibility.CanCapture || m_PreApplyFrame == UnityEngine.Time.frameCount)
            {
                return;
            }

            ToolBaseSystem activeTool = toolSystem?.activeTool;
            if (activeTool == null)
            {
                return;
            }

            GlobalUndoTrackOptions opts = ReadTrackOptions();
            string toolId = activeTool.toolID ?? string.Empty;
            string toolTypeName = activeTool.GetType().FullName ?? activeTool.GetType().Name;
            if (!GlobalUndoPolicy.ShouldCaptureForTool(in opts, toolId, toolTypeName, IsReplaying))
            {
                return;
            }

            bool hasTemp = !tempQuery.IsEmptyIgnoreFilter;
            bool hasZoneTemp = opts.TrackZone && !zoneTempQuery.IsEmptyIgnoreFilter;
            bool hasBrushTemp = opts.TrackTerrain && terrainSystem != null && !brushTempQuery.IsEmptyIgnoreFilter;
            if (!hasTemp && !hasZoneTemp && !hasBrushTemp)
            {
                return;
            }

            int frame = UnityEngine.Time.frameCount;
            bool isBrushing = activeTool.brushing;
            bool canCoalesce = GlobalUndoPolicy.CanCoalesceStroke(toolId, isBrushing, opts.CoalesceBrushStrokes);
            if (!canCoalesce || !m_Coalescer.ShouldCoalesce(toolId, isBrushing, frame))
            {
                FlushOpenStroke();
            }

            if (m_OpenStroke == null)
            {
                m_OpenStroke = new GlobalUndoTransaction
                {
                    StepId = m_NextStepId++,
                    SourceToolId = toolId,
                    CreatedUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    PendingModifiedInPlace = new Dictionary<Entity, InPlaceNetRecord>(),
                    PendingModifiedDeleteFallbacks = new Dictionary<Entity, SnapshotReplay.DetachedSnapshot>(),
                    PendingTempLineage = new Dictionary<Entity, TempNetLineage>(),
                    PendingNewTempNodes = new HashSet<Entity>(),
                    PendingOriginalNetMeta = new Dictionary<Entity, InPlaceNetRecord>(),
                    PendingDeletedNetFallbacks = new Dictionary<Entity, SnapshotReplay.DetachedSnapshot>(),
                    PendingRelocateCandidates = new Dictionary<Entity, InPlaceObjectRelocateRecord>(),
                    PendingAreaModifyCandidates = new Dictionary<Entity, AreaDistrictChangeRecord>(),
                    PendingAreaDeleteCandidates = new Dictionary<Entity, AreaDistrictChangeRecord>(),
                    RecordedAreaDistrictEntities = new HashSet<Entity>(),
                    PendingRouteModifyCandidates = new Dictionary<Entity, RouteChangeRecord>(),
                    PendingRouteDeleteCandidates = new Dictionary<Entity, RouteChangeRecord>(),
                    RecordedRouteEntities = new HashSet<Entity>(),
                    PendingCapturedPositions = new List<float3>(16),
                };
            }

            m_Coalescer.RecordApply(toolId, isBrushing, frame);
            m_PreApplyFrame = frame;

            // Stage only the zoning changes proposed for this apply.
            m_OpenStroke.PendingZoneChanges.Clear();
            if (opts.TrackZone && hasZoneTemp)
            {
                CaptureZonePreApply(em, zoneTempQuery, m_OpenStroke);
            }

            if (hasBrushTemp)
            {
                CaptureTerrainBrushPreApply(em, brushTempQuery, terrainSystem, m_OpenStroke);
            }

            if ((opts.TrackBulldoze || opts.TrackUpgrade || opts.TrackBuild || opts.TrackRelocate) && hasTemp)
            {
                CaptureTempOriginalsPreApply(em, tempQuery, deletionUndo, m_OpenStroke, in opts);
            }

            if ((opts.TrackAreaDistrict || opts.TrackSurfacesAndLots) && hasTemp &&
                (GlobalUndoPolicy.IsAreaToolId(toolId) || GlobalUndoPolicy.IsBulldozeToolId(toolId)))
            {
                CaptureAreaDistrictPreApply(em, tempQuery, m_OpenStroke, in opts);
            }

            if (opts.TrackRoutes && hasTemp &&
                (GlobalUndoPolicy.IsRouteToolId(toolId) || GlobalUndoPolicy.IsBulldozeToolId(toolId)))
            {
                CaptureRoutePreApply(em, tempQuery, m_OpenStroke);
            }
        }

        public void OnPostApply(EntityManager em, EntityQuery createdQuery)
        {
            if (m_OpenStroke == null || m_PreApplyFrame != UnityEngine.Time.frameCount ||
                m_PostApplyFrame == m_PreApplyFrame)
            {
                return;
            }

            if (HasActiveUndo)
            {
                return;
            }

            m_PostApplyFrame = m_PreApplyFrame;
            GlobalUndoTrackOptions opts = ReadTrackOptions();

            List<Entity> createdList = null;
            if (!createdQuery.IsEmptyIgnoreFilter)
            {
                using (NativeArray<Entity> created = createdQuery.ToEntityArray(Allocator.Temp))
                {
                    if (created.Length > 0)
                    {
                        createdList = new List<Entity>(created.Length);
                        for (int i = 0; i < created.Length; i++)
                        {
                            createdList.Add(created[i]);
                        }
                    }
                }
            }

            ConfirmZoneChanges(em, m_OpenStroke);

            // 1. Reconcile road-build entity replacements (Node Replace, Edge Replace, Combine, SplitEdge)
            ReconcileRoadBuildPostApply(
                em,
                m_OpenStroke,
                createdList,
                out HashSet<Entity> reconciledSkipCreated,
                out HashSet<Entity> reconciledOriginals,
                out Dictionary<Entity, Entity> replacedNodeMap);

            // 2. Resolve pending deleted/modified originals: unreconciled deleted -> DeletedSnapshot, alive & mutated -> InPlaceNetPatch
            ResolvePendingModifiedOriginals(em, m_OpenStroke, opts, reconciledOriginals, replacedNodeMap);

            // 2B. Confirm relocated objects/buildings, district/area edits, and transport route edits
            ConfirmRelocatePostApply(em, m_OpenStroke, in opts);
            ConfirmAreaDistrictPostApply(em, createdList, m_OpenStroke, in opts);
            ConfirmRoutePostApply(em, createdList, m_OpenStroke, in opts);

            // 3. Capture newly created entities from this frame (excluding reconciled surviving adjacent roads)
            if ((opts.TrackBuild || opts.TrackUpgrade) && createdList != null && createdList.Count > 0)
            {
                CaptureCreatedEntitiesPostApply(em, createdList, m_OpenStroke, reconciledSkipCreated);
            }

            // 3B. Capture live entity positions for world bounds preview & camera jump before entities can change
            CollectLiveEntityPositionsForBounds(em, m_OpenStroke, createdList);

            // 4. Clear per-frame lineage maps so subsequent frames in a coalesced stroke start clean
            m_OpenStroke.PendingTempLineage?.Clear();
            m_OpenStroke.PendingNewTempNodes?.Clear();
            m_OpenStroke.PendingOriginalNetMeta?.Clear();
        }

        private bool IsOpenStrokeTrackableNow()
        {
            if (m_OpenStroke == null || !m_OpenStroke.HasAnyPayload)
            {
                return false;
            }
            GlobalUndoTrackOptions opts = ReadTrackOptions();
            GlobalUndoActionKind kind = ClassifyTransactionKind(m_OpenStroke);
            return kind != GlobalUndoActionKind.None && GlobalUndoPolicy.IsKindTracked(in opts, kind);
        }

        public bool CanUndo(UndoAssetMask currentBulkMask)
        {
            if (IsPaused)
            {
                return !m_ActiveIsRedo;
            }
            if (m_ActiveTx != null)
            {
                return false;
            }

            GlobalUndoTransaction top = IsOpenStrokeTrackableNow()
                ? m_OpenStroke
                : m_History.Peek();
            if (top == null)
            {
                return false;
            }

            if (top.IsBulkDelete && top.DeletedSnapshot != null)
            {
                return top.DeletedSnapshot.Counts.GetFilteredSum(currentBulkMask) > 0;
            }

            return top.HasAnyPayload;
        }

        public bool CanRedo(UndoAssetMask currentBulkMask)
        {
            if (Mod.Settings != null && !Mod.Settings.EnableRedo)
            {
                return false;
            }
            if (IsPaused)
            {
                return m_ActiveIsRedo;
            }
            if (m_ActiveTx != null)
            {
                return false;
            }

            GlobalUndoTransaction top = m_RedoStack.Peek();
            if (top == null)
            {
                return false;
            }

            if (top.IsBulkDelete && top.DeletedSnapshot != null)
            {
                return top.DeletedSnapshot.Counts.GetFilteredSum(currentBulkMask) > 0;
            }

            return top.HasAnyPayload;
        }

        public GlobalUndoUiState GetGlobalUiState(ToolSystem toolSystem, UndoAssetMask currentBulkMask = UndoAssetMask.All)
        {
            GlobalUndoTrackOptions opts = ReadTrackOptions();
            bool redoEnabled = Mod.Settings == null || Mod.Settings.EnableRedo;
            ToolBaseSystem activeTool = toolSystem?.activeTool;
            string activeToolId = activeTool?.toolID ?? string.Empty;
            string activeToolType = activeTool != null ? (activeTool.GetType().FullName ?? activeTool.GetType().Name) : string.Empty;
            bool yielding = GlobalUndoPolicy.ShouldYieldCtrlZ(activeToolId, activeToolType);

            if (m_CachedHistoryJsonRevision != m_HistoryRevision)
            {
                int n = m_History.Count;
                var summaries = new List<GlobalUndoStepSummary>(n);
                for (int i = 0; i < n; i++)
                {
                    GlobalUndoTransaction tx = m_History.GetNewestAt(i);
                    if (tx != null)
                    {
                        summaries.Add(tx.ToSummary());
                    }
                }
                m_CachedHistoryJson = GlobalUndoPolicy.SerializeHistoryJson(summaries, maxItems: GlobalUndoPolicy.MaxHistoryDepth);
                m_CachedHistoryJsonRevision = m_HistoryRevision;
            }

            GlobalUndoTransaction top = m_History.Peek();
            GlobalUndoTransaction redoTop = m_RedoStack.Peek();
            return new GlobalUndoUiState
            {
                GlobalUndoEnabled = opts.Enabled,
                RedoEnabled = redoEnabled,
                CoalesceBrushStrokes = opts.CoalesceBrushStrokes,
                CanRedo = CanRedo(currentBulkMask),
                ActiveIsRedo = m_ActiveTx != null && m_ActiveIsRedo,
                TrackBuild = opts.TrackBuild,
                TrackBulldoze = opts.TrackBulldoze,
                TrackUpgrade = opts.TrackUpgrade,
                TrackZone = opts.TrackZone,
                TrackTerrain = opts.TrackTerrain,
                TrackRelocate = opts.TrackRelocate,
                TrackAreaDistrict = opts.TrackAreaDistrict,
                TrackSurfacesAndLots = opts.TrackSurfacesAndLots,
                TrackRoutes = opts.TrackRoutes,
                TrackRouteStyle = opts.TrackRouteStyle,
                TrackPoliciesAndNames = opts.TrackPoliciesAndNames,
                SpatialBuildingBatchingEnabled = Mod.Settings != null && Mod.Settings.EnableSpatialBuildingBatching,
                UndoToastEnabled = Mod.Settings == null || Mod.Settings.EnableUndoToast,
                PreviewOverlayEnabled = Mod.Settings != null && Mod.Settings.EnableHistoryPreviewOverlay,
                ExternalToolYielding = yielding,
                ExternalToolName = yielding ? (string.IsNullOrEmpty(activeToolId) ? activeToolType : activeToolId) : string.Empty,
                ActiveStepKind = m_ActiveTx != null ? GlobalUndoPolicy.FormatActionKindCode(m_ActiveTx.Kind) : "none",
                TopStepKind = top != null ? GlobalUndoPolicy.FormatActionKindCode(top.Kind) : "none",
                TopStepCount = top != null ? top.TotalItemCount : 0,
                HistoryDepth = m_History.Count,
                RedoHistoryDepth = m_RedoStack.Count,
                RedoTopStepKind = redoTop != null ? GlobalUndoPolicy.FormatActionKindCode(redoTop.Kind) : "none",
                RedoTopStepCount = redoTop != null ? redoTop.TotalItemCount : 0,
                TerrainMemoryKB = (int)((m_History.TotalTerrainBytes + m_RedoStack.TotalTerrainBytes) / 1024L),
                HistoryRevision = m_HistoryRevision,
                HistoryJson = m_CachedHistoryJson,
                ToastSeq = m_ToastSeq,
                ToastIsRedo = m_ToastIsRedo,
                ToastKind = m_ToastKind ?? "none",
                ToastLabel = m_ToastLabel ?? string.Empty,
                ToastSkipReason = m_ToastSkipReason ?? string.Empty,
            };
        }
    }

}
