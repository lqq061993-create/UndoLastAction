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
        private sealed class FrozenRootRecord
        {
            public UndoOperationKind Kind;
            public AssetCategory ObjCategory;
            public UndoNetRecord Net;
            public UndoAreaRecord Area;
            public UndoBuildingRecord Building;
            public UndoObjectRecord Object;
            public int Weight;
            public bool Failed;
            public int BuildingChildNotCaptured;
            public bool Truncated;
        }

        private sealed class FrozenBatchCapture
        {
            public readonly Dictionary<Entity, FrozenRootRecord> Roots = new Dictionary<Entity, FrozenRootRecord>();
            public readonly HashSet<Entity> RecordedRoots = new HashSet<Entity>();
            public readonly Dictionary<Entity, AssetCategory> SkippedByBudget = new Dictionary<Entity, AssetCategory>();
            public readonly List<FrozenRootRecord> SubmittedNets = new List<FrozenRootRecord>();
            public readonly List<FrozenRootRecord> SubmittedBuildings = new List<FrozenRootRecord>();
            public readonly List<FrozenRootRecord> SubmittedAreas = new List<FrozenRootRecord>();
            public readonly List<FrozenRootRecord> SubmittedObjects = new List<FrozenRootRecord>();
            public int NetWeight;
            public int BuildingWeight;
            public int AreaWeight;
            public int ObjectWeight;
            public int FrozenTotalWeight;
            public bool FrozenTruncated;
            public UndoCategoryCounts SubmittedSkippedByBudget;
            public UndoCategoryCounts EstimatedMisses;

            public int SubmittedWeightUpToTier(int tier) => tier switch
            {
                0 => NetWeight,
                1 => NetWeight + BuildingWeight,
                2 => NetWeight + BuildingWeight + AreaWeight,
                _ => NetWeight + BuildingWeight + AreaWeight + ObjectWeight,
            };

            public void AddSubmitted(FrozenRootRecord rec)
            {
                if (rec == null) return;
                switch (rec.Kind)
                {
                    case UndoOperationKind.Net:
                        SubmittedNets.Add(rec);
                        NetWeight += rec.Weight;
                        break;
                    case UndoOperationKind.Building:
                        SubmittedBuildings.Add(rec);
                        BuildingWeight += rec.Weight;
                        break;
                    case UndoOperationKind.Area:
                        SubmittedAreas.Add(rec);
                        AreaWeight += rec.Weight;
                        break;
                    case UndoOperationKind.Object:
                        SubmittedObjects.Add(rec);
                        ObjectWeight += rec.Weight;
                        break;
                }
            }
        }

        internal int FrozenCaptureRootsForTest => m_FrozenBatchCapture?.Roots.Count ?? 0;
        internal int FrozenCaptureWeightForTest => m_FrozenBatchCapture?.FrozenTotalWeight ?? 0;
        private static int GetCapturePriorityTier(EntityManager em, Entity entity)
        {
            if (em.HasComponent<Edge>(entity)) return 0;
            if (em.HasComponent<Building>(entity)) return 1;
            if (em.HasComponent<Area>(entity)) return 2;
            return 3;
        }

        private static List<Entity> CollectPrioritizedCaptureRoots(EntityManager em, IEnumerable<Entity> source)
        {
            var nets = new List<Entity>();
            var buildings = new List<Entity>();
            var areas = new List<Entity>();
            var objects = new List<Entity>();
            var seen = source is HashSet<Entity> ? null : new HashSet<Entity>();

            foreach (Entity entity in source)
            {
                if (entity == Entity.Null || (seen != null && !seen.Add(entity)) || !em.Exists(entity) || em.HasComponent<Deleted>(entity))
                {
                    continue;
                }

                if (em.HasComponent<Vehicle>(entity) || em.HasComponent<Creature>(entity) ||
                    (em.HasComponent<NetNode>(entity) && !em.HasComponent<Edge>(entity)))
                {
                    continue;
                }

                switch (GetCapturePriorityTier(em, entity))
                {
                    case 0: nets.Add(entity); break;
                    case 1: buildings.Add(entity); break;
                    case 2: areas.Add(entity); break;
                    default: objects.Add(entity); break;
                }
            }

            if (nets.Count > 1) nets.Sort(EntityOrder.ByIndex);
            if (buildings.Count > 1) buildings.Sort(EntityOrder.ByIndex);
            if (areas.Count > 1) areas.Sort(EntityOrder.ByIndex);
            if (objects.Count > 1) objects.Sort(EntityOrder.ByIndex);

            var ordered = new List<Entity>(nets.Count + buildings.Count + areas.Count + objects.Count);
            ordered.AddRange(nets);
            ordered.AddRange(buildings);
            ordered.AddRange(areas);
            ordered.AddRange(objects);
            return ordered;
        }

        private static AssetCategory BudgetCategory(EntityManager em, Entity entity)
        {
            if (em.HasComponent<Edge>(entity)) return AssetCategory.Network;
            if (em.HasComponent<Building>(entity)) return AssetCategory.Building;
            if (em.HasComponent<Area>(entity)) return AssetCategory.Area;
            return ClassifyObjectCategory(em, entity);
        }

        public bool PrepareBatchedCapture(EntityManager em, DeletionPlan fullPlan, bool estimateOnly = false)
        {
            m_FrozenBatchCapture = null;
            m_DeletionCapture = null;
            if (HasActiveUndo || fullPlan == null || fullPlan.Submitted.Count == 0)
            {
                return false;
            }

            var frozen = new FrozenBatchCapture();
            List<Entity> ordered = CollectPrioritizedCaptureRoots(em, fullPlan.Roots ?? fullPlan.Submitted);
            int totalWeight = 0;

            for (int i = 0; i < ordered.Count; i++)
            {
                Entity entity = ordered[i];
                if (totalWeight >= MaxEntitiesPerSnapshot)
                {
                    if (!IsBudgetCaptureRoot(em, entity, fullPlan)) continue;
                    frozen.FrozenTruncated = true;
                    AssetCategory category = BudgetCategory(em, entity);
                    if (!estimateOnly) frozen.SkippedByBudget.Add(entity, category);
                    frozen.EstimatedMisses.Add(category, 1);
                    continue;
                }

                int cursor = totalWeight;
                bool localTruncated = false;
                if (TryCaptureSingleRoot(em, entity, fullPlan, ref cursor, ref localTruncated,
                        out FrozenRootRecord record, estimateOnly))
                {
                    // A preview needs the cursor and omissions only. Successful leaf records
                    // have no omissions and never need to survive this iteration.
                    if (!estimateOnly)
                    {
                        record.Truncated = localTruncated;
                        frozen.Roots[entity] = record;
                    }
                    if (record != null) CountMisses(ref frozen.EstimatedMisses, record);
                    totalWeight = cursor;
                    if (localTruncated)
                    {
                        frozen.FrozenTruncated = true;
                    }
                }
            }

            frozen.FrozenTotalWeight = totalWeight;
            m_FrozenBatchCapture = frozen;
            return frozen.FrozenTruncated;
        }

        internal (int captured, UndoCategoryCounts uncaptured) GetPreparedCoverage()
        {
            var frozen = m_FrozenBatchCapture;
            if (frozen == null) return (0, default);
            return (frozen.FrozenTotalWeight, frozen.EstimatedMisses);
        }

        // Count during the existing scan. Do not allocate a second snapshot just for totals.
        private static void CountMisses(ref UndoCategoryCounts counts, FrozenRootRecord rec)
        {
            if (rec.Kind == UndoOperationKind.Building) counts.Buildings += rec.BuildingChildNotCaptured;
            if (!rec.Failed) return;
            switch (rec.Kind)
            {
                case UndoOperationKind.Net: counts.Networks++; break;
                case UndoOperationKind.Area: counts.Areas++; break;
                case UndoOperationKind.Building: counts.Buildings++; break;
                case UndoOperationKind.Object: counts.Add(rec.ObjCategory, 1); break;
            }
        }

        public void DiscardPreparedCapture()
        {
            m_FrozenBatchCapture = null;
        }

        public void RecordSubmittedBatch(EntityManager em, DeletionPlan submittedPlan, bool frozenOnly = false)
        {
            if (HasActiveUndo || submittedPlan == null || submittedPlan.Submitted.Count == 0)
            {
                return;
            }

            if (m_FrozenBatchCapture == null)
            {
                CaptureBeforeDelete(em, submittedPlan, deferCommit: true);
                return;
            }

            var frozen = m_FrozenBatchCapture;
            var roots = submittedPlan.Roots ?? submittedPlan.Submitted;

            foreach (Entity entity in roots)
            {
                if (entity == Entity.Null || !frozen.RecordedRoots.Add(entity))
                {
                    continue;
                }

                if (frozen.Roots.TryGetValue(entity, out FrozenRootRecord frozenRec))
                {
                    frozen.AddSubmitted(frozenRec);
                    continue;
                }

                if (frozen.SkippedByBudget.TryGetValue(entity, out AssetCategory category))
                {
                    frozen.SubmittedSkippedByBudget.Add(category, 1);
                    continue;
                }

                if (frozenOnly) continue;

                int tier = GetCapturePriorityTier(em, entity);
                if (frozen.SubmittedWeightUpToTier(tier) >= MaxEntitiesPerSnapshot)
                {
                    frozen.SubmittedSkippedByBudget.Add(BudgetCategory(em, entity), 1);
                    continue;
                }

                int cursor = 0;
                bool localTruncated = false;
                if (TryCaptureSingleRoot(em, entity, submittedPlan, ref cursor, ref localTruncated, out FrozenRootRecord fallbackRec))
                {
                    fallbackRec.Truncated = localTruncated;
                    frozen.AddSubmitted(fallbackRec);
                }
            }
        }

        public void CaptureBeforeDelete(EntityManager em, DeletionPlan plan, bool deferCommit = false)
        {
            if (plan == null || plan.Submitted.Count == 0)
            {
                return;
            }

            if (HasActiveUndo) return;
            var snapshot = m_DeletionCapture ?? new UndoSnapshot();
            int recordedWeight = snapshot.TotalCount;

            List<Entity> ordered = CollectPrioritizedCaptureRoots(em, plan.Roots ?? plan.Submitted);
            for (int i = 0; i < ordered.Count; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot)
                {
                    snapshot.Truncated = true;
                    snapshot.NotCaptured.Add(BudgetCategory(em, ordered[i]), 1);
                    continue;
                }

                Entity entity = ordered[i];
                int tempWeight = recordedWeight;
                bool localTruncated = false;
                if (TryCaptureSingleRoot(em, entity, plan, ref tempWeight, ref localTruncated, out FrozenRootRecord record))
                {
                    if (localTruncated) snapshot.Truncated = true;
                    AppendCapturedRoot(snapshot, record, ref recordedWeight);
                }
            }

            snapshot.TotalCount = recordedWeight;

            if (deferCommit)
                m_DeletionCapture = snapshot;
            else
            {
                m_FrozenBatchCapture = null;
                if (Mod.Settings != null) m_Tracker.MaxHistory = Mod.Settings.MaxUndoHistorySteps;
                m_Tracker.OnCaptureCompleted(snapshot);
            }
        }

        private static bool IsBudgetCaptureRoot(EntityManager em, Entity entity, DeletionPlan plan)
        {
            if (em.HasComponent<Vehicle>(entity) || em.HasComponent<Creature>(entity) ||
                em.HasComponent<Game.Objects.Moving>(entity)) return false;
            if (em.HasComponent<Edge>(entity)) return IsStandaloneCaptureEdge(em, entity, plan);
            if (em.HasComponent<Area>(entity)) return TryGetAreaCaptureOwner(em, entity, plan, out _);
            return (em.HasComponent<Building>(entity) || em.HasComponent<GameObject>(entity)) &&
                !em.HasComponent<Owner>(entity);
        }

        private static bool IsStandaloneCaptureEdge(EntityManager em, Entity entity, DeletionPlan plan)
        {
            bool hasOwner = em.HasComponent<Owner>(entity);
            bool ownerInPlan = hasOwner && IsPlanned(em.GetComponentData<Owner>(entity).m_Owner, plan);
            if (!ownerInPlan && em.HasComponent<Attached>(entity))
            {
                Entity parent = em.GetComponentData<Attached>(entity).m_Parent;
                if (IsPlanned(parent, plan) && IsSubNetOf(em, parent, entity)) return false;
            }
            return SelectiveUndoLogic.ShouldCaptureEdgeAsStandalone(hasOwner, ownerInPlan);
        }

        private static bool TryGetAreaCaptureOwner(EntityManager em, Entity entity, DeletionPlan plan, out Entity liveOwner)
        {
            liveOwner = Entity.Null;
            if (em.HasComponent<MapTile>(entity) || em.HasComponent<District>(entity) || em.HasComponent<OverlayDistrict>(entity))
                return false;
            if (!em.HasComponent<Owner>(entity)) return true;

            Entity owner = em.GetComponentData<Owner>(entity).m_Owner;
            if (owner == Entity.Null || !em.Exists(owner) || em.HasComponent<Deleted>(owner) || IsPlanned(owner, plan))
                return false;

            liveOwner = owner;
            return true;
        }

        private static bool IsPlanned(Entity entity, DeletionPlan plan) =>
            entity != Entity.Null && plan != null && (plan.Submitted.Contains(entity) || plan.Roots.Contains(entity));

        private static bool TryCaptureSingleRoot(
            EntityManager em,
            Entity entity,
            DeletionPlan plan,
            ref int weightCursor,
            ref bool truncated,
            out FrozenRootRecord record, bool estimateOnly = false)
        {
            record = null;
            if (!em.Exists(entity) || em.HasComponent<Deleted>(entity))
            {
                return false;
            }

            // Never recreate transient simulation entities (vehicles, citizens, animals).
            if (em.HasComponent<Vehicle>(entity) || em.HasComponent<Creature>(entity) || em.HasComponent<Game.Objects.Moving>(entity))
            {
                return false;
            }

            // Root nodes are recreated automatically from restored Edge NetCourse records.
            if (em.HasComponent<NetNode>(entity) && !em.HasComponent<Edge>(entity))
            {
                return false;
            }

            if (em.HasComponent<Edge>(entity))
            {
                if (!IsStandaloneCaptureEdge(em, entity, plan)) return false;

                if (TryCaptureNetRecord(em, entity, out UndoNetRecord netRec))
                {
                    weightCursor++;
                    if (estimateOnly) return true;
                    record = new FrozenRootRecord { Kind = UndoOperationKind.Net, Net = netRec, Weight = 1 };
                    return true;
                }

                record = new FrozenRootRecord { Kind = UndoOperationKind.Net, Failed = true };
                return true;
            }

            if (em.HasComponent<Area>(entity))
            {
                if (!TryGetAreaCaptureOwner(em, entity, plan, out Entity liveOwner)) return false;

                if (TryCaptureAreaRecord(em, entity, out UndoAreaRecord areaRec, liveOwner))
                {
                    weightCursor++;
                    if (estimateOnly) return true;
                    record = new FrozenRootRecord { Kind = UndoOperationKind.Area, Area = areaRec, Weight = 1 };
                    return true;
                }

                record = new FrozenRootRecord { Kind = UndoOperationKind.Area, Failed = true };
                return true;
            }

            if (em.HasComponent<Building>(entity))
            {
                if (em.HasComponent<Owner>(entity))
                {
                    return false;
                }

                int weightBefore = weightCursor;
                int childNotCaptured = 0;
                if (TryCaptureBuildingRecord(em, entity, ref weightCursor, ref truncated, ref childNotCaptured, out UndoBuildingRecord bldRec))
                {
                    record = new FrozenRootRecord
                    {
                        Kind = UndoOperationKind.Building,
                        Building = bldRec,
                        Weight = weightCursor - weightBefore,
                        BuildingChildNotCaptured = childNotCaptured,
                    };
                    return true;
                }

                record = new FrozenRootRecord
                {
                    Kind = UndoOperationKind.Building,
                    Failed = true,
                    BuildingChildNotCaptured = childNotCaptured,
                };
                return true;
            }

            if (em.HasComponent<GameObject>(entity) && !em.HasComponent<Owner>(entity))
            {
                AssetCategory objCategory = ClassifyObjectCategory(em, entity);
                if (SelectiveUndoClassifier.ToMaskBit(objCategory) == UndoAssetMask.None)
                {
                    return false;
                }

                if (TryCaptureObjectRecord(em, entity, objCategory, out UndoObjectRecord objRec))
                {
                    weightCursor++;
                    if (estimateOnly) return true;
                    record = new FrozenRootRecord
                    {
                        Kind = UndoOperationKind.Object,
                        ObjCategory = objCategory,
                        Object = objRec,
                        Weight = 1,
                    };
                    return true;
                }

                record = new FrozenRootRecord { Kind = UndoOperationKind.Object, ObjCategory = objCategory, Failed = true };
                return true;
            }

            return false;
        }

        private static void AppendCapturedRoot(UndoSnapshot snapshot, FrozenRootRecord rec, ref int recordedWeight)
        {
            if (rec == null) return;
            CountMisses(ref snapshot.NotCaptured, rec);
            if (rec.Failed) return;
            switch (rec.Kind)
            {
                case UndoOperationKind.Net:
                    snapshot.Nets.Add(rec.Net);
                    snapshot.Counts.Networks += rec.Weight;
                    break;
                case UndoOperationKind.Area:
                    snapshot.Areas.Add(rec.Area);
                    snapshot.Counts.Areas += rec.Weight;
                    break;
                case UndoOperationKind.Building:
                    snapshot.Buildings.Add(rec.Building);
                    snapshot.Counts.Buildings += rec.Weight;
                    break;
                case UndoOperationKind.Object:
                    snapshot.Objects.Add(rec.Object);
                    snapshot.Counts.Add(rec.ObjCategory, rec.Weight);
                    break;
                default: return;
            }
            recordedWeight += rec.Weight;
        }

        private static void AppendSubmittedTier(UndoSnapshot snapshot, List<FrozenRootRecord> records, ref int recordedWeight)
        {
            for (int i = 0; i < records.Count; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot)
                {
                    snapshot.Truncated = true;
                    FrozenRootRecord omitted = records[i];
                    switch (omitted.Kind)
                    {
                        case UndoOperationKind.Net: snapshot.NotCaptured.Networks++; break;
                        case UndoOperationKind.Building: snapshot.NotCaptured.Buildings += 1 + omitted.BuildingChildNotCaptured; break;
                        case UndoOperationKind.Area: snapshot.NotCaptured.Areas++; break;
                        case UndoOperationKind.Object: snapshot.NotCaptured.Add(omitted.ObjCategory, 1); break;
                    }
                    continue;
                }

                FrozenRootRecord rec = records[i];
                if (rec.Truncated) snapshot.Truncated = true;
                AppendCapturedRoot(snapshot, rec, ref recordedWeight);
            }
        }

        internal DetachedSnapshot CaptureDetachedSnapshot(EntityManager em, DeletionPlan plan)
        {
            return MergeIntoDetachedSnapshot(em, null, plan, null);
        }

        internal DetachedSnapshot MergeIntoDetachedSnapshot(
            EntityManager em,
            DetachedSnapshot target,
            DeletionPlan plan,
            HashSet<Entity> seenOriginals)
        {
            if (plan == null || plan.Submitted.Count == 0)
            {
                return target;
            }

            UndoSnapshot snapshot = (target?.RawSnapshot as UndoSnapshot) ?? new UndoSnapshot();
            int recordedWeight = snapshot.TotalCount;

            List<Entity> ordered = CollectPrioritizedCaptureRoots(em, plan.Roots ?? plan.Submitted);
            for (int i = 0; i < ordered.Count; i++)
            {
                Entity entity = ordered[i];
                if (seenOriginals != null && !seenOriginals.Add(entity))
                {
                    continue;
                }

                if (recordedWeight >= MaxEntitiesPerSnapshot)
                {
                    snapshot.Truncated = true;
                    snapshot.NotCaptured.Add(BudgetCategory(em, entity), 1);
                    continue;
                }

                int tempWeight = recordedWeight;
                bool localTruncated = false;
                if (TryCaptureSingleRoot(em, entity, plan, ref tempWeight, ref localTruncated, out FrozenRootRecord record))
                {
                    if (localTruncated) snapshot.Truncated = true;
                    AppendCapturedRoot(snapshot, record, ref recordedWeight);
                }
            }

            snapshot.TotalCount = recordedWeight;
            return target != null && ReferenceEquals(target.RawSnapshot, snapshot)
                ? target
                : new DetachedSnapshot(snapshot, snapshot);
        }

        internal static DetachedSnapshot MergeDetachedSnapshots(DetachedSnapshot dstWrap, DetachedSnapshot srcWrap)
        {
            UndoSnapshot src = srcWrap?.RawSnapshot as UndoSnapshot;
            if (src == null || (src.TotalCount <= 0 && src.NotCaptured.Total <= 0))
            {
                return dstWrap;
            }
            UndoSnapshot dst = dstWrap?.RawSnapshot as UndoSnapshot;
            if (dst == null)
            {
                return srcWrap;
            }

            if (dst.TotalCount + src.TotalCount > MaxEntitiesPerSnapshot)
            {
                dst.Truncated = true;
                dst.NotCaptured.Add(src.Counts);
                dst.NotCaptured.Add(src.NotCaptured);
                return dstWrap;
            }

            dst.Nets.AddRange(src.Nets);
            dst.Areas.AddRange(src.Areas);
            dst.Buildings.AddRange(src.Buildings);
            dst.Objects.AddRange(src.Objects);
            dst.Counts.Buildings += src.Counts.Buildings;
            dst.Counts.Networks += src.Counts.Networks;
            dst.Counts.Areas += src.Counts.Areas;
            dst.Counts.Trees += src.Counts.Trees;
            dst.Counts.Props += src.Counts.Props;
            dst.Counts.Decals += src.Counts.Decals;
            dst.NotCaptured.Add(src.NotCaptured);
            dst.TotalCount += src.TotalCount;
            dst.Truncated |= src.Truncated;
            return dstWrap;
        }

        internal DetachedSnapshot FinalizeDeferredCaptureDetached()
        {
            UndoSnapshot snapshot = FinalizeDeferredCaptureInternal();
            return snapshot != null ? new DetachedSnapshot(snapshot, snapshot) : null;
        }

        private UndoSnapshot FinalizeDeferredCaptureInternal()
        {
            FrozenBatchCapture frozen = m_FrozenBatchCapture;
            m_FrozenBatchCapture = null;

            UndoSnapshot snapshot = m_DeletionCapture;
            m_DeletionCapture = null;

            if (frozen != null && frozen.RecordedRoots.Count > 0)
            {
                snapshot ??= new UndoSnapshot();
                int recordedWeight = snapshot.TotalCount;
                if (frozen.SubmittedSkippedByBudget.Total > 0)
                {
                    snapshot.Truncated = true;
                    snapshot.NotCaptured.Add(frozen.SubmittedSkippedByBudget);
                }

                AppendSubmittedTier(snapshot, frozen.SubmittedNets, ref recordedWeight);
                AppendSubmittedTier(snapshot, frozen.SubmittedBuildings, ref recordedWeight);
                AppendSubmittedTier(snapshot, frozen.SubmittedAreas, ref recordedWeight);
                AppendSubmittedTier(snapshot, frozen.SubmittedObjects, ref recordedWeight);
                snapshot.TotalCount = recordedWeight;
            }

            return snapshot;
        }

        public void CommitDeletionCapture()
        {
            UndoSnapshot snapshot = FinalizeDeferredCaptureInternal();
            if (snapshot != null)
            {
                if (Mod.Settings != null) m_Tracker.MaxHistory = Mod.Settings.MaxUndoHistorySteps;
                m_Tracker.OnCaptureCompleted(snapshot);
            }
        }

        internal static DetachedSnapshot KeepDetachedCategories(DetachedSnapshot wrap, UndoAssetMask mask)
        {
            if (!(wrap?.RawSnapshot is UndoSnapshot original)) return null;
            UndoCategoryCounts counts = original.Counts.Filter(mask);
            if (counts.Total == 0) return null;

            var remainder = new UndoSnapshot
            {
                Counts = counts,
                OperationId = original.OperationId,
                NotCaptured = original.NotCaptured.Filter(mask),
                TotalCount = counts.Total,
                Truncated = original.Truncated,
            };
            if ((mask & UndoAssetMask.Networks) != 0) remainder.Nets.AddRange(original.Nets);
            if ((mask & UndoAssetMask.Areas) != 0) remainder.Areas.AddRange(original.Areas);
            if ((mask & UndoAssetMask.Buildings) != 0) remainder.Buildings.AddRange(original.Buildings);
            foreach (var entity in original.Objects)
            {
                if ((SelectiveUndoClassifier.ToMaskBit(entity.Category) & mask) != 0)
                    remainder.Objects.Add(entity);
            }
            return new DetachedSnapshot(remainder, remainder);
        }

        private static int ReadSeed(EntityManager em, Entity entity, Entity prefab)
        {
            if (em.HasComponent<PseudoRandomSeed>(entity))
            {
                return em.GetComponentData<PseudoRandomSeed>(entity).m_Seed;
            }
            unchecked
            {
                int h = (entity.Index * 73856093) ^ (prefab.Index * 19349663) ^ 0x51F3A1;
                return h == 0 ? 1 : h;
            }
        }

        private static bool IsSubNetOf(EntityManager em, Entity parent, Entity edge)
        {
            if (parent == Entity.Null || edge == Entity.Null || !em.Exists(parent) || !em.HasBuffer<Game.Net.SubNet>(parent))
            {
                return false;
            }

            DynamicBuffer<Game.Net.SubNet> buf = em.GetBuffer<Game.Net.SubNet>(parent, true);
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i].m_SubNet == edge) return true;
            }
            return false;
        }

        private static int ReadParentMesh(EntityManager em, Entity entity, int fallback)
        {
            if (entity != Entity.Null && em.Exists(entity) && em.HasComponent<LocalTransformCache>(entity))
            {
                return em.GetComponentData<LocalTransformCache>(entity).m_ParentMesh;
            }
            return fallback;
        }

        private static UndoAttachedRef CaptureAttachedRef(EntityManager em, Entity attachedParent)
        {
            if (attachedParent == Entity.Null || !em.Exists(attachedParent) || em.HasComponent<Deleted>(attachedParent))
            {
                return default;
            }

            Entity prefab = em.HasComponent<PrefabRef>(attachedParent)
                ? em.GetComponentData<PrefabRef>(attachedParent).m_Prefab
                : Entity.Null;

            if (em.HasComponent<Edge>(attachedParent) && em.HasComponent<Curve>(attachedParent))
            {
                Bezier4x3 b = em.GetComponentData<Curve>(attachedParent).m_Bezier;
                float3 mid = 0.125f * b.a + 0.375f * b.b + 0.375f * b.c + 0.125f * b.d;
                return new UndoAttachedRef
                {
                    OriginalEntity = attachedParent,
                    Prefab = prefab,
                    Position = IsFinite(mid) ? mid : float3.zero,
                    IsNetEdge = true,
                };
            }

            if (em.HasComponent<NetNode>(attachedParent))
            {
                float3 pos = em.GetComponentData<NetNode>(attachedParent).m_Position;
                return new UndoAttachedRef
                {
                    OriginalEntity = attachedParent,
                    Prefab = prefab,
                    Position = IsFinite(pos) ? pos : float3.zero,
                    IsNetNode = true,
                };
            }

            if (em.HasComponent<Game.Objects.Transform>(attachedParent))
            {
                float3 pos = em.GetComponentData<Game.Objects.Transform>(attachedParent).m_Position;
                return new UndoAttachedRef
                {
                    OriginalEntity = attachedParent,
                    Prefab = prefab,
                    Position = IsFinite(pos) ? pos : float3.zero,
                };
            }

            return new UndoAttachedRef { OriginalEntity = attachedParent, Prefab = prefab };
        }

        private static bool IsNodeOwnedBy(EntityManager em, Entity node, Entity expectedOwner)
        {
            if (expectedOwner == Entity.Null || node == Entity.Null || !em.Exists(node) || !em.HasComponent<Owner>(node))
            {
                return false;
            }
            return em.GetComponentData<Owner>(node).m_Owner == expectedOwner;
        }

        /// <summary>
        /// Outside Editor mode, live building SubNet nodes do not carry LocalTransformCache, so
        /// ReadParentMesh falls back to -1. CourseSplitSystem.CalculateElevation zeroes elevation on
        /// owned SubNets whenever m_ParentMesh &lt; 0. Recover exact m_ParentMesh from the owner
        /// prefab's Game.Prefabs.SubNet buffer by matching world endpoints (forward or LHT-inverted).
        /// </summary>
        private static void ResolveSubNetParentMeshes(
            EntityManager em,
            Entity owner,
            Entity subNetPrefab,
            float3 startPos,
            float3 endPos,
            ref int startParentMesh,
            ref int endParentMesh)
        {
            if (owner == Entity.Null || !em.Exists(owner) ||
                !em.HasComponent<PrefabRef>(owner) || !em.HasComponent<Game.Objects.Transform>(owner))
            {
                return;
            }

            Entity ownerPrefab = em.GetComponentData<PrefabRef>(owner).m_Prefab;
            if (ownerPrefab == Entity.Null || !em.Exists(ownerPrefab) ||
                !em.HasBuffer<Game.Prefabs.SubNet>(ownerPrefab))
            {
                return;
            }

            var ownerTr = em.GetComponentData<Game.Objects.Transform>(owner);
            if (!IsFinite(ownerTr.m_Position) || !IsFinite(ownerTr.m_Rotation))
            {
                return;
            }

            DynamicBuffer<Game.Prefabs.SubNet> prefabSubNets = em.GetBuffer<Game.Prefabs.SubNet>(ownerPrefab, true);
            const float maxEndpointDistSq = 1.0f; // 1.0m XZ tolerance per endpoint
            float bestScore = float.MaxValue;
            int matchedStart = startParentMesh;
            int matchedEnd = endParentMesh;

            for (int i = 0; i < prefabSubNets.Length; i++)
            {
                Game.Prefabs.SubNet psn = prefabSubNets[i];
                if (psn.m_Prefab != subNetPrefab) continue;

                float3 wa = ownerTr.m_Position + math.rotate(ownerTr.m_Rotation, psn.m_Curve.a);
                float3 wd = ownerTr.m_Position + math.rotate(ownerTr.m_Rotation, psn.m_Curve.d);

                float2 dsa = new float2(wa.x - startPos.x, wa.z - startPos.z);
                float2 deb = new float2(wd.x - endPos.x, wd.z - endPos.z);
                float fwdA = math.lengthsq(dsa);
                float fwdD = math.lengthsq(deb);
                if (fwdA <= maxEndpointDistSq && fwdD <= maxEndpointDistSq)
                {
                    float score = fwdA + fwdD;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        matchedStart = psn.m_ParentMesh.x;
                        matchedEnd = psn.m_ParentMesh.y;
                    }
                }

                float2 rds = new float2(wd.x - startPos.x, wd.z - startPos.z);
                float2 rde = new float2(wa.x - endPos.x, wa.z - endPos.z);
                float revA = math.lengthsq(rds);
                float revD = math.lengthsq(rde);
                if (revA <= maxEndpointDistSq && revD <= maxEndpointDistSq)
                {
                    float score = revA + revD;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        matchedStart = psn.m_ParentMesh.y;
                        matchedEnd = psn.m_ParentMesh.x;
                    }
                }
            }

            if (bestScore < float.MaxValue)
            {
                if (startParentMesh < 0) startParentMesh = matchedStart;
                if (endParentMesh < 0) endParentMesh = matchedEnd;
            }
        }

        private static bool TryCaptureNetRecord(EntityManager em, Entity entity, out UndoNetRecord rec, Entity expectedOwner = default)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(entity) || !em.HasComponent<Edge>(entity) || !em.HasComponent<Curve>(entity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            Edge edge = em.GetComponentData<Edge>(entity);
            Curve curve = em.GetComponentData<Curve>(entity);
            if (edge.m_Start == Entity.Null || edge.m_End == Entity.Null ||
                !em.Exists(edge.m_Start) || !em.Exists(edge.m_End) ||
                !em.HasComponent<NetNode>(edge.m_Start) || !em.HasComponent<NetNode>(edge.m_End) ||
                !IsBezierFinite(curve.m_Bezier) || !math.isfinite(curve.m_Length) || curve.m_Length <= 0.01f)
            {
                return false;
            }

            NetNode startNode = em.GetComponentData<NetNode>(edge.m_Start);
            NetNode endNode = em.GetComponentData<NetNode>(edge.m_End);
            if (!IsFinite(startNode.m_Position) || !IsFinite(startNode.m_Rotation) ||
                !IsFinite(endNode.m_Position) || !IsFinite(endNode.m_Rotation))
            {
                return false;
            }

            float2 edgeElev = em.HasComponent<NetElevation>(entity)
                ? em.GetComponentData<NetElevation>(entity).m_Elevation
                : float2.zero;
            float2 startElev = em.HasComponent<NetElevation>(edge.m_Start)
                ? em.GetComponentData<NetElevation>(edge.m_Start).m_Elevation
                : float2.zero;
            float2 endElev = em.HasComponent<NetElevation>(edge.m_End)
                ? em.GetComponentData<NetElevation>(edge.m_End).m_Elevation
                : float2.zero;

            if (!IsFinite(edgeElev)) edgeElev = float2.zero;
            if (!IsFinite(startElev)) startElev = float2.zero;
            if (!IsFinite(endElev)) endElev = float2.zero;

            bool hasUpgraded = em.HasComponent<Upgraded>(entity);
            CompositionFlags upgFlags = hasUpgraded ? em.GetComponentData<Upgraded>(entity).m_Flags : default;
            if (em.HasComponent<Game.Net.Composition>(entity))
            {
                Entity compEdge = em.GetComponentData<Game.Net.Composition>(entity).m_Edge;
                if (compEdge != Entity.Null && em.Exists(compEdge) && em.HasComponent<NetCompositionData>(compEdge))
                {
                    CompositionFlags.General compGen = em.GetComponentData<NetCompositionData>(compEdge).m_Flags.m_General;
                    CompositionFlags.General extra = compGen & (CompositionFlags.General.Elevated | CompositionFlags.General.Invert);
                    if (extra != 0)
                    {
                        upgFlags.m_General |= extra;
                        hasUpgraded = true;
                    }
                }
            }

            bool startOwned = IsNodeOwnedBy(em, edge.m_Start, expectedOwner);
            bool endOwned = IsNodeOwnedBy(em, edge.m_End, expectedOwner);
            int startParentMesh = ReadParentMesh(em, edge.m_Start, -1);
            int endParentMesh = ReadParentMesh(em, edge.m_End, -1);
            if (expectedOwner != Entity.Null && (startParentMesh < 0 || endParentMesh < 0))
            {
                ResolveSubNetParentMeshes(em, expectedOwner, prefab, startNode.m_Position, endNode.m_Position, ref startParentMesh, ref endParentMesh);
            }

            bool hasCustomColor = em.HasComponent<NetCustomColorVariation>(entity);
            ColorSet customColor = hasCustomColor ? em.GetComponentData<NetCustomColorVariation>(entity).m_ColorSet : default;

            rec = new UndoNetRecord
            {
                Original = entity,
                Prefab = prefab,
                StartNode = edge.m_Start,
                EndNode = edge.m_End,
                StartPos = startNode.m_Position,
                StartRot = startNode.m_Rotation,
                StartElevation = startElev,
                EndPos = endNode.m_Position,
                EndRot = endNode.m_Rotation,
                EndElevation = endElev,
                Curve = curve.m_Bezier,
                Length = curve.m_Length,
                EdgeElevation = edgeElev,
                HasUpgraded = hasUpgraded,
                UpgradedFlags = upgFlags,
                HasCustomColor = hasCustomColor,
                CustomColor = customColor,
                Seed = ReadSeed(em, entity, prefab),
                IsNodeOnly = false,
                StartParentMesh = startParentMesh,
                EndParentMesh = endParentMesh,
                StartNodeOwnedByParent = startOwned,
                EndNodeOwnedByParent = endOwned,
            };
            rec.StartLinkIds = ReadLinkIdentities(em, edge.m_Start, entity);
            rec.EndLinkIds = ReadLinkIdentities(em, edge.m_End, entity);
            rec.StartLinks = rec.StartLinkIds?.Length ?? -1;
            rec.EndLinks = rec.EndLinkIds?.Length ?? -1;
            ReadLaneEvidence(em, entity, out rec.LaneCount, out rec.LaneOwned, out rec.LaneForeign);
            return true;
        }

        private static bool TryCaptureNodeOnlySubNet(EntityManager em, Entity nodeEntity, Entity expectedOwner, out UndoNetRecord rec)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(nodeEntity) || !em.HasComponent<NetNode>(nodeEntity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(nodeEntity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            NetNode node = em.GetComponentData<NetNode>(nodeEntity);
            if (!IsFinite(node.m_Position) || !IsFinite(node.m_Rotation))
            {
                return false;
            }

            float2 nodeElev = em.HasComponent<NetElevation>(nodeEntity)
                ? em.GetComponentData<NetElevation>(nodeEntity).m_Elevation
                : float2.zero;
            if (!IsFinite(nodeElev)) nodeElev = float2.zero;

            int parentMesh = ReadParentMesh(em, nodeEntity, -1);
            if (expectedOwner != Entity.Null && parentMesh < 0)
            {
                int endMesh = parentMesh;
                ResolveSubNetParentMeshes(em, expectedOwner, prefab, node.m_Position, node.m_Position, ref parentMesh, ref endMesh);
            }
            bool hasUpgraded = em.HasComponent<Upgraded>(nodeEntity);
            CompositionFlags upgFlags = hasUpgraded ? em.GetComponentData<Upgraded>(nodeEntity).m_Flags : default;

            rec = new UndoNetRecord
            {
                Original = nodeEntity,
                Prefab = prefab,
                StartNode = nodeEntity,
                EndNode = nodeEntity,
                StartPos = node.m_Position,
                StartRot = node.m_Rotation,
                StartElevation = nodeElev,
                EndPos = node.m_Position,
                EndRot = node.m_Rotation,
                EndElevation = nodeElev,
                Curve = new Bezier4x3(node.m_Position, node.m_Position, node.m_Position, node.m_Position),
                Length = 0f,
                EdgeElevation = nodeElev,
                HasUpgraded = hasUpgraded,
                UpgradedFlags = upgFlags,
                Seed = ReadSeed(em, nodeEntity, prefab),
                IsNodeOnly = true,
                StartParentMesh = parentMesh,
                EndParentMesh = parentMesh,
                StartNodeOwnedByParent = expectedOwner == Entity.Null || !em.HasComponent<Owner>(nodeEntity) || em.GetComponentData<Owner>(nodeEntity).m_Owner == expectedOwner,
                EndNodeOwnedByParent = expectedOwner == Entity.Null || !em.HasComponent<Owner>(nodeEntity) || em.GetComponentData<Owner>(nodeEntity).m_Owner == expectedOwner,
            };
            return true;
        }

        /// <summary>
        /// Counts the lanes the segment carries and how many of them name an owner. The lane entities
        /// themselves are not recorded: they die with the road and the game creates new ones when it
        /// comes back, so a reference would only be a number that can never be matched again.
        /// A segment with no lane buffer is recorded as zero lanes, which is an answer, not a failure.
        /// </summary>
        private static void ReadLaneEvidence(EntityManager em, Entity edge, out int laneCount, out int laneOwned, out int laneForeign)
        {
            // "Could not read" and "genuinely had no lanes" are different answers: the first must
            // refuse the rebuild, the second is a complete observation. Starting from the unknown
            // sentinel keeps that distinction; starting from zero would silently turn every read
            // failure into "this road carried no lanes".
            laneCount = LaneOwnershipPolicy.UnknownLaneCount;
            laneOwned = LaneOwnershipPolicy.UnknownLaneCount;
            laneForeign = LaneOwnershipPolicy.UnknownLaneCount;
            if (edge == Entity.Null || !em.Exists(edge) || !em.HasBuffer<NetSubLane>(edge))
            {
                return;
            }

            DynamicBuffer<NetSubLane> lanes = em.GetBuffer<NetSubLane>(edge, true);
            laneCount = lanes.Length;
            int owned = 0;
            int foreign = 0;
            for (int i = 0; i < lanes.Length; i++)
            {
                Entity lane = lanes[i].m_SubLane;
                if (lane == Entity.Null || !em.Exists(lane) || !em.HasComponent<Owner>(lane))
                {
                    continue;
                }

                Entity owner = em.GetComponentData<Owner>(lane).m_Owner;
                if (owner == edge)
                {
                    owned++;
                }
                else if (owner != Entity.Null && em.Exists(owner) && em.HasComponent<Edge>(owner))
                {
                    // Only another road counts as a competing claim; an owner of any other kind says
                    // nothing about which segment these lanes belong to.
                    foreign++;
                }
            }

            laneOwned = owned;
            laneForeign = foreign;
        }

        /// <summary>
        /// Records which edges met a junction, by index and version, leaving out the segment being
        /// captured. Returns null when the junction cannot be read at all: an unreadable junction is
        /// missing evidence, while an empty array would claim the junction held nothing, which is a
        /// far stronger statement. The two must not collapse into each other.
        /// Sorted so equal junctions always produce equal arrays, which keeps captured records
        /// comparable and the snapshot deterministic.
        /// </summary>
        private static Entity[] ReadLinkIdentities(EntityManager em, Entity node, Entity self)
        {
            if (node == Entity.Null || !em.Exists(node) || !em.HasBuffer<ConnectedEdge>(node))
            {
                return null;
            }

            DynamicBuffer<ConnectedEdge> links = em.GetBuffer<ConnectedEdge>(node, true);
            int count = 0;
            for (int i = 0; i < links.Length; i++)
            {
                if (IsLinkCandidate(em, links[i].m_Edge, self))
                {
                    count++;
                }
            }

            if (count == 0)
            {
                return System.Array.Empty<Entity>();
            }

            var ids = new Entity[count];
            int at = 0;
            for (int i = 0; i < links.Length; i++)
            {
                Entity edge = links[i].m_Edge;
                if (IsLinkCandidate(em, edge, self))
                {
                    ids[at++] = edge;
                }
            }

            System.Array.Sort(ids, CompareLinkIdentity);
            return ids;
        }

        private static bool IsLinkCandidate(EntityManager em, Entity edge, Entity self)
        {
            return edge != Entity.Null && edge != self && em.Exists(edge) &&
                   em.HasComponent<Edge>(edge) && !em.HasComponent<Deleted>(edge) && !em.HasComponent<Temp>(edge);
        }

        private static int CompareLinkIdentity(Entity a, Entity b)
        {
            if (a.Index != b.Index) return a.Index < b.Index ? -1 : 1;
            if (a.Version != b.Version) return a.Version < b.Version ? -1 : 1;
            return 0;
        }

        /// <summary>
        /// Writes what the restore actually managed and what it refused, so the save/reload check has
        /// the same numbers the player was shown.
        /// </summary>
        private static bool TryCaptureAreaRecord(EntityManager em, Entity entity, out UndoAreaRecord rec, Entity liveOwner = default)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(entity) || !em.HasBuffer<Game.Areas.Node>(entity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            DynamicBuffer<Game.Areas.Node> buf = em.GetBuffer<Game.Areas.Node>(entity, true);
            if (buf.Length < 3)
            {
                return false;
            }

            var nodes = new Game.Areas.Node[buf.Length];
            for (int i = 0; i < buf.Length; i++)
            {
                Game.Areas.Node n = buf[i];
                if (!IsFinite(n.m_Position) || !math.isfinite(n.m_Elevation))
                {
                    return false;
                }
                nodes[i] = n;
            }

            bool hasSurfaceLayer = em.HasComponent<SurfaceLayerData>(entity);
            SurfaceLayer surfaceLayer = hasSurfaceLayer ? em.GetComponentData<SurfaceLayerData>(entity).m_Layer : SurfaceLayer.None;

            rec = new UndoAreaRecord
            {
                Original = entity,
                Prefab = prefab,
                Nodes = nodes,
                HasSurfaceLayer = hasSurfaceLayer,
                SurfaceLayer = surfaceLayer,
                LiveOwner = liveOwner,
                Seed = ReadSeed(em, entity, prefab),
            };
            return true;
        }

        private static int GetPrefabSubNetCount(EntityManager em, Entity prefab)
        {
            return prefab != Entity.Null && em.Exists(prefab) && em.HasBuffer<Game.Prefabs.SubNet>(prefab)
                ? em.GetBuffer<Game.Prefabs.SubNet>(prefab, true).Length
                : 0;
        }

        private static bool TryCaptureBuildingRecord(
            EntityManager em,
            Entity entity,
            ref int recordedWeight,
            ref bool truncated,
            ref int notCaptured,
            out UndoBuildingRecord rec)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(entity) || !em.HasComponent<Game.Objects.Transform>(entity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            var tr = em.GetComponentData<Game.Objects.Transform>(entity);
            if (!IsFinite(tr.m_Position) || !IsFinite(tr.m_Rotation))
            {
                return false;
            }

            bool hasElev = em.HasComponent<ObjElevation>(entity);
            ObjElevation elev = hasElev ? em.GetComponentData<ObjElevation>(entity) : default;
            if (hasElev && !math.isfinite(elev.m_Elevation))
            {
                elev.m_Elevation = 0f;
            }

            Entity attachedParent = em.HasComponent<Attached>(entity)
                ? em.GetComponentData<Attached>(entity).m_Parent
                : Entity.Null;

            recordedWeight++;
            List<UndoAreaRecord> subAreas = CaptureSubAreas(em, entity, ref recordedWeight, ref truncated, ref notCaptured);
            int prefabSubNetCount = GetPrefabSubNetCount(em, prefab);
            List<UndoNetRecord> subNets = null;
            if (prefabSubNetCount > 0)
            {
                recordedWeight += prefabSubNetCount;
                if (recordedWeight > MaxEntitiesPerSnapshot) truncated = true;
            }
            else
            {
                subNets = CaptureSubNets(em, entity, ref recordedWeight, ref truncated, ref notCaptured);
            }
            List<UndoUpgradeRecord> upgrades = CaptureInstalledUpgrades(em, entity, tr, ref recordedWeight, ref truncated, ref notCaptured, out HashSet<Entity> upgradeSet);
            List<UndoSubObjectSubs> subObjectSubs = CaptureSubObjectSubs(em, entity, upgradeSet, ref recordedWeight, ref truncated, ref notCaptured);

            bool hasOwnerSubBuffer = em.HasBuffer<Game.Net.SubNet>(entity) ||
                                     em.HasBuffer<Game.Areas.SubArea>(entity) ||
                                     em.HasBuffer<Game.Objects.SubObject>(entity);

            bool hasColorVar = em.HasComponent<MeshColorVariation>(entity);
            byte colorVarNum = hasColorVar ? em.GetComponentData<MeshColorVariation>(entity).m_Number : (byte)0;

            Entity road = em.HasComponent<Building>(entity) ? em.GetComponentData<Building>(entity).m_RoadEdge : Entity.Null;
            rec = new UndoBuildingRecord
            {
                Original = entity,
                Prefab = prefab,
                Position = tr.m_Position,
                Rotation = tr.m_Rotation,
                HasElevation = hasElev,
                Elevation = hasElev ? elev.m_Elevation : 0f,
                ElevationFlags = hasElev ? elev.m_Flags : 0,
                AttachedParent = attachedParent,
                AttachedInfo = CaptureAttachedRef(em, attachedParent),
                HasOwnerSubBuffer = hasOwnerSubBuffer,
                OriginalRoadEdge = road,
                RoadPrefab = road != Entity.Null && em.Exists(road) && em.HasComponent<PrefabRef>(road)
                    ? em.GetComponentData<PrefabRef>(road).m_Prefab : Entity.Null,
                Seed = ReadSeed(em, entity, prefab),
                HasColorVariation = hasColorVar,
                ColorVariationNumber = colorVarNum,
                PrefabSubNetCount = prefabSubNetCount,
                Upgrades = upgrades,
                SubAreas = subAreas,
                SubNets = subNets,
                SubObjectSubs = subObjectSubs,
            };
            return true;
        }

        private static void EnqueueSubObjectChildren(
            EntityManager em,
            Entity owner,
            HashSet<Entity> upgradeSet,
            HashSet<Entity> visited,
            Queue<Entity> queue)
        {
            if (!em.HasBuffer<Game.Objects.SubObject>(owner)) return;
            DynamicBuffer<Game.Objects.SubObject> children = em.GetBuffer<Game.Objects.SubObject>(owner, true);
            for (int i = 0; i < children.Length; i++)
            {
                Entity child = children[i].m_SubObject;
                if (child == Entity.Null || !visited.Add(child)) continue;
                if (upgradeSet != null && upgradeSet.Contains(child)) continue;
                queue.Enqueue(child);
            }
        }

        private static List<UndoSubObjectSubs> CaptureSubObjectSubs(
            EntityManager em,
            Entity rootOwner,
            HashSet<Entity> upgradeSet,
            ref int recordedWeight,
            ref bool truncated,
            ref int notCaptured)
        {
            if (!em.HasBuffer<Game.Objects.SubObject>(rootOwner))
            {
                return null;
            }

            List<UndoSubObjectSubs> results = null;
            var visited = new HashSet<Entity> { rootOwner };
            var queue = new Queue<Entity>();

            EnqueueSubObjectChildren(em, rootOwner, upgradeSet, visited, queue);
            while (queue.Count > 0)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }
                Entity subObj = queue.Dequeue();
                if (!em.Exists(subObj) || em.HasComponent<Deleted>(subObj)) continue;

                EnqueueSubObjectChildren(em, subObj, upgradeSet, visited, queue);

                if (!em.HasComponent<PrefabRef>(subObj) || !em.HasComponent<Game.Objects.Transform>(subObj)) continue;
                bool hasSubBuffers = em.HasBuffer<Game.Net.SubNet>(subObj) || em.HasBuffer<Game.Areas.SubArea>(subObj);
                if (!hasSubBuffers) continue;

                Entity subPrefab = em.GetComponentData<PrefabRef>(subObj).m_Prefab;
                if (subPrefab == Entity.Null || !em.Exists(subPrefab)) continue;
                var subTr = em.GetComponentData<Game.Objects.Transform>(subObj);
                if (!IsFinite(subTr.m_Position) || !IsFinite(subTr.m_Rotation)) continue;

                int prefabSubNetCount = GetPrefabSubNetCount(em, subPrefab);
                List<UndoAreaRecord> subAreas = CaptureSubAreas(em, subObj, ref recordedWeight, ref truncated, ref notCaptured);
                List<UndoNetRecord> subNets = null;
                if (prefabSubNetCount > 0)
                {
                    recordedWeight += prefabSubNetCount;
                    if (recordedWeight > MaxEntitiesPerSnapshot) truncated = true;
                }
                else
                {
                    subNets = CaptureSubNets(em, subObj, ref recordedWeight, ref truncated, ref notCaptured);
                }
                if ((subAreas != null && subAreas.Count > 0) || prefabSubNetCount > 0 || (subNets != null && subNets.Count > 0))
                {
                    results ??= new List<UndoSubObjectSubs>();
                    results.Add(new UndoSubObjectSubs
                    {
                        OwnerDef = new OwnerDefinition { m_Prefab = subPrefab, m_Position = subTr.m_Position, m_Rotation = subTr.m_Rotation },
                        Seed = ReadSeed(em, subObj, subPrefab),
                        PrefabSubNetCount = prefabSubNetCount,
                        SubAreas = subAreas,
                        SubNets = subNets,
                    });
                }
            }

            return results;
        }

        private static List<UndoUpgradeRecord> CaptureInstalledUpgrades(
            EntityManager em,
            Entity owner,
            Game.Objects.Transform ownerTr,
            ref int recordedWeight, ref bool truncated, ref int notCaptured,
            out HashSet<Entity> upgradeSet)
        {
            upgradeSet = null;
            if (!em.HasBuffer<InstalledUpgrade>(owner))
            {
                return null;
            }

            DynamicBuffer<InstalledUpgrade> buf = em.GetBuffer<InstalledUpgrade>(owner, true);
            if (buf.Length == 0)
            {
                return null;
            }

            List<UndoUpgradeRecord> list = null;
            for (int i = 0; i < buf.Length; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }

                Entity upg = buf[i].m_Upgrade;
                if (upg == Entity.Null || !em.Exists(upg) || em.HasComponent<Deleted>(upg))
                {
                    continue;
                }

                if (!em.HasComponent<PrefabRef>(upg))
                {
                    notCaptured++;
                    continue;
                }

                Entity prefab = em.GetComponentData<PrefabRef>(upg).m_Prefab;
                if (prefab == Entity.Null || !em.Exists(prefab))
                {
                    notCaptured++;
                    continue;
                }

                bool hasTransform = em.HasComponent<Game.Objects.Transform>(upg);
                bool isPhysical;
                float3 pos;
                quaternion rot;
                int parentMesh;
                bool hasOwnerSubBuffer = false;

                if (hasTransform)
                {
                    var tr = em.GetComponentData<Game.Objects.Transform>(upg);
                    if (!IsFinite(tr.m_Position) || !IsFinite(tr.m_Rotation))
                    {
                        notCaptured++;
                        continue;
                    }
                    isPhysical = em.HasComponent<GameObject>(upg);
                    pos = tr.m_Position;
                    rot = tr.m_Rotation;
                    parentMesh = ReadParentMesh(em, upg, em.HasComponent<Building>(upg) ? -1 : 0);
                    hasOwnerSubBuffer = em.HasBuffer<Game.Net.SubNet>(upg) ||
                                        em.HasBuffer<Game.Areas.SubArea>(upg) ||
                                        em.HasBuffer<Game.Objects.SubObject>(upg);
                }
                else if (em.HasComponent<Game.Buildings.ServiceUpgrade>(upg))
                {
                    isPhysical = false;
                    pos = ownerTr.m_Position;
                    rot = ownerTr.m_Rotation;
                    parentMesh = 0;
                    hasOwnerSubBuffer = false;
                }
                else
                {
                    notCaptured++;
                    continue;
                }

                bool hasElev = em.HasComponent<ObjElevation>(upg);
                ObjElevation elev = hasElev ? em.GetComponentData<ObjElevation>(upg) : default;
                if (hasElev && !math.isfinite(elev.m_Elevation))
                {
                    elev.m_Elevation = 0f;
                }

                recordedWeight++;
                upgradeSet ??= new HashSet<Entity>();
                upgradeSet.Add(upg);
                int upgPrefabSubNetCount = hasTransform ? GetPrefabSubNetCount(em, prefab) : 0;
                List<UndoAreaRecord> upgSubAreas = hasTransform ? CaptureSubAreas(em, upg, ref recordedWeight, ref truncated, ref notCaptured) : null;
                List<UndoNetRecord> upgSubNets = null;
                if (hasTransform)
                {
                    if (upgPrefabSubNetCount > 0)
                    {
                        recordedWeight += upgPrefabSubNetCount;
                        if (recordedWeight > MaxEntitiesPerSnapshot) truncated = true;
                    }
                    else
                    {
                        upgSubNets = CaptureSubNets(em, upg, ref recordedWeight, ref truncated, ref notCaptured);
                    }
                }
                list ??= new List<UndoUpgradeRecord>(buf.Length);
                list.Add(new UndoUpgradeRecord
                {
                    Prefab = prefab,
                    Position = pos,
                    Rotation = rot,
                    HasElevation = hasElev,
                    Elevation = hasElev ? elev.m_Elevation : 0f,
                    ElevationFlags = hasElev ? elev.m_Flags : 0,
                    Seed = ReadSeed(em, upg, prefab),
                    IsPhysical = isPhysical,
                    HasOwnerSubBuffer = hasOwnerSubBuffer,
                    ParentMesh = parentMesh,
                    PrefabSubNetCount = upgPrefabSubNetCount,
                    SubAreas = upgSubAreas,
                    SubNets = upgSubNets,
                });
            }

            return list;
        }

        private static List<UndoAreaRecord> CaptureSubAreas(EntityManager em, Entity owner, ref int recordedWeight, ref bool truncated, ref int notCaptured)
        {
            if (!em.HasBuffer<Game.Areas.SubArea>(owner))
            {
                return null;
            }

            DynamicBuffer<Game.Areas.SubArea> buf = em.GetBuffer<Game.Areas.SubArea>(owner, true);
            if (buf.Length == 0)
            {
                return null;
            }

            List<UndoAreaRecord> list = null;
            for (int i = 0; i < buf.Length; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }

                Entity area = buf[i].m_Area;
                if (area == Entity.Null || !em.Exists(area) || em.HasComponent<Deleted>(area) ||
                    em.HasComponent<MapTile>(area) || em.HasComponent<District>(area) || em.HasComponent<OverlayDistrict>(area))
                {
                    continue;
                }

                if (TryCaptureAreaRecord(em, area, out UndoAreaRecord areaRec))
                {
                    recordedWeight++;
                    list ??= new List<UndoAreaRecord>(buf.Length);
                    list.Add(areaRec);
                }
                else
                {
                    notCaptured++;
                }
            }

            return list;
        }

        private static List<UndoNetRecord> CaptureSubNets(EntityManager em, Entity owner, ref int recordedWeight, ref bool truncated, ref int notCaptured)
        {
            if (!em.HasBuffer<Game.Net.SubNet>(owner))
            {
                return null;
            }

            DynamicBuffer<Game.Net.SubNet> buf = em.GetBuffer<Game.Net.SubNet>(owner, true);
            if (buf.Length == 0)
            {
                return null;
            }

            List<UndoNetRecord> list = null;
            HashSet<Entity> usedNodes = null;
            for (int i = 0; i < buf.Length; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }

                Entity subNet = buf[i].m_SubNet;
                if (subNet == Entity.Null || !em.Exists(subNet) || em.HasComponent<Deleted>(subNet) ||
                    !em.HasComponent<Edge>(subNet))
                {
                    continue;
                }

                Edge e = em.GetComponentData<Edge>(subNet);
                if (e.m_Start != Entity.Null) (usedNodes ??= new HashSet<Entity>()).Add(e.m_Start);
                if (e.m_End != Entity.Null) (usedNodes ??= new HashSet<Entity>()).Add(e.m_End);

                if (TryCaptureNetRecord(em, subNet, out UndoNetRecord netRec, owner))
                {
                    recordedWeight++;
                    list ??= new List<UndoNetRecord>(buf.Length);
                    list.Add(netRec);
                }
                else
                {
                    notCaptured++;
                }
            }

            for (int i = 0; i < buf.Length; i++)
            {
                if (recordedWeight >= MaxEntitiesPerSnapshot) { truncated = true; break; }

                Entity subNet = buf[i].m_SubNet;
                if (subNet == Entity.Null || !em.Exists(subNet) || em.HasComponent<Deleted>(subNet) ||
                    em.HasComponent<Edge>(subNet) || !em.HasComponent<NetNode>(subNet))
                {
                    continue;
                }

                if (usedNodes != null && usedNodes.Contains(subNet))
                {
                    continue;
                }

                if (TryCaptureNodeOnlySubNet(em, subNet, owner, out UndoNetRecord nodeRec))
                {
                    recordedWeight++;
                    list ??= new List<UndoNetRecord>(buf.Length);
                    list.Add(nodeRec);
                }
                else
                {
                    notCaptured++;
                }
            }

            return list;
        }

        private static AssetCategory ClassifyObjectCategory(EntityManager em, Entity entity)
        {
            bool isPlant = em.HasComponent<Game.Objects.Plant>(entity) || em.HasComponent<Tree>(entity);
            bool isPillar = em.HasComponent<Game.Objects.Pillar>(entity);
            bool hasSurface = em.HasComponent<Game.Objects.Surface>(entity);
            bool hasNetObj = em.HasComponent<Game.Objects.NetObject>(entity) ||
                             em.HasComponent<Game.Objects.UtilityObject>(entity) ||
                             em.HasComponent<Game.Objects.AssetStamp>(entity);
            if (isPlant && !isPillar)
            {
                return AssetCategory.Tree;
            }

            return (hasSurface || isPillar || hasNetObj)
                ? AssetCategory.Prop
                : AssetCategory.Decal;
        }

        private static bool TryCaptureObjectRecord(EntityManager em, Entity entity, AssetCategory category, out UndoObjectRecord rec)
        {
            rec = default;
            if (!em.HasComponent<PrefabRef>(entity) || !em.HasComponent<Game.Objects.Transform>(entity))
            {
                return false;
            }

            Entity prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !em.Exists(prefab))
            {
                return false;
            }

            var tr = em.GetComponentData<Game.Objects.Transform>(entity);
            if (!IsFinite(tr.m_Position) || !IsFinite(tr.m_Rotation))
            {
                return false;
            }

            bool hasElev = em.HasComponent<ObjElevation>(entity);
            ObjElevation elev = hasElev ? em.GetComponentData<ObjElevation>(entity) : default;
            if (hasElev && !math.isfinite(elev.m_Elevation))
            {
                elev.m_Elevation = 0f;
            }

            bool isTree = em.HasComponent<Tree>(entity);
            Tree tree = isTree ? em.GetComponentData<Tree>(entity) : default;
            bool hasColorVar = em.HasComponent<MeshColorVariation>(entity);
            byte colorVarNum = hasColorVar ? em.GetComponentData<MeshColorVariation>(entity).m_Number : (byte)0;
            Entity attachedParent = em.HasComponent<Attached>(entity)
                ? em.GetComponentData<Attached>(entity).m_Parent
                : Entity.Null;

            rec = new UndoObjectRecord
            {
                Original = entity,
                Prefab = prefab,
                Category = category,
                Position = tr.m_Position,
                Rotation = tr.m_Rotation,
                HasElevation = hasElev,
                Elevation = hasElev ? elev.m_Elevation : 0f,
                ElevationFlags = hasElev ? elev.m_Flags : 0,
                IsDecoration = em.HasComponent<Decoration>(entity),
                IsTree = isTree,
                TreeState = isTree ? tree.m_State : 0,
                TreeGrowth = isTree ? tree.m_Growth : (byte)0,
                HasColorVariation = hasColorVar,
                ColorVariationNumber = colorVarNum,
                AttachedParent = attachedParent,
                AttachedInfo = CaptureAttachedRef(em, attachedParent),
                Seed = ReadSeed(em, entity, prefab),
            };
            return true;
        }
    }

}
