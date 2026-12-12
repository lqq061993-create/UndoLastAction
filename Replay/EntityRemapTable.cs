using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Policies;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace UndoLastAction
{
    internal sealed partial class EntityRemapTable
    {
        private const int ObservationFrames = 4;
        // A Temp building still needs ApplyTool and permanent creation. Give late roots
        // extra time, but keep the usual four-frame path for an already identified root.
        private const int BuildingCreationFrames = 8;
        private const int EntranceFrames = 12;

        private sealed class Request
        {
            internal Entity Original;
            internal Entity Prefab;
            internal ushort Seed;
            internal float3 Position;
            internal quaternion Rotation;
            internal Bezier4x3? Course;
            internal bool IsArea;
            internal bool IsRoute;
            internal Policy[] AreaPolicies;
            internal int SubmittedFrame;
            internal Entity Candidate;
            internal bool Ambiguous;
            internal Entity Owner, Attached, Road, RoadPrefab;
            internal bool Building, InPlace, LateBuilding;
            internal RouteWaypointSnapshot[] Waypoints;
            internal int Stop;
        }

        private readonly List<Request> m_Pending = new List<Request>();
        private readonly Dictionary<Entity, (Entity rebuilt, Entity prefab)> m_Remaps =
            new Dictionary<Entity, (Entity, Entity)>();

        internal bool HasPending => m_Pending.Count > 0;

        internal void ExpectObject(Entity original, Entity prefab, int seed, float3 position, quaternion rotation,
            Entity attached = default, bool building = false, Entity road = default, Entity roadPrefab = default)
        {
            if (original == Entity.Null) return;
            m_Pending.Add(new Request { Original = original, Prefab = prefab, Seed = unchecked((ushort)seed),
                Position = position, Rotation = rotation, Attached = attached, Building = building, Road = road, RoadPrefab = roadPrefab,
                SubmittedFrame = UnityEngine.Time.frameCount });
        }

        internal void ExpectNet(Entity original, Entity prefab, int seed, Bezier4x3 curve)
        {
            if (original == Entity.Null) return;
            m_Pending.Add(new Request { Original = original, Prefab = prefab, Seed = unchecked((ushort)seed),
                Course = curve, SubmittedFrame = UnityEngine.Time.frameCount });
        }

        internal void ExpectArea(Entity original, Entity prefab, int seed, float3 firstNodePos, Policy[] policies = null, Entity owner = default)
        {
            if (original == Entity.Null) return;
            m_Pending.Add(new Request
            {
                Original = original,
                Prefab = prefab,
                Seed = unchecked((ushort)seed),
                Position = firstNodePos,
                IsArea = true,
                AreaPolicies = policies, Owner = owner,
                SubmittedFrame = UnityEngine.Time.frameCount,
            });
        }

        internal void ExpectRoute(Entity original, Entity prefab, RouteWaypointSnapshot[] waypoints, bool inPlace = false)
        {
            if (original == Entity.Null) return;
            m_Pending.Add(new Request
            {
                Original = original,
                Prefab = prefab,
                Position = waypoints[0].Position, Waypoints = waypoints, InPlace = inPlace,
                Candidate = inPlace ? original : Entity.Null,
                IsRoute = true,
                SubmittedFrame = UnityEngine.Time.frameCount,
            });
        }

        internal void Observe(EntityManager manager, EntityQuery created, int frame)
        {
            if (!HasPending) return;
            using var entities = created.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (!manager.HasComponent<PrefabRef>(entity)) continue;
                Entity prefab = manager.GetComponentData<PrefabRef>(entity).m_Prefab;
                bool hasSeed = manager.HasComponent<PseudoRandomSeed>(entity);
                ushort seed = hasSeed ? unchecked((ushort)manager.GetComponentData<PseudoRandomSeed>(entity).m_Seed) : (ushort)0;
                Request match = null;
                foreach (Request request in m_Pending)
                {
                    bool seedMatch = (request.IsArea || request.IsRoute)
                        ? (request.IsRoute || !hasSeed || request.Seed == seed)
                        : (hasSeed && request.Seed == seed);
                    if (request.InPlace || request.Prefab != prefab || !seedMatch || request.Original == entity ||
                        frame < request.SubmittedFrame ||
                        frame > request.SubmittedFrame + (request.Building ? BuildingCreationFrames : ObservationFrames) ||
                        !MatchesGeometry(manager, entity, request)) continue;
                    if (match != null)
                    {
                        match.Ambiguous = true;
                        request.Ambiguous = true;
                    }
                    match = request;
                    if (request.Candidate != Entity.Null && request.Candidate != entity) request.Ambiguous = true;
                    if (request.Building && request.Candidate == Entity.Null &&
                        frame > request.SubmittedFrame + ObservationFrames) request.LateBuilding = true;
                    request.Candidate = entity;
                }
            }

            for (int i = m_Pending.Count - 1; i >= 0; i--)
            {
                Request request = m_Pending[i];
                if (frame < request.SubmittedFrame + ObservationFrames) continue;
                // Keep observing a late match through the extended window in case a
                // second, equally plausible root appears. Never guess a redo target.
                if (request.Building && (request.Candidate == Entity.Null || request.LateBuilding) &&
                    frame < request.SubmittedFrame + BuildingCreationFrames) continue;
                // Redo relies on these checks even when reporting is disabled.
                string issue = CheckTarget(manager, request);
                // A building and its road may settle on different frames or in reverse order.
                if (issue == "entrance" && frame < request.SubmittedFrame + EntranceFrames) continue;
                Report(request, issue);
                if (issue == null && !request.InPlace)
                {
                    m_Remaps[request.Original] = (request.Candidate, request.Prefab);
                    if (request.AreaPolicies != null && request.AreaPolicies.Length > 0)
                    {
                        DynamicBuffer<Policy> dst = manager.HasBuffer<Policy>(request.Candidate)
                            ? manager.GetBuffer<Policy>(request.Candidate)
                            : manager.AddBuffer<Policy>(request.Candidate);
                        dst.Clear();
                        for (int p = 0; p < request.AreaPolicies.Length; p++)
                        {
                            dst.Add(request.AreaPolicies[p]);
                        }
                        if (!manager.HasComponent<Updated>(request.Candidate))
                        {
                            manager.AddComponentData(request.Candidate, default(Updated));
                        }
                    }
                }
                m_Pending.RemoveAt(i);
            }
        }

        internal Entity Resolve(EntityManager manager, Entity original, Entity prefab)
        {
            Entity current = original;
            for (int hop = 0; hop < GlobalUndoPolicy.MaxHistoryDepth &&
                m_Remaps.TryGetValue(current, out var next) && next.rebuilt != current &&
                (prefab == Entity.Null || next.prefab == prefab); hop++)
            {
                if (manager.Exists(current) && !manager.HasComponent<Deleted>(current)) break;
                current = next.rebuilt;
                prefab = next.prefab;
            }
            if (current != original && manager.Exists(current) &&
                (!manager.HasComponent<PrefabRef>(current) ||
                 manager.GetComponentData<PrefabRef>(current).m_Prefab != prefab)) return Entity.Null;
            return current;
        }

        internal void CancelFrame(int frame) => m_Pending.RemoveAll(request => request.SubmittedFrame == frame);

        internal void Clear()
        {
            m_Pending.Clear();
            m_Remaps.Clear();
            BeginVerification(null);
        }

        private static bool MatchesGeometry(EntityManager manager, Entity entity, Request request)
        {
            if (request.Course.HasValue)
            {
                if (!manager.HasComponent<Edge>(entity) || !manager.HasComponent<Curve>(entity) ||
                    manager.HasComponent<Owner>(entity)) return false;
                Bezier4x3 live = manager.GetComponentData<Curve>(entity).m_Bezier;
                Bezier4x3 expected = request.Course.Value;
                return Near(live.a, expected.a, 0.25f) && Near(live.b, expected.b, 0.25f) &&
                       Near(live.c, expected.c, 0.25f) && Near(live.d, expected.d, 0.25f);
            }

            if (request.IsArea)
            {
                if (!manager.HasComponent<Game.Areas.Area>(entity) || !manager.HasBuffer<Game.Areas.Node>(entity)) return false;
                var nodes = manager.GetBuffer<Game.Areas.Node>(entity, isReadOnly: true);
                return nodes.Length > 0 && Near(nodes[0].m_Position, request.Position, 0.25f);
            }

            if (request.IsRoute)
            {
                if (!manager.HasComponent<Game.Routes.Route>(entity) || !manager.HasBuffer<Game.Routes.RouteWaypoint>(entity)) return false;
                var waypoints = manager.GetBuffer<Game.Routes.RouteWaypoint>(entity, isReadOnly: true);
                if (waypoints.Length == 0) return false;
                Entity firstWp = waypoints[0].m_Waypoint;
                if (firstWp == Entity.Null || !manager.Exists(firstWp) || !manager.HasComponent<Game.Routes.Position>(firstWp)) return false;
                return Near(manager.GetComponentData<Game.Routes.Position>(firstWp).m_Position, request.Position, 0.5f);
            }

            if (!manager.HasComponent<Game.Objects.Transform>(entity)) return false;
            var transform = manager.GetComponentData<Game.Objects.Transform>(entity);
            return Near(transform.m_Position, request.Position, 0.05f) &&
                   math.abs(math.dot(transform.m_Rotation.value, request.Rotation.value)) >= 0.9995f;
        }

        private static bool Near(float3 first, float3 second, float distance) =>
            math.distancesq(first, second) <= distance * distance;
    }
}
