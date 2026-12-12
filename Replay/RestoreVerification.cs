using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace UndoLastAction
{
    // Count only independently identifiable restore targets. Child commands and in-place
    // changes are included in the submission total, never inferred from a matching parent.
    internal sealed partial class EntityRemapTable
    {
        private int m_Found, m_Unconfirmed, m_OmittedStops;
        private object m_DiagnosticsSession;
        private float3? m_IssuePosition;
        private bool DiagnosticsActive => m_DiagnosticsSession != null &&
            m_DiagnosticsSession == Mod.Settings?.RestoreDiagnosticsSession;
        internal float3? IssuePosition => DiagnosticsActive ? m_IssuePosition : null;
        private string m_FirstIssue;
        private string m_Operation;
        internal bool NeedsReview => DiagnosticsActive && (m_Unconfirmed > 0 || m_OmittedStops > 0);
        internal string Verification => !DiagnosticsActive || (!HasPending && m_Found == 0 && !NeedsReview) ? string.Empty :
            $"{m_Found}|{m_Unconfirmed}|{m_Pending.Count}|{m_OmittedStops}|{m_FirstIssue}";

        internal void BeginVerification(string operation)
        {
            m_DiagnosticsSession = operation == null ? null : Mod.Settings?.RestoreDiagnosticsSession;
            m_Operation = operation;
            m_Found = m_Unconfirmed = m_OmittedStops = 0;
            m_FirstIssue = null;
            m_IssuePosition = null;
        }

        // A rejected route preview will be emitted again. Its missing stops belong
        // to the eventual submission, not to every attempt.
        private int m_OmittedBeforePreview;
        private bool m_HadIssueBeforePreview;

        internal void BeginRoutePreview()
        {
            m_OmittedBeforePreview = m_OmittedStops;
            m_HadIssueBeforePreview = m_FirstIssue != null;
        }

        internal void DiscardRoutePreview()
        {
            if (m_OmittedStops == m_OmittedBeforePreview) return;
            m_OmittedStops = m_OmittedBeforePreview;
            if (!m_HadIssueBeforePreview)
            {
                m_FirstIssue = null;
                m_IssuePosition = null;
            }
        }

        internal void OmitStop(Entity route, int ordinal, float3? position = null)
        {
            if (!DiagnosticsActive) return;
            m_OmittedStops++;
            if (m_FirstIssue == null && position.HasValue && math.all(math.isfinite(position.Value)))
                m_IssuePosition = position;
            m_FirstIssue ??= $"stop|{route.Index}|{ordinal}";
            if (m_OmittedStops <= 8) StatusLogger.Write($"[State: restore-skip, Operation: {m_Operation}, Route: {route}, Stop: {ordinal}]");
        }

        private static bool Live(EntityManager em, Entity e) => e != Entity.Null && em.Exists(e) &&
            !em.HasComponent<Deleted>(e) && !em.HasComponent<Temp>(e);

        private string CheckTarget(EntityManager em, Request r)
        {
            Entity e = r.Candidate;
            if (r.Ambiguous) return "ambiguous";
            if (!Live(em, e) || !em.HasComponent<PrefabRef>(e) ||
                em.GetComponentData<PrefabRef>(e).m_Prefab != r.Prefab) return "identity";
            if (!r.IsRoute && (!r.IsArea || em.HasComponent<PseudoRandomSeed>(e)) &&
                (!em.HasComponent<PseudoRandomSeed>(e) ||
                    unchecked((ushort)em.GetComponentData<PseudoRandomSeed>(e).m_Seed) != r.Seed)) return "identity";
            if (r.Waypoints != null)
                return em.HasComponent<Owner>(e) ? "owner" : CheckStops(em, e, r);
            if (!MatchesGeometry(em, e, r)) return "identity";
            Entity owner = em.HasComponent<Owner>(e) ? em.GetComponentData<Owner>(e).m_Owner : Entity.Null;
            if (owner != r.Owner || (owner != Entity.Null && !Live(em, owner))) return "owner";
            if (r.Attached != Entity.Null && (!Live(em, r.Attached) || !em.HasComponent<Attached>(e) ||
                em.GetComponentData<Attached>(e).m_Parent != r.Attached)) return "owner";
            if (r.Building && !em.HasComponent<Game.Buildings.Building>(e)) return "identity";
            if (r.Road != Entity.Null)
            {
                Entity edge = em.GetComponentData<Game.Buildings.Building>(e).m_RoadEdge;
                if (!Live(em, edge) || !em.HasComponent<Edge>(edge) ||
                    edge != Resolve(em, r.Road, r.RoadPrefab) ||
                    (r.RoadPrefab != Entity.Null && (!em.HasComponent<PrefabRef>(edge) ||
                        em.GetComponentData<PrefabRef>(edge).m_Prefab != r.RoadPrefab))) return "entrance";
            }
            if (r.Course.HasValue)
            {
                Edge edge = em.GetComponentData<Edge>(e);
                if (!ConnectedAt(em, e, edge.m_Start) || !ConnectedAt(em, e, edge.m_End)) return "junction";
            }
            return null;
        }

        private static bool ConnectedAt(EntityManager em, Entity road, Entity node)
        {
            if (!Live(em, node) || !em.HasComponent<Game.Net.Node>(node) || !em.HasBuffer<ConnectedEdge>(node)) return false;
            var edges = em.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
                if (edges[i].m_Edge == road) return true;
            return false;
        }

        private static string CheckStops(EntityManager em, Entity route, Request r)
        {
            if (!em.HasComponent<Route>(route) || !em.HasBuffer<RouteWaypoint>(route)) return "identity";
            var stops = em.GetBuffer<RouteWaypoint>(route, true);
            for (int i = 0; i < r.Waypoints.Length; i++)
            {
                r.Stop = i + 1;
                if (i >= stops.Length) return "stop";
                Entity wp = stops[i].m_Waypoint;
                RouteWaypointSnapshot expected = r.Waypoints[i];
                if (!Live(em, wp) || !em.HasComponent<Game.Routes.Position>(wp) ||
                    !Near(em.GetComponentData<Game.Routes.Position>(wp).m_Position, expected.Position, 0.5f) ||
                    !em.HasComponent<Owner>(wp) || em.GetComponentData<Owner>(wp).m_Owner != route) return "stop";
                Entity connection = em.HasComponent<Game.Routes.Connected>(wp)
                    ? em.GetComponentData<Game.Routes.Connected>(wp).m_Connected : Entity.Null;
                if (connection != expected.ConnectedEntity || (connection != Entity.Null &&
                    (!Live(em, connection) || (expected.ConnectedPrefab != Entity.Null &&
                        (!em.HasComponent<PrefabRef>(connection) ||
                         em.GetComponentData<PrefabRef>(connection).m_Prefab != expected.ConnectedPrefab))))) return "stop";
            }
            r.Stop = r.Waypoints.Length + 1;
            return stops.Length == r.Waypoints.Length ? null : "stop";
        }

        private void Report(Request r, string issue)
        {
            if (!DiagnosticsActive) return;
            if (issue == null) { m_Found++; return; }
            m_Unconfirmed++;
            if (m_FirstIssue == null)
            {
                float3 at = r.Position;
                if (r.Course.HasValue)
                {
                    var curve = r.Course.Value;
                    at = (curve.a + 3f * curve.b + 3f * curve.c + curve.d) * 0.125f;
                }
                else if (r.Waypoints != null && r.Stop > 0 && r.Stop <= r.Waypoints.Length)
                    at = r.Waypoints[r.Stop - 1].Position;
                if (math.all(math.isfinite(at))) m_IssuePosition = at;
            }
            m_FirstIssue ??= $"{issue}|{r.Original.Index}|{r.Stop}";
            if (m_Unconfirmed <= 8)
                StatusLogger.Write($"[State: restore-review, Operation: {m_Operation}, Original: {r.Original}, Reason: {issue}, Stop: {r.Stop}]");
        }
    }
}
