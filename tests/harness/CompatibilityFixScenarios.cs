using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Unity.Entities;
using Unity.Mathematics;
using UndoLastAction;

internal static partial class HarnessProgram
{
    private static void ScenarioPackagedBridgePartialCapture()
    {
        var world = new World();
        var em = world.EntityManager;
        var history = new GlobalUndoManager();
        var host = new BulkDeleteCaptureHost(world, history, () => true, () => false, () => false);
        UndoBridgePublisher.Publish(host);
        try
        {
            Entity prefab = MakeObjectPrefab(em, 10000);
            int limit = SnapshotReplay.MaxEntitiesPerSnapshot;
            var plannedSubmitted = new Entity[limit + 2];
            for (int i = 0; i < plannedSubmitted.Length - 1; i++)
                plannedSubmitted[i] = MakeStaticObject(em, 10001 + i, prefab, float3.zero);
            var child = MakeStaticObject(em, 29999, prefab, float3.zero);
            em.AddComponentData(child, new Game.Common.Owner { m_Owner = plannedSubmitted[0] });
            plannedSubmitted[limit + 1] = child;
            var affectedOnly = MakeStaticObject(em, 30000, prefab, float3.zero);
            var plannedAffected = new List<Entity>(plannedSubmitted) { affectedOnly };

            var table = (Dictionary<string, Delegate>)AppDomain.CurrentDomain.GetData(UndoBridgePublisher.Key);
            var preflight = (Func<World, EntityManager, string, int, IReadOnlyCollection<Entity>, IReadOnlyCollection<Entity>,
                IReadOnlyCollection<Entity>, bool, (bool, int, int, int[], string)>)table["preflight"];
            var begin = (Func<World, EntityManager, string, int, IReadOnlyCollection<Entity>, IReadOnlyCollection<Entity>,
                bool, (bool ok, string ticket, bool partial, int captured, int uncaptured, string error)>)table["beginCapture"];
            var estimate = preflight(world, em, "estimate", 17, new[] { plannedSubmitted[0] }, plannedSubmitted, plannedAffected, false);
            Check(estimate.Item1 && estimate.Item2 == limit && estimate.Item3 == 1 && estimate.Item4[5] == 1,
                "scenario 62: preflight excludes affected-only assets and owned child records at the coverage limit");

            var ground = begin(world, em, "ground", 17, plannedSubmitted, plannedAffected, false);
            Check(ground.ok && ground.partial && ground.captured == limit && ground.uncaptured == 1,
                "scenario 62: packaged ground call can freeze a partial ticket");
            host.RecordBatch(world, ground.ticket, 0, plannedAffected);
            var result = host.FinalizeCapture(world, ground.ticket, 1, "confirmed");
            Check(result.pushedHistory && result.capturedTotal == limit && result.uncapturedTotal == 1,
                "scenario 62: confirmation settles the original ticket and excludes the affected-only asset");

            var underground = begin(world, em, "underground", 18, plannedSubmitted, plannedAffected, true);
            Check(underground.ok && underground.partial && underground.captured == ground.captured &&
                underground.uncaptured == ground.uncaptured, "scenario 62: underground flag has no effect on approval");
            host.NotifyReset(world, underground.ticket, "cancelled");
            Check(!host.BlocksReplay && !host.FinalizeCapture(world, underground.ticket, 0, "cancelled").pushedHistory &&
                history.HistoryDepth == 1, "scenario 62: cancellation discards a partial ticket without altering history");
        }
        finally
        {
            UndoBridgePublisher.Unpublish(host);
        }
    }

    private static void ScenarioUiUnavailableReset()
    {
        var world = new World();
        var replay = world.GetOrCreateSystemManaged<UndoReplaySystem>();
        var ui = world.GetOrCreateSystemManaged<UndoUISystem>();
        replay.CreateForTest();
        ui.CreateForTest();
        try
        {
            replay.Tools.actionMode = GameMode.Game;
            var em = world.EntityManager;
            Entity prefab = MakeObjectPrefab(em, 30100);
            Entity prop = MakeStaticObject(em, 30101, prefab, float3.zero);
            replay.History.PushBulkDelete(replay.Snapshots.CaptureDetachedSnapshot(em, Cascade.Plan(em, new[] { prop })));
            ui.UpdateForTest();
            ((Colossal.UI.Binding.TriggerBinding)ui.Bindings["toggleGlobalUndoPanel"]).Invoke();
            ((Colossal.UI.Binding.TriggerBinding<bool>)ui.Bindings["setInputBlocked"]).Invoke(true);
            Check(ui.Value<bool>("canUndo") && ui.Value<bool>("globalUndoPanelOpen") &&
                ui.Value<string>("globalUndoHistoryJson") != "[]" && replay.InputBlocked,
                "scenario 63: live city publishes history, controls and focus");

            replay.Tools.actionMode = GameMode.None;
            ui.UpdateForTest();
            Check(!ui.Value<bool>("canUse") && !ui.Value<bool>("canUndo") && !ui.Value<bool>("globalUndoPanelOpen"),
                "scenario 63: leaving the city closes the panel and disables controls");
            Check(ui.Value<string>("globalUndoHistoryJson") == "[]" && ui.Value<int>("undoHistoryDepth") == 0 &&
                ui.Value<int>("undoNextCount") == 0 && !replay.InputBlocked,
                "scenario 63: leaving the city clears the published history and focus state");
        }
        finally
        {
            replay.DestroyForTest();
        }
    }

    private static void ScenarioTerrainBrushCaptureAndRestore()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Terrain Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out var brushQ, out var createdQ);

        const int res = 128;
        var heights = new ushort[res * res];
        Array.Fill(heights, (ushort)10000);
        var terrainSys = new Game.Simulation.TerrainSystem
        {
            heightmap = new UnityEngine.Texture { width = res, height = res },
            Data = new Game.Simulation.TerrainHeightData
            {
                isCreated = true,
                resolution = new int3(res, 65535, res),
                offset = float3.zero,
                scale = new float3(1f, 1f, 1f),
                heights = new Unity.Collections.NativeArray<ushort>(heights),
            },
        };
        var waterSys = new Game.Simulation.WaterSystem();

        Entity levelPrefab = em.Make(40001);
        em.AddComponentData(levelPrefab, new Game.Prefabs.TerraformingData
        {
            m_Type = Game.Prefabs.TerraformingType.Level,
            m_Target = Game.Prefabs.TerraformingTarget.Height,
        });

        Entity shiftPrefab = em.Make(40002);
        em.AddComponentData(shiftPrefab, new Game.Prefabs.TerraformingData
        {
            m_Type = Game.Prefabs.TerraformingType.Shift,
            m_Target = Game.Prefabs.TerraformingTarget.Height,
        });

        // 1) Negative-strength Level brush is a height-sample click and must NOT record an undo step.
        Entity sampleBrush = em.Make(40010);
        em.AddComponentData(sampleBrush, new Game.Prefabs.PrefabRef { m_Prefab = levelPrefab });
        em.AddComponentData(sampleBrush, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
        em.AddComponentData(sampleBrush, new Game.Tools.Brush
        {
            m_Tool = levelPrefab,
            m_Position = new float3(32f, 0f, 32f),
            m_Size = 16f,
            m_Strength = -1f,
        });
        UnityEngine.Time.frameCount = 1000;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ, brushQ, terrainSys);
        em.DestroyEntity(sampleBrush);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();
        Check(globalUndo.HistoryDepth == 0, "scenario 64: negative-strength Level sample click is ignored");

        // 2) Positive Shift brush across 2 coalesced frames: First-Write-Wins preserves frame-1 heights (10000).
        Entity shiftBrush = em.Make(40011);
        em.AddComponentData(shiftBrush, new Game.Prefabs.PrefabRef { m_Prefab = shiftPrefab });
        em.AddComponentData(shiftBrush, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
        em.AddComponentData(shiftBrush, new Game.Tools.Brush
        {
            m_Tool = shiftPrefab,
            m_Position = new float3(32f, 0f, 32f),
            m_Size = 16f,
            m_Strength = 0.5f,
        });
        UnityEngine.Time.frameCount = 1010;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ, brushQ, terrainSys);
        for (int z = 20; z <= 44; z++)
            for (int x = 20; x <= 44; x++)
                terrainSys.Data.heights[z * res + x] = 20000;
        globalUndo.OnPostApply(em, createdQ);

        UnityEngine.Time.frameCount = 1011;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ, brushQ, terrainSys);
        for (int z = 20; z <= 44; z++)
            for (int x = 20; x <= 44; x++)
                terrainSys.Data.heights[z * res + x] = 25000;
        em.DestroyEntity(shiftBrush);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        GlobalUndoTransaction tx = globalUndo.PeekTopTransaction();
        Check(tx != null && tx.Kind == GlobalUndoActionKind.Terrain && tx.TerrainPatch != null && tx.TerrainTileCount > 0,
            "scenario 64: terrain stroke captured and classified as Terrain");
        Check(terrainSys.GetHeightDataCalls > 0 && terrainSys.GetHeightDataCalls == terrainSys.ReleaseCalls,
            "scenario 64: terrain CPU height reader acquired and released symmetrically");

        UnityEngine.Graphics.ResetCopyTracking();
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 64: terrain undo starts");
        var barrier = new Game.Tools.ToolOutputBarrier();
        for (int iter = 0; iter < 10; iter++)
        {
            barrier.ClearBuffer();
            bool ticked = globalUndo.TickReplay(em, barrier, terrainSys, waterSys, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
            ApplyGlobalUndoEcb(em, barrier.CurrentBuffer);
            UnityEngine.Time.frameCount++;
            if (completed || !ticked) break;
        }

        Check(UnityEngine.Graphics.CopyTextureCalls > 0 && UnityEngine.Graphics.LastCopiedPixels != null,
            "scenario 64: Graphics.CopyTexture uploaded restored heightmap pixels");
        int localX = 32 - UnityEngine.Graphics.LastDstX;
        int localY = 32 - UnityEngine.Graphics.LastDstY;
        ushort restoredCenter = UnityEngine.Graphics.LastCopiedPixels[localY * UnityEngine.Graphics.LastCopyWidth + localX];
        Check(restoredCenter == 10000,
            "scenario 64: First-Write-Wins restored original pre-stroke height (10000), not mid-stroke height (20000)");
        Check(waterSys.TerrainWillChangeCalls > 0 && terrainSys.UpdateMinMaxCalls > 0 &&
              terrainSys.OnAreaChangedCalls > 0 && terrainSys.TriggerAsyncChangeCalls > 0,
            "scenario 64: WaterSystem and TerrainSystem invalidation hooks all invoked");
    }

    private static void ScenarioBuildingIsolatedHealWiresInternalSubNetEdges()
    {
        var world = new World();
        var em = world.EntityManager;
        var refresh = new ConnectionRefreshCoordinator(world);
        var barrier = new Game.Tools.ToolOutputBarrier();

        Entity carWarnPrefab = em.Make(41001);
        Entity pedWarnPrefab = em.Make(41002);
        Entity roadWarnPrefab = em.Make(41003);
        Entity trafficCfg = em.Make(41004);
        em.AddComponentData(trafficCfg, new Game.Prefabs.TrafficConfigurationData
        {
            m_CarConnectionNotification = carWarnPrefab,
            m_PedestrianConnectionNotification = pedWarnPrefab,
            m_RoadConnectionNotification = roadWarnPrefab,
        });

        Entity prefab = MakeObjectPrefab(em, 41010);
        Entity liveStreet = em.Make(41011);
        em.AddComponentData(liveStreet, new Game.Net.Edge());

        // Building A: warned (PedWarn icon), nested SubObject owning LocalConnect nodeA, internal SubNet edgeA
        Entity buildingA = MakeStaticObject(em, 41020, prefab, new float3(0f, 0f, 0f), building: true);
        Entity pedIcon = em.Make(41021);
        em.AddComponentData(pedIcon, new Game.Prefabs.PrefabRef { m_Prefab = pedWarnPrefab });
        em.AddBuffer<Game.Notifications.IconElement>(buildingA).Add(new Game.Notifications.IconElement { m_Icon = pedIcon });
        Entity subObjA = MakeStaticObject(em, 41022, prefab, new float3(4f, 0f, 0f), building: false);
        em.AddBuffer<Game.Objects.SubObject>(buildingA).Add(new Game.Objects.SubObject { m_SubObject = subObjA });
        Entity nodeA = em.Make(41023);
        em.AddComponentData(nodeA, new Game.Net.Node { m_Position = new float3(4f, 0f, 0f) });
        em.AddComponentData(nodeA, new Game.Net.LocalConnect());
        em.AddComponentData(nodeA, new Game.Common.Owner { m_Owner = subObjA });
        Entity edgeA = em.Make(41024);
        em.AddComponentData(edgeA, new Game.Net.Edge { m_Start = nodeA, m_End = nodeA });
        em.AddComponentData(edgeA, new Game.Common.Owner { m_Owner = subObjA });
        em.AddBuffer<Game.Net.SubNet>(subObjA).Add(new Game.Net.SubNet { m_SubNet = edgeA });

        // Building B: healthy (live road, no warning), owns LocalConnect nodeB and internal edgeB
        Entity buildingB = MakeStaticObject(em, 41030, prefab, new float3(30f, 0f, 0f), building: true);
        em.Set(buildingB, new Game.Buildings.Building { m_RoadEdge = liveStreet });
        Entity nodeB = em.Make(41031);
        em.AddComponentData(nodeB, new Game.Net.Node { m_Position = new float3(30f, 0f, 0f) });
        em.AddComponentData(nodeB, new Game.Net.LocalConnect());
        em.AddComponentData(nodeB, new Game.Common.Owner { m_Owner = buildingB });
        Entity edgeB = em.Make(41032);
        em.AddComponentData(edgeB, new Game.Net.Edge { m_Start = nodeB, m_End = nodeB });
        em.AddComponentData(edgeB, new Game.Common.Owner { m_Owner = buildingB });
        em.AddBuffer<Game.Net.SubNet>(buildingB).Add(new Game.Net.SubNet { m_SubNet = edgeB });

        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var buildings = (Dictionary<Entity, bool>)typeof(ConnectionRefreshCoordinator)
            .GetField("m_UndoAccessRefreshBuildings", flags).GetValue(refresh);
        buildings.Add(buildingA, true);
        buildings.Add(buildingB, true);
        typeof(ConnectionRefreshCoordinator).GetField("m_UndoAccessPassesRemaining", flags).SetValue(refresh, 4);
        typeof(ConnectionRefreshCoordinator).GetField("m_UndoDiagDelayFrames", flags).SetValue(refresh, 1);

        // Pass 1 (Stage 2): node-free internal edge refresh for both buildings
        barrier.ClearBuffer();
        refresh.Advance(barrier);
        Check(barrier.CurrentBuffer.Commands.Any(c => c.Entity == edgeA && c.Type == typeof(Game.Common.Updated)) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == edgeB && c.Type == typeof(Game.Common.Updated)),
            "scenario 65: Stage 2 marks internal SubNet edges Updated for both buildings");
        Check(!barrier.CurrentBuffer.Commands.Any(c => c.Entity == nodeA || c.Entity == nodeB),
            "scenario 65: Stage 2 remains strictly node-free");

        // Advance 4 frames to Pass 2 -> enqueues buildingA (warned) into isolated heal queue, not healthy buildingB
        for (int i = 0; i < 4; i++) { barrier.ClearBuffer(); refresh.Advance(barrier); }
        var healQueue = (Queue<Entity>)typeof(ConnectionRefreshCoordinator)
            .GetField("m_IsolatedHealQueue", flags).GetValue(refresh);
        Check(healQueue.Count == 1 && healQueue.Peek() == buildingA,
            "scenario 65: Pass 2 enqueues only the warned building into isolated self-heal");

        // Advance 4 frames to Stage 3A -> isolated heal frame for buildingA ONLY
        for (int i = 0; i < 4; i++) { barrier.ClearBuffer(); refresh.Advance(barrier); }
        Check(barrier.CurrentBuffer != null &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == nodeA && c.Type == typeof(Game.Common.Updated)) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == edgeA && c.Type == typeof(Game.Common.Updated)),
            "scenario 65: Stage 3A marks buildingA's LocalConnect node AND internal SubNet edge together");
        Check(!barrier.CurrentBuffer.Commands.Any(c => c.Entity == nodeB || c.Entity == edgeB),
            "scenario 65: Stage 3A strictly isolates buildingA with zero updates to buildingB");

        // Advance 4 frames to Stage 3B -> clean node-free finalize pass for buildingA
        for (int i = 0; i < 4; i++) { barrier.ClearBuffer(); refresh.Advance(barrier); }
        Check(barrier.CurrentBuffer != null &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == edgeA && c.Type == typeof(Game.Common.Updated)) &&
              !barrier.CurrentBuffer.Commands.Any(c => c.Entity == nodeA),
            "scenario 65: Stage 3B finalizes buildingA in a clean node-free frame");
    }

    private static void ScenarioRoadBuildDeleteCreateAdjacentPreservedInPlace()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var terrainSys = new Game.Simulation.TerrainSystem();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Net Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out var brushQ, out var createdQ);

        Entity roadPrefab = em.Make(42000);
        em.AddComponentData(roadPrefab, new Game.Prefabs.NetData());

        Entity nodeA = MakeNetNodeWithPrefab(em, 42010, roadPrefab, new float3(0f, 0f, 0f));
        Entity nodeB = MakeNetNodeWithPrefab(em, 42011, roadPrefab, new float3(100f, 0f, 0f));
        Entity edgeAdj = MakeRoadEdge3D(em, 42020, roadPrefab, nodeA, nodeB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        Link(em, nodeA, edgeAdj);
        Link(em, nodeB, edgeAdj);

        // CS2 rebuilds edgeAdj via TempFlags.Delete + TempFlags.Create (NOT TempFlags.Replace!) while adding branch B->D
        Entity tempDelAdj = MakeRoadEdge3D(em, 42100, roadPrefab, nodeA, nodeB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        em.AddComponentData(tempDelAdj, new Game.Tools.Temp { m_Original = edgeAdj, m_Flags = Game.Tools.TempFlags.Delete });

        Entity tempNewAdj = MakeRoadEdge3D(em, 42101, roadPrefab, nodeA, nodeB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        em.AddComponentData(tempNewAdj, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

        Entity tempNodeD = MakeNetNodeWithPrefab(em, 42102, roadPrefab, new float3(100f, 0f, 80f));
        em.AddComponentData(tempNodeD, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

        Entity tempBranch = MakeRoadEdge3D(em, 42103, roadPrefab, nodeB, tempNodeD, new float3(100f, 0f, 0f), new float3(100f, 0f, 80f));
        em.AddComponentData(tempBranch, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

        UnityEngine.Time.frameCount = 1100;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);

        em.AddComponentData(edgeAdj, new Game.Common.Deleted());
        em.DestroyEntity(tempDelAdj);
        foreach (Entity e in new[] { tempNewAdj, tempNodeD, tempBranch })
        {
            em.RemoveComponent<Game.Tools.Temp>(e);
            em.AddComponentData(e, new Game.Common.Created());
            em.AddComponentData(e, new Game.Common.Applied());
        }
        em.Buffer(nodeA, new Game.Net.ConnectedEdge { m_Edge = tempNewAdj });
        em.Buffer(nodeB, new Game.Net.ConnectedEdge { m_Edge = tempNewAdj }, new Game.Net.ConnectedEdge { m_Edge = tempBranch });
        em.Buffer(tempNodeD, new Game.Net.ConnectedEdge { m_Edge = tempBranch });

        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        GlobalUndoTransaction tx = globalUndo.PeekTopTransaction();
        Check(tx != null && tx.Kind == GlobalUndoActionKind.Build, "scenario 66: classified as Build");
        Check(tx.CreatedEntities.Count == 1 && tx.CreatedEntities[0].Entity == tempBranch,
            "scenario 66: Delete+Create adjacent road excluded from CreatedEntities, only new branch recorded");
        Check(tx.DeletedCount == 0,
            "scenario 66: Delete+Create adjacent road excluded from DeletedSnapshot");
        Check(tx.PreservedSplitRefreshTargets.Contains(tempNewAdj),
            "scenario 66: replacement adjacent road queued in PreservedSplitRefreshTargets");

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 66: undo starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);

        Check(em.HasComponent<Game.Common.Deleted>(tempBranch), "scenario 66: new branch deleted");
        Check(!em.HasComponent<Game.Common.Deleted>(tempNewAdj), "scenario 66: adjacent road stays alive without delete+rebuild");
        Check(em.HasComponent<Game.Common.Updated>(tempNewAdj), "scenario 66: adjacent road marked Updated for geometry refresh");
    }

    private static void ScenarioRoadUndoNoFalseConflictAfterPhase1NodeRotation()
    {
        foreach (bool spliceForeignEdge in new[] { false, true })
        {
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var terrainSys = new Game.Simulation.TerrainSystem();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Net Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out var brushQ, out var createdQ);

            Entity roadPrefab = em.Make(43000);
            em.AddComponentData(roadPrefab, new Game.Prefabs.NetData());

            Entity nodeA = MakeNetNodeWithPrefab(em, 43010, roadPrefab, new float3(0f, 0f, 0f));
            Entity nodeB = MakeNetNodeWithPrefab(em, 43011, roadPrefab, new float3(100f, 0f, 0f));
            Entity edgeAdj = MakeRoadEdge3D(em, 43020, roadPrefab, nodeA, nodeB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
            Link(em, nodeA, edgeAdj);
            Link(em, nodeB, edgeAdj);

            // Build branch B->D which shifts nodeB position slightly (100 -> 100.5) and rotates nodeB
            Entity tempNodeD = MakeNetNodeWithPrefab(em, 43101, roadPrefab, new float3(100.5f, 0f, 80f));
            em.AddComponentData(tempNodeD, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

            Entity tempBranch = MakeRoadEdge3D(em, 43102, roadPrefab, nodeB, tempNodeD, new float3(100.5f, 0f, 0f), new float3(100.5f, 0f, 80f));
            em.AddComponentData(tempBranch, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

            Entity tempModNodeB = MakeNetNodeWithPrefab(em, 43103, roadPrefab, new float3(100.5f, 0f, 0f));
            em.Set(tempModNodeB, new Game.Net.Node
            {
                m_Position = new float3(100.5f, 0f, 0f),
                m_Rotation = quaternion.RotateY(0.4f),
            });
            em.AddComponentData(tempModNodeB, new Game.Tools.Temp { m_Original = nodeB, m_Flags = Game.Tools.TempFlags.Modify });

            UnityEngine.Time.frameCount = 1200;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);

            // Simulate ApplyNetSystem updating nodeB in-place and creating tempBranch + tempNodeD
            em.DestroyEntity(tempModNodeB);
            em.Set(nodeB, new Game.Net.Node
            {
                m_Position = new float3(100.5f, 0f, 0f),
                m_Rotation = quaternion.RotateY(0.4f),
            });
            foreach (Entity e in new[] { tempNodeD, tempBranch })
            {
                em.RemoveComponent<Game.Tools.Temp>(e);
                em.AddComponentData(e, new Game.Common.Created());
                em.AddComponentData(e, new Game.Common.Applied());
            }
            em.Buffer(nodeB, new Game.Net.ConnectedEdge { m_Edge = edgeAdj }, new Game.Net.ConnectedEdge { m_Edge = tempBranch });
            em.Buffer(tempNodeD, new Game.Net.ConnectedEdge { m_Edge = tempBranch });

            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            GlobalUndoTransaction tx = globalUndo.PeekTopTransaction();
            Check(tx != null && tx.InPlaceNetPatches.ContainsKey(nodeB) && tx.CreatedEntities.Count == 1,
                $"scenario 67 ({spliceForeignEdge}): recorded nodeB InPlaceNetPatch and tempBranch");

            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), $"scenario 67 ({spliceForeignEdge}): undo starts");
            var barrier = new Game.Tools.ToolOutputBarrier();

            // Tick 1: Phase 1 deletes tempBranch
            barrier.ClearBuffer();
            globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
            ApplyGlobalUndoEcb(em, barrier.CurrentBuffer);
            UnityEngine.Time.frameCount++;
            Check(!completed && em.HasComponent<Game.Common.Deleted>(tempBranch),
                $"scenario 67 ({spliceForeignEdge}): Phase 1 deleted new branch");

            // Simulate CS2 recalculating nodeB's rotation and ConnectedEdge buffer after Phase 1 deletes tempBranch
            em.Set(nodeB, new Game.Net.Node
            {
                m_Position = new float3(100.5f, 0f, 0f),
                m_Rotation = quaternion.RotateY(-0.35f),
            });
            if (spliceForeignEdge)
            {
                Entity foreignEdge = MakeRoadEdge3D(em, 43999, roadPrefab, nodeB, nodeA, new float3(100.5f, 0f, 0f), new float3(0f, 0f, 0f));
                em.Buffer(nodeB, new Game.Net.ConnectedEdge { m_Edge = edgeAdj }, new Game.Net.ConnectedEdge { m_Edge = foreignEdge });
            }
            else
            {
                em.Buffer(nodeB, new Game.Net.ConnectedEdge { m_Edge = edgeAdj });
            }

            // Finish remaining phases
            for (int iter = 0; iter < 15; iter++)
            {
                barrier.ClearBuffer();
                bool ticked = globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out completed, isLeftHandTraffic: false);
                ApplyGlobalUndoEcb(em, barrier.CurrentBuffer);
                UnityEngine.Time.frameCount++;
                if (completed || !ticked) break;
            }

            string notice = globalUndo.GetSelectiveUiSnapshot(UndoAssetMask.All, delUndo).FinishedNotice;
            if (!spliceForeignEdge)
            {
                Check(notice != "UndoRoadConflict",
                    "scenario 67 (no splice): Phase 2 tolerates Phase 1 branch removal and incidental node rotation without false UndoRoadConflict");
                Check(math.distancesq(em.GetComponentData<Game.Net.Node>(nodeB).m_Position, new float3(100f, 0f, 0f)) < 1e-4f,
                    "scenario 67 (no splice): nodeB position restored cleanly back to (100,0,0)");
            }
            else
            {
                Check(notice == "UndoRoadConflict",
                    "scenario 67 (foreign splice): foreign edge spliced onto nodeB still triggers UndoRoadConflict");
                Check(math.distancesq(em.GetComponentData<Game.Net.Node>(nodeB).m_Position, new float3(100.5f, 0f, 0f)) < 1e-4f,
                    "scenario 67 (foreign splice): nodeB position preserved on real conflict");
            }
        }
    }

    private static void ScenarioLocalConnectDirectBufferWiring()
    {
        var world = new World();
        var em = world.EntityManager;
        var refresh = new ConnectionRefreshCoordinator(world);
        var barrier = new Game.Tools.ToolOutputBarrier();

        // Street prefab: zoneable Road with Road|Pathway connect & local-connect layers, width 16m
        Entity streetPrefab = em.Make(44001);
        em.AddComponentData(streetPrefab, new Game.Prefabs.NetData
        {
            m_ConnectLayers = Game.Net.Layer.Road | Game.Net.Layer.Pathway,
            m_LocalConnectLayers = Game.Net.Layer.Road | Game.Net.Layer.Pathway,
        });
        em.AddComponentData(streetPrefab, new Game.Prefabs.NetGeometryData { m_DefaultWidth = 16f });
        em.AddComponentData(streetPrefab, new Game.Prefabs.RoadData { m_Flags = Game.Prefabs.RoadFlags.EnableZoning });

        // LocalConnect driveway/path node prefab: owned by building, SearchDistance = 2m, width 4m, height [-4, 4]
        Entity lcNodePrefab = em.Make(44002);
        em.AddComponentData(lcNodePrefab, new Game.Prefabs.NetData { m_ConnectLayers = Game.Net.Layer.Road | Game.Net.Layer.Pathway });
        em.AddComponentData(lcNodePrefab, new Game.Prefabs.NetGeometryData { m_DefaultWidth = 4f });
        em.AddComponentData(lcNodePrefab, new Game.Prefabs.LocalConnectData
        {
            m_Layers = Game.Net.Layer.Road | Game.Net.Layer.Pathway,
            m_SearchDistance = 2f,
            m_HeightRange = new Colossal.Mathematics.Bounds1(-4f, 4f),
        });

        Entity bldOwner = em.Make(44010);
        Entity sStart = MakeNetNodeWithPrefab(em, 44011, streetPrefab, new float3(0f, 0f, 0f));
        Entity sEnd = MakeNetNodeWithPrefab(em, 44012, streetPrefab, new float3(100f, 0f, 0f));
        Entity nearStreet = MakeRoadEdge3D(em, 44013, streetPrefab, sStart, sEnd, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        em.AddBuffer<Game.Net.ConnectedNode>(nearStreet);

        Entity fStart = MakeNetNodeWithPrefab(em, 44014, streetPrefab, new float3(0f, 0f, 80f));
        Entity fEnd = MakeNetNodeWithPrefab(em, 44015, streetPrefab, new float3(100f, 0f, 80f));
        Entity farStreet = MakeRoadEdge3D(em, 44016, streetPrefab, fStart, fEnd, new float3(0f, 0f, 80f), new float3(100f, 0f, 80f));
        em.AddBuffer<Game.Net.ConnectedNode>(farStreet);

        // Building LocalConnect node at z = 18m (distance 18 - halfWidth 8 - zoneableBonus 8 = 2m <= nodeRadius 4m!)
        Entity lcNode = MakeNetNodeWithPrefab(em, 44020, lcNodePrefab, new float3(50f, 0f, 18f));
        em.AddComponentData(lcNode, new Game.Net.LocalConnect());
        em.AddComponentData(lcNode, new Game.Common.Owner { m_Owner = bldOwner });

        var ecb = barrier.CreateCommandBuffer();
        var marked = new HashSet<Entity>();
        int wired1 = refresh.WireLocalConnectNodesIntoEdges(ecb, marked, new List<Entity> { lcNode }, new List<Entity> { nearStreet, farStreet });
        Check(wired1 == 1, "scenario 68: wired exactly one LocalConnect node into the adjacent zoneable street");

        var nearBuf = em.GetBuffer<Game.Net.ConnectedNode>(nearStreet);
        Check(nearBuf.Length == 1 && nearBuf[0].m_Node == lcNode && math.abs(nearBuf[0].m_CurvePosition - 0.5f) < 0.02f,
            "scenario 68: nearStreet ConnectedNode buffer received lcNode at curve t=0.5");
        Check(em.GetBuffer<Game.Net.ConnectedNode>(farStreet).Length == 0,
            "scenario 68: out-of-range farStreet was not wired");
        Check(ecb.Commands.Any(c => c.Entity == nearStreet && c.Type == typeof(Game.Common.Updated)) &&
              ecb.Commands.Any(c => c.Entity == lcNode && c.Type == typeof(Game.Common.Updated)),
            "scenario 68: both wired street and LocalConnect node marked Updated");

        // Idempotency: second call must not add duplicate ConnectedNode entry
        int wired2 = refresh.WireLocalConnectNodesIntoEdges(ecb, marked, new List<Entity> { lcNode }, new List<Entity> { nearStreet });
        Check(wired2 == 0 && nearBuf.Length == 1, "scenario 68: repeated wiring is idempotent with zero duplicates");
    }

    private static void ScenarioRoadStraightExtensionDeleteCreateCombine()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var terrainSys = new Game.Simulation.TerrainSystem();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Net Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out var brushQ, out var createdQ);

        Entity roadPrefab = em.Make(45000);
        em.AddComponentData(roadPrefab, new Game.Prefabs.NetData());

        Entity nodeA = MakeNetNodeWithPrefab(em, 45010, roadPrefab, new float3(0f, 0f, 0f));
        Entity nodeB = MakeNetNodeWithPrefab(em, 45011, roadPrefab, new float3(100f, 0f, 0f));
        Entity edgeOld = MakeRoadEdge3D(em, 45020, roadPrefab, nodeA, nodeB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        Link(em, nodeA, edgeOld);
        Link(em, nodeB, edgeOld);

        // Simulate real CS2 NodeReductionSystem.cs:412-458 when extending A--B straight to new node C:
        // edgeOld and nodeB get TempFlags.Delete|Hidden, and brand-new tempNew (m_Original==Null, NO TempFlags.Combine!) spans A--C!
        Entity tempDelOld = MakeRoadEdge3D(em, 45100, roadPrefab, nodeA, nodeB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        em.AddComponentData(tempDelOld, new Game.Tools.Temp { m_Original = edgeOld, m_Flags = Game.Tools.TempFlags.Delete | Game.Tools.TempFlags.Hidden });

        Entity tempDelNodeB = MakeNetNodeWithPrefab(em, 45101, roadPrefab, new float3(100f, 0f, 0f));
        em.AddComponentData(tempDelNodeB, new Game.Tools.Temp { m_Original = nodeB, m_Flags = Game.Tools.TempFlags.Delete | Game.Tools.TempFlags.Hidden });

        Entity tempNodeC = MakeNetNodeWithPrefab(em, 45102, roadPrefab, new float3(200f, 0f, 0f));
        em.AddComponentData(tempNodeC, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

        Entity tempNewCombined = MakeRoadEdge3D(em, 45103, roadPrefab, nodeA, tempNodeC, new float3(0f, 0f, 0f), new float3(200f, 0f, 0f));
        em.AddComponentData(tempNewCombined, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

        UnityEngine.Time.frameCount = 1300;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);

        em.AddComponentData(edgeOld, new Game.Common.Deleted());
        em.AddComponentData(nodeB, new Game.Common.Deleted());
        em.DestroyEntity(tempDelOld);
        em.DestroyEntity(tempDelNodeB);
        foreach (Entity e in new[] { tempNodeC, tempNewCombined })
        {
            em.RemoveComponent<Game.Tools.Temp>(e);
            em.AddComponentData(e, new Game.Common.Created());
            em.AddComponentData(e, new Game.Common.Applied());
        }
        em.Buffer(nodeA, new Game.Net.ConnectedEdge { m_Edge = tempNewCombined });
        em.Buffer(tempNodeC, new Game.Net.ConnectedEdge { m_Edge = tempNewCombined });

        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        GlobalUndoTransaction tx = globalUndo.PeekTopTransaction();
        Check(tx != null && tx.Kind == GlobalUndoActionKind.Build, "scenario 69: Delete+Create combine classified as Build");
        Check(tx.CreatedEntities.Count == 0 && tx.DeletedCount == 0,
            "scenario 69: combined extension excluded from CreatedEntities and original road excluded from DeletedSnapshot");
        Check(tx.InPlaceNetPatches.Count == 1 && tx.InPlaceNetPatches.ContainsKey(tempNewCombined),
            "scenario 69: shrink-in-place patch recorded on tempNewCombined");

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 69: undo starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);

        Check(!em.HasComponent<Game.Common.Deleted>(tempNewCombined) && !em.HasComponent<Game.Common.Deleted>(tempNodeC),
            "scenario 69: road shrunk in-place without deleting/rebuilding");
        Check(math.distancesq(em.GetComponentData<Game.Net.Node>(tempNodeC).m_Position, new float3(100f, 0f, 0f)) < 1e-4f,
            "scenario 69: far node C moved smoothly back to original node B (100,0,0)");
        Check(math.abs(em.GetComponentData<Game.Net.Curve>(tempNewCombined).m_Length - 100f) < 1e-3f,
            "scenario 69: curve length shrunk back to 100m");
    }

    private static void ScenarioRoadPhase2ToleratesPostDeleteNetRecalculation()
    {
        foreach (bool pauseAndEdit in new[] { false, true })
        {
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var terrainSys = new Game.Simulation.TerrainSystem();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Net Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out var brushQ, out var createdQ);

            Entity roadPrefab = em.Make(46000);
            em.AddComponentData(roadPrefab, new Game.Prefabs.NetData());

            Entity nodeA = MakeNetNodeWithPrefab(em, 46010, roadPrefab, new float3(0f, 0f, 0f));
            Entity nodeB = MakeNetNodeWithPrefab(em, 46011, roadPrefab, new float3(100f, 0f, 0f));
            Entity edgeAdj = MakeRoadEdge3D(em, 46020, roadPrefab, nodeA, nodeB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
            Link(em, nodeA, edgeAdj);
            Link(em, nodeB, edgeAdj);

            Entity tempNodeD = MakeNetNodeWithPrefab(em, 46101, roadPrefab, new float3(100.5f, 0f, 80f));
            em.AddComponentData(tempNodeD, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });
            Entity tempBranch = MakeRoadEdge3D(em, 46102, roadPrefab, nodeB, tempNodeD, new float3(100.5f, 0f, 0f), new float3(100.5f, 0f, 80f));
            em.AddComponentData(tempBranch, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });
            Entity tempModNodeB = MakeNetNodeWithPrefab(em, 46103, roadPrefab, new float3(100.5f, 0.2f, 0f));
            em.AddComponentData(tempModNodeB, new Game.Tools.Temp { m_Original = nodeB, m_Flags = Game.Tools.TempFlags.Modify });

            UnityEngine.Time.frameCount = 1400;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);

            em.DestroyEntity(tempModNodeB);
            em.Set(nodeB, new Game.Net.Node { m_Position = new float3(100.5f, 0.2f, 0f), m_Rotation = quaternion.RotateY(0.4f) });
            foreach (Entity e in new[] { tempNodeD, tempBranch })
            {
                em.RemoveComponent<Game.Tools.Temp>(e);
                em.AddComponentData(e, new Game.Common.Created());
                em.AddComponentData(e, new Game.Common.Applied());
            }
            em.Buffer(nodeB, new Game.Net.ConnectedEdge { m_Edge = edgeAdj }, new Game.Net.ConnectedEdge { m_Edge = tempBranch });
            em.Buffer(tempNodeD, new Game.Net.ConnectedEdge { m_Edge = tempBranch });

            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), $"scenario 70 ({pauseAndEdit}): undo starts");
            var barrier = new Game.Tools.ToolOutputBarrier();
            barrier.ClearBuffer();
            globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
            ApplyGlobalUndoEcb(em, barrier.CurrentBuffer);
            UnityEngine.Time.frameCount++;

            if (pauseAndEdit)
            {
                Check(globalUndo.PauseActiveUndo(delUndo), "scenario 70 (paused): pause active undo");
            }

            // Simulate post-Phase-1 mutation of nodeB's Y elevation + rotation + ConnectedEdge shrinkage
            em.Set(nodeB, new Game.Net.Node { m_Position = new float3(100.5f, 0.05f, 0f), m_Rotation = quaternion.RotateY(-0.2f) });
            em.Buffer(nodeB, new Game.Net.ConnectedEdge { m_Edge = edgeAdj });

            if (pauseAndEdit)
            {
                Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 70 (paused): resume undo");
            }

            for (int iter = 0; iter < 15; iter++)
            {
                barrier.ClearBuffer();
                bool ticked = globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out completed, isLeftHandTraffic: false);
                ApplyGlobalUndoEcb(em, barrier.CurrentBuffer);
                UnityEngine.Time.frameCount++;
                if (completed || !ticked) break;
            }

            string notice = globalUndo.GetSelectiveUiSnapshot(UndoAssetMask.All, delUndo).FinishedNotice;
            if (!pauseAndEdit)
            {
                Check(notice != "UndoRoadConflict", "scenario 70 (unpaused): Phase 2 tolerates CS2 post-delete node elevation/rotation recalculation");
                Check(math.distancesq(em.GetComponentData<Game.Net.Node>(nodeB).m_Position, new float3(100f, 0f, 0f)) < 1e-4f,
                    "scenario 70 (unpaused): nodeB restored cleanly to (100,0,0)");
            }
            else
            {
                Check(notice == "UndoRoadConflict", "scenario 70 (paused): mid-undo user edit during pause is still caught as UndoRoadConflict");
            }
        }
    }

    private static void ScenarioBulldozeBuildingWithOwnedSubNetsNoDuplicateNetRejects()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var terrainSys = new Game.Simulation.TerrainSystem();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Bulldoze Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out var brushQ, out var createdQ);

        Entity bldPrefab = MakeObjectPrefab(em, 47000);
        Entity netPrefab = em.Make(47001);
        em.AddComponentData(netPrefab, new Game.Prefabs.NetData());

        Entity bld = MakeStaticObject(em, 47010, bldPrefab, new float3(0f, 0f, 0f), building: true);
        Entity nStart = MakeNetNodeWithPrefab(em, 47011, netPrefab, new float3(0f, 0f, 0f));
        Entity nEnd = MakeNetNodeWithPrefab(em, 47012, netPrefab, new float3(10f, 0f, 0f));
        em.AddComponentData(nStart, new Game.Common.Owner { m_Owner = bld });
        em.AddComponentData(nEnd, new Game.Common.Owner { m_Owner = bld });
        Entity subEdge = MakeRoadEdge3D(em, 47013, netPrefab, nStart, nEnd, new float3(0f, 0f, 0f), new float3(10f, 0f, 0f));
        em.AddComponentData(subEdge, new Game.Common.Owner { m_Owner = bld });
        Link(em, nStart, subEdge);
        Link(em, nEnd, subEdge);
        em.AddBuffer<Game.Net.SubNet>(bld).Add(new Game.Net.SubNet { m_SubNet = subEdge });
        em.GetBuffer<Game.Net.SubNet>(bld).Add(new Game.Net.SubNet { m_SubNet = nStart });
        em.GetBuffer<Game.Net.SubNet>(bld).Add(new Game.Net.SubNet { m_SubNet = nEnd });

        // BulldozeTool emits TempFlags.Delete for BOTH the building AND its owned SubNet edge/nodes
        Entity tBld = em.Make(47100);
        em.AddComponentData(tBld, new Game.Tools.Temp { m_Original = bld, m_Flags = Game.Tools.TempFlags.Delete });
        Entity tEdge = em.Make(47101);
        em.AddComponentData(tEdge, new Game.Tools.Temp { m_Original = subEdge, m_Flags = Game.Tools.TempFlags.Delete });
        Entity tStart = em.Make(47102);
        em.AddComponentData(tStart, new Game.Tools.Temp { m_Original = nStart, m_Flags = Game.Tools.TempFlags.Delete });
        Entity tEnd = em.Make(47103);
        em.AddComponentData(tEnd, new Game.Tools.Temp { m_Original = nEnd, m_Flags = Game.Tools.TempFlags.Delete });

        UnityEngine.Time.frameCount = 1500;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);

        em.AddComponentData(bld, new Game.Common.Deleted());
        em.AddComponentData(subEdge, new Game.Common.Deleted());
        em.AddComponentData(nStart, new Game.Common.Deleted());
        em.AddComponentData(nEnd, new Game.Common.Deleted());
        em.DestroyEntity(tBld);
        em.DestroyEntity(tEdge);
        em.DestroyEntity(tStart);
        em.DestroyEntity(tEnd);

        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        GlobalUndoTransaction tx = globalUndo.PeekTopTransaction();
        Check(tx != null && tx.DeletedSnapshot != null, "scenario 71: bulldozed building captured");
        Check(tx.DeletedSnapshot.Counts.Buildings == 2 && tx.DeletedSnapshot.Counts.Networks == 0 && tx.DeletedSnapshot.TotalCount == 2,
            "scenario 71: owned building SubNet stays folded inside BuildingUnit with zero duplicate standalone network records");

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 71: undo starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
        var ui = globalUndo.GetSelectiveUiSnapshot(UndoAssetMask.All, delUndo);
        Check(ui.FinishedSkippedCount == 0, "scenario 71: undo completes with zero skipped records (no partial undo)");
    }

    private static void ScenarioCornerBuildingWiresAllNearbyExternalStreets()
    {
        var world = new World();
        var em = world.EntityManager;
        var refresh = new ConnectionRefreshCoordinator(world);
        var barrier = new Game.Tools.ToolOutputBarrier();

        Entity streetPrefab = em.Make(48001);
        em.AddComponentData(streetPrefab, new Game.Prefabs.NetData
        {
            m_ConnectLayers = Game.Net.Layer.Road | Game.Net.Layer.Pathway,
            m_LocalConnectLayers = Game.Net.Layer.Road | Game.Net.Layer.Pathway,
        });
        em.AddComponentData(streetPrefab, new Game.Prefabs.NetGeometryData { m_DefaultWidth = 12f });
        em.AddComponentData(streetPrefab, new Game.Prefabs.RoadData { m_Flags = Game.Prefabs.RoadFlags.EnableZoning });

        Entity lcNodePrefab = em.Make(48002);
        em.AddComponentData(lcNodePrefab, new Game.Prefabs.NetData { m_ConnectLayers = Game.Net.Layer.Road | Game.Net.Layer.Pathway });
        em.AddComponentData(lcNodePrefab, new Game.Prefabs.NetGeometryData { m_DefaultWidth = 4f });
        em.AddComponentData(lcNodePrefab, new Game.Prefabs.LocalConnectData
        {
            m_Layers = Game.Net.Layer.Road | Game.Net.Layer.Pathway,
            m_SearchDistance = 2f,
            m_HeightRange = new Colossal.Mathematics.Bounds1(-4f, 4f),
        });

        Entity bldOwner = em.Make(48010);
        // Side street along x = 0 (4m from corner LocalConnect node)
        Entity sideStart = MakeNetNodeWithPrefab(em, 48011, streetPrefab, new float3(0f, 0f, -20f));
        Entity sideEnd = MakeNetNodeWithPrefab(em, 48012, streetPrefab, new float3(0f, 0f, 40f));
        Entity sideStreet = MakeRoadEdge3D(em, 48013, streetPrefab, sideStart, sideEnd, new float3(0f, 0f, -20f), new float3(0f, 0f, 40f));
        em.AddBuffer<Game.Net.ConnectedNode>(sideStreet);

        // Front street along z = 0 (6m from corner LocalConnect node — farther than side street, but valid frontage)
        Entity frontStart = MakeNetNodeWithPrefab(em, 48014, streetPrefab, new float3(-20f, 0f, 0f));
        Entity frontEnd = MakeNetNodeWithPrefab(em, 48015, streetPrefab, new float3(40f, 0f, 0f));
        Entity frontStreet = MakeRoadEdge3D(em, 48016, streetPrefab, frontStart, frontEnd, new float3(-20f, 0f, 0f), new float3(40f, 0f, 0f));
        em.AddBuffer<Game.Net.ConnectedNode>(frontStreet);

        Entity lcNode = MakeNetNodeWithPrefab(em, 48020, lcNodePrefab, new float3(4f, 0f, 6f));
        em.AddComponentData(lcNode, new Game.Net.LocalConnect());
        em.AddComponentData(lcNode, new Game.Common.Owner { m_Owner = bldOwner });

        var ecb = barrier.CreateCommandBuffer();
        var marked = new HashSet<Entity>();
        int wired = refresh.WireLocalConnectNodesIntoEdges(
            ecb, marked, new List<Entity> { lcNode }, new List<Entity> { sideStreet, frontStreet }, externalOnly: true);

        Check(wired == 2, "scenario 72: corner building LocalConnect wires BOTH nearby external streets (" + wired + ")");
        Check(em.GetBuffer<Game.Net.ConnectedNode>(sideStreet).Length == 1 &&
              em.GetBuffer<Game.Net.ConnectedNode>(frontStreet).Length == 1,
            "scenario 72: both sideStreet and frontStreet receive ConnectedNode so vanilla ReferencesSystem can choose the valid frontage");
    }

    private static void ScenarioDistantSubNetBuildingsBatchAndChunkedRefresh()
    {
        // Part A: Distant buildings (>48m apart) with SubNets batch in the same frame for fast bulk undo
        var em = new EntityManager();
        Entity bldPrefab = MakeObjectPrefab(em, 49000);
        Entity netPrefab = MakeNetPrefab(em, 49001);

        Entity b1 = MakeOwnedBuilding(em, 49010, bldPrefab, new float3(0f, 0f, 0f), out Entity[] n1, out _);
        Entity e1 = em.Make(49030);
        float3 b1p0 = em.GetComponentData<Game.Net.Node>(n1[0]).m_Position;
        float3 b1p1 = em.GetComponentData<Game.Net.Node>(n1[1]).m_Position;
        em.AddComponentData(e1, new Game.Prefabs.PrefabRef { m_Prefab = netPrefab });
        em.AddComponentData(e1, new Game.Net.Edge { m_Start = n1[0], m_End = n1[1] });
        em.AddComponentData(e1, new Game.Net.Curve { m_Bezier = StraightLine(b1p0, b1p1), m_Length = 5f });
        em.AddComponentData(e1, new Game.Common.Owner { m_Owner = b1 });
        em.Buffer(b1, new Game.Net.SubNet { m_SubNet = e1 });

        Entity b2 = MakeOwnedBuilding(em, 49050, bldPrefab, new float3(100f, 0f, 0f), out Entity[] n2, out _);
        Entity e2 = em.Make(49070);
        float3 b2p0 = em.GetComponentData<Game.Net.Node>(n2[0]).m_Position;
        float3 b2p1 = em.GetComponentData<Game.Net.Node>(n2[1]).m_Position;
        em.AddComponentData(e2, new Game.Prefabs.PrefabRef { m_Prefab = netPrefab });
        em.AddComponentData(e2, new Game.Net.Edge { m_Start = n2[0], m_End = n2[1] });
        em.AddComponentData(e2, new Game.Net.Curve { m_Bezier = StraightLine(b2p0, b2p1), m_Length = 5f });
        em.AddComponentData(e2, new Game.Common.Owner { m_Owner = b2 });
        em.Buffer(b2, new Game.Net.SubNet { m_SubNet = e2 });

        var roots = new HashSet<Entity> { b1, b2 };
        var plan = new DeletionPlan(roots, roots, new HashSet<Entity>(), new HashSet<Entity>(), new HashSet<Entity>());
        SnapshotReplay manager = Capture(em, plan);
        em.DestroyEntity(b1);
        em.DestroyEntity(b2);

        Check(manager.StartUndo(UndoAssetMask.Buildings), "scenario 73: distant building undo starts");
        EntityCommandBuffer step1 = StepOnce(em, manager, out bool done1);
        Check(done1 && ReadEmittedComponents<Game.Tools.ObjectDefinition>(step1).Count == 2 && NetCarriers(step1) == 2,
            "scenario 73: two distant buildings (>48m apart) with SubNets batch cleanly in a single frame");

        // Part B: Chunked Stage 2 refresh handles >48 buildings across frames without dropping any
        var world = new World();
        var wem = world.EntityManager;
        var refresh = new ConnectionRefreshCoordinator(world);
        var barrier = new Game.Tools.ToolOutputBarrier();
        Entity prefab = MakeObjectPrefab(wem, 49100);
        var allBuildings = new List<Entity>(60);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var map = (Dictionary<Entity, bool>)typeof(ConnectionRefreshCoordinator)
            .GetField("m_UndoAccessRefreshBuildings", flags).GetValue(refresh);
        for (int i = 0; i < 60; i++)
        {
            Entity b = MakeStaticObject(wem, 49200 + i, prefab, new float3(i * 10f, 0f, 0f), building: true);
            allBuildings.Add(b);
            map[b] = false;
        }
        typeof(ConnectionRefreshCoordinator).GetField("m_UndoAccessPassesRemaining", flags).SetValue(refresh, 4);
        typeof(ConnectionRefreshCoordinator).GetField("m_UndoDiagDelayFrames", flags).SetValue(refresh, 1);

        var updatedSet = new HashSet<Entity>();
        barrier.ClearBuffer();
        refresh.Advance(barrier);
        int chunk1Count = barrier.CurrentBuffer.Commands.Count(c => c.Type == typeof(Game.Common.Updated));
        foreach (var cmd in barrier.CurrentBuffer.Commands)
        {
            if (cmd.Type == typeof(Game.Common.Updated)) updatedSet.Add(cmd.Entity);
        }
        Check(chunk1Count == 48, "scenario 73: Stage 2 chunk 1 caps at 48 buildings (" + chunk1Count + ")");

        barrier.ClearBuffer();
        refresh.Advance(barrier);
        int chunk2Count = barrier.CurrentBuffer.Commands.Count(c => c.Type == typeof(Game.Common.Updated));
        foreach (var cmd in barrier.CurrentBuffer.Commands)
        {
            if (cmd.Type == typeof(Game.Common.Updated)) updatedSet.Add(cmd.Entity);
        }
        Check(chunk2Count == 12 && updatedSet.Count == 60,
            "scenario 73: Stage 2 chunk 2 finishes the remaining 12 buildings (total unique: " + updatedSet.Count + ")");
    }

    private static void ScenarioNetNodeLayerFilterAndWideFallbackSafety()
    {
        // Case A: Surviving WaterPipe node right at road endpoint (0m away) must NOT be snapped or cause NetIdentityRejected
        {
            var em = new EntityManager();
            Entity roadPrefab = em.Make(50001);
            em.AddComponentData(roadPrefab, new Game.Prefabs.NetData { m_ConnectLayers = Game.Net.Layer.Road });
            Entity pipePrefab = em.Make(50002);
            em.AddComponentData(pipePrefab, new Game.Prefabs.NetData { m_ConnectLayers = Game.Net.Layer.WaterPipe });

            Entity nA = MakeNetNodeWithPrefab(em, 50010, roadPrefab, new float3(0f, 0f, 0f));
            Entity nB = MakeNetNodeWithPrefab(em, 50011, roadPrefab, new float3(80f, 0f, 0f));
            Entity road = MakeEdge(em, 50012, roadPrefab, nA, nB, 0f, 80f);
            Link(em, nA, road);
            Link(em, nB, road);

            var roots = new HashSet<Entity> { road };
            var plan = new DeletionPlan(roots, new HashSet<Entity> { road }, new HashSet<Entity> { nA, nB }, new HashSet<Entity>(), new HashSet<Entity>());
            SnapshotReplay manager = Capture(em, plan);

            DeleteSegment(em, road);
            em.DestroyEntity(nA);
            em.DestroyEntity(nB);

            // Place an unrelated live WaterPipe node + pipe edge at exact (0,0,0)
            Entity pipeNodeA = MakeNetNodeWithPrefab(em, 50020, pipePrefab, new float3(0f, 0f, 0f));
            Entity pipeNodeB = MakeNetNodeWithPrefab(em, 50021, pipePrefab, new float3(0f, 0f, 50f));
            Entity pipeEdge = MakeRoadEdge3D(em, 50022, pipePrefab, pipeNodeA, pipeNodeB, new float3(0f, 0f, 0f), new float3(0f, 0f, 50f));
            Link(em, pipeNodeA, pipeEdge);
            Link(em, pipeNodeB, pipeEdge);

            Check(manager.StartUndo(UndoAssetMask.Networks), "scenario 74A: undo starts");
            EntityCommandBuffer ecb = StepOnce(em, manager, out bool done);
            var courses = ReadEmittedComponents<Game.Tools.NetCourse>(ecb);
            Check(done && courses.Count == 1 && courses[0].m_StartPosition.m_Entity == Entity.Null && LastAuditContains("NetIdentityRejected: 0"),
                "scenario 74A: road ignores incompatible WaterPipe node at 0m and restores without NetIdentityRejected (" + LastAuditLine() + ")");
        }

        // Case B: Unrelated live Road node at 1.5m (wide fallback only, outside 0.5m strict tolerance) drops snap instead of rejecting road
        {
            var em = new EntityManager();
            Entity roadPrefab = em.Make(50101);
            em.AddComponentData(roadPrefab, new Game.Prefabs.NetData { m_ConnectLayers = Game.Net.Layer.Road });

            Entity nA = MakeNetNodeWithPrefab(em, 50110, roadPrefab, new float3(0f, 0f, 0f));
            Entity nB = MakeNetNodeWithPrefab(em, 50111, roadPrefab, new float3(80f, 0f, 0f));
            Entity road = MakeEdge(em, 50112, roadPrefab, nA, nB, 0f, 80f);
            Link(em, nA, road);
            Link(em, nB, road);

            var roots = new HashSet<Entity> { road };
            var plan = new DeletionPlan(roots, new HashSet<Entity> { road }, new HashSet<Entity> { nA, nB }, new HashSet<Entity>(), new HashSet<Entity>());
            SnapshotReplay manager = Capture(em, plan);

            DeleteSegment(em, road);
            em.DestroyEntity(nA);
            em.DestroyEntity(nB);

            // Place an unrelated live Road node 1.5m away (outside 0.5m strict tolerance, inside 2.0m wide fallback) with a foreign road edge
            Entity nearOtherA = MakeNetNodeWithPrefab(em, 50120, roadPrefab, new float3(1.5f, 0f, 0f));
            Entity nearOtherB = MakeNetNodeWithPrefab(em, 50121, roadPrefab, new float3(1.5f, 0f, 60f));
            Entity nearOtherEdge = MakeRoadEdge3D(em, 50122, roadPrefab, nearOtherA, nearOtherB, new float3(1.5f, 0f, 0f), new float3(1.5f, 0f, 60f));
            Link(em, nearOtherA, nearOtherEdge);
            Link(em, nearOtherB, nearOtherEdge);

            Check(manager.StartUndo(UndoAssetMask.Networks), "scenario 74B: undo starts");
            EntityCommandBuffer ecb = StepOnce(em, manager, out bool done);
            var courses = ReadEmittedComponents<Game.Tools.NetCourse>(ecb);
            Check(done && courses.Count == 1 && courses[0].m_StartPosition.m_Entity == Entity.Null && LastAuditContains("NetIdentityRejected: 0"),
                "scenario 74B: speculative wide snap (1.5m) drops to Entity.Null instead of rejecting road (" + LastAuditLine() + ")");
        }
    }

    private static void ScenarioRoadSplitWithMovedEndpointReconcilesInPlace()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var terrainSys = new Game.Simulation.TerrainSystem();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Net Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out var brushQ, out var createdQ);

        Entity roadPrefab = em.Make(51000);
        em.AddComponentData(roadPrefab, new Game.Prefabs.NetData { m_ConnectLayers = Game.Net.Layer.Road });

        // Existing 2-segment road: N1 (0,0,0) --(E1)-- N2 (100,0,0) --(E2)-- N3 (200,0,0)
        Entity n1 = MakeNetNodeWithPrefab(em, 51010, roadPrefab, new float3(0f, 0f, 0f));
        Entity n2 = MakeNetNodeWithPrefab(em, 51011, roadPrefab, new float3(100f, 0f, 0f));
        Entity n3 = MakeNetNodeWithPrefab(em, 51012, roadPrefab, new float3(200f, 0f, 0f));
        Entity e1 = MakeRoadEdge3D(em, 51020, roadPrefab, n1, n2, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        Entity e2 = MakeRoadEdge3D(em, 51021, roadPrefab, n2, n3, new float3(100f, 0f, 0f), new float3(200f, 0f, 0f));
        Link(em, n1, e1); Link(em, n2, e1);
        Link(em, n2, e2); Link(em, n3, e2);

        // Simulate attaching a branch at M(150,0,0) while NodeReductionSystem.MoveNode shifts N2 to (108,0,0):
        // - N2 & E1 modified in-place
        // - E2 deleted and split into H1 (N2@108 -- M@150) + H2 (M@150 -- N3@200)
        // - New branch edge M@150 -- D(150,0,80) created
        Entity tempModN2 = MakeNetNodeWithPrefab(em, 51100, roadPrefab, new float3(108f, 0f, 0f));
        em.AddComponentData(tempModN2, new Game.Tools.Temp { m_Original = n2, m_Flags = Game.Tools.TempFlags.Modify });
        Entity tempModE1 = MakeRoadEdge3D(em, 51101, roadPrefab, n1, n2, new float3(0f, 0f, 0f), new float3(108f, 0f, 0f));
        em.AddComponentData(tempModE1, new Game.Tools.Temp { m_Original = e1, m_Flags = Game.Tools.TempFlags.Modify });
        Entity tempDelE2 = em.Make(51102);
        em.AddComponentData(tempDelE2, new Game.Tools.Temp { m_Original = e2, m_Flags = Game.Tools.TempFlags.Delete });

        Entity tempM = MakeNetNodeWithPrefab(em, 51110, roadPrefab, new float3(150f, 0f, 0f));
        em.AddComponentData(tempM, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });
        Entity tempD = MakeNetNodeWithPrefab(em, 51111, roadPrefab, new float3(150f, 0f, 80f));
        em.AddComponentData(tempD, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

        Entity tempH1 = MakeRoadEdge3D(em, 51120, roadPrefab, n2, tempM, new float3(108f, 0f, 0f), new float3(150f, 0f, 0f));
        em.AddComponentData(tempH1, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });
        Entity tempH2 = MakeRoadEdge3D(em, 51121, roadPrefab, tempM, n3, new float3(150f, 0f, 0f), new float3(200f, 0f, 0f));
        em.AddComponentData(tempH2, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });
        Entity tempBranch = MakeRoadEdge3D(em, 51122, roadPrefab, tempM, tempD, new float3(150f, 0f, 0f), new float3(150f, 0f, 80f));
        em.AddComponentData(tempBranch, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });

        UnityEngine.Time.frameCount = 1600;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);

        // Apply mutations
        em.Set(n2, new Game.Net.Node { m_Position = new float3(108f, 0f, 0f), m_Rotation = quaternion.identity });
        em.Set(e1, new Game.Net.Curve { m_Bezier = StraightLine(new float3(0f, 0f, 0f), new float3(108f, 0f, 0f)), m_Length = 108f });
        em.AddComponentData(e2, new Game.Common.Deleted());
        em.DestroyEntity(tempModN2);
        em.DestroyEntity(tempModE1);
        em.DestroyEntity(tempDelE2);

        foreach (Entity c in new[] { tempM, tempD, tempH1, tempH2, tempBranch })
        {
            em.RemoveComponent<Game.Tools.Temp>(c);
            em.AddComponentData(c, new Game.Common.Created());
            em.AddComponentData(c, new Game.Common.Applied());
        }
        em.Buffer(n2, new Game.Net.ConnectedEdge { m_Edge = e1 }, new Game.Net.ConnectedEdge { m_Edge = tempH1 });
        em.Buffer(tempM, new Game.Net.ConnectedEdge { m_Edge = tempH1 }, new Game.Net.ConnectedEdge { m_Edge = tempH2 }, new Game.Net.ConnectedEdge { m_Edge = tempBranch });
        em.Buffer(n3, new Game.Net.ConnectedEdge { m_Edge = tempH2 });
        em.Buffer(tempD, new Game.Net.ConnectedEdge { m_Edge = tempBranch });

        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        GlobalUndoTransaction tx = globalUndo.PeekTopTransaction();
        Check(tx != null && tx.Kind == GlobalUndoActionKind.Build, "scenario 75: split with moved endpoint classified as Build");
        Check(tx.DeletedCount == 0 && tx.CreatedEntities.Count == 1 && tx.CreatedEntities[0].Entity == tempBranch,
            "scenario 75: old edge reconciled (Deleted==0) and only branch recorded in CreatedEntities (Created=" +
            (tx?.CreatedEntities.Count ?? -1) + ", Deleted=" + (tx?.DeletedCount ?? -1) + ")");
        Check(tx.InPlaceNetPatches.ContainsKey(tempH1),
            "scenario 75: touched split half H1 gets an in-place curve stretch patch");

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 75: undo starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);

        Check(em.HasComponent<Game.Common.Deleted>(tempBranch), "scenario 75: branch deleted on undo");
        Check(!em.HasComponent<Game.Common.Deleted>(tempH1) && !em.HasComponent<Game.Common.Deleted>(tempH2) && !em.HasComponent<Game.Common.Deleted>(e1),
            "scenario 75: main road segments E1, H1, H2 all preserved without delete+rebuild flicker");
        Check(math.distancesq(em.GetComponentData<Game.Net.Node>(n2).m_Position, new float3(100f, 0f, 0f)) < 1e-4f,
            "scenario 75: N2 moved smoothly back to (100,0,0)");
        Check(math.abs(em.GetComponentData<Game.Net.Curve>(e1).m_Length - 100f) < 1e-3f,
            "scenario 75: E1 length restored back to 100m");
        var h1Curve = em.GetComponentData<Game.Net.Curve>(tempH1);
        Check(math.distancesq(h1Curve.m_Bezier.a, new float3(100f, 0f, 0f)) < 1e-3f &&
              math.distancesq(h1Curve.m_Bezier.d, new float3(150f, 0f, 0f)) < 1e-3f &&
              math.abs(h1Curve.m_Length - 50f) < 1e-2f,
            "scenario 75: split half H1 stretched cleanly back to (100..150, len=50m)");
    }
}
