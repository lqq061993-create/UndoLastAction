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
using ObjElevation = Game.Objects.Elevation;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static void CaptureTempOriginalsPreApply(
            EntityManager em,
            EntityQuery tempQuery,
            SnapshotReplay deletionUndo,
            GlobalUndoTransaction tx)
        {
            CaptureTempOriginalsPreApply(em, tempQuery, deletionUndo, tx, GlobalUndoTrackOptions.AllEnabled);
        }

        private static void CaptureTempOriginalsPreApply(
            EntityManager em,
            EntityQuery tempQuery,
            SnapshotReplay deletionUndo,
            GlobalUndoTransaction tx,
            in GlobalUndoTrackOptions opts)
        {
            var deleteRoots = new List<Entity>();
            var deferredDeleteNetRoots = new List<Entity>();
            var deferredDeleteNetSeen = new HashSet<Entity>();
            var modifiedRoots = new List<Entity>();
            var modifiedSeen = new HashSet<Entity>();
            var relocateRoots = new HashSet<Entity>();
            bool trackLegacyEntities = opts.TrackBuild || opts.TrackBulldoze || opts.TrackUpgrade;

            tx.PendingTempLineage ??= new Dictionary<Entity, TempNetLineage>();
            tx.PendingTempLineage.Clear();
            tx.PendingNewTempNodes ??= new HashSet<Entity>();
            tx.PendingNewTempNodes.Clear();
            tx.PendingOriginalNetMeta ??= new Dictionary<Entity, InPlaceNetRecord>();
            tx.PendingDeletedNetFallbacks ??= new Dictionary<Entity, SnapshotReplay.DetachedSnapshot>();
            tx.PendingRelocateCandidates ??= new Dictionary<Entity, InPlaceObjectRelocateRecord>();
            tx.PendingRelocateCandidates.Clear();

            using (NativeArray<Entity> temps = tempQuery.ToEntityArray(Allocator.Temp))
            {
                // Pass 1: Record net Temp lineage and identify all relocated root objects/buildings first
                // so Pass 2 can exclude their owned SubNets/SubAreas/SubObjects (which ObjectToolBaseSystem
                // marks TempFlags.Delete | Hidden during relocate) from DeletedSnapshot.
                for (int i = 0; i < temps.Length; i++)
                {
                    Entity tempEnt = temps[i];
                    if (!em.Exists(tempEnt) || !em.HasComponent<Temp>(tempEnt))
                    {
                        continue;
                    }

                    if (em.HasComponent<Block>(tempEnt) || em.HasComponent<Game.Tools.Brush>(tempEnt))
                    {
                        continue;
                    }

                    Temp temp = em.GetComponentData<Temp>(tempEnt);
                    if ((temp.m_Flags & TempFlags.Cancel) != 0)
                    {
                        continue;
                    }

                    // Record net Temp lineage (including brand-new Temp nodes with m_Original == Entity.Null)
                    bool tempIsEdge = em.HasComponent<Edge>(tempEnt);
                    bool tempIsNode = em.HasComponent<NetNode>(tempEnt) && !tempIsEdge;
                    if (tempIsEdge || tempIsNode)
                    {
                        tx.PendingTempLineage[tempEnt] = new TempNetLineage
                        {
                            TempEntity = tempEnt,
                            Original = temp.m_Original,
                            Flags = temp.m_Flags,
                            IsNode = tempIsNode,
                            IsEdge = tempIsEdge,
                        };
                        if (tempIsNode && temp.m_Original == Entity.Null)
                        {
                            tx.PendingNewTempNodes.Add(tempEnt);
                        }
                    }

                    if (!opts.TrackRelocate)
                    {
                        continue;
                    }

                    Entity orig = temp.m_Original;
                    if (orig == Entity.Null || !em.Exists(orig) || em.HasComponent<Deleted>(orig))
                    {
                        continue;
                    }

                    if (em.HasComponent<Vehicle>(orig) || em.HasComponent<Creature>(orig) ||
                        em.HasComponent<MapTile>(orig) || em.HasComponent<District>(orig) ||
                        em.HasComponent<OverlayDistrict>(orig) ||
                        em.HasComponent<Game.Routes.Route>(orig) ||
                        em.HasComponent<Game.Routes.Waypoint>(orig) ||
                        em.HasComponent<Game.Routes.Segment>(orig) ||
                        em.HasComponent<Lane>(orig))
                    {
                        continue;
                    }

                    bool isOrigEdge = em.HasComponent<Edge>(orig);
                    bool isOrigNode = em.HasComponent<NetNode>(orig) && !isOrigEdge;
                    bool isNetOrig = isOrigEdge || isOrigNode;
                    bool isDelete = (temp.m_Flags & TempFlags.Delete) != 0;
                    bool isModifyOrUpgrade = (temp.m_Flags & (TempFlags.Replace | TempFlags.Modify | TempFlags.Upgrade | TempFlags.Combine)) != 0;
                    bool isParentOnly = !isNetOrig && (temp.m_Flags & TempFlags.Parent) != 0 && !isDelete && !isModifyOrUpgrade;
                    if (isNetOrig || isDelete || (temp.m_Flags & TempFlags.Replace) != 0 || isParentOnly)
                    {
                        continue;
                    }

                    if (em.HasComponent<Game.Objects.Transform>(orig) && em.HasComponent<PrefabRef>(orig))
                    {
                        bool isRelocateTarget =
                            em.HasComponent<Building>(orig) ||
                            em.HasComponent<Game.Buildings.ServiceUpgrade>(orig) ||
                            (!em.HasComponent<Owner>(orig) && em.HasComponent<GameObject>(orig));
                        if (isRelocateTarget)
                        {
                            TryCaptureRelocateCandidate(em, orig, tx);
                            relocateRoots.Add(orig);
                        }
                    }
                }

                // Pass 2: Capture deletes / net modifications, skipping children owned by a relocateRoot.
                if (trackLegacyEntities)
                {
                    for (int i = 0; i < temps.Length; i++)
                    {
                        Entity tempEnt = temps[i];
                        if (!em.Exists(tempEnt) || !em.HasComponent<Temp>(tempEnt))
                        {
                            continue;
                        }

                        if (em.HasComponent<Block>(tempEnt) || em.HasComponent<Game.Tools.Brush>(tempEnt))
                        {
                            continue;
                        }

                        Temp temp = em.GetComponentData<Temp>(tempEnt);
                        if ((temp.m_Flags & TempFlags.Cancel) != 0)
                        {
                            continue;
                        }

                        Entity orig = temp.m_Original;
                        if (orig == Entity.Null || !em.Exists(orig) || em.HasComponent<Deleted>(orig))
                        {
                            continue;
                        }

                        if (em.HasComponent<Vehicle>(orig) || em.HasComponent<Creature>(orig) ||
                            em.HasComponent<MapTile>(orig) || em.HasComponent<District>(orig) ||
                            em.HasComponent<OverlayDistrict>(orig) ||
                            em.HasComponent<Game.Routes.Route>(orig) ||
                            em.HasComponent<Game.Routes.Waypoint>(orig) ||
                            em.HasComponent<Game.Routes.Segment>(orig) ||
                            em.HasComponent<Lane>(orig))
                        {
                            continue;
                        }

                        if (opts.TrackSurfacesAndLots &&
                            (GlobalUndoPolicy.IsAreaToolId(tx.SourceToolId) || GlobalUndoPolicy.IsBulldozeToolId(tx.SourceToolId)) &&
                            IsTrackedSurfaceOrLotArea(em, orig) && !em.HasComponent<Owner>(orig))
                        {
                            continue;
                        }

                        bool isOrigEdge = em.HasComponent<Edge>(orig);
                        bool isOrigNode = em.HasComponent<NetNode>(orig) && !isOrigEdge;
                        bool isNetOrig = isOrigEdge || isOrigNode;
                        bool isDelete = (temp.m_Flags & TempFlags.Delete) != 0;
                        bool isModifyOrUpgrade = (temp.m_Flags & (TempFlags.Replace | TempFlags.Modify | TempFlags.Upgrade | TempFlags.Combine)) != 0;
                        bool isParentOnly = !isNetOrig && (temp.m_Flags & TempFlags.Parent) != 0 && !isDelete && !isModifyOrUpgrade;
                        if (isParentOnly)
                        {
                            continue;
                        }

                        if (relocateRoots.Count > 0 && IsOwnedByAny(em, orig, relocateRoots))
                        {
                            continue;
                        }

                        if (isNetOrig)
                        {
                            TryCaptureOriginalNetMeta(em, orig, tx);
                            if (isOrigEdge)
                            {
                                Edge edgeData = em.GetComponentData<Edge>(orig);
                                TryCaptureOriginalNetMeta(em, edgeData.m_Start, tx);
                                TryCaptureOriginalNetMeta(em, edgeData.m_End, tx);
                            }
                        }

                        if (isDelete)
                        {
                            if (isNetOrig && !em.HasComponent<Owner>(orig))
                            {
                                if (!tx.CapturedDeletedOriginals.Contains(orig) && deferredDeleteNetSeen.Add(orig))
                                {
                                    deferredDeleteNetRoots.Add(orig);
                                }
                            }
                            else if (!tx.CapturedDeletedOriginals.Contains(orig))
                            {
                                deleteRoots.Add(orig);
                            }
                        }
                        else if ((isNetOrig || isModifyOrUpgrade) &&
                                 (isNetOrig || (temp.m_Flags & TempFlags.Replace) != 0) &&
                                 modifiedSeen.Add(orig))
                        {
                            modifiedRoots.Add(orig);
                        }
                    }
                }
            }

            if (deleteRoots.Count > 0)
            {
                for (int i = 0; i < deleteRoots.Count; i++)
                {
                    Entity delRoot = deleteRoots[i];
                    if (em.HasComponent<Edge>(delRoot))
                    {
                        Edge edgeData = em.GetComponentData<Edge>(delRoot);
                        TryCaptureInPlaceNetSnapshot(em, edgeData.m_Start, tx);
                        TryCaptureInPlaceNetSnapshot(em, edgeData.m_End, tx);
                    }
                }

                DeletionPlan delPlan = Cascade.Plan(em, deleteRoots);
                tx.DeletedSnapshot = deletionUndo.MergeIntoDetachedSnapshot(
                    em, tx.DeletedSnapshot, delPlan, tx.CapturedDeletedOriginals);
            }

            if (deferredDeleteNetRoots.Count > 0)
            {
                var singleRoot = new Entity[1];
                for (int i = 0; i < deferredDeleteNetRoots.Count; i++)
                {
                    Entity orig = deferredDeleteNetRoots[i];
                    if (tx.CapturedDeletedOriginals.Contains(orig))
                    {
                        continue;
                    }

                    if (em.HasComponent<Edge>(orig))
                    {
                        Edge edgeData = em.GetComponentData<Edge>(orig);
                        TryCaptureInPlaceNetSnapshot(em, edgeData.m_Start, tx);
                        TryCaptureInPlaceNetSnapshot(em, edgeData.m_End, tx);
                    }

                    if (!tx.PendingDeletedNetFallbacks.ContainsKey(orig))
                    {
                        singleRoot[0] = orig;
                        DeletionPlan singlePlan = Cascade.Plan(em, singleRoot);
                        SnapshotReplay.DetachedSnapshot fallback = deletionUndo.CaptureDetachedSnapshot(em, singlePlan);
                        if (fallback != null && fallback.TotalCount > 0)
                        {
                            tx.PendingDeletedNetFallbacks[orig] = fallback;
                        }
                    }
                }
            }

            if (modifiedRoots.Count > 0)
            {
                tx.PendingModifiedInPlace ??= new Dictionary<Entity, InPlaceNetRecord>();
                tx.PendingModifiedDeleteFallbacks ??= new Dictionary<Entity, SnapshotReplay.DetachedSnapshot>();

                var singleRoot = new Entity[1];
                for (int i = 0; i < modifiedRoots.Count; i++)
                {
                    Entity orig = modifiedRoots[i];
                    if (tx.CapturedDeletedOriginals.Contains(orig))
                    {
                        continue;
                    }

                    // Snapshot in-place net fields before ApplyNetSystem mutates them (First-Write-Wins)
                    TryCaptureInPlaceNetSnapshot(em, orig, tx);
                    if (em.HasComponent<Edge>(orig))
                    {
                        Edge edgeData = em.GetComponentData<Edge>(orig);
                        TryCaptureInPlaceNetSnapshot(em, edgeData.m_Start, tx);
                        TryCaptureInPlaceNetSnapshot(em, edgeData.m_End, tx);
                    }

                    // Also capture fallback delete snapshot in case Apply* actually deletes orig (e.g. edge split)
                    if (!tx.PendingModifiedDeleteFallbacks.ContainsKey(orig))
                    {
                        singleRoot[0] = orig;
                        DeletionPlan singlePlan = Cascade.Plan(em, singleRoot);
                        SnapshotReplay.DetachedSnapshot fallback = deletionUndo.CaptureDetachedSnapshot(em, singlePlan);
                        if (fallback != null && fallback.TotalCount > 0)
                        {
                            tx.PendingModifiedDeleteFallbacks[orig] = fallback;
                        }
                    }
                }
            }
        }

        private static bool TryBuildNetRecord(EntityManager em, Entity orig, out InPlaceNetRecord rec)
        {
            rec = default;
            if (orig == Entity.Null || !em.Exists(orig) || em.HasComponent<Deleted>(orig) ||
                (!em.HasComponent<Edge>(orig) && !em.HasComponent<NetNode>(orig)) ||
                !em.HasComponent<PrefabRef>(orig))
            {
                return false;
            }

            bool hasEdge = em.HasComponent<Edge>(orig);
            Edge edgeData = hasEdge ? em.GetComponentData<Edge>(orig) : default;
            bool hasOwner = em.HasComponent<Owner>(orig);
            Entity ownerEnt = hasOwner ? em.GetComponentData<Owner>(orig).m_Owner : Entity.Null;
            bool hasSubRep = em.HasBuffer<SubReplacement>(orig);
            SubReplacement[] subReps = null;
            if (hasSubRep)
            {
                DynamicBuffer<SubReplacement> srBuf = em.GetBuffer<SubReplacement>(orig, isReadOnly: true);
                if (srBuf.Length > 0)
                {
                    subReps = new SubReplacement[srBuf.Length];
                    for (int s = 0; s < srBuf.Length; s++)
                    {
                        subReps[s] = srBuf[s];
                    }
                }
                else
                {
                    subReps = Array.Empty<SubReplacement>();
                }
            }

            rec = new InPlaceNetRecord
            {
                Entity = orig,
                Prefab = em.GetComponentData<PrefabRef>(orig).m_Prefab,
                HasOwner = hasOwner,
                OwnerEntity = ownerEnt,
                HasUpgraded = em.HasComponent<Upgraded>(orig),
                UpgradedFlags = em.HasComponent<Upgraded>(orig) ? em.GetComponentData<Upgraded>(orig).m_Flags : default,
                HasRoundabout = em.HasComponent<Roundabout>(orig),
                RoundaboutRadius = em.HasComponent<Roundabout>(orig) ? em.GetComponentData<Roundabout>(orig).m_Radius : 0f,
                HasCustomColor = em.HasComponent<NetCustomColorVariation>(orig),
                CustomColor = em.HasComponent<NetCustomColorVariation>(orig) ? em.GetComponentData<NetCustomColorVariation>(orig).m_ColorSet : default,
                HasElevation = em.HasComponent<NetElevation>(orig),
                Elevation = em.HasComponent<NetElevation>(orig) ? em.GetComponentData<NetElevation>(orig).m_Elevation : default,
                HasCurve = em.HasComponent<Curve>(orig),
                Curve = em.HasComponent<Curve>(orig) ? em.GetComponentData<Curve>(orig).m_Bezier : default,
                CurveLength = em.HasComponent<Curve>(orig) ? em.GetComponentData<Curve>(orig).m_Length : 0f,
                HasEdge = hasEdge,
                EdgeStart = edgeData.m_Start,
                EdgeEnd = edgeData.m_End,
                HasSubReplacements = hasSubRep,
                SubReplacements = subReps,
                IsNode = em.HasComponent<NetNode>(orig) && !hasEdge,
                NodePosition = em.HasComponent<NetNode>(orig) ? em.GetComponentData<NetNode>(orig).m_Position : default,
                NodeRotation = em.HasComponent<NetNode>(orig) ? em.GetComponentData<NetNode>(orig).m_Rotation : quaternion.identity,
            };
            return true;
        }

        private static void TryCaptureOriginalNetMeta(EntityManager em, Entity orig, GlobalUndoTransaction tx)
        {
            if (orig == Entity.Null)
            {
                return;
            }
            tx.PendingOriginalNetMeta ??= new Dictionary<Entity, InPlaceNetRecord>();
            if (tx.PendingOriginalNetMeta.ContainsKey(orig))
            {
                return;
            }
            if (TryBuildNetRecord(em, orig, out InPlaceNetRecord rec))
            {
                tx.PendingOriginalNetMeta[orig] = rec;
            }
        }

        private static void TryCaptureInPlaceNetSnapshot(EntityManager em, Entity orig, GlobalUndoTransaction tx)
        {
            if (orig == Entity.Null || tx.CapturedDeletedOriginals.Contains(orig))
            {
                return;
            }

            tx.PendingModifiedInPlace ??= new Dictionary<Entity, InPlaceNetRecord>();
            if (tx.PendingModifiedInPlace.ContainsKey(orig))
            {
                return;
            }

            if (tx.InPlaceNetPatches.TryGetValue(orig, out InPlaceNetRecord existingPatch))
            {
                // Preserve existing pre-stroke patch and enqueue a marker so ResolvePendingModifiedOriginals
                // refreshes InPlaceNetExpected[orig] after Apply finishes on subsequent frames of a drag.
                tx.PendingModifiedInPlace[orig] = existingPatch;
                return;
            }

            if (tx.PendingOriginalNetMeta != null && tx.PendingOriginalNetMeta.TryGetValue(orig, out InPlaceNetRecord cached))
            {
                tx.PendingModifiedInPlace[orig] = cached;
                return;
            }

            if (TryBuildNetRecord(em, orig, out InPlaceNetRecord rec))
            {
                tx.PendingModifiedInPlace[orig] = rec;
            }
        }

        private static void TryCaptureRelocateCandidate(EntityManager em, Entity orig, GlobalUndoTransaction tx)
        {
            if (orig == Entity.Null || tx.CapturedDeletedOriginals.Contains(orig))
            {
                return;
            }

            tx.PendingRelocateCandidates ??= new Dictionary<Entity, InPlaceObjectRelocateRecord>();
            if (tx.PendingRelocateCandidates.ContainsKey(orig))
            {
                return;
            }

            if (tx.RelocatePatches.TryGetValue(orig, out InPlaceObjectRelocateRecord existingPatch))
            {
                // Preserve earliest pre-stroke pose in coalesced drags; ConfirmRelocatePostApply updates Expected*.
                tx.PendingRelocateCandidates[orig] = existingPatch;
                return;
            }

            if (!IsAlivePermanent(em, orig) || !em.HasComponent<Game.Objects.Transform>(orig) || !em.HasComponent<PrefabRef>(orig))
            {
                return;
            }

            var tr = em.GetComponentData<Game.Objects.Transform>(orig);
            bool hasOwner = em.HasComponent<Owner>(orig);
            Entity ownerEnt = hasOwner ? em.GetComponentData<Owner>(orig).m_Owner : Entity.Null;
            bool hasBld = em.HasComponent<Building>(orig);
            Entity origRoadEdge = hasBld ? em.GetComponentData<Building>(orig).m_RoadEdge : Entity.Null;
            bool hasElev = em.HasComponent<ObjElevation>(orig);
            ObjElevation elev = hasElev ? em.GetComponentData<ObjElevation>(orig) : default;
            bool hasAttached = em.HasComponent<Game.Objects.Attached>(orig);
            Entity attachedParent = hasAttached ? em.GetComponentData<Game.Objects.Attached>(orig).m_Parent : Entity.Null;
            bool hasColorVar = em.HasComponent<MeshColorVariation>(orig);
            byte colorVar = hasColorVar ? em.GetComponentData<MeshColorVariation>(orig).m_Number : (byte)0;
            int seed = em.HasComponent<PseudoRandomSeed>(orig) ? em.GetComponentData<PseudoRandomSeed>(orig).m_Seed : 0;

            tx.PendingRelocateCandidates[orig] = new InPlaceObjectRelocateRecord
            {
                Entity = orig,
                Prefab = em.GetComponentData<PrefabRef>(orig).m_Prefab,
                HasOwner = hasOwner,
                OwnerEntity = ownerEnt,
                HasBuilding = hasBld,
                OriginalRoadEdge = origRoadEdge,
                Seed = seed,
                HasColorVariation = hasColorVar,
                ColorVariationNumber = colorVar,
                TargetPosition = tr.m_Position,
                TargetRotation = tr.m_Rotation,
                TargetHasElevation = hasElev,
                TargetElevation = elev.m_Elevation,
                TargetElevationFlags = elev.m_Flags,
                TargetHasAttached = hasAttached,
                TargetAttachedParent = attachedParent,
            };
        }

        private static bool IsOwnedByAny(EntityManager em, Entity entity, HashSet<Entity> roots)
        {
            Entity cur = entity;
            for (int depth = 0; depth < 16 && cur != Entity.Null && em.Exists(cur); depth++)
            {
                if (roots.Contains(cur))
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
    }

}
