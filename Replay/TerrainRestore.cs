using System.Collections.Generic;
using Colossal.Collections;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private struct TerrainOverlapCollector : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            public float MinX, MaxX, MinZ, MaxZ;
            public HashSet<Entity> Results;

            public bool Intersect(QuadTreeBoundsXZ bounds)
            {
                return bounds.m_Bounds.max.x >= MinX && bounds.m_Bounds.min.x <= MaxX &&
                       bounds.m_Bounds.max.z >= MinZ && bounds.m_Bounds.min.z <= MaxZ;
            }

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (Intersect(bounds) && item != Entity.Null)
                {
                    Results.Add(item);
                }
            }
        }

        /// <summary>
        /// Writes captured pre-stroke 64x64 heightmap tiles back into <see cref="TerrainSystem.heightmap"/>,
        /// triggers water/minmax/cascade/CPU-readback synchronization, and refreshes overlapping nets &amp; objects.
        /// </summary>
        private static void ExecuteTerrainRestorePhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            TerrainSystem terrainSystem,
            WaterSystem waterSystem,
            Game.Objects.SearchSystem objSearch,
            Game.Net.SearchSystem netSearch,
            TerrainPatchData patch,
            bool captureInverse,
            out TerrainPatchData inversePatch,
            out int restored,
            out int skipped)
        {
            restored = 0;
            skipped = 0;
            inversePatch = null;

            if (patch == null || patch.TileCount == 0 || terrainSystem == null || terrainSystem.heightmap == null)
            {
                skipped = patch != null ? patch.TileCount : 0;
                return;
            }

            List<TerrainCopyBatch> batches = null;
            TerrainPatchData sampledInverse = null;
            bool readerAcquired = false;
            try
            {
                TerrainHeightData hData = terrainSystem.GetHeightData(waitForPending: true);
                readerAcquired = true;
                if (!hData.isCreated ||
                    hData.resolution.x != patch.ResolutionX ||
                    hData.resolution.z != patch.ResolutionZ ||
                    hData.heights.Length < hData.resolution.x * hData.resolution.z)
                {
                    skipped = patch.TileCount;
                    return;
                }

                int resX = hData.resolution.x;
                NativeArray<ushort> liveHeights = hData.heights;
                if (captureInverse)
                {
                    sampledInverse = new TerrainPatchData(patch.ResolutionX, patch.ResolutionZ);
                    if (patch.HasBounds)
                    {
                        sampledInverse.ExpandWorldBounds(patch.BoundsMinX, patch.BoundsMinZ, patch.BoundsMaxX, patch.BoundsMaxZ);
                    }
                    foreach (var kv in patch.Tiles)
                    {
                        TerrainTileKey key = kv.Key;
                        TerrainTileSubRect sub = kv.Value;
                        int baseX = key.Tx * TerrainTileLogic.TileSize;
                        int baseZ = key.Tz * TerrainTileLogic.TileSize;
                        sampledInverse.TryCaptureSubRectFromSampler(
                            key,
                            baseX + sub.LocalMinX,
                            baseX + sub.LocalMinX + sub.Width - 1,
                            baseZ + sub.LocalMinZ,
                            baseZ + sub.LocalMinZ + sub.Height - 1,
                            (px, pz) => liveHeights[pz * resX + px],
                            TerrainTileLogic.DefaultMemoryBudgetBytes);
                    }
                    sampledInverse.Truncated = patch.Truncated;
                }
                batches = patch.BuildCopyBatches((px, pz) => liveHeights[pz * resX + px]);
            }
            finally
            {
                if (readerAcquired)
                {
                    terrainSystem.AddCPUHeightReader(default(JobHandle));
                }
            }

            if (batches == null || batches.Count == 0)
            {
                skipped = patch.TileCount;
                return;
            }

            Texture heightmap = terrainSystem.heightmap;
            int uploadedBatches = 0;
            for (int i = 0; i < batches.Count; i++)
            {
                TerrainCopyBatch batch = batches[i];
                if (batch.Width <= 0 || batch.Height <= 0 || batch.Pixels == null ||
                    batch.DstX < 0 || batch.DstY < 0 ||
                    batch.DstX + batch.Width > heightmap.width ||
                    batch.DstY + batch.Height > heightmap.height)
                {
                    continue;
                }

                Texture2D tempTex = null;
                try
                {
                    tempTex = new Texture2D(batch.Width, batch.Height, GraphicsFormat.R16_UNorm, TextureCreationFlags.None);
                    tempTex.SetPixelData(batch.Pixels, 0, 0);
                    tempTex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                    Graphics.CopyTexture(tempTex, 0, 0, 0, 0, batch.Width, batch.Height, heightmap, 0, 0, batch.DstX, batch.DstY);
                    uploadedBatches++;
                }
                finally
                {
                    if (tempTex != null)
                    {
                        UnityEngine.Object.Destroy(tempTex);
                    }
                }
            }

            if (uploadedBatches == 0)
            {
                skipped = patch.TileCount;
                return;
            }

            const float boundsPad = 8f;
            Bounds2 worldBounds = patch.HasBounds
                ? new Bounds2(
                    new float2(patch.BoundsMinX - boundsPad, patch.BoundsMinZ - boundsPad),
                    new float2(patch.BoundsMaxX + boundsPad, patch.BoundsMaxZ + boundsPad))
                : new Bounds2(new float2(-100f, -100f), new float2(100f, 100f));

            waterSystem?.TerrainWillChangeFromBrush(worldBounds);
            terrainSystem.UpdateMinMax(default(Game.Tools.Brush), worldBounds);
            Bounds2 areaCopy = worldBounds;
            terrainSystem.OnAreaChanged(in areaCopy);
            // TriggerAsyncChange guarantees CPU m_CPUHeights readback even when cascades are frozen or idle.
            terrainSystem.TriggerAsyncChange();

            if (patch.HasBounds)
            {
                MarkTerrainOverlapsUpdated(em, ecb, objSearch, netSearch, patch);
            }

            if (captureInverse && sampledInverse != null && sampledInverse.TileCount > 0)
            {
                inversePatch = sampledInverse;
            }
            restored = patch.TileCount;
        }

        private static void MarkTerrainOverlapsUpdated(
            EntityManager em,
            EntityCommandBuffer ecb,
            Game.Objects.SearchSystem objSearch,
            Game.Net.SearchSystem netSearch,
            TerrainPatchData patch)
        {
            var affected = new HashSet<Entity>();
            const float margin = 16f;
            float minX = patch.BoundsMinX - margin;
            float maxX = patch.BoundsMaxX + margin;
            float minZ = patch.BoundsMinZ - margin;
            float maxZ = patch.BoundsMaxZ + margin;

            if (netSearch != null)
            {
                bool acquired = false;
                try
                {
                    var tree = netSearch.GetNetSearchTree(true, out JobHandle deps);
                    acquired = true;
                    deps.Complete();
                    var iter = new TerrainOverlapCollector { MinX = minX, MaxX = maxX, MinZ = minZ, MaxZ = maxZ, Results = affected };
                    tree.Iterate(ref iter);
                }
                finally
                {
                    if (acquired) netSearch.AddNetSearchTreeReader(default(JobHandle));
                }
            }

            if (objSearch != null)
            {
                bool acquired = false;
                try
                {
                    var tree = objSearch.GetStaticSearchTree(true, out JobHandle deps);
                    acquired = true;
                    deps.Complete();
                    var iter = new TerrainOverlapCollector { MinX = minX, MaxX = maxX, MinZ = minZ, MaxZ = maxZ, Results = affected };
                    tree.Iterate(ref iter);
                }
                finally
                {
                    if (acquired) objSearch.AddStaticSearchTreeReader(default(JobHandle));
                }
            }

            foreach (Entity ent in affected)
            {
                if (ent != Entity.Null && em.Exists(ent) &&
                    !em.HasComponent<Deleted>(ent) && !em.HasComponent<Temp>(ent) && !em.HasComponent<Updated>(ent))
                {
                    ecb.AddComponent<Updated>(ent);
                }
            }
        }
    }
}
