using System;
using System.Collections.Generic;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        internal bool RecordFacilities(EntityManager em, string group, IReadOnlyDictionary<Entity, Upgraded> edits)
        {
            if (string.IsNullOrEmpty(group) || edits == null || edits.Count == 0 || HasActiveUndo) return false;
            FlushOpenStroke();
            var tx = m_History.Peek();
            bool append = tx != null && tx.FacilityGroup == group;
            if (!append)
                tx = new GlobalUndoTransaction
                {
                    StepId = m_NextStepId++,
                    FacilityGroup = group,
                    Kind = GlobalUndoActionKind.UpgradeReplace,
                    SourceToolId = "BulkDelete Road Facilities",
                    HasSemanticUpgradeOrReplace = true,
                    CreatedUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                };

            // Validate the complete batch before adding anything to a previous step.
            var staged = new List<(InPlaceNetRecord before, InPlaceNetExpectedState expected)>(edits.Count);
            foreach (var item in edits)
            {
                var e = item.Key;
                if (tx.InPlaceNetPatches.ContainsKey(e) || !TryBuildNetRecord(em, e, out var before) ||
                    before.HasOwner || IsHardProtected(em, e) || !IsAlivePermanent(em, before.Prefab) ||
                    !ValidFacilityChange(before, item.Value.m_Flags)) return false;
                var layout = FacilityLayout.Read(em, e);
                if (layout == null) return false;
                var after = before;
                after.HasUpgraded = true;
                after.UpgradedFlags = item.Value.m_Flags;
                staged.Add((before, new InPlaceNetExpectedState
                {
                    EntityState = after, Facility = layout,
                    Neighbors = before.IsNode ? ReadLiveNeighborEdges(em, e) : null,
                }));
            }
            foreach (var entry in staged)
            {
                tx.InPlaceNetPatches.Add(entry.before.Entity, entry.before);
                tx.InPlaceNetExpected.Add(entry.before.Entity, entry.expected);
            }
            if (!append) PushTransactionInternal(tx);
            else
            {
                // Avoid rescanning every earlier batch to refresh the history preview.
                var points = new List<float3>(tx.Bounds.SamplePoints ?? Array.Empty<float3>());
                if (tx.Bounds.HasBounds)
                {
                    points.Add(tx.Bounds.Min);
                    points.Add(tx.Bounds.Max);
                }
                foreach (var entry in staged)
                {
                    var target = entry.before;
                    if (target.IsNode) AddFinitePoint(points, target.NodePosition);
                    if (target.HasCurve)
                    {
                        AddFinitePoint(points, target.Curve.a);
                        AddFinitePoint(points, target.Curve.d);
                        AddFinitePoint(points, Colossal.Mathematics.MathUtils.Position(target.Curve, 0.5f));
                    }
                }
                tx.Bounds = ComputeBoundsFromPoints(points, null);
                MarkHistoryChanged();
            }
            return true;
        }

        private static bool ValidFacilityChange(InPlaceNetRecord before, CompositionFlags after)
        {
            var original = before.UpgradedFlags;
            if (original.Equals(after)) return false;
            if (before.IsNode)
                return after.m_General == ((original.m_General & ~CompositionFlags.General.TrafficLights) |
                    CompositionFlags.General.RemoveTrafficLights) && after.m_Left == original.m_Left && after.m_Right == original.m_Right;

            static bool ValidSide(CompositionFlags.Side old, CompositionFlags.Side next) =>
                old == next || next == ((old & ~CompositionFlags.Side.AddCrosswalk) | CompositionFlags.Side.RemoveCrosswalk);
            return before.HasEdge && original.m_General == after.m_General &&
                ValidSide(original.m_Left, after.m_Left) && ValidSide(original.m_Right, after.m_Right);
        }
    }
}
