using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace UndoLastAction
{
    internal sealed partial class SnapshotReplay
    {
        /// <summary>
        /// Rebuilds a building/upgrade/sub-object's prefab <see cref="Game.Prefabs.SubNet"/> graph
        /// following vanilla <c>ObjectToolBaseSystem.UpdateSubNets</c> / <c>CreateSubNet</c> semantics:
        /// shared <c>m_NodeIndex</c> endpoints always receive identical canonical world coordinates so
        /// <c>GenerateNodesSystem</c> merges internal walkway/driveway junctions cleanly.
        /// </summary>
        private static void EmitPrefabSubNets(
            EntityManager em,
            EntityCommandBuffer ecb,
            Entity ownerPrefab,
            Game.Objects.Transform ownerTransform,
            in OwnerDefinition ownerDef,
            Entity liveOwnerEntity,
            int baseSeed,
            int expectedCount,
            ref PrefabSubNetEnv env,
            out int emittedCount,
            out int skippedCount,
            bool useTempMode = false)
        {
            emittedCount = 0;
            skippedCount = 0;
            if (ownerPrefab == Entity.Null || !em.Exists(ownerPrefab) ||
                !em.HasBuffer<Game.Prefabs.SubNet>(ownerPrefab) ||
                !IsFinite(ownerTransform.m_Position) || !IsFinite(ownerTransform.m_Rotation))
            {
                skippedCount = expectedCount;
                return;
            }

            DynamicBuffer<Game.Prefabs.SubNet> prefabSubNets = em.GetBuffer<Game.Prefabs.SubNet>(ownerPrefab, true);
            if (prefabSubNets.Length == 0)
            {
                skippedCount = expectedCount;
                return;
            }

            EnsurePrefabTerrainData(ref env);

            // Pass 1: accumulate shared node local positions and track fixed-height anchors
            // (ParentMesh >= 0 or FlattenTerrain SubNets set the canonical height of shared nodes).
            var nodeAccum = new Dictionary<int, float4>(prefabSubNets.Length * 2);
            var fixedHeightNodes = new HashSet<int>();
            for (int i = 0; i < prefabSubNets.Length; i++)
            {
                Game.Prefabs.SubNet sn = prefabSubNets[i];
                if (!ValidPrefab<Game.Prefabs.NetData>(em, sn.m_Prefab) || !IsBezierFinite(sn.m_Curve))
                {
                    continue;
                }

                bool flatten = em.HasComponent<NetGeometryData>(sn.m_Prefab) &&
                    (em.GetComponentData<NetGeometryData>(sn.m_Prefab).m_Flags & Game.Net.GeometryFlags.FlattenTerrain) != 0;
                AccumulateSharedNode(nodeAccum, fixedHeightNodes, sn.m_NodeIndex.x, sn.m_Curve.a, flatten || sn.m_ParentMesh.x >= 0);
                AccumulateSharedNode(nodeAccum, fixedHeightNodes, sn.m_NodeIndex.y, sn.m_Curve.d, flatten || sn.m_ParentMesh.y >= 0);
            }

            // Precompute canonical local & world positions per shared m_NodeIndex so every edge
            // referencing the same node index emits bit-identical endpoint coordinates.
            var canonicalLocal = new Dictionary<int, float3>(nodeAccum.Count);
            var canonicalWorld = new Dictionary<int, float3>(nodeAccum.Count);
            foreach (var kv in nodeAccum)
            {
                float3 avgLocal = kv.Value.xyz / math.max(1f, kv.Value.w);
                canonicalLocal[kv.Key] = avgLocal;

                float3 worldPos = ObjectUtils.LocalToWorld(ownerTransform.m_Position, ownerTransform.m_Rotation, avgLocal);
                if (!fixedHeightNodes.Contains(kv.Key) && env.HasTerrain)
                {
                    float groundY = TerrainUtils.SampleHeight(ref env.TerrainData, worldPos);
                    if (math.isfinite(groundY))
                    {
                        worldPos.y = groundY + avgLocal.y;
                    }
                }
                canonicalWorld[kv.Key] = worldPos;
            }

            // Pass 2: emit each prefab SubNet course aligned to canonical shared node positions.
            for (int i = 0; i < prefabSubNets.Length; i++)
            {
                Game.Prefabs.SubNet sn = prefabSubNets[i];
                if (!ValidPrefab<Game.Prefabs.NetData>(em, sn.m_Prefab))
                {
                    skippedCount++;
                    continue;
                }

                bool hasNetGeo = em.HasComponent<NetGeometryData>(sn.m_Prefab);
                NetGeometryData netGeo = hasNetGeo ? em.GetComponentData<NetGeometryData>(sn.m_Prefab) : default;

                if (NetUtils.ShouldInvert(sn.m_InvertMode, env.IsLeftHandTraffic))
                {
                    if (hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.FlipTrafficHandedness) != 0)
                    {
                        sn.m_Curve = MathUtils.Invert(sn.m_Curve);
                        sn.m_NodeIndex = sn.m_NodeIndex.yx;
                        sn.m_ParentMesh = sn.m_ParentMesh.yx;
                        NetUtils.FixInvertedUpgradeTrafficHandedness(ref sn.m_Upgrades);
                    }
                    else
                    {
                        NetUtils.FlipUpgradeTrafficHandedness(ref sn.m_Upgrades);
                    }
                }

                Bezier4x3 localCurve = sn.m_Curve;
                if (!IsBezierFinite(localCurve))
                {
                    skippedCount++;
                    continue;
                }

                if (sn.m_NodeIndex.x >= 0 && canonicalLocal.TryGetValue(sn.m_NodeIndex.x, out float3 sharedLocalStart))
                {
                    float3 delta = sharedLocalStart - localCurve.a;
                    localCurve.a += delta;
                    localCurve.b += delta;
                }
                if (sn.m_NodeIndex.y >= 0 && canonicalLocal.TryGetValue(sn.m_NodeIndex.y, out float3 sharedLocalEnd))
                {
                    float3 delta = sharedLocalEnd - localCurve.d;
                    localCurve.d += delta;
                    localCurve.c += delta;
                }

                bool onWater = hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.OnWater) != 0;
                bool flattenTerrain = hasNetGeo && (netGeo.m_Flags & Game.Net.GeometryFlags.FlattenTerrain) != 0;
                bool startFixed = sn.m_ParentMesh.x >= 0 || fixedHeightNodes.Contains(sn.m_NodeIndex.x);
                bool endFixed = sn.m_ParentMesh.y >= 0 || fixedHeightNodes.Contains(sn.m_NodeIndex.y);

                Bezier4x3 worldCurve = ObjectUtils.LocalToWorld(ownerTransform.m_Position, ownerTransform.m_Rotation, localCurve);
                if (onWater)
                {
                    EnsurePrefabWaterData(ref env);
                    if (env.HasTerrain && env.HasWater)
                    {
                        localCurve.y = default(Bezier4x1);
                        worldCurve = ObjectUtils.LocalToWorld(ownerTransform.m_Position, ownerTransform.m_Rotation, localCurve);
                        worldCurve = NetUtils.AdjustPosition(
                            new Game.Net.Curve { m_Bezier = worldCurve },
                            false, false, false,
                            ref env.TerrainData, ref env.WaterData).m_Bezier;
                        float startY = WaterUtils.SampleHeight(ref env.WaterData, ref env.TerrainData, worldCurve.a);
                        float endY = WaterUtils.SampleHeight(ref env.WaterData, ref env.TerrainData, worldCurve.d);
                        worldCurve.b.y += startY - worldCurve.a.y;
                        worldCurve.c.y += endY - worldCurve.d.y;
                        worldCurve.a.y = startY;
                        worldCurve.d.y = endY;
                    }
                }
                else if (!flattenTerrain && env.HasTerrain && (!startFixed || !endFixed))
                {
                    bool linearMiddle = startFixed || endFixed;
                    worldCurve = NetUtils.AdjustPosition(
                        new Game.Net.Curve { m_Bezier = worldCurve },
                        startFixed, linearMiddle, endFixed,
                        ref env.TerrainData).m_Bezier;

                    float fixedStartOffset = startFixed ? localCurve.a.y : 0f;
                    float fixedEndOffset = endFixed ? localCurve.d.y : 0f;
                    if (!startFixed) worldCurve.a.y += localCurve.a.y;
                    if (!endFixed) worldCurve.d.y += localCurve.d.y;
                    if (linearMiddle)
                    {
                        worldCurve.b.y += localCurve.b.y - math.lerp(fixedStartOffset, fixedEndOffset, 1f / 3f);
                        worldCurve.c.y += localCurve.c.y - math.lerp(fixedStartOffset, fixedEndOffset, 2f / 3f);
                    }
                    else
                    {
                        worldCurve.b.y += localCurve.b.y;
                        worldCurve.c.y += localCurve.c.y;
                    }
                }

                // Snap shared node endpoints to canonicalWorld so GenerateNodesSystem merges them cleanly.
                if (!onWater)
                {
                    if (sn.m_NodeIndex.x >= 0 && canonicalWorld.TryGetValue(sn.m_NodeIndex.x, out float3 cwStart))
                    {
                        float dy = cwStart.y - worldCurve.a.y;
                        worldCurve.a = cwStart;
                        worldCurve.b.y += dy * (2f / 3f);
                        worldCurve.c.y += dy * (1f / 3f);
                    }
                    if (sn.m_NodeIndex.y >= 0 && canonicalWorld.TryGetValue(sn.m_NodeIndex.y, out float3 cwEnd))
                    {
                        float dy = cwEnd.y - worldCurve.d.y;
                        worldCurve.d = cwEnd;
                        worldCurve.c.y += dy * (2f / 3f);
                        worldCurve.b.y += dy * (1f / 3f);
                    }
                }

                if (!IsBezierFinite(worldCurve))
                {
                    skippedCount++;
                    continue;
                }

                float3 startPos = worldCurve.a;
                float3 endPos = worldCurve.d;
                CoursePosFlags startFlags = CoursePosFlags.IsFirst;
                CoursePosFlags endFlags = CoursePosFlags.IsLast;
                if (startPos.Equals(endPos))
                {
                    startFlags |= CoursePosFlags.IsLast;
                    endFlags |= CoursePosFlags.IsFirst;
                }
                if (liveOwnerEntity != Entity.Null && ownerDef.m_Prefab == Entity.Null)
                {
                    startFlags |= CoursePosFlags.FreeHeight;
                    endFlags |= CoursePosFlags.FreeHeight;
                }

                int seed = unchecked((baseSeed * 397) ^ (i + 1) ^ sn.m_Prefab.Index);
                if (seed == 0) seed = i + 1;

                Entity carrier = OrphanCarrierCleanup.CreateCarrier(ecb);
                ecb.AddComponent(carrier, new CreationDefinition
                {
                    m_Prefab = sn.m_Prefab,
                    m_Owner = liveOwnerEntity,
                    m_Flags = useTempMode ? default(CreationFlags) : CreationFlags.Permanent,
                    m_RandomSeed = seed,
                });
                if (liveOwnerEntity == Entity.Null)
                {
                    ecb.AddComponent(carrier, ownerDef);
                }
                ecb.AddComponent(carrier, new NetCourse
                {
                    m_StartPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = startPos,
                        m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(worldCurve), ownerTransform.m_Rotation),
                        m_Elevation = new float2(localCurve.a.y),
                        m_CourseDelta = 0f,
                        m_SplitPosition = 0f,
                        m_Flags = startFlags,
                        m_ParentMesh = sn.m_ParentMesh.x,
                    },
                    m_EndPosition = new CoursePos
                    {
                        m_Entity = Entity.Null,
                        m_Position = endPos,
                        m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(worldCurve), ownerTransform.m_Rotation),
                        m_Elevation = new float2(localCurve.d.y),
                        m_CourseDelta = 1f,
                        m_SplitPosition = 0f,
                        m_Flags = endFlags,
                        m_ParentMesh = sn.m_ParentMesh.y,
                    },
                    m_Curve = worldCurve,
                    m_Elevation = float2.zero,
                    m_Length = MathUtils.Length(worldCurve),
                    m_FixedIndex = -1,
                });
                if (sn.m_Upgrades != default(CompositionFlags))
                {
                    ecb.AddComponent(carrier, new Upgraded { m_Flags = sn.m_Upgrades });
                }
                ecb.AddComponent<Updated>(carrier);
                if (!useTempMode) ecb.AddComponent<Deleted>(carrier);
                emittedCount++;
            }

            if (emittedCount + skippedCount < expectedCount)
            {
                skippedCount += expectedCount - (emittedCount + skippedCount);
            }
        }

        private static void EnsurePrefabTerrainData(ref PrefabSubNetEnv env)
        {
            if (env.TerrainAttempted) return;
            env.TerrainAttempted = true;
            if (env.TerrainSystem != null)
            {
                env.TerrainData = env.TerrainSystem.GetHeightData(waitForPending: true);
                env.TerrainAcquired = true;
                env.HasTerrain = env.TerrainData.isCreated;
            }
        }

        private static void EnsurePrefabWaterData(ref PrefabSubNetEnv env)
        {
            if (env.WaterAttempted) return;
            env.WaterAttempted = true;
            if (env.WaterSystem != null)
            {
                env.WaterData = env.WaterSystem.GetSurfaceData(out JobHandle waterDeps);
                waterDeps.Complete();
                env.WaterAcquired = true;
                env.HasWater = env.WaterData.isCreated;
            }
        }

        private static void AccumulateSharedNode(
            Dictionary<int, float4> positions,
            HashSet<int> fixedNodes,
            int index,
            float3 position,
            bool fixedHeight)
        {
            if (index < 0) return;
            if (fixedHeight && fixedNodes.Add(index))
            {
                positions.Remove(index);
            }
            if (!fixedHeight && fixedNodes.Contains(index))
            {
                return;
            }
            positions.TryGetValue(index, out float4 total);
            positions[index] = total + new float4(position, 1f);
        }
    }
}
