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
        private struct LivePosEntry
        {
            public Entity Entity;
            public float3 Position;
            public Layer ConnectLayers;
            public bool HasNetData;
        }

        private struct LivePrefabPosEntry
        {
            public Entity Entity;
            public Entity Prefab;
            public float3 Position;
        }

        private const float LiveSpatialCellSize = 16f;
        private int m_LiveNetNodeGridFrame = -1;
        private readonly Dictionary<long, List<LivePosEntry>> m_LiveNetNodeGrid = new Dictionary<long, List<LivePosEntry>>();
        private int m_LiveAttachedEdgeGridFrame = -1;
        private readonly Dictionary<long, List<LivePrefabPosEntry>> m_LiveAttachedEdgeGrid = new Dictionary<long, List<LivePrefabPosEntry>>();
        private int m_LiveAttachedNodeGridFrame = -1;
        private readonly Dictionary<long, List<LivePrefabPosEntry>> m_LiveAttachedNodeGrid = new Dictionary<long, List<LivePrefabPosEntry>>();
        private int m_LiveAttachedObjGridFrame = -1;
        private readonly Dictionary<long, List<LivePrefabPosEntry>> m_LiveAttachedObjGrid = new Dictionary<long, List<LivePrefabPosEntry>>();

        private static long SpatialCellKey(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;

        private static int SpatialCellCoord(float v) => (int)math.floor(v / LiveSpatialCellSize);

        private struct PreExistingOwner
        {
            public Entity Prefab;
            public float3 Position;
            public bool IsBuilding;
        }

        private readonly List<PreExistingOwner> m_PreExistingOwners = new List<PreExistingOwner>();
        private readonly Dictionary<long, List<int>> m_PreExistingOwnerGrid = new Dictionary<long, List<int>>();
        private static bool ValidObject(EntityManager em, Entity prefab, float3 position, quaternion rotation) =>
            ValidPrefab<ObjectData>(em, prefab) && em.GetComponentData<ObjectData>(prefab).m_Archetype.Valid &&
            IsFinite(position) && IsFinite(rotation) && math.lengthsq(rotation.value) > 0.5f;

        /// <summary>
        /// Records the same-model buildings that already stand before this undo creates anything, so a
        /// later match can tell "the game kept a building there" from "this undo just built it".
        /// </summary>
        private void EnsurePreExistingSnapshot(EntityManager em)
        {
            if (!m_NeedPreExistingSnapshot) return;
            m_NeedPreExistingSnapshot = false;
            m_PreExistingOwners.Clear();
            m_PreExistingOwnerGrid.Clear();
            if (m_OwnerPrefabs.Count == 0) return;

            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Game.Objects.Transform>()))
            using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                foreach (Entity candidate in entities)
                {
                    if (em.HasComponent<Deleted>(candidate) || em.HasComponent<Temp>(candidate)) continue;
                    Entity prefab = em.GetComponentData<PrefabRef>(candidate).m_Prefab;
                    bool isBuilding = em.HasComponent<Building>(candidate);
                    if (!isBuilding && !m_OwnerPrefabs.Contains(prefab)) continue;
                    var transform = em.GetComponentData<Game.Objects.Transform>(candidate);
                    int idx = m_PreExistingOwners.Count;
                    m_PreExistingOwners.Add(new PreExistingOwner { Prefab = prefab, Position = transform.m_Position, IsBuilding = isBuilding });
                    long cellKey = SpatialCellKey(SpatialCellCoord(transform.m_Position.x), SpatialCellCoord(transform.m_Position.z));
                    if (!m_PreExistingOwnerGrid.TryGetValue(cellKey, out List<int> bucket))
                    {
                        bucket = new List<int>(4);
                        m_PreExistingOwnerGrid[cellKey] = bucket;
                    }
                    bucket.Add(idx);
                }
            }
        }

        private bool IsPreExisting(Entity prefab, float3 position)
        {
            if (m_PreExistingOwnerGrid.Count == 0) return false;
            float limit = OccupancyPolicy.OverlapRadius * OccupancyPolicy.OverlapRadius;
            int baseCx = SpatialCellCoord(position.x);
            int baseCz = SpatialCellCoord(position.z);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!m_PreExistingOwnerGrid.TryGetValue(SpatialCellKey(baseCx + dx, baseCz + dz), out List<int> bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        PreExistingOwner existing = m_PreExistingOwners[bucket[i]];
                        if (existing.Prefab != prefab) continue;
                        if (math.distancesq(existing.Position, position) <= limit) return true;
                    }
                }
            }
            return false;
        }

        private bool HasPreExistingBuildingAt(float3 position)
        {
            if (m_PreExistingOwnerGrid.Count == 0) return false;
            int baseCx = SpatialCellCoord(position.x);
            int baseCz = SpatialCellCoord(position.z);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!m_PreExistingOwnerGrid.TryGetValue(SpatialCellKey(baseCx + dx, baseCz + dz), out List<int> bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        PreExistingOwner existing = m_PreExistingOwners[bucket[i]];
                        if (existing.IsBuilding && math.distancesq(existing.Position, position) <= 0.01f) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// A building is not rebuilt where a same-model building already stands: the lot is taken, and
        /// attaching this record's upgrades to that unrelated building would be worse than skipping it.
        /// </summary>
        private bool OccupiedBeforeRestore(Entity prefab, float3 position)
        {
            if (!IsPreExisting(prefab, position) && !HasPreExistingBuildingAt(position))
                return false;
            m_OccupiedRestores++;
            return true;
        }

        private bool TryResolveOwner(EntityManager em, OwnerDefinition definition, out Entity owner)
        {
            owner = Entity.Null;
            if (m_FailedOwners.Contains(definition)) return false;
            if (m_ResolvedOwners.TryGetValue(definition, out owner))
            {
                if (OwnerMatches(em, owner, definition)) return true;
                m_ResolvedOwners.Remove(definition);
            }

            if (m_OwnerIndexFrame != UnityEngine.Time.frameCount)
            {
                m_OwnerIndex.Clear();
                using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Game.Objects.Transform>()))
                using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    foreach (Entity candidate in entities)
                    {
                        if (em.HasComponent<Deleted>(candidate) || em.HasComponent<Temp>(candidate)) continue;
                        Entity prefab = em.GetComponentData<PrefabRef>(candidate).m_Prefab;
                        if (!m_OwnerPrefabs.Contains(prefab)) continue;
                        if (!m_OwnerIndex.TryGetValue(prefab, out var matches)) m_OwnerIndex[prefab] = matches = new List<Entity>();
                        matches.Add(candidate);
                    }
                }
                m_OwnerIndexFrame = UnityEngine.Time.frameCount;
            }

            OwnerMatchStatus status = MatchOwner(em, definition, out owner);
            if (status == OwnerMatchStatus.Unique && owner != Entity.Null && em.Exists(owner))
            {
                m_ResolvedOwners[definition] = owner;
                return true;
            }

            // Unique without a live entity is a wiring fault, not a host: never let it through.
            if (status == OwnerMatchStatus.Unique) status = OwnerMatchStatus.NotFound;

            owner = Entity.Null;
            if (status == OwnerMatchStatus.NotFound) return false;

            // Ambiguous, or the only match stood there before this undo: the host cannot be proven to be
            // the object this undo created, so its children are not attached. Recording the failure also
            // stops the wait loop straight away instead of waiting for a host that will never appear.
            m_AmbiguousOwners++;
            m_FailedOwners.Add(definition);
            return false;
        }

        private OwnerMatchStatus MatchOwner(EntityManager em, OwnerDefinition definition, out Entity owner)
        {
            owner = Entity.Null;
            if (!m_OwnerIndex.TryGetValue(definition.m_Prefab, out var candidates) || candidates == null || candidates.Count == 0)
            {
                return OwnerMatchStatus.NotFound;
            }

            // A coarse radius keeps the policy input small; the policy itself applies the exact position
            // and rotation tolerances.
            const float coarseRadiusSq = 16f;
            if (m_OwnerCandidates.Length < candidates.Count)
            {
                m_OwnerCandidates = new OwnerCandidate[candidates.Count];
            }

            int count = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                Entity candidate = candidates[i];
                if (!em.Exists(candidate) || em.HasComponent<Deleted>(candidate) || em.HasComponent<Temp>(candidate) ||
                    !em.HasComponent<Game.Objects.Transform>(candidate))
                {
                    continue;
                }

                var transform = em.GetComponentData<Game.Objects.Transform>(candidate);
                if (math.distancesq(transform.m_Position, definition.m_Position) > coarseRadiusSq) continue;

                m_OwnerCandidates[count++] = new OwnerCandidate
                {
                    Slot = i,
                    X = transform.m_Position.x,
                    Y = transform.m_Position.y,
                    Z = transform.m_Position.z,
                    QX = transform.m_Rotation.value.x,
                    QY = transform.m_Rotation.value.y,
                    QZ = transform.m_Rotation.value.z,
                    QW = transform.m_Rotation.value.w,
                    PreExisting = IsPreExisting(definition.m_Prefab, transform.m_Position),
                };
            }

            OwnerMatchStatus status = OwnerMatchPolicy.Resolve(m_OwnerCandidates, count,
                definition.m_Position.x, definition.m_Position.y, definition.m_Position.z,
                definition.m_Rotation.value.x, definition.m_Rotation.value.y, definition.m_Rotation.value.z, definition.m_Rotation.value.w,
                out int slot, out _);

            if (status != OwnerMatchStatus.Unique) return status;

            // The slot indexes the compacted array, whose payload is the source index, so the entity
            // must come from the source list. A resolution that cannot produce a live entity is not a
            // success: attaching children to Entity.Null is exactly the silent mis-binding this guards.
            if (slot < 0 || slot >= count)
            {
                StatusLogger.Write("[State: undo-owner-slot-invalid, Slot: " + slot + ", Count: " + count + "]");
                return OwnerMatchStatus.NotFound;
            }

            int sourceIndex = m_OwnerCandidates[slot].Slot;
            if (sourceIndex < 0 || sourceIndex >= candidates.Count)
            {
                StatusLogger.Write("[State: undo-owner-source-invalid, Source: " + sourceIndex + ", Count: " + candidates.Count + "]");
                return OwnerMatchStatus.NotFound;
            }

            owner = candidates[sourceIndex];
            if (owner == Entity.Null || !em.Exists(owner))
            {
                StatusLogger.Write("[State: undo-owner-dead, Source: " + sourceIndex + "]");
                owner = Entity.Null;
                return OwnerMatchStatus.NotFound;
            }

            return OwnerMatchStatus.Unique;
        }

        /// <summary>
        /// One read of the city's junctions, taken once per resume pre-pass: the live junction
        /// entities, their positions, and the answers already found for recorded positions.
        /// </summary>
        private sealed class JunctionSnapshot
        {
            public Entity[] Nodes;
            public float3[] Positions;
            public readonly Dictionary<JunctionKey, Entity> Near = new Dictionary<JunctionKey, Entity>();
        }

        /// <summary>
        /// A recorded junction position used as a dictionary key. All three components take part,
        /// because the lookup itself is three-dimensional: keying on XZ alone would hand the answer
        /// found for a junction at height 0 to a junction at height 8 standing in the same spot, cache
        /// included, so the second one would never be searched for at its own height. The value's bits
        /// are used unchanged, so two positions share an answer only when they are the same floats.
        /// Rounding them into a bucket would let the junction found for one position be reused for
        /// another position farther from it, which would change verdicts; -0 is folded into +0, which
        /// compares equal anyway.
        /// </summary>
        private struct JunctionKey : IEquatable<JunctionKey>
        {
            public long X;
            public long Y;
            public long Z;

            public static JunctionKey Of(float3 position)
            {
                float x = position.x == 0f ? 0f : position.x;
                float y = position.y == 0f ? 0f : position.y;
                float z = position.z == 0f ? 0f : position.z;
                return new JunctionKey
                {
                    X = BitConverter.DoubleToInt64Bits(x),
                    Y = BitConverter.DoubleToInt64Bits(y),
                    Z = BitConverter.DoubleToInt64Bits(z),
                };
            }

            public bool Equals(JunctionKey other) => X == other.X && Y == other.Y && Z == other.Z;
            public override bool Equals(object obj) => obj is JunctionKey other && Equals(other);
            public override int GetHashCode() => unchecked((int)(X ^ (X >> 32) ^ (Y * 397) ^ (Y >> 31) ^ (Z * 7919) ^ (Z >> 29)));
        }

        /// <summary>
        /// Decides every junction verdict for a resumed snapshot and stores it. It does nothing on a
        /// snapshot that is not a resume. Live connectivity is checked separately at emission.
        ///
        /// The pass walks the very same operation stream the restore loop walks, so a verdict's index
        /// is the operation's <c>NetIndex</c>. Segments this snapshot already emitted are skipped -
        /// they were accepted once, and the junction now holds their own rebuilt edge.
        /// </summary>
        private void EnsureNetVerdicts(EntityManager em, UndoSnapshot snap)
        {
            if (!snap.IdentityGate) return;
            if (snap.Verdicts != null) return;

            int count = 0;
            foreach (var op in EnumerateOperations(snap, snap.ActiveMask))
            {
                if (op.Kind != UndoOperationKind.Net || op.NetIndex < 0) continue;
                if (op.NetIndex + 1 > count) count = op.NetIndex + 1;
            }

            var verdicts = new NetVerdictCache(count);

            // Claims live on the snapshot, not in this pass. A pause ends the pass but not the undo:
            // rebuilding the allowance every resume would hand a record back its claim, and a splice
            // refused before the pause could be excused after it. Only a fresh start clears them.
            Entity[] claims = EnsureEmittedClaims(snap);

            // One read of the city's junctions serves the whole pass. Adjacent segments commonly share
            // the junction that died with them, so a position is looked up once and its answer reused;
            // without that, every dead endpoint would walk the whole city again. The pass emits
            // nothing, so the live set cannot change while the snapshot is in use.
            m_JunctionSnapshotBuilds++;
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<NetNode>()))
            using (var nodes = query.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                // The array's own type is left to inference: this compiles against the game's
                // NativeArray and against the harness stand-in alike.
                var junctions = new JunctionSnapshot
                {
                    Nodes = new Entity[nodes.Length],
                    Positions = new float3[nodes.Length],
                };

                int live = 0;
                for (int i = 0; i < nodes.Length; i++)
                {
                    Entity candidate = nodes[i];
                    if (!em.Exists(candidate) || em.HasComponent<Deleted>(candidate)) continue;
                    junctions.Nodes[live] = candidate;
                    junctions.Positions[live] = em.GetComponentData<NetNode>(candidate).m_Position;
                    live++;
                }

                if (live < junctions.Nodes.Length)
                {
                    System.Array.Resize(ref junctions.Nodes, live);
                    System.Array.Resize(ref junctions.Positions, live);
                }

                m_JunctionSnapshotNodes = junctions.Nodes.Length;

                // Two phases, because recognition is a competition for one allowance per record.
                // Collecting every endpoint before awarding anything makes the outcome depend on what
                // the city holds and on how strict a match is, not on the order the segments happen to
                // be walked: swapping two segments cannot change the result.
                var probes = new List<EndpointProbe>();
                foreach (var op in EnumerateOperations(snap, snap.ActiveMask))
                {
                    if (op.Kind != UndoOperationKind.Net || op.NetIndex < 0) continue;
                    if (snap.EmittedNetIndices.Contains(op.NetIndex)) continue;
                    probes.Add(ProbeEndpoint(em, junctions, op.Net, op.NetIndex, true));
                    probes.Add(ProbeEndpoint(em, junctions, op.Net, op.NetIndex, false));
                }

                ClaimEmittedEdges(em, snap, claims, probes);

                for (int i = 0; i + 1 < probes.Count; i += 2)
                {
                    verdicts.Set(
                        probes[i].NetIndex,
                        JudgeProbe(em, probes[i], claims),
                        JudgeProbe(em, probes[i + 1], claims));
                }
            }

            snap.Verdicts = verdicts;
        }


        /// <summary>
        /// Returns the snapshot's claim list, growing it only when the snapshot emitted more segments
        /// since the last resume. Entries already awarded are carried over untouched.
        /// </summary>
        private static bool LiveNetLinksIntact(EntityManager em, in UndoNetRecord rec, Entity start,
            Entity end, UndoSnapshot snapshot)
        {
            if (start == Entity.Null && end == Entity.Null) return true;

            Entity[] claims = EnsureEmittedClaims(snapshot);
            var startProbe = ReadLiveEndpoint(em, start, rec.StartLinkIds);
            var endProbe = ReadLiveEndpoint(em, end, rec.EndLinkIds);
            if (snapshot.EmittedNets.Count > 0 &&
                (!AllowsLiveEndpoint(startProbe, rec.StartNode, claims) ||
                 !AllowsLiveEndpoint(endProbe, rec.EndNode, claims)))
            {
                ClaimEmittedEdges(em, snapshot, claims, new List<EndpointProbe> { startProbe, endProbe });
            }

            return AllowsLiveEndpoint(startProbe, rec.StartNode, claims) &&
                   AllowsLiveEndpoint(endProbe, rec.EndNode, claims);
        }

        private static EndpointProbe ReadLiveEndpoint(EntityManager em, Entity node, Entity[] recorded)
        {
            return new EndpointProbe
            {
                Junction = node,
                HasNetNode = node != Entity.Null && em.HasComponent<NetNode>(node),
                RecordedIds = recorded,
                ActualIds = node != Entity.Null ? ReadLinkIdentities(em, node, Entity.Null) : null,
            };
        }

        private static bool AllowsLiveEndpoint(in EndpointProbe probe, Entity recordedNode, Entity[] claims)
        {
            if (probe.Junction == Entity.Null) return true;
            if (!probe.HasNetNode || probe.RecordedIds == null || probe.ActualIds == null) return false;

            foreach (Entity edge in probe.ActualIds)
            {
                if (!IsRecordedLink(probe.RecordedIds, edge) && !IsClaimed(claims, edge))
                    return false;
            }
            // A different entity needs a connecting edge as evidence, even at the exact same position.
            return probe.Junction == recordedNode || probe.ActualIds.Length > 0;
        }

        private static Entity[] EnsureEmittedClaims(UndoSnapshot snap)
        {
            Entity[] claims = snap.EmittedNetClaims;
            if (claims != null && claims.Length == snap.EmittedNets.Count) return claims;

            Entity[] grown = new Entity[snap.EmittedNets.Count];
            if (claims != null) System.Array.Copy(claims, grown, System.Math.Min(claims.Length, grown.Length));
            snap.EmittedNetClaims = grown;
            return grown;
        }

        /// <summary>What one end of a not-yet-emitted segment finds at its junction.</summary>
        private struct EndpointProbe
        {
            public int NetIndex;
            public float3 RecordedPos;
            public int RecordedLinks;
            public Entity[] RecordedIds;
            public bool JunctionFound;
            public bool HasNetNode;
            public Entity Junction;
            public Entity RecordedNode;
            public Entity[] ActualIds;
            public int ActualLinks;
        }

        /// <summary>
        /// Resolves one endpoint of a pending segment to the junction it would be spliced against and
        /// reads that junction's edges once. A recorded junction that is gone falls back to a live
        /// junction at the recorded position, and only an empty spot stays empty.
        /// </summary>
        private EndpointProbe ProbeEndpoint(EntityManager em, JunctionSnapshot junctions, in UndoNetRecord rec, int netIndex, bool isStart)
        {
            var probe = new EndpointProbe
            {
                NetIndex = netIndex,
                RecordedPos = isStart ? rec.StartPos : rec.EndPos,
                RecordedLinks = isStart ? rec.StartLinks : rec.EndLinks,
                RecordedIds = isStart ? rec.StartLinkIds : rec.EndLinkIds,
            };

            Entity node = isStart ? rec.StartNode : rec.EndNode;
            probe.RecordedNode = node;
            if (node == Entity.Null || !em.Exists(node) || em.HasComponent<Deleted>(node))
            {
                Entity replacement;
                if (!TryFindJunctionNear(junctions, probe.RecordedPos, out replacement)) return probe;
                node = replacement;
            }

            probe.JunctionFound = true;
            probe.Junction = node;
            if (!em.HasComponent<NetNode>(node)) return probe;

            probe.HasNetNode = true;
            probe.ActualIds = ReadLinkIdentities(em, node, Entity.Null);
            probe.ActualLinks = probe.ActualIds?.Length ?? -1;
            return probe;
        }

        /// <summary>
        /// Turns one probed endpoint into a verdict. Pure: the identity work happened in the claim
        /// phase, so this reads the junction position and compares the edge lists that are left.
        /// </summary>
        private static NetLinkStatus JudgeProbe(EntityManager em, in EndpointProbe probe, Entity[] claims)
        {
            if (!probe.JunctionFound) return NetLinkStatus.Reconnected;
            if (!probe.HasNetNode) return NetLinkStatus.IdentityChanged;

            Entity[] actualIds = probe.ActualIds;
            int actualLinks = probe.ActualLinks;
            if (actualIds != null && claims.Length > 0)
            {
                actualIds = WithoutClaimed(probe.RecordedIds, actualIds, claims);
                actualLinks = actualIds.Length;
            }

            NetNode netNode = em.GetComponentData<NetNode>(probe.Junction);
            return NetConnectivityPolicy.EvaluateEndpoint(
                probe.RecordedPos.x, probe.RecordedPos.z, netNode.m_Position.x, netNode.m_Position.z,
                probe.RecordedIds, actualIds,
                probe.RecordedLinks, actualLinks, probe.Junction == probe.RecordedNode
                    ? RecordedNodeDriftTolerance : NetConnectivityPolicy.EndpointTolerance);
        }

        /// <summary>
        /// Says whether the segment may be emitted. Two paths, and which one runs is decided by the
        /// snapshot, never by the batch:
        ///
        /// This check handles endpoint drift and cached resume decisions. EmitNetRecord rechecks
        /// the live connectivity of the exact endpoints before adding a creation command.
        ///
        /// A resumed snapshot has a cache taken by <see cref="EnsureNetVerdicts"/> and reads it. A
        /// missing entry, or an index outside the cache, is an internal invariant failure and not a
        /// licence to look at the junction again: by then earlier batches have landed and their
        /// rebuilt edges meet the same junctions, so a live read would refuse segments that are in
        /// fact safe to restore. Such a segment is skipped and counted.
        ///
        /// The cache is not enough on its own. It answers whether the junction is still the recorded
        /// one, not whether it is still where it was, and it is filled once per resume while the
        /// batches that follow can still see the city move. So both ends are position-checked on the
        /// resume path too, before the cache is consulted. That is two component reads, not an
        /// identity read, and it is what stops a segment from being submitted against a junction the
        /// player has since moved.
        /// </summary>
        private bool NetLinksIntact(EntityManager em, in UndoNetRecord rec, int netIndex, UndoSnapshot snap)
        {
            bool startOk = PositionAllowsRebuild(em, rec.StartNode, rec.StartPos, RecordedNodeDriftTolerance, out float startDrift);
            bool endOk = PositionAllowsRebuild(em, rec.EndNode, rec.EndPos, RecordedNodeDriftTolerance, out float endDrift);
            float maxDrift = startDrift > endDrift ? startDrift : endDrift;
            if (maxDrift > m_MaxNetPosDrift) m_MaxNetPosDrift = maxDrift;
            if (!startOk || !endOk)
            {
                m_NetPositionRejected++;
                return false;
            }
            if (snap.Verdicts == null) return true;

            NetLinkStatus start, end;
            if (!snap.Verdicts.TryGet(netIndex, out start, out end))
            {
                m_NetVerdictMisses++;
                return false;
            }

            if (NetVerdictCache.AllowsRebuild(start) && NetVerdictCache.AllowsRebuild(end))
            {
                return true;
            }

            if (NetVerdictCache.IsIdentityRefusal(start) || NetVerdictCache.IsIdentityRefusal(end))
            {
                m_NetIdentityRejected++;
            }
            else
            {
                m_ConnectivitySkips++;
            }

            return false;
        }

        /// <summary>
        /// The game can shift a surviving boundary node when it regenerates a junction.
        /// Reuse its live position only after checking both its identity and live neighbors.
        /// </summary>
        private static bool PositionAllowsRebuild(EntityManager em, Entity node, float3 recorded, float tolerance, out float drift)
        {
            drift = 0f;
            if (node == Entity.Null || !em.Exists(node) || em.HasComponent<Deleted>(node)) return true;
            if (!em.HasComponent<NetNode>(node)) return true;

            NetNode netNode = em.GetComponentData<NetNode>(node);
            float dx = netNode.m_Position.x - recorded.x;
            float dz = netNode.m_Position.z - recorded.z;
            float distSq = dx * dx + dz * dz;
            if (distSq > 0f) drift = math.sqrt(distSq);
            return distSq <= tolerance * tolerance;
        }

        /// <summary>
        /// Refuses a segment whose lanes were claimed by another road. The game has no lane identity to
        /// compare against — lanes die with the road and come back as new entities — so the only thing
        /// that can be checked is the one relation it does record: which road a lane names as its
        /// <c>Owner</c>. A lane naming another road is a competing claim and the segment is skipped;
        /// lanes naming nobody are the normal case for most networks and are not held against the
        /// segment, which leaves the junction evidence to decide. Unreadable counts refuse as well.
        /// </summary>
        private bool LaneEvidenceConfirmed(in UndoNetRecord rec)
        {
            if (LaneOwnershipPolicy.AllowsRebuild(rec.LaneCount, rec.LaneOwned, rec.LaneForeign))
            {
                return true;
            }

            m_LaneUnconfirmed++;
            return false;
        }

        /// Finds a live junction standing within
        /// <see cref="NetConnectivityPolicy.EndpointTolerance"/> of a recorded position, nearest first.
        /// The distance is three-dimensional: junctions at the same XZ but a different height are
        /// different places (an interchange stacks them), and a flat comparison would pick the wrong one.
        /// Used only when the recorded junction entity is gone: a new junction at that spot is not the
        /// one this segment was recorded against, but it is where the segment would be spliced, so its
        /// edges decide.
        ///
        /// The city's junctions are read once per resume pre-pass by <see cref="EnsureNetVerdicts"/>;
        /// this method never builds a query of its own, it only walks that snapshot. Answers are cached
        /// per recorded position for the rest of the pass, because adjacent segments commonly record
        /// the same dead junction. The cost is one array walk per distinct dead-junction position: with
        /// N junctions and U distinct dead positions it is O(N) component reads plus O(U x N)
        /// comparisons, instead of one query, one array copy and a component read per candidate for
        /// every dead endpoint.
        /// </summary>
        private bool TryFindJunctionNear(JunctionSnapshot junctions, float3 recorded, out Entity found)
        {
            m_JunctionLookups++;
            JunctionKey key = JunctionKey.Of(recorded);
            if (junctions.Near.TryGetValue(key, out found))
            {
                return found != Entity.Null;
            }

            m_JunctionScans++;
            found = Entity.Null;
            float best = NetConnectivityPolicy.EndpointTolerance * NetConnectivityPolicy.EndpointTolerance;
            for (int i = 0; i < junctions.Nodes.Length; i++)
            {
                // Height is part of the distance on purpose: an interchange stacks several junctions on
                // the same XZ, and a flat comparison would settle on whichever one happens to be listed
                // first instead of the one on the recorded ground.
                float distance = math.distancesq(junctions.Positions[i], recorded);
                if (distance <= best)
                {
                    best = distance;
                    found = junctions.Nodes[i];
                }
            }

            junctions.Near[key] = found;
            return found != Entity.Null;
        }

        /// <summary>

        /// <summary>True when the recording already knew this edge at the junction being judged.</summary>
        private static bool IsRecordedLink(Entity[] recordedIds, Entity edge)
        {
            if (recordedIds == null) return false;
            for (int i = 0; i < recordedIds.Length; i++)
            {
                if (recordedIds[i].Index == edge.Index && recordedIds[i].Version == edge.Version) return true;
            }

            return false;
        }

        /// <summary>
        /// <summary>
        /// The shape of an edge as the game stores it, read once and reused by every tier of the
        /// fingerprint: the prefab, the length, and the two junctions it meets.
        /// </summary>
        private struct EdgeShape
        {
            public Entity Prefab;
            public float Length;
            public Entity Start;
            public Entity End;
        }

        /// <summary>One pairing of a submitted record with an edge actually standing at a judged junction.</summary>
        private struct ClaimCandidate
        {
            public int Tier;
            public int Record;
            public Entity Edge;
            public int Sequence;
        }

        /// <summary>
        /// Grants each submitted record at most one edge entity for the whole prejudge, choosing
        /// strictly before loosely.
        ///
        /// The old shape matched inside the per-junction walk and claimed on the spot, which made the
        /// answer depend on the order segments happened to be visited: a record could be taken by a
        /// loose one-end match before a second junction offered the exact edge that match was for.
        /// Nothing in the city changed between those two orders, yet the outcome did. So every pairing
        /// is collected first, sorted by tier and then by record and edge identity, and only then
        /// awarded. An exact match of both submitted junctions therefore always precedes a one-ended
        /// match, which always precedes a geometric one, whatever the operation order is.
        ///
        /// An edge the recording already listed at a judged junction is a neighbour the deletion left
        /// behind, not something this undo built: it never competes for an allowance.
        /// </summary>
        private static void ClaimEmittedEdges(EntityManager em, UndoSnapshot snap, Entity[] claims, List<EndpointProbe> probes)
        {
            if (snap.EmittedNets.Count == 0) return;

            var candidates = new List<ClaimCandidate>();
            int sequence = 0;
            for (int p = 0; p < probes.Count; p++)
            {
                EndpointProbe probe = probes[p];
                if (!probe.HasNetNode || probe.ActualIds == null) continue;

                for (int e = 0; e < probe.ActualIds.Length; e++)
                {
                    Entity edge = probe.ActualIds[e];
                    if (IsRecordedLink(probe.RecordedIds, edge)) continue;
                    if (IsClaimed(claims, edge)) continue;

                    EdgeShape shape;
                    if (!TryReadEdgeShape(em, edge, out shape)) continue;

                    for (int i = 0; i < snap.EmittedNets.Count; i++)
                    {
                        if (claims[i] != Entity.Null) continue;
                        int tier = ClaimTier(em, shape, snap.EmittedNets[i]);
                        if (tier == 0) continue;
                        candidates.Add(new ClaimCandidate { Tier = tier, Record = i, Edge = edge, Sequence = sequence++ });
                    }
                }
            }

            candidates.Sort(CompareCandidates);

            for (int c = 0; c < candidates.Count; c++)
            {
                ClaimCandidate candidate = candidates[c];
                if (claims[candidate.Record] != Entity.Null) continue;
                if (IsClaimed(claims, candidate.Edge)) continue;
                claims[candidate.Record] = candidate.Edge;
            }
        }

        private static int CompareCandidates(ClaimCandidate a, ClaimCandidate b)
        {
            if (a.Tier != b.Tier) return a.Tier < b.Tier ? -1 : 1;
            if (a.Record != b.Record) return a.Record < b.Record ? -1 : 1;
            if (a.Edge.Index != b.Edge.Index) return a.Edge.Index < b.Edge.Index ? -1 : 1;
            if (a.Edge.Version != b.Edge.Version) return a.Edge.Version < b.Edge.Version ? -1 : 1;
            if (a.Sequence != b.Sequence) return a.Sequence < b.Sequence ? -1 : 1;
            return 0;
        }

        private static bool TryReadEdgeShape(EntityManager em, Entity edge, out EdgeShape shape)
        {
            shape = default;
            if (edge == Entity.Null || !em.Exists(edge) || !em.HasComponent<Edge>(edge) ||
                !em.HasComponent<Curve>(edge) || !em.HasComponent<PrefabRef>(edge))
            {
                return false;
            }

            float length = em.GetComponentData<Curve>(edge).m_Length;
            if (!math.isfinite(length)) return false;

            Game.Net.Edge links = em.GetComponentData<Edge>(edge);
            shape.Prefab = em.GetComponentData<PrefabRef>(edge).m_Prefab;
            shape.Length = length;
            shape.Start = links.m_Start;
            shape.End = links.m_End;
            return true;
        }

        /// <summary>
        /// Which widening of the fingerprint an edge satisfies for one record, or 0 for none. 1 is the
        /// exact pair of submitted junctions, 2 is the single submitted junction, 3 is the geometry of
        /// a record that submitted no junction at all. Strictness is a number here so that the award
        /// can be ordered by it; the matching itself is the same evidence the restore documents.
        /// </summary>
        private static int ClaimTier(EntityManager em, in EdgeShape shape, in EmittedNet emitted)
        {
            if (emitted.Prefab != shape.Prefab) return 0;

            bool startUnknown = emitted.SubmittedStart == Entity.Null;
            bool endUnknown = emitted.SubmittedEnd == Entity.Null;
            float lengthDelta = math.abs(shape.Length - emitted.Length);

            if (!startUnknown && !endUnknown)
            {
                if (lengthDelta > ExactEndpointLengthTolerance) return 0;
                bool forward = shape.Start == emitted.SubmittedStart && shape.End == emitted.SubmittedEnd;
                bool reverse = shape.Start == emitted.SubmittedEnd && shape.End == emitted.SubmittedStart;
                return (forward || reverse) ? 1 : 0;
            }

            if (startUnknown ^ endUnknown)
            {
                if (lengthDelta > ExactEndpointLengthTolerance) return 0;
                Entity known = startUnknown ? emitted.SubmittedEnd : emitted.SubmittedStart;
                Entity farEnd = shape.Start == known ? shape.End :
                    shape.End == known ? shape.Start : Entity.Null;
                float3 submittedFarEnd = startUnknown ? emitted.SubmittedStartPos : emitted.SubmittedEndPos;
                return TryReadJunctionPosition(em, farEnd, out float3 position) &&
                       Distance3(position, submittedFarEnd) <= RecordedNodeDriftTolerance ? 2 : 0;
            }

            if (lengthDelta > OwnEdgeLengthTolerance) return 0;
            return EdgeMeetsSubmittedEndpoints(em, shape, emitted) ? 3 : 0;
        }

        /// <summary>
        /// Drops the edges a submitted record has already excused. Null in, null out: an unreadable
        /// junction stays unreadable.
        ///
        /// An edge that <paramref name="recordedIds"/> already lists met this junction when the segment
        /// was captured, so it is a neighbour the deletion left in place: it is kept, and it never took
        /// part in a claim either. Everything the submitted records hold is excused; everything else is
        /// the player's and stays in the list for the comparison to refuse.
        /// </summary>
        private static Entity[] WithoutClaimed(Entity[] recordedIds, Entity[] actualIds, Entity[] claims)
        {
            int kept = 0;
            for (int i = 0; i < actualIds.Length; i++)
            {
                Entity edge = actualIds[i];
                if (IsRecordedLink(recordedIds, edge) || !IsClaimed(claims, edge))
                {
                    actualIds[kept++] = edge;
                }
            }

            if (kept == actualIds.Length) return actualIds;
            if (kept == 0) return System.Array.Empty<Entity>();

            Entity[] trimmed = new Entity[kept];
            System.Array.Copy(actualIds, trimmed, kept);
            return trimmed;
        }

        /// <summary>True when some submitted record already holds this edge.</summary>
        private static bool IsClaimed(Entity[] claims, Entity edge)
        {
            if (claims == null) return false;
            for (int i = 0; i < claims.Length; i++)
            {
                if (claims[i] == Entity.Null) continue;
                if (claims[i].Index == edge.Index && claims[i].Version == edge.Version) return true;
            }

            return false;
        }

        /// <summary>
        /// Requires both ends to match the submitted positions in three dimensions, in either direction.
        /// One end alone is not enough because several roads can leave the same junction. Including
        /// height distinguishes junctions at different levels of an interchange.
        ///
        /// Both ends inside the tolerance still says nothing about the road between them: the curve is
        /// not compared, so a road the player built over the same ground, leaving the same two rebuilt
        /// junctions with the same prefab and a near-identical length, is accepted as this undo's own.
        /// This case narrows the earlier single-ended test; it does not remove the misidentification.
        /// </summary>
        private static bool EdgeMeetsSubmittedEndpoints(EntityManager em, in EdgeShape shape, in EmittedNet emitted)
        {
            if (!TryReadJunctionPosition(em, shape.Start, out float3 start)) return false;
            if (!TryReadJunctionPosition(em, shape.End, out float3 end)) return false;

            float tolerance = NetConnectivityPolicy.EndpointTolerance;
            bool forward = Distance3(start, emitted.SubmittedStartPos) <= tolerance &&
                           Distance3(end, emitted.SubmittedEndPos) <= tolerance;
            bool reverse = Distance3(start, emitted.SubmittedEndPos) <= tolerance &&
                           Distance3(end, emitted.SubmittedStartPos) <= tolerance;
            return forward || reverse;
        }

        private static bool TryReadJunctionPosition(EntityManager em, Entity node, out float3 position)
        {
            position = default;
            if (node == Entity.Null || !em.Exists(node) || em.HasComponent<Deleted>(node) ||
                !em.HasComponent<NetNode>(node)) return false;
            position = em.GetComponentData<NetNode>(node).m_Position;
            return true;
        }

        private static float Distance3(float3 a, float3 b)
        {
            float dx = a.x - b.x;
            float dy = a.y - b.y;
            float dz = a.z - b.z;
            return math.sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static bool OwnerMatches(EntityManager em, Entity entity, OwnerDefinition definition)
        {
            if (!em.Exists(entity) || em.HasComponent<Deleted>(entity) || em.HasComponent<Temp>(entity) ||
                !em.HasComponent<PrefabRef>(entity) || !em.HasComponent<Game.Objects.Transform>(entity) ||
                em.GetComponentData<PrefabRef>(entity).m_Prefab != definition.m_Prefab) return false;
            var transform = em.GetComponentData<Game.Objects.Transform>(entity);
            return math.distancesq(transform.m_Position, definition.m_Position) <= OwnerMatchPolicy.PositionTolerance * OwnerMatchPolicy.PositionTolerance &&
                math.abs(math.dot(transform.m_Rotation.value, definition.m_Rotation.value)) >= OwnerMatchPolicy.RotationTolerance;
        }

        private bool TryFindLiveNetNodeNear(
            EntityManager em,
            Entity recPrefab,
            float3 recordedPos,
            float3 oppositePos,
            float maxTolerance,
            out Entity found,
            out bool usedWideFallback)
        {
            found = Entity.Null;
            usedWideFallback = false;
            int frame = UnityEngine.Time.frameCount;
            if (m_LiveNetNodeGridFrame != frame)
            {
                m_LiveNetNodeGrid.Clear();
                using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<NetNode>()))
                using (var nodes = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        Entity candidate = nodes[i];
                        if (candidate == Entity.Null || !em.Exists(candidate) ||
                            em.HasComponent<Deleted>(candidate) || em.HasComponent<Temp>(candidate) ||
                            em.HasComponent<Owner>(candidate)) continue;
                        float3 pos = em.GetComponentData<NetNode>(candidate).m_Position;
                        if (!IsFinite(pos)) continue;

                        Layer connectLayers = Layer.None;
                        bool hasNetData = false;
                        if (em.HasComponent<PrefabRef>(candidate))
                        {
                            Entity candPrefab = em.GetComponentData<PrefabRef>(candidate).m_Prefab;
                            if (candPrefab != Entity.Null && em.Exists(candPrefab) && em.HasComponent<NetData>(candPrefab))
                            {
                                connectLayers = em.GetComponentData<NetData>(candPrefab).m_ConnectLayers;
                                hasNetData = true;
                            }
                        }

                        long key = SpatialCellKey(SpatialCellCoord(pos.x), SpatialCellCoord(pos.z));
                        if (!m_LiveNetNodeGrid.TryGetValue(key, out var bucket))
                        {
                            bucket = new List<LivePosEntry>(4);
                            m_LiveNetNodeGrid[key] = bucket;
                        }
                        bucket.Add(new LivePosEntry
                        {
                            Entity = candidate,
                            Position = pos,
                            ConnectLayers = connectLayers,
                            HasNetData = hasNetData,
                        });
                    }
                }
                m_LiveNetNodeGridFrame = frame;
            }

            Layer recLayers = Layer.None;
            if (recPrefab != Entity.Null && em.Exists(recPrefab) && em.HasComponent<NetData>(recPrefab))
            {
                recLayers = em.GetComponentData<NetData>(recPrefab).m_ConnectLayers;
            }

            float strictSq = NetConnectivityPolicy.EndpointTolerance * NetConnectivityPolicy.EndpointTolerance;
            float wideTol = maxTolerance > NetConnectivityPolicy.EndpointTolerance ? maxTolerance : NetConnectivityPolicy.EndpointTolerance;
            float wideSq = wideTol * wideTol;
            float bestStrict = strictSq;
            Entity foundStrict = Entity.Null;
            float bestWide = wideSq;
            Entity foundWide = Entity.Null;

            int baseCx = SpatialCellCoord(recordedPos.x);
            int baseCz = SpatialCellCoord(recordedPos.z);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!m_LiveNetNodeGrid.TryGetValue(SpatialCellKey(baseCx + dx, baseCz + dz), out var bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        LivePosEntry entry = bucket[i];
                        if (recLayers != Layer.None && entry.HasNetData && entry.ConnectLayers != Layer.None &&
                            (recLayers & entry.ConnectLayers) == 0)
                        {
                            continue;
                        }

                        float distSq = math.distancesq(entry.Position, recordedPos);
                        if (distSq <= bestStrict)
                        {
                            bestStrict = distSq;
                            foundStrict = entry.Entity;
                        }
                        else if (distSq <= bestWide && distSq < math.distancesq(entry.Position, oppositePos))
                        {
                            bestWide = distSq;
                            foundWide = entry.Entity;
                        }
                    }
                }
            }

            if (foundStrict != Entity.Null)
            {
                found = foundStrict;
                usedWideFallback = false;
                return true;
            }
            if (foundWide != Entity.Null)
            {
                found = foundWide;
                usedWideFallback = true;
                return true;
            }
            return false;
        }

        private Entity ResolveAttachedParent(EntityManager em, in UndoAttachedRef info, Entity legacyParent)
        {
            if (legacyParent != Entity.Null && em.Exists(legacyParent) && !em.HasComponent<Deleted>(legacyParent))
            {
                return legacyParent;
            }
            Entity replacement = Remaps?.Resolve(em, info.OriginalEntity, info.Prefab) ?? Entity.Null;
            if (replacement != Entity.Null && replacement != info.OriginalEntity &&
                em.Exists(replacement) && !em.HasComponent<Deleted>(replacement))
                return replacement;
            if (info.OriginalEntity == Entity.Null || info.Prefab == Entity.Null || !em.Exists(info.Prefab))
            {
                return Entity.Null;
            }

            int frame = UnityEngine.Time.frameCount;
            Dictionary<long, List<LivePrefabPosEntry>> grid;
            if (info.IsNetEdge)
            {
                if (m_LiveAttachedEdgeGridFrame != frame)
                {
                    m_LiveAttachedEdgeGrid.Clear();
                    using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>()))
                    using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                    {
                        for (int i = 0; i < entities.Length; i++)
                        {
                            Entity c = entities[i];
                            if (!em.Exists(c) || em.HasComponent<Deleted>(c) || em.HasComponent<Temp>(c)) continue;
                            Bezier4x3 b = em.GetComponentData<Curve>(c).m_Bezier;
                            float3 mid = 0.125f * b.a + 0.375f * b.b + 0.375f * b.c + 0.125f * b.d;
                            if (!IsFinite(mid)) continue;
                            long key = SpatialCellKey(SpatialCellCoord(mid.x), SpatialCellCoord(mid.z));
                            if (!m_LiveAttachedEdgeGrid.TryGetValue(key, out var bucket))
                            {
                                bucket = new List<LivePrefabPosEntry>(4);
                                m_LiveAttachedEdgeGrid[key] = bucket;
                            }
                            bucket.Add(new LivePrefabPosEntry
                            {
                                Entity = c,
                                Prefab = em.GetComponentData<PrefabRef>(c).m_Prefab,
                                Position = mid,
                            });
                        }
                    }
                    m_LiveAttachedEdgeGridFrame = frame;
                }
                grid = m_LiveAttachedEdgeGrid;
            }
            else if (info.IsNetNode)
            {
                if (m_LiveAttachedNodeGridFrame != frame)
                {
                    m_LiveAttachedNodeGrid.Clear();
                    using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<NetNode>(), ComponentType.ReadOnly<PrefabRef>()))
                    using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                    {
                        for (int i = 0; i < entities.Length; i++)
                        {
                            Entity c = entities[i];
                            if (!em.Exists(c) || em.HasComponent<Deleted>(c) || em.HasComponent<Temp>(c)) continue;
                            float3 pos = em.GetComponentData<NetNode>(c).m_Position;
                            if (!IsFinite(pos)) continue;
                            long key = SpatialCellKey(SpatialCellCoord(pos.x), SpatialCellCoord(pos.z));
                            if (!m_LiveAttachedNodeGrid.TryGetValue(key, out var bucket))
                            {
                                bucket = new List<LivePrefabPosEntry>(4);
                                m_LiveAttachedNodeGrid[key] = bucket;
                            }
                            bucket.Add(new LivePrefabPosEntry
                            {
                                Entity = c,
                                Prefab = em.GetComponentData<PrefabRef>(c).m_Prefab,
                                Position = pos,
                            });
                        }
                    }
                    m_LiveAttachedNodeGridFrame = frame;
                }
                grid = m_LiveAttachedNodeGrid;
            }
            else
            {
                if (m_LiveAttachedObjGridFrame != frame)
                {
                    m_LiveAttachedObjGrid.Clear();
                    using (var objQuery = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<PrefabRef>()))
                    using (var objects = objQuery.ToEntityArray(Unity.Collections.Allocator.Temp))
                    {
                        for (int i = 0; i < objects.Length; i++)
                        {
                            Entity c = objects[i];
                            if (!em.Exists(c) || em.HasComponent<Deleted>(c) || em.HasComponent<Temp>(c)) continue;
                            float3 pos = em.GetComponentData<Game.Objects.Transform>(c).m_Position;
                            if (!IsFinite(pos)) continue;
                            long key = SpatialCellKey(SpatialCellCoord(pos.x), SpatialCellCoord(pos.z));
                            if (!m_LiveAttachedObjGrid.TryGetValue(key, out var bucket))
                            {
                                bucket = new List<LivePrefabPosEntry>(4);
                                m_LiveAttachedObjGrid[key] = bucket;
                            }
                            bucket.Add(new LivePrefabPosEntry
                            {
                                Entity = c,
                                Prefab = em.GetComponentData<PrefabRef>(c).m_Prefab,
                                Position = pos,
                            });
                        }
                    }
                    m_LiveAttachedObjGridFrame = frame;
                }
                grid = m_LiveAttachedObjGrid;
            }

            float maxDistSq = (info.IsNetEdge || info.IsNetNode) ? 16.0f : 1.0f;
            Entity bestEntity = Entity.Null;
            float bestDistSq = maxDistSq;
            bool ambiguous = false;
            int baseCx = SpatialCellCoord(info.Position.x);
            int baseCz = SpatialCellCoord(info.Position.z);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!grid.TryGetValue(SpatialCellKey(baseCx + dx, baseCz + dz), out var bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        LivePrefabPosEntry entry = bucket[i];
                        if (entry.Prefab != info.Prefab) continue;
                        float dSq = math.distancesq(entry.Position, info.Position);
                        if (dSq > maxDistSq) continue;
                        if (bestEntity != Entity.Null && math.abs(dSq - bestDistSq) <= 0.0025f)
                        {
                            ambiguous = true;
                        }
                        else if (bestEntity == Entity.Null || dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestEntity = entry.Entity;
                            ambiguous = false;
                        }
                    }
                }
            }
            return ambiguous ? Entity.Null : bestEntity;
        }

        private static bool HasSignificantElevation(float2 a, float2 b)
        {
            const float threshold = 0.05f;
            return math.any(math.abs(a) > threshold) || math.any(math.abs(b) > threshold);
        }
    }

}
