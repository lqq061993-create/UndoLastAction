using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using NetNode = Game.Net.Node;
using ObjElevation = Game.Objects.Elevation;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private readonly List<UndoBuildingRefreshTarget> m_PendingInPlaceRefreshBuildings = new List<UndoBuildingRefreshTarget>();

        public bool TryConsumeInPlaceBuildingRefresh(List<UndoBuildingRefreshTarget> dstBuildings)
        {
            if (m_PendingInPlaceRefreshBuildings.Count == 0)
            {
                return false;
            }
            if (dstBuildings != null)
            {
                dstBuildings.AddRange(m_PendingInPlaceRefreshBuildings);
            }
            m_PendingInPlaceRefreshBuildings.Clear();
            return true;
        }

        private static void ConfirmRelocatePostApply(
            EntityManager em,
            GlobalUndoTransaction tx,
            in GlobalUndoTrackOptions opts)
        {
            if (tx.PendingRelocateCandidates == null || tx.PendingRelocateCandidates.Count == 0)
            {
                return;
            }

            if (!opts.TrackRelocate)
            {
                tx.PendingRelocateCandidates.Clear();
                return;
            }

            foreach (var kv in tx.PendingRelocateCandidates)
            {
                Entity orig = kv.Key;
                InPlaceObjectRelocateRecord rec = kv.Value;
                if (!IsAlivePermanent(em, orig) || tx.CapturedDeletedOriginals.Contains(orig) ||
                    !em.HasComponent<Game.Objects.Transform>(orig) || !em.HasComponent<PrefabRef>(orig))
                {
                    continue;
                }

                if (em.GetComponentData<PrefabRef>(orig).m_Prefab != rec.Prefab)
                {
                    continue;
                }

                var liveTr = em.GetComponentData<Game.Objects.Transform>(orig);
                bool liveHasElev = em.HasComponent<ObjElevation>(orig);
                ObjElevation liveElev = liveHasElev ? em.GetComponentData<ObjElevation>(orig) : default;
                bool liveHasAttached = em.HasComponent<Game.Objects.Attached>(orig);
                Entity liveAttachedParent = liveHasAttached ? em.GetComponentData<Game.Objects.Attached>(orig).m_Parent : Entity.Null;

                bool posMoved = math.distancesq(liveTr.m_Position, rec.TargetPosition) > 1e-4f;
                bool rotChanged = math.abs(math.dot(liveTr.m_Rotation.value, rec.TargetRotation.value)) < 0.9999f;
                bool elevChanged = liveHasElev != rec.TargetHasElevation ||
                    (liveHasElev && (math.abs(liveElev.m_Elevation - rec.TargetElevation) > 1e-3f ||
                                     liveElev.m_Flags != rec.TargetElevationFlags));
                if (!posMoved && !rotChanged && !elevChanged)
                {
                    continue;
                }

                rec.ExpectedPosition = liveTr.m_Position;
                rec.ExpectedRotation = liveTr.m_Rotation;
                rec.ExpectedHasElevation = liveHasElev;
                rec.ExpectedElevation = liveElev.m_Elevation;
                rec.ExpectedElevationFlags = liveElev.m_Flags;
                rec.ExpectedHasAttached = liveHasAttached;
                rec.ExpectedAttachedParent = liveAttachedParent;
                tx.RelocatePatches[orig] = rec;
            }

            tx.PendingRelocateCandidates.Clear();
        }

        private static bool MatchesRelocateExpectedState(
            EntityManager em,
            Entity target,
            in InPlaceObjectRelocateRecord rec,
            EntityRemapTable remaps)
        {
            if (!IsAlivePermanent(em, target) || !em.Exists(rec.Prefab) ||
                !em.HasComponent<Game.Objects.Transform>(target) || !em.HasComponent<PrefabRef>(target))
            {
                return false;
            }

            if (em.GetComponentData<PrefabRef>(target).m_Prefab != rec.Prefab)
            {
                return false;
            }

            Entity expectedOwner = rec.HasOwner ? remaps.Resolve(em, rec.OwnerEntity, Entity.Null) : Entity.Null;
            bool hasOwner = em.HasComponent<Owner>(target);
            if (hasOwner != rec.HasOwner ||
                (hasOwner && (em.GetComponentData<Owner>(target).m_Owner != expectedOwner || !IsAlivePermanent(em, expectedOwner))))
            {
                return false;
            }

            var liveTr = em.GetComponentData<Game.Objects.Transform>(target);
            if (math.distancesq(liveTr.m_Position, rec.ExpectedPosition) > 0.05f * 0.05f ||
                math.abs(math.dot(liveTr.m_Rotation.value, rec.ExpectedRotation.value)) < 0.999f)
            {
                return false;
            }

            return true;
        }

        private static void ExecuteInPlaceObjectsPhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            GlobalUndoTransaction tx,
            GlobalUndoTransaction inverseTx,
            EntityRemapTable remaps,
            List<UndoBuildingRefreshTarget> refreshBuildings,
            out int restored,
            out int skipped)
        {
            restored = 0;
            skipped = 0;

            foreach (var kv in tx.RelocatePatches)
            {
                InPlaceObjectRelocateRecord rec = kv.Value;
                Entity target = remaps.Resolve(em, rec.Entity, rec.Prefab);
                if (!MatchesRelocateExpectedState(em, target, in rec, remaps))
                {
                    skipped++;
                    continue;
                }

                Entity resolvedOwner = rec.HasOwner ? remaps.Resolve(em, rec.OwnerEntity, Entity.Null) : Entity.Null;
                Entity attachedParent = rec.TargetHasAttached ? remaps.Resolve(em, rec.TargetAttachedParent, Entity.Null) : Entity.Null;
                if (attachedParent != Entity.Null && !IsAlivePermanent(em, attachedParent))
                {
                    attachedParent = Entity.Null;
                }

                var oldTr = em.GetComponentData<Game.Objects.Transform>(target);
                var newTr = new Game.Objects.Transform
                {
                    m_Position = rec.TargetPosition,
                    m_Rotation = rec.TargetRotation,
                };
                quaternion invOldRot = math.inverse(oldTr.m_Rotation);

                var markedUpdated = new HashSet<Entity>(32);
                Entity oldRoadEdge = em.HasComponent<Game.Buildings.Building>(target)
                    ? em.GetComponentData<Game.Buildings.Building>(target).m_RoadEdge
                    : Entity.Null;
                if (IsAlivePermanent(em, oldRoadEdge) && em.HasComponent<Edge>(oldRoadEdge))
                {
                    MarkEntityAndEndpointsUpdated(em, ecb, markedUpdated, oldRoadEdge);
                }

                // True in-place rigid-body relocate: mutate the live permanent entity directly without
                // emitting CreationDefinition(Relocate), which would set Hidden on m_Original and spawn
                // an incomplete duplicate when CreationFlags.Permanent bypasses ApplyObjectsSystem.
                ecb.SetComponent(target, newTr);

                if (rec.TargetHasElevation)
                {
                    var elev = new ObjElevation
                    {
                        m_Elevation = rec.TargetElevation,
                        m_Flags = rec.TargetElevationFlags,
                    };
                    if (em.HasComponent<ObjElevation>(target))
                    {
                        ecb.SetComponent(target, elev);
                    }
                    else
                    {
                        ecb.AddComponent(target, elev);
                    }
                }
                else if (em.HasComponent<ObjElevation>(target))
                {
                    ecb.RemoveComponent<ObjElevation>(target);
                }

                if (attachedParent != Entity.Null && rec.TargetHasAttached)
                {
                    Game.Objects.Attached att = em.HasComponent<Game.Objects.Attached>(target)
                        ? em.GetComponentData<Game.Objects.Attached>(target)
                        : default;
                    att.m_Parent = attachedParent;
                    if (em.HasComponent<Game.Objects.Attached>(target))
                    {
                        ecb.SetComponent(target, att);
                    }
                    else
                    {
                        ecb.AddComponent(target, att);
                    }
                }
                else if (!rec.TargetHasAttached && em.HasComponent<Game.Objects.Attached>(target))
                {
                    ecb.RemoveComponent<Game.Objects.Attached>(target);
                }

                if (em.HasComponent<Game.Tools.Hidden>(target))
                {
                    ecb.RemoveComponent<Game.Tools.Hidden>(target);
                }
                MarkInPlaceUpdated(em, ecb, markedUpdated, target);

                var hierarchyOwners = new HashSet<Entity>(16);
                CollectHierarchyOwners(em, target, hierarchyOwners);

                var visitedOwners = new HashSet<Entity>(hierarchyOwners.Count);
                var movedNetNodes = new HashSet<Entity>(32);
                var movedNetEdges = new HashSet<Entity>(32);
                var movedAreas = new HashSet<Entity>(8);
                var externalEdgePruneMap = new Dictionary<Entity, HashSet<Entity>>();

                RelocateOwnedHierarchyInPlace(
                    em,
                    ecb,
                    target,
                    oldTr.m_Position,
                    invOldRot,
                    newTr.m_Position,
                    newTr.m_Rotation,
                    hierarchyOwners,
                    visitedOwners,
                    movedNetNodes,
                    movedNetEdges,
                    movedAreas,
                    markedUpdated,
                    externalEdgePruneMap);

                foreach (var pruneKv in externalEdgePruneMap)
                {
                    Entity extEdge = pruneKv.Key;
                    HashSet<Entity> pruneNodes = pruneKv.Value;
                    if (!IsAlivePermanent(em, extEdge) || !em.HasBuffer<Game.Net.ConnectedNode>(extEdge))
                    {
                        continue;
                    }

                    DynamicBuffer<Game.Net.ConnectedNode> existingCn = em.GetBuffer<Game.Net.ConnectedNode>(extEdge, true);
                    bool anyRemoved = false;
                    for (int k = 0; k < existingCn.Length; k++)
                    {
                        if (pruneNodes.Contains(existingCn[k].m_Node))
                        {
                            anyRemoved = true;
                            break;
                        }
                    }

                    if (anyRemoved)
                    {
                        DynamicBuffer<Game.Net.ConnectedNode> rewrittenCn = ecb.SetBuffer<Game.Net.ConnectedNode>(extEdge);
                        for (int k = 0; k < existingCn.Length; k++)
                        {
                            if (!pruneNodes.Contains(existingCn[k].m_Node))
                            {
                                rewrittenCn.Add(existingCn[k]);
                            }
                        }
                    }

                    MarkEntityAndEndpointsUpdated(em, ecb, markedUpdated, extEdge);
                }

                if (rec.HasBuilding && refreshBuildings != null)
                {
                    refreshBuildings.Add(new UndoBuildingRefreshTarget(
                        rec.Prefab, rec.TargetPosition, rec.TargetRotation, "relocate",
                        oldRoadEdge != Entity.Null ? oldRoadEdge : rec.OriginalRoadEdge));
                }

                if (inverseTx != null)
                {
                    inverseTx.RelocatePatches[target] = new InPlaceObjectRelocateRecord
                    {
                        Entity = target,
                        Prefab = rec.Prefab,
                        HasOwner = rec.HasOwner,
                        OwnerEntity = resolvedOwner,
                        HasBuilding = rec.HasBuilding,
                        OriginalRoadEdge = oldRoadEdge != Entity.Null ? oldRoadEdge : rec.OriginalRoadEdge,
                        Seed = rec.Seed,
                        HasColorVariation = rec.HasColorVariation,
                        ColorVariationNumber = rec.ColorVariationNumber,
                        TargetPosition = rec.ExpectedPosition,
                        TargetRotation = rec.ExpectedRotation,
                        TargetHasElevation = rec.ExpectedHasElevation,
                        TargetElevation = rec.ExpectedElevation,
                        TargetElevationFlags = rec.ExpectedElevationFlags,
                        TargetHasAttached = rec.ExpectedHasAttached,
                        TargetAttachedParent = rec.ExpectedAttachedParent,
                        ExpectedPosition = rec.TargetPosition,
                        ExpectedRotation = rec.TargetRotation,
                        ExpectedHasElevation = rec.TargetHasElevation,
                        ExpectedElevation = rec.TargetElevation,
                        ExpectedElevationFlags = rec.TargetElevationFlags,
                        ExpectedHasAttached = attachedParent != Entity.Null && rec.TargetHasAttached,
                        ExpectedAttachedParent = attachedParent,
                    };
                }

                restored++;
            }
        }

        private static float3 RigidTransformPoint(
            float3 point,
            float3 oldOrigin,
            quaternion invOldRot,
            float3 newOrigin,
            quaternion newRot) =>
            newOrigin + math.rotate(newRot, math.rotate(invOldRot, point - oldOrigin));

        private static quaternion RigidTransformRotation(
            quaternion rot,
            quaternion invOldRot,
            quaternion newRot) =>
            math.normalize(math.mul(newRot, math.mul(invOldRot, rot)));

        private static void MarkInPlaceUpdated(
            EntityManager em,
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity entity)
        {
            if (IsAlivePermanent(em, entity) && marked.Add(entity))
            {
                ecb.AddComponent<Updated>(entity);
            }
        }

        private static void MarkEntityAndEndpointsUpdated(
            EntityManager em,
            EntityCommandBuffer ecb,
            HashSet<Entity> marked,
            Entity edgeEntity)
        {
            if (!IsAlivePermanent(em, edgeEntity))
            {
                return;
            }
            MarkInPlaceUpdated(em, ecb, marked, edgeEntity);
            if (em.HasComponent<Edge>(edgeEntity))
            {
                Edge e = em.GetComponentData<Edge>(edgeEntity);
                MarkInPlaceUpdated(em, ecb, marked, e.m_Start);
                MarkInPlaceUpdated(em, ecb, marked, e.m_End);
            }
        }

        private static void CollectHierarchyOwners(EntityManager em, Entity root, HashSet<Entity> owners)
        {
            if (!IsAlivePermanent(em, root) || !owners.Add(root))
            {
                return;
            }

            if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(root))
            {
                var upgrades = em.GetBuffer<Game.Buildings.InstalledUpgrade>(root, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    CollectHierarchyOwners(em, upgrades[i].m_Upgrade, owners);
                }
            }

            if (em.HasBuffer<Game.Objects.SubObject>(root))
            {
                var subObjs = em.GetBuffer<Game.Objects.SubObject>(root, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    CollectHierarchyOwners(em, subObjs[i].m_SubObject, owners);
                }
            }
        }

        private static bool IsOwnedByHierarchy(EntityManager em, Entity entity, HashSet<Entity> hierarchyOwners)
        {
            Entity cur = entity;
            for (int depth = 0; depth < 16 && cur != Entity.Null && em.Exists(cur); depth++)
            {
                if (hierarchyOwners.Contains(cur))
                {
                    return true;
                }
                if (!em.HasComponent<Owner>(cur))
                {
                    break;
                }
                cur = em.GetComponentData<Owner>(cur).m_Owner;
            }
            return false;
        }

        private static void RelocateNetNodeInPlace(
            EntityManager em,
            EntityCommandBuffer ecb,
            Entity node,
            float3 oldOrigin,
            quaternion invOldRot,
            float3 newOrigin,
            quaternion newRot,
            HashSet<Entity> hierarchyOwners,
            HashSet<Entity> movedNetNodes,
            HashSet<Entity> markedUpdated,
            Dictionary<Entity, HashSet<Entity>> externalEdgePruneMap)
        {
            if (!IsAlivePermanent(em, node) || !em.HasComponent<NetNode>(node) || !movedNetNodes.Add(node))
            {
                return;
            }

            NetNode nodeComp = em.GetComponentData<NetNode>(node);
            nodeComp.m_Position = RigidTransformPoint(nodeComp.m_Position, oldOrigin, invOldRot, newOrigin, newRot);
            nodeComp.m_Rotation = RigidTransformRotation(nodeComp.m_Rotation, invOldRot, newRot);
            ecb.SetComponent(node, nodeComp);
            MarkInPlaceUpdated(em, ecb, markedUpdated, node);

            if (em.HasBuffer<ConnectedEdge>(node))
            {
                DynamicBuffer<ConnectedEdge> connEdges = em.GetBuffer<ConnectedEdge>(node, true);
                for (int i = 0; i < connEdges.Length; i++)
                {
                    Entity connEdge = connEdges[i].m_Edge;
                    if (!IsAlivePermanent(em, connEdge) || !em.HasComponent<Edge>(connEdge) ||
                        IsOwnedByHierarchy(em, connEdge, hierarchyOwners))
                    {
                        continue;
                    }

                    if (!externalEdgePruneMap.TryGetValue(connEdge, out HashSet<Entity> pruneSet))
                    {
                        pruneSet = new HashSet<Entity>(4);
                        externalEdgePruneMap[connEdge] = pruneSet;
                    }
                    pruneSet.Add(node);
                }
            }
        }

        private static void RelocateOwnedHierarchyInPlace(
            EntityManager em,
            EntityCommandBuffer ecb,
            Entity owner,
            float3 oldOrigin,
            quaternion invOldRot,
            float3 newOrigin,
            quaternion newRot,
            HashSet<Entity> hierarchyOwners,
            HashSet<Entity> visitedOwners,
            HashSet<Entity> movedNetNodes,
            HashSet<Entity> movedNetEdges,
            HashSet<Entity> movedAreas,
            HashSet<Entity> markedUpdated,
            Dictionary<Entity, HashSet<Entity>> externalEdgePruneMap)
        {
            if (!IsAlivePermanent(em, owner) || !visitedOwners.Add(owner))
            {
                return;
            }

            if (em.HasBuffer<Game.Net.SubNet>(owner))
            {
                DynamicBuffer<Game.Net.SubNet> subNets = em.GetBuffer<Game.Net.SubNet>(owner, true);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity subNet = subNets[i].m_SubNet;
                    if (!IsAlivePermanent(em, subNet))
                    {
                        continue;
                    }

                    if (em.HasComponent<Edge>(subNet))
                    {
                        if (!movedNetEdges.Add(subNet))
                        {
                            continue;
                        }

                        if (em.HasComponent<Curve>(subNet))
                        {
                            Curve oldCurve = em.GetComponentData<Curve>(subNet);
                            Bezier4x3 movedBezier = new Bezier4x3
                            {
                                a = RigidTransformPoint(oldCurve.m_Bezier.a, oldOrigin, invOldRot, newOrigin, newRot),
                                b = RigidTransformPoint(oldCurve.m_Bezier.b, oldOrigin, invOldRot, newOrigin, newRot),
                                c = RigidTransformPoint(oldCurve.m_Bezier.c, oldOrigin, invOldRot, newOrigin, newRot),
                                d = RigidTransformPoint(oldCurve.m_Bezier.d, oldOrigin, invOldRot, newOrigin, newRot),
                            };
                            float movedLen = MathUtils.Length(movedBezier);
                            if (!math.isfinite(movedLen) || movedLen <= 0f)
                            {
                                movedLen = oldCurve.m_Length;
                            }
                            ecb.SetComponent(subNet, new Curve { m_Bezier = movedBezier, m_Length = movedLen });
                        }
                        MarkInPlaceUpdated(em, ecb, markedUpdated, subNet);

                        Edge edge = em.GetComponentData<Edge>(subNet);
                        if (IsOwnedByHierarchy(em, edge.m_Start, hierarchyOwners))
                        {
                            RelocateNetNodeInPlace(
                                em, ecb, edge.m_Start, oldOrigin, invOldRot, newOrigin, newRot,
                                hierarchyOwners, movedNetNodes, markedUpdated, externalEdgePruneMap);
                        }
                        if (IsOwnedByHierarchy(em, edge.m_End, hierarchyOwners))
                        {
                            RelocateNetNodeInPlace(
                                em, ecb, edge.m_End, oldOrigin, invOldRot, newOrigin, newRot,
                                hierarchyOwners, movedNetNodes, markedUpdated, externalEdgePruneMap);
                        }
                    }
                    else if (em.HasComponent<NetNode>(subNet))
                    {
                        RelocateNetNodeInPlace(
                            em, ecb, subNet, oldOrigin, invOldRot, newOrigin, newRot,
                            hierarchyOwners, movedNetNodes, markedUpdated, externalEdgePruneMap);
                    }
                }
            }

            if (em.HasBuffer<Game.Areas.SubArea>(owner))
            {
                DynamicBuffer<Game.Areas.SubArea> subAreas = em.GetBuffer<Game.Areas.SubArea>(owner, true);
                for (int i = 0; i < subAreas.Length; i++)
                {
                    Entity subArea = subAreas[i].m_Area;
                    if (!IsAlivePermanent(em, subArea) || !movedAreas.Add(subArea))
                    {
                        continue;
                    }

                    if (em.HasBuffer<Game.Areas.Node>(subArea))
                    {
                        DynamicBuffer<Game.Areas.Node> oldNodes = em.GetBuffer<Game.Areas.Node>(subArea, true);
                        DynamicBuffer<Game.Areas.Node> newNodes = ecb.SetBuffer<Game.Areas.Node>(subArea);
                        for (int n = 0; n < oldNodes.Length; n++)
                        {
                            Game.Areas.Node areaNode = oldNodes[n];
                            areaNode.m_Position = RigidTransformPoint(areaNode.m_Position, oldOrigin, invOldRot, newOrigin, newRot);
                            newNodes.Add(areaNode);
                        }
                    }
                    MarkInPlaceUpdated(em, ecb, markedUpdated, subArea);
                }
            }

            // Transform physical InstalledUpgrades explicitly before recursing into SubObjects, so regular
            // non-upgrade SubObjects rely on vanilla SubObjectSystem's owner-driven relocation while still
            // having their owned SubNets/SubAreas moved here.
            if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(owner))
            {
                DynamicBuffer<Game.Buildings.InstalledUpgrade> upgrades = em.GetBuffer<Game.Buildings.InstalledUpgrade>(owner, true);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    Entity upg = upgrades[i].m_Upgrade;
                    if (!IsAlivePermanent(em, upg))
                    {
                        continue;
                    }

                    if (em.HasComponent<Game.Objects.Transform>(upg))
                    {
                        var upgTr = em.GetComponentData<Game.Objects.Transform>(upg);
                        ecb.SetComponent(upg, new Game.Objects.Transform
                        {
                            m_Position = RigidTransformPoint(upgTr.m_Position, oldOrigin, invOldRot, newOrigin, newRot),
                            m_Rotation = RigidTransformRotation(upgTr.m_Rotation, invOldRot, newRot),
                        });
                    }
                    if (em.HasComponent<Game.Tools.Hidden>(upg))
                    {
                        ecb.RemoveComponent<Game.Tools.Hidden>(upg);
                    }
                    MarkInPlaceUpdated(em, ecb, markedUpdated, upg);

                    RelocateOwnedHierarchyInPlace(
                        em, ecb, upg, oldOrigin, invOldRot, newOrigin, newRot,
                        hierarchyOwners, visitedOwners, movedNetNodes, movedNetEdges, movedAreas,
                        markedUpdated, externalEdgePruneMap);
                }
            }

            if (em.HasBuffer<Game.Objects.SubObject>(owner))
            {
                DynamicBuffer<Game.Objects.SubObject> subObjs = em.GetBuffer<Game.Objects.SubObject>(owner, true);
                for (int i = 0; i < subObjs.Length; i++)
                {
                    Entity subObj = subObjs[i].m_SubObject;
                    if (!IsAlivePermanent(em, subObj))
                    {
                        continue;
                    }

                    RelocateOwnedHierarchyInPlace(
                        em, ecb, subObj, oldOrigin, invOldRot, newOrigin, newRot,
                        hierarchyOwners, visitedOwners, movedNetNodes, movedNetEdges, movedAreas,
                        markedUpdated, externalEdgePruneMap);
                }
            }
        }
    }
}
