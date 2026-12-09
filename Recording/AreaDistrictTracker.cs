using System;
using System.Collections.Generic;
using Game.Areas;
using Game.Common;
using Game.Policies;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static bool IsTrackedDistrictArea(EntityManager em, Entity entity) =>
            em.HasComponent<District>(entity) || em.HasComponent<OverlayDistrict>(entity);

        private static bool IsTrackedSurfaceOrLotArea(EntityManager em, Entity entity) =>
            !em.HasComponent<MapTile>(entity) &&
            !em.HasComponent<District>(entity) &&
            !em.HasComponent<OverlayDistrict>(entity) &&
            (em.HasComponent<Game.Areas.Surface>(entity) ||
             em.HasComponent<Game.Areas.Lot>(entity) ||
             em.HasComponent<Game.Areas.Extractor>(entity) ||
             em.HasComponent<Game.Areas.Space>(entity));

        private static bool IsTrackedManagedArea(EntityManager em, Entity entity) =>
            IsTrackedDistrictArea(em, entity) || IsTrackedSurfaceOrLotArea(em, entity);

        private static bool IsTrackedAreaForOptions(EntityManager em, Entity entity, in GlobalUndoTrackOptions opts, out bool isSurfaceOrLot)
        {
            if (IsTrackedDistrictArea(em, entity))
            {
                isSurfaceOrLot = false;
                return opts.TrackAreaDistrict;
            }
            if (IsTrackedSurfaceOrLotArea(em, entity))
            {
                isSurfaceOrLot = true;
                return opts.TrackSurfacesAndLots;
            }
            isSurfaceOrLot = false;
            return false;
        }

        private static Game.Areas.Node[] CopyAreaNodes(EntityManager em, Entity area)
        {
            if (!em.HasBuffer<Game.Areas.Node>(area))
            {
                return null;
            }
            DynamicBuffer<Game.Areas.Node> buf = em.GetBuffer<Game.Areas.Node>(area, isReadOnly: true);
            if (buf.Length == 0)
            {
                return Array.Empty<Game.Areas.Node>();
            }
            var copy = new Game.Areas.Node[buf.Length];
            for (int i = 0; i < buf.Length; i++)
            {
                copy[i] = buf[i];
            }
            return copy;
        }

        private static bool TryCopyLocalNodeCache(EntityManager em, Entity area, out LocalNodeCache[] cache)
        {
            if (!em.HasBuffer<LocalNodeCache>(area))
            {
                cache = null;
                return false;
            }
            DynamicBuffer<LocalNodeCache> buf = em.GetBuffer<LocalNodeCache>(area, isReadOnly: true);
            cache = new LocalNodeCache[buf.Length];
            for (int i = 0; i < buf.Length; i++)
            {
                cache[i] = buf[i];
            }
            return true;
        }

        private static Policy[] CopyAreaPolicies(EntityManager em, Entity area)
        {
            if (!em.HasBuffer<Policy>(area))
            {
                return null;
            }
            DynamicBuffer<Policy> buf = em.GetBuffer<Policy>(area, isReadOnly: true);
            if (buf.Length == 0)
            {
                return null;
            }
            var copy = new Policy[buf.Length];
            for (int i = 0; i < buf.Length; i++)
            {
                copy[i] = buf[i];
            }
            return copy;
        }

        private static bool AreaNodesEqual(
            Game.Areas.Node[] a,
            Game.Areas.Node[] b,
            float posEpsSq,
            float elevEps)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }
            for (int i = 0; i < a.Length; i++)
            {
                if (math.distancesq(a[i].m_Position, b[i].m_Position) > posEpsSq ||
                    math.abs(a[i].m_Elevation - b[i].m_Elevation) > elevEps)
                {
                    return false;
                }
            }
            return true;
        }

        private static int FindExistingAreaModifyIndex(GlobalUndoTransaction tx, Entity orig)
        {
            for (int i = 0; i < tx.AreaDistrictChanges.Count; i++)
            {
                if (tx.AreaDistrictChanges[i].Mode == AreaDistrictChangeMode.Modify &&
                    tx.AreaDistrictChanges[i].Entity == orig)
                {
                    return i;
                }
            }
            return -1;
        }

        private static void CaptureAreaDistrictPreApply(
            EntityManager em,
            EntityQuery tempQuery,
            GlobalUndoTransaction tx,
            in GlobalUndoTrackOptions opts)
        {
            tx.PendingAreaModifyCandidates ??= new Dictionary<Entity, AreaDistrictChangeRecord>();
            tx.PendingAreaModifyCandidates.Clear();
            tx.PendingAreaDeleteCandidates ??= new Dictionary<Entity, AreaDistrictChangeRecord>();
            tx.PendingAreaDeleteCandidates.Clear();
            tx.RecordedAreaDistrictEntities ??= new HashSet<Entity>();

            using (NativeArray<Entity> temps = tempQuery.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < temps.Length; i++)
                {
                    Entity tempEnt = temps[i];
                    if (!em.Exists(tempEnt) || !em.HasComponent<Temp>(tempEnt))
                    {
                        continue;
                    }

                    Temp temp = em.GetComponentData<Temp>(tempEnt);
                    if ((temp.m_Flags & TempFlags.Cancel) != 0)
                    {
                        continue;
                    }

                    Entity orig = temp.m_Original;
                    if (orig == Entity.Null || !IsAlivePermanent(em, orig) ||
                        !IsTrackedAreaForOptions(em, orig, in opts, out bool isSurfaceOrLot) ||
                        !em.HasBuffer<Game.Areas.Node>(orig) ||
                        !em.HasComponent<PrefabRef>(orig))
                    {
                        continue;
                    }

                    bool isDelete = (temp.m_Flags & TempFlags.Delete) != 0;
                    bool hasOwner = em.HasComponent<Owner>(orig);
                    Entity ownerEntity = hasOwner ? em.GetComponentData<Owner>(orig).m_Owner : Entity.Null;

                    // Owned Surface/Lot/Extractor/Space sub-areas belong to a parent building:
                    // only track in-place vertex Modify, never Delete (parent demolition owns that).
                    if (isDelete && isSurfaceOrLot && hasOwner)
                    {
                        continue;
                    }

                    Entity prefab = em.GetComponentData<PrefabRef>(orig).m_Prefab;
                    int seed = em.HasComponent<PseudoRandomSeed>(orig) ? em.GetComponentData<PseudoRandomSeed>(orig).m_Seed : 0;
                    bool isOverlay = em.HasComponent<OverlayDistrict>(orig);
                    bool hasSurfaceLayer = em.HasComponent<SurfaceLayerData>(orig);
                    SurfaceLayer surfaceLayer = hasSurfaceLayer ? em.GetComponentData<SurfaceLayerData>(orig).m_Layer : default;

                    if (isDelete)
                    {
                        if (tx.PendingAreaDeleteCandidates.ContainsKey(orig) ||
                            tx.RecordedAreaDistrictEntities.Contains(orig))
                        {
                            continue;
                        }

                        Game.Areas.Node[] nodes = CopyAreaNodes(em, orig);
                        if (nodes == null || nodes.Length < 3)
                        {
                            continue;
                        }

                        bool hasLocalCache = TryCopyLocalNodeCache(em, orig, out LocalNodeCache[] localCache);
                        tx.PendingAreaDeleteCandidates[orig] = new AreaDistrictChangeRecord
                        {
                            Mode = AreaDistrictChangeMode.Delete,
                            Entity = orig,
                            Prefab = prefab,
                            Seed = seed,
                            IsOverlayDistrict = isOverlay,
                            IsSurfaceOrLot = isSurfaceOrLot,
                            HasSurfaceLayer = hasSurfaceLayer,
                            SurfaceLayer = surfaceLayer,
                            HasOwner = hasOwner,
                            OwnerEntity = ownerEntity,
                            TargetNodes = nodes,
                            HasTargetLocalCache = hasLocalCache,
                            TargetLocalCache = localCache,
                            Policies = isSurfaceOrLot ? null : CopyAreaPolicies(em, orig),
                        };
                    }
                    else
                    {
                        if (tx.PendingAreaModifyCandidates.ContainsKey(orig))
                        {
                            continue;
                        }

                        int existingIdx = FindExistingAreaModifyIndex(tx, orig);
                        if (existingIdx >= 0)
                        {
                            tx.PendingAreaModifyCandidates[orig] = tx.AreaDistrictChanges[existingIdx];
                            continue;
                        }

                        if (tx.RecordedAreaDistrictEntities.Contains(orig))
                        {
                            continue;
                        }

                        Game.Areas.Node[] nodes = CopyAreaNodes(em, orig);
                        if (nodes == null || nodes.Length < 3)
                        {
                            continue;
                        }

                        bool hasLocalCache = TryCopyLocalNodeCache(em, orig, out LocalNodeCache[] localCache);
                        tx.PendingAreaModifyCandidates[orig] = new AreaDistrictChangeRecord
                        {
                            Mode = AreaDistrictChangeMode.Modify,
                            Entity = orig,
                            Prefab = prefab,
                            Seed = seed,
                            IsOverlayDistrict = isOverlay,
                            IsSurfaceOrLot = isSurfaceOrLot,
                            HasSurfaceLayer = hasSurfaceLayer,
                            SurfaceLayer = surfaceLayer,
                            HasOwner = hasOwner,
                            OwnerEntity = ownerEntity,
                            TargetNodes = nodes,
                            HasTargetLocalCache = hasLocalCache,
                            TargetLocalCache = localCache,
                        };
                    }
                }
            }
        }

        private static void ConfirmAreaDistrictPostApply(
            EntityManager em,
            List<Entity> createdList,
            GlobalUndoTransaction tx,
            in GlobalUndoTrackOptions opts)
        {
            if (!opts.TrackAreaDistrict && !opts.TrackSurfacesAndLots)
            {
                tx.PendingAreaModifyCandidates?.Clear();
                tx.PendingAreaDeleteCandidates?.Clear();
                return;
            }

            tx.RecordedAreaDistrictEntities ??= new HashSet<Entity>();

            if (tx.PendingAreaDeleteCandidates != null && tx.PendingAreaDeleteCandidates.Count > 0)
            {
                foreach (var kv in tx.PendingAreaDeleteCandidates)
                {
                    Entity orig = kv.Key;
                    AreaDistrictChangeRecord rec = kv.Value;
                    if (rec.IsSurfaceOrLot ? !opts.TrackSurfacesAndLots : !opts.TrackAreaDistrict)
                    {
                        continue;
                    }
                    if (IsDeletedOrMissing(em, orig) && tx.RecordedAreaDistrictEntities.Add(orig))
                    {
                        rec.Mode = AreaDistrictChangeMode.Delete;
                        tx.AreaDistrictChanges.Add(rec);
                    }
                }
                tx.PendingAreaDeleteCandidates.Clear();
            }

            if (tx.PendingAreaModifyCandidates != null && tx.PendingAreaModifyCandidates.Count > 0)
            {
                foreach (var kv in tx.PendingAreaModifyCandidates)
                {
                    Entity orig = kv.Key;
                    AreaDistrictChangeRecord rec = kv.Value;
                    if (!IsAlivePermanent(em, orig) ||
                        !IsTrackedAreaForOptions(em, orig, in opts, out _) ||
                        !em.HasBuffer<Game.Areas.Node>(orig))
                    {
                        continue;
                    }

                    Game.Areas.Node[] afterNodes = CopyAreaNodes(em, orig);
                    if (afterNodes == null || afterNodes.Length < 3)
                    {
                        continue;
                    }

                    int existingIdx = FindExistingAreaModifyIndex(tx, orig);
                    if (AreaNodesEqual(rec.TargetNodes, afterNodes, posEpsSq: 1e-4f, elevEps: 1e-3f))
                    {
                        if (existingIdx >= 0)
                        {
                            tx.AreaDistrictChanges.RemoveAt(existingIdx);
                            tx.RecordedAreaDistrictEntities.Remove(orig);
                        }
                        continue;
                    }

                    bool hasAfterCache = TryCopyLocalNodeCache(em, orig, out LocalNodeCache[] afterCache);
                    rec.Mode = AreaDistrictChangeMode.Modify;
                    rec.ExpectedNodes = afterNodes;
                    rec.HasExpectedLocalCache = hasAfterCache;
                    rec.ExpectedLocalCache = afterCache;

                    if (existingIdx >= 0)
                    {
                        tx.AreaDistrictChanges[existingIdx] = rec;
                    }
                    else if (tx.RecordedAreaDistrictEntities.Add(orig))
                    {
                        tx.AreaDistrictChanges.Add(rec);
                    }
                }
                tx.PendingAreaModifyCandidates.Clear();
            }

            if (createdList != null && createdList.Count > 0 && GlobalUndoPolicy.IsAreaToolId(tx.SourceToolId))
            {
                for (int i = 0; i < createdList.Count; i++)
                {
                    Entity e = createdList[i];
                    if (!IsAlivePermanent(em, e) ||
                        !IsTrackedAreaForOptions(em, e, in opts, out bool isSurfaceOrLot) ||
                        !em.HasBuffer<Game.Areas.Node>(e) || !em.HasComponent<PrefabRef>(e))
                    {
                        continue;
                    }

                    // Never record owned sub-area creation here; parent building creation owns its SubAreas.
                    if (isSurfaceOrLot && em.HasComponent<Owner>(e))
                    {
                        continue;
                    }

                    if (!tx.RecordedAreaDistrictEntities.Add(e))
                    {
                        continue;
                    }

                    Entity prefab = em.GetComponentData<PrefabRef>(e).m_Prefab;
                    int seed = em.HasComponent<PseudoRandomSeed>(e) ? em.GetComponentData<PseudoRandomSeed>(e).m_Seed : 0;
                    bool hasSurfaceLayer = em.HasComponent<SurfaceLayerData>(e);
                    SurfaceLayer surfaceLayer = hasSurfaceLayer ? em.GetComponentData<SurfaceLayerData>(e).m_Layer : default;
                    tx.AreaDistrictChanges.Add(new AreaDistrictChangeRecord
                    {
                        Mode = AreaDistrictChangeMode.Create,
                        Entity = e,
                        Prefab = prefab,
                        Seed = seed,
                        IsOverlayDistrict = em.HasComponent<OverlayDistrict>(e),
                        IsSurfaceOrLot = isSurfaceOrLot,
                        HasSurfaceLayer = hasSurfaceLayer,
                        SurfaceLayer = surfaceLayer,
                        ExpectedNodes = CopyAreaNodes(em, e),
                    });
                }
            }
        }
    }
}
