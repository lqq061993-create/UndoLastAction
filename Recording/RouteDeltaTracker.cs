using System;
using System.Collections.Generic;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using RouteColor = Game.Routes.Color;
using RoutePosition = Game.Routes.Position;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static bool IsTrackedRouteEntity(EntityManager em, Entity entity) =>
            em.HasComponent<Route>(entity) &&
            em.HasBuffer<RouteWaypoint>(entity) &&
            em.HasComponent<PrefabRef>(entity) &&
            !em.HasComponent<Owner>(entity);

        private static RouteWaypointSnapshot[] CopyRouteWaypoints(EntityManager em, Entity route)
        {
            if (!em.HasBuffer<RouteWaypoint>(route))
            {
                return null;
            }

            DynamicBuffer<RouteWaypoint> buf = em.GetBuffer<RouteWaypoint>(route, isReadOnly: true);
            if (buf.Length == 0)
            {
                return Array.Empty<RouteWaypointSnapshot>();
            }

            var result = new RouteWaypointSnapshot[buf.Length];
            int count = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                Entity wp = buf[i].m_Waypoint;
                if (wp == Entity.Null || !em.Exists(wp) || !em.HasComponent<RoutePosition>(wp))
                {
                    continue;
                }

                float3 wpPos = em.GetComponentData<RoutePosition>(wp).m_Position;
                Entity conn = Entity.Null;
                Entity connPrefab = Entity.Null;
                float3 connPos = default;
                if (em.HasComponent<Connected>(wp))
                {
                    conn = em.GetComponentData<Connected>(wp).m_Connected;
                    if (conn != Entity.Null && em.Exists(conn))
                    {
                        if (em.HasComponent<PrefabRef>(conn))
                        {
                            connPrefab = em.GetComponentData<PrefabRef>(conn).m_Prefab;
                        }
                        if (em.HasComponent<Game.Objects.Transform>(conn))
                        {
                            connPos = em.GetComponentData<Game.Objects.Transform>(conn).m_Position;
                        }
                    }
                }

                result[count++] = new RouteWaypointSnapshot
                {
                    Position = wpPos,
                    ConnectedEntity = conn,
                    ConnectedPrefab = connPrefab,
                    ConnectedPosition = connPos,
                    OriginalWaypoint = wp,
                };
            }

            if (count == result.Length)
            {
                return result;
            }

            var trimmed = new RouteWaypointSnapshot[count];
            Array.Copy(result, trimmed, count);
            return trimmed;
        }

        private static bool RouteWaypointsEqual(
            RouteWaypointSnapshot[] a,
            RouteWaypointSnapshot[] b,
            float posEpsSq)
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
                if (math.distancesq(a[i].Position, b[i].Position) > posEpsSq ||
                    a[i].ConnectedEntity != b[i].ConnectedEntity)
                {
                    return false;
                }
            }
            return true;
        }

        private static int FindExistingRouteModifyIndex(GlobalUndoTransaction tx, Entity route)
        {
            for (int i = 0; i < tx.RouteChanges.Count; i++)
            {
                if (tx.RouteChanges[i].Mode == RouteChangeMode.Modify &&
                    tx.RouteChanges[i].RouteEntity == route)
                {
                    return i;
                }
            }
            return -1;
        }

        private static void CaptureRoutePreApply(
            EntityManager em,
            EntityQuery tempQuery,
            GlobalUndoTransaction tx)
        {
            tx.PendingRouteModifyCandidates ??= new Dictionary<Entity, RouteChangeRecord>();
            tx.PendingRouteModifyCandidates.Clear();
            tx.PendingRouteDeleteCandidates ??= new Dictionary<Entity, RouteChangeRecord>();
            tx.PendingRouteDeleteCandidates.Clear();
            tx.RecordedRouteEntities ??= new HashSet<Entity>();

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
                    if ((temp.m_Flags & (TempFlags.Cancel | TempFlags.Select)) != 0)
                    {
                        continue;
                    }

                    Entity orig = temp.m_Original;
                    if (orig == Entity.Null || !IsAlivePermanent(em, orig) || !IsTrackedRouteEntity(em, orig))
                    {
                        continue;
                    }

                    bool isDelete = (temp.m_Flags & TempFlags.Delete) != 0;
                    Entity prefab = em.GetComponentData<PrefabRef>(orig).m_Prefab;
                    bool hasColor = em.HasComponent<RouteColor>(orig);
                    Color32 color = hasColor ? em.GetComponentData<RouteColor>(orig).m_Color : default;

                    if (isDelete)
                    {
                        if (tx.PendingRouteDeleteCandidates.ContainsKey(orig) ||
                            tx.RecordedRouteEntities.Contains(orig))
                        {
                            continue;
                        }

                        RouteWaypointSnapshot[] waypoints = CopyRouteWaypoints(em, orig);
                        if (waypoints == null || waypoints.Length < 2)
                        {
                            continue;
                        }

                        tx.PendingRouteDeleteCandidates[orig] = new RouteChangeRecord
                        {
                            Mode = RouteChangeMode.Delete,
                            RouteEntity = orig,
                            Prefab = prefab,
                            HasColor = hasColor,
                            Color = color,
                            TargetWaypoints = waypoints,
                        };
                    }
                    else if ((temp.m_Flags & TempFlags.Modify) != 0)
                    {
                        if (tx.PendingRouteModifyCandidates.ContainsKey(orig))
                        {
                            continue;
                        }

                        int existingIdx = FindExistingRouteModifyIndex(tx, orig);
                        if (existingIdx >= 0)
                        {
                            tx.PendingRouteModifyCandidates[orig] = tx.RouteChanges[existingIdx];
                            continue;
                        }

                        RouteWaypointSnapshot[] waypoints = CopyRouteWaypoints(em, orig);
                        if (waypoints == null || waypoints.Length < 2)
                        {
                            continue;
                        }

                        tx.PendingRouteModifyCandidates[orig] = new RouteChangeRecord
                        {
                            Mode = RouteChangeMode.Modify,
                            RouteEntity = orig,
                            Prefab = prefab,
                            HasColor = hasColor,
                            Color = color,
                            TargetWaypoints = waypoints,
                        };
                    }
                }
            }
        }

        private static void ConfirmRoutePostApply(
            EntityManager em,
            List<Entity> createdList,
            GlobalUndoTransaction tx,
            in GlobalUndoTrackOptions opts)
        {
            if (!opts.TrackRoutes)
            {
                tx.PendingRouteDeleteCandidates?.Clear();
                tx.PendingRouteModifyCandidates?.Clear();
                return;
            }

            tx.RecordedRouteEntities ??= new HashSet<Entity>();

            if (tx.PendingRouteDeleteCandidates != null && tx.PendingRouteDeleteCandidates.Count > 0)
            {
                foreach (var kv in tx.PendingRouteDeleteCandidates)
                {
                    Entity orig = kv.Key;
                    if (IsDeletedOrMissing(em, orig) && tx.RecordedRouteEntities.Add(orig))
                    {
                        tx.RouteChanges.Add(kv.Value);
                    }
                }
                tx.PendingRouteDeleteCandidates.Clear();
            }

            if (tx.PendingRouteModifyCandidates != null && tx.PendingRouteModifyCandidates.Count > 0)
            {
                foreach (var kv in tx.PendingRouteModifyCandidates)
                {
                    Entity orig = kv.Key;
                    RouteChangeRecord rec = kv.Value;
                    if (!IsAlivePermanent(em, orig) || !IsTrackedRouteEntity(em, orig))
                    {
                        continue;
                    }

                    RouteWaypointSnapshot[] liveWaypoints = CopyRouteWaypoints(em, orig);
                    if (liveWaypoints == null || liveWaypoints.Length < 2)
                    {
                        continue;
                    }

                    if (RouteWaypointsEqual(liveWaypoints, rec.TargetWaypoints, posEpsSq: 1e-4f))
                    {
                        continue;
                    }

                    rec.ExpectedWaypoints = liveWaypoints;
                    int existingIdx = FindExistingRouteModifyIndex(tx, orig);
                    if (existingIdx >= 0)
                    {
                        tx.RouteChanges[existingIdx] = rec;
                    }
                    else
                    {
                        tx.RouteChanges.Add(rec);
                        tx.RecordedRouteEntities.Add(orig);
                    }
                }
                tx.PendingRouteModifyCandidates.Clear();
            }

            if (createdList != null && createdList.Count > 0)
            {
                for (int i = 0; i < createdList.Count; i++)
                {
                    Entity e = createdList[i];
                    if (!IsAlivePermanent(em, e) || !IsTrackedRouteEntity(em, e) ||
                        tx.RecordedRouteEntities.Contains(e))
                    {
                        continue;
                    }

                    RouteWaypointSnapshot[] liveWaypoints = CopyRouteWaypoints(em, e);
                    if (liveWaypoints == null || liveWaypoints.Length < 2)
                    {
                        continue;
                    }

                    bool hasColor = em.HasComponent<RouteColor>(e);
                    Color32 color = hasColor ? em.GetComponentData<RouteColor>(e).m_Color : default;

                    tx.RecordedRouteEntities.Add(e);
                    tx.RouteChanges.Add(new RouteChangeRecord
                    {
                        Mode = RouteChangeMode.Create,
                        RouteEntity = e,
                        Prefab = em.GetComponentData<PrefabRef>(e).m_Prefab,
                        HasColor = hasColor,
                        Color = color,
                        ExpectedWaypoints = liveWaypoints,
                    });
                }
            }
        }
    }
}
