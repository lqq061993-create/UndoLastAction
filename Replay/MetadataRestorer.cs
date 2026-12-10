using System;
using Game.Common;
using Game.Policies;
using Game.Routes;
using Game.UI;
using Unity.Entities;
using RouteColor = Game.Routes.Color;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static void ExecuteMetadataPhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            NameSystem nameSystem,
            GlobalUndoTransaction tx,
            GlobalUndoTransaction inverseTx,
            EntityRemapTable remaps,
            out int restored,
            out int skipped)
        {
            restored = 0;
            skipped = 0;

            for (int i = 0; i < tx.MetadataChanges.Count; i++)
            {
                MetadataChangeRecord rec = tx.MetadataChanges[i];
                Entity target = remaps != null ? remaps.Resolve(em, rec.Entity, rec.Prefab) : rec.Entity;
                if (!IsAlivePermanent(em, target) || rec.Flags == MetadataChangeFlags.None)
                {
                    skipped++;
                    continue;
                }

                // Verify live entity still matches expected post-edit state so concurrent changes aren't silently clobbered.
                if (!MatchesMetadataExpectedState(em, nameSystem, target, in rec))
                {
                    skipped++;
                    continue;
                }

                bool wroteAnyComponent = false;

                if ((rec.Flags & MetadataChangeFlags.RouteColor) != 0 && em.HasComponent<RouteColor>(target))
                {
                    ecb.SetComponent(target, new RouteColor { m_Color = rec.TargetRouteColor });
                    wroteAnyComponent = true;
                }

                if ((rec.Flags & MetadataChangeFlags.RouteVehicleModel) != 0 && em.HasBuffer<VehicleModel>(target))
                {
                    DynamicBuffer<VehicleModel> dst = ecb.SetBuffer<VehicleModel>(target);
                    if (rec.TargetVehicleModels != null)
                    {
                        for (int k = 0; k < rec.TargetVehicleModels.Length; k++)
                        {
                            dst.Add(rec.TargetVehicleModels[k]);
                        }
                    }
                    wroteAnyComponent = true;
                }

                if ((rec.Flags & MetadataChangeFlags.RouteModifiers) != 0 && em.HasBuffer<RouteModifier>(target))
                {
                    DynamicBuffer<RouteModifier> dst = ecb.SetBuffer<RouteModifier>(target);
                    if (rec.TargetRouteModifiers != null)
                    {
                        for (int k = 0; k < rec.TargetRouteModifiers.Length; k++)
                        {
                            dst.Add(rec.TargetRouteModifiers[k]);
                        }
                    }
                    wroteAnyComponent = true;
                }

                if ((rec.Flags & MetadataChangeFlags.Policies) != 0 && em.HasBuffer<Policy>(target))
                {
                    DynamicBuffer<Policy> dst = ecb.SetBuffer<Policy>(target);
                    if (rec.TargetPolicies != null)
                    {
                        for (int k = 0; k < rec.TargetPolicies.Length; k++)
                        {
                            dst.Add(rec.TargetPolicies[k]);
                        }
                    }
                    wroteAnyComponent = true;
                }

                if ((rec.Flags & MetadataChangeFlags.CustomName) != 0 && nameSystem != null)
                {
                    nameSystem.SetCustomName(target, rec.TargetHasCustomName ? (rec.TargetCustomName ?? string.Empty) : string.Empty);
                }

                if (wroteAnyComponent && !em.HasComponent<Updated>(target))
                {
                    ecb.AddComponent<Updated>(target);
                }

                if (inverseTx != null)
                {
                    inverseTx.MetadataChanges.Add(new MetadataChangeRecord
                    {
                        Entity = target,
                        Prefab = rec.Prefab,
                        Flags = rec.Flags,
                        TargetRouteColor = rec.ExpectedRouteColor,
                        ExpectedRouteColor = rec.TargetRouteColor,
                        TargetVehicleModels = rec.ExpectedVehicleModels,
                        ExpectedVehicleModels = rec.TargetVehicleModels,
                        TargetRouteModifiers = rec.ExpectedRouteModifiers,
                        ExpectedRouteModifiers = rec.TargetRouteModifiers,
                        TargetPolicies = rec.ExpectedPolicies,
                        ExpectedPolicies = rec.TargetPolicies,
                        TargetHasCustomName = rec.ExpectedHasCustomName,
                        TargetCustomName = rec.ExpectedCustomName ?? string.Empty,
                        ExpectedHasCustomName = rec.TargetHasCustomName,
                        ExpectedCustomName = rec.TargetCustomName ?? string.Empty,
                    });
                }

                restored++;
            }
        }

        private static bool MatchesMetadataExpectedState(
            EntityManager em,
            NameSystem nameSystem,
            Entity target,
            in MetadataChangeRecord rec)
        {
            if ((rec.Flags & MetadataChangeFlags.RouteColor) != 0)
            {
                if (!em.HasComponent<RouteColor>(target) ||
                    !MetadataWatcherState.ColorsEqual(em.GetComponentData<RouteColor>(target).m_Color, rec.ExpectedRouteColor))
                {
                    return false;
                }
            }

            if ((rec.Flags & MetadataChangeFlags.RouteVehicleModel) != 0)
            {
                if (!em.HasBuffer<VehicleModel>(target)) return false;
                DynamicBuffer<VehicleModel> live = em.GetBuffer<VehicleModel>(target, isReadOnly: true);
                var liveArr = new VehicleModel[live.Length];
                for (int i = 0; i < live.Length; i++) liveArr[i] = live[i];
                if (!MetadataWatcherState.VehicleModelsEqual(liveArr, rec.ExpectedVehicleModels)) return false;
            }

            if ((rec.Flags & MetadataChangeFlags.RouteModifiers) != 0)
            {
                if (!em.HasBuffer<RouteModifier>(target)) return false;
                DynamicBuffer<RouteModifier> live = em.GetBuffer<RouteModifier>(target, isReadOnly: true);
                var liveArr = new RouteModifier[live.Length];
                for (int i = 0; i < live.Length; i++) liveArr[i] = live[i];
                if (!MetadataWatcherState.RouteModifiersEqual(liveArr, rec.ExpectedRouteModifiers)) return false;
            }

            if ((rec.Flags & MetadataChangeFlags.Policies) != 0)
            {
                if (!em.HasBuffer<Policy>(target)) return false;
                DynamicBuffer<Policy> live = em.GetBuffer<Policy>(target, isReadOnly: true);
                var liveArr = new Policy[live.Length];
                for (int i = 0; i < live.Length; i++) liveArr[i] = live[i];
                if (!MetadataWatcherState.PoliciesEqual(liveArr, rec.ExpectedPolicies)) return false;
            }

            if ((rec.Flags & MetadataChangeFlags.CustomName) != 0)
            {
                if (nameSystem == null) return false;
                bool liveHas = nameSystem.TryGetCustomName(target, out string liveName) && !string.IsNullOrEmpty(liveName);
                if (liveHas != rec.ExpectedHasCustomName ||
                    !string.Equals(liveHas ? liveName : string.Empty, rec.ExpectedHasCustomName ? (rec.ExpectedCustomName ?? string.Empty) : string.Empty, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
