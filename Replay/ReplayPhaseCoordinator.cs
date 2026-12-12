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
        private GlobalUndoTransaction m_ActiveTx;
        private GlobalUndoTransaction m_PendingInverseTx;
        private bool m_ActiveIsRedo;
        private List<GlobalUndoExecutionPhase> m_ActivePhases;
        private int m_ActivePhaseIndex;
        private UndoAssetMask m_ActiveMask = UndoAssetMask.All;
        private bool m_ActivePaused;
        private bool m_PausedSincePhase0;
        private bool m_ActiveUsingDeletionUndo;
        private int m_ActiveTotalWork;
        private int m_ActiveCompletedWork;
        private int m_ActiveSkippedWork;
        private int m_ActiveSkippedMissingStop;
        private int m_ActiveSkippedMovedTarget;
        private int m_ActiveSkippedRoadConflict;
        private int m_ActiveSkippedOccupiedLot;
        private int m_ActiveWaitFrames;
        private int m_LastBarrierWaitFrame = -1;
        private int m_BarrierWaitFrames;
        private readonly List<Entity> m_AwaitingDeletion = new List<Entity>();
        private const int BarrierTimeoutFrames = 120;
        private int m_ActiveDeletedSubTotal;
        private int m_ActiveRouteIndex;
        private int m_ActiveRouteNextFrame;
        private bool m_TempApplyRequestedThisStep;
        private readonly List<float3> m_PendingInPlaceRefreshNetPositions = new List<float3>();

        internal bool ConsumeTempApplyRequested()
        {
            if (!m_TempApplyRequestedThisStep) return false;
            m_TempApplyRequestedThisStep = false;
            return true;
        }

        // Notices mirroring SelectiveUndoUiSnapshot semantics so both HUDs stay in sync
        private string m_Notice = string.Empty;
        private int m_CaptureFailedCount;
        private string m_FinishedNotice = string.Empty;
        private int m_FinishedRestoredCount;
        private int m_FinishedSkippedCount;
        private int m_FinishedTotalCount;
        private int m_FinishedNotCapturedCount;
        private int m_ToastSeq;
        private bool m_ToastIsRedo;
        private string m_ToastKind = "none";
        private string m_ToastLabel = string.Empty;
        private string m_ToastSkipReason = string.Empty;

        public bool IsReplaying => m_ActiveTx != null && !m_ActivePaused;
        public bool HasActiveUndo => m_ActiveTx != null;
        public bool IsPaused => m_ActiveTx != null && m_ActivePaused;
        public bool ActiveIsRedo => m_ActiveTx != null && m_ActiveIsRedo;
        public int HistoryDepth => m_History.Count;
        public int RedoHistoryDepth => m_RedoStack.Count;
        public int HistoryRevision => m_HistoryRevision;

        public bool TryConsumeInPlaceNetRefresh(List<float3> dstNetPositions)
        {
            if (m_PendingInPlaceRefreshNetPositions.Count == 0)
            {
                return false;
            }
            if (dstNetPositions != null)
            {
                dstNetPositions.AddRange(m_PendingInPlaceRefreshNetPositions);
            }
            m_PendingInPlaceRefreshNetPositions.Clear();
            return true;
        }

        public void ClearFinishedNotice()
        {
            m_FinishedNotice = string.Empty;
            m_FinishedRestoredCount = 0;
            m_FinishedSkippedCount = 0;
            m_FinishedTotalCount = 0;
            m_FinishedNotCapturedCount = 0;
            m_ToastSkipReason = string.Empty;
        }

        internal bool HasSubmissionNotice => m_FinishedNotice == "UndoSubmitted" ||
            m_FinishedNotice == "UndoSubmittedPartial" || m_FinishedNotice == "RedoSubmitted" ||
            m_FinishedNotice == "RedoSubmittedPartial";

        public void ClearNonAlertFinishedNotice()
        {
            if (HasSubmissionNotice)
            {
                ClearFinishedNotice();
            }
        }

        public bool DismissFinishedNotice(SnapshotReplay deletionUndo)
        {
            bool changed = !string.IsNullOrEmpty(m_FinishedNotice) || m_CaptureFailedCount > 0;
            if (HasSubmissionNotice) m_EntityRemaps.BeginVerification(null);
            ClearFinishedNotice();
            m_CaptureFailedCount = 0;
            if (string.Equals(m_Notice, "UndoNothingCaptured", StringComparison.Ordinal))
            {
                RefreshIdleNotice();
            }
            if (deletionUndo != null && deletionUndo.DismissFinishedNotice())
            {
                changed = true;
            }
            return changed;
        }

        public bool StartOrResumeUndo(UndoAssetMask bulkMask, SnapshotReplay deletionUndo)
        {
            if (!Compatibility.CanReplay) return false;

            if (m_ActiveTx != null)
            {
                if (!m_ActivePaused || m_ActiveIsRedo)
                {
                    return false;
                }

                m_ActivePaused = false;
                m_BarrierWaitFrames = 0;
                ClearFinishedNotice();
                m_CaptureFailedCount = 0;
                if (m_ActiveUsingDeletionUndo && deletionUndo != null)
                {
                    deletionUndo.StartUndo(m_ActiveMask);
                }
                m_Notice = m_ActiveTx.DeletedSnapshot != null && m_ActiveTx.DeletedSnapshot.Truncated
                    ? "UndoPartial"
                    : (m_ActiveTx.DeletedSnapshot != null ? "UndoGeometryOnly" : string.Empty);
                return true;
            }

            FlushOpenStroke();
            return BeginReplayFromStack(m_History, isRedo: false, bulkMask);
        }

        public bool StartOrResumeRedo(UndoAssetMask bulkMask, SnapshotReplay deletionUndo)
        {
            if (!Compatibility.CanReplay) return false;
            if (Mod.Settings != null && !Mod.Settings.EnableRedo) return false;

            if (m_ActiveTx != null)
            {
                if (!m_ActivePaused || !m_ActiveIsRedo)
                {
                    return false;
                }

                m_ActivePaused = false;
                m_BarrierWaitFrames = 0;
                ClearFinishedNotice();
                m_CaptureFailedCount = 0;
                if (m_ActiveUsingDeletionUndo && deletionUndo != null)
                {
                    deletionUndo.StartUndo(m_ActiveMask);
                }
                m_Notice = m_ActiveTx.DeletedSnapshot != null && m_ActiveTx.DeletedSnapshot.Truncated
                    ? "UndoPartial"
                    : (m_ActiveTx.DeletedSnapshot != null ? "UndoGeometryOnly" : string.Empty);
                return true;
            }

            FlushOpenStroke();
            return BeginReplayFromStack(m_RedoStack, isRedo: true, bulkMask);
        }

        private bool BeginReplayFromStack(
            GlobalUndoHistoryStack<GlobalUndoTransaction> sourceStack,
            bool isRedo,
            UndoAssetMask bulkMask)
        {
            GlobalUndoTransaction top = sourceStack.Peek();
            if (top == null)
            {
                return false;
            }

            UndoAssetMask effectiveMask = (top.IsBulkDelete && top.DeletedSnapshot != null) ? bulkMask : UndoAssetMask.All;
            int delWork = top.DeletedSnapshot != null ? top.DeletedSnapshot.Counts.GetFilteredSum(effectiveMask) : 0;
            if (top.IsBulkDelete && top.DeletedSnapshot != null && delWork <= 0)
            {
                return false;
            }

            int createdWork = top.CreatedEntities.Count;
            int inPlaceWork = top.InPlaceNetPatches.Count;
            int relocateWork = top.RelocatePatches.Count;
            int areaDistrictWork = top.AreaDistrictChanges.Count;
            int routeWork = top.RouteChanges.Count;
            int metadataWork = top.MetadataChanges.Count;
            int zoneWork = top.ZoneChanges.Count;
            int terrainWork = top.TerrainTileCount;
            int totalWork = createdWork + delWork + inPlaceWork + relocateWork + areaDistrictWork + routeWork + metadataWork + zoneWork + terrainWork;
            if (totalWork <= 0)
            {
                return false;
            }

            sourceStack.Pop();
            MarkHistoryChanged();
            ClearFinishedNotice();
            m_CaptureFailedCount = 0;

            m_EntityRemaps.BeginVerification(top.DeletedSnapshot?.OperationId ?? $"step-{top.StepId}");
            m_ActiveTx = top;
            m_ActiveIsRedo = isRedo;
            bool recordInverse = isRedo || (Mod.Settings == null || Mod.Settings.EnableRedo);
            m_PendingInverseTx = recordInverse
                ? new GlobalUndoTransaction
                {
                    StepId = m_NextStepId++,
                    Kind = top.Kind,
                    SourceToolId = top.SourceToolId,
                    CreatedUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    HasRoadBuildReconciliation = top.HasRoadBuildReconciliation,
                    HasSemanticUpgradeOrReplace = top.HasSemanticUpgradeOrReplace,
                    PrimaryLabel = top.PrimaryLabel ?? string.Empty,
                    Bounds = top.Bounds,
                }
                : null;
            m_ActiveMask = effectiveMask;
            m_ActivePaused = false;
            m_PausedSincePhase0 = false;
            m_ActiveUsingDeletionUndo = false;
            m_ActiveTotalWork = totalWork;
            m_ActiveCompletedWork = 0;
            m_ActiveSkippedWork = 0;
            m_ActiveSkippedMissingStop = 0;
            m_ActiveSkippedMovedTarget = 0;
            m_ActiveSkippedRoadConflict = 0;
            m_ActiveSkippedOccupiedLot = 0;
            m_ActiveWaitFrames = 0;
            m_ActiveDeletedSubTotal = delWork;
            m_ActiveRouteIndex = 0;
            m_ActiveRouteNextFrame = 0;
            m_TempApplyRequestedThisStep = false;
            m_PendingInPlaceRefreshNetPositions.Clear();
            m_PendingInPlaceRefreshBuildings.Clear();

            m_ActivePhases = GlobalUndoPolicy.PlanExecutionPhases(
                hasCreated: createdWork > 0,
                hasDeleted: delWork > 0,
                hasInPlaceNets: inPlaceWork > 0,
                hasInPlaceObjectsOrAreas: (relocateWork + areaDistrictWork) > 0,
                hasZone: zoneWork > 0,
                hasTerrain: terrainWork > 0,
                hasRoutes: routeWork > 0,
                hasMetadata: metadataWork > 0);
            m_ActivePhaseIndex = 0;

            m_Notice = (top.DeletedSnapshot != null && top.DeletedSnapshot.Truncated) ||
                       (top.TerrainPatch != null && top.TerrainPatch.Truncated)
                ? "UndoPartial"
                : (delWork > 0 ? "UndoGeometryOnly" : string.Empty);
            return true;
        }

        public bool PauseActiveUndo(SnapshotReplay deletionUndo)
        {
            if (m_ActiveTx == null || m_ActivePaused)
            {
                return false;
            }

            m_ActivePaused = true;
            m_PausedSincePhase0 = true;
            m_Notice = "UndoPaused";
            if (m_ActiveUsingDeletionUndo && deletionUndo != null)
            {
                deletionUndo.CancelActiveUndo();
            }
            return true;
        }

        public bool StopActiveUndo(SnapshotReplay deletionUndo)
        {
            if (m_ActiveTx == null)
            {
                return false;
            }

            int done = m_ActiveCompletedWork;
            int skipped = m_ActiveSkippedWork;
            if (m_ActiveUsingDeletionUndo && deletionUndo != null)
            {
                SelectiveUndoUiSnapshot delUi = deletionUndo.GetUiSnapshot(m_ActiveMask);
                done += delUi.RestoredCount;
                skipped += delUi.SkippedCount;
                deletionUndo.StopActiveUndo();
            }

            m_FinishedRestoredCount = done;
            m_FinishedSkippedCount = skipped;
            m_FinishedTotalCount = m_ActiveTotalWork;
            m_FinishedNotCapturedCount = m_ActiveTx.DeletedSnapshot != null
                ? m_ActiveTx.DeletedSnapshot.NotCaptured.GetFilteredSum(m_ActiveMask)
                : 0;
            m_FinishedNotice = m_ActiveIsRedo ? "RedoStopped" : "UndoStopped";

            // No phase has run yet. Return the complete transaction, including its original step id.
            if (m_ActivePhaseIndex == 0 && !m_ActiveUsingDeletionUndo && m_ActiveRouteIndex == 0 &&
                m_ActiveCompletedWork == 0 && m_ActiveSkippedWork == 0)
            {
                if (m_ActiveIsRedo) m_RedoStack.Push(m_ActiveTx);
                else m_History.Push(m_ActiveTx);
                MarkHistoryChanged();
            }
            else if (!m_ActiveIsRedo)
            {
                RetainUnselectedCategories();
            }
            ClearActiveReplayState(deletionUndo, clearHistory: false, clearPendingRefresh: false);
            RefreshIdleNotice();
            return true;
        }

        private void ClearActiveReplayState(SnapshotReplay deletionUndo, bool clearHistory, bool clearPendingRefresh = true)
        {
            m_ActiveTx = null;
            m_PendingInverseTx = null;
            m_ActiveIsRedo = false;
            m_ActivePhases = null;
            m_ActivePhaseIndex = 0;
            m_ActiveMask = UndoAssetMask.All;
            m_ActivePaused = false;
            m_PausedSincePhase0 = false;
            m_ActiveUsingDeletionUndo = false;
            m_ActiveTotalWork = 0;
            m_ActiveCompletedWork = 0;
            m_ActiveSkippedWork = 0;
            m_ActiveSkippedMissingStop = 0;
            m_ActiveSkippedMovedTarget = 0;
            m_ActiveSkippedRoadConflict = 0;
            m_ActiveSkippedOccupiedLot = 0;
            m_ActiveWaitFrames = 0;
            m_LastBarrierWaitFrame = -1;
            m_BarrierWaitFrames = 0;
            m_AwaitingDeletion.Clear();
            m_ActiveDeletedSubTotal = 0;
            m_ActiveRouteIndex = 0;
            m_ActiveRouteNextFrame = 0;
            m_TempApplyRequestedThisStep = false;
            if (clearPendingRefresh)
            {
                m_PendingInPlaceRefreshNetPositions.Clear();
                m_PendingInPlaceRefreshBuildings.Clear();
            }
            if (clearHistory && deletionUndo != null)
            {
                deletionUndo.ClearHistory();
            }
        }

        public bool TickReplay(
            EntityManager em,
            ToolOutputBarrier barrier,
            TerrainSystem terrainSystem,
            WaterSystem waterSystem,
            Game.Objects.SearchSystem objSearch,
            Game.Net.SearchSystem netSearch,
            SnapshotReplay deletionUndo,
            out bool completed,
            bool isLeftHandTraffic = false,
            Game.UI.NameSystem nameSystem = null)
        {
            completed = false;
            if (m_ActiveTx == null || m_ActivePaused)
            {
                return false;
            }

            if (!Compatibility.CanReplay)
            {
                if (m_ActivePhaseIndex == 0 && !m_ActiveUsingDeletionUndo)
                {
                    if (m_ActiveIsRedo) m_RedoStack.Push(m_ActiveTx);
                    else m_History.Push(m_ActiveTx);
                    MarkHistoryChanged();
                    ClearActiveReplayState(deletionUndo, clearHistory: false);
                    RefreshIdleNotice();
                    m_FinishedNotice = "UndoUnavailable";
                    completed = true;
                    return true;
                }
                PauseActiveUndo(deletionUndo);
                m_Notice = "UndoUnavailable";
                return true;
            }

            if (m_ActivePhases == null || m_ActivePhaseIndex >= m_ActivePhases.Count)
            {
                bool ownerTimeout = m_ActiveTx.DeletedSnapshot != null && m_ActiveTx.DeletedSnapshot.HasOwnerTimeout;
                CompleteActiveReplay(deletionUndo, ownerTimeout);
                completed = true;
                return true;
            }

            GlobalUndoExecutionPhase phase = m_ActivePhases[m_ActivePhaseIndex];
            if ((m_ActivePhaseIndex == 0 || phase == GlobalUndoExecutionPhase.RestoringInPlaceNets) &&
                !ValidateInPlacePatches(em, m_ActiveTx, beforeFirstWrite: m_ActivePhaseIndex == 0, pausedSincePhase0: m_PausedSincePhase0, out string conflictReason))
            {
                m_ActiveSkippedWork = m_ActiveTotalWork - m_ActiveCompletedWork;
                m_ActiveSkippedRoadConflict += Math.Max(1, m_ActiveTx.InPlaceNetPatches.Count);
                StatusLogger.Write($"[State: undo-road-conflict, Step: {m_ActiveTx.StepId}, Phase: {phase}, Reason: {conflictReason}]");
                FailActiveReplay(deletionUndo, "UndoRoadConflict");
                completed = true;
                return true;
            }

            switch (phase)
            {
                case GlobalUndoExecutionPhase.DeletingCreated:
                {
                    ExecuteDeleteCreatedPhase(em, barrier.CreateCommandBuffer(), m_ActiveTx, m_PendingInverseTx, deletionUndo, m_EntityRemaps, m_AwaitingDeletion, m_PendingInPlaceRefreshNetPositions, out int submitted, out int skipped);
                    m_ActiveCompletedWork += submitted;
                    m_ActiveSkippedWork += skipped;
                    m_ActivePhaseIndex++;
                    if (m_ActivePhaseIndex < m_ActivePhases.Count &&
                        m_ActivePhases[m_ActivePhaseIndex] == GlobalUndoExecutionPhase.WaitingPostDelete)
                    {
                        m_ActiveWaitFrames = 2;
                    }
                    break;
                }

                case GlobalUndoExecutionPhase.WaitingPostDelete:
                {
                    int frame = UnityEngine.Time.frameCount;
                    if (m_LastBarrierWaitFrame == frame) return true;
                    m_LastBarrierWaitFrame = frame;
                    if (m_ActiveWaitFrames > 0)
                    {
                        m_ActiveWaitFrames--;
                        return true;
                    }
                    m_AwaitingDeletion.RemoveAll(entity => !em.Exists(entity) || em.HasComponent<Deleted>(entity));
                    if (m_AwaitingDeletion.Count > 0)
                    {
                        if (++m_BarrierWaitFrames >= BarrierTimeoutFrames)
                        {
                            PauseActiveUndo(deletionUndo);
                            m_Notice = "UndoBarrierTimeout";
                            StatusLogger.Write($"[State: undo-barrier-timeout, Step: {m_ActiveTx.StepId}, Pending: {m_AwaitingDeletion.Count}]");
                        }
                        return true;
                    }
                    m_ActivePhaseIndex++;
                    break;
                }

                case GlobalUndoExecutionPhase.RestoringDeleted:
                {
                    if (!m_ActiveUsingDeletionUndo)
                    {
                        deletionUndo.Remaps = m_EntityRemaps;
                        if (m_ActiveTx.DeletedSnapshot != null &&
                            deletionUndo.StartDetachedUndo(m_ActiveTx.DeletedSnapshot, m_ActiveMask))
                        {
                            m_ActiveUsingDeletionUndo = true;
                        }
                        else
                        {
                            m_ActiveSkippedWork += m_ActiveDeletedSubTotal;
                            m_ActivePhaseIndex++;
                            break;
                        }
                    }

                    deletionUndo.Step(em, barrier.CreateCommandBuffer(), terrainSystem, waterSystem, isLeftHandTraffic, out bool delCompleted);
                    if (!delCompleted)
                    {
                        return true;
                    }

                    SelectiveUndoUiSnapshot delUi = deletionUndo.GetUiSnapshot(m_ActiveMask);
                    m_ActiveCompletedWork += delUi.FinishedRestoredCount;
                    m_ActiveSkippedWork += delUi.FinishedSkippedCount;
                    if (m_ActiveTx.DeletedSnapshot != null)
                    {
                        m_ActiveSkippedOccupiedLot += m_ActiveTx.DeletedSnapshot.OccupiedSkippedCount;
                    }
                    m_ActiveUsingDeletionUndo = false;
                    m_ActivePhaseIndex++;

                    if (m_PendingInverseTx != null)
                    {
                        deletionUndo.TryConsumeRestoredRootRecords(m_PendingInverseTx.CreatedEntities);
                    }

                    if (delUi.FinishedNotice == "UndoUnavailable" || delUi.FinishedNotice == "UndoError")
                    {
                        FailActiveReplay(deletionUndo, delUi.FinishedNotice);
                        completed = true;
                        return true;
                    }
                    break;
                }

                case GlobalUndoExecutionPhase.RestoringInPlaceNets:
                {
                    ExecuteInPlaceNetsPhase(
                        em,
                        barrier.CreateCommandBuffer(),
                        m_ActiveTx,
                        m_PendingInverseTx,
                        m_PendingInPlaceRefreshNetPositions,
                        out int restored,
                        out int skipped);
                    m_ActiveCompletedWork += restored;
                    m_ActiveSkippedWork += skipped;
                    m_ActiveSkippedRoadConflict += skipped;
                    m_ActivePhaseIndex++;
                    if (m_ActivePhaseIndex < m_ActivePhases.Count &&
                        m_ActivePhases[m_ActivePhaseIndex] == GlobalUndoExecutionPhase.WaitingPostInPlaceNets)
                    {
                        m_ActiveWaitFrames = 2;
                    }
                    break;
                }

                case GlobalUndoExecutionPhase.WaitingPostInPlaceNets:
                {
                    if (m_ActiveWaitFrames > 0)
                    {
                        m_ActiveWaitFrames--;
                        return true;
                    }
                    m_ActivePhaseIndex++;
                    break;
                }

                case GlobalUndoExecutionPhase.RestoringInPlaceObjectsAndAreas:
                {
                    EntityCommandBuffer ecb = barrier.CreateCommandBuffer();
                    if (m_ActiveTx.RelocatePatches.Count > 0)
                    {
                        ExecuteInPlaceObjectsPhase(em, ecb, m_ActiveTx, m_PendingInverseTx, m_EntityRemaps,
                            m_PendingInPlaceRefreshBuildings, out int rRestored, out int rSkipped);
                        m_ActiveCompletedWork += rRestored;
                        m_ActiveSkippedWork += rSkipped;
                        m_ActiveSkippedMovedTarget += rSkipped;
                    }
                    if (m_ActiveTx.AreaDistrictChanges.Count > 0)
                    {
                        ExecuteAreaDistrictPhase(em, ecb, m_ActiveTx, m_PendingInverseTx, m_EntityRemaps,
                            out int aRestored, out int aSkipped);
                        m_ActiveCompletedWork += aRestored;
                        m_ActiveSkippedWork += aSkipped;
                        m_ActiveSkippedMovedTarget += aSkipped;
                    }
                    m_ActivePhaseIndex++;
                    break;
                }

                case GlobalUndoExecutionPhase.RestoringRoutes:
                {
                    int frame = UnityEngine.Time.frameCount;
                    if (frame < m_ActiveRouteNextFrame)
                    {
                        return true;
                    }

                    EntityCommandBuffer ecb = barrier.CreateCommandBuffer();
                    bool emittedAnyTemp = false;
                    while (m_ActiveRouteIndex < m_ActiveTx.RouteChanges.Count)
                    {
                        RouteChangeRecord rec = m_ActiveTx.RouteChanges[m_ActiveRouteIndex++];
                        ExecuteSingleRouteChange(
                            em, ecb, in rec, m_PendingInverseTx, m_EntityRemaps,
                            out bool emittedTemp, out bool restored, out bool skipped, out bool skippedMissingStop);
                        if (restored) m_ActiveCompletedWork++;
                        if (skipped)
                        {
                            m_ActiveSkippedWork++;
                            if (skippedMissingStop) m_ActiveSkippedMissingStop++;
                            else m_ActiveSkippedMovedTarget++;
                        }
                        if (emittedTemp)
                        {
                            // Strictly 1 route per 2-frame Temp -> ApplyTool cycle.
                            emittedAnyTemp = true;
                            m_TempApplyRequestedThisStep = true;
                            m_ActiveRouteNextFrame = frame + 2;
                            break;
                        }
                    }

                    if (emittedAnyTemp)
                    {
                        return true;
                    }

                    m_ActivePhaseIndex++;
                    break;
                }

                case GlobalUndoExecutionPhase.RestoringZoneAndTerrain:
                {
                    EntityCommandBuffer ecb = barrier.CreateCommandBuffer();
                    if (m_ActiveTx.ZoneChanges.Count > 0)
                    {
                        ExecuteZoneRestorePhase(em, ecb, m_ActiveTx, m_PendingInverseTx, out int zRestored, out int zSkipped);
                        m_ActiveCompletedWork += zRestored;
                        m_ActiveSkippedWork += zSkipped;
                    }
                    if (m_ActiveTx.TerrainPatch != null && m_ActiveTx.TerrainPatch.TileCount > 0)
                    {
                        ExecuteTerrainRestorePhase(em, ecb, terrainSystem, waterSystem, objSearch, netSearch, m_ActiveTx.TerrainPatch,
                            captureInverse: m_PendingInverseTx != null, out TerrainPatchData inverseTerrain, out int tRestored, out int tSkipped);
                        if (m_PendingInverseTx != null && inverseTerrain != null && inverseTerrain.TileCount > 0)
                        {
                            m_PendingInverseTx.TerrainPatch = inverseTerrain;
                        }
                        m_ActiveCompletedWork += tRestored;
                        m_ActiveSkippedWork += tSkipped;
                    }
                    m_ActivePhaseIndex++;
                    break;
                }

                case GlobalUndoExecutionPhase.RestoringMetadata:
                {
                    EntityCommandBuffer ecb = barrier.CreateCommandBuffer();
                    if (m_ActiveTx.MetadataChanges.Count > 0)
                    {
                        ExecuteMetadataPhase(em, ecb, nameSystem, m_ActiveTx, m_PendingInverseTx, m_EntityRemaps,
                            out int mRestored, out int mSkipped);
                        m_ActiveCompletedWork += mRestored;
                        m_ActiveSkippedWork += mSkipped;
                        m_ActiveSkippedMovedTarget += mSkipped;
                    }
                    m_ActivePhaseIndex++;
                    break;
                }
            }

            if (m_ActivePhaseIndex >= m_ActivePhases.Count)
            {
                bool ownerTimeout = m_ActiveTx.DeletedSnapshot != null && m_ActiveTx.DeletedSnapshot.HasOwnerTimeout;
                CompleteActiveReplay(deletionUndo, ownerTimeout);
                completed = true;
            }
            return true;
        }

        private void CompleteActiveReplay(SnapshotReplay deletionUndo, bool hasOwnerTimeout)
        {
            GlobalUndoTransaction tx = m_ActiveTx;
            GlobalUndoTransaction inverseTx = m_PendingInverseTx;
            bool wasRedo = m_ActiveIsRedo;
            int notCaptured = tx != null && tx.DeletedSnapshot != null
                ? tx.DeletedSnapshot.NotCaptured.GetFilteredSum(m_ActiveMask)
                : 0;
            bool truncated = (tx?.DeletedSnapshot?.Truncated ?? false) || (tx?.TerrainPatch?.Truncated ?? false);

            m_FinishedRestoredCount = m_ActiveCompletedWork;
            m_FinishedSkippedCount = m_ActiveSkippedWork;
            m_FinishedTotalCount = m_ActiveTotalWork;
            m_FinishedNotCapturedCount = notCaptured;
            RecordCompletionToast(tx, wasRedo);
            if (wasRedo)
            {
                m_FinishedNotice = (m_ActiveSkippedWork > 0 || truncated || notCaptured > 0)
                    ? "RedoSubmittedPartial"
                    : "RedoSubmitted";
            }
            else
            {
                m_FinishedNotice = hasOwnerTimeout
                    ? "UndoStalled"
                    : (m_ActiveSkippedWork > 0 || truncated || notCaptured > 0)
                        ? "UndoSubmittedPartial"
                        : "UndoSubmitted";
            }

            if (inverseTx != null && inverseTx.HasAnyPayload)
            {
                if (!inverseTx.Bounds.HasBounds)
                {
                    inverseTx.Bounds = ComputeTransactionBounds(inverseTx);
                }
                if (wasRedo)
                {
                    m_History.Push(inverseTx);
                    MarkHistoryChanged();
                }
                else if (Mod.Settings == null || Mod.Settings.EnableRedo)
                {
                    m_RedoStack.Push(inverseTx);
                    MarkHistoryChanged();
                }
            }

            if (!wasRedo)
            {
                RetainUnselectedCategories();
            }
            ClearActiveReplayState(deletionUndo, clearHistory: false, clearPendingRefresh: false);
            RefreshIdleNotice();
        }

        private void RecordCompletionToast(GlobalUndoTransaction tx, bool wasRedo)
        {
            m_ToastSeq++;
            m_ToastIsRedo = wasRedo;
            m_ToastKind = tx != null ? GlobalUndoPolicy.FormatActionKindCode(tx.Kind) : "none";
            m_ToastLabel = tx?.PrimaryLabel ?? string.Empty;
            m_ToastSkipReason = FormatSkipReasonSummary(
                m_ActiveSkippedMissingStop,
                m_ActiveSkippedMovedTarget,
                m_ActiveSkippedRoadConflict,
                m_ActiveSkippedOccupiedLot);
        }

        internal static string FormatSkipReasonSummary(
            int missingStop,
            int movedTarget,
            int roadConflict,
            int occupiedLot)
        {
            if (missingStop <= 0 && movedTarget <= 0 && roadConflict <= 0 && occupiedLot <= 0)
            {
                return string.Empty;
            }

            var parts = new List<string>(4);
            if (missingStop > 0) parts.Add("missing_stop:" + missingStop);
            if (roadConflict > 0) parts.Add("road_conflict:" + roadConflict);
            if (movedTarget > 0) parts.Add("moved_target:" + movedTarget);
            if (occupiedLot > 0) parts.Add("occupied_lot:" + occupiedLot);
            return string.Join(";", parts);
        }

        internal void AbortTempApply(SnapshotReplay deletionUndo, int frame)
        {
            if (m_ActiveTx == null) return;
            // Nothing in this isolated Temp wave was applied. Don't look for its entities later.
            m_EntityRemaps.CancelFrame(frame);
            // Only a single, isolated request is safe to retry. Earlier batches may already be permanent.
            if (m_ActivePhaseIndex == 0 && m_ActiveTotalWork == 1)
            {
                if (m_ActiveUsingDeletionUndo) deletionUndo.ClearHistory();
                if (m_ActiveIsRedo) m_RedoStack.Push(m_ActiveTx);
                else m_History.Push(m_ActiveTx);
                MarkHistoryChanged();
                m_FinishedNotice = "UndoTempConflict";
                m_FinishedTotalCount = 1;
                RecordCompletionToast(m_ActiveTx, m_ActiveIsRedo);
                ClearActiveReplayState(deletionUndo, clearHistory: false);
                RefreshIdleNotice();
                return;
            }
            FailActiveReplay(deletionUndo, "UndoTempConflict");
        }

        private void FailActiveReplay(SnapshotReplay deletionUndo, string reason)
        {
            m_FinishedRestoredCount = m_ActiveCompletedWork;
            m_FinishedSkippedCount = m_ActiveSkippedWork;
            m_FinishedTotalCount = m_ActiveTotalWork;
            m_FinishedNotCapturedCount = m_ActiveTx?.DeletedSnapshot != null
                ? m_ActiveTx.DeletedSnapshot.NotCaptured.GetFilteredSum(m_ActiveMask)
                : 0;
            m_FinishedNotice = string.IsNullOrEmpty(reason) ? "UndoError" : reason;
            RecordCompletionToast(m_ActiveTx, m_ActiveIsRedo);

            if (m_ActiveUsingDeletionUndo && deletionUndo != null && deletionUndo.HasActiveUndo)
                deletionUndo.StopActiveUndo();
            if (!m_ActiveIsRedo)
            {
                RetainUnselectedCategories();
            }
            ClearActiveReplayState(deletionUndo, clearHistory: false, clearPendingRefresh: false);
            RefreshIdleNotice();
        }

        private void RetainUnselectedCategories()
        {
            if (m_ActiveTx?.IsBulkDelete != true || m_ActiveMask == UndoAssetMask.All) return;

            var remainder = SnapshotReplay.KeepDetachedCategories(
                m_ActiveTx.DeletedSnapshot, UndoAssetMask.All & ~m_ActiveMask);
            if (remainder == null) return;

            m_ActiveTx.DeletedSnapshot = remainder;
            m_History.Push(m_ActiveTx);
            MarkHistoryChanged();
        }

        public SelectiveUndoUiSnapshot GetSelectiveUiSnapshot(UndoAssetMask currentBulkMask, SnapshotReplay deletionUndo)
        {
            bool hasActive = m_ActiveTx != null;
            bool paused = hasActive && m_ActivePaused;
            bool inProgress = hasActive && !m_ActivePaused;

            int activeRestored = m_ActiveCompletedWork;
            int activeSkipped = m_ActiveSkippedWork;
            string notice = m_Notice ?? string.Empty;

            if (hasActive && m_ActiveUsingDeletionUndo && deletionUndo != null)
            {
                SelectiveUndoUiSnapshot delUi = deletionUndo.GetUiSnapshot(m_ActiveMask);
                activeRestored += delUi.RestoredCount;
                activeSkipped += delUi.SkippedCount;
                if (!string.IsNullOrEmpty(delUi.Notice))
                {
                    notice = delUi.Notice;
                }
            }

            GlobalUndoTransaction source = m_ActiveTx ?? m_History.Peek();
            UndoAssetMask effectiveMask = hasActive ? m_ActiveMask : currentBulkMask;
            UndoCategoryCounts counts = source?.DeletedSnapshot != null ? source.DeletedSnapshot.Counts : default;

            int nextCount;
            if (hasActive)
            {
                int rem = m_ActiveTotalWork - activeRestored - activeSkipped;
                nextCount = rem > 0 ? rem : 0;
            }
            else if (source == null)
            {
                nextCount = 0;
            }
            else if (source.IsBulkDelete)
            {
                nextCount = source.DeletedSnapshot != null ? source.DeletedSnapshot.Counts.GetFilteredSum(currentBulkMask) : 0;
            }
            else
            {
                nextCount = source.TotalItemCount;
            }

            bool canUndo = CanUndo(currentBulkMask);
            bool zeroMatch = !hasActive && source != null && source.IsBulkDelete && nextCount == 0;
            int notCaptured = source?.DeletedSnapshot != null
                ? source.DeletedSnapshot.NotCaptured.GetFilteredSum(source.IsBulkDelete ? effectiveMask : UndoAssetMask.All)
                : 0;

            return new SelectiveUndoUiSnapshot
            {
                HasActiveUndo = hasActive,
                IsInProgress = inProgress,
                IsPaused = paused,
                CanUndo = canUndo,
                HistoryDepth = m_History.Count,
                ZeroMatch = zeroMatch,
                EffectiveMask = effectiveMask,
                Counts = counts,
                NextCount = nextCount,
                NotCapturedCount = notCaptured,
                RestoredCount = hasActive ? activeRestored : 0,
                SkippedCount = hasActive ? activeSkipped : 0,
                ActiveTotalCount = hasActive ? m_ActiveTotalWork : 0,
                Notice = notice,
                CaptureFailedCount = m_CaptureFailedCount,
                FinishedNotice = m_FinishedNotice ?? string.Empty,
                FinishedRestoredCount = m_FinishedRestoredCount,
                FinishedSkippedCount = m_FinishedSkippedCount,
                FinishedTotalCount = m_FinishedTotalCount,
                FinishedNotCapturedCount = m_FinishedNotCapturedCount,
            };
        }
    }

}
