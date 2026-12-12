using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using NetSubLane = Game.Net.SubLane;
using ObjElevation = Game.Objects.Elevation;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal sealed partial class SnapshotReplay
    {
        internal EntityRemapTable Remaps { get; set; }

        private readonly SelectiveUndoTracker<UndoSnapshot> m_Tracker = new SelectiveUndoTracker<UndoSnapshot>(MaxUndoSnapshots);

        private int m_NextAllowedFrame;
        private int m_LastStepFrame = -1;
        private int m_LastObservedFrame = -1;
        private bool m_TempBuildingEmittedThisStep;
        private readonly List<UndoBuildingRefreshTarget> m_PendingRefreshBuildings = new List<UndoBuildingRefreshTarget>();
        private readonly List<UndoNetRefreshTarget> m_PendingRefreshNets = new List<UndoNetRefreshTarget>();

        /// <summary>
        /// When enabled by <see cref="UndoReplaySystem"/>, each <see cref="UndoOperationKind.BuildingUnit"/>
        /// is emitted as a standalone whole-building <c>Temp</c> batch (without <see cref="CreationFlags.Permanent"/>)
        /// so vanilla <c>PostTool -> Modification1..End -> ApplyTool</c> wires its SubNets, SubAreas,
        /// and street connections identically to native placement.
        /// </summary>
        internal bool UseTempModeForBuildingUnits { get; set; }

        /// <summary>
        /// Opt-in spatial batching (off by default via <see cref="Settings.EnableSpatialBuildingBatching"/>).
        /// When enabled on snapshots with >= 6 buildings, mutually distant (> 64m, distinct frontage)
        /// BuildingUnits share a single 2-frame <c>Temp -> ApplyTool</c> wave (up to 8 per wave).
        /// </summary>
        internal bool EnableSpatialBuildingBatching { get; set; }

        internal bool ConsumeTempBuildingEmitted()
        {
            if (!m_TempBuildingEmittedThisStep) return false;
            m_TempBuildingEmittedThisStep = false;
            return true;
        }

        // A Temp wave is provisional until the next frame's ownership check succeeds.
        // Keep only this wave so a conflict never replays earlier permanent batches.
        private readonly List<UndoBuildingRecord> m_PreviewBuildings = new List<UndoBuildingRecord>();
        private int m_PreviewRestored, m_PreviewSkipped, m_PreviewRoots;
        private bool m_RetryBuildings;
        internal int PreviewBuildingCount => m_PreviewBuildings.Count;

        internal void FinishBuildingPreview(bool applied)
        {
            var snap = m_Tracker.ActiveSnapshot;
            if (applied || snap == null)
            {
                m_PreviewBuildings.Clear();
                return;
            }
            snap.RestoredCount -= m_PreviewRestored;
            snap.SkippedCount -= m_PreviewSkipped;
            snap.SubmittedBuildings.RemoveRange(snap.SubmittedBuildings.Count - m_PreviewBuildings.Count, m_PreviewBuildings.Count);
            snap.EmittedRootRecords.RemoveRange(m_PreviewRoots, snap.EmittedRootRecords.Count - m_PreviewRoots);
            m_RetryBuildings = m_PreviewBuildings.Count != 0;
            snap.DirectBuildings = true;
        }

        private void RetryBuildingsDirectly(EntityManager em, EntityCommandBuffer ecb, UndoSnapshot snap, ref PrefabSubNetEnv env)
        {
            // A tool may have placed something while its preview was active. Check current
            // lots without adding our earlier batches to the pre-existing owner index.
            var occupied = new bool[m_PreviewBuildings.Count];
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>()))
            using (var live = query.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                foreach (Entity e in live)
                {
                    var pos = em.GetComponentData<Game.Objects.Transform>(e).m_Position;
                    for (int i = 0; i < occupied.Length; i++)
                    {
                        var b = m_PreviewBuildings[i];
                        float distanceSq = math.distancesq(pos, b.Position);
                        if (distanceSq <= 0.01f || (distanceSq <= OccupancyPolicy.OverlapRadius * OccupancyPolicy.OverlapRadius &&
                            em.HasComponent<PrefabRef>(e) && em.GetComponentData<PrefabRef>(e).m_Prefab == b.Prefab))
                            occupied[i] = true;
                    }
                }
            }
            for (int i = 0; i < occupied.Length; i++)
            {
                var b = m_PreviewBuildings[i];
                if (occupied[i])
                {
                    snap.OccupiedSkippedCount++;
                    snap.SkippedCount += CountInlineBuildingUnitItems(b);
                    m_FailedOwners.Add(new OwnerDefinition { m_Prefab = b.Prefab, m_Position = b.Position, m_Rotation = b.Rotation });
                    continue;
                }
                EmitBuildingUnit(em, ecb, snap, b, ref env, false, out _);
            }
            m_PreviewBuildings.Clear();
            m_RetryBuildings = false;
        }

        private UndoOperation? m_WaitingOperation;
        private int m_OwnerWaitStarted = -1;
        private readonly HashSet<OwnerDefinition> m_FailedOwners = new HashSet<OwnerDefinition>();
        private readonly Dictionary<OwnerDefinition, Entity> m_ResolvedOwners = new Dictionary<OwnerDefinition, Entity>();
        private readonly Dictionary<Entity, List<Entity>> m_OwnerIndex = new Dictionary<Entity, List<Entity>>();
        private OwnerCandidate[] m_OwnerCandidates = new OwnerCandidate[32];
        private readonly HashSet<Entity> m_OwnerPrefabs = new HashSet<Entity>();
        private int m_OwnerIndexFrame = -1;

        private void InvalidateLiveSpatialCaches()
        {
            m_LiveNetNodeGridFrame = -1;
            m_LiveNetNodeGrid.Clear();
            m_LiveAttachedEdgeGridFrame = -1;
            m_LiveAttachedEdgeGrid.Clear();
            m_LiveAttachedNodeGridFrame = -1;
            m_LiveAttachedNodeGrid.Clear();
            m_LiveAttachedObjGridFrame = -1;
            m_LiveAttachedObjGrid.Clear();
        }

        /// <summary>
        /// A same-model building that already stood somewhere before this undo started. Matching one
        /// of these means the host we found is not the one this undo created, so children are not
        /// attached to it and a building is not rebuilt on top of it.
        /// </summary>
        private bool m_NeedPreExistingSnapshot;
        private int m_AmbiguousOwners;
        private int m_ConnectivitySkips;
        private int m_OccupiedRestores;
        private int m_LaneUnconfirmed;
        private int m_NetIdentityRejected;
        private int m_NetVerdictMisses;
        private int m_NetPositionRejected;
        private float m_MaxNetPosDrift;

        // Junction-lookup accounting for the resume pre-pass: one snapshot of the city's junctions per
        // pass, and one array walk per distinct recorded position (see EnsureNetVerdicts).
        private int m_JunctionSnapshotBuilds;
        private int m_JunctionLookups;
        private int m_JunctionScans;
        private int m_JunctionSnapshotNodes;

        internal int JunctionSnapshotBuilds => m_JunctionSnapshotBuilds;
        internal int JunctionLookups => m_JunctionLookups;
        internal int JunctionScans => m_JunctionScans;
        internal int JunctionSnapshotNodes => m_JunctionSnapshotNodes;

        /// <summary>Segments refused because a recorded junction was no longer where it was recorded.</summary>
        internal int NetPositionRejected => m_NetPositionRejected;

        /// <summary>Segments refused because a junction's edges are not the edges it had when captured.</summary>
        internal int NetIdentityRejected => m_NetIdentityRejected;

        private UndoBatchPolicy m_BatchPolicy = new UndoBatchPolicy();

        public bool HasActiveUndo => m_Tracker.HasActiveUndo;
        public bool IsInProgress => m_Tracker.IsInProgress;
        public SelectiveUndoUiSnapshot GetUiSnapshot(UndoAssetMask mask)
        {
            var ui = m_Tracker.GetUiSnapshot(mask);
            // A preview can still be rejected. Do not flash 100% before the apply frame.
            if (ui.HasActiveUndo && !m_RetryBuildings && m_PreviewBuildings.Count > 0)
            {
                ui.RestoredCount -= m_PreviewRestored;
                ui.SkippedCount -= m_PreviewSkipped;
            }
            return ui;
        }

        public void ClearFinishedNotice()
        {
            m_Tracker.ClearFinishedNotice();
        }

        public void ClearNonAlertFinishedNotice()
        {
            m_Tracker.ClearNonAlertFinishedNotice();
        }

        public bool HasPendingConnectionRefresh => m_PendingRefreshBuildings.Count > 0 || m_PendingRefreshNets.Count > 0;

        private readonly List<CreatedEntityRecord> m_EmittedRootRecords = new List<CreatedEntityRecord>();

        public bool TryConsumeConnectionRefresh(List<UndoBuildingRefreshTarget> buildings, List<UndoNetRefreshTarget> nets)
        {
            if (!HasPendingConnectionRefresh) return false;
            if (buildings != null) buildings.AddRange(m_PendingRefreshBuildings);
            if (nets != null) nets.AddRange(m_PendingRefreshNets);
            m_PendingRefreshBuildings.Clear();
            m_PendingRefreshNets.Clear();
            return true;
        }

        internal bool TryConsumeRestoredRootRecords(List<CreatedEntityRecord> dst)
        {
            if (m_EmittedRootRecords.Count == 0) return false;
            if (dst != null)
            {
                for (int i = 0; i < m_EmittedRootRecords.Count; i++)
                {
                    dst.Add(m_EmittedRootRecords[i]);
                }
            }
            m_EmittedRootRecords.Clear();
            return true;
        }

        private void QueueConnectionRefresh(UndoSnapshot snap)
        {
            if (snap == null) return;
            m_PendingRefreshBuildings.AddRange(snap.SubmittedBuildings);
            m_PendingRefreshNets.AddRange(snap.SubmittedNets);
            if (snap.EmittedRootRecords.Count > 0)
            {
                m_EmittedRootRecords.AddRange(snap.EmittedRootRecords);
            }
        }

        public bool DismissFinishedNotice()
        {
            return m_Tracker.DismissNotices();
        }

        public bool StopActiveUndo()
        {
            if (!HasActiveUndo) return false;

            UndoSnapshot snapshot = m_Tracker.ActiveSnapshot;
            snapshot?.Operations?.Dispose();
            QueueConnectionRefresh(snapshot);
            m_Tracker.FailActive("UndoStopped");
            m_FrozenBatchCapture = null;
            m_WaitingOperation = null;
            m_TempBuildingEmittedThisStep = false;
            m_PreviewBuildings.Clear();
            m_RetryBuildings = false;
            m_OwnerWaitStarted = -1;
            InvalidateLiveSpatialCaches();
            m_ResolvedOwners.Clear();
            m_FailedOwners.Clear();
            m_OwnerPrefabs.Clear();
            m_OwnerIndex.Clear();
            m_OwnerIndexFrame = -1;
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            m_NeedPreExistingSnapshot = false;
            return true;
        }

        public void ClearHistory()
        {
            m_Tracker.ActiveSnapshot?.Operations?.Dispose();
            m_Tracker.ClearAll();
            m_DeletionCapture = null;
            m_FrozenBatchCapture = null;
            m_PendingRefreshBuildings.Clear();
            m_PendingRefreshNets.Clear();
            m_EmittedRootRecords.Clear();
            InvalidateLiveSpatialCaches();
            m_ResolvedOwners.Clear();
            m_FailedOwners.Clear();
            m_OwnerWaitStarted = -1;
            m_OwnerIndex.Clear();
            m_OwnerIndexFrame = -1;
            m_WaitingOperation = null;
            m_TempBuildingEmittedThisStep = false;
            m_PreviewBuildings.Clear();
            m_RetryBuildings = false;
            m_NextAllowedFrame = 0;
            m_LastStepFrame = -1;
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            m_NeedPreExistingSnapshot = false;
        }

        internal bool StartDetachedUndo(DetachedSnapshot wrap, UndoAssetMask mask)
        {
            UndoSnapshot snap = wrap?.RawSnapshot as UndoSnapshot;
            if (snap == null || !m_Tracker.TryStartExternal(snap, mask))
            {
                return false;
            }

            m_JunctionSnapshotBuilds = 0;
            m_JunctionLookups = 0;
            m_JunctionScans = 0;
            m_JunctionSnapshotNodes = 0;

            m_PendingRefreshBuildings.Clear();
            m_PendingRefreshNets.Clear();
            m_EmittedRootRecords.Clear();
            InvalidateLiveSpatialCaches();
            m_ResolvedOwners.Clear();
            m_FailedOwners.Clear();
            m_OwnerWaitStarted = -1;
            m_OwnerIndex.Clear();
            m_OwnerIndexFrame = -1;
            m_WaitingOperation = null;
            m_TempBuildingEmittedThisStep = false;
            m_PreviewBuildings.Clear();
            m_RetryBuildings = false;
            snap.DirectBuildings = false;
            m_BatchPolicy = new UndoBatchPolicy(snap.TotalCount);
            m_OwnerPrefabs.Clear();
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            m_NeedPreExistingSnapshot = true;
            m_AmbiguousOwners = 0;
            m_ConnectivitySkips = 0;
            m_OccupiedRestores = 0;
            m_LaneUnconfirmed = 0;
            m_NetIdentityRejected = 0;
            m_NetVerdictMisses = 0;
            m_NetPositionRejected = 0;
            m_MaxNetPosDrift = 0f;

            // A cancelled preview may return its untouched transaction to the stack.
            // The next start owns a new set of counters and refresh requests.
            snap.RestoredCount = snap.SkippedCount = snap.OccupiedSkippedCount = 0;
            snap.HasOwnerTimeout = false;
            snap.SubmittedBuildings.Clear();
            snap.SubmittedNets.Clear();
            snap.Verdicts = null;
            snap.IdentityGate = false;
            snap.EmittedNets.Clear();
            snap.EmittedNetIndices.Clear();
            snap.EmittedNetClaims = null;
            snap.EmittedRootRecords.Clear();
            if ((mask & UndoAssetMask.Buildings) != 0)
            {
                foreach (var building in snap.Buildings)
                {
                    m_OwnerPrefabs.Add(building.Prefab);
                    if (building.Upgrades != null) foreach (var upgrade in building.Upgrades) m_OwnerPrefabs.Add(upgrade.Prefab);
                    if (building.SubObjectSubs != null) foreach (var sub in building.SubObjectSubs) m_OwnerPrefabs.Add(sub.OwnerDef.m_Prefab);
                }
            }
            snap.Operations = EnumerateOperations(snap, mask).GetEnumerator();
            snap.ActiveMask = mask;
            m_NextAllowedFrame = UnityEngine.Time.frameCount;
            return true;
        }

        public bool StartUndo(UndoAssetMask mask)
        {
            if (!m_Tracker.TryStartOrResume(mask, out UndoSnapshot snap, out UndoAssetMask activeMask, out bool isResume))
            {
                return false;
            }

            m_JunctionSnapshotBuilds = 0;
            m_JunctionLookups = 0;
            m_JunctionScans = 0;
            m_JunctionSnapshotNodes = 0;

            if (isResume)
            {
                // A pause is when the city can change: the player may link a new road into a junction
                // this undo judged safe before pausing. Dropping the cache and raising the identity
                // gate makes the next Step decide by identity again; its own emitted segments are told
                // apart by <see cref="UndoSnapshot.EmittedNets"/>, so re-deciding cannot turn this
                // undo's own work into a foreign newcomer.
                snap.Verdicts = null;
                snap.IdentityGate = true;
                snap.ActiveMask = activeMask;
                if (m_WaitingOperation.HasValue) m_OwnerWaitStarted = UnityEngine.Time.frameCount;
                return true;
            }

            m_PendingRefreshBuildings.Clear();
            m_PendingRefreshNets.Clear();
            InvalidateLiveSpatialCaches();
            m_ResolvedOwners.Clear();
            m_FailedOwners.Clear();
            m_OwnerWaitStarted = -1;
            m_OwnerIndex.Clear();
            m_OwnerIndexFrame = -1;
            m_WaitingOperation = null;
            m_TempBuildingEmittedThisStep = false;
            m_PreviewBuildings.Clear();
            m_RetryBuildings = false;
            snap.DirectBuildings = false;
            m_BatchPolicy = new UndoBatchPolicy(snap.TotalCount);
            m_OwnerPrefabs.Clear();
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            m_NeedPreExistingSnapshot = true;
            m_AmbiguousOwners = 0;
            m_ConnectivitySkips = 0;
            m_OccupiedRestores = 0;
            m_LaneUnconfirmed = 0;
            m_NetIdentityRejected = 0;
            m_NetVerdictMisses = 0;
            m_NetPositionRejected = 0;
            m_MaxNetPosDrift = 0f;

            // A snapshot object is reused as history moves, so a fresh start must clear what the
            // previous use of this snapshot left behind: a stale gate would make identity checks run
            // on a batch that is not a resume, and stale emitted records would excuse edges this run
            // never built.
            snap.Verdicts = null;
            snap.IdentityGate = false;
            snap.EmittedNets.Clear();
            snap.EmittedNetIndices.Clear();
            snap.EmittedNetClaims = null;
            snap.EmittedRootRecords.Clear();
            if ((activeMask & UndoAssetMask.Buildings) != 0)
            {
                foreach (var building in snap.Buildings)
                {
                    m_OwnerPrefabs.Add(building.Prefab);
                    if (building.Upgrades != null) foreach (var upgrade in building.Upgrades) m_OwnerPrefabs.Add(upgrade.Prefab);
                    if (building.SubObjectSubs != null) foreach (var sub in building.SubObjectSubs) m_OwnerPrefabs.Add(sub.OwnerDef.m_Prefab);
                }
            }
            snap.Operations = EnumerateOperations(snap, activeMask).GetEnumerator();
            snap.ActiveMask = activeMask;
            m_NextAllowedFrame = UnityEngine.Time.frameCount;
            return true;
        }

        public bool CancelActiveUndo()
        {
            return m_Tracker.Pause();
        }

        private struct PrefabSubNetEnv
        {
            public TerrainSystem TerrainSystem;
            public WaterSystem WaterSystem;
            public bool IsLeftHandTraffic;
            public bool TerrainAttempted;
            public bool TerrainAcquired;
            public bool HasTerrain;
            public TerrainHeightData TerrainData;
            public bool WaterAttempted;
            public bool WaterAcquired;
            public bool HasWater;
            public WaterSurfaceData<SurfaceWater> WaterData;
        }

        // Counts successful creation requests, never claims that simulation state was restored.
        public bool Step(EntityManager em, EntityCommandBuffer ecb, out bool completed)
        {
            return Step(em, ecb, null, null, false, out completed);
        }

        public bool Step(
            EntityManager em,
            EntityCommandBuffer ecb,
            TerrainSystem terrainSystem,
            WaterSystem waterSystem,
            bool isLeftHandTraffic,
            out bool completed)
        {
            completed = false;
            m_TempBuildingEmittedThisStep = false;
            if (!IsInProgress) return false;
            int frame = UnityEngine.Time.frameCount;
            if (frame != m_LastObservedFrame)
            {
                m_BatchPolicy.ObserveFrame(UnityEngine.Time.unscaledDeltaTime);
                m_LastObservedFrame = frame;
            }
            if (frame == m_LastStepFrame || frame < m_NextAllowedFrame) return false;

            // Hard gate at the actual write boundary: this is the only place that emits rebuilt
            // entities, so no path can restore into a build that was not verified for rebuilding.
            if (!Compatibility.CanReplay)
            {
                StatusLogger.Write("[State: undo-blocked, Reason: UndoRebuild " + Compatibility.GetTier(CompatibilityGroup.UndoRebuild) + ", Stage: emit]");
                m_WaitingOperation = null;
                UndoSnapshot blockedSnapshot = m_Tracker.ActiveSnapshot;
                blockedSnapshot?.Operations?.Dispose();
                QueueConnectionRefresh(blockedSnapshot);
                m_Tracker.FailActive("UndoUnavailable");
                completed = true;
                return true;
            }

            m_LastStepFrame = frame;
            long started = Stopwatch.GetTimestamp();
            EnsurePreExistingSnapshot(em);
            var snap = m_Tracker.ActiveSnapshot;

            // Resume preflight additionally matches rebuilt edges across all remaining segments.
            // Every emission also checks the live endpoints it resolves.
            EnsureNetVerdicts(em, snap);
            double budget = StepTimeBudgetMs * Stopwatch.Frequency / 1000.0;
            int attempted = 0, buildings = 0, networks = 0;
            bool waiting = false, saturated = false, hitBoundary = false;
            const float SubNetBuildingIsolationRadiusSq = 48f * 48f;
            List<float3> emittedSubNetBuildingPositions = null;
            bool usePreview = UseTempModeForBuildingUnits && !snap.DirectBuildings;
            bool allowSpatialTempBatch = usePreview && EnableSpatialBuildingBatching &&
                                         snap.Buildings.Count >= SpatialBuildingBatcher.MinBatchBuildingCount;
            List<SpatialBuildingBatcher.SpatialBuildingSlot> tempBuildingBatch = null;
            var env = new PrefabSubNetEnv
            {
                TerrainSystem = terrainSystem,
                WaterSystem = waterSystem,
                IsLeftHandTraffic = isLeftHandTraffic,
            };
            try
            {
                if (m_RetryBuildings)
                {
                    RetryBuildingsDirectly(em, ecb, snap, ref env);
                    m_NextAllowedFrame = frame + 2;
                    return true;
                }
                m_PreviewBuildings.Clear();
                m_PreviewRestored = m_PreviewSkipped = 0;
                m_PreviewRoots = snap.EmittedRootRecords.Count;
                while (attempted < MaxRequestsPerStep)
                {
                    if (!m_WaitingOperation.HasValue && !snap.Operations.MoveNext())
                    {
                        // Spatial batching can reach the end before the last preview is applied.
                        if (m_TempBuildingEmittedThisStep) break;
                        snap.Operations.Dispose();
                        QueueConnectionRefresh(snap);
                        InvalidateLiveSpatialCaches();
                        m_Tracker.CompleteActive();
                        LogRestoreAudit(snap);
                        completed = true;
                        return true;
                    }
                    UndoOperation op = m_WaitingOperation ?? snap.Operations.Current;
                    if (op.Kind == UndoOperationKind.Boundary)
                    {
                        hitBoundary = true;
                        break;
                    }
                    bool buildingRequest = op.Kind == UndoOperationKind.Building || op.Kind == UndoOperationKind.Upgrade || op.Kind == UndoOperationKind.BuildingUnit || op.Kind == UndoOperationKind.SubObjectUnit;
                    bool networkRequest = op.Kind == UndoOperationKind.Net || op.Kind == UndoOperationKind.Area;

                    // Keep adjacent buildings with SubNets (<=48m XZ) in separate frames so their LocalConnect
                    // nodes never cross-wire, while allowing distant buildings (>48m) to batch in the same frame.
                    bool nearEmittedSubNetBuilding = false;
                    if (emittedSubNetBuildingPositions != null &&
                        (op.Kind == UndoOperationKind.BuildingUnit || op.Kind == UndoOperationKind.SubObjectUnit))
                    {
                        float3 candidatePos = op.Kind == UndoOperationKind.BuildingUnit
                            ? op.Building.Position
                            : op.SubObjectSubs.OwnerDef.m_Position;
                        for (int p = 0; p < emittedSubNetBuildingPositions.Count; p++)
                        {
                            float dx = candidatePos.x - emittedSubNetBuildingPositions[p].x;
                            float dz = candidatePos.z - emittedSubNetBuildingPositions[p].z;
                            if (dx * dx + dz * dz <= SubNetBuildingIsolationRadiusSq)
                            {
                                nearEmittedSubNetBuilding = true;
                                break;
                            }
                        }
                    }

                    bool tempBuildingRequest = usePreview && op.Kind == UndoOperationKind.BuildingUnit;
                    if (m_TempBuildingEmittedThisStep && !tempBuildingRequest)
                    {
                        // Never mix non-BuildingUnit ops into an active Temp building wave.
                        m_WaitingOperation = op;
                        m_OwnerWaitStarted = -1;
                        saturated = true;
                        break;
                    }
                    if (tempBuildingRequest && attempted > 0)
                    {
                        if (!allowSpatialTempBatch || tempBuildingBatch == null)
                        {
                            // Give each whole-building Temp -> ApplyTool cycle its own clean frame so
                            // unrelated roads/areas/other buildings never mix into the Temp batch.
                            m_WaitingOperation = op;
                            m_OwnerWaitStarted = -1;
                            saturated = true;
                            break;
                        }

                        var candidateSlot = new SpatialBuildingBatcher.SpatialBuildingSlot
                        {
                            Position = op.Building.Position,
                            OriginalRoadEdge = op.Building.OriginalRoadEdge,
                        };
                        if (!SpatialBuildingBatcher.CanJoinCurrentTempBatch(tempBuildingBatch, in candidateSlot))
                        {
                            m_WaitingOperation = op;
                            m_OwnerWaitStarted = -1;
                            saturated = true;
                            break;
                        }
                    }

                    int effectiveBuildingLimit = allowSpatialTempBatch
                        ? Math.Max(m_BatchPolicy.BuildingLimit, SpatialBuildingBatcher.MaxSpatialBuildingsPerTempCycle)
                        : m_BatchPolicy.BuildingLimit;
                    if (nearEmittedSubNetBuilding ||
                        attempted >= m_BatchPolicy.SimpleLimit ||
                        (attempted > 0 && Stopwatch.GetTimestamp() - started >= budget) ||
                        (buildingRequest && buildings >= effectiveBuildingLimit) ||
                        (networkRequest && networks >= m_BatchPolicy.NetworkLimit))
                    {
                        m_WaitingOperation = op;
                        m_OwnerWaitStarted = -1;
                        saturated = true;
                        break;
                    }
                    Entity owner = Entity.Null;
                    bool ownerValid = !op.HasOwner || TryResolveOwner(em, op.Owner, out owner);
                    if (ownerValid && op.AncestorPrefab != Entity.Null)
                        ownerValid = TryResolveOwner(em, op.Ancestor, out _);
                    bool knownFailure = op.HasOwner && (m_FailedOwners.Contains(op.Owner) ||
                        (op.AncestorPrefab != Entity.Null && m_FailedOwners.Contains(op.Ancestor)));
                    if (!ownerValid && !knownFailure && (m_OwnerWaitStarted < 0 || frame - m_OwnerWaitStarted < 120))
                    {
                        if (m_OwnerWaitStarted < 0) m_OwnerWaitStarted = frame;
                        if (frame - m_OwnerWaitStarted >= 30) m_Tracker.SetNotice("UndoWaitingOwner");
                        m_WaitingOperation = op;
                        waiting = true;
                        break;
                    }
                    if (m_Tracker.Notice == "UndoWaitingOwner")
                    {
                        m_Tracker.RestoreActiveNotice();
                    }
                    m_WaitingOperation = null;
                    m_OwnerWaitStarted = -1;
                    if (!ownerValid && op.HasOwner)
                    {
                        // An owner that could not be proven is not a timeout; the UI must not report it as
                        // one, because waiting longer would never resolve it.
                        if (!m_FailedOwners.Contains(op.Owner))
                        {
                            snap.HasOwnerTimeout = true;
                        }
                        m_FailedOwners.Add(op.Owner);
                    }
                    bool valid = false;
                    bool handledCounts = false;
                    if (op.Kind == UndoOperationKind.SubObjectUnit)
                    {
                        handledCounts = true;
                        if (!ownerValid)
                        {
                            snap.SkippedCount += CountSubObjectUnitItems(op.SubObjectSubs);
                        }
                        else
                        {
                            valid = EmitSubObjectUnit(em, ecb, snap, op.SubObjectSubs, owner, ref env, out bool subEmittedSubNets);
                            if (subEmittedSubNets)
                            {
                                emittedSubNetBuildingPositions ??= new List<float3>(4);
                                emittedSubNetBuildingPositions.Add(op.SubObjectSubs.OwnerDef.m_Position);
                            }
                        }
                    }
                    else if (ownerValid) switch (op.Kind)
                    {
                        case UndoOperationKind.Net:
                            valid = ValidPrefab<Game.Prefabs.NetData>(em, op.Net.Prefab) &&
                                    (op.Net.IsNodeOnly || IsBezierFinite(op.Net.Curve)) &&
                                    (op.HasOwner || (NetLinksIntact(em, op.Net, op.NetIndex, snap) && LaneEvidenceConfirmed(op.Net)));
                            if (valid)
                            {
                                if (EmitNetRecord(em, ecb, op.Net, op.HasOwner, owner, 2.0f, out NetCourse submitted, snap))
                                {
                                    if (!op.HasOwner)
                                    {
                                        // The submitted course may have snapped to a surviving junction.
                                        // Use its shape when later batches check who built this edge.
                                        snap.EmittedNets.Add(new EmittedNet
                                        {
                                            Prefab = op.Net.Prefab,
                                            Length = submitted.m_Length,
                                            SubmittedStart = submitted.m_StartPosition.m_Entity,
                                            SubmittedEnd = submitted.m_EndPosition.m_Entity,
                                            SubmittedStartPos = submitted.m_StartPosition.m_Position,
                                            SubmittedEndPos = submitted.m_EndPosition.m_Position,
                                        });
                                        snap.EmittedNetIndices.Add(op.NetIndex);
                                        if (!op.Net.IsNodeOnly)
                                        {
                                            snap.SubmittedNets.Add(new UndoNetRefreshTarget(op.Net.Prefab, submitted.m_Curve));
                                            Remaps?.ExpectNet(op.Net.Original, op.Net.Prefab, op.Net.Seed, submitted.m_Curve);
                                            if (op.Net.Original != Entity.Null)
                                            {
                                                snap.EmittedRootRecords.Add(new CreatedEntityRecord
                                                {
                                                    Entity = op.Net.Original,
                                                    Prefab = op.Net.Prefab,
                                                    HasOwner = false,
                                                    OwnerEntity = Entity.Null,
                                                });
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    valid = false;
                                }
                            }
                            break;
                        case UndoOperationKind.Area:
                            valid = ValidPrefab<AreaData>(em, op.Area.Prefab) &&
                                    EmitAreaRecord(em, ecb, op.Area, op.HasOwner, owner);
                            if (valid && op.Area.Original != Entity.Null && op.Area.Nodes != null && op.Area.Nodes.Length > 0)
                                Remaps?.ExpectArea(op.Area.Original, op.Area.Prefab, op.Area.Seed, op.Area.Nodes[0].m_Position,
                                    owner: op.HasOwner ? owner : op.Area.LiveOwner);
                            if (valid && !op.HasOwner && op.Area.LiveOwner == Entity.Null && op.Area.Original != Entity.Null &&
                                op.Area.Nodes != null && op.Area.Nodes.Length > 0)
                            {
                                snap.EmittedRootRecords.Add(new CreatedEntityRecord
                                {
                                    Entity = op.Area.Original,
                                    Prefab = op.Area.Prefab,
                                    HasOwner = false,
                                    OwnerEntity = Entity.Null,
                                });
                            }
                            break;
                        case UndoOperationKind.Building:
                        {
                            bool occupied = OccupiedBeforeRestore(op.Building.Prefab, op.Building.Position);
                            if (occupied)
                            {
                                snap.OccupiedSkippedCount++;
                            }
                            valid = ValidObject(em, op.Building.Prefab, op.Building.Position, op.Building.Rotation) &&
                                    !occupied &&
                                    EmitBuildingRoot(em, ecb, snap, op.Building);
                            break;
                        }
                        case UndoOperationKind.Upgrade:
                            valid = ValidObject(em, op.Upgrade.Prefab, op.Upgrade.Position, op.Upgrade.Rotation);
                            if (valid) EmitUpgrade(em, ecb, op.Upgrade, owner);
                            break;
                        case UndoOperationKind.Object:
                            valid = ValidObject(em, op.Object.Prefab, op.Object.Position, op.Object.Rotation) &&
                                    EmitObjectRecord(em, ecb, op.Object);
                            if (valid && !op.HasOwner && op.Object.Original != Entity.Null)
                            {
                                snap.EmittedRootRecords.Add(new CreatedEntityRecord
                                {
                                    Entity = op.Object.Original,
                                    Prefab = op.Object.Prefab,
                                    HasOwner = false,
                                    OwnerEntity = Entity.Null,
                                });
                            }
                            break;
                        case UndoOperationKind.BuildingUnit:
                            handledCounts = true;
                            int priorRestored = snap.RestoredCount, priorSkipped = snap.SkippedCount;
                            valid = EmitBuildingUnit(em, ecb, snap, op.Building, ref env, usePreview, out bool emittedSubNets);
                            if (emittedSubNets)
                            {
                                emittedSubNetBuildingPositions ??= new List<float3>(4);
                                emittedSubNetBuildingPositions.Add(op.Building.Position);
                            }
                            if (valid && usePreview)
                            {
                                m_PreviewBuildings.Add(op.Building);
                                m_PreviewRestored += snap.RestoredCount - priorRestored;
                                m_PreviewSkipped += snap.SkippedCount - priorSkipped;
                                m_TempBuildingEmittedThisStep = true;
                                if (allowSpatialTempBatch)
                                {
                                    tempBuildingBatch ??= new List<SpatialBuildingBatcher.SpatialBuildingSlot>(SpatialBuildingBatcher.MaxSpatialBuildingsPerTempCycle);
                                    tempBuildingBatch.Add(new SpatialBuildingBatcher.SpatialBuildingSlot
                                    {
                                        Position = op.Building.Position,
                                        OriginalRoadEdge = op.Building.OriginalRoadEdge,
                                    });
                                }
                            }
                            break;
                    }
                    if (!handledCounts)
                    {
                        if (valid) snap.RestoredCount++;
                        else
                        {
                            snap.SkippedCount++;
                            if (op.Kind == UndoOperationKind.Building) m_FailedOwners.Add(new OwnerDefinition { m_Prefab = op.Building.Prefab, m_Position = op.Building.Position, m_Rotation = op.Building.Rotation });
                            if (op.Kind == UndoOperationKind.Upgrade) m_FailedOwners.Add(new OwnerDefinition { m_Prefab = op.Upgrade.Prefab, m_Position = op.Upgrade.Position, m_Rotation = op.Upgrade.Rotation });
                        }
                    }
                    attempted++;
                    if (buildingRequest) buildings++;
                    if (networkRequest) networks++;
                    if (m_TempBuildingEmittedThisStep &&
                        (!allowSpatialTempBatch ||
                         (tempBuildingBatch != null && tempBuildingBatch.Count >= SpatialBuildingBatcher.MaxSpatialBuildingsPerTempCycle)))
                    {
                        // Strictly one whole building per Temp -> ApplyTool cycle (or up to 8 spatially isolated buildings when enabled); Frame F+1 runs ApplyTool.
                        break;
                    }
                }
            }
            finally
            {
                if (env.TerrainAcquired && env.TerrainSystem != null)
                {
                    env.TerrainSystem.AddCPUHeightReader(default(JobHandle));
                }
                if (env.WaterAcquired && env.WaterSystem != null)
                {
                    env.WaterSystem.AddSurfaceReader(default(JobHandle));
                }
            }
            double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            m_BatchPolicy.FinishBatch(elapsedMs, saturated || attempted == MaxRequestsPerStep, waiting);
            int stepWait = m_TempBuildingEmittedThisStep ? 2 : m_BatchPolicy.FrameGap;
            if (!m_TempBuildingEmittedThisStep && hitBoundary && (snap.ActiveMask & UndoAssetMask.Buildings) != 0 && snap.Nets.Count > 0 && snap.Buildings.Count > 0)
            {
                stepWait = Math.Max(stepWait, 5);
            }
            m_NextAllowedFrame = frame + stepWait;
            return true;
        }

        private static bool HasDeferredUpgrades(in UndoBuildingRecord building)
        {
            if (building.Upgrades == null || building.Upgrades.Count == 0) return false;
            if (!building.HasOwnerSubBuffer) return true;
            for (int i = 0; i < building.Upgrades.Count; i++)
            {
                if (!building.Upgrades[i].IsPhysical) return true;
            }
            return false;
        }

        private static bool HasDeferredSubObjectSubs(in UndoBuildingRecord building)
        {
            return building.SubObjectSubs != null && building.SubObjectSubs.Count > 0;
        }

        private IEnumerable<UndoOperation> EnumerateOperations(UndoSnapshot snap, UndoAssetMask mask)
        {
            int netIndex = 0;
            bool emittedNetsOrBuildings = false;
            if ((mask & UndoAssetMask.Networks) != 0)
            {
                foreach (var net in snap.Nets)
                {
                    emittedNetsOrBuildings = true;
                    yield return new UndoOperation { Kind = UndoOperationKind.Net, Net = net, NetIndex = netIndex++ };
                }
            }
            if ((mask & UndoAssetMask.Areas) != 0)
            {
                foreach (var area in snap.Areas) yield return new UndoOperation { Kind = UndoOperationKind.Area, Area = area };
            }
            if ((mask & UndoAssetMask.Buildings) != 0)
            {
                if ((mask & UndoAssetMask.Networks) != 0 && snap.Nets.Count > 0 && snap.Buildings.Count > 0)
                {
                    yield return new UndoOperation { Kind = UndoOperationKind.Boundary };
                }

                bool anyDeferredUpgrades = false;
                bool anyDeferredSubObjectSubs = false;
                if (UseTempModeForBuildingUnits && EnableSpatialBuildingBatching &&
                    snap.Buildings.Count >= SpatialBuildingBatcher.MinBatchBuildingCount)
                {
                    var slots = new SpatialBuildingBatcher.SpatialBuildingSlot[snap.Buildings.Count];
                    for (int i = 0; i < snap.Buildings.Count; i++)
                    {
                        slots[i] = new SpatialBuildingBatcher.SpatialBuildingSlot
                        {
                            Position = snap.Buildings[i].Position,
                            OriginalRoadEdge = snap.Buildings[i].OriginalRoadEdge,
                        };
                    }
                    List<List<int>> waves = SpatialBuildingBatcher.PartitionIndicesIntoSpatialBatches(slots);
                    for (int w = 0; w < waves.Count; w++)
                    {
                        List<int> wave = waves[w];
                        for (int k = 0; k < wave.Count; k++)
                        {
                            UndoBuildingRecord building = snap.Buildings[wave[k]];
                            emittedNetsOrBuildings = true;
                            if (!anyDeferredUpgrades && HasDeferredUpgrades(building)) anyDeferredUpgrades = true;
                            if (!anyDeferredSubObjectSubs && HasDeferredSubObjectSubs(building)) anyDeferredSubObjectSubs = true;
                            yield return new UndoOperation { Kind = UndoOperationKind.BuildingUnit, Building = building };
                        }
                    }
                }
                else
                {
                    foreach (var building in snap.Buildings)
                    {
                        emittedNetsOrBuildings = true;
                        if (!anyDeferredUpgrades && HasDeferredUpgrades(building)) anyDeferredUpgrades = true;
                        if (!anyDeferredSubObjectSubs && HasDeferredSubObjectSubs(building)) anyDeferredSubObjectSubs = true;
                        yield return new UndoOperation { Kind = UndoOperationKind.BuildingUnit, Building = building };
                    }
                }

                // FindOwnersSystem2 runs BEFORE SubObjectSystem in Modification2B and unconditionally
                // strips OwnerDefinition, so SubObject-owned SubNets/SubAreas MUST wait until after a
                // Boundary when SubObjectSystem has spawned the live SubObject entities.
                if (anyDeferredSubObjectSubs || anyDeferredUpgrades)
                {
                    yield return new UndoOperation { Kind = UndoOperationKind.Boundary };
                    if (anyDeferredSubObjectSubs)
                    {
                        foreach (var building in snap.Buildings)
                        {
                            if (!HasDeferredSubObjectSubs(building)) continue;
                            var bldOwner = new OwnerDefinition { m_Prefab = building.Prefab, m_Position = building.Position, m_Rotation = building.Rotation };
                            for (int s = 0; s < building.SubObjectSubs.Count; s++)
                            {
                                UndoSubObjectSubs sub = building.SubObjectSubs[s];
                                yield return new UndoOperation
                                {
                                    Kind = UndoOperationKind.SubObjectUnit,
                                    SubObjectSubs = sub,
                                    HasOwner = true,
                                    AncestorPrefab = building.Prefab,
                                    Ancestor = bldOwner,
                                    Owner = sub.OwnerDef,
                                };
                            }
                        }
                    }
                    if (anyDeferredUpgrades)
                    {
                        foreach (var building in snap.Buildings)
                        {
                            if (!HasDeferredUpgrades(building)) continue;
                            var owner = new OwnerDefinition { m_Prefab = building.Prefab, m_Position = building.Position, m_Rotation = building.Rotation };
                            foreach (var upgrade in building.Upgrades)
                            {
                                if (building.HasOwnerSubBuffer && upgrade.IsPhysical) continue;
                                yield return new UndoOperation { Kind = UndoOperationKind.Upgrade, Upgrade = upgrade, HasOwner = true, Owner = owner };
                                bool hasUpgradeChildren = (upgrade.SubAreas != null && upgrade.SubAreas.Count > 0) ||
                                                          upgrade.PrefabSubNetCount > 0 ||
                                                          (upgrade.SubNets != null && upgrade.SubNets.Count > 0);
                                if (hasUpgradeChildren)
                                    yield return new UndoOperation { Kind = UndoOperationKind.Boundary };
                                var upgradeOwner = new OwnerDefinition { m_Prefab = upgrade.Prefab, m_Position = upgrade.Position, m_Rotation = upgrade.Rotation };
                                if (upgrade.SubAreas != null) foreach (var area in upgrade.SubAreas) yield return new UndoOperation { Kind = UndoOperationKind.Area, Area = area, HasOwner = true, AncestorPrefab = building.Prefab, Ancestor = owner, Owner = upgradeOwner };
                                if (upgrade.PrefabSubNetCount > 0)
                                {
                                    yield return new UndoOperation
                                    {
                                        Kind = UndoOperationKind.SubObjectUnit,
                                        SubObjectSubs = new UndoSubObjectSubs
                                        {
                                            OwnerDef = upgradeOwner,
                                            Seed = upgrade.Seed,
                                            PrefabSubNetCount = upgrade.PrefabSubNetCount,
                                        },
                                        HasOwner = true,
                                        AncestorPrefab = building.Prefab,
                                        Ancestor = owner,
                                        Owner = upgradeOwner,
                                    };
                                }
                                else if (upgrade.SubNets != null)
                                {
                                    foreach (var net in upgrade.SubNets) yield return new UndoOperation { Kind = UndoOperationKind.Net, Net = net, NetIndex = netIndex++, HasOwner = true, AncestorPrefab = building.Prefab, Ancestor = owner, Owner = upgradeOwner };
                                }
                            }
                        }
                    }
                }
            }

            bool needObjectBoundary = false;
            if (emittedNetsOrBuildings)
            {
                foreach (var obj in snap.Objects)
                {
                    UndoAssetMask bit = SelectiveUndoClassifier.ToMaskBit(obj.Category);
                    if ((mask & bit) != 0 && obj.AttachedInfo.OriginalEntity != Entity.Null)
                    {
                        needObjectBoundary = true;
                        break;
                    }
                }
            }
            if (needObjectBoundary)
            {
                yield return new UndoOperation { Kind = UndoOperationKind.Boundary };
            }

            foreach (var obj in snap.Objects)
            {
                UndoAssetMask bit = SelectiveUndoClassifier.ToMaskBit(obj.Category);
                if ((mask & bit) != 0)
                {
                    yield return new UndoOperation { Kind = UndoOperationKind.Object, Object = obj };
                }
            }
        }

        private static bool ValidPrefab<T>(EntityManager em, Entity prefab) where T : unmanaged, IComponentData =>
            prefab != Entity.Null && em.Exists(prefab) && !em.HasComponent<Deleted>(prefab) && em.HasComponent<T>(prefab);

        private void LogRestoreAudit(UndoSnapshot snap)
        {
            if (snap == null) return;
            string driftSuffix = m_MaxNetPosDrift > 0.05f ? $", MaxPosDrift: {m_MaxNetPosDrift:F2}m" : string.Empty;
            StatusLogger.Write(
                $"[State: undo-restore, Operation: {snap.OperationId ?? "native"}, Submitted: {snap.RestoredCount}, Restored: {snap.RestoredCount}, Skipped: {snap.SkippedCount}, Total: {snap.TotalCount}, NotCaptured: {snap.NotCaptured.Total}, " +
                $"AmbiguousOwners: {m_AmbiguousOwners}, ConnectivitySkips: {m_ConnectivitySkips}, OccupiedLots: {m_OccupiedRestores}, " +
                $"LaneUnconfirmed: {m_LaneUnconfirmed}, NetIdentityRejected: {m_NetIdentityRejected}, " +
                $"NetPositionRejected: {m_NetPositionRejected}, NetVerdictMiss: {m_NetVerdictMisses}{driftSuffix}]");
        }
    }

}
