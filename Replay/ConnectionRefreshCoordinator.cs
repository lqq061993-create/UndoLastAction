using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Collections;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace UndoLastAction
{
    /// <summary>
    /// Three-stage deterministic building &amp; street access reconnector for restored assets:
    /// <list type="number">
    /// <item>Stage 1: discovers all restored buildings and adjacent standalone roads/pathways (even when no road was deleted) and marks external streets + building LocalConnect nodes Updated.</item>
    /// <item>Stage 2: refreshes owned internal SubNet edges and recursive SpawnLocations in a node-free frame to clear DeadEnd / Disconnected lanes without cross-building interference.</item>
    /// <item>Stage 3: runs an isolated per-building self-heal queue (strictly one warned/unlinked building per frame) that marks that building's own LocalConnect nodes + its own internal SubNet edges + adjacent streets together, followed by a clean node-free finalize pass.</item>
    /// </list>
    /// </summary>
    internal sealed class ConnectionRefreshCoordinator
    {
        private const float UndoRoadGridCellSize = 64f;
        private const float LocalGridCellSize = 32f;
        private const float StreetSearchMargin = 48f;
        private const int UndoAccessRefreshDelayFrames = 4;
        private const int MaxUndoAccessRefreshPasses = 4;
        private const int MaxIsolatedHealsPerBatch = 24;
        private const int MaxIsolatedHealAttemptsPerBuilding = 2;
        private const int MaxBuildingsPerFlushChunk = 24;
        private const int MaxNetsPerFlushChunk = 64;
        private const int MaxAccessRefreshPerChunk = 48;

        private readonly World World;
        private EntityManager EntityManager => World.EntityManager;

        // Core scheduling state
        private int m_UndoRefreshDelayFrames;
        private int m_UndoDiagDelayFrames;
        private int m_UndoAccessPassesRemaining;
        private int m_UndoObservationPassesRemaining;

        // Pending targets from SnapshotReplay / GlobalUndoManager
        private readonly List<UndoBuildingRefreshTarget> m_UndoRefreshBuildingTargets = new List<UndoBuildingRefreshTarget>();
        private readonly List<UndoNetRefreshTarget> m_UndoRefreshNets = new List<UndoNetRefreshTarget>();
        private readonly List<UndoBuildingRefreshTarget> m_RetryBuildingTargets = new List<UndoBuildingRefreshTarget>();
        private readonly List<UndoNetRefreshTarget> m_RetryNets = new List<UndoNetRefreshTarget>();
        private readonly List<float3> m_UndoRefreshNetPositions = new List<float3>();

        // Stage 2 & Stage 3 tracking
        private readonly Dictionary<Entity, bool> m_UndoAccessRefreshBuildings = new Dictionary<Entity, bool>();
        private readonly HashSet<Entity> m_TempAppliedBuildings = new HashSet<Entity>();
        private readonly List<Entity> m_Stage2PendingBuildings = new List<Entity>();
        private readonly Queue<Entity> m_IsolatedHealQueue = new Queue<Entity>();
        private readonly HashSet<Entity> m_IsolatedHealInQueue = new HashSet<Entity>();
        private readonly Dictionary<Entity, int> m_IsolatedHealAttempts = new Dictionary<Entity, int>();
        private Entity m_PendingFinalizeBuilding = Entity.Null;

        // Diagnostics
        private int m_UndoDiagRestoredCount;
        private int m_UndoDiagNeighborCount;
        private int m_UndoDiagStreetsRefreshed;
        private int m_UndoDiagLocalConnectNodes;
        private int m_UndoDiagWiredLinks;
        private readonly HashSet<Entity> m_UndoDiagBuildings = new HashSet<Entity>();
        private readonly HashSet<string> m_UndoDiagOperations = new HashSet<string>();

        internal ConnectionRefreshCoordinator(World world)
        {
            World = world;
        }

        internal bool HasPending =>
            m_UndoRefreshDelayFrames > 0 ||
            m_UndoDiagDelayFrames > 0 ||
            m_PendingFinalizeBuilding != Entity.Null ||
            m_IsolatedHealQueue.Count > 0 ||
            m_Stage2PendingBuildings.Count > 0 ||
            m_UndoRefreshBuildingTargets.Count > 0 ||
            m_UndoRefreshNets.Count > 0 ||
            m_RetryBuildingTargets.Count > 0 ||
            m_RetryNets.Count > 0;

        internal int IsolatedHealQueueCount => m_IsolatedHealQueue.Count;

        internal void Schedule(SnapshotReplay snapshots, GlobalUndoManager history)
        {
            bool hasDelRefresh = snapshots.TryConsumeConnectionRefresh(m_UndoRefreshBuildingTargets, m_UndoRefreshNets);
            bool hasInPlaceRefresh = history.TryConsumeInPlaceNetRefresh(m_UndoRefreshNetPositions);
            bool hasRelocateRefresh = history.TryConsumeInPlaceBuildingRefresh(m_UndoRefreshBuildingTargets);
            if (hasDelRefresh || hasInPlaceRefresh || hasRelocateRefresh)
            {
                if (m_IsolatedHealQueue.Count == 0)
                {
                    m_IsolatedHealAttempts.Clear();
                }
                m_UndoObservationPassesRemaining = MaxUndoAccessRefreshPasses;
                if (m_UndoRefreshDelayFrames == 0)
                {
                    m_UndoRefreshDelayFrames = UndoAccessRefreshDelayFrames;
                }
            }
        }

        internal void Advance(ToolOutputBarrier barrier)
        {
            if (m_UndoDiagDelayFrames > 0 && --m_UndoDiagDelayFrames == 0)
            {
                if (m_UndoRefreshDelayFrames > 0 ||
                    m_UndoRefreshBuildingTargets.Count > 0 ||
                    m_UndoRefreshNets.Count > 0)
                {
                    // Stage 1 is still chunking through a large batch; wait until all Stage 1 chunks complete.
                    m_UndoDiagDelayFrames = UndoAccessRefreshDelayFrames;
                }
                else if (RefreshRestoredBuildingAccess(barrier))
                {
                    m_UndoDiagDelayFrames = m_Stage2PendingBuildings.Count > 0 ? 1 : UndoAccessRefreshDelayFrames;
                }
                else
                {
                    LogUndoRefreshDiagnostics();
                }
            }

            if (m_UndoRefreshDelayFrames > 0 && --m_UndoRefreshDelayFrames == 0)
            {
                FlushUndoConnectionRefresh(barrier);
            }
        }

        private struct EntityBoundsEntry
        {
            public Entity Entity;
            public Bounds3 Bounds;
        }

        private struct RestoredRoadCurve
        {
            public Bezier4x3 Curve;
            public Bounds3 Bounds;
        }

        private struct RestoredBuildingEntry
        {
            public float3 Position;
            public Bounds3 Bounds;
            public bool HasNoRoadEdge;
        }

        private struct AabbBoundsCollectIterator : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            public float MinX, MaxX, MinZ, MaxZ;
            public List<EntityBoundsEntry> Results;

            public bool Intersect(QuadTreeBoundsXZ bounds) =>
                bounds.m_Bounds.max.x >= MinX && bounds.m_Bounds.min.x <= MaxX &&
                bounds.m_Bounds.max.z >= MinZ && bounds.m_Bounds.min.z <= MaxZ;

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (Intersect(bounds))
                {
                    Results.Add(new EntityBoundsEntry { Entity = item, Bounds = bounds.m_Bounds });
                }
            }
        }

        private struct AabbEntityCollectIterator : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            public float MinX, MaxX, MinZ, MaxZ;
            public List<Entity> Results;

            public bool Intersect(QuadTreeBoundsXZ bounds) =>
                bounds.m_Bounds.max.x >= MinX && bounds.m_Bounds.min.x <= MaxX &&
                bounds.m_Bounds.max.z >= MinZ && bounds.m_Bounds.min.z <= MaxZ;

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (Intersect(bounds))
                {
                    Results.Add(item);
                }
            }
        }

        private static long CellKey(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;

        private static int LocalCellCoord(float v) => (int)math.floor(v / LocalGridCellSize);

        private static void IndexBoundsInLocalGrid(Dictionary<long, List<int>> grid, Bounds3 bounds, int index, float pad = 0f)
        {
            int minX = LocalCellCoord(bounds.min.x - pad);
            int maxX = LocalCellCoord(bounds.max.x + pad);
            int minZ = LocalCellCoord(bounds.min.z - pad);
            int maxZ = LocalCellCoord(bounds.max.z + pad);
            for (int gx = minX; gx <= maxX; gx++)
            {
                for (int gz = minZ; gz <= maxZ; gz++)
                {
                    long key = CellKey(gx, gz);
                    if (!grid.TryGetValue(key, out List<int> bucket))
                    {
                        bucket = new List<int>(4);
                        grid[key] = bucket;
                    }
                    bucket.Add(index);
                }
            }
        }

        private bool IsLive(Entity entity) =>
            entity != Entity.Null &&
            EntityManager.Exists(entity) &&
            !EntityManager.HasComponent<Deleted>(entity) &&
            !EntityManager.HasComponent<Temp>(entity);

        private void MarkUpdated(EntityCommandBuffer ecb, HashSet<Entity> marked, Entity entity)
        {
            if (IsLive(entity) && marked.Add(entity))
            {
                ecb.AddComponent<Updated>(entity);
            }
        }

        private bool IsOwnedInternalNet(Entity entity)
        {
            if (entity == Entity.Null || !EntityManager.HasComponent<Owner>(entity))
            {
                return false;
            }
            if (EntityManager.HasComponent<PrefabRef>(entity))
            {
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                if (prefab != Entity.Null && EntityManager.Exists(prefab) &&
                    EntityManager.HasComponent<NetGeometryData>(prefab) &&
                    (EntityManager.GetComponentData<NetGeometryData>(prefab).m_Flags & GeometryFlags.SubOwner) != 0)
                {
                    return false;
                }
            }
            return true;
        }

        // =========================================================================
        // Stage 1: Discover restored buildings & adjacent standalone streets/pathways
        // =========================================================================

        internal void FlushUndoConnectionRefresh(ToolOutputBarrier barrier)
        {
            if (m_UndoRefreshBuildingTargets.Count == 0 &&
                m_UndoRefreshNets.Count == 0 &&
                m_UndoRefreshNetPositions.Count == 0)
            {
                if (m_RetryBuildingTargets.Count == 0 && m_RetryNets.Count == 0)
                {
                    return;
                }
                m_UndoRefreshBuildingTargets.AddRange(m_RetryBuildingTargets);
                m_UndoRefreshNets.AddRange(m_RetryNets);
                m_RetryBuildingTargets.Clear();
                m_RetryNets.Clear();
            }

            if (!Compatibility.CanReplay)
            {
                m_UndoRefreshBuildingTargets.Clear();
                m_UndoRefreshNets.Clear();
                m_RetryBuildingTargets.Clear();
                m_RetryNets.Clear();
                m_UndoRefreshNetPositions.Clear();
                return;
            }

            // Slice bounded chunks so large bulk undos (500+ buildings/roads) never stall a single frame.
            int chunkBldCount = Math.Min(m_UndoRefreshBuildingTargets.Count, MaxBuildingsPerFlushChunk);
            int chunkNetCount = Math.Min(m_UndoRefreshNets.Count, MaxNetsPerFlushChunk);

            var chunkBuildings = new List<UndoBuildingRefreshTarget>(chunkBldCount);
            if (chunkBldCount > 0)
            {
                for (int i = 0; i < chunkBldCount; i++) chunkBuildings.Add(m_UndoRefreshBuildingTargets[i]);
                m_UndoRefreshBuildingTargets.RemoveRange(0, chunkBldCount);
            }

            var chunkNets = new List<UndoNetRefreshTarget>(chunkNetCount);
            if (chunkNetCount > 0)
            {
                for (int i = 0; i < chunkNetCount; i++) chunkNets.Add(m_UndoRefreshNets[i]);
                m_UndoRefreshNets.RemoveRange(0, chunkNetCount);
            }

            var chunkNetPositions = new List<float3>(m_UndoRefreshNetPositions.Count);
            if (m_UndoRefreshNetPositions.Count > 0)
            {
                chunkNetPositions.AddRange(m_UndoRefreshNetPositions);
                m_UndoRefreshNetPositions.Clear();
            }

            var marked = new HashSet<Entity>(128);
            var ecb = barrier.CreateCommandBuffer();

            var restoredRoadCurves = new List<RestoredRoadCurve>(chunkNets.Count + 8);
            var roadCurveGrid = new Dictionary<long, List<int>>();
            var candidateStandaloneEdges = new List<Entity>(64);
            var candidateStandaloneEdgeSet = new HashSet<Entity>(64);
            var observedNets = new bool[chunkNets.Count];

            // Compute aggregate search AABB spanning ONLY this chunk's buildings, nets, and in-place road positions.
            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            void ExpandAabb(float x, float z, float pad)
            {
                if (x - pad < minX) minX = x - pad;
                if (x + pad > maxX) maxX = x + pad;
                if (z - pad < minZ) minZ = z - pad;
                if (z + pad > maxZ) maxZ = z + pad;
            }

            for (int i = 0; i < chunkBuildings.Count; i++)
            {
                float3 p = chunkBuildings[i].Position;
                ExpandAabb(p.x, p.z, StreetSearchMargin);
                if (!string.IsNullOrEmpty(chunkBuildings[i].OperationId))
                {
                    m_UndoDiagOperations.Add(chunkBuildings[i].OperationId);
                }
            }

            var chunkNetGrid = new Dictionary<long, List<int>>();
            for (int i = 0; i < chunkNets.Count; i++)
            {
                Bounds3 b = MathUtils.Bounds(chunkNets[i].Curve);
                ExpandAabb(b.min.x, b.min.z, StreetSearchMargin);
                ExpandAabb(b.max.x, b.max.z, StreetSearchMargin);
                IndexBoundsInLocalGrid(chunkNetGrid, b, i, pad: 8f);
            }

            var chunkNetPosGrid = new Dictionary<long, List<int>>();
            for (int i = 0; i < chunkNetPositions.Count; i++)
            {
                float3 p = chunkNetPositions[i];
                ExpandAabb(p.x, p.z, StreetSearchMargin);
                IndexBoundsInLocalGrid(chunkNetPosGrid, new Bounds3(p, p), i, pad: 8f);
            }

            if (minX <= maxX && minZ <= maxZ)
            {
                // Query NetSearchTree over this chunk's AABB so standalone streets & pathways are always collected,
                // even when only buildings (and zero roads) were deleted & restored.
                var netSearch = World.GetExistingSystemManaged<Game.Net.SearchSystem>();
                if (netSearch != null)
                {
                    CollectStandaloneEdgesInAabb(netSearch, minX, maxX, minZ, maxZ, candidateStandaloneEdges, candidateStandaloneEdgeSet);
                    var testedChunkNets = new HashSet<int>();
                    var testedChunkPos = new HashSet<int>();
                    for (int i = 0; i < candidateStandaloneEdges.Count; i++)
                    {
                        Entity edgeEnt = candidateStandaloneEdges[i];
                        if (!EntityManager.HasComponent<Curve>(edgeEnt) || !EntityManager.HasComponent<PrefabRef>(edgeEnt))
                        {
                            continue;
                        }

                        Entity prefab = EntityManager.GetComponentData<PrefabRef>(edgeEnt).m_Prefab;
                        Bezier4x3 bezier = EntityManager.GetComponentData<Curve>(edgeEnt).m_Bezier;
                        Bounds3 edgeBounds = MathUtils.Bounds(bezier);
                        bool matchedNet = false;

                        if (chunkNetGrid.Count > 0)
                        {
                            testedChunkNets.Clear();
                            int gMinX = LocalCellCoord(edgeBounds.min.x);
                            int gMaxX = LocalCellCoord(edgeBounds.max.x);
                            int gMinZ = LocalCellCoord(edgeBounds.min.z);
                            int gMaxZ = LocalCellCoord(edgeBounds.max.z);
                            for (int gx = gMinX; gx <= gMaxX; gx++)
                            {
                                for (int gz = gMinZ; gz <= gMaxZ; gz++)
                                {
                                    if (!chunkNetGrid.TryGetValue(CellKey(gx, gz), out List<int> bucket)) continue;
                                    for (int k = 0; k < bucket.Count; k++)
                                    {
                                        int n = bucket[k];
                                        if (!testedChunkNets.Add(n)) continue;
                                        if (chunkNets[n].Matches(prefab, bezier))
                                        {
                                            observedNets[n] = true;
                                            matchedNet = true;
                                        }
                                    }
                                }
                            }
                        }

                        if (!matchedNet && chunkNetPosGrid.Count > 0)
                        {
                            testedChunkPos.Clear();
                            int gMinX = LocalCellCoord(edgeBounds.min.x);
                            int gMaxX = LocalCellCoord(edgeBounds.max.x);
                            int gMinZ = LocalCellCoord(edgeBounds.min.z);
                            int gMaxZ = LocalCellCoord(edgeBounds.max.z);
                            for (int gx = gMinX; gx <= gMaxX && !matchedNet; gx++)
                            {
                                for (int gz = gMinZ; gz <= gMaxZ && !matchedNet; gz++)
                                {
                                    if (!chunkNetPosGrid.TryGetValue(CellKey(gx, gz), out List<int> bucket)) continue;
                                    for (int k = 0; k < bucket.Count; k++)
                                    {
                                        int p = bucket[k];
                                        if (!testedChunkPos.Add(p)) continue;
                                        if (MathUtils.Distance(bezier.xz, chunkNetPositions[p].xz, out _) <= 6f)
                                        {
                                            matchedNet = true;
                                            break;
                                        }
                                    }
                                }
                            }
                        }

                        if (matchedNet)
                        {
                            Edge edgeComp = EntityManager.GetComponentData<Edge>(edgeEnt);
                            MarkUpdated(ecb, marked, edgeEnt);
                            MarkUpdated(ecb, marked, edgeComp.m_Start);
                            MarkUpdated(ecb, marked, edgeComp.m_End);

                            int idx = restoredRoadCurves.Count;
                            restoredRoadCurves.Add(new RestoredRoadCurve { Curve = bezier, Bounds = edgeBounds });
                            IndexCurveCells(roadCurveGrid, edgeBounds, idx);
                        }
                    }
                }

                // Match restored buildings and road-adjacent neighbor buildings via StaticSearchTree.
                var buildingLocalConnectNodes = new List<Entity>(64);
                var buildingLocalConnectSet = new HashSet<Entity>(64);
                var directStreetEdges = new List<Entity>(32);
                var directStreetEdgeSet = new HashSet<Entity>(32);
                var restoredBuildingEntries = new List<RestoredBuildingEntry>(chunkBuildings.Count + 8);
                var matchedTargets = new HashSet<int>();

                var objSearch = World.GetExistingSystemManaged<Game.Objects.SearchSystem>();
                if (objSearch != null)
                {
                    var staticEntries = new List<EntityBoundsEntry>(128);
                    bool acquired = false;
                    try
                    {
                        var tree = objSearch.GetStaticSearchTree(true, out JobHandle deps);
                        acquired = true;
                        deps.Complete();
                        var iter = new AabbBoundsCollectIterator
                        {
                            MinX = minX,
                            MaxX = maxX,
                            MinZ = minZ,
                            MaxZ = maxZ,
                            Results = staticEntries,
                        };
                        tree.Iterate(ref iter);
                    }
                    finally
                    {
                        if (acquired) objSearch.AddStaticSearchTreeReader(default(JobHandle));
                    }

                    // Spatial index over staticEntries for O(B) target matching instead of O(B * S).
                    var staticGrid = new Dictionary<long, List<int>>();
                    var staticPositions = new float3[staticEntries.Count];
                    var staticPrefabs = new Entity[staticEntries.Count];
                    var staticRotations = new quaternion[staticEntries.Count];
                    var staticValid = new bool[staticEntries.Count];
                    for (int i = 0; i < staticEntries.Count; i++)
                    {
                        Entity ent = staticEntries[i].Entity;
                        if (!IsLive(ent) || !EntityManager.HasComponent<Game.Objects.Transform>(ent))
                        {
                            continue;
                        }
                        var tr = EntityManager.GetComponentData<Game.Objects.Transform>(ent);
                        staticValid[i] = true;
                        staticPositions[i] = tr.m_Position;
                        staticRotations[i] = tr.m_Rotation;
                        if (chunkBuildings.Count > 0 && EntityManager.HasComponent<PrefabRef>(ent))
                        {
                            staticPrefabs[i] = EntityManager.GetComponentData<PrefabRef>(ent).m_Prefab;
                            long cellKey = CellKey(LocalCellCoord(tr.m_Position.x), LocalCellCoord(tr.m_Position.z));
                            if (!staticGrid.TryGetValue(cellKey, out List<int> bucket))
                            {
                                bucket = new List<int>(4);
                                staticGrid[cellKey] = bucket;
                            }
                            bucket.Add(i);
                        }
                    }

                    // Match explicit restored building targets in O(1) cell lookups.
                    var confirmedBuildings = new Dictionary<Entity, UndoBuildingRefreshTarget>();
                    for (int t = 0; t < chunkBuildings.Count; t++)
                    {
                        UndoBuildingRefreshTarget target = chunkBuildings[t];
                        Entity best = Entity.Null;
                        float bestDistSq = float.MaxValue;
                        int cx = LocalCellCoord(target.Position.x);
                        int cz = LocalCellCoord(target.Position.z);
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            for (int dz = -1; dz <= 1; dz++)
                            {
                                if (!staticGrid.TryGetValue(CellKey(cx + dx, cz + dz), out List<int> bucket)) continue;
                                for (int k = 0; k < bucket.Count; k++)
                                {
                                    int idx = bucket[k];
                                    Entity ent = staticEntries[idx].Entity;
                                    if (confirmedBuildings.ContainsKey(ent)) continue;
                                    if (!target.Matches(staticPrefabs[idx], staticPositions[idx], staticRotations[idx]))
                                    {
                                        continue;
                                    }
                                    float d2 = math.distancesq(staticPositions[idx], target.Position);
                                    if (d2 < bestDistSq)
                                    {
                                        bestDistSq = d2;
                                        best = ent;
                                    }
                                }
                            }
                        }

                        if (best != Entity.Null)
                        {
                            confirmedBuildings[best] = target;
                            matchedTargets.Add(t);
                        }
                    }

                    var testedRoadIndices = new HashSet<int>();
                    for (int i = 0; i < staticEntries.Count; i++)
                    {
                        if (!staticValid[i]) continue;
                        EntityBoundsEntry entry = staticEntries[i];
                        Entity entity = entry.Entity;

                        bool isBuilding = EntityManager.HasComponent<Game.Buildings.Building>(entity);
                        bool isRootHost = !EntityManager.HasComponent<Owner>(entity) &&
                                          (EntityManager.HasBuffer<Game.Net.SubNet>(entity) ||
                                           EntityManager.HasComponent<Game.Objects.SpawnLocation>(entity));
                        if (!isBuilding && !isRootHost)
                        {
                            continue;
                        }

                        float3 pos = staticPositions[i];
                        bool matchedRestored = confirmedBuildings.TryGetValue(entity, out UndoBuildingRefreshTarget target);
                        bool matchedRoadNeighbor = !matchedRestored && restoredRoadCurves.Count > 0 &&
                            IsBuildingNearAnyRestoredRoad(entity, isBuilding, pos, entry.Bounds, restoredRoadCurves, roadCurveGrid, testedRoadIndices);

                        if (!matchedRestored && !matchedRoadNeighbor)
                        {
                            continue;
                        }

                        bool tempAppliedOnly = matchedRestored && target.RestoredViaTempApply && !matchedRoadNeighbor;
                        if (!tempAppliedOnly)
                        {
                            MarkBuildingExternalHookup(
                                ecb, marked, entity, includeUpgrades: true, includeInternalEdges: false,
                                skipInternallyWiredLocalNodes: true,
                                buildingLocalConnectNodes, buildingLocalConnectSet, directStreetEdges, directStreetEdgeSet);
                        }

                        if (isBuilding)
                        {
                            m_UndoDiagBuildings.Add(entity);
                            bool expectsRoad = matchedRestored ? target.ExpectsRoad(EntityManager) : true;
                            m_UndoAccessRefreshBuildings[entity] = expectsRoad;
                            if (tempAppliedOnly) m_TempAppliedBuildings.Add(entity);
                            else m_TempAppliedBuildings.Remove(entity);
                            m_IsolatedHealAttempts.Remove(entity);
                            m_UndoAccessPassesRemaining = MaxUndoAccessRefreshPasses;

                            if (matchedRestored) m_UndoDiagRestoredCount++;
                            else m_UndoDiagNeighborCount++;

                            bool noRoad = !HasLiveBuildingRoad(entity);
                            if (!tempAppliedOnly && (matchedRestored || noRoad || HasAnyUnlinkedSpawnLocation(entity)))
                            {
                                restoredBuildingEntries.Add(new RestoredBuildingEntry
                                {
                                    Position = pos,
                                    Bounds = entry.Bounds,
                                    HasNoRoadEdge = noRoad,
                                });
                            }
                        }
                    }
                }

                // Expand net search around any large building's outer LocalConnect nodes or bounds if they exceed initial AABB.
                if (netSearch != null && (buildingLocalConnectNodes.Count > 0 || restoredBuildingEntries.Count > 0))
                {
                    ExpandStandaloneEdgesAroundBuildings(
                        netSearch, minX, maxX, minZ, maxZ,
                        buildingLocalConnectNodes, restoredBuildingEntries,
                        candidateStandaloneEdges, candidateStandaloneEdgeSet);
                }

                m_UndoDiagLocalConnectNodes += buildingLocalConnectNodes.Count;
                var stage1Edges = new List<Entity>(directStreetEdges.Count + candidateStandaloneEdges.Count);
                stage1Edges.AddRange(directStreetEdges);
                stage1Edges.AddRange(candidateStandaloneEdges);
                m_UndoDiagStreetsRefreshed += MarkAdjacentStandaloneStreetsUpdated(
                    ecb, marked, directStreetEdges, buildingLocalConnectNodes, restoredBuildingEntries, candidateStandaloneEdges);
                m_UndoDiagWiredLinks += WireLocalConnectNodesIntoEdges(
                    ecb, marked, buildingLocalConnectNodes, stage1Edges, externalOnly: true, onlyDisconnectedNodes: false);

                // Collect unmatched items from this chunk for the next observation pass.
                for (int t = 0; t < chunkBuildings.Count; t++)
                {
                    if (!matchedTargets.Contains(t))
                    {
                        m_RetryBuildingTargets.Add(chunkBuildings[t]);
                    }
                }
                for (int i = 0; i < observedNets.Length; i++)
                {
                    if (!observedNets[i])
                    {
                        m_RetryNets.Add(chunkNets[i]);
                    }
                }
            }

            if (m_UndoDiagBuildings.Count > 0 || m_UndoAccessRefreshBuildings.Count > 0)
            {
                m_UndoDiagDelayFrames = UndoAccessRefreshDelayFrames;
            }

            // If more chunks remain in the current Stage 1 pass, continue next frame without burning retry passes.
            if (m_UndoRefreshBuildingTargets.Count > 0 || m_UndoRefreshNets.Count > 0)
            {
                m_UndoRefreshDelayFrames = 2;
                return;
            }

            // All chunks for this observation pass finished; restore any unconfirmed items for retry.
            if (m_RetryBuildingTargets.Count == 0 && m_RetryNets.Count == 0)
            {
                return;
            }

            m_UndoRefreshBuildingTargets.AddRange(m_RetryBuildingTargets);
            m_UndoRefreshNets.AddRange(m_RetryNets);
            m_RetryBuildingTargets.Clear();
            m_RetryNets.Clear();

            if (--m_UndoObservationPassesRemaining > 0)
            {
                m_UndoRefreshDelayFrames = UndoAccessRefreshDelayFrames;
                return;
            }

            if (m_UndoRefreshBuildingTargets.Count > 0)
            {
                string ops = string.Join(", ", m_UndoRefreshBuildingTargets.Select(t => t.OperationId ?? "native").Distinct());
                StatusLogger.Write($"[State: undo-buildings-unconfirmed, Operations: {ops}, Count: {m_UndoRefreshBuildingTargets.Count}]");
                m_UndoRefreshBuildingTargets.Clear();
            }
            if (m_UndoRefreshNets.Count > 0)
            {
                StatusLogger.Write($"[State: undo-roads-unconfirmed, Count: {m_UndoRefreshNets.Count}]");
                m_UndoRefreshNets.Clear();
            }
        }

        // =========================================================================
        // Stage 2 & Stage 3: Node-free internal SubNet rebuild + isolated self-heal
        // =========================================================================

        internal bool RefreshRestoredBuildingAccess(ToolOutputBarrier barrier)
        {
            if (!Compatibility.CanReplay)
            {
                ClearAccessState();
                return false;
            }

            // Stage 3B: Finish isolated finalize pass (node-free internal edges, SubAreas, SubObjects, spawns) for one healed building.
            if (m_PendingFinalizeBuilding != Entity.Null)
            {
                Entity finalizeBld = m_PendingFinalizeBuilding;
                m_PendingFinalizeBuilding = Entity.Null;
                if (IsLive(finalizeBld))
                {
                    var ecb = barrier.CreateCommandBuffer();
                    var marked = new HashSet<Entity>(32);
                    MarkBuildingInternalSubNetEdgesUpdated(ecb, marked, finalizeBld, includeUpgrades: true);
                    MarkBuildingSubAreasAndSubObjectsUpdated(ecb, marked, finalizeBld, includeUpgrades: true, includeSubObjects: true);
                    MarkUpdated(ecb, marked, finalizeBld);
                    MarkRecursiveSpawnLocationsUpdated(ecb, marked, finalizeBld, includeUpgrades: true);
                }
                return m_IsolatedHealQueue.Count > 0 || m_UndoAccessPassesRemaining > 0;
            }

            // Stage 3A: Isolated per-building internal+external rewire (strictly ONE building per frame!).
            if (m_IsolatedHealQueue.Count > 0)
            {
                while (m_IsolatedHealQueue.Count > 0)
                {
                    Entity bld = m_IsolatedHealQueue.Dequeue();
                    m_IsolatedHealInQueue.Remove(bld);
                    if (!IsLive(bld) || !EntityManager.HasComponent<Game.Buildings.Building>(bld))
                    {
                        continue;
                    }
                    m_IsolatedHealAttempts.TryGetValue(bld, out int prevAttempts);
                    m_IsolatedHealAttempts[bld] = prevAttempts + 1;
                    HealSingleBuildingIsolated(barrier, bld);
                    m_PendingFinalizeBuilding = bld;
                    return true;
                }
            }

            // Stage 2 chunk continuation: drain pending first-pass buildings in bounded chunks.
            if (m_Stage2PendingBuildings.Count > 0)
            {
                int count = Math.Min(m_Stage2PendingBuildings.Count, MaxAccessRefreshPerChunk);
                var chunkEcb = barrier.CreateCommandBuffer();
                var chunkMarked = new HashSet<Entity>(count * 4);
                for (int i = 0; i < count; i++)
                {
                    Entity building = m_Stage2PendingBuildings[i];
                    if (!IsLive(building) || !EntityManager.HasComponent<Game.Buildings.Building>(building))
                    {
                        continue;
                    }
                    MarkBuildingInternalSubNetEdgesUpdated(chunkEcb, chunkMarked, building, includeUpgrades: true);
                    MarkBuildingSubAreasAndSubObjectsUpdated(chunkEcb, chunkMarked, building, includeUpgrades: true, includeSubObjects: true);
                    MarkUpdated(chunkEcb, chunkMarked, building);
                    MarkRecursiveSpawnLocationsUpdated(chunkEcb, chunkMarked, building, includeUpgrades: true);
                }
                m_Stage2PendingBuildings.RemoveRange(0, count);
                return m_Stage2PendingBuildings.Count > 0 || m_UndoAccessPassesRemaining > 0;
            }

            if (m_UndoAccessRefreshBuildings.Count == 0 || m_UndoAccessPassesRemaining <= 0)
            {
                ClearAccessState();
                return false;
            }

            m_UndoAccessPassesRemaining--;
            bool firstPass = m_UndoAccessPassesRemaining == MaxUndoAccessRefreshPasses - 1;
            bool checkForIsolatedHeal = m_UndoAccessPassesRemaining <= MaxUndoAccessRefreshPasses - 2;
            TryGetTrafficWarningPrefabs(out Entity carWarnPrefab, out Entity pedWarnPrefab, out Entity roadWarnPrefab);

            var batchMarked = new HashSet<Entity>(64);
            var batchEcb = barrier.CreateCommandBuffer();

            if (firstPass && m_UndoAccessRefreshBuildings.Count > MaxAccessRefreshPerChunk)
            {
                // Chunk Stage 2 across frames so 500+ buildings never dump all internal SubNets into one frame.
                int emitted = 0;
                foreach (var entry in m_UndoAccessRefreshBuildings)
                {
                    Entity building = entry.Key;
                    if (!IsLive(building) || !EntityManager.HasComponent<Game.Buildings.Building>(building))
                    {
                        continue;
                    }
                    if (m_TempAppliedBuildings.Contains(building))
                    {
                        continue;
                    }
                    if (emitted < MaxAccessRefreshPerChunk)
                    {
                        MarkBuildingInternalSubNetEdgesUpdated(batchEcb, batchMarked, building, includeUpgrades: true);
                        MarkBuildingSubAreasAndSubObjectsUpdated(batchEcb, batchMarked, building, includeUpgrades: true, includeSubObjects: true);
                        MarkUpdated(batchEcb, batchMarked, building);
                        MarkRecursiveSpawnLocationsUpdated(batchEcb, batchMarked, building, includeUpgrades: true);
                        emitted++;
                    }
                    else
                    {
                        m_Stage2PendingBuildings.Add(building);
                    }
                }
                return true;
            }

            bool anyIssueFound = false;
            bool allTempApplied = m_UndoAccessRefreshBuildings.Count > 0;
            foreach (var entry in m_UndoAccessRefreshBuildings)
            {
                Entity building = entry.Key;
                if (!IsLive(building) || !EntityManager.HasComponent<Game.Buildings.Building>(building))
                {
                    continue;
                }

                bool isTempApplied = m_TempAppliedBuildings.Contains(building);
                if (!isTempApplied) allTempApplied = false;

                bool warned = HasBuildingConnectionWarning(building, carWarnPrefab, pedWarnPrefab, roadWarnPrefab);
                bool missingRoad = entry.Value && !HasLiveBuildingRoad(building);
                bool unlinkedSpawns = HasAnyUnlinkedSpawnLocation(building);
                bool hasIssue = warned || missingRoad || unlinkedSpawns;
                if (hasIssue) anyIssueFound = true;

                if (firstPass)
                {
                    if (!isTempApplied || hasIssue)
                    {
                        // Stage 2: Clean node-free refresh of all internal SubNet edges + SubAreas + SubObjects + spawns.
                        MarkBuildingInternalSubNetEdgesUpdated(batchEcb, batchMarked, building, includeUpgrades: true);
                        MarkBuildingSubAreasAndSubObjectsUpdated(batchEcb, batchMarked, building, includeUpgrades: true, includeSubObjects: true);
                        MarkUpdated(batchEcb, batchMarked, building);
                        MarkRecursiveSpawnLocationsUpdated(batchEcb, batchMarked, building, includeUpgrades: true);
                    }
                }
                else
                {
                    if (checkForIsolatedHeal && hasIssue &&
                        m_IsolatedHealQueue.Count < MaxIsolatedHealsPerBatch &&
                        (!m_IsolatedHealAttempts.TryGetValue(building, out int attempts) || attempts < MaxIsolatedHealAttemptsPerBuilding) &&
                        m_IsolatedHealInQueue.Add(building))
                    {
                        m_IsolatedHealQueue.Enqueue(building);
                    }

                    if (hasIssue)
                    {
                        MarkBuildingSubAreasAndSubObjectsUpdated(batchEcb, batchMarked, building, includeUpgrades: true, includeSubObjects: true);
                        MarkUpdated(batchEcb, batchMarked, building);
                        MarkRecursiveSpawnLocationsUpdated(batchEcb, batchMarked, building, includeUpgrades: true);
                    }
                }
            }

            if ((allTempApplied && !anyIssueFound && m_IsolatedHealQueue.Count == 0 && m_PendingFinalizeBuilding == Entity.Null) ||
                (m_UndoAccessPassesRemaining == 0 && m_IsolatedHealQueue.Count == 0 && m_PendingFinalizeBuilding == Entity.Null))
            {
                m_UndoAccessRefreshBuildings.Clear();
                m_TempAppliedBuildings.Clear();
                m_IsolatedHealInQueue.Clear();
                m_IsolatedHealAttempts.Clear();
                return false;
            }

            return true;
        }

        internal void HealSingleBuildingIsolated(ToolOutputBarrier barrier, Entity building)
        {
            var ecb = barrier.CreateCommandBuffer();
            var marked = new HashSet<Entity>(64);
            var localNodes = new List<Entity>(32);
            var localNodeSet = new HashSet<Entity>(32);
            var directStreets = new List<Entity>(8);
            var directStreetSet = new HashSet<Entity>(8);

            // Because ONLY this single building's LocalConnect nodes are marked Updated in this frame,
            // marking its own internal SubNet edges Updated allows GenerateEdgesSystem.UpdateNodeConnections
            // to wire all internal SubObject/InstalledUpgrade LocalConnect nodes into its own driveways & paths
            // with zero cross-building interference!
            MarkBuildingExternalHookup(
                ecb, marked, building, includeUpgrades: true, includeInternalEdges: true,
                skipInternallyWiredLocalNodes: false,
                localNodes, localNodeSet, directStreets, directStreetSet);
            MarkBuildingSubAreasAndSubObjectsUpdated(ecb, marked, building, includeUpgrades: true, includeSubObjects: true);

            var buildingEntries = new List<RestoredBuildingEntry>(1);
            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;

            if (EntityManager.HasComponent<Game.Objects.Transform>(building))
            {
                float3 pos = EntityManager.GetComponentData<Game.Objects.Transform>(building).m_Position;
                float pad = StreetSearchMargin;
                Bounds3 b = new Bounds3(pos - 24f, pos + 24f);
                for (int i = 0; i < localNodes.Count; i++)
                {
                    if (EntityManager.HasComponent<Game.Net.Node>(localNodes[i]))
                    {
                        float3 np = EntityManager.GetComponentData<Game.Net.Node>(localNodes[i]).m_Position;
                        b |= new Bounds3(np - 4f, np + 4f);
                    }
                }
                minX = b.min.x - pad;
                maxX = b.max.x + pad;
                minZ = b.min.z - pad;
                maxZ = b.max.z + pad;
                buildingEntries.Add(new RestoredBuildingEntry
                {
                    Position = pos,
                    Bounds = b,
                    HasNoRoadEdge = !HasLiveBuildingRoad(building),
                });
            }

            var candidateEdges = new List<Entity>(32);
            var candidateEdgeSet = new HashSet<Entity>(32);
            var netSearch = World.GetExistingSystemManaged<Game.Net.SearchSystem>();
            if (netSearch != null && minX <= maxX && minZ <= maxZ)
            {
                CollectStandaloneEdgesInAabb(netSearch, minX, maxX, minZ, maxZ, candidateEdges, candidateEdgeSet);
            }

            var wireEdges = new List<Entity>(directStreets.Count + candidateEdges.Count + 16);
            var wireEdgeSet = new HashSet<Entity>(directStreets.Count + candidateEdges.Count + 16);
            for (int i = 0; i < directStreets.Count; i++)
            {
                if (wireEdgeSet.Add(directStreets[i])) wireEdges.Add(directStreets[i]);
            }
            for (int i = 0; i < candidateEdges.Count; i++)
            {
                if (wireEdgeSet.Add(candidateEdges[i])) wireEdges.Add(candidateEdges[i]);
            }
            CollectBuildingInternalSubNetEdges(building, includeUpgrades: true, wireEdges, wireEdgeSet);

            // Purge stale middle-edge lockouts: mark EVERY existing ConnectedEdge of each LocalConnect
            // node Updated so Game.Net.ReferencesSystem.UpdateNodeReferencesJob clears old references in
            // m_Edges[node] and lets RationalizeConnectedNodesJob re-evaluate ChooseBest cleanly.
            for (int i = 0; i < localNodes.Count; i++)
            {
                Entity node = localNodes[i];
                if (!IsLive(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
                {
                    continue;
                }
                var ceBuf = EntityManager.GetBuffer<ConnectedEdge>(node, true);
                for (int k = 0; k < ceBuf.Length; k++)
                {
                    Entity ce = ceBuf[k].m_Edge;
                    if (!IsLive(ce) || !EntityManager.HasComponent<Edge>(ce))
                    {
                        continue;
                    }
                    Edge ceComp = EntityManager.GetComponentData<Edge>(ce);
                    MarkUpdated(ecb, marked, ce);
                    MarkUpdated(ecb, marked, ceComp.m_Start);
                    MarkUpdated(ecb, marked, ceComp.m_End);
                    if (wireEdgeSet.Add(ce))
                    {
                        wireEdges.Add(ce);
                    }
                }
            }

            m_UndoDiagStreetsRefreshed += MarkAdjacentStandaloneStreetsUpdated(
                ecb, marked, directStreets, localNodes, buildingEntries, candidateEdges);
            m_UndoDiagWiredLinks += WireLocalConnectNodesIntoEdges(
                ecb, marked, localNodes, wireEdges, externalOnly: false, onlyDisconnectedNodes: false);
        }

        private void ClearAccessState()
        {
            m_UndoAccessRefreshBuildings.Clear();
            m_Stage2PendingBuildings.Clear();
            m_IsolatedHealQueue.Clear();
            m_IsolatedHealInQueue.Clear();
            m_IsolatedHealAttempts.Clear();
            m_PendingFinalizeBuilding = Entity.Null;
            m_UndoAccessPassesRemaining = 0;
        }

        // =========================================================================
        // Graph traversal helpers (cycle-guarded across SubObjects & Upgrades)
        // =========================================================================

        internal void MarkBuildingExternalHookup(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity root,
            bool includeUpgrades,
            bool includeInternalEdges,
            bool skipInternallyWiredLocalNodes,
            List<Entity> localConnectNodes,
            HashSet<Entity> localConnectSet,
            List<Entity> directStreets,
            HashSet<Entity> directStreetSet,
            HashSet<Entity> visited = null)
        {
            visited ??= new HashSet<Entity>();
            if (!IsLive(root) || !visited.Add(root))
            {
                return;
            }

            MarkUpdated(ecb, marked, root);

            if (EntityManager.HasComponent<Game.Buildings.Building>(root))
            {
                Entity roadEdge = EntityManager.GetComponentData<Game.Buildings.Building>(root).m_RoadEdge;
                if (IsLive(roadEdge) && EntityManager.HasComponent<Edge>(roadEdge) &&
                    !IsOwnedInternalNet(roadEdge) && directStreetSet.Add(roadEdge))
                {
                    directStreets.Add(roadEdge);
                }
            }

            MarkDirectSpawnLocationsUpdated(ecb, marked, root);

            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity subNet = subNets[i].m_SubNet;
                    if (!IsLive(subNet)) continue;

                    if (EntityManager.HasComponent<Edge>(subNet))
                    {
                        if (includeInternalEdges || !IsOwnedInternalNet(subNet))
                        {
                            MarkUpdated(ecb, marked, subNet);
                        }
                        Edge edge = EntityManager.GetComponentData<Edge>(subNet);
                        CollectAndMarkSubNode(ecb, marked, edge.m_Start, skipInternallyWiredLocalNodes, localConnectNodes, localConnectSet);
                        CollectAndMarkSubNode(ecb, marked, edge.m_End, skipInternallyWiredLocalNodes, localConnectNodes, localConnectSet);
                    }
                    else if (EntityManager.HasComponent<Game.Net.Node>(subNet))
                    {
                        CollectAndMarkSubNode(ecb, marked, subNet, skipInternallyWiredLocalNodes, localConnectNodes, localConnectSet);
                    }
                }
            }

            if (EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    Entity subObj = subObjs[i].m_SubObject;
                    if (subObj != root && IsLive(subObj))
                    {
                        MarkBuildingExternalHookup(
                            ecb, marked, subObj, includeUpgrades: false, includeInternalEdges,
                            skipInternallyWiredLocalNodes,
                            localConnectNodes, localConnectSet, directStreets, directStreetSet, visited);
                    }
                }
            }

            if (includeUpgrades && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (IsLive(upg))
                    {
                        MarkBuildingExternalHookup(
                            ecb, marked, upg, includeUpgrades: false, includeInternalEdges,
                            skipInternallyWiredLocalNodes,
                            localConnectNodes, localConnectSet, directStreets, directStreetSet, visited);
                    }
                }
            }
        }

        private bool HasLiveInternalMiddleEdge(Entity node)
        {
            if (!EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return false;
            }
            var ceBuf = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < ceBuf.Length; i++)
            {
                Entity ce = ceBuf[i].m_Edge;
                if (!IsLive(ce) || !EntityManager.HasComponent<Edge>(ce) || !IsOwnedInternalNet(ce))
                {
                    continue;
                }
                Edge ceComp = EntityManager.GetComponentData<Edge>(ce);
                if (ceComp.m_Start != node && ceComp.m_End != node)
                {
                    return true;
                }
            }
            return false;
        }

        private void CollectAndMarkSubNode(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity node,
            bool skipInternallyWiredLocalNodes,
            List<Entity> localConnectNodes,
            HashSet<Entity> localConnectSet)
        {
            if (!IsLive(node) || !EntityManager.HasComponent<Game.Net.Node>(node))
            {
                return;
            }

            bool hasLocalConnect = EntityManager.HasComponent<Game.Net.LocalConnect>(node);
            if (hasLocalConnect && skipInternallyWiredLocalNodes &&
                IsOwnedInternalNet(node) && HasLiveInternalMiddleEdge(node))
            {
                return;
            }

            if (hasLocalConnect && localConnectSet.Add(node))
            {
                localConnectNodes.Add(node);
            }

            if (hasLocalConnect || !IsOwnedInternalNet(node))
            {
                MarkUpdated(ecb, marked, node);
            }
        }

        internal void MarkBuildingSubAreasAndSubObjectsUpdated(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity root,
            bool includeUpgrades,
            bool includeSubObjects,
            HashSet<Entity> visited = null)
        {
            visited ??= new HashSet<Entity>();
            if (!IsLive(root) || !visited.Add(root))
            {
                return;
            }

            if (EntityManager.HasBuffer<Game.Areas.SubArea>(root))
            {
                var subAreas = EntityManager.GetBuffer<Game.Areas.SubArea>(root, true);
                for (int i = 0; i < subAreas.Length; i++)
                {
                    MarkUpdated(ecb, marked, subAreas[i].m_Area);
                }
            }

            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity subNet = subNets[i].m_SubNet;
                    if (!IsLive(subNet)) continue;

                    if (EntityManager.HasComponent<Edge>(subNet))
                    {
                        Edge edge = EntityManager.GetComponentData<Edge>(subNet);
                        TryMarkNonLocalConnectInternalNodeUpdated(ecb, marked, edge.m_Start);
                        TryMarkNonLocalConnectInternalNodeUpdated(ecb, marked, edge.m_End);
                    }
                    else
                    {
                        TryMarkNonLocalConnectInternalNodeUpdated(ecb, marked, subNet);
                    }
                }
            }

            if (includeSubObjects && EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    Entity subObj = subObjs[i].m_SubObject;
                    if (subObj == root || !IsLive(subObj))
                    {
                        continue;
                    }

                    if (EntityManager.HasBuffer<Game.Net.SubLane>(subObj) ||
                        EntityManager.HasComponent<Game.Objects.SpawnLocation>(subObj) ||
                        EntityManager.HasBuffer<Game.Areas.SubArea>(subObj))
                    {
                        MarkUpdated(ecb, marked, subObj);
                    }
                    MarkBuildingSubAreasAndSubObjectsUpdated(
                        ecb, marked, subObj, includeUpgrades: false, includeSubObjects: true, visited);
                }
            }

            if (includeUpgrades && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (IsLive(upg))
                    {
                        MarkUpdated(ecb, marked, upg);
                        MarkBuildingSubAreasAndSubObjectsUpdated(
                            ecb, marked, upg, includeUpgrades: false, includeSubObjects, visited);
                    }
                }
            }
        }

        private void TryMarkNonLocalConnectInternalNodeUpdated(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity node)
        {
            if (IsLive(node) &&
                EntityManager.HasComponent<Game.Net.Node>(node) &&
                !EntityManager.HasComponent<Edge>(node) &&
                IsOwnedInternalNet(node) &&
                EntityManager.HasBuffer<Game.Net.SubLane>(node) &&
                !EntityManager.HasComponent<Game.Net.LocalConnect>(node))
            {
                MarkUpdated(ecb, marked, node);
            }
        }

        private void MarkBuildingInternalSubNetEdgesUpdated(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity root,
            bool includeUpgrades,
            HashSet<Entity> visited = null)
        {
            visited ??= new HashSet<Entity>();
            if (!IsLive(root) || !visited.Add(root))
            {
                return;
            }

            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity subNet = subNets[i].m_SubNet;
                    if (IsLive(subNet) && EntityManager.HasComponent<Edge>(subNet) && IsOwnedInternalNet(subNet))
                    {
                        MarkUpdated(ecb, marked, subNet);
                    }
                }
            }

            if (EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    Entity subObj = subObjs[i].m_SubObject;
                    if (subObj != root && IsLive(subObj))
                    {
                        MarkBuildingInternalSubNetEdgesUpdated(ecb, marked, subObj, includeUpgrades: false, visited);
                    }
                }
            }

            if (includeUpgrades && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (IsLive(upg))
                    {
                        MarkBuildingInternalSubNetEdgesUpdated(ecb, marked, upg, includeUpgrades: false, visited);
                    }
                }
            }
        }

        private void MarkDirectSpawnLocationsUpdated(EntityCommandBuffer ecb, HashSet<Entity> marked, Entity root)
        {
            if (EntityManager.HasComponent<Game.Objects.SpawnLocation>(root))
            {
                MarkUpdated(ecb, marked, root);
            }
            if (EntityManager.HasBuffer<Game.Buildings.SpawnLocationElement>(root))
            {
                var spawns = EntityManager.GetBuffer<Game.Buildings.SpawnLocationElement>(root, true);
                for (int i = 0; i < spawns.Length; i++)
                {
                    MarkUpdated(ecb, marked, spawns[i].m_SpawnLocation);
                }
            }
        }

        private void MarkRecursiveSpawnLocationsUpdated(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity root,
            bool includeUpgrades,
            HashSet<Entity> visited = null)
        {
            visited ??= new HashSet<Entity>();
            if (!IsLive(root) || !visited.Add(root))
            {
                return;
            }

            MarkDirectSpawnLocationsUpdated(ecb, marked, root);

            if (EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    Entity subObj = subObjs[i].m_SubObject;
                    if (subObj != root && IsLive(subObj))
                    {
                        MarkRecursiveSpawnLocationsUpdated(ecb, marked, subObj, includeUpgrades: false, visited);
                    }
                }
            }

            if (includeUpgrades && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (IsLive(upg))
                    {
                        MarkRecursiveSpawnLocationsUpdated(ecb, marked, upg, includeUpgrades: false, visited);
                    }
                }
            }
        }

        // =========================================================================
        // Standalone street & pathway search / matching
        // =========================================================================

        private void CollectStandaloneEdgesInAabb(
            Game.Net.SearchSystem netSearch,
            float minX, float maxX, float minZ, float maxZ,
            List<Entity> results,
            HashSet<Entity> seen)
        {
            var raw = new List<Entity>(64);
            bool acquired = false;
            try
            {
                var tree = netSearch.GetNetSearchTree(true, out JobHandle deps);
                acquired = true;
                deps.Complete();
                var iter = new AabbEntityCollectIterator
                {
                    MinX = minX,
                    MaxX = maxX,
                    MinZ = minZ,
                    MaxZ = maxZ,
                    Results = raw,
                };
                tree.Iterate(ref iter);
            }
            finally
            {
                if (acquired) netSearch.AddNetSearchTreeReader(default(JobHandle));
            }

            for (int i = 0; i < raw.Count; i++)
            {
                Entity item = raw[i];
                if (!IsLive(item)) continue;
                if (EntityManager.HasComponent<Edge>(item))
                {
                    if (!IsOwnedInternalNet(item) && seen.Add(item))
                    {
                        results.Add(item);
                    }
                }
                else if (EntityManager.HasComponent<Game.Net.Node>(item) && EntityManager.HasBuffer<ConnectedEdge>(item))
                {
                    var ce = EntityManager.GetBuffer<ConnectedEdge>(item, true);
                    for (int k = 0; k < ce.Length; k++)
                    {
                        Entity adj = ce[k].m_Edge;
                        if (IsLive(adj) && EntityManager.HasComponent<Edge>(adj) && !IsOwnedInternalNet(adj) && seen.Add(adj))
                        {
                            results.Add(adj);
                        }
                    }
                }
            }
        }

        private void ExpandStandaloneEdgesAroundBuildings(
            Game.Net.SearchSystem netSearch,
            float baseMinX, float baseMaxX, float baseMinZ, float baseMaxZ,
            List<Entity> localConnectNodes,
            List<RestoredBuildingEntry> buildingEntries,
            List<Entity> candidateEdges,
            HashSet<Entity> candidateEdgeSet)
        {
            bool overflow = false;
            float ovMinX = float.MaxValue, ovMaxX = float.MinValue;
            float ovMinZ = float.MaxValue, ovMaxZ = float.MinValue;
            const float pad = 32f;

            void CheckPoint(float x, float z)
            {
                if (x - pad < baseMinX || x + pad > baseMaxX || z - pad < baseMinZ || z + pad > baseMaxZ)
                {
                    overflow = true;
                    if (x - pad < ovMinX) ovMinX = x - pad;
                    if (x + pad > ovMaxX) ovMaxX = x + pad;
                    if (z - pad < ovMinZ) ovMinZ = z - pad;
                    if (z + pad > ovMaxZ) ovMaxZ = z + pad;
                }
            }

            for (int i = 0; i < localConnectNodes.Count; i++)
            {
                if (EntityManager.HasComponent<Game.Net.Node>(localConnectNodes[i]))
                {
                    float3 p = EntityManager.GetComponentData<Game.Net.Node>(localConnectNodes[i]).m_Position;
                    CheckPoint(p.x, p.z);
                }
            }
            for (int i = 0; i < buildingEntries.Count; i++)
            {
                Bounds3 b = buildingEntries[i].Bounds;
                CheckPoint(b.min.x, b.min.z);
                CheckPoint(b.max.x, b.max.z);
            }

            if (overflow)
            {
                CollectStandaloneEdgesInAabb(netSearch, ovMinX, ovMaxX, ovMinZ, ovMaxZ, candidateEdges, candidateEdgeSet);
            }
        }

        private void CollectBuildingInternalSubNetEdges(
            Entity root,
            bool includeUpgrades,
            List<Entity> edges,
            HashSet<Entity> seen,
            HashSet<Entity> visited = null)
        {
            visited ??= new HashSet<Entity>();
            if (!IsLive(root) || !visited.Add(root)) return;

            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity subNet = subNets[i].m_SubNet;
                    if (IsLive(subNet) && EntityManager.HasComponent<Edge>(subNet) &&
                        IsOwnedInternalNet(subNet) && seen.Add(subNet))
                    {
                        edges.Add(subNet);
                    }
                }
            }

            if (EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    Entity subObj = subObjs[i].m_SubObject;
                    if (subObj != root && IsLive(subObj))
                    {
                        CollectBuildingInternalSubNetEdges(subObj, includeUpgrades: false, edges, seen, visited);
                    }
                }
            }

            if (includeUpgrades && EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (IsLive(upg))
                    {
                        CollectBuildingInternalSubNetEdges(upg, includeUpgrades: false, edges, seen, visited);
                    }
                }
            }
        }

        private struct WireEdgeCandidate
        {
            public Entity Entity;
            public Edge Edge;
            public Bezier4x3 Bezier;
            public NetData NetData;
            public NetGeometryData Geo;
            public bool IsStandalone;
            public bool IsZoneable;
            public float HalfWidth;
            public float StartRoundaboutRadius;
            public float3 StartRoundaboutPos;
            public float EndRoundaboutRadius;
            public float3 EndRoundaboutPos;
            public Bounds3 Bounds;
        }

        /// <summary>
        /// Mirrors <c>Game.Tools.GenerateEdgesSystem.FindNodeConnections</c> for permanent restores:
        /// uses a 32m spatial grid over candidate edges, wires ALL matching edges within each
        /// <c>LocalConnect</c> node's search radius (so vanilla <c>Game.Net.ReferencesSystem.RationalizeConnectedNodesJob</c>
        /// runs <c>AllowConnection</c> + <c>ChooseBest</c> across all adjacent streets without dropping
        /// corner-building frontage roads), appends missing <c>ConnectedNode(node, t)</c> entries in one
        /// batched pass per edge, and marks affected edges/nodes <c>Updated</c>.
        /// </summary>
        internal int WireLocalConnectNodesIntoEdges(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            List<Entity> localConnectNodes,
            List<Entity> targetEdges,
            bool externalOnly = true,
            bool onlyDisconnectedNodes = false)
        {
            if (localConnectNodes == null || localConnectNodes.Count == 0 ||
                targetEdges == null || targetEdges.Count == 0)
            {
                return 0;
            }

            var edgeCandidates = new List<WireEdgeCandidate>(targetEdges.Count);
            var edgeGrid = new Dictionary<long, List<int>>();
            var seenEdges = new HashSet<Entity>(targetEdges.Count);
            for (int i = 0; i < targetEdges.Count; i++)
            {
                Entity edgeEntity = targetEdges[i];
                if (!seenEdges.Add(edgeEntity) || !IsLive(edgeEntity) ||
                    !EntityManager.HasComponent<Edge>(edgeEntity) ||
                    !EntityManager.HasComponent<Curve>(edgeEntity) ||
                    !EntityManager.HasComponent<PrefabRef>(edgeEntity) ||
                    !EntityManager.HasBuffer<Game.Net.ConnectedNode>(edgeEntity))
                {
                    continue;
                }

                bool edgeIsStandalone = !IsOwnedInternalNet(edgeEntity);
                if (externalOnly && !edgeIsStandalone)
                {
                    continue;
                }

                Entity edgePrefab = EntityManager.GetComponentData<PrefabRef>(edgeEntity).m_Prefab;
                if (edgePrefab == Entity.Null || !EntityManager.Exists(edgePrefab) ||
                    !EntityManager.HasComponent<NetData>(edgePrefab) ||
                    !EntityManager.HasComponent<NetGeometryData>(edgePrefab))
                {
                    continue;
                }

                NetData edgeNetData = EntityManager.GetComponentData<NetData>(edgePrefab);
                NetGeometryData edgeGeo = EntityManager.GetComponentData<NetGeometryData>(edgePrefab);
                if (edgeNetData.m_ConnectLayers == Layer.None || edgeNetData.m_LocalConnectLayers == Layer.None)
                {
                    continue;
                }

                Edge edgeComp = EntityManager.GetComponentData<Edge>(edgeEntity);
                Bezier4x3 bezier = EntityManager.GetComponentData<Curve>(edgeEntity).m_Bezier;
                bool edgeIsZoneable = EntityManager.HasComponent<RoadData>(edgePrefab) &&
                    (EntityManager.GetComponentData<RoadData>(edgePrefab).m_Flags & Game.Prefabs.RoadFlags.EnableZoning) != 0;
                float edgeHalfWidth = edgeGeo.m_DefaultWidth * 0.5f;

                float startRadius = 0f;
                float3 startPos = default;
                if (IsLive(edgeComp.m_Start) && EntityManager.HasComponent<Roundabout>(edgeComp.m_Start) &&
                    EntityManager.HasComponent<Game.Net.Node>(edgeComp.m_Start))
                {
                    startRadius = EntityManager.GetComponentData<Roundabout>(edgeComp.m_Start).m_Radius;
                    startPos = EntityManager.GetComponentData<Game.Net.Node>(edgeComp.m_Start).m_Position;
                }

                float endRadius = 0f;
                float3 endPos = default;
                if (IsLive(edgeComp.m_End) && EntityManager.HasComponent<Roundabout>(edgeComp.m_End) &&
                    EntityManager.HasComponent<Game.Net.Node>(edgeComp.m_End))
                {
                    endRadius = EntityManager.GetComponentData<Roundabout>(edgeComp.m_End).m_Radius;
                    endPos = EntityManager.GetComponentData<Game.Net.Node>(edgeComp.m_End).m_Position;
                }

                float coarsePad = edgeHalfWidth + math.select(0f, 8f, edgeIsStandalone && edgeIsZoneable);
                Bounds3 bounds = MathUtils.Expand(MathUtils.Bounds(bezier), coarsePad);
                if (startRadius > 0f) bounds |= new Bounds3(startPos - startRadius, startPos + startRadius);
                if (endRadius > 0f) bounds |= new Bounds3(endPos - endRadius, endPos + endRadius);

                int candIdx = edgeCandidates.Count;
                edgeCandidates.Add(new WireEdgeCandidate
                {
                    Entity = edgeEntity,
                    Edge = edgeComp,
                    Bezier = bezier,
                    NetData = edgeNetData,
                    Geo = edgeGeo,
                    IsStandalone = edgeIsStandalone,
                    IsZoneable = edgeIsZoneable,
                    HalfWidth = edgeHalfWidth,
                    StartRoundaboutRadius = startRadius,
                    StartRoundaboutPos = startPos,
                    EndRoundaboutRadius = endRadius,
                    EndRoundaboutPos = endPos,
                    Bounds = bounds,
                });
                IndexBoundsInLocalGrid(edgeGrid, bounds, candIdx);
            }

            if (edgeCandidates.Count == 0) return 0;

            var additionsByEdge = new Dictionary<int, List<Game.Net.ConnectedNode>>();
            var testedEdges = new HashSet<int>();
            for (int j = 0; j < localConnectNodes.Count; j++)
            {
                Entity node = localConnectNodes[j];
                if (!IsLive(node) || !EntityManager.HasComponent<Game.Net.Node>(node) ||
                    !EntityManager.HasComponent<Game.Net.LocalConnect>(node) ||
                    !EntityManager.HasComponent<PrefabRef>(node))
                {
                    continue;
                }

                if (onlyDisconnectedNodes && EntityManager.HasBuffer<ConnectedEdge>(node))
                {
                    var ce = EntityManager.GetBuffer<ConnectedEdge>(node, true);
                    if (ce.Length >= 2) continue;
                }

                Entity nodePrefab = EntityManager.GetComponentData<PrefabRef>(node).m_Prefab;
                if (nodePrefab == Entity.Null || !EntityManager.Exists(nodePrefab) ||
                    !EntityManager.HasComponent<LocalConnectData>(nodePrefab) ||
                    !EntityManager.HasComponent<NetData>(nodePrefab) ||
                    !EntityManager.HasComponent<NetGeometryData>(nodePrefab))
                {
                    continue;
                }

                LocalConnectData lcData = EntityManager.GetComponentData<LocalConnectData>(nodePrefab);
                NetData nodeNetData = EntityManager.GetComponentData<NetData>(nodePrefab);
                NetGeometryData nodeGeo = EntityManager.GetComponentData<NetGeometryData>(nodePrefab);
                float3 nodePos = EntityManager.GetComponentData<Game.Net.Node>(node).m_Position;
                float nodeRadius = math.max(0f, nodeGeo.m_DefaultWidth * 0.5f + lcData.m_SearchDistance);
                bool nodeIsStandalone = !IsOwnedInternalNet(node) ||
                    lcData.m_SearchDistance == 0f ||
                    (nodeGeo.m_Flags & GeometryFlags.SubOwner) != 0;

                Bounds3 nodeBounds = new Bounds3(nodePos - nodeRadius, nodePos + nodeRadius);
                nodeBounds.y = nodePos.y + lcData.m_HeightRange;

                testedEdges.Clear();
                int minGx = LocalCellCoord(nodeBounds.min.x);
                int maxGx = LocalCellCoord(nodeBounds.max.x);
                int minGz = LocalCellCoord(nodeBounds.min.z);
                int maxGz = LocalCellCoord(nodeBounds.max.z);

                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    for (int gz = minGz; gz <= maxGz; gz++)
                    {
                        if (!edgeGrid.TryGetValue(CellKey(gx, gz), out List<int> bucket)) continue;
                        for (int b = 0; b < bucket.Count; b++)
                        {
                            int i = bucket[b];
                            if (!testedEdges.Add(i)) continue;

                            WireEdgeCandidate cand = edgeCandidates[i];
                            if (node == cand.Edge.m_Start || node == cand.Edge.m_End) continue;
                            if ((lcData.m_Layers & cand.NetData.m_ConnectLayers) == 0 ||
                                (nodeNetData.m_ConnectLayers & cand.NetData.m_LocalConnectLayers) == 0)
                            {
                                continue;
                            }
                            if (!MathUtils.Intersect(cand.Bounds, nodeBounds)) continue;

                            float t;
                            float dist;
                            if ((cand.Geo.m_Flags & GeometryFlags.NoEdgeConnection) != 0)
                            {
                                float d0 = math.distance(cand.Bezier.a.xz, nodePos.xz);
                                float d1 = math.distance(cand.Bezier.d.xz, nodePos.xz);
                                dist = math.select(d0, d1, d1 < d0);
                                t = math.select(0f, 1f, d1 < d0);
                            }
                            else
                            {
                                dist = MathUtils.Distance(cand.Bezier.xz, nodePos.xz, out t);
                            }

                            dist -= cand.HalfWidth;
                            if (cand.StartRoundaboutRadius > 0f)
                            {
                                float dr = math.distance(cand.StartRoundaboutPos.xz, nodePos.xz) - cand.StartRoundaboutRadius;
                                if (dr < dist) { dist = dr; t = 0f; }
                            }
                            if (cand.EndRoundaboutRadius > 0f)
                            {
                                float dr = math.distance(cand.EndRoundaboutPos.xz, nodePos.xz) - cand.EndRoundaboutRadius;
                                if (dr < dist) { dist = dr; t = 1f; }
                            }

                            if (!nodeIsStandalone && cand.IsStandalone && cand.IsZoneable)
                            {
                                dist -= 8f;
                            }

                            if (dist > nodeRadius) continue;

                            float heightDelta = MathUtils.Position(cand.Bezier, t).y - nodePos.y;
                            if (!MathUtils.Intersect(lcData.m_HeightRange, heightDelta)) continue;

                            if (!additionsByEdge.TryGetValue(i, out List<Game.Net.ConnectedNode> list))
                            {
                                list = new List<Game.Net.ConnectedNode>(4);
                                additionsByEdge[i] = list;
                            }
                            list.Add(new Game.Net.ConnectedNode { m_Node = node, m_CurvePosition = t });
                        }
                    }
                }
            }

            int wired = 0;
            foreach (var kv in additionsByEdge)
            {
                WireEdgeCandidate cand = edgeCandidates[kv.Key];
                DynamicBuffer<Game.Net.ConnectedNode> buf = EntityManager.GetBuffer<Game.Net.ConnectedNode>(cand.Entity, false);
                bool edgeModified = false;
                List<Game.Net.ConnectedNode> pending = kv.Value;

                for (int p = 0; p < pending.Count; p++)
                {
                    Entity node = pending[p].m_Node;
                    bool exists = false;
                    for (int k = 0; k < buf.Length; k++)
                    {
                        if (buf[k].m_Node == node) { exists = true; break; }
                    }
                    if (!exists)
                    {
                        buf.Add(pending[p]);
                        edgeModified = true;
                        wired++;
                        MarkUpdated(ecb, marked, node);
                    }
                }

                if (edgeModified)
                {
                    MarkUpdated(ecb, marked, cand.Entity);
                    MarkUpdated(ecb, marked, cand.Edge.m_Start);
                    MarkUpdated(ecb, marked, cand.Edge.m_End);
                }
            }

            return wired;
        }

        private struct LocalNodeQueryInfo
        {
            public Entity Entity;
            public float3 Position;
            public LocalConnectData LcData;
            public NetData NetData;
        }

        private int MarkAdjacentStandaloneStreetsUpdated(
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            List<Entity> directStreets,
            List<Entity> localConnectNodes,
            List<RestoredBuildingEntry> buildingEntries,
            List<Entity> candidateEdges)
        {
            int refreshed = 0;

            for (int i = 0; i < directStreets.Count; i++)
            {
                Entity street = directStreets[i];
                if (!IsLive(street) || !EntityManager.HasComponent<Edge>(street) || IsOwnedInternalNet(street))
                {
                    continue;
                }
                Edge edgeComp = EntityManager.GetComponentData<Edge>(street);
                bool isNew = !marked.Contains(street);
                MarkUpdated(ecb, marked, street);
                MarkUpdated(ecb, marked, edgeComp.m_Start);
                MarkUpdated(ecb, marked, edgeComp.m_End);
                if (isNew) refreshed++;
            }

            if (candidateEdges.Count == 0 || (localConnectNodes.Count == 0 && buildingEntries.Count == 0))
            {
                return refreshed;
            }

            // Pre-read and spatially index LocalConnect nodes and restored building bounds to avoid O(E * (N + B)).
            var nodeInfos = new List<LocalNodeQueryInfo>(localConnectNodes.Count);
            var nodeGrid = new Dictionary<long, List<int>>();
            for (int j = 0; j < localConnectNodes.Count; j++)
            {
                Entity n = localConnectNodes[j];
                if (!IsLive(n) || !EntityManager.HasComponent<Game.Net.Node>(n) || !EntityManager.HasComponent<PrefabRef>(n))
                {
                    continue;
                }
                Entity nPrefab = EntityManager.GetComponentData<PrefabRef>(n).m_Prefab;
                if (nPrefab == Entity.Null || !EntityManager.Exists(nPrefab) ||
                    !EntityManager.HasComponent<LocalConnectData>(nPrefab) ||
                    !EntityManager.HasComponent<NetData>(nPrefab))
                {
                    continue;
                }
                LocalConnectData lcData = EntityManager.GetComponentData<LocalConnectData>(nPrefab);
                NetData nNetData = EntityManager.GetComponentData<NetData>(nPrefab);
                float3 np = EntityManager.GetComponentData<Game.Net.Node>(n).m_Position;
                int infoIdx = nodeInfos.Count;
                nodeInfos.Add(new LocalNodeQueryInfo
                {
                    Entity = n,
                    Position = np,
                    LcData = lcData,
                    NetData = nNetData,
                });
                float nodePad = math.max(8f, lcData.m_SearchDistance);
                IndexBoundsInLocalGrid(nodeGrid, new Bounds3(np, np), infoIdx, nodePad);
            }

            var buildingGrid = new Dictionary<long, List<int>>();
            for (int b = 0; b < buildingEntries.Count; b++)
            {
                IndexBoundsInLocalGrid(buildingGrid, buildingEntries[b].Bounds, b, UndoRefreshLogic.RoadNeighborCenterRadius);
            }

            var testedNodes = new HashSet<int>();
            var testedBuildings = new HashSet<int>();

            for (int i = 0; i < candidateEdges.Count; i++)
            {
                Entity e = candidateEdges[i];
                if (marked.Contains(e) || !IsLive(e) || !EntityManager.HasComponent<Edge>(e) ||
                    !EntityManager.HasComponent<Curve>(e) || !EntityManager.HasComponent<PrefabRef>(e) ||
                    IsOwnedInternalNet(e))
                {
                    continue;
                }

                Entity prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                if (prefab == Entity.Null || !EntityManager.Exists(prefab) ||
                    !EntityManager.HasComponent<NetData>(prefab) ||
                    !EntityManager.HasComponent<NetGeometryData>(prefab))
                {
                    continue;
                }

                NetData netData = EntityManager.GetComponentData<NetData>(prefab);
                NetGeometryData netGeo = EntityManager.GetComponentData<NetGeometryData>(prefab);
                bool isRoad = EntityManager.HasComponent<RoadData>(prefab);
                bool isPathway = !isRoad && (netData.m_ConnectLayers & Layer.Pathway) != 0;
                if (!isRoad && !isPathway && !EntityManager.HasBuffer<Game.Net.ConnectedNode>(e))
                {
                    continue;
                }

                Edge edgeComp = EntityManager.GetComponentData<Edge>(e);
                Bezier4x3 bezier = EntityManager.GetComponentData<Curve>(e).m_Bezier;
                Bounds3 curveBounds = MathUtils.Bounds(bezier);
                bool matched = false;

                // Match against spatially indexed building LocalConnect nodes
                if (nodeGrid.Count > 0)
                {
                    float expand = netGeo.m_DefaultWidth * 0.5f + UndoRefreshLogic.ZoneableLocalConnectMargin;
                    Bounds3 expandedEdgeBounds = MathUtils.Expand(curveBounds, new float3(expand));
                    testedNodes.Clear();
                    int minGx = LocalCellCoord(expandedEdgeBounds.min.x);
                    int maxGx = LocalCellCoord(expandedEdgeBounds.max.x);
                    int minGz = LocalCellCoord(expandedEdgeBounds.min.z);
                    int maxGz = LocalCellCoord(expandedEdgeBounds.max.z);
                    for (int gx = minGx; gx <= maxGx && !matched; gx++)
                    {
                        for (int gz = minGz; gz <= maxGz && !matched; gz++)
                        {
                            if (!nodeGrid.TryGetValue(CellKey(gx, gz), out List<int> bucket)) continue;
                            for (int k = 0; k < bucket.Count && !matched; k++)
                            {
                                int infoIdx = bucket[k];
                                if (!testedNodes.Add(infoIdx)) continue;
                                LocalNodeQueryInfo info = nodeInfos[infoIdx];
                                if (edgeComp.m_Start == info.Entity || edgeComp.m_End == info.Entity) continue;
                                if (((int)info.LcData.m_Layers & (int)netData.m_ConnectLayers) == 0 ||
                                    ((int)info.NetData.m_ConnectLayers & (int)netData.m_LocalConnectLayers) == 0)
                                {
                                    continue;
                                }
                                float3 np = info.Position;
                                if (np.x < expandedEdgeBounds.min.x - info.LcData.m_SearchDistance ||
                                    np.x > expandedEdgeBounds.max.x + info.LcData.m_SearchDistance ||
                                    np.z < expandedEdgeBounds.min.z - info.LcData.m_SearchDistance ||
                                    np.z > expandedEdgeBounds.max.z + info.LcData.m_SearchDistance)
                                {
                                    continue;
                                }
                                float distXZ = MathUtils.Distance(bezier.xz, np.xz, out float t);
                                float diffY = MathUtils.Position(bezier, t).y - np.y;
                                if (distXZ <= expand + math.max(8f, info.LcData.m_SearchDistance) &&
                                    diffY >= info.LcData.m_HeightRange.min - 4f && diffY <= info.LcData.m_HeightRange.max + 4f)
                                {
                                    matched = true;
                                }
                            }
                        }
                    }
                }

                // Match against spatially indexed restored building bounds (roads & pathways)
                if (!matched && (isRoad || isPathway) && buildingGrid.Count > 0)
                {
                    float pad = isRoad ? UndoRefreshLogic.RoadNeighborCenterRadius : UndoRefreshLogic.PathwayNeighborLotMargin;
                    testedBuildings.Clear();
                    int minGx = LocalCellCoord(curveBounds.min.x);
                    int maxGx = LocalCellCoord(curveBounds.max.x);
                    int minGz = LocalCellCoord(curveBounds.min.z);
                    int maxGz = LocalCellCoord(curveBounds.max.z);
                    for (int gx = minGx; gx <= maxGx && !matched; gx++)
                    {
                        for (int gz = minGz; gz <= maxGz && !matched; gz++)
                        {
                            if (!buildingGrid.TryGetValue(CellKey(gx, gz), out List<int> bucket)) continue;
                            for (int k = 0; k < bucket.Count && !matched; k++)
                            {
                                int b = bucket[k];
                                if (!testedBuildings.Add(b)) continue;
                                RestoredBuildingEntry rb = buildingEntries[b];
                                if (!UndoRefreshLogic.BoundsOverlapXZ(
                                        rb.Bounds.min.x, rb.Bounds.max.x, rb.Bounds.min.z, rb.Bounds.max.z,
                                        curveBounds.min.x, curveBounds.max.x, curveBounds.min.z, curveBounds.max.z, pad))
                                {
                                    continue;
                                }
                                float centerDist = MathUtils.Distance(bezier.xz, rb.Position.xz, out float tCenter);
                                float3 closest = MathUtils.Position(bezier, tCenter);
                                float2 clamped = math.clamp(closest.xz, rb.Bounds.min.xz, rb.Bounds.max.xz);
                                float boundsDist = MathUtils.Distance(bezier.xz, clamped, out _);
                                float diffY = closest.y - rb.Position.y;
                                matched = isRoad
                                    ? UndoRefreshLogic.IsRestoredBuildingRoadCandidate(centerDist, boundsDist, rb.HasNoRoadEdge, diffY)
                                    : UndoRefreshLogic.IsRestoredBuildingPathwayCandidate(boundsDist, diffY);
                            }
                        }
                    }
                }

                if (matched)
                {
                    MarkUpdated(ecb, marked, e);
                    MarkUpdated(ecb, marked, edgeComp.m_Start);
                    MarkUpdated(ecb, marked, edgeComp.m_End);
                    refreshed++;
                }
            }

            return refreshed;
        }

        private static void IndexCurveCells(Dictionary<long, List<int>> grid, Bounds3 bounds, int index)
        {
            int minX = (int)math.floor((bounds.min.x - UndoRefreshLogic.RoadNeighborCenterRadius) / UndoRoadGridCellSize);
            int maxX = (int)math.floor((bounds.max.x + UndoRefreshLogic.RoadNeighborCenterRadius) / UndoRoadGridCellSize);
            int minZ = (int)math.floor((bounds.min.z - UndoRefreshLogic.RoadNeighborCenterRadius) / UndoRoadGridCellSize);
            int maxZ = (int)math.floor((bounds.max.z + UndoRefreshLogic.RoadNeighborCenterRadius) / UndoRoadGridCellSize);
            for (int gx = minX; gx <= maxX; gx++)
            {
                for (int gz = minZ; gz <= maxZ; gz++)
                {
                    long key = CellKey(gx, gz);
                    if (!grid.TryGetValue(key, out List<int> bucket))
                    {
                        bucket = new List<int>(4);
                        grid[key] = bucket;
                    }
                    bucket.Add(index);
                }
            }
        }

        private bool IsBuildingNearAnyRestoredRoad(
            Entity entity,
            bool isBuilding,
            float3 pos,
            Bounds3 bounds,
            List<RestoredRoadCurve> roadCurves,
            Dictionary<long, List<int>> grid,
            HashSet<int> tested)
        {
            bool hasNoRoad = isBuilding && !HasLiveBuildingRoad(entity);
            int minX = (int)math.floor(bounds.min.x / UndoRoadGridCellSize);
            int maxX = (int)math.floor(bounds.max.x / UndoRoadGridCellSize);
            int minZ = (int)math.floor(bounds.min.z / UndoRoadGridCellSize);
            int maxZ = (int)math.floor(bounds.max.z / UndoRoadGridCellSize);
            tested.Clear();
            for (int gx = minX; gx <= maxX; gx++)
            {
                for (int gz = minZ; gz <= maxZ; gz++)
                {
                    if (!grid.TryGetValue(CellKey(gx, gz), out List<int> bucket)) continue;
                    for (int r = 0; r < bucket.Count; r++)
                    {
                        int idx = bucket[r];
                        if (!tested.Add(idx)) continue;
                        RestoredRoadCurve rc = roadCurves[idx];
                        if (!UndoRefreshLogic.BoundsOverlapXZ(
                                bounds.min.x, bounds.max.x, bounds.min.z, bounds.max.z,
                                rc.Bounds.min.x, rc.Bounds.max.x, rc.Bounds.min.z, rc.Bounds.max.z,
                                UndoRefreshLogic.RoadNeighborCenterRadius))
                        {
                            continue;
                        }
                        float centerDist = MathUtils.Distance(rc.Curve.xz, pos.xz, out float tCenter);
                        float3 closest = MathUtils.Position(rc.Curve, tCenter);
                        float2 clamped = math.clamp(closest.xz, bounds.min.xz, bounds.max.xz);
                        float boundsDist = MathUtils.Distance(rc.Curve.xz, clamped, out _);
                        if (UndoRefreshLogic.IsBuildingAdjacentToRoad(centerDist, boundsDist, hasNoRoad))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        // =========================================================================
        // Status & warning checks + diagnostics
        // =========================================================================

        private bool HasLiveBuildingRoad(Entity building)
        {
            if (!EntityManager.HasComponent<Game.Buildings.Building>(building)) return false;
            Entity road = EntityManager.GetComponentData<Game.Buildings.Building>(building).m_RoadEdge;
            return IsLive(road);
        }

        private bool HasAnyUnlinkedSpawnLocation(Entity root, HashSet<Entity> visited = null)
        {
            visited ??= new HashSet<Entity>();
            if (!IsLive(root) || !visited.Add(root)) return false;

            if (EntityManager.HasComponent<Game.Objects.SpawnLocation>(root) &&
                EntityManager.GetComponentData<Game.Objects.SpawnLocation>(root).m_ConnectedLane1 == Entity.Null)
            {
                return true;
            }
            if (EntityManager.HasBuffer<Game.Buildings.SpawnLocationElement>(root))
            {
                var spawns = EntityManager.GetBuffer<Game.Buildings.SpawnLocationElement>(root, true);
                for (int i = 0; i < spawns.Length; i++)
                {
                    Entity sp = spawns[i].m_SpawnLocation;
                    if (IsLive(sp) && EntityManager.HasComponent<Game.Objects.SpawnLocation>(sp) &&
                        EntityManager.GetComponentData<Game.Objects.SpawnLocation>(sp).m_ConnectedLane1 == Entity.Null)
                    {
                        return true;
                    }
                }
            }
            if (EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subs.Length; i++)
                {
                    if (HasAnyUnlinkedSpawnLocation(subs[i].m_SubObject, visited)) return true;
                }
            }
            if (EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgs = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgs.Length; i++)
                {
                    if (HasAnyUnlinkedSpawnLocation(upgs[i].m_Upgrade, visited)) return true;
                }
            }
            return false;
        }

        private void TryGetTrafficWarningPrefabs(out Entity carWarn, out Entity pedWarn, out Entity roadWarn)
        {
            carWarn = Entity.Null;
            pedWarn = Entity.Null;
            roadWarn = Entity.Null;
            var query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<TrafficConfigurationData>());
            try
            {
                if (!query.IsEmptyIgnoreFilter)
                {
                    var cfg = query.GetSingleton<TrafficConfigurationData>();
                    carWarn = cfg.m_CarConnectionNotification;
                    pedWarn = cfg.m_PedestrianConnectionNotification;
                    roadWarn = cfg.m_RoadConnectionNotification;
                }
            }
            catch
            {
                // Non-singleton or offline harness without TrafficConfigurationData.
            }
            finally
            {
                query.Dispose();
            }
        }

        private bool HasBuildingConnectionWarning(Entity building, Entity carWarn, Entity pedWarn, Entity roadWarn)
        {
            int c = 0, p = 0, r = 0;
            CountConnectionIcons(building, carWarn, pedWarn, roadWarn, ref c, ref p, ref r, new HashSet<Entity>());
            return c > 0 || p > 0 || r > 0;
        }

        private void CountConnectionIcons(
            Entity root, Entity carWarn, Entity pedWarn, Entity roadWarn,
            ref int carCount, ref int pedCount, ref int roadCount,
            HashSet<Entity> visited)
        {
            if (!IsLive(root) || !visited.Add(root)) return;

            if (EntityManager.HasBuffer<Game.Notifications.IconElement>(root))
            {
                var icons = EntityManager.GetBuffer<Game.Notifications.IconElement>(root, true);
                for (int i = 0; i < icons.Length; i++)
                {
                    Entity icon = icons[i].m_Icon;
                    if (!IsLive(icon) || !EntityManager.HasComponent<PrefabRef>(icon)) continue;
                    Entity p = EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab;
                    if (carWarn != Entity.Null && p == carWarn) carCount++;
                    else if (pedWarn != Entity.Null && p == pedWarn) pedCount++;
                    else if (roadWarn != Entity.Null && p == roadWarn) roadCount++;
                }
            }

            if (EntityManager.HasBuffer<Game.Net.SubNet>(root))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    CountConnectionIcons(subNets[i].m_SubNet, carWarn, pedWarn, roadWarn, ref carCount, ref pedCount, ref roadCount, visited);
                }
            }
            if (EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    CountConnectionIcons(subObjs[i].m_SubObject, carWarn, pedWarn, roadWarn, ref carCount, ref pedCount, ref roadCount, visited);
                }
            }
            if (EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    CountConnectionIcons(upgrades[i].m_Upgrade, carWarn, pedWarn, roadWarn, ref carCount, ref pedCount, ref roadCount, visited);
                }
            }
        }

        private void LogUndoRefreshDiagnostics()
        {
            if (m_UndoDiagBuildings.Count == 0) return;

            TryGetTrafficWarningPrefabs(out Entity carWarn, out Entity pedWarn, out Entity roadWarn);
            int liveBuildings = 0;
            int noRoadEdge = 0;
            int unlinkedSpawns = 0;
            int carWarnCount = 0;
            int pedWarnCount = 0;
            int roadWarnCount = 0;
            var iconVisited = new HashSet<Entity>();
            var spawnVisited = new HashSet<Entity>();

            foreach (Entity b in m_UndoDiagBuildings)
            {
                if (!IsLive(b)) continue;
                liveBuildings++;
                if (EntityManager.HasComponent<Game.Buildings.Building>(b) && !HasLiveBuildingRoad(b))
                {
                    noRoadEdge++;
                }
                CountUnlinkedSpawns(b, spawnVisited, ref unlinkedSpawns);
                CountConnectionIcons(b, carWarn, pedWarn, roadWarn, ref carWarnCount, ref pedWarnCount, ref roadWarnCount, iconVisited);
            }

            string ops = m_UndoDiagOperations.Count > 0 ? string.Join(",", m_UndoDiagOperations) : "native";
            StatusLogger.Write(
                $"[State: undo-refresh-check, Operations: {ops}, Buildings: {liveBuildings}, " +
                $"RestoredBld: {m_UndoDiagRestoredCount}, NeighborBld: {m_UndoDiagNeighborCount}, " +
                $"StreetsRefreshed: {m_UndoDiagStreetsRefreshed}, LocalConnectNodes: {m_UndoDiagLocalConnectNodes}, " +
                $"WiredLinks: {m_UndoDiagWiredLinks}, " +
                $"NoRoadEdge: {noRoadEdge}, UnlinkedSpawns: {unlinkedSpawns}, " +
                $"CarWarn: {carWarnCount}, PedWarn: {pedWarnCount}, RoadWarn: {roadWarnCount}]");

            m_UndoDiagBuildings.Clear();
            m_UndoDiagOperations.Clear();
            m_UndoDiagRestoredCount = 0;
            m_UndoDiagNeighborCount = 0;
            m_UndoDiagStreetsRefreshed = 0;
            m_UndoDiagLocalConnectNodes = 0;
            m_UndoDiagWiredLinks = 0;
        }

        private void CountUnlinkedSpawns(Entity root, HashSet<Entity> visited, ref int unlinked)
        {
            if (!IsLive(root) || !visited.Add(root)) return;
            if (EntityManager.HasComponent<Game.Objects.SpawnLocation>(root) &&
                EntityManager.GetComponentData<Game.Objects.SpawnLocation>(root).m_ConnectedLane1 == Entity.Null)
            {
                unlinked++;
            }
            if (EntityManager.HasBuffer<Game.Buildings.SpawnLocationElement>(root))
            {
                var spawns = EntityManager.GetBuffer<Game.Buildings.SpawnLocationElement>(root, true);
                for (int i = 0; i < spawns.Length; i++)
                {
                    Entity sp = spawns[i].m_SpawnLocation;
                    if (IsLive(sp) && visited.Add(sp) &&
                        EntityManager.HasComponent<Game.Objects.SpawnLocation>(sp) &&
                        EntityManager.GetComponentData<Game.Objects.SpawnLocation>(sp).m_ConnectedLane1 == Entity.Null)
                    {
                        unlinked++;
                    }
                }
            }
            if (EntityManager.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subs = EntityManager.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subs.Length; i++)
                {
                    CountUnlinkedSpawns(subs[i].m_SubObject, visited, ref unlinked);
                }
            }
            if (EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgs = EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgs.Length; i++)
                {
                    CountUnlinkedSpawns(upgs[i].m_Upgrade, visited, ref unlinked);
                }
            }
        }
    }
}
