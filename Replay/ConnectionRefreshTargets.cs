using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using NetSubLane = Game.Net.SubLane;
using ObjElevation = Game.Objects.Elevation;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal readonly struct UndoBuildingRefreshTarget
    {
        public readonly Entity Prefab;
        public readonly float3 Position;
        public readonly quaternion Rotation;
        public readonly string OperationId;
        public readonly Entity OriginalRoadEdge;
        public readonly bool RestoredViaTempApply;

        public UndoBuildingRefreshTarget(Entity prefab, float3 position, quaternion rotation, string operationId, Entity originalRoadEdge, bool restoredViaTempApply = false)
        {
            Prefab = prefab;
            Position = position;
            Rotation = rotation;
            OperationId = operationId;
            OriginalRoadEdge = originalRoadEdge;
            RestoredViaTempApply = restoredViaTempApply;
        }

        public bool Matches(Entity prefab, float3 position, quaternion rotation)
        {
            return prefab == Prefab &&
                   math.distancesq(position.xz, Position.xz) <= 4f &&
                   math.abs(position.y - Position.y) <= 2.5f &&
                   math.abs(math.dot(rotation.value, Rotation.value)) >= 0.99f;
        }

        public bool ExpectsRoad(EntityManager em)
        {
            return OriginalRoadEdge != Entity.Null ||
                   (em.Exists(Prefab) && em.HasComponent<BuildingData>(Prefab) &&
                    (em.GetComponentData<BuildingData>(Prefab).m_Flags & Game.Prefabs.BuildingFlags.RequireRoad) != 0);
        }
    }

    internal readonly struct UndoNetRefreshTarget
    {
        public const float HorizontalTolerance = 2.5f;
        private const float HeightTolerance = 2f;

        public readonly Entity Prefab;
        public readonly Bezier4x3 Curve;

        public UndoNetRefreshTarget(Entity prefab, Bezier4x3 curve)
        {
            Prefab = prefab;
            Curve = curve;
        }

        // The game may split a submitted course into multiple live edges, or join it to a neighbor.
        internal bool Matches(Entity prefab, Bezier4x3 liveCurve)
        {
            return prefab == Prefab &&
                   (FollowsCurve(liveCurve, Curve) || FollowsCurve(Curve, liveCurve));
        }

        private static bool FollowsCurve(Bezier4x3 candidate, Bezier4x3 reference)
        {
            // Interior samples avoid the shared ends of neighboring segments and reject crossings.
            return IsNearCurve(MathUtils.Position(candidate, 0.5f), reference) &&
                   IsNearCurve(MathUtils.Position(candidate, 0.2f), reference) &&
                   IsNearCurve(MathUtils.Position(candidate, 0.8f), reference);
        }

        private static bool IsNearCurve(float3 point, Bezier4x3 curve)
        {
            float distance = MathUtils.Distance(curve.xz, point.xz, out float t);
            return distance <= HorizontalTolerance &&
                   math.abs(MathUtils.Position(curve, t).y - point.y) <= HeightTolerance;
        }
    }


}
