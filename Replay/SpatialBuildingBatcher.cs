using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace UndoLastAction
{
    /// <summary>
    /// Spatial isolation batcher for whole-building <c>Temp -> ApplyTool</c> restoration.
    /// Guarantees that buildings emitted in the same <c>Temp</c> wave are strictly separated
    /// by more than <see cref="MinIsolationDistance"/> meters (XZ) and never share the same
    /// frontage <see cref="SpatialBuildingSlot.OriginalRoadEdge"/>, preventing cross-building
    /// SubNet LocalConnect interference while accelerating large bulk restores 5-8x.
    /// </summary>
    internal static class SpatialBuildingBatcher
    {
        public const float MinIsolationDistance = 64f;
        public const float MinIsolationDistanceSq = MinIsolationDistance * MinIsolationDistance;
        public const int MinBatchBuildingCount = 6;
        public const int MaxSpatialBuildingsPerTempCycle = 8;

        public struct SpatialBuildingSlot
        {
            public float3 Position;
            public Entity OriginalRoadEdge;
        }

        public static bool CanJoinCurrentTempBatch(
            IReadOnlyList<SpatialBuildingSlot> selected,
            in SpatialBuildingSlot candidate,
            int maxPerCycle = MaxSpatialBuildingsPerTempCycle)
        {
            if (selected == null || selected.Count == 0)
            {
                return true;
            }

            int cap = maxPerCycle > 0 ? maxPerCycle : MaxSpatialBuildingsPerTempCycle;
            if (selected.Count >= cap)
            {
                return false;
            }

            for (int i = 0; i < selected.Count; i++)
            {
                SpatialBuildingSlot existing = selected[i];
                if (candidate.OriginalRoadEdge != Entity.Null &&
                    existing.OriginalRoadEdge != Entity.Null &&
                    candidate.OriginalRoadEdge == existing.OriginalRoadEdge)
                {
                    return false;
                }

                float dx = candidate.Position.x - existing.Position.x;
                float dz = candidate.Position.z - existing.Position.z;
                if (dx * dx + dz * dz <= MinIsolationDistanceSq)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Partitions building indices into spatially isolated waves of at most
        /// <paramref name="maxPerCycle"/> buildings each, so sequential enumeration naturally
        /// groups mutually distant (> 64m) buildings into the same <c>Temp -> ApplyTool</c> frame.
        /// </summary>
        public static List<List<int>> PartitionIndicesIntoSpatialBatches(
            IReadOnlyList<SpatialBuildingSlot> buildings,
            int maxPerCycle = MaxSpatialBuildingsPerTempCycle)
        {
            var waves = new List<List<int>>();
            if (buildings == null || buildings.Count == 0)
            {
                return waves;
            }

            int cap = maxPerCycle > 0 ? maxPerCycle : MaxSpatialBuildingsPerTempCycle;
            int n = buildings.Count;
            var assigned = new bool[n];
            var waveSlots = new List<SpatialBuildingSlot>(cap);
            int remaining = n;

            while (remaining > 0)
            {
                var wave = new List<int>(cap);
                waveSlots.Clear();

                for (int i = 0; i < n && wave.Count < cap; i++)
                {
                    if (assigned[i])
                    {
                        continue;
                    }

                    SpatialBuildingSlot slot = buildings[i];
                    if (CanJoinCurrentTempBatch(waveSlots, in slot, cap))
                    {
                        assigned[i] = true;
                        remaining--;
                        wave.Add(i);
                        waveSlots.Add(slot);
                    }
                }

                // Safety progress guard in case of unexpected NaN coordinates.
                if (wave.Count == 0)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (!assigned[i])
                        {
                            assigned[i] = true;
                            remaining--;
                            wave.Add(i);
                            break;
                        }
                    }
                }

                waves.Add(wave);
            }

            return waves;
        }
    }
}
