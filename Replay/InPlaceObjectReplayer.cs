using System.Collections.Generic;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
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

                CreationFlags flags = CreationFlags.Permanent | CreationFlags.Relocate;
                if (attachedParent != Entity.Null)
                {
                    flags |= CreationFlags.Attach;
                }
                if (rec.TargetHasElevation && (rec.TargetElevationFlags & ElevationFlags.Lowered) != 0)
                {
                    flags |= CreationFlags.Lowered;
                }

                float3 localPos = rec.TargetPosition;
                quaternion localRot = rec.TargetRotation;
                if (resolvedOwner != Entity.Null && em.HasComponent<Game.Objects.Transform>(resolvedOwner))
                {
                    var ownerTr = em.GetComponentData<Game.Objects.Transform>(resolvedOwner);
                    quaternion inv = math.inverse(ownerTr.m_Rotation);
                    localPos = math.rotate(inv, rec.TargetPosition - ownerTr.m_Position);
                    localRot = math.mul(inv, rec.TargetRotation);
                }

                Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                ecb.AddComponent(carrier, new CreationDefinition
                {
                    m_Prefab = rec.Prefab,
                    m_Original = target,
                    m_Owner = resolvedOwner,
                    m_Attached = attachedParent,
                    m_Flags = flags,
                    m_RandomSeed = rec.Seed,
                });
                ecb.AddComponent(carrier, new ObjectDefinition
                {
                    m_Position = rec.TargetPosition,
                    m_Rotation = rec.TargetRotation,
                    m_LocalPosition = localPos,
                    m_LocalRotation = localRot,
                    m_Scale = new float3(1f, 1f, 1f),
                    m_Elevation = rec.TargetHasElevation ? rec.TargetElevation : 0f,
                    m_Intensity = 1f,
                    m_ParentMesh = -1,
                    m_Probability = 100,
                    m_PrefabSubIndex = -1,
                    m_ColorVariationNumber = rec.HasColorVariation ? rec.ColorVariationNumber : (byte)0,
                });
                ecb.AddComponent<Updated>(carrier);
                ecb.AddComponent<Deleted>(carrier);

                if (rec.HasBuilding && refreshBuildings != null)
                {
                    refreshBuildings.Add(new UndoBuildingRefreshTarget(
                        rec.Prefab, rec.TargetPosition, rec.TargetRotation, "relocate", rec.OriginalRoadEdge));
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
                        OriginalRoadEdge = rec.OriginalRoadEdge,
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
    }
}
