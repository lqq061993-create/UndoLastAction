using System;

namespace UndoLastAction
{
    internal sealed class UndoBatchPolicy
    {
        private const int MaxScale = 8;
        private int m_StableBatches;
        private bool m_SlowFrame;
        private int m_HealthyBatches;

        public UndoBatchPolicy(int totalItems = 0)
        {
            // Large bulk restores start at a higher scale so thousands of entities finish in seconds
            // rather than minutes, while small undos keep Scale = 1 for single-road warm-up batches.
            Scale = totalItems >= 32 ? 4 : 1;
        }

        public int Scale { get; private set; } = 1;
        public int SimpleLimit => Scale * 16;
        public int BuildingLimit => Scale == 1 ? 2 : Scale * 2;
        public int NetworkLimit => Scale == 1 ? 1 : Scale * 3;
        public int FrameGap { get; private set; } = 1;

        public void ObserveFrame(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return;
            // Only throttle on genuine heavy frame stalls (>150ms / <6.6 FPS); large CS2 cities routinely
            // run at 15-30 FPS (33-66ms), which previously pinned Scale = 1 and FrameGap = 2 permanently.
            if (seconds > 0.15)
            {
                if (m_SlowFrame) return;
                m_SlowFrame = true;
                Scale = Math.Max(1, Scale / 2);
                FrameGap = 2;
                m_StableBatches = 0;
                m_HealthyBatches = 0;
            }
        }

        public void FinishBatch(double elapsedMs, bool saturated, bool waiting)
        {
            if (elapsedMs >= 6.0)
            {
                Scale = Math.Max(1, Scale / 2);
                FrameGap = 2;
                m_StableBatches = 0;
                m_HealthyBatches = 0;
            }
            else if (!m_SlowFrame && !waiting && saturated && elapsedMs < 3.5)
            {
                if (++m_StableBatches >= 3)
                {
                    Scale = Math.Min(MaxScale, Scale + 1);
                    FrameGap = 1;
                    m_StableBatches = 0;
                }
            }
            else m_StableBatches = 0;

            if (!m_SlowFrame && !waiting && elapsedMs < 3.5)
            {
                if (++m_HealthyBatches >= 2) FrameGap = 1;
            }
            else m_HealthyBatches = 0;
            m_SlowFrame = false;
        }
    }
}
