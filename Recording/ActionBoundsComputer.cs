using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Areas;
using Game.Net;
using Game.Objects;
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;
using NetNode = Game.Net.Node;

namespace UndoLastAction
{
    internal sealed partial class SnapshotReplay
    {
        internal static void CollectDetachedSnapshotPositions(DetachedSnapshot wrap, List<float3> dst)
        {
            if (dst == null || wrap?.RawSnapshot is not UndoSnapshot snap)
            {
                return;
            }

            for (int i = 0; i < snap.Buildings.Count; i++)
            {
                AddIfFinite(dst, snap.Buildings[i].Position);
            }
            for (int i = 0; i < snap.Nets.Count; i++)
            {
                UndoNetRecord n = snap.Nets[i];
                AddIfFinite(dst, n.StartPos);
                if (!n.IsNodeOnly)
                {
                    AddIfFinite(dst, n.EndPos);
                    AddIfFinite(dst, MathUtils.Position(n.Curve, 0.5f));
                }
            }
            for (int i = 0; i < snap.Areas.Count; i++)
            {
                Game.Areas.Node[] nodes = snap.Areas[i].Nodes;
                if (nodes == null) continue;
                for (int k = 0; k < nodes.Length; k++)
                {
                    AddIfFinite(dst, nodes[k].m_Position);
                }
            }
            for (int i = 0; i < snap.Objects.Count; i++)
            {
                AddIfFinite(dst, snap.Objects[i].Position);
            }
        }

        private static void AddIfFinite(List<float3> dst, float3 pos)
        {
            if (math.all(math.isfinite(pos)))
            {
                dst.Add(pos);
            }
        }
    }

    internal sealed partial class GlobalUndoManager
    {
        private static void CollectLiveEntityPositionsForBounds(
            EntityManager em,
            GlobalUndoTransaction tx,
            List<Entity> createdList)
        {
            if (tx == null) return;
            tx.PendingCapturedPositions ??= new List<float3>(16);

            if (createdList != null)
            {
                for (int i = 0; i < createdList.Count; i++)
                {
                    Entity e = createdList[i];
                    if (!tx.CreatedEntitySet.Contains(e)) continue;
                    TryAppendEntityPosition(em, e, tx.PendingCapturedPositions);
                }
            }

            if (tx.ZoneChanges.Count > 0)
            {
                foreach (var kv in tx.ZoneChanges)
                {
                    TryAppendEntityPosition(em, kv.Key, tx.PendingCapturedPositions);
                }
            }
        }

        private static void TryAppendEntityPosition(EntityManager em, Entity entity, List<float3> dst)
        {
            if (entity == Entity.Null || !em.Exists(entity)) return;
            if (em.HasComponent<Game.Objects.Transform>(entity))
            {
                float3 p = em.GetComponentData<Game.Objects.Transform>(entity).m_Position;
                if (math.all(math.isfinite(p))) dst.Add(p);
                return;
            }
            if (em.HasComponent<Curve>(entity))
            {
                Bezier4x3 b = em.GetComponentData<Curve>(entity).m_Bezier;
                if (math.all(math.isfinite(b.a))) dst.Add(b.a);
                if (math.all(math.isfinite(b.d))) dst.Add(b.d);
                float3 mid = MathUtils.Position(b, 0.5f);
                if (math.all(math.isfinite(mid))) dst.Add(mid);
                return;
            }
            if (em.HasComponent<NetNode>(entity))
            {
                float3 p = em.GetComponentData<NetNode>(entity).m_Position;
                if (math.all(math.isfinite(p))) dst.Add(p);
                return;
            }
            if (em.HasComponent<Block>(entity))
            {
                float3 p = em.GetComponentData<Block>(entity).m_Position;
                if (math.all(math.isfinite(p))) dst.Add(p);
                return;
            }
            if (em.HasBuffer<Game.Areas.Node>(entity))
            {
                DynamicBuffer<Game.Areas.Node> nodes = em.GetBuffer<Game.Areas.Node>(entity, isReadOnly: true);
                for (int i = 0; i < nodes.Length; i++)
                {
                    float3 p = nodes[i].m_Position;
                    if (math.all(math.isfinite(p))) dst.Add(p);
                }
            }
        }

        internal static ActionBounds ComputeTransactionBounds(GlobalUndoTransaction tx)
        {
            if (tx == null) return default;

            var points = new List<float3>(32);
            if (tx.PendingCapturedPositions != null && tx.PendingCapturedPositions.Count > 0)
            {
                points.AddRange(tx.PendingCapturedPositions);
            }

            if (tx.DeletedSnapshot != null)
            {
                SnapshotReplay.CollectDetachedSnapshotPositions(tx.DeletedSnapshot, points);
            }

            foreach (var kv in tx.InPlaceNetPatches)
            {
                InPlaceNetRecord rec = kv.Value;
                if (rec.HasCurve)
                {
                    AddFinitePoint(points, rec.Curve.a);
                    AddFinitePoint(points, rec.Curve.d);
                    AddFinitePoint(points, MathUtils.Position(rec.Curve, 0.5f));
                }
                else if (rec.IsNode)
                {
                    AddFinitePoint(points, rec.NodePosition);
                }
            }

            foreach (var kv in tx.RelocatePatches)
            {
                InPlaceObjectRelocateRecord rec = kv.Value;
                AddFinitePoint(points, rec.TargetPosition);
                AddFinitePoint(points, rec.ExpectedPosition);
            }

            for (int i = 0; i < tx.AreaDistrictChanges.Count; i++)
            {
                AreaDistrictChangeRecord rec = tx.AreaDistrictChanges[i];
                Game.Areas.Node[] nodes = rec.TargetNodes ?? rec.ExpectedNodes;
                if (nodes == null) continue;
                for (int n = 0; n < nodes.Length; n++)
                {
                    AddFinitePoint(points, nodes[n].m_Position);
                }
            }

            for (int i = 0; i < tx.RouteChanges.Count; i++)
            {
                RouteChangeRecord rec = tx.RouteChanges[i];
                RouteWaypointSnapshot[] wps = rec.TargetWaypoints ?? rec.ExpectedWaypoints;
                if (wps == null) continue;
                for (int w = 0; w < wps.Length; w++)
                {
                    AddFinitePoint(points, wps[w].Position);
                }
            }

            return ComputeBoundsFromPoints(points, tx);
        }

        private static ActionBounds ComputeBoundsFromPoints(List<float3> points, GlobalUndoTransaction tx)
        {
            bool hasBounds = false;
            float3 min = new float3(float.MaxValue);
            float3 max = new float3(float.MinValue);

            for (int i = 0; i < points.Count; i++)
            {
                float3 p = points[i];
                if (!hasBounds)
                {
                    min = p;
                    max = p;
                    hasBounds = true;
                }
                else
                {
                    min = math.min(min, p);
                    max = math.max(max, p);
                }
            }

            if (tx?.TerrainPatch != null && tx.TerrainPatch.HasBounds)
            {
                float y = hasBounds ? (min.y + max.y) * 0.5f : 0f;
                float3 tMin = new float3(tx.TerrainPatch.BoundsMinX, y, tx.TerrainPatch.BoundsMinZ);
                float3 tMax = new float3(tx.TerrainPatch.BoundsMaxX, y, tx.TerrainPatch.BoundsMaxZ);
                if (math.all(math.isfinite(tMin)) && math.all(math.isfinite(tMax)))
                {
                    if (!hasBounds)
                    {
                        min = tMin;
                        max = tMax;
                        hasBounds = true;
                    }
                    else
                    {
                        min = math.min(min, tMin);
                        max = math.max(max, tMax);
                    }
                    points.Add((tMin + tMax) * 0.5f);
                }
            }

            if (!hasBounds)
            {
                return default;
            }

            float3 focus = (min + max) * 0.5f;
            float3[] samples = DownsamplePoints(points, ActionBounds.MaxSamplePoints);

            return new ActionBounds
            {
                HasBounds = true,
                Min = min,
                Max = max,
                FocusPoint = focus,
                SamplePoints = samples,
            };
        }

        private static void AddFinitePoint(List<float3> dst, float3 p)
        {
            if (math.all(math.isfinite(p)))
            {
                dst.Add(p);
            }
        }

        private static float3[] DownsamplePoints(List<float3> points, int maxCount)
        {
            if (points == null || points.Count == 0 || maxCount <= 0)
            {
                return Array.Empty<float3>();
            }
            if (points.Count <= maxCount)
            {
                return points.ToArray();
            }

            var result = new float3[maxCount];
            double step = (double)(points.Count - 1) / (maxCount - 1);
            for (int i = 0; i < maxCount; i++)
            {
                int idx = (int)Math.Round(i * step);
                if (idx >= points.Count) idx = points.Count - 1;
                result[i] = points[idx];
            }
            return result;
        }
    }
}
