using System.Collections.Generic;
using Game.Common;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using RouteColor = Game.Routes.Color;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static bool ResolveRouteWaypoints(
            EntityManager em,
            RouteWaypointSnapshot[] source,
            EntityRemapTable remaps,
            Entity owningRoute, Entity routeId,
            out List<WaypointDefinition> definitions,
            out RouteWaypointSnapshot[] resolvedSnapshots)
        {
            definitions = null;
            resolvedSnapshots = null;
            if (source == null || source.Length < 2)
            {
                return false;
            }

            definitions = new List<WaypointDefinition>(source.Length + 1);
            var kept = new List<RouteWaypointSnapshot>(source.Length);
            for (int i = 0; i < source.Length; i++)
            {
                RouteWaypointSnapshot wp = source[i];
                if (!math.all(math.isfinite(wp.Position)))
                {
                    remaps?.OmitStop(routeId, i + 1, wp.Position);
                    continue;
                }

                Entity conn = Entity.Null;
                if (wp.ConnectedEntity != Entity.Null)
                {
                    Entity candidate = remaps != null
                        ? remaps.Resolve(em, wp.ConnectedEntity, wp.ConnectedPrefab)
                        : wp.ConnectedEntity;
                    if (!IsAlivePermanent(em, candidate) || (wp.ConnectedPrefab != Entity.Null &&
                        (!em.HasComponent<PrefabRef>(candidate) ||
                         em.GetComponentData<PrefabRef>(candidate).m_Prefab != wp.ConnectedPrefab)))
                    {
                        remaps?.OmitStop(routeId, i + 1, wp.Position);
                        continue;
                    }
                    conn = candidate;
                }

                Entity origWp = Entity.Null;
                if (owningRoute != Entity.Null &&
                    wp.OriginalWaypoint != Entity.Null &&
                    IsAlivePermanent(em, wp.OriginalWaypoint) &&
                    em.HasComponent<Owner>(wp.OriginalWaypoint) &&
                    em.GetComponentData<Owner>(wp.OriginalWaypoint).m_Owner == owningRoute)
                {
                    origWp = wp.OriginalWaypoint;
                }

                definitions.Add(new WaypointDefinition
                {
                    m_Position = wp.Position,
                    m_Connection = conn,
                    m_Original = origWp,
                });

                wp.ConnectedEntity = conn;
                wp.OriginalWaypoint = origWp;
                kept.Add(wp);
            }

            if (definitions.Count < 2)
            {
                definitions = null;
                resolvedSnapshots = null;
                return false;
            }

            resolvedSnapshots = kept.ToArray();
            return true;
        }

        /// <summary>
        /// Emits a single <see cref="RouteChangeRecord"/> into CS2's native
        /// <c>GenerateWaypointsSystem -> GenerateRoutesSystem -> ApplyRoutesSystem</c>
        /// 2-frame <c>Temp -> ApplyTool</c> pipeline (since <c>GenerateRoutesSystem</c> always creates
        /// <c>Temp</c> routes and relies on <c>ApplyRoutesSystem</c> to update <c>ConnectedRoute</c> buffers).
        /// </summary>
        private static void ExecuteSingleRouteChange(
            EntityManager em,
            EntityCommandBuffer ecb,
            in RouteChangeRecord rec,
            GlobalUndoTransaction inverseTx,
            EntityRemapTable remaps,
            out bool emittedTemp,
            out bool restored,
            out bool skipped,
            out bool skippedMissingStop)
        {
            emittedTemp = false;
            restored = false;
            skipped = false;
            skippedMissingStop = false;

            switch (rec.Mode)
            {
                case RouteChangeMode.Create:
                {
                    Entity target = remaps.Resolve(em, rec.RouteEntity, rec.Prefab);
                    if (!IsAlivePermanent(em, target) || !IsTrackedRouteEntity(em, target) ||
                        em.GetComponentData<PrefabRef>(target).m_Prefab != rec.Prefab)
                    {
                        skipped = true;
                        return;
                    }

                    RouteWaypointSnapshot[] liveWaypoints = CopyRouteWaypoints(em, target);
                    if (liveWaypoints == null || liveWaypoints.Length < 2)
                    {
                        skipped = true;
                        return;
                    }

                    if (inverseTx != null)
                    {
                        bool hasColor = em.HasComponent<RouteColor>(target);
                        Color32 color = hasColor ? em.GetComponentData<RouteColor>(target).m_Color : rec.Color;
                        inverseTx.RouteChanges.Add(new RouteChangeRecord
                        {
                            Mode = RouteChangeMode.Delete,
                            RouteEntity = target,
                            Prefab = rec.Prefab,
                            HasColor = hasColor || rec.HasColor,
                            Color = color,
                            TargetWaypoints = liveWaypoints,
                        });
                    }

                    Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                    ecb.AddComponent(carrier, new CreationDefinition
                    {
                        m_Prefab = rec.Prefab,
                        m_Original = target,
                        m_Flags = CreationFlags.Delete,
                    });
                    DynamicBuffer<WaypointDefinition> wpBuf = ecb.AddBuffer<WaypointDefinition>(carrier);
                    for (int i = 0; i < liveWaypoints.Length; i++)
                    {
                        wpBuf.Add(new WaypointDefinition
                        {
                            m_Position = liveWaypoints[i].Position,
                            m_Connection = liveWaypoints[i].ConnectedEntity,
                            m_Original = liveWaypoints[i].OriginalWaypoint,
                        });
                    }
                    ecb.AddComponent<Updated>(carrier);

                    emittedTemp = true;
                    restored = true;
                    return;
                }

                case RouteChangeMode.Modify:
                {
                    Entity target = remaps.Resolve(em, rec.RouteEntity, rec.Prefab);
                    if (!IsAlivePermanent(em, target) || !IsTrackedRouteEntity(em, target) ||
                        em.GetComponentData<PrefabRef>(target).m_Prefab != rec.Prefab ||
                        rec.TargetWaypoints == null || rec.TargetWaypoints.Length < 2)
                    {
                        skipped = true;
                        return;
                    }

                    RouteWaypointSnapshot[] liveWaypoints = CopyRouteWaypoints(em, target);
                    if (rec.ExpectedWaypoints != null &&
                        !RouteWaypointsEqual(liveWaypoints, rec.ExpectedWaypoints, posEpsSq: 0.25f * 0.25f))
                    {
                        skipped = true;
                        return;
                    }

                    if (!ResolveRouteWaypoints(em, rec.TargetWaypoints, remaps, target, rec.RouteEntity,
                            out List<WaypointDefinition> defs, out RouteWaypointSnapshot[] resolvedTarget))
                    {
                        skipped = true;
                        skippedMissingStop = true;
                        return;
                    }

                    Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                    ecb.AddComponent(carrier, new CreationDefinition
                    {
                        m_Prefab = rec.Prefab,
                        m_Original = target,
                        m_Flags = default(CreationFlags),
                    });
                    DynamicBuffer<WaypointDefinition> wpBuf = ecb.AddBuffer<WaypointDefinition>(carrier);
                    for (int i = 0; i < defs.Count; i++)
                    {
                        wpBuf.Add(defs[i]);
                    }
                    ecb.AddComponent<Updated>(carrier);

                    remaps.ExpectRoute(target, rec.Prefab, resolvedTarget, inPlace: true);
                    if (inverseTx != null)
                    {
                        inverseTx.RouteChanges.Add(new RouteChangeRecord
                        {
                            Mode = RouteChangeMode.Modify,
                            RouteEntity = target,
                            Prefab = rec.Prefab,
                            HasColor = rec.HasColor,
                            Color = rec.Color,
                            TargetWaypoints = liveWaypoints,
                            ExpectedWaypoints = resolvedTarget,
                        });
                    }

                    emittedTemp = true;
                    restored = true;
                    return;
                }

                case RouteChangeMode.Delete:
                {
                    if (rec.Prefab == Entity.Null || !em.Exists(rec.Prefab) ||
                        !em.HasComponent<RouteData>(rec.Prefab) ||
                        rec.TargetWaypoints == null || rec.TargetWaypoints.Length < 2)
                    {
                        skipped = true;
                        return;
                    }

                    if (!ResolveRouteWaypoints(em, rec.TargetWaypoints, remaps, Entity.Null, rec.RouteEntity,
                            out List<WaypointDefinition> defs, out RouteWaypointSnapshot[] resolvedTarget))
                    {
                        skipped = true;
                        skippedMissingStop = true;
                        return;
                    }

                    Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                    ecb.AddComponent(carrier, new CreationDefinition
                    {
                        m_Prefab = rec.Prefab,
                        m_Original = Entity.Null,
                        m_Flags = default(CreationFlags),
                    });
                    if (rec.HasColor)
                    {
                        ecb.AddComponent(carrier, new ColorDefinition { m_Color = rec.Color });
                    }
                    DynamicBuffer<WaypointDefinition> wpBuf = ecb.AddBuffer<WaypointDefinition>(carrier);
                    for (int i = 0; i < defs.Count; i++)
                    {
                        wpBuf.Add(defs[i]);
                    }
                    // Append closing copy of waypoint[0] so GenerateRoutesSystem/GenerateWaypointsSystem
                    // sets RouteFlags.Complete and synthesizes the closing segment.
                    wpBuf.Add(defs[0]);
                    ecb.AddComponent<Updated>(carrier);

                    if (rec.RouteEntity != Entity.Null)
                    {
                        remaps.ExpectRoute(rec.RouteEntity, rec.Prefab, resolvedTarget);
                    }

                    if (inverseTx != null)
                    {
                        inverseTx.RouteChanges.Add(new RouteChangeRecord
                        {
                            Mode = RouteChangeMode.Create,
                            RouteEntity = rec.RouteEntity,
                            Prefab = rec.Prefab,
                            HasColor = rec.HasColor,
                            Color = rec.Color,
                            ExpectedWaypoints = resolvedTarget,
                        });
                    }

                    emittedTemp = true;
                    restored = true;
                    return;
                }
            }
        }
    }
}
