using Colossal.Mathematics;
using Game;
using Game.Rendering;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace UndoLastAction
{
    /// <summary>
    /// Renders an optional world-space bounds preview when hovering a step in the undo history panel.
    /// Off by default (<see cref="Settings.EnableHistoryPreviewOverlay"/> == false); exits immediately
    /// before touching <see cref="OverlayRenderSystem"/> when disabled or when no step is hovered.
    /// </summary>
    public sealed class UndoPreviewOverlaySystem : GameSystemBase
    {
        private OverlayRenderSystem m_Overlay;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
        }

        protected override void OnUpdate()
        {
            if (Mod.Settings == null || !Mod.Settings.EnableHistoryPreviewOverlay)
            {
                return;
            }

            UndoReplaySystem replay = Mod.Replay;
            if (replay == null || !replay.CanUse || replay.HoveredStepId <= 0)
            {
                return;
            }

            if (!replay.History.TryGetStepBounds(replay.HoveredStepId, out GlobalUndoActionKind kind, out ActionBounds bounds) ||
                !bounds.HasBounds)
            {
                return;
            }

            if (m_Overlay == null)
            {
                return;
            }

            OverlayRenderSystem.Buffer buffer = m_Overlay.GetBuffer(out JobHandle deps);
            deps.Complete();

            Color accent = GetKindColor(kind);
            Color fill = new Color(accent.r, accent.g, accent.b, 0.18f);

            float halfMin = 6f;
            float cx = (bounds.Min.x + bounds.Max.x) * 0.5f;
            float cz = (bounds.Min.z + bounds.Max.z) * 0.5f;
            float halfX = math.max(halfMin, (bounds.Max.x - bounds.Min.x) * 0.5f + 2f);
            float halfZ = math.max(halfMin, (bounds.Max.z - bounds.Min.z) * 0.5f + 2f);
            float y = bounds.FocusPoint.y;

            float3 p00 = new float3(cx - halfX, y, cz - halfZ);
            float3 p10 = new float3(cx + halfX, y, cz - halfZ);
            float3 p11 = new float3(cx + halfX, y, cz + halfZ);
            float3 p01 = new float3(cx - halfX, y, cz + halfZ);

            float span = math.max(halfX, halfZ) * 2f;
            float lineWidth = math.clamp(span * 0.015f, 0.8f, 4.5f);
            float dashLen = math.clamp(span * 0.06f, 2.5f, 16f);
            float gapLen = dashLen * 0.5f;
            const OverlayRenderSystem.StyleFlags projected = OverlayRenderSystem.StyleFlags.Projected;

            buffer.DrawDashedLine(accent, accent, 0f, projected, new Line3.Segment(p00, p10), lineWidth, dashLen, gapLen);
            buffer.DrawDashedLine(accent, accent, 0f, projected, new Line3.Segment(p10, p11), lineWidth, dashLen, gapLen);
            buffer.DrawDashedLine(accent, accent, 0f, projected, new Line3.Segment(p11, p01), lineWidth, dashLen, gapLen);
            buffer.DrawDashedLine(accent, accent, 0f, projected, new Line3.Segment(p01, p00), lineWidth, dashLen, gapLen);

            float centerDiameter = math.clamp(span * 0.08f, 4f, 18f);
            buffer.DrawCircle(accent, fill, lineWidth * 0.6f, projected, new float2(0f, 1f), bounds.FocusPoint, centerDiameter);

            if (bounds.SamplePoints != null && bounds.SamplePoints.Length > 1)
            {
                float dotDiameter = math.clamp(lineWidth * 2.2f, 2.2f, 7f);
                Color dotColor = new Color(accent.r, accent.g, accent.b, 0.75f);
                int count = math.min(bounds.SamplePoints.Length, ActionBounds.MaxSamplePoints);
                for (int i = 0; i < count; i++)
                {
                    buffer.DrawCircle(dotColor, fill, 0.25f, projected, new float2(0f, 1f), bounds.SamplePoints[i], dotDiameter);
                }
            }

            m_Overlay.AddBufferWriter(default(JobHandle));
        }

        internal static Color GetKindColor(GlobalUndoActionKind kind)
        {
            switch (kind)
            {
                case GlobalUndoActionKind.Build:
                    return new Color(0.22f, 0.74f, 0.97f, 0.92f);
                case GlobalUndoActionKind.Bulldoze:
                case GlobalUndoActionKind.BulkDelete:
                    return new Color(0.97f, 0.44f, 0.44f, 0.92f);
                case GlobalUndoActionKind.UpgradeReplace:
                case GlobalUndoActionKind.ServiceUpgrade:
                case GlobalUndoActionKind.Relocate:
                    return new Color(0.98f, 0.57f, 0.24f, 0.92f);
                case GlobalUndoActionKind.Zone:
                case GlobalUndoActionKind.Terrain:
                case GlobalUndoActionKind.SurfaceArea:
                    return new Color(0.29f, 0.87f, 0.50f, 0.92f);
                case GlobalUndoActionKind.District:
                case GlobalUndoActionKind.Route:
                    return new Color(0.75f, 0.52f, 0.99f, 0.92f);
                default:
                    return new Color(0.18f, 0.83f, 0.75f, 0.92f);
            }
        }
    }
}
