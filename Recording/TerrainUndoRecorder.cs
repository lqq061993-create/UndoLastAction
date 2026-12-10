using System;
using Colossal.Mathematics;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private const int TerrainDirtyPadPixels = 4;

        /// <summary>
        /// Captures pre-brush 64x64 heightmap tiles (First-Write-Wins) synchronously before
        /// <see cref="ApplyBrushesSystem"/> mutates the GPU heightmap.
        /// </summary>
        private static void CaptureTerrainBrushPreApply(
            EntityManager em,
            EntityQuery brushTempQuery,
            TerrainSystem terrainSystem,
            GlobalUndoTransaction tx)
        {
            if (terrainSystem == null || tx == null || brushTempQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            bool hasHeightBrush = false;
            Bounds2 combinedBounds = default;

            using (NativeArray<Entity> entities = brushTempQuery.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity entity = entities[i];
                    if (!em.Exists(entity) || !em.HasComponent<Game.Tools.Brush>(entity))
                    {
                        continue;
                    }

                    if (em.HasComponent<Temp>(entity) &&
                        (em.GetComponentData<Temp>(entity).m_Flags & TempFlags.Cancel) != 0)
                    {
                        continue;
                    }

                    Game.Tools.Brush brush = em.GetComponentData<Game.Tools.Brush>(entity);
                    if (brush.m_Tool == Entity.Null || !em.Exists(brush.m_Tool) ||
                        !em.HasComponent<TerraformingData>(brush.m_Tool))
                    {
                        continue;
                    }

                    TerraformingData tf = em.GetComponentData<TerraformingData>(brush.m_Tool);
                    if (tf.m_Target != TerraformingTarget.Height)
                    {
                        continue;
                    }

                    // Matches ApplyBrushesSystem.ApplyHeight: negative strength on Level/Slope only samples height.
                    if ((tf.m_Type == TerraformingType.Level || tf.m_Type == TerraformingType.Slope) &&
                        brush.m_Strength < 0f)
                    {
                        continue;
                    }

                    if (brush.m_Size <= 0f || !math.all(math.isfinite(brush.m_Position)))
                    {
                        continue;
                    }

                    Bounds2 b = ToolUtils.GetBounds(brush);
                    if (!math.all(math.isfinite(b.min)) || !math.all(math.isfinite(b.max)))
                    {
                        continue;
                    }

                    if (!hasHeightBrush)
                    {
                        combinedBounds = b;
                        hasHeightBrush = true;
                    }
                    else
                    {
                        combinedBounds.min = math.min(combinedBounds.min, b.min);
                        combinedBounds.max = math.max(combinedBounds.max, b.max);
                    }
                }
            }

            if (!hasHeightBrush)
            {
                return;
            }

            bool readerAcquired = false;
            try
            {
                // waitForPending ensures any GPU readback from a prior brush frame has completed
                // before we sample pre-stroke heights for newly touched tiles.
                TerrainHeightData hData = terrainSystem.GetHeightData(waitForPending: true);
                readerAcquired = true;
                if (!hData.isCreated || hData.resolution.x <= 2 || hData.resolution.z <= 2)
                {
                    return;
                }

                int resX = hData.resolution.x;
                int resZ = hData.resolution.z;
                if (hData.heights.Length < resX * resZ)
                {
                    return;
                }

                if (!TerrainTileLogic.ComputeDirtyPixelAndTileRange(
                        combinedBounds.min.x,
                        combinedBounds.min.y,
                        combinedBounds.max.x,
                        combinedBounds.max.y,
                        hData.offset.x,
                        hData.offset.z,
                        hData.scale.x,
                        hData.scale.z,
                        resX,
                        resZ,
                        TerrainDirtyPadPixels,
                        out int px0,
                        out int px1,
                        out int pz0,
                        out int pz1,
                        out int minTx,
                        out int maxTx,
                        out int minTz,
                        out int maxTz))
                {
                    return;
                }

                if (tx.TerrainPatch == null ||
                    tx.TerrainPatch.ResolutionX != resX ||
                    tx.TerrainPatch.ResolutionZ != resZ)
                {
                    tx.TerrainPatch = new TerrainPatchData(resX, resZ);
                }

                tx.TerrainPatch.ExpandWorldBounds(
                    combinedBounds.min.x,
                    combinedBounds.min.y,
                    combinedBounds.max.x,
                    combinedBounds.max.y);

                NativeArray<ushort> liveHeights = hData.heights;
                for (int tz = minTz; tz <= maxTz; tz++)
                {
                    for (int txIdx = minTx; txIdx <= maxTx; txIdx++)
                    {
                        var key = new TerrainTileKey(txIdx, tz);
                        tx.TerrainPatch.TryCaptureSubRectFromSampler(
                            key,
                            px0,
                            px1,
                            pz0,
                            pz1,
                            (px, pz) => liveHeights[pz * resX + px],
                            TerrainTileLogic.DefaultMemoryBudgetBytes);
                    }
                }
            }
            finally
            {
                if (readerAcquired)
                {
                    terrainSystem.AddCPUHeightReader(default(JobHandle));
                }
            }
        }
    }
}
