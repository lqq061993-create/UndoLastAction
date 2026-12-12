using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static void RefreshInPlaceExpectedState(EntityManager em, GlobalUndoTransaction tx, Entity entity)
        {
            if (tx == null || !tx.InPlaceNetPatches.TryGetValue(entity, out InPlaceNetRecord patch))
            {
                return;
            }
            if (!TryBuildNetRecord(em, entity, out InPlaceNetRecord after))
            {
                return;
            }
            Entity node = patch.MoveNodeEntity != Entity.Null ? patch.MoveNodeEntity : after.IsNode ? patch.Entity : Entity.Null;
            var expected = new InPlaceNetExpectedState
            {
                EntityState = after,
                Neighbors = ReadLiveNeighborEdges(em, node),
            };
            if (patch.MoveNodeEntity != Entity.Null)
            {
                TryBuildNetRecord(em, patch.MoveNodeEntity, out expected.MovedNodeState);
            }
            tx.InPlaceNetExpected[patch.Entity] = expected;
        }

        private static void RecordInPlacePatch(EntityManager em, GlobalUndoTransaction tx, in InPlaceNetRecord patch)
        {
            tx.InPlaceNetPatches[patch.Entity] = patch;
            if (!TryBuildNetRecord(em, patch.Entity, out InPlaceNetRecord after)) return;

            Entity node = patch.MoveNodeEntity != Entity.Null ? patch.MoveNodeEntity : after.IsNode ? patch.Entity : Entity.Null;
            var expected = new InPlaceNetExpectedState
            {
                EntityState = after,
                Neighbors = ReadLiveNeighborEdges(em, node),
            };
            if (patch.MoveNodeEntity != Entity.Null)
            {
                TryBuildNetRecord(em, patch.MoveNodeEntity, out expected.MovedNodeState);
            }
            tx.InPlaceNetExpected[patch.Entity] = expected;
        }

        private static Entity[] ReadLiveNeighborEdges(EntityManager em, Entity node)
        {
            if (!IsAlivePermanent(em, node) || !em.HasBuffer<ConnectedEdge>(node)) return null;
            DynamicBuffer<ConnectedEdge> buffer = em.GetBuffer<ConnectedEdge>(node, isReadOnly: true);
            var edges = new HashSet<Entity>();
            for (int i = 0; i < buffer.Length; i++)
            {
                Entity edge = buffer[i].m_Edge;
                if (IsAlivePermanent(em, edge)) edges.Add(edge);
            }
            return EntityOrder.Sorted(edges).ToArray();
        }

        private static bool MatchesRoadState(EntityManager em, Entity entity, in InPlaceNetRecord expected, bool allowPostDeleteNodeRotation)
        {
            return IsAlivePermanent(em, entity) &&
                   em.HasComponent<PrefabRef>(entity) &&
                   em.HasComponent<Edge>(entity) == expected.HasEdge &&
                   em.HasComponent<NetNode>(entity) == expected.IsNode &&
                   em.HasComponent<Curve>(entity) == expected.HasCurve &&
                   HasSameOwner(em, expected, entity) &&
                   !HasNetMutatedInPlace(em, entity, expected, ignoreNodeRotation: allowPostDeleteNodeRotation);
        }

        /// <summary>
        /// Validates that no external player/mod edits mutated our in-place targets.
        /// Before Phase 1 (<paramref name="beforeFirstWrite"/> = true), every field and neighbor set must match strictly.
        /// After Phase 1 (<paramref name="beforeFirstWrite"/> = false), Phase 1 has intentionally deleted our newly built
        /// branch edges — which causes CS2 to recalculate shared node rotation/elevation/composition and remove deleted
        /// edges from ConnectedEdge — so while unpaused we enforce liveness, ownership, and foreign-edge suppression
        /// without false-aborting on CS2's post-delete net recalculation; if the user paused mid-undo, we also re-verify
        /// geometry/prefab state.
        /// </summary>
        private static bool ValidateInPlacePatches(
            EntityManager em,
            GlobalUndoTransaction tx,
            bool beforeFirstWrite,
            bool pausedSincePhase0,
            out string conflictReason)
        {
            conflictReason = string.Empty;
            bool checkFullState = beforeFirstWrite || pausedSincePhase0 || tx.CreatedEntities.Count == 0;
            bool allowPostDeleteNodeRotation = !beforeFirstWrite && tx.CreatedEntities.Count > 0;
            foreach (var entry in tx.InPlaceNetPatches)
            {
                InPlaceNetRecord patch = entry.Value;
                if (!tx.InPlaceNetExpected.TryGetValue(entry.Key, out InPlaceNetExpectedState expected))
                {
                    conflictReason = $"missing-expected:{entry.Key.Index}";
                    return false;
                }

                if (!IsAlivePermanent(em, entry.Key) || !em.HasComponent<PrefabRef>(entry.Key) ||
                    em.HasComponent<Edge>(entry.Key) != expected.EntityState.HasEdge ||
                    em.HasComponent<NetNode>(entry.Key) != expected.EntityState.IsNode ||
                    !HasSameOwner(em, expected.EntityState, entry.Key))
                {
                    conflictReason = $"entity-dead-or-owner:{entry.Key.Index}";
                    return false;
                }

                if (expected.Facility != null && (IsHardProtected(em, entry.Key) ||
                    !IsAlivePermanent(em, patch.Prefab) ||
                    !expected.Facility.Matches(FacilityLayout.Read(em, entry.Key))))
                {
                    conflictReason = $"facility-layout:{entry.Key.Index}";
                    return false;
                }
                if (checkFullState && !MatchesRoadState(em, entry.Key, expected.EntityState, allowPostDeleteNodeRotation))
                {
                    conflictReason = $"entity-mutated:{entry.Key.Index}";
                    return false;
                }

                if (patch.MoveNodeEntity != Entity.Null)
                {
                    if (!IsAlivePermanent(em, patch.MoveNodeEntity) || !em.HasComponent<NetNode>(patch.MoveNodeEntity) ||
                        !HasSameOwner(em, expected.MovedNodeState, patch.MoveNodeEntity))
                    {
                        conflictReason = $"move-node-dead:{patch.MoveNodeEntity.Index}";
                        return false;
                    }
                    if (checkFullState && !MatchesRoadState(em, patch.MoveNodeEntity, expected.MovedNodeState, allowPostDeleteNodeRotation))
                    {
                        conflictReason = $"move-node-mutated:{patch.MoveNodeEntity.Index}";
                        return false;
                    }
                }

                Entity node = patch.MoveNodeEntity != Entity.Null ? patch.MoveNodeEntity : patch.IsNode ? entry.Key : Entity.Null;
                if (node == Entity.Null) continue;

                Entity[] current = ReadLiveNeighborEdges(em, node);
                if (current == null || expected.Neighbors == null)
                {
                    if (current != expected.Neighbors || patch.RequireSingleConnectedEdge)
                    {
                        conflictReason = $"neighbors-null:{node.Index}";
                        return false;
                    }
                    continue;
                }

                var allowed = new HashSet<Entity>(expected.Neighbors);
                if (!allowed.IsSupersetOf(current))
                {
                    conflictReason = $"foreign-edge-spliced:{node.Index}";
                    return false;
                }
                if (beforeFirstWrite && !allowed.SetEquals(current))
                {
                    conflictReason = $"neighbors-changed:{node.Index}";
                    return false;
                }
            }
            return true;
        }

        private static bool IsHardProtected(EntityManager em, Entity entity) =>
            em.HasComponent<MapTile>(entity) ||
            em.HasComponent<District>(entity) ||
            em.HasComponent<OverlayDistrict>(entity) ||
            em.HasComponent<Game.Objects.OutsideConnection>(entity) ||
            em.HasComponent<Game.Net.OutsideConnection>(entity) ||
            em.HasComponent<Game.Objects.ElectricityOutsideConnection>(entity) ||
            em.HasComponent<Game.Objects.WaterPipeOutsideConnection>(entity);

        private static void ExecuteDeleteCreatedPhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            GlobalUndoTransaction tx,
            GlobalUndoTransaction inverseTx,
            SnapshotReplay deletionUndo,
            EntityRemapTable remaps,
            List<Entity> awaitingDeletion,
            List<float3> refreshNetPositions,
            out int submitted,
            out int skipped)
        {
            submitted = 0;
            skipped = 0;
            var liveRoots = new List<Entity>(tx.CreatedEntities.Count);
            var parentOwnersToRefresh = new HashSet<Entity>();

            for (int i = 0; i < tx.CreatedEntities.Count; i++)
            {
                CreatedEntityRecord rec = tx.CreatedEntities[i];
                Entity target = remaps.Resolve(em, rec.Entity, rec.Prefab);
                if (target == Entity.Null || !em.Exists(target) || em.HasComponent<Deleted>(target) ||
                    em.HasComponent<Temp>(target) || IsHardProtected(em, target))
                {
                    skipped++;
                    continue;
                }

                Entity expectedOwner = remaps.Resolve(em, rec.OwnerEntity, Entity.Null);
                bool hasOwner = em.HasComponent<Owner>(target);
                if (hasOwner != rec.HasOwner ||
                    (hasOwner && em.GetComponentData<Owner>(target).m_Owner != expectedOwner) ||
                    (rec.Prefab != Entity.Null && (!em.HasComponent<PrefabRef>(target) ||
                        em.GetComponentData<PrefabRef>(target).m_Prefab != rec.Prefab)))
                {
                    skipped++;
                    continue;
                }

                liveRoots.Add(target);
                if (rec.HasOwner && expectedOwner != Entity.Null &&
                    em.Exists(expectedOwner) && !em.HasComponent<Deleted>(expectedOwner))
                {
                    parentOwnersToRefresh.Add(expectedOwner);
                }
            }

            if (liveRoots.Count == 0) return;

            DeletionPlan plan = Cascade.Plan(em, liveRoots);
            if (inverseTx != null && deletionUndo != null)
            {
                inverseTx.DeletedSnapshot = deletionUndo.MergeIntoDetachedSnapshot(
                    em, inverseTx.DeletedSnapshot, plan, null);
            }
            Cascade.Submit(em, ecb, plan, out _);
            awaitingDeletion.AddRange(plan.Submitted);

            foreach (Entity owner in parentOwnersToRefresh)
            {
                if (!plan.Submitted.Contains(owner) && !plan.Neighbors.Contains(owner) &&
                    !em.HasComponent<Deleted>(owner) && !em.HasComponent<Updated>(owner))
                {
                    ecb.AddComponent<Updated>(owner);
                }
            }

            if (tx.PreservedSplitRefreshTargets != null && tx.PreservedSplitRefreshTargets.Count > 0)
            {
                var refreshed = new HashSet<Entity>();
                for (int i = 0; i < tx.PreservedSplitRefreshTargets.Count; i++)
                {
                    Entity target = tx.PreservedSplitRefreshTargets[i];
                    if (target == Entity.Null || !refreshed.Add(target) ||
                        !em.Exists(target) || em.HasComponent<Deleted>(target) ||
                        plan.Submitted.Contains(target))
                    {
                        continue;
                    }

                    if (!plan.Neighbors.Contains(target) && !em.HasComponent<Updated>(target))
                    {
                        ecb.AddComponent<Updated>(target);
                    }

                    if (refreshNetPositions != null &&
                        em.HasComponent<Curve>(target) && em.HasComponent<Edge>(target) &&
                        !em.HasComponent<Owner>(target))
                    {
                        Bezier4x3 c = em.GetComponentData<Curve>(target).m_Bezier;
                        refreshNetPositions.Add(0.125f * c.a + 0.375f * c.b + 0.375f * c.c + 0.125f * c.d);
                    }
                    inverseTx?.PreservedSplitRefreshTargets.Add(target);
                }
            }

            foreach (Entity root in liveRoots)
            {
                if (plan.Submitted.Contains(root)) submitted++;
                else skipped++;
            }
        }

        private static void ExecuteInPlaceNetsPhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            GlobalUndoTransaction tx,
            GlobalUndoTransaction inverseTx,
            List<float3> restoredRoadMidpoints,
            out int restored,
            out int skipped)
        {
            restored = 0;
            skipped = 0;
            var toUpdate = new HashSet<Entity>();

            foreach (var kv in tx.InPlaceNetPatches)
            {
                InPlaceNetRecord rec = kv.Value;
                Entity e = rec.Entity;
                if (!IsAlivePermanent(em, e) || !IsAlivePermanent(em, rec.Prefab))
                {
                    skipped++;
                    continue;
                }

                if (tx.InPlaceNetExpected.TryGetValue(e, out var expected) && expected.Facility != null)
                {
                    // A facility change owns only the upgrade flags. Never rewrite geometry or other components.
                    if (inverseTx != null)
                    {
                        inverseTx.InPlaceNetPatches[e] = expected.EntityState;
                        expected.EntityState = rec;
                        inverseTx.InPlaceNetExpected[e] = expected;
                        inverseTx.HasSemanticUpgradeOrReplace = true;
                    }
                    SyncOptionalComponent(em, ecb, e, rec.HasUpgraded, new Upgraded { m_Flags = rec.UpgradedFlags });
                    toUpdate.Add(e);
                    if (rec.IsNode) CollectAdjacentEdgesForUpdate(em, e, toUpdate);
                    else
                    {
                        toUpdate.Add(rec.EdgeStart);
                        toUpdate.Add(rec.EdgeEnd);
                        CollectAdjacentEdgesForUpdate(em, rec.EdgeStart, toUpdate);
                        CollectAdjacentEdgesForUpdate(em, rec.EdgeEnd, toUpdate);
                    }
                    restored++;
                    continue;
                }

                InPlaceNetRecord inverseBefore = default;
                bool hasInverseBefore = inverseTx != null && TryBuildNetRecord(em, e, out inverseBefore);
                InPlaceNetRecord inverseMoveNodeBefore = default;
                bool hasInverseMoveNodeBefore = hasInverseBefore && rec.MoveNodeEntity != Entity.Null &&
                                                TryBuildNetRecord(em, rec.MoveNodeEntity, out inverseMoveNodeBefore);

                if (rec.MoveNodeEntity != Entity.Null && !TryRelocateCombineFarNode(em, ecb, e, rec, toUpdate))
                {
                    skipped++;
                    continue;
                }

                if (hasInverseBefore)
                {
                    inverseBefore.IsIncidentalBuildAdjustment = rec.IsIncidentalBuildAdjustment;
                    if (hasInverseMoveNodeBefore)
                    {
                        inverseBefore.MoveNodeEntity = rec.MoveNodeEntity;
                        inverseBefore.TargetNodePosition = inverseMoveNodeBefore.NodePosition;
                        inverseBefore.TargetNodeRotation = inverseMoveNodeBefore.NodeRotation;
                        inverseBefore.TargetNodeHasElevation = inverseMoveNodeBefore.HasElevation;
                        inverseBefore.TargetNodeElevation = inverseMoveNodeBefore.Elevation;
                        inverseBefore.TargetNodeHasUpgraded = inverseMoveNodeBefore.HasUpgraded;
                        inverseBefore.TargetNodeUpgradedFlags = inverseMoveNodeBefore.UpgradedFlags;
                        inverseBefore.TargetNodeHasRoundabout = inverseMoveNodeBefore.HasRoundabout;
                        inverseBefore.TargetNodeRoundaboutRadius = inverseMoveNodeBefore.RoundaboutRadius;
                        inverseBefore.TargetNodePrefab = inverseMoveNodeBefore.Prefab;
                        inverseBefore.RequireSingleConnectedEdge = rec.RequireSingleConnectedEdge;
                    }
                    inverseTx.InPlaceNetPatches[e] = inverseBefore;
                    if (rec.IsIncidentalBuildAdjustment)
                    {
                        inverseTx.HasRoadBuildReconciliation = true;
                    }
                    else
                    {
                        inverseTx.HasSemanticUpgradeOrReplace = true;
                    }

                    // Build expected state from the target record being applied by ECB (since ECB plays back later).
                    Entity expectedNode = rec.MoveNodeEntity != Entity.Null ? rec.MoveNodeEntity : rec.IsNode ? e : Entity.Null;
                    var expectedState = new InPlaceNetExpectedState
                    {
                        EntityState = rec,
                        Neighbors = ReadLiveNeighborEdges(em, expectedNode),
                    };
                    if (rec.MoveNodeEntity != Entity.Null)
                    {
                        expectedState.MovedNodeState = new InPlaceNetRecord
                        {
                            Entity = rec.MoveNodeEntity,
                            Prefab = IsAlivePermanent(em, rec.TargetNodePrefab) ? rec.TargetNodePrefab : inverseMoveNodeBefore.Prefab,
                            HasOwner = inverseMoveNodeBefore.HasOwner,
                            OwnerEntity = inverseMoveNodeBefore.OwnerEntity,
                            HasUpgraded = rec.TargetNodeHasUpgraded,
                            UpgradedFlags = rec.TargetNodeUpgradedFlags,
                            HasRoundabout = rec.TargetNodeHasRoundabout,
                            RoundaboutRadius = rec.TargetNodeRoundaboutRadius,
                            HasElevation = rec.TargetNodeHasElevation,
                            Elevation = rec.TargetNodeElevation,
                            IsNode = true,
                            NodePosition = rec.TargetNodePosition,
                            NodeRotation = rec.TargetNodeRotation,
                        };
                    }
                    inverseTx.InPlaceNetExpected[e] = expectedState;
                }

                if (em.HasComponent<PrefabRef>(e))
                {
                    ecb.SetComponent(e, new PrefabRef { m_Prefab = rec.Prefab });
                }

                SyncOptionalComponent(em, ecb, e, rec.HasUpgraded, new Upgraded { m_Flags = rec.UpgradedFlags });
                SyncOptionalComponent(em, ecb, e, rec.HasRoundabout, new Roundabout { m_Radius = rec.RoundaboutRadius });
                SyncOptionalComponent(em, ecb, e, rec.HasCustomColor, new NetCustomColorVariation { m_ColorSet = rec.CustomColor });
                SyncOptionalComponent(em, ecb, e, rec.HasElevation, new NetElevation { m_Elevation = rec.Elevation });

                if (rec.HasCurve && em.HasComponent<Curve>(e))
                {
                    ecb.SetComponent(e, new Curve { m_Bezier = rec.Curve, m_Length = rec.CurveLength });
                }

                if (rec.HasEdge && em.HasComponent<Edge>(e))
                {
                    Edge liveEdge = em.GetComponentData<Edge>(e);
                    if (rec.EdgeStart != Entity.Null && rec.EdgeEnd != Entity.Null && rec.EdgeStart != rec.EdgeEnd &&
                        IsAlivePermanent(em, rec.EdgeStart) && IsAlivePermanent(em, rec.EdgeEnd) &&
                        GlobalUndoPolicy.ShouldRestoreReversedEdgeEndpoints(
                            rec.EdgeStart.Index, rec.EdgeStart.Version,
                            rec.EdgeEnd.Index, rec.EdgeEnd.Version,
                            liveEdge.m_Start.Index, liveEdge.m_Start.Version,
                            liveEdge.m_End.Index, liveEdge.m_End.Version))
                    {
                        ecb.SetComponent(e, new Edge { m_Start = rec.EdgeStart, m_End = rec.EdgeEnd });
                    }
                    if (liveEdge.m_Start != Entity.Null) toUpdate.Add(liveEdge.m_Start);
                    if (liveEdge.m_End != Entity.Null) toUpdate.Add(liveEdge.m_End);
                    if (rec.EdgeStart != Entity.Null) toUpdate.Add(rec.EdgeStart);
                    if (rec.EdgeEnd != Entity.Null) toUpdate.Add(rec.EdgeEnd);
                }

                if (rec.IsNode && em.HasComponent<NetNode>(e))
                {
                    ecb.SetComponent(e, new NetNode { m_Position = rec.NodePosition, m_Rotation = rec.NodeRotation });
                    CollectAdjacentEdgesForUpdate(em, e, toUpdate);
                }

                if (rec.HasSubReplacements)
                {
                    DynamicBuffer<SubReplacement> dstBuf = em.HasBuffer<SubReplacement>(e)
                        ? ecb.SetBuffer<SubReplacement>(e)
                        : ecb.AddBuffer<SubReplacement>(e);
                    if (rec.SubReplacements != null)
                    {
                        for (int s = 0; s < rec.SubReplacements.Length; s++)
                        {
                            dstBuf.Add(rec.SubReplacements[s]);
                        }
                    }
                }
                else if (em.HasBuffer<SubReplacement>(e))
                {
                    ecb.RemoveComponent<SubReplacement>(e);
                }

                toUpdate.Add(e);
                if (restoredRoadMidpoints != null && rec.HasCurve && rec.HasEdge && !em.HasComponent<Owner>(e))
                {
                    restoredRoadMidpoints.Add(0.125f * rec.Curve.a + 0.375f * rec.Curve.b + 0.375f * rec.Curve.c + 0.125f * rec.Curve.d);
                }
                restored++;
            }

            foreach (Entity u in toUpdate)
            {
                if (IsAlivePermanent(em, u) && !em.HasComponent<Updated>(u))
                {
                    ecb.AddComponent<Updated>(u);
                }
            }
        }

        private static bool TryRelocateCombineFarNode(
            EntityManager em,
            EntityCommandBuffer ecb,
            Entity edgeEntity,
            in InPlaceNetRecord rec,
            HashSet<Entity> toUpdate)
        {
            Entity moveNode = rec.MoveNodeEntity;
            if (!IsAlivePermanent(em, moveNode) || !em.HasComponent<NetNode>(moveNode)) return false;

            if (rec.HasEdge)
            {
                if (!em.HasComponent<Edge>(edgeEntity)) return false;
                Edge liveEdge = em.GetComponentData<Edge>(edgeEntity);
                bool sameEndpoints =
                    (liveEdge.m_Start == rec.EdgeStart && liveEdge.m_End == rec.EdgeEnd) ||
                    GlobalUndoPolicy.ShouldRestoreReversedEdgeEndpoints(
                        rec.EdgeStart.Index, rec.EdgeStart.Version,
                        rec.EdgeEnd.Index, rec.EdgeEnd.Version,
                        liveEdge.m_Start.Index, liveEdge.m_Start.Version,
                        liveEdge.m_End.Index, liveEdge.m_End.Version);
                if (!sameEndpoints) return false;
            }

            if (rec.RequireSingleConnectedEdge)
            {
                if (!em.HasBuffer<ConnectedEdge>(moveNode)) return false;
                DynamicBuffer<ConnectedEdge> conn = em.GetBuffer<ConnectedEdge>(moveNode, isReadOnly: true);
                int liveCount = 0;
                for (int c = 0; c < conn.Length; c++)
                {
                    Entity ce = conn[c].m_Edge;
                    if (!IsAlivePermanent(em, ce)) continue;
                    if (ce != edgeEntity) return false;
                    liveCount++;
                }
                if (liveCount != 1) return false;
            }

            ecb.SetComponent(moveNode, new NetNode
            {
                m_Position = rec.TargetNodePosition,
                m_Rotation = rec.TargetNodeRotation,
            });
            if (IsAlivePermanent(em, rec.TargetNodePrefab) && em.HasComponent<PrefabRef>(moveNode))
            {
                ecb.SetComponent(moveNode, new PrefabRef { m_Prefab = rec.TargetNodePrefab });
            }
            SyncOptionalComponent(em, ecb, moveNode, rec.TargetNodeHasUpgraded, new Upgraded { m_Flags = rec.TargetNodeUpgradedFlags });
            SyncOptionalComponent(em, ecb, moveNode, rec.TargetNodeHasRoundabout, new Roundabout { m_Radius = rec.TargetNodeRoundaboutRadius });
            SyncOptionalComponent(em, ecb, moveNode, rec.TargetNodeHasElevation, new NetElevation { m_Elevation = rec.TargetNodeElevation });
            toUpdate.Add(moveNode);
            return true;
        }

        private static void CollectAdjacentEdgesForUpdate(EntityManager em, Entity node, HashSet<Entity> toUpdate)
        {
            if (!em.HasBuffer<ConnectedEdge>(node)) return;
            DynamicBuffer<ConnectedEdge> connEdges = em.GetBuffer<ConnectedEdge>(node, isReadOnly: true);
            for (int c = 0; c < connEdges.Length; c++)
            {
                Entity adj = connEdges[c].m_Edge;
                if (!IsAlivePermanent(em, adj)) continue;
                toUpdate.Add(adj);
                if (em.HasComponent<Edge>(adj))
                {
                    Edge adjEdge = em.GetComponentData<Edge>(adj);
                    if (adjEdge.m_Start != Entity.Null) toUpdate.Add(adjEdge.m_Start);
                    if (adjEdge.m_End != Entity.Null) toUpdate.Add(adjEdge.m_End);
                }
            }
        }

        private static void SyncOptionalComponent<T>(EntityManager em, EntityCommandBuffer ecb, Entity e, bool shouldHave, T value)
            where T : unmanaged, IComponentData
        {
            if (shouldHave)
            {
                if (em.HasComponent<T>(e)) ecb.SetComponent(e, value);
                else ecb.AddComponent(e, value);
            }
            else if (em.HasComponent<T>(e))
            {
                ecb.RemoveComponent<T>(e);
            }
        }
    }
}
