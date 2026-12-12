using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;

namespace UndoLastAction
{
    // Compare full entity identities and prefabs. ConnectedEdge ordering can change between frames.
    internal sealed class FacilityLayout
    {
        private readonly Dictionary<Entity, (Entity prefab, Entity start, Entity end)> m_Edges = new();
        private readonly Dictionary<Entity, Entity> m_Nodes = new();

        internal static FacilityLayout Read(EntityManager em, Entity target)
        {
            var layout = new FacilityLayout();
            if (em.HasComponent<Edge>(target))
            {
                Edge edge = em.GetComponentData<Edge>(target);
                if (!layout.AddNode(em, edge.m_Start, target) || !layout.AddNode(em, edge.m_End, target)) return null;
            }
            else if (!layout.AddNode(em, target)) return null;
            return layout;
        }

        private bool AddNode(EntityManager em, Entity node, Entity required = default)
        {
            if (!Live(em, node) || !em.HasComponent<Node>(node) || !em.HasBuffer<ConnectedEdge>(node)) return false;
            m_Nodes[node] = em.GetComponentData<PrefabRef>(node).m_Prefab;
            var adjacent = em.GetBuffer<ConnectedEdge>(node, true);
            if (adjacent.Length == 0) return false;
            bool found = required == Entity.Null;
            for (int i = 0; i < adjacent.Length; i++)
            {
                Entity id = adjacent[i].m_Edge;
                if (id == required) found = true;
                if (!Live(em, id) || !em.HasComponent<Edge>(id)) return false;
                var edge = em.GetComponentData<Edge>(id);
                if (edge.m_Start != node && edge.m_End != node) return false;
                m_Edges[id] = (em.GetComponentData<PrefabRef>(id).m_Prefab, edge.m_Start, edge.m_End);
            }
            return found;
        }

        private static bool Live(EntityManager em, Entity id) =>
            id != Entity.Null && em.Exists(id) && !em.HasComponent<Deleted>(id) &&
            !em.HasComponent<Temp>(id) && em.HasComponent<PrefabRef>(id);

        internal bool Matches(FacilityLayout other)
        {
            if (other == null || m_Nodes.Count != other.m_Nodes.Count || m_Edges.Count != other.m_Edges.Count) return false;
            foreach (var node in m_Nodes)
                if (!other.m_Nodes.TryGetValue(node.Key, out Entity prefab) || node.Value != prefab) return false;
            foreach (var edge in m_Edges)
                if (!other.m_Edges.TryGetValue(edge.Key, out var state) || !edge.Value.Equals(state)) return false;
            return true;
        }
    }
}
