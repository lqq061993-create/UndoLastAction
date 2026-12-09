using Game.Areas;
using Game.Common;
using Game.Policies;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static void ExecuteAreaDistrictPhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            GlobalUndoTransaction tx,
            GlobalUndoTransaction inverseTx,
            EntityRemapTable remaps,
            out int restored,
            out int skipped)
        {
            restored = 0;
            skipped = 0;

            for (int i = 0; i < tx.AreaDistrictChanges.Count; i++)
            {
                AreaDistrictChangeRecord rec = tx.AreaDistrictChanges[i];
                switch (rec.Mode)
                {
                    case AreaDistrictChangeMode.Modify:
                    {
                        Entity target = remaps.Resolve(em, rec.Entity, rec.Prefab);
                        if (!IsAlivePermanent(em, target) || !IsTrackedManagedArea(em, target) ||
                            !em.HasBuffer<Game.Areas.Node>(target) || !em.HasComponent<PrefabRef>(target) ||
                            em.GetComponentData<PrefabRef>(target).m_Prefab != rec.Prefab ||
                            rec.TargetNodes == null || rec.TargetNodes.Length < 3)
                        {
                            skipped++;
                            continue;
                        }

                        if (rec.HasOwner)
                        {
                            Entity resolvedOwner = remaps.Resolve(em, rec.OwnerEntity, Entity.Null);
                            if (!em.HasComponent<Owner>(target) ||
                                !IsAlivePermanent(em, resolvedOwner) ||
                                em.GetComponentData<Owner>(target).m_Owner != resolvedOwner)
                            {
                                skipped++;
                                continue;
                            }
                        }

                        Game.Areas.Node[] liveNodes = CopyAreaNodes(em, target);
                        if (!AreaNodesEqual(liveNodes, rec.ExpectedNodes, posEpsSq: 0.05f * 0.05f, elevEps: 0.05f))
                        {
                            skipped++;
                            continue;
                        }

                        DynamicBuffer<Game.Areas.Node> dstNodes = ecb.SetBuffer<Game.Areas.Node>(target);
                        for (int n = 0; n < rec.TargetNodes.Length; n++)
                        {
                            dstNodes.Add(rec.TargetNodes[n]);
                        }

                        if (rec.HasTargetLocalCache && rec.TargetLocalCache != null)
                        {
                            DynamicBuffer<LocalNodeCache> dstCache = em.HasBuffer<LocalNodeCache>(target)
                                ? ecb.SetBuffer<LocalNodeCache>(target)
                                : ecb.AddBuffer<LocalNodeCache>(target);
                            for (int c = 0; c < rec.TargetLocalCache.Length; c++)
                            {
                                dstCache.Add(rec.TargetLocalCache[c]);
                            }
                        }
                        else if (em.HasBuffer<LocalNodeCache>(target))
                        {
                            ecb.RemoveComponent<LocalNodeCache>(target);
                        }

                        if (!em.HasComponent<Updated>(target))
                        {
                            ecb.AddComponent<Updated>(target);
                        }

                        if (inverseTx != null)
                        {
                            inverseTx.AreaDistrictChanges.Add(new AreaDistrictChangeRecord
                            {
                                Mode = AreaDistrictChangeMode.Modify,
                                Entity = target,
                                Prefab = rec.Prefab,
                                Seed = rec.Seed,
                                IsOverlayDistrict = rec.IsOverlayDistrict,
                                IsSurfaceOrLot = rec.IsSurfaceOrLot,
                                HasSurfaceLayer = rec.HasSurfaceLayer,
                                SurfaceLayer = rec.SurfaceLayer,
                                HasOwner = rec.HasOwner,
                                OwnerEntity = rec.HasOwner ? remaps.Resolve(em, rec.OwnerEntity, Entity.Null) : Entity.Null,
                                TargetNodes = rec.ExpectedNodes,
                                ExpectedNodes = rec.TargetNodes,
                                HasTargetLocalCache = rec.HasExpectedLocalCache,
                                TargetLocalCache = rec.ExpectedLocalCache,
                                HasExpectedLocalCache = rec.HasTargetLocalCache,
                                ExpectedLocalCache = rec.TargetLocalCache,
                            });
                        }

                        restored++;
                        break;
                    }

                    case AreaDistrictChangeMode.Create:
                    {
                        Entity target = remaps.Resolve(em, rec.Entity, rec.Prefab);
                        if (!IsAlivePermanent(em, target) || !IsTrackedManagedArea(em, target) ||
                            (rec.IsSurfaceOrLot && em.HasComponent<Owner>(target)) ||
                            !em.HasBuffer<Game.Areas.Node>(target) || !em.HasComponent<PrefabRef>(target) ||
                            em.GetComponentData<PrefabRef>(target).m_Prefab != rec.Prefab)
                        {
                            skipped++;
                            continue;
                        }

                        if (inverseTx != null)
                        {
                            Game.Areas.Node[] liveNodes = CopyAreaNodes(em, target);
                            bool hasCache = TryCopyLocalNodeCache(em, target, out LocalNodeCache[] liveCache);
                            Policy[] policies = rec.IsSurfaceOrLot ? null : CopyAreaPolicies(em, target);
                            int seed = em.HasComponent<PseudoRandomSeed>(target)
                                ? em.GetComponentData<PseudoRandomSeed>(target).m_Seed
                                : rec.Seed;
                            bool hasSurfaceLayer = em.HasComponent<SurfaceLayerData>(target);
                            SurfaceLayer surfaceLayer = hasSurfaceLayer
                                ? em.GetComponentData<SurfaceLayerData>(target).m_Layer
                                : rec.SurfaceLayer;
                            if (liveNodes != null && liveNodes.Length >= 3)
                            {
                                inverseTx.AreaDistrictChanges.Add(new AreaDistrictChangeRecord
                                {
                                    Mode = AreaDistrictChangeMode.Delete,
                                    Entity = target,
                                    Prefab = rec.Prefab,
                                    Seed = seed,
                                    IsOverlayDistrict = rec.IsOverlayDistrict,
                                    IsSurfaceOrLot = rec.IsSurfaceOrLot,
                                    HasSurfaceLayer = hasSurfaceLayer || rec.HasSurfaceLayer,
                                    SurfaceLayer = surfaceLayer,
                                    TargetNodes = liveNodes,
                                    HasTargetLocalCache = hasCache,
                                    TargetLocalCache = liveCache,
                                    Policies = policies,
                                });
                            }
                        }

                        ecb.AddComponent<Deleted>(target);
                        restored++;
                        break;
                    }

                    case AreaDistrictChangeMode.Delete:
                    {
                        if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab) ||
                            rec.TargetNodes == null || rec.TargetNodes.Length < 3)
                        {
                            skipped++;
                            continue;
                        }

                        Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                        ecb.AddComponent(carrier, new CreationDefinition
                        {
                            m_Prefab = rec.Prefab,
                            m_Owner = Entity.Null,
                            m_Flags = CreationFlags.Permanent,
                            m_RandomSeed = rec.Seed,
                        });
                        if (rec.HasSurfaceLayer)
                        {
                            ecb.AddComponent(carrier, new SurfaceLayerData(rec.SurfaceLayer));
                        }
                        DynamicBuffer<Game.Areas.Node> nodes = ecb.AddBuffer<Game.Areas.Node>(carrier);
                        for (int n = 0; n < rec.TargetNodes.Length; n++)
                        {
                            nodes.Add(rec.TargetNodes[n]);
                        }
                        ecb.AddComponent<Updated>(carrier);
                        ecb.AddComponent<Deleted>(carrier);

                        remaps.ExpectArea(rec.Entity, rec.Prefab, rec.Seed, rec.TargetNodes[0].m_Position, rec.Policies);

                        if (inverseTx != null)
                        {
                            inverseTx.AreaDistrictChanges.Add(new AreaDistrictChangeRecord
                            {
                                Mode = AreaDistrictChangeMode.Create,
                                Entity = rec.Entity,
                                Prefab = rec.Prefab,
                                Seed = rec.Seed,
                                IsOverlayDistrict = rec.IsOverlayDistrict,
                                IsSurfaceOrLot = rec.IsSurfaceOrLot,
                                HasSurfaceLayer = rec.HasSurfaceLayer,
                                SurfaceLayer = rec.SurfaceLayer,
                                ExpectedNodes = rec.TargetNodes,
                            });
                        }

                        restored++;
                        break;
                    }
                }
            }
        }
    }
}
