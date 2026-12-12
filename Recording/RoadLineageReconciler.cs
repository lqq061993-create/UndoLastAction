using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Game.Vehicles;
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private const float NodeReplacementMatchRadiusSq = 0.50f * 0.50f;
        private const float EdgeEndpointMatchRadiusSq = 0.50f * 0.50f;
        private const float EdgeReplacementMaxLengthDelta = 0.75f;

        private static bool IsDeletedOrMissing(EntityManager em, Entity e) =>
            e == Entity.Null || !em.Exists(e) || em.HasComponent<Deleted>(e);

        private static bool IsAlivePermanent(EntityManager em, Entity e) =>
            e != Entity.Null && em.Exists(e) && !em.HasComponent<Deleted>(e) && !em.HasComponent<Temp>(e);

        private static bool HasSameOwner(EntityManager em, in InPlaceNetRecord oldMeta, Entity newEnt)
        {
            bool newHasOwner = em.HasComponent<Owner>(newEnt);
            Entity newOwner = newHasOwner ? em.GetComponentData<Owner>(newEnt).m_Owner : Entity.Null;
            return oldMeta.HasOwner == newHasOwner && (!oldMeta.HasOwner || oldMeta.OwnerEntity == newOwner);
        }

        private static bool IsSemanticNetMutation(EntityManager em, Entity entity, in InPlaceNetRecord before, string toolId)
        {
            if (GlobalUndoPolicy.IsUpgradeToolId(toolId)) return true;
            if (em.HasComponent<PrefabRef>(entity) && em.GetComponentData<PrefabRef>(entity).m_Prefab != before.Prefab) return true;

            bool liveHasUpgraded = em.HasComponent<Upgraded>(entity);
            if (liveHasUpgraded != before.HasUpgraded) return true;
            if (liveHasUpgraded)
            {
                CompositionFlags liveFlags = em.GetComponentData<Upgraded>(entity).m_Flags;
                if (liveFlags.m_General != before.UpgradedFlags.m_General ||
                    liveFlags.m_Left != before.UpgradedFlags.m_Left ||
                    liveFlags.m_Right != before.UpgradedFlags.m_Right)
                {
                    return true;
                }
            }

            bool liveHasRoundabout = em.HasComponent<Roundabout>(entity);
            if (liveHasRoundabout != before.HasRoundabout ||
                (liveHasRoundabout && math.abs(em.GetComponentData<Roundabout>(entity).m_Radius - before.RoundaboutRadius) > 1e-3f))
            {
                return true;
            }

            bool liveHasCustomColor = em.HasComponent<NetCustomColorVariation>(entity);
            if (liveHasCustomColor != before.HasCustomColor ||
                (liveHasCustomColor && em.GetComponentData<NetCustomColorVariation>(entity).m_ColorSet != before.CustomColor))
            {
                return true;
            }

            bool liveHasSubRep = em.HasBuffer<SubReplacement>(entity);
            if (liveHasSubRep != before.HasSubReplacements) return true;
            if (liveHasSubRep)
            {
                DynamicBuffer<SubReplacement> liveBuf = em.GetBuffer<SubReplacement>(entity, isReadOnly: true);
                int beforeLen = before.SubReplacements != null ? before.SubReplacements.Length : 0;
                if (liveBuf.Length != beforeLen) return true;
                for (int i = 0; i < beforeLen; i++)
                {
                    if (!liveBuf[i].Equals(before.SubReplacements[i])) return true;
                }
            }

            if (before.HasEdge && em.HasComponent<Edge>(entity))
            {
                Edge liveEdge = em.GetComponentData<Edge>(entity);
                if (GlobalUndoPolicy.ShouldRestoreReversedEdgeEndpoints(
                        before.EdgeStart.Index, before.EdgeStart.Version,
                        before.EdgeEnd.Index, before.EdgeEnd.Version,
                        liveEdge.m_Start.Index, liveEdge.m_Start.Version,
                        liveEdge.m_End.Index, liveEdge.m_End.Version))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsPureIncidentalNodeRotationChange(EntityManager em, Entity entity, in InPlaceNetRecord before)
        {
            if (!before.IsNode || !em.HasComponent<NetNode>(entity)) return false;
            if (em.GetComponentData<PrefabRef>(entity).m_Prefab != before.Prefab) return false;
            if (em.HasComponent<Upgraded>(entity) != before.HasUpgraded) return false;
            if (before.HasUpgraded)
            {
                CompositionFlags liveFlags = em.GetComponentData<Upgraded>(entity).m_Flags;
                if (liveFlags.m_General != before.UpgradedFlags.m_General ||
                    liveFlags.m_Left != before.UpgradedFlags.m_Left ||
                    liveFlags.m_Right != before.UpgradedFlags.m_Right)
                {
                    return false;
                }
            }
            if (em.HasComponent<Roundabout>(entity) != before.HasRoundabout) return false;
            if (before.HasRoundabout &&
                math.abs(em.GetComponentData<Roundabout>(entity).m_Radius - before.RoundaboutRadius) > 1e-3f)
            {
                return false;
            }
            if (em.HasComponent<NetElevation>(entity) != before.HasElevation) return false;
            if (before.HasElevation &&
                math.distancesq(em.GetComponentData<NetElevation>(entity).m_Elevation, before.Elevation) > 1e-4f)
            {
                return false;
            }
            NetNode liveNode = em.GetComponentData<NetNode>(entity);
            return math.distancesq(liveNode.m_Position, before.NodePosition) <= 1e-4f;
        }

        /// <summary>
        /// Reconciles all road/node rewrites applied by <c>ApplyNetSystem</c> so adjacent roads
        /// sharing a modified junction are preserved in-place instead of being deleted and rebuilt:
        /// 1. Node replacement (TempFlags.Replace and Delete+Create same-position nodes)
        /// 2. 1-to-1 Edge replacement (both TempFlags.Replace and Delete+Create adjacent roads)
        /// 3. Straight Combine merge (shrink back in-place)
        /// 4. Collinear Split chain (keep split halves, delete only the new branch)
        /// </summary>
        private static void ReconcileRoadBuildPostApply(
            EntityManager em,
            GlobalUndoTransaction tx,
            List<Entity> createdList,
            out HashSet<Entity> reconciledSkipCreated,
            out HashSet<Entity> reconciledOriginals,
            out Dictionary<Entity, Entity> replacedNodeMap)
        {
            reconciledSkipCreated = new HashSet<Entity>();
            reconciledOriginals = new HashSet<Entity>();
            replacedNodeMap = new Dictionary<Entity, Entity>();

            bool isBulldozeTool = GlobalUndoPolicy.IsBulldozeToolId(tx.SourceToolId);

            Dictionary<Entity, TempNetLineage> lineageMap = tx.PendingTempLineage;
            Dictionary<Entity, InPlaceNetRecord> origMetaMap = tx.PendingOriginalNetMeta;
            if (origMetaMap == null || origMetaMap.Count == 0)
            {
                return;
            }

            var refreshTargets = new HashSet<Entity>(tx.PreservedSplitRefreshTargets);
            void AddRefreshTarget(Entity target)
            {
                if (target != Entity.Null && refreshTargets.Add(target))
                {
                    tx.PreservedSplitRefreshTargets.Add(target);
                }
            }

            Dictionary<Entity, Entity> nodeMap = replacedNodeMap;
            Entity MapNode(Entity n) => nodeMap.TryGetValue(n, out Entity mapped) ? mapped : n;

            // Applied and Created need not coexist on every promoted half of a split.
            // Supplement only this local reconciliation view, never the list of undo deletion roots.
            if (lineageMap != null && lineageMap.Count != 0)
            {
                HashSet<Entity> seen = null;
                List<Entity> augmented = null;
                foreach (var lin in lineageMap.Values)
                {
                    Entity e = lin.TempEntity;
                    if (!lin.IsEdge || (lin.Flags & (TempFlags.Create | TempFlags.Replace)) == 0 ||
                        (lin.Flags & (TempFlags.Cancel | TempFlags.Delete)) != 0 ||
                        !IsAlivePermanent(em, e) || !em.HasComponent<Edge>(e) ||
                        (!em.HasComponent<Created>(e) && !em.HasComponent<Applied>(e))) continue;
                    seen ??= createdList == null ? new HashSet<Entity>() : new HashSet<Entity>(createdList);
                    if (!seen.Add(e)) continue;
                    augmented ??= createdList == null ? new List<Entity>() : new List<Entity>(createdList);
                    augmented.Add(e);
                }
                if (augmented != null) createdList = augmented;
            }

            // Step 1A: Node replacement via explicit TempFlags.Replace
            if (lineageMap != null && lineageMap.Count > 0)
            {
                foreach (var kv in lineageMap)
                {
                    TempNetLineage lin = kv.Value;
                    if (!lin.IsNode || (lin.Flags & TempFlags.Replace) == 0 || lin.Original == Entity.Null) continue;
                    if (!IsDeletedOrMissing(em, lin.Original) || !IsAlivePermanent(em, lin.TempEntity) ||
                        !em.HasComponent<NetNode>(lin.TempEntity) || !em.HasComponent<PrefabRef>(lin.TempEntity))
                    {
                        continue;
                    }
                    if (!origMetaMap.TryGetValue(lin.Original, out InPlaceNetRecord oldNodeMeta) || !oldNodeMeta.IsNode)
                    {
                        continue;
                    }

                    RegisterReplacedNode(em, tx, lin.Original, lin.TempEntity, oldNodeMeta, (lin.Flags & TempFlags.Upgrade) != 0,
                        replacedNodeMap, reconciledOriginals, reconciledSkipCreated, AddRefreshTarget);
                }
            }

            // Step 1B: Node replacement via Delete + Create at identical position (within 0.25m)
            var liveNewNodes = GatherLiveNewNodes(em, tx, createdList, reconciledSkipCreated);
            if (liveNewNodes.Count > 0)
            {
                var claimedNewNodes = new HashSet<Entity>(replacedNodeMap.Values);
                foreach (var kv in origMetaMap)
                {
                    Entity oldNode = kv.Key;
                    InPlaceNetRecord oldMeta = kv.Value;
                    if (!oldMeta.IsNode || reconciledOriginals.Contains(oldNode) || !IsDeletedOrMissing(em, oldNode))
                    {
                        continue;
                    }

                    Entity bestMatch = Entity.Null;
                    float bestDistSq = NodeReplacementMatchRadiusSq;
                    bool ambiguous = false;
                    for (int i = 0; i < liveNewNodes.Count; i++)
                    {
                        Entity cand = liveNewNodes[i];
                        if (claimedNewNodes.Contains(cand) || !HasSameOwner(em, in oldMeta, cand)) continue;
                        float d2 = math.distancesq(em.GetComponentData<NetNode>(cand).m_Position, oldMeta.NodePosition);
                        if (d2 <= NodeReplacementMatchRadiusSq)
                        {
                            if (bestMatch != Entity.Null)
                            {
                                ambiguous = true;
                                break;
                            }
                            bestMatch = cand;
                            bestDistSq = d2;
                        }
                    }

                    if (!ambiguous && bestMatch != Entity.Null)
                    {
                        claimedNewNodes.Add(bestMatch);
                        RegisterReplacedNode(em, tx, oldNode, bestMatch, oldMeta, explicitUpgrade: false,
                            replacedNodeMap, reconciledOriginals, reconciledSkipCreated, AddRefreshTarget);
                    }
                }
            }

            // Step 2A: 1-to-1 Edge replacement via explicit TempFlags.Replace
            if (lineageMap != null && lineageMap.Count > 0)
            {
                foreach (var kv in lineageMap)
                {
                    TempNetLineage lin = kv.Value;
                    if (!lin.IsEdge || (lin.Flags & TempFlags.Replace) == 0 || (lin.Flags & TempFlags.Combine) != 0 ||
                        lin.Original == Entity.Null || reconciledOriginals.Contains(lin.Original))
                    {
                        continue;
                    }
                    if (!IsDeletedOrMissing(em, lin.Original) || !IsAlivePermanent(em, lin.TempEntity) ||
                        !em.HasComponent<Edge>(lin.TempEntity) || !em.HasComponent<PrefabRef>(lin.TempEntity))
                    {
                        continue;
                    }
                    if (!origMetaMap.TryGetValue(lin.Original, out InPlaceNetRecord oldEdgeMeta) || !oldEdgeMeta.HasEdge)
                    {
                        continue;
                    }
                    if (em.GetComponentData<PrefabRef>(lin.TempEntity).m_Prefab != oldEdgeMeta.Prefab ||
                        !HasSameOwner(em, in oldEdgeMeta, lin.TempEntity))
                    {
                        continue;
                    }

                    Entity expectedStart = MapNode(oldEdgeMeta.EdgeStart);
                    Entity expectedEnd = MapNode(oldEdgeMeta.EdgeEnd);
                    Edge newEdge = em.GetComponentData<Edge>(lin.TempEntity);
                    bool forwardMatch = newEdge.m_Start == expectedStart && newEdge.m_End == expectedEnd;
                    bool reverseMatch = newEdge.m_Start == expectedEnd && newEdge.m_End == expectedStart;
                    if (!forwardMatch && !reverseMatch)
                    {
                        continue;
                    }

                    RegisterPreservedReplacementEdge(
                        em, tx, lin.Original, lin.TempEntity, oldEdgeMeta, expectedStart, expectedEnd,
                        reverseMatch, (lin.Flags & TempFlags.Upgrade) != 0,
                        reconciledOriginals, reconciledSkipCreated, AddRefreshTarget);
                }

                // Step 3A: Straight Combine extension merge via explicit TempFlags.Combine
                if (!isBulldozeTool)
                {
                    ReconcileCombineEdges(em, tx, lineageMap, origMetaMap, MapNode, reconciledOriginals, reconciledSkipCreated);
                }
            }

            // Step 2B: 1-to-1 Edge replacement via Delete + Create (adjacent roads rebuilt when a node is touched!)
            var deletedOldEdges = GatherUnreconciledDeletedEdges(em, tx, reconciledOriginals);
            if (deletedOldEdges.Count > 0 && createdList != null && createdList.Count > 0)
            {
                ReconcileOneToOneDeleteCreateEdges(
                    em, tx, deletedOldEdges, createdList, origMetaMap, MapNode,
                    reconciledOriginals, reconciledSkipCreated, AddRefreshTarget);
            }

            // Step 3B: Straight Combine extension via NodeReductionSystem Delete + Create
            // (In CS2 NodeReductionSystem.cs:412-458, extending an existing edge marks the old edge + shared node
            // TempFlags.Delete|Hidden and stretches the brand-new TempFlags.Create edge without setting TempFlags.Combine!)
            if (!isBulldozeTool && createdList != null && createdList.Count > 0)
            {
                ReconcileDeleteCreateCombineEdges(
                    em, tx, createdList, origMetaMap, MapNode, reconciledOriginals, reconciledSkipCreated);
            }

            // Step 4: Multi-segment collinear Split chain (keep split halves, delete only new branch)
            if (!isBulldozeTool && createdList != null && createdList.Count > 0)
            {
                ReconcileSplitChains(em, tx, createdList, origMetaMap, MapNode, reconciledOriginals, reconciledSkipCreated, AddRefreshTarget);
            }
        }

        private static void RegisterReplacedNode(
            EntityManager em,
            GlobalUndoTransaction tx,
            Entity oldNode,
            Entity newNode,
            InPlaceNetRecord oldNodeMeta,
            bool explicitUpgrade,
            Dictionary<Entity, Entity> replacedNodeMap,
            HashSet<Entity> reconciledOriginals,
            HashSet<Entity> reconciledSkipCreated,
            Action<Entity> addRefreshTarget)
        {
            replacedNodeMap[oldNode] = newNode;
            reconciledOriginals.Add(oldNode);
            reconciledSkipCreated.Add(newNode);
            addRefreshTarget(newNode);

            InPlaceNetRecord patch = oldNodeMeta;
            patch.Entity = newNode;
            bool isSemantic = explicitUpgrade || IsSemanticNetMutation(em, newNode, in oldNodeMeta, tx.SourceToolId);
            if (isSemantic)
            {
                tx.HasSemanticUpgradeOrReplace = true;
                patch.IsIncidentalBuildAdjustment = false;
            }
            else
            {
                tx.HasRoadBuildReconciliation = true;
                patch.IsIncidentalBuildAdjustment = true;
                if (IsPureIncidentalNodeRotationChange(em, newNode, in patch))
                {
                    return;
                }
            }

            if (HasNetMutatedInPlace(em, newNode, in patch) && !tx.InPlaceNetPatches.ContainsKey(newNode))
            {
                RecordInPlacePatch(em, tx, patch);
            }
        }

        private static void RegisterPreservedReplacementEdge(
            EntityManager em,
            GlobalUndoTransaction tx,
            Entity oldEdge,
            Entity newEdge,
            InPlaceNetRecord oldEdgeMeta,
            Entity expectedStart,
            Entity expectedEnd,
            bool reverseMatch,
            bool explicitUpgrade,
            HashSet<Entity> reconciledOriginals,
            HashSet<Entity> reconciledSkipCreated,
            Action<Entity> addRefreshTarget)
        {
            reconciledSkipCreated.Add(newEdge);
            reconciledOriginals.Add(oldEdge);
            addRefreshTarget(newEdge);
            addRefreshTarget(expectedStart);
            addRefreshTarget(expectedEnd);

            InPlaceNetRecord patch = oldEdgeMeta;
            patch.Entity = newEdge;
            patch.EdgeStart = expectedStart;
            patch.EdgeEnd = expectedEnd;

            bool isSemantic = explicitUpgrade ||
                              (reverseMatch && GlobalUndoPolicy.IsUpgradeToolId(tx.SourceToolId)) ||
                              IsSemanticNetMutation(em, newEdge, in patch, tx.SourceToolId);
            if (isSemantic)
            {
                tx.HasSemanticUpgradeOrReplace = true;
                patch.IsIncidentalBuildAdjustment = false;
            }
            else
            {
                tx.HasRoadBuildReconciliation = true;
                patch.IsIncidentalBuildAdjustment = true;
            }

            if (HasNetMutatedInPlace(em, newEdge, in patch) && !tx.InPlaceNetPatches.ContainsKey(newEdge))
            {
                RecordInPlacePatch(em, tx, patch);
            }
        }

        private static List<Entity> GatherLiveNewNodes(
            EntityManager em,
            GlobalUndoTransaction tx,
            List<Entity> createdList,
            HashSet<Entity> reconciledSkipCreated)
        {
            var result = new List<Entity>(8);
            var seen = new HashSet<Entity>();

            void TryAdd(Entity node)
            {
                if (node != Entity.Null && !reconciledSkipCreated.Contains(node) &&
                    IsAlivePermanent(em, node) && em.HasComponent<NetNode>(node) && !em.HasComponent<Edge>(node) &&
                    em.HasComponent<PrefabRef>(node) && seen.Add(node))
                {
                    result.Add(node);
                }
            }

            if (tx.PendingNewTempNodes != null)
            {
                foreach (Entity n in tx.PendingNewTempNodes) TryAdd(n);
            }
            if (createdList != null)
            {
                for (int i = 0; i < createdList.Count; i++)
                {
                    Entity e = createdList[i];
                    if (!IsAlivePermanent(em, e)) continue;
                    if (em.HasComponent<NetNode>(e) && !em.HasComponent<Edge>(e))
                    {
                        TryAdd(e);
                    }
                    else if (em.HasComponent<Edge>(e))
                    {
                        Edge edge = em.GetComponentData<Edge>(e);
                        TryAdd(edge.m_Start);
                        TryAdd(edge.m_End);
                    }
                }
            }
            return result;
        }

        private static List<Entity> GatherUnreconciledDeletedEdges(
            EntityManager em,
            GlobalUndoTransaction tx,
            HashSet<Entity> reconciledOriginals)
        {
            var list = new List<Entity>();
            var seen = new HashSet<Entity>();
            void AddFrom(Dictionary<Entity, SnapshotReplay.DetachedSnapshot> dict)
            {
                if (dict == null) return;
                foreach (Entity orig in dict.Keys)
                {
                    if (!reconciledOriginals.Contains(orig) && IsDeletedOrMissing(em, orig) && seen.Add(orig))
                    {
                        list.Add(orig);
                    }
                }
            }
            AddFrom(tx.PendingDeletedNetFallbacks);
            AddFrom(tx.PendingModifiedDeleteFallbacks);
            return list;
        }

        private static void ReconcileOneToOneDeleteCreateEdges(
            EntityManager em,
            GlobalUndoTransaction tx,
            List<Entity> deletedOldEdges,
            List<Entity> createdList,
            Dictionary<Entity, InPlaceNetRecord> origMetaMap,
            Func<Entity, Entity> mapNode,
            HashSet<Entity> reconciledOriginals,
            HashSet<Entity> reconciledSkipCreated,
            Action<Entity> addRefreshTarget)
        {
            for (int i = 0; i < deletedOldEdges.Count; i++)
            {
                Entity oldEdge = deletedOldEdges[i];
                if (reconciledOriginals.Contains(oldEdge) ||
                    !origMetaMap.TryGetValue(oldEdge, out InPlaceNetRecord oldMeta) ||
                    !oldMeta.HasEdge || !oldMeta.HasCurve)
                {
                    continue;
                }

                Entity expectedStart = mapNode(oldMeta.EdgeStart);
                Entity expectedEnd = mapNode(oldMeta.EdgeEnd);
                float3 oldStartPos = oldMeta.Curve.a;
                float3 oldEndPos = oldMeta.Curve.d;

                Entity matched = Entity.Null;
                bool matchedReversed = false;
                bool ambiguous = false;

                for (int c = 0; c < createdList.Count; c++)
                {
                    Entity cand = createdList[c];
                    if (reconciledSkipCreated.Contains(cand) || !IsAlivePermanent(em, cand) ||
                        !em.HasComponent<Edge>(cand) || !em.HasComponent<Curve>(cand) || !em.HasComponent<PrefabRef>(cand))
                    {
                        continue;
                    }
                    if (em.GetComponentData<PrefabRef>(cand).m_Prefab != oldMeta.Prefab ||
                        !HasSameOwner(em, in oldMeta, cand))
                    {
                        continue;
                    }

                    Edge liveEdge = em.GetComponentData<Edge>(cand);
                    Curve liveCurve = em.GetComponentData<Curve>(cand);
                    bool exactFwd = liveEdge.m_Start == expectedStart && liveEdge.m_End == expectedEnd;
                    bool exactRev = liveEdge.m_Start == expectedEnd && liveEdge.m_End == expectedStart;
                    bool posFwd = false;
                    bool posRev = false;
                    if (!exactFwd && !exactRev && math.abs(liveCurve.m_Length - oldMeta.CurveLength) <= EdgeReplacementMaxLengthDelta)
                    {
                        posFwd = math.distancesq(liveCurve.m_Bezier.a, oldStartPos) <= EdgeEndpointMatchRadiusSq &&
                                 math.distancesq(liveCurve.m_Bezier.d, oldEndPos) <= EdgeEndpointMatchRadiusSq;
                        posRev = math.distancesq(liveCurve.m_Bezier.a, oldEndPos) <= EdgeEndpointMatchRadiusSq &&
                                 math.distancesq(liveCurve.m_Bezier.d, oldStartPos) <= EdgeEndpointMatchRadiusSq;
                    }

                    if (!exactFwd && !exactRev && !posFwd && !posRev)
                    {
                        continue;
                    }

                    if (matched != Entity.Null)
                    {
                        ambiguous = true;
                        break;
                    }

                    matched = cand;
                    matchedReversed = exactRev || (!exactFwd && posRev);
                }

                if (!ambiguous && matched != Entity.Null)
                {
                    Edge liveEdge = em.GetComponentData<Edge>(matched);
                    Entity resolvedStart = matchedReversed ? liveEdge.m_End : liveEdge.m_Start;
                    Entity resolvedEnd = matchedReversed ? liveEdge.m_Start : liveEdge.m_End;
                    RegisterPreservedReplacementEdge(
                        em, tx, oldEdge, matched, oldMeta, resolvedStart, resolvedEnd,
                        matchedReversed, explicitUpgrade: false,
                        reconciledOriginals, reconciledSkipCreated, addRefreshTarget);
                }
            }
        }

        private static void ReconcileCombineEdges(
            EntityManager em,
            GlobalUndoTransaction tx,
            Dictionary<Entity, TempNetLineage> lineageMap,
            Dictionary<Entity, InPlaceNetRecord> origMetaMap,
            Func<Entity, Entity> mapNode,
            HashSet<Entity> reconciledOriginals,
            HashSet<Entity> reconciledSkipCreated)
        {
            foreach (var kv in lineageMap)
            {
                TempNetLineage lin = kv.Value;
                if (!lin.IsEdge || (lin.Flags & TempFlags.Combine) == 0 ||
                    lin.Original == Entity.Null || reconciledOriginals.Contains(lin.Original))
                {
                    continue;
                }
                if (!IsDeletedOrMissing(em, lin.Original) || !IsAlivePermanent(em, lin.TempEntity) ||
                    !em.HasComponent<Edge>(lin.TempEntity) || !em.HasComponent<PrefabRef>(lin.TempEntity))
                {
                    continue;
                }
                if (!origMetaMap.TryGetValue(lin.Original, out InPlaceNetRecord oldEdgeMeta) || !oldEdgeMeta.HasEdge)
                {
                    continue;
                }
                if (em.GetComponentData<PrefabRef>(lin.TempEntity).m_Prefab != oldEdgeMeta.Prefab ||
                    !HasSameOwner(em, in oldEdgeMeta, lin.TempEntity))
                {
                    continue;
                }

                Entity mappedOldStart = mapNode(oldEdgeMeta.EdgeStart);
                Entity mappedOldEnd = mapNode(oldEdgeMeta.EdgeEnd);
                Edge newEdge = em.GetComponentData<Edge>(lin.TempEntity);

                Entity keepNode, oldEndNode, newFarNode, restoredStart, restoredEnd;
                bool startSurvived = IsAlivePermanent(em, mappedOldStart) &&
                                     (newEdge.m_Start == mappedOldStart || newEdge.m_End == mappedOldStart);
                bool endSurvived = IsAlivePermanent(em, mappedOldEnd) &&
                                   (newEdge.m_Start == mappedOldEnd || newEdge.m_End == mappedOldEnd);

                if (startSurvived && !endSurvived && IsDeletedOrMissing(em, oldEdgeMeta.EdgeEnd))
                {
                    keepNode = mappedOldStart;
                    oldEndNode = oldEdgeMeta.EdgeEnd;
                    newFarNode = newEdge.m_Start == mappedOldStart ? newEdge.m_End : newEdge.m_Start;
                    restoredStart = keepNode;
                    restoredEnd = newFarNode;
                }
                else if (endSurvived && !startSurvived && IsDeletedOrMissing(em, oldEdgeMeta.EdgeStart))
                {
                    keepNode = mappedOldEnd;
                    oldEndNode = oldEdgeMeta.EdgeStart;
                    newFarNode = newEdge.m_End == mappedOldEnd ? newEdge.m_Start : newEdge.m_End;
                    restoredStart = newFarNode;
                    restoredEnd = keepNode;
                }
                else
                {
                    continue;
                }

                if (newFarNode == Entity.Null || newFarNode == keepNode ||
                    tx.PendingNewTempNodes == null || !tx.PendingNewTempNodes.Contains(newFarNode) ||
                    !IsAlivePermanent(em, newFarNode) || !em.HasComponent<NetNode>(newFarNode))
                {
                    continue;
                }

                if (!origMetaMap.TryGetValue(oldEndNode, out InPlaceNetRecord oldEndNodeMeta) || !oldEndNodeMeta.IsNode)
                {
                    continue;
                }

                reconciledSkipCreated.Add(lin.TempEntity);
                reconciledOriginals.Add(lin.Original);
                reconciledOriginals.Add(oldEndNode);

                InPlaceNetRecord patch = oldEdgeMeta;
                patch.Entity = lin.TempEntity;
                patch.EdgeStart = restoredStart;
                patch.EdgeEnd = restoredEnd;
                patch.MoveNodeEntity = newFarNode;
                patch.TargetNodePosition = oldEndNodeMeta.NodePosition;
                patch.TargetNodeRotation = oldEndNodeMeta.NodeRotation;
                patch.TargetNodeHasElevation = oldEndNodeMeta.HasElevation;
                patch.TargetNodeElevation = oldEndNodeMeta.Elevation;
                patch.TargetNodeHasUpgraded = oldEndNodeMeta.HasUpgraded;
                patch.TargetNodeUpgradedFlags = oldEndNodeMeta.UpgradedFlags;
                patch.TargetNodePrefab = oldEndNodeMeta.Prefab;
                patch.RequireSingleConnectedEdge = true;

                bool isSemantic = (lin.Flags & TempFlags.Upgrade) != 0 ||
                                  IsSemanticNetMutation(em, lin.TempEntity, in patch, tx.SourceToolId);
                if (isSemantic)
                {
                    tx.HasSemanticUpgradeOrReplace = true;
                    patch.IsIncidentalBuildAdjustment = false;
                }
                else
                {
                    tx.HasRoadBuildReconciliation = true;
                    patch.IsIncidentalBuildAdjustment = true;
                }

                if (!tx.InPlaceNetPatches.ContainsKey(lin.TempEntity))
                {
                    RecordInPlacePatch(em, tx, patch);
                }
            }
        }

        private static void ReconcileDeleteCreateCombineEdges(
            EntityManager em,
            GlobalUndoTransaction tx,
            List<Entity> createdList,
            Dictionary<Entity, InPlaceNetRecord> origMetaMap,
            Func<Entity, Entity> mapNode,
            HashSet<Entity> reconciledOriginals,
            HashSet<Entity> reconciledSkipCreated)
        {
            if (tx.PendingNewTempNodes == null || tx.PendingNewTempNodes.Count == 0)
            {
                return;
            }

            var deletedOldEdges = GatherUnreconciledDeletedEdges(em, tx, reconciledOriginals);
            if (deletedOldEdges.Count == 0)
            {
                return;
            }

            const float maxPointDist = 1.5f;
            const float maxHeightDelta = 1.5f;

            for (int i = 0; i < deletedOldEdges.Count; i++)
            {
                Entity oldEdge = deletedOldEdges[i];
                if (reconciledOriginals.Contains(oldEdge) ||
                    !origMetaMap.TryGetValue(oldEdge, out InPlaceNetRecord oldEdgeMeta) ||
                    !oldEdgeMeta.HasEdge || !oldEdgeMeta.HasCurve)
                {
                    continue;
                }

                Entity mappedOldStart = mapNode(oldEdgeMeta.EdgeStart);
                Entity mappedOldEnd = mapNode(oldEdgeMeta.EdgeEnd);
                bool oldStartAlive = IsAlivePermanent(em, mappedOldStart);
                bool oldEndAlive = IsAlivePermanent(em, mappedOldEnd);
                bool oldStartDead = IsDeletedOrMissing(em, oldEdgeMeta.EdgeStart);
                bool oldEndDead = IsDeletedOrMissing(em, oldEdgeMeta.EdgeEnd);

                Entity keepNode;
                Entity oldEndNode;
                bool keepIsStart;
                if (oldStartAlive && !oldEndAlive && oldEndDead)
                {
                    keepNode = mappedOldStart;
                    oldEndNode = oldEdgeMeta.EdgeEnd;
                    keepIsStart = true;
                }
                else if (oldEndAlive && !oldStartAlive && oldStartDead)
                {
                    keepNode = mappedOldEnd;
                    oldEndNode = oldEdgeMeta.EdgeStart;
                    keepIsStart = false;
                }
                else
                {
                    continue;
                }

                if (!origMetaMap.TryGetValue(oldEndNode, out InPlaceNetRecord oldEndNodeMeta) || !oldEndNodeMeta.IsNode)
                {
                    continue;
                }

                float3 oldMid = 0.125f * oldEdgeMeta.Curve.a + 0.375f * oldEdgeMeta.Curve.b +
                                0.375f * oldEdgeMeta.Curve.c + 0.125f * oldEdgeMeta.Curve.d;
                float3 oldJoinPos = oldEndNodeMeta.NodePosition;

                Entity matched = Entity.Null;
                Entity matchedFarNode = Entity.Null;
                bool ambiguous = false;

                for (int c = 0; c < createdList.Count; c++)
                {
                    Entity cand = createdList[c];
                    if (reconciledSkipCreated.Contains(cand) || !IsAlivePermanent(em, cand) ||
                        !em.HasComponent<Edge>(cand) || !em.HasComponent<Curve>(cand) || !em.HasComponent<PrefabRef>(cand))
                    {
                        continue;
                    }
                    if (em.GetComponentData<PrefabRef>(cand).m_Prefab != oldEdgeMeta.Prefab ||
                        !HasSameOwner(em, in oldEdgeMeta, cand))
                    {
                        continue;
                    }

                    Edge candEdge = em.GetComponentData<Edge>(cand);
                    Entity farNode;
                    if (candEdge.m_Start == keepNode && candEdge.m_End != keepNode)
                    {
                        farNode = candEdge.m_End;
                    }
                    else if (candEdge.m_End == keepNode && candEdge.m_Start != keepNode)
                    {
                        farNode = candEdge.m_Start;
                    }
                    else
                    {
                        continue;
                    }

                    if (!tx.PendingNewTempNodes.Contains(farNode) || !IsAlivePermanent(em, farNode) ||
                        !em.HasComponent<NetNode>(farNode))
                    {
                        continue;
                    }

                    Curve candCurve = em.GetComponentData<Curve>(cand);
                    if (candCurve.m_Length <= oldEdgeMeta.CurveLength + 0.25f)
                    {
                        continue;
                    }

                    float joinDist = MathUtils.Distance(candCurve.m_Bezier.xz, oldJoinPos.xz, out float tJoin);
                    float joinY = math.abs(MathUtils.Position(candCurve.m_Bezier, tJoin).y - oldJoinPos.y);
                    if (joinDist > maxPointDist || joinY > maxHeightDelta || tJoin <= 0.02f || tJoin >= 0.98f)
                    {
                        continue;
                    }

                    float midDist = MathUtils.Distance(candCurve.m_Bezier.xz, oldMid.xz, out float tMid);
                    float midY = math.abs(MathUtils.Position(candCurve.m_Bezier, tMid).y - oldMid.y);
                    if (midDist > maxPointDist || midY > maxHeightDelta)
                    {
                        continue;
                    }

                    if (matched != Entity.Null)
                    {
                        ambiguous = true;
                        break;
                    }

                    matched = cand;
                    matchedFarNode = farNode;
                }

                if (ambiguous || matched == Entity.Null)
                {
                    continue;
                }

                reconciledSkipCreated.Add(matched);
                reconciledOriginals.Add(oldEdge);
                reconciledOriginals.Add(oldEndNode);

                InPlaceNetRecord patch = oldEdgeMeta;
                patch.Entity = matched;
                patch.EdgeStart = keepIsStart ? keepNode : matchedFarNode;
                patch.EdgeEnd = keepIsStart ? matchedFarNode : keepNode;
                patch.MoveNodeEntity = matchedFarNode;
                patch.TargetNodePosition = oldEndNodeMeta.NodePosition;
                patch.TargetNodeRotation = oldEndNodeMeta.NodeRotation;
                patch.TargetNodeHasElevation = oldEndNodeMeta.HasElevation;
                patch.TargetNodeElevation = oldEndNodeMeta.Elevation;
                patch.TargetNodeHasUpgraded = oldEndNodeMeta.HasUpgraded;
                patch.TargetNodeUpgradedFlags = oldEndNodeMeta.UpgradedFlags;
                patch.TargetNodePrefab = oldEndNodeMeta.Prefab;
                patch.RequireSingleConnectedEdge = true;
                patch.IsIncidentalBuildAdjustment = true;
                tx.HasRoadBuildReconciliation = true;

                if (!tx.InPlaceNetPatches.ContainsKey(matched))
                {
                    RecordInPlacePatch(em, tx, patch);
                }
            }
        }

        private static void ReconcileSplitChains(
            EntityManager em,
            GlobalUndoTransaction tx,
            List<Entity> createdList,
            Dictionary<Entity, InPlaceNetRecord> origMetaMap,
            Func<Entity, Entity> mapNode,
            HashSet<Entity> reconciledOriginals,
            HashSet<Entity> reconciledSkipCreated,
            Action<Entity> addRefreshTarget)
        {
            var candidateEdges = new List<Entity>();
            var entityToId = new Dictionary<Entity, int> { [Entity.Null] = 0 };
            var idToEntity = new List<Entity> { Entity.Null };

            int GetOrAssignId(Entity e)
            {
                if (!entityToId.TryGetValue(e, out int id))
                {
                    id = idToEntity.Count;
                    entityToId[e] = id;
                    idToEntity.Add(e);
                }
                return id;
            }

            var allCandidates = new List<SplitChainCandidate>();
            void AddCandidate(Entity e)
            {
                if (reconciledSkipCreated.Contains(e) || !IsAlivePermanent(em, e) ||
                    !em.HasComponent<Edge>(e) || !em.HasComponent<Curve>(e) || !em.HasComponent<PrefabRef>(e))
                {
                    return;
                }

                Edge edge = em.GetComponentData<Edge>(e);
                Curve curve = em.GetComponentData<Curve>(e);
                Bezier4x3 b = curve.m_Bezier;
                float3 mid = 0.125f * b.a + 0.375f * b.b + 0.375f * b.c + 0.125f * b.d;
                float3 startPos = em.HasComponent<NetNode>(edge.m_Start) ? em.GetComponentData<NetNode>(edge.m_Start).m_Position : b.a;
                float3 endPos = em.HasComponent<NetNode>(edge.m_End) ? em.GetComponentData<NetNode>(edge.m_End).m_Position : b.d;
                Entity prefab = em.GetComponentData<PrefabRef>(e).m_Prefab;
                Entity owner = em.HasComponent<Owner>(e) ? em.GetComponentData<Owner>(e).m_Owner : Entity.Null;

                candidateEdges.Add(e);
                allCandidates.Add(new SplitChainCandidate
                {
                    EdgeId = GetOrAssignId(e),
                    StartNodeId = GetOrAssignId(edge.m_Start),
                    EndNodeId = GetOrAssignId(edge.m_End),
                    PrefabId = GetOrAssignId(prefab),
                    OwnerId = GetOrAssignId(owner),
                    StartPos = ToNetPoint3(startPos),
                    MidPos = ToNetPoint3(mid),
                    EndPos = ToNetPoint3(endPos),
                    Length = curve.m_Length,
                });
            }

            foreach (Entity e in createdList) AddCandidate(e);
            if (allCandidates.Count == 0) return;

            var originals = GatherUnreconciledDeletedEdges(em, tx, reconciledOriginals);
            // ApplyNet can shorten the original edge in place and promote just the other half.
            // Restrict that surviving half to its own chain, and exclude upgrades/extensions.
            var retained = new HashSet<Entity>();
            if (tx.PendingModifiedInPlace != null)
            {
                foreach (var entry in tx.PendingModifiedInPlace)
                {
                    Entity e = entry.Key;
                    InPlaceNetRecord before = entry.Value;
                    if (!before.HasEdge || !before.HasCurve || reconciledOriginals.Contains(e) ||
                        !IsAlivePermanent(em, e) || !em.HasComponent<Edge>(e) || !em.HasComponent<Curve>(e) ||
                        !em.HasComponent<PrefabRef>(e) || !HasSameOwner(em, in before, e) ||
                        IsSemanticNetMutation(em, e, in before, tx.SourceToolId)) continue;
                    Edge live = em.GetComponentData<Edge>(e);
                    bool startKept = live.m_Start == mapNode(before.EdgeStart);
                    bool endKept = live.m_End == mapNode(before.EdgeEnd);
                    if (startKept == endKept || em.GetComponentData<Curve>(e).m_Length >= before.CurveLength) continue;
                    if (!candidateEdges.Contains(e)) AddCandidate(e);
                    retained.Add(e);
                    originals.Add(e);
                }
            }
            if (allCandidates.Count < 2) return;
            var usedCandidateIndices = new HashSet<int>();
            var matchedIndices = new List<int>(4);
            var matchedMidNodeIds = new List<int>(4);
            bool logUnreconciled = !GlobalUndoPolicy.IsBulldozeToolId(tx.SourceToolId);

            for (int i = 0; i < originals.Count; i++)
            {
                Entity oldEdgeEnt = originals[i];
                if (!origMetaMap.TryGetValue(oldEdgeEnt, out InPlaceNetRecord oldMeta) ||
                    !oldMeta.HasEdge || !oldMeta.HasCurve)
                {
                    continue;
                }

                Entity mappedStart = mapNode(oldMeta.EdgeStart);
                Entity mappedEnd = mapNode(oldMeta.EdgeEnd);
                Entity oldOwner = oldMeta.HasOwner ? oldMeta.OwnerEntity : Entity.Null;

                float3 liveStartPos = IsAlivePermanent(em, mappedStart) && em.HasComponent<NetNode>(mappedStart)
                    ? em.GetComponentData<NetNode>(mappedStart).m_Position
                    : oldMeta.Curve.a;
                float3 liveEndPos = IsAlivePermanent(em, mappedEnd) && em.HasComponent<NetNode>(mappedEnd)
                    ? em.GetComponentData<NetNode>(mappedEnd).m_Position
                    : oldMeta.Curve.d;
                float startMoveDist = math.distance(liveStartPos, oldMeta.Curve.a);
                float endMoveDist = math.distance(liveEndPos, oldMeta.Curve.d);
                bool startMoved = startMoveDist > 0.1f;
                bool endMoved = endMoveDist > 0.1f;

                bool hasStartId = entityToId.TryGetValue(mappedStart, out int startId);
                bool hasEndId = entityToId.TryGetValue(mappedEnd, out int endId);
                bool hasPrefabId = entityToId.TryGetValue(oldMeta.Prefab, out int prefabId);
                bool hasOwnerId = entityToId.TryGetValue(oldOwner, out int ownerId);
                if (!hasStartId || !hasEndId || !hasPrefabId || !hasOwnerId)
                {
                    if (logUnreconciled)
                    {
                        StatusLogger.Write(
                            $"[State: undo-road-unreconciled, Reason: missing-cand-id, Edge: {oldEdgeEnt.Index}, " +
                            $"StartInCand: {hasStartId}, EndInCand: {hasEndId}, StartMoved: {startMoveDist:F2}m, " +
                            $"EndMoved: {endMoveDist:F2}m, OldLen: {oldMeta.CurveLength:F1}, CandEdges: {allCandidates.Count}]");
                    }
                    continue;
                }

                var available = new List<SplitChainCandidate>(allCandidates.Count);
                var availToAll = new List<int>(allCandidates.Count);
                for (int c = 0; c < allCandidates.Count; c++)
                {
                    if (!usedCandidateIndices.Contains(c) &&
                        (!retained.Contains(candidateEdges[c]) || candidateEdges[c] == oldEdgeEnt))
                    {
                        available.Add(allCandidates[c]);
                        availToAll.Add(c);
                    }
                }

                NetBezier3 oldBezier = ToNetBezier3(oldMeta.Curve);
                bool matched = GlobalUndoPolicy.TryFindCollinearSplitChain(
                    in oldBezier, oldMeta.CurveLength, startId, endId, prefabId, ownerId,
                    available, matchedIndices, matchedMidNodeIds, maxPointDistance: 1.5f);

                bool matchedViaMovedEndpoint = false;
                if (!matched && (startMoved || endMoved))
                {
                    // NodeReductionSystem.MoveNode can shift an endpoint along the existing road during
                    // the same Apply that splits the edge; build the post-move reference curve & length.
                    Bezier4x3 effCurve = BuildPostMoveCurve(oldMeta.Curve, startMoved, liveStartPos, endMoved, liveEndPos);
                    float effLen = MathUtils.Length(effCurve);
                    NetBezier3 effBezier = ToNetBezier3(effCurve);
                    if (effLen > 0.01f && GlobalUndoPolicy.TryFindCollinearSplitChain(
                            in effBezier, effLen, startId, endId, prefabId, ownerId,
                            available, matchedIndices, matchedMidNodeIds, maxPointDistance: 2.0f))
                    {
                        matched = true;
                        matchedViaMovedEndpoint = true;
                    }
                }

                if (matched && retained.Contains(oldEdgeEnt) &&
                    !matchedIndices.Exists(idx => candidateEdges[availToAll[idx]] == oldEdgeEnt))
                    matched = false;

                if (!matched)
                {
                    if (logUnreconciled)
                    {
                        StatusLogger.Write(
                            $"[State: undo-road-unreconciled, Reason: chain-mismatch, Edge: {oldEdgeEnt.Index}, " +
                            $"StartMoved: {startMoveDist:F2}m, EndMoved: {endMoveDist:F2}m, " +
                            $"OldLen: {oldMeta.CurveLength:F1}, CandEdges: {available.Count}]");
                    }
                    continue;
                }

                reconciledOriginals.Add(oldEdgeEnt);
                tx.HasRoadBuildReconciliation = true;

                for (int m = 0; m < matchedIndices.Count; m++)
                {
                    int allIdx = availToAll[matchedIndices[m]];
                    usedCandidateIndices.Add(allIdx);
                    Entity partEdge = candidateEdges[allIdx];
                    reconciledSkipCreated.Add(partEdge);
                    addRefreshTarget(partEdge);

                    // If a split half attaches to an endpoint that NodeReductionSystem shifted in-place,
                    // record an in-place curve stretch patch so Phase 2 restores its endpoint seamlessly
                    // alongside the moved node.
                    if ((startMoved || endMoved) && (matchedViaMovedEndpoint || startMoveDist > 0.1f || endMoveDist > 0.1f) &&
                        !tx.InPlaceNetPatches.ContainsKey(partEdge) && em.HasComponent<Edge>(partEdge))
                    {
                        Edge partE = em.GetComponentData<Edge>(partEdge);
                        bool touchesStart = startMoved && (partE.m_Start == mappedStart || partE.m_End == mappedStart);
                        bool touchesEnd = endMoved && (partE.m_Start == mappedEnd || partE.m_End == mappedEnd);
                        if ((touchesStart || touchesEnd) && TryBuildNetRecord(em, partEdge, out InPlaceNetRecord halfPatch) && halfPatch.HasCurve)
                        {
                            Bezier4x3 restoredCurve = halfPatch.Curve;
                            if (touchesStart)
                            {
                                restoredCurve = ShiftBezierEndpoint(restoredCurve, partE.m_Start == mappedStart, oldMeta.Curve.a - liveStartPos);
                            }
                            if (touchesEnd)
                            {
                                restoredCurve = ShiftBezierEndpoint(restoredCurve, partE.m_Start == mappedEnd, oldMeta.Curve.d - liveEndPos);
                            }
                            float restoredLen = MathUtils.Length(restoredCurve);
                            if (math.isfinite(restoredLen) && restoredLen > 0.01f)
                            {
                                halfPatch.Curve = restoredCurve;
                                halfPatch.CurveLength = restoredLen;
                                halfPatch.IsIncidentalBuildAdjustment = true;
                                RecordInPlacePatch(em, tx, halfPatch);
                            }
                        }
                    }
                }

                for (int m = 0; m < matchedMidNodeIds.Count; m++)
                {
                    int nodeId = matchedMidNodeIds[m];
                    if (nodeId > 0 && nodeId < idToEntity.Count)
                    {
                        addRefreshTarget(idToEntity[nodeId]);
                    }
                }
            }
        }

        private static Bezier4x3 SplitBezierAt(Bezier4x3 b, float t, bool takeSecond)
        {
            float3 ab = math.lerp(b.a, b.b, t);
            float3 bc = math.lerp(b.b, b.c, t);
            float3 cd = math.lerp(b.c, b.d, t);
            float3 abc = math.lerp(ab, bc, t);
            float3 bcd = math.lerp(bc, cd, t);
            float3 abcd = math.lerp(abc, bcd, t);
            return takeSecond
                ? new Bezier4x3(abcd, bcd, cd, b.d)
                : new Bezier4x3(b.a, ab, abc, abcd);
        }

        private static Bezier4x3 BuildPostMoveCurve(
            Bezier4x3 oldCurve,
            bool startMoved,
            float3 liveStartPos,
            bool endMoved,
            float3 liveEndPos)
        {
            float t0 = 0f;
            float t1 = 1f;
            if (startMoved)
            {
                float dStart = MathUtils.Distance(oldCurve.xz, liveStartPos.xz, out float tStart);
                if (dStart <= 2.0f && tStart > 0.01f && tStart < 0.95f)
                {
                    t0 = tStart;
                }
            }
            if (endMoved)
            {
                float dEnd = MathUtils.Distance(oldCurve.xz, liveEndPos.xz, out float tEnd);
                if (dEnd <= 2.0f && tEnd > t0 + 0.05f && tEnd < 0.99f)
                {
                    t1 = tEnd;
                }
            }

            Bezier4x3 result = oldCurve;
            if (t0 > 0.001f)
            {
                result = SplitBezierAt(result, t0, takeSecond: true);
                t1 = (t1 - t0) / math.max(1e-4f, 1f - t0);
            }
            if (t1 < 0.999f)
            {
                result = SplitBezierAt(result, math.clamp(t1, 0f, 1f), takeSecond: false);
            }

            if (startMoved)
            {
                float3 snapDelta = liveStartPos - result.a;
                if (math.lengthsq(snapDelta) > 1e-4f)
                {
                    result = ShiftBezierEndpoint(result, shiftStart: true, snapDelta);
                }
            }
            if (endMoved)
            {
                float3 snapDelta = liveEndPos - result.d;
                if (math.lengthsq(snapDelta) > 1e-4f)
                {
                    result = ShiftBezierEndpoint(result, shiftStart: false, snapDelta);
                }
            }

            return result;
        }

        private static Bezier4x3 ShiftBezierEndpoint(Bezier4x3 b, bool shiftStart, float3 delta)
        {
            if (shiftStart)
            {
                b.a += delta;
                b.b += delta * (2f / 3f);
                b.c += delta * (1f / 3f);
            }
            else
            {
                b.d += delta;
                b.c += delta * (2f / 3f);
                b.b += delta * (1f / 3f);
            }
            return b;
        }

        private static NetPoint3 ToNetPoint3(float3 p) => new NetPoint3(p.x, p.y, p.z);

        private static NetBezier3 ToNetBezier3(Bezier4x3 b) =>
            new NetBezier3(ToNetPoint3(b.a), ToNetPoint3(b.b), ToNetPoint3(b.c), ToNetPoint3(b.d));

        private static void ResolvePendingModifiedOriginals(
            EntityManager em,
            GlobalUndoTransaction tx,
            GlobalUndoTrackOptions opts,
            HashSet<Entity> reconciledOriginals,
            Dictionary<Entity, Entity> replacedNodeMap)
        {
            void FlushDeletedFallbacks(Dictionary<Entity, SnapshotReplay.DetachedSnapshot> dict)
            {
                if (dict == null || dict.Count == 0) return;
                foreach (var kv in dict)
                {
                    Entity orig = kv.Key;
                    if (reconciledOriginals != null && reconciledOriginals.Contains(orig)) continue;
                    if (IsDeletedOrMissing(em, orig) && tx.CapturedDeletedOriginals.Add(orig))
                    {
                        MergeSnapshotInto(tx, kv.Value);
                    }
                }
                dict.Clear();
            }

            FlushDeletedFallbacks(tx.PendingDeletedNetFallbacks);
            FlushDeletedFallbacks(tx.PendingModifiedDeleteFallbacks);

            if (tx.PendingModifiedInPlace != null && tx.PendingModifiedInPlace.Count > 0)
            {
                var refreshTargets = new HashSet<Entity>(tx.PreservedSplitRefreshTargets);
                foreach (var kv in tx.PendingModifiedInPlace)
                {
                    Entity orig = kv.Key;
                    InPlaceNetRecord before = kv.Value;
                    if (reconciledOriginals != null && reconciledOriginals.Contains(orig))
                    {
                        continue;
                    }
                    if (!em.Exists(orig) || em.HasComponent<Deleted>(orig) || !em.HasComponent<PrefabRef>(orig))
                    {
                        continue;
                    }
                    if (tx.InPlaceNetPatches.ContainsKey(orig))
                    {
                        // During coalesced multi-frame UpgradeTool drags on the same segment, keep the
                        // earliest pre-stroke patch (First-Write-Wins) and refresh the expected state
                        // to match the latest post-apply mutation so Undo Phase 0 does not false-conflict.
                        RefreshInPlaceExpectedState(em, tx, orig);
                        continue;
                    }
                    if (tx.CapturedDeletedOriginals.Contains(orig))
                    {
                        continue;
                    }

                    if (before.HasEdge && replacedNodeMap != null && replacedNodeMap.Count > 0)
                    {
                        if (replacedNodeMap.TryGetValue(before.EdgeStart, out Entity mappedStart)) before.EdgeStart = mappedStart;
                        if (replacedNodeMap.TryGetValue(before.EdgeEnd, out Entity mappedEnd)) before.EdgeEnd = mappedEnd;
                    }

                    if (!HasNetMutatedInPlace(em, orig, in before))
                    {
                        continue;
                    }

                    bool isSemantic = IsSemanticNetMutation(em, orig, in before, tx.SourceToolId);
                    if (isSemantic)
                    {
                        tx.HasSemanticUpgradeOrReplace = true;
                        before.IsIncidentalBuildAdjustment = false;
                    }
                    else
                    {
                        before.IsIncidentalBuildAdjustment = true;
                        // Incidental node rotation on an existing junction will be recalculated automatically
                        // when the new branch is deleted; refresh it instead of creating a brittle patch.
                        if (IsPureIncidentalNodeRotationChange(em, orig, in before))
                        {
                            if (refreshTargets.Add(orig)) tx.PreservedSplitRefreshTargets.Add(orig);
                            continue;
                        }
                    }

                    RecordInPlacePatch(em, tx, before);
                }
                tx.PendingModifiedInPlace.Clear();
            }
        }

        private static bool HasNetMutatedInPlace(EntityManager em, Entity entity, in InPlaceNetRecord before, bool ignoreNodeRotation = false)
        {
            if (em.GetComponentData<PrefabRef>(entity).m_Prefab != before.Prefab) return true;

            bool liveHasUpgraded = em.HasComponent<Upgraded>(entity);
            if (liveHasUpgraded != before.HasUpgraded) return true;
            if (liveHasUpgraded)
            {
                CompositionFlags liveFlags = em.GetComponentData<Upgraded>(entity).m_Flags;
                if (liveFlags.m_General != before.UpgradedFlags.m_General ||
                    liveFlags.m_Left != before.UpgradedFlags.m_Left ||
                    liveFlags.m_Right != before.UpgradedFlags.m_Right)
                {
                    return true;
                }
            }

            bool liveHasRoundabout = em.HasComponent<Roundabout>(entity);
            if (liveHasRoundabout != before.HasRoundabout ||
                (liveHasRoundabout && math.abs(em.GetComponentData<Roundabout>(entity).m_Radius - before.RoundaboutRadius) > 1e-3f))
            {
                return true;
            }

            bool liveHasCustomColor = em.HasComponent<NetCustomColorVariation>(entity);
            if (liveHasCustomColor != before.HasCustomColor ||
                (liveHasCustomColor && em.GetComponentData<NetCustomColorVariation>(entity).m_ColorSet != before.CustomColor))
            {
                return true;
            }

            bool liveHasElev = em.HasComponent<NetElevation>(entity);
            if (liveHasElev != before.HasElevation) return true;
            if (liveHasElev && math.distancesq(em.GetComponentData<NetElevation>(entity).m_Elevation, before.Elevation) > 1e-4f)
            {
                return true;
            }

            if (before.HasEdge && em.HasComponent<Edge>(entity))
            {
                Edge liveEdge = em.GetComponentData<Edge>(entity);
                if (liveEdge.m_Start != before.EdgeStart || liveEdge.m_End != before.EdgeEnd) return true;
            }

            if (before.HasCurve && em.HasComponent<Curve>(entity))
            {
                Curve live = em.GetComponentData<Curve>(entity);
                Bezier4x3 lc = live.m_Bezier;
                if (math.abs(live.m_Length - before.CurveLength) > 0.01f ||
                    math.distancesq(lc.a, before.Curve.a) > 1e-4f ||
                    math.distancesq(lc.b, before.Curve.b) > 1e-4f ||
                    math.distancesq(lc.c, before.Curve.c) > 1e-4f ||
                    math.distancesq(lc.d, before.Curve.d) > 1e-4f)
                {
                    return true;
                }
            }

            if (before.IsNode && em.HasComponent<NetNode>(entity))
            {
                NetNode liveNode = em.GetComponentData<NetNode>(entity);
                if (math.distancesq(liveNode.m_Position, before.NodePosition) > 1e-4f) return true;
                if (!ignoreNodeRotation && math.abs(math.dot(liveNode.m_Rotation.value, before.NodeRotation.value)) < 0.9999f)
                {
                    return true;
                }
            }

            bool liveHasSubRep = em.HasBuffer<SubReplacement>(entity);
            if (liveHasSubRep != before.HasSubReplacements) return true;
            if (liveHasSubRep)
            {
                DynamicBuffer<SubReplacement> liveBuf = em.GetBuffer<SubReplacement>(entity, isReadOnly: true);
                int beforeLen = before.SubReplacements != null ? before.SubReplacements.Length : 0;
                if (liveBuf.Length != beforeLen) return true;
                for (int i = 0; i < beforeLen; i++)
                {
                    if (!liveBuf[i].Equals(before.SubReplacements[i])) return true;
                }
            }

            return false;
        }

        private static void MergeSnapshotInto(GlobalUndoTransaction tx, SnapshotReplay.DetachedSnapshot src)
        {
            tx.DeletedSnapshot = SnapshotReplay.MergeDetachedSnapshots(tx.DeletedSnapshot, src);
        }

        private static void CaptureCreatedEntitiesPostApply(
            EntityManager em,
            List<Entity> created,
            GlobalUndoTransaction tx,
            HashSet<Entity> reconciledSkipCreated)
        {
            if (created == null || created.Count == 0) return;

            var batchSet = new HashSet<Entity>(created);
            for (int i = 0; i < created.Count; i++)
            {
                Entity e = created[i];
                if (!IsAlivePermanent(em, e)) continue;
                if (reconciledSkipCreated != null && reconciledSkipCreated.Contains(e)) continue;
                if (tx.RecordedAreaDistrictEntities != null && tx.RecordedAreaDistrictEntities.Contains(e)) continue;
                if (tx.CreatedEntitySet.Contains(e)) continue;

                if (em.HasComponent<Vehicle>(e) || em.HasComponent<Creature>(e) || em.HasComponent<Game.Objects.Moving>(e) ||
                    em.HasComponent<Lane>(e) || em.HasComponent<MapTile>(e) || em.HasComponent<District>(e) ||
                    em.HasComponent<OverlayDistrict>(e) || em.HasComponent<Block>(e) || em.HasComponent<Game.Tools.Brush>(e))
                {
                    continue;
                }

                // When Area Tool creates a standalone Surface/Lot/Extractor/Space, AreaDistrictTracker owns it
                // (so disabling UndoTrackSurfacesAndLots suppresses it instead of leaking into Build).
                if (GlobalUndoPolicy.IsAreaToolId(tx.SourceToolId) && IsTrackedSurfaceOrLotArea(em, e))
                {
                    continue;
                }

                if (em.HasComponent<NetNode>(e) && !em.HasComponent<Edge>(e)) continue;

                bool isStaticBuildable =
                    em.HasComponent<Edge>(e) ||
                    em.HasComponent<Building>(e) ||
                    em.HasComponent<Area>(e) ||
                    em.HasComponent<GameObject>(e) ||
                    em.HasComponent<Game.Buildings.ServiceUpgrade>(e);
                if (!isStaticBuildable) continue;

                bool hasOwner = em.HasComponent<Owner>(e);
                Entity ownerEntity = Entity.Null;
                if (hasOwner)
                {
                    ownerEntity = em.GetComponentData<Owner>(e).m_Owner;
                    if (ownerEntity != Entity.Null &&
                        (batchSet.Contains(ownerEntity) || tx.CreatedEntitySet.Contains(ownerEntity)))
                    {
                        continue;
                    }
                    if (!em.HasComponent<Game.Buildings.ServiceUpgrade>(e)) continue;
                }

                if (tx.CreatedEntities.Count >= SnapshotReplay.MaxEntitiesPerSnapshot) break;

                Entity prefab = em.HasComponent<PrefabRef>(e) ? em.GetComponentData<PrefabRef>(e).m_Prefab : Entity.Null;
                bool isServiceUpgrade = em.HasComponent<Game.Buildings.ServiceUpgrade>(e);
                tx.CreatedEntitySet.Add(e);
                tx.CreatedEntities.Add(new CreatedEntityRecord
                {
                    Entity = e,
                    Prefab = prefab,
                    HasOwner = hasOwner,
                    OwnerEntity = ownerEntity,
                    IsServiceUpgrade = isServiceUpgrade,
                });
            }
        }
    }
}
