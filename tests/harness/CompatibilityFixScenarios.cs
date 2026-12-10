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

    private static void ScenarioObjectBrushCoalescing()
    {
        bool origCoalesce = Mod.Settings.CoalesceBrushStrokes;
        try
        {
            foreach (bool coalesce in new[] { true, false })
            {
                Mod.Settings.CoalesceBrushStrokes = coalesce;
                var em = new EntityManager();
                var globalUndo = new GlobalUndoManager();
                var delUndo = new SnapshotReplay();
                var toolSys = new Game.Tools.ToolSystem
                {
                    activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool", brushing = true }
                };
                CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
                Entity treePrefab = MakeObjectPrefab(em, 52000);

                for (int step = 0; step < 3; step++)
                {
                    Entity tree = MakeStaticObject(em, 52010 + step, treePrefab, new float3(step * 8f, 0f, 0f));
                    em.AddComponentData(tree, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
                    UnityEngine.Time.frameCount = 2000 + step;
                    globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
                    em.RemoveComponent<Game.Tools.Temp>(tree);
                    em.AddComponentData(tree, new Game.Common.Created());
                    em.AddComponentData(tree, new Game.Common.Applied());
                    globalUndo.OnPostApply(em, createdQ);
                    em.RemoveComponent<Game.Common.Created>(tree);
                    em.RemoveComponent<Game.Common.Applied>(tree);
                }
                globalUndo.FlushOpenStroke();

                if (coalesce)
                {
                    GlobalUndoTransaction top = globalUndo.PeekTopTransaction();
                    Check(globalUndo.HistoryDepth == 1 && top != null && top.CreatedEntities.Count == 3,
                        "scenario 76 (coalesce=true): 3 brush frames merge into 1 transaction with 3 trees");
                }
                else
                {
                    Check(globalUndo.HistoryDepth == 3,
                        "scenario 76 (coalesce=false): 3 brush frames stay 3 separate undo steps");
                }
            }
        }
        finally
        {
            Mod.Settings.CoalesceBrushStrokes = origCoalesce;
        }
    }

    private static void ScenarioUpgradeDragCoalescingFirstWriteWins()
    {
        bool origCoalesce = Mod.Settings.CoalesceBrushStrokes;
        try
        {
            Mod.Settings.CoalesceBrushStrokes = true;
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var terrainSys = new Game.Simulation.TerrainSystem();
            var toolSys = new Game.Tools.ToolSystem
            {
                activeTool = new Game.Tools.ToolBaseSystem { toolID = "Upgrade Tool" }
            };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

            Entity roadPrefab = em.Make(53000);
            em.AddComponentData(roadPrefab, new Game.Prefabs.NetData());
            Entity nA = MakeNetNodeWithPrefab(em, 53010, roadPrefab, new float3(0f, 0f, 0f));
            Entity nB = MakeNetNodeWithPrefab(em, 53011, roadPrefab, new float3(100f, 0f, 0f));
            Entity edge = MakeRoadEdge3D(em, 53020, roadPrefab, nA, nB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
            Link(em, nA, edge);
            Link(em, nB, edge);

            // Frame 1 of drag: no Upgraded component -> General = WideSidewalk (1)
            Entity tempMod1 = MakeRoadEdge3D(em, 53100, roadPrefab, nA, nB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
            em.AddComponentData(tempMod1, new Game.Tools.Temp { m_Original = edge, m_Flags = Game.Tools.TempFlags.Modify | Game.Tools.TempFlags.Upgrade });
            UnityEngine.Time.frameCount = 2100;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.AddComponentData(edge, new Game.Net.Upgraded
            {
                m_Flags = new Game.Prefabs.CompositionFlags { m_General = Game.Prefabs.CompositionFlags.General.Elevated }
            });
            em.DestroyEntity(tempMod1);
            globalUndo.OnPostApply(em, createdQ);

            // Frame 2 of same drag touches the SAME edge again: Elevated -> Elevated | Invert
            Entity tempMod2 = MakeRoadEdge3D(em, 53101, roadPrefab, nA, nB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
            em.AddComponentData(tempMod2, new Game.Tools.Temp { m_Original = edge, m_Flags = Game.Tools.TempFlags.Modify | Game.Tools.TempFlags.Upgrade });
            UnityEngine.Time.frameCount = 2101;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.Set(edge, new Game.Net.Upgraded
            {
                m_Flags = new Game.Prefabs.CompositionFlags
                {
                    m_General = Game.Prefabs.CompositionFlags.General.Elevated | Game.Prefabs.CompositionFlags.General.Invert
                }
            });
            em.DestroyEntity(tempMod2);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            Check(globalUndo.HistoryDepth == 1, "scenario 77: multi-frame UpgradeTool drag coalesces into 1 step");
            GlobalUndoTransaction top = globalUndo.PeekTopTransaction();
            Check(top != null && top.InPlaceNetPatches.TryGetValue(edge, out InPlaceNetRecord patch) && !patch.HasUpgraded,
                "scenario 77: First-Write-Wins keeps original pre-drag state (no Upgraded)");

            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 77: undo starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);

            string notice = globalUndo.GetSelectiveUiSnapshot(UndoAssetMask.All, delUndo).FinishedNotice;
            Check(notice != "UndoRoadConflict" && !em.HasComponent<Game.Net.Upgraded>(edge),
                "scenario 77: refreshed expected state passes Phase 0 and restores original un-upgraded state (" + notice + ")");
        }
        finally
        {
            Mod.Settings.CoalesceBrushStrokes = origCoalesce;
        }
    }

    private static void ScenarioBuildAndInPlaceNetUndoRedoRoundTrip()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var terrainSys = new Game.Simulation.TerrainSystem();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Net Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

        Entity roadPrefab = em.Make(54000);
        em.AddComponentData(roadPrefab, new Game.Prefabs.NetData());

        Entity nA = MakeNetNodeWithPrefab(em, 54010, roadPrefab, new float3(0f, 0f, 0f));
        Entity nB = MakeNetNodeWithPrefab(em, 54011, roadPrefab, new float3(100f, 0f, 0f));
        Entity existingEdge = MakeRoadEdge3D(em, 54020, roadPrefab, nA, nB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        Link(em, nA, existingEdge);
        Link(em, nB, existingEdge);

        // Build a branch (B -> D) and upgrade existingEdge in-place in the same step
        Entity tempModExisting = MakeRoadEdge3D(em, 54100, roadPrefab, nA, nB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
        em.AddComponentData(tempModExisting, new Game.Tools.Temp { m_Original = existingEdge, m_Flags = Game.Tools.TempFlags.Modify | Game.Tools.TempFlags.Upgrade });
        Entity tempD = MakeNetNodeWithPrefab(em, 54101, roadPrefab, new float3(100f, 0f, 60f));
        em.AddComponentData(tempD, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });
        Entity tempBranch = MakeRoadEdge3D(em, 54102, roadPrefab, nB, tempD, new float3(100f, 0f, 0f), new float3(100f, 0f, 60f));
        em.AddComponentData(tempBranch, new Game.Tools.Temp { m_Original = Entity.Null, m_Flags = Game.Tools.TempFlags.Create });
        em.AddComponentData(tempBranch, new Game.Common.PseudoRandomSeed { m_Seed = 777 });

        UnityEngine.Time.frameCount = 2200;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.AddComponentData(existingEdge, new Game.Net.Upgraded
        {
            m_Flags = new Game.Prefabs.CompositionFlags { m_General = Game.Prefabs.CompositionFlags.General.Elevated }
        });
        em.DestroyEntity(tempModExisting);
        foreach (Entity c in new[] { tempD, tempBranch })
        {
            em.RemoveComponent<Game.Tools.Temp>(c);
            em.AddComponentData(c, new Game.Common.Created());
            em.AddComponentData(c, new Game.Common.Applied());
        }
        Link(em, nB, tempBranch);
        Link(em, tempD, tempBranch);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();
        em.RemoveComponent<Game.Common.Created>(tempD);
        em.RemoveComponent<Game.Common.Created>(tempBranch);

        // 1. Undo
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 78: Undo 1 starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
        if (em.Exists(tempBranch) && em.HasComponent<Game.Common.Deleted>(tempBranch))
        {
            Unlink(em, nB, tempBranch);
            Unlink(em, tempD, tempBranch);
            em.DestroyEntity(tempBranch);
        }
        Check(!em.HasComponent<Game.Net.Upgraded>(existingEdge), "scenario 78: Undo 1 removes Upgraded from existingEdge");
        Check(globalUndo.CanRedo(UndoAssetMask.All) && globalUndo.RedoHistoryDepth == 1,
            "scenario 78: Redo stack populated after Undo 1");

        // 2. Redo -> rebuilds branch & re-applies Upgraded
        var permCreatedQ = em.CreateEntityQuery(
            ComponentType.ReadOnly<Game.Common.Created>(),
            ComponentType.ReadOnly<Game.Prefabs.PrefabRef>(),
            ComponentType.Exclude<Game.Common.Deleted>(),
            ComponentType.Exclude<Game.Tools.Temp>());
        Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 78: Redo 1 starts");
        var barrier = new Game.Tools.ToolOutputBarrier();
        Entity rebuiltBranch = Entity.Null;
        for (int iter = 0; iter < 20; iter++)
        {
            barrier.ClearBuffer();
            UnityEngine.Time.frameCount++;
            bool ticked = globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
            List<Entity> newlyCreated = barrier.CurrentBuffer != null ? ReplayBarrier(em, barrier.CurrentBuffer) : new List<Entity>();
            if (barrier.CurrentBuffer != null) ApplyGlobalUndoEcb(em, barrier.CurrentBuffer);
            if (newlyCreated.Count > 0)
            {
                rebuiltBranch = newlyCreated[0];
                em.AddComponentData(rebuiltBranch, new Game.Common.PseudoRandomSeed { m_Seed = 777 });
                em.AddComponentData(rebuiltBranch, new Game.Common.Created());
                globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
            }
            if (completed || !ticked) break;
        }
        for (int f = 0; f < 5 && globalUndo.Remaps.HasPending; f++)
        {
            UnityEngine.Time.frameCount++;
            globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
        }
        Check(rebuiltBranch != Entity.Null && em.Exists(rebuiltBranch), "scenario 78: Redo 1 rebuilt branch");
        Check(em.HasComponent<Game.Net.Upgraded>(existingEdge), "scenario 78: Redo 1 re-applied Upgraded to existingEdge");
        Check(globalUndo.HistoryDepth == 1 && !globalUndo.CanRedo(UndoAssetMask.All),
            "scenario 78: Redo 1 pushed symmetric Undo back onto history stack");

        // 3. Second Undo -> deletes remapped rebuiltBranch & removes Upgraded again
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 78: Undo 2 starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
        Check(em.HasComponent<Game.Common.Deleted>(rebuiltBranch), "scenario 78: Undo 2 deletes remapped branch");
        Check(!em.HasComponent<Game.Net.Upgraded>(existingEdge), "scenario 78: Undo 2 restores un-upgraded state again");
    }

    private static void ScenarioBulldozeAndBulkDeleteRedoRoundTrip()
    {
        // Case A: Bulldoze Building Undo -> Redo -> Undo via EntityRemapTable
        {
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var terrainSys = new Game.Simulation.TerrainSystem();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Bulldoze Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

            Entity bldPrefab = MakeObjectPrefab(em, 55000);
            Entity bld = MakeStaticObject(em, 55010, bldPrefab, new float3(30f, 0f, 40f), building: true);
            em.AddComponentData(bld, new Game.Common.PseudoRandomSeed { m_Seed = 888 });
            Entity tDel = em.Make(55020);
            em.AddComponentData(tDel, new Game.Tools.Temp { m_Original = bld, m_Flags = Game.Tools.TempFlags.Delete });

            UnityEngine.Time.frameCount = 2300;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.DestroyEntity(bld);
            em.DestroyEntity(tDel);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            // Undo 1: rebuilds bld into fresh entity (without Applied, matching ModificationEnd permanent spawns)
            var permCreatedQ = em.CreateEntityQuery(
                ComponentType.ReadOnly<Game.Common.Created>(),
                ComponentType.ReadOnly<Game.Prefabs.PrefabRef>(),
                ComponentType.Exclude<Game.Common.Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>());
            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 79A: Undo 1 starts");
            var barrier = new Game.Tools.ToolOutputBarrier();
            Entity rebuiltBld = Entity.Null;
            for (int iter = 0; iter < 15; iter++)
            {
                barrier.ClearBuffer();
                UnityEngine.Time.frameCount++;
                bool ticked = globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
                var defs = ReadEmittedComponents<Game.Tools.ObjectDefinition>(barrier.CurrentBuffer);
                if (defs.Count == 1)
                {
                    rebuiltBld = em.CreateEntity();
                    em.AddComponentData(rebuiltBld, new Game.Prefabs.PrefabRef { m_Prefab = bldPrefab });
                    em.AddComponentData(rebuiltBld, new Game.Objects.Transform { m_Position = defs[0].m_Position, m_Rotation = defs[0].m_Rotation });
                    em.AddComponentData(rebuiltBld, new Game.Buildings.Building());
                    em.AddComponentData(rebuiltBld, new Game.Common.PseudoRandomSeed { m_Seed = 888 });
                    em.AddComponentData(rebuiltBld, new Game.Common.Created());
                    globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
                }
                if (completed || !ticked) break;
            }
            for (int f = 0; f < 5 && globalUndo.Remaps.HasPending; f++)
            {
                UnityEngine.Time.frameCount++;
                globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
            }
            Check(rebuiltBld != Entity.Null && globalUndo.CanRedo(UndoAssetMask.All),
                "scenario 79A: Undo 1 rebuilt building and queued Redo");

            // Redo 1: deletes rebuiltBld and preserves its snapshot for Undo 2
            Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 79A: Redo 1 starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
            Check(em.HasComponent<Game.Common.Deleted>(rebuiltBld), "scenario 79A: Redo 1 deleted rebuilt building");
            em.DestroyEntity(rebuiltBld);
            Check(globalUndo.HistoryDepth == 1, "scenario 79A: Undo 2 restored to history stack after Redo 1");

            // Undo 2: rebuilds it again
            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 79A: Undo 2 starts");
            var createdDefs = new List<Game.Tools.CreationDefinition>();
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys, createdDefs);
            Check(createdDefs.Any(d => d.m_Prefab == bldPrefab), "scenario 79A: Undo 2 emits building rebuild again");
        }

        // Case B: BulkDelete Undo -> CanRedo true (verifies BulkDelete Redo guard fix)
        {
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var terrainSys = new Game.Simulation.TerrainSystem();
            CreateGlobalUndoQueries(em, out _, out _, out _, out var createdQ);

            Entity propPrefab = MakeObjectPrefab(em, 55100);
            Entity prop = MakeStaticObject(em, 55101, propPrefab, new float3(10f, 0f, 10f));
            em.AddComponentData(prop, new Game.Common.PseudoRandomSeed { m_Seed = 999 });
            globalUndo.PushBulkDelete(delUndo.CaptureDetachedSnapshot(em, Cascade.Plan(em, new[] { prop })));
            em.DestroyEntity(prop);

            var permCreatedQ = em.CreateEntityQuery(
                ComponentType.ReadOnly<Game.Common.Created>(),
                ComponentType.ReadOnly<Game.Prefabs.PrefabRef>(),
                ComponentType.Exclude<Game.Common.Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>());
            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 79B: BulkDelete Undo starts");
            var barrier = new Game.Tools.ToolOutputBarrier();
            Entity rebuiltProp = Entity.Null;
            for (int iter = 0; iter < 15; iter++)
            {
                barrier.ClearBuffer();
                UnityEngine.Time.frameCount++;
                bool ticked = globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
                var defs = ReadEmittedComponents<Game.Tools.ObjectDefinition>(barrier.CurrentBuffer);
                if (defs.Count == 1)
                {
                    rebuiltProp = em.CreateEntity();
                    em.AddComponentData(rebuiltProp, new Game.Prefabs.PrefabRef { m_Prefab = propPrefab });
                    em.AddComponentData(rebuiltProp, new Game.Objects.Transform { m_Position = defs[0].m_Position, m_Rotation = defs[0].m_Rotation });
                    em.AddComponentData(rebuiltProp, new Game.Common.PseudoRandomSeed { m_Seed = 999 });
                    em.AddComponentData(rebuiltProp, new Game.Common.Created());
                    globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
                }
                if (completed || !ticked) break;
            }
            for (int f = 0; f < 5 && globalUndo.Remaps.HasPending; f++)
            {
                UnityEngine.Time.frameCount++;
                globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
            }

            Check(globalUndo.CanRedo(UndoAssetMask.All),
                "scenario 79B: CanRedo is true after BulkDelete Undo (uses CreatedEntities rather than DeletedSnapshot)");
            Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 79B: BulkDelete Redo starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
            Check(em.HasComponent<Game.Common.Deleted>(rebuiltProp), "scenario 79B: BulkDelete Redo deletes rebuilt prop");
        }
    }

    private static void ScenarioZoneAndTerrainUndoRedoRoundTrip()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Zone Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out var brushQ, out var createdQ);

        // Step 1: Zone paint (1 -> 3)
        var block = new Game.Zones.Block { m_Size = new int2(2, 1) };
        Entity zoneBlock = em.Make(56010);
        em.AddComponentData(zoneBlock, block);
        var cells = em.AddBuffer<Game.Zones.Cell>(zoneBlock);
        cells.Add(new Game.Zones.Cell { m_Zone = new Game.Zones.ZoneType { m_Index = 1 } });
        cells.Add(new Game.Zones.Cell { m_Zone = new Game.Zones.ZoneType { m_Index = 1 } });

        Entity zoneTemp = em.Make(56011);
        em.AddComponentData(zoneTemp, block);
        em.AddComponentData(zoneTemp, new Game.Tools.Temp { m_Original = zoneBlock });
        var proposed = em.AddBuffer<Game.Zones.Cell>(zoneTemp);
        proposed.Add(new Game.Zones.Cell { m_Zone = new Game.Zones.ZoneType { m_Index = 3 } });
        proposed.Add(new Game.Zones.Cell { m_Zone = new Game.Zones.ZoneType { m_Index = 1 } });

        UnityEngine.Time.frameCount = 2400;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        cells[0] = proposed[0];
        em.DestroyEntity(zoneTemp);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 80 (zone): Undo starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, null);
        Check(cells[0].m_Zone.m_Index == 1 && globalUndo.CanRedo(UndoAssetMask.All),
            "scenario 80 (zone): Undo restored cell to 1 and populated Redo");
        Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 80 (zone): Redo starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, null);
        Check(cells[0].m_Zone.m_Index == 3 && globalUndo.HistoryDepth == 1,
            "scenario 80 (zone): Redo re-applied cell to 3 and restored Undo");
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 80 (zone): Undo 2 starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, null);
        Check(cells[0].m_Zone.m_Index == 1, "scenario 80 (zone): Undo 2 toggles cell back to 1");

        // Step 2: Terrain brush (10000 -> 25000) Undo -> Redo -> Undo
        globalUndo.ClearHistory(delUndo);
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
        Entity shiftPrefab = em.Make(56100);
        em.AddComponentData(shiftPrefab, new Game.Prefabs.TerraformingData
        {
            m_Type = Game.Prefabs.TerraformingType.Shift,
            m_Target = Game.Prefabs.TerraformingTarget.Height,
        });
        Entity brush = em.Make(56101);
        em.AddComponentData(brush, new Game.Prefabs.PrefabRef { m_Prefab = shiftPrefab });
        em.AddComponentData(brush, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
        em.AddComponentData(brush, new Game.Tools.Brush { m_Tool = shiftPrefab, m_Position = new float3(32f, 0f, 32f), m_Size = 16f, m_Strength = 0.5f });
        toolSys.activeTool.toolID = "Terrain Tool";
        UnityEngine.Time.frameCount = 2420;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ, brushQ, terrainSys);
        terrainSys.Data.heights[32 * res + 32] = 25000;
        em.DestroyEntity(brush);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        void MirrorCopyTextureIntoCpuHeights()
        {
            if (UnityEngine.Graphics.LastCopiedPixels == null) return;
            for (int y = 0; y < UnityEngine.Graphics.LastCopyHeight; y++)
            {
                for (int x = 0; x < UnityEngine.Graphics.LastCopyWidth; x++)
                {
                    terrainSys.Data.heights[(UnityEngine.Graphics.LastDstY + y) * res + (UnityEngine.Graphics.LastDstX + x)] =
                        UnityEngine.Graphics.LastCopiedPixels[y * UnityEngine.Graphics.LastCopyWidth + x];
                }
            }
        }

        UnityEngine.Graphics.ResetCopyTracking();
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 80 (terrain): Undo starts");
        var tBarrier = new Game.Tools.ToolOutputBarrier();
        for (int iter = 0; iter < 5; iter++)
        {
            tBarrier.ClearBuffer();
            bool ticked = globalUndo.TickReplay(em, tBarrier, terrainSys, waterSys, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
            UnityEngine.Time.frameCount++;
            if (completed || !ticked) break;
        }
        MirrorCopyTextureIntoCpuHeights();
        Check(terrainSys.Data.heights[32 * res + 32] == 10000 && globalUndo.CanRedo(UndoAssetMask.All),
            "scenario 80 (terrain): Undo restored height 10000 and captured modified height 25000 for Redo");

        UnityEngine.Graphics.ResetCopyTracking();
        Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 80 (terrain): Redo starts");
        for (int iter = 0; iter < 5; iter++)
        {
            tBarrier.ClearBuffer();
            bool ticked = globalUndo.TickReplay(em, tBarrier, terrainSys, waterSys, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
            UnityEngine.Time.frameCount++;
            if (completed || !ticked) break;
        }
        MirrorCopyTextureIntoCpuHeights();
        Check(terrainSys.Data.heights[32 * res + 32] == 25000 && globalUndo.HistoryDepth == 1,
            "scenario 80 (terrain): Redo re-applied modified height 25000 and pushed back to Undo history");
    }

    private static void ScenarioRedoInvalidationAndSafetyGuards()
    {
        bool origEnableRedo = Mod.Settings.EnableRedo;
        try
        {
            // Part A: New player action after Undo clears Redo stack
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var terrainSys = new Game.Simulation.TerrainSystem();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
            Entity propPrefab = MakeObjectPrefab(em, 57000);

            Entity p1 = MakeStaticObject(em, 57010, propPrefab, new float3(0f, 0f, 0f));
            em.AddComponentData(p1, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 2500;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.RemoveComponent<Game.Tools.Temp>(p1);
            em.AddComponentData(p1, new Game.Common.Created());
            em.AddComponentData(p1, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            em.RemoveComponent<Game.Common.Created>(p1);
            em.RemoveComponent<Game.Common.Applied>(p1);

            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 81A: Undo 1 starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
            Check(globalUndo.RedoHistoryDepth == 1 && globalUndo.CanRedo(UndoAssetMask.All),
                "scenario 81A: Redo stack has 1 entry after Undo");

            // New player build clears Redo stack
            Entity p2 = MakeStaticObject(em, 57011, propPrefab, new float3(20f, 0f, 0f));
            em.AddComponentData(p2, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 2520;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.RemoveComponent<Game.Tools.Temp>(p2);
            em.AddComponentData(p2, new Game.Common.Created());
            em.AddComponentData(p2, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            em.RemoveComponent<Game.Common.Created>(p2);
            em.RemoveComponent<Game.Common.Applied>(p2);

            Check(globalUndo.RedoHistoryDepth == 0 && !globalUndo.CanRedo(UndoAssetMask.All),
                "scenario 81A: new action invalidates and clears the Redo stack immediately");

            // Part B: Conflict or Stop abort discards partial inverse transaction (never pushes corrupt Redo)
            globalUndo.ClearHistory(delUndo);
            Entity roadPrefab = em.Make(57100);
            em.AddComponentData(roadPrefab, new Game.Prefabs.NetData());
            Entity nA = MakeNetNodeWithPrefab(em, 57110, roadPrefab, new float3(0f, 0f, 0f));
            Entity nB = MakeNetNodeWithPrefab(em, 57111, roadPrefab, new float3(100f, 0f, 0f));
            Entity road = MakeRoadEdge3D(em, 57120, roadPrefab, nA, nB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
            Link(em, nA, road); Link(em, nB, road);
            Entity tUp = MakeRoadEdge3D(em, 57121, roadPrefab, nA, nB, new float3(0f, 0f, 0f), new float3(100f, 0f, 0f));
            em.AddComponentData(tUp, new Game.Tools.Temp { m_Original = road, m_Flags = Game.Tools.TempFlags.Modify | Game.Tools.TempFlags.Upgrade });
            toolSys.activeTool.toolID = "Upgrade Tool";
            UnityEngine.Time.frameCount = 2540;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.AddComponentData(road, new Game.Net.Upgraded { m_Flags = new Game.Prefabs.CompositionFlags { m_General = Game.Prefabs.CompositionFlags.General.Elevated } });
            em.DestroyEntity(tUp);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            // Mutate road externally to force UndoRoadConflict
            em.Set(road, new Game.Net.Upgraded { m_Flags = new Game.Prefabs.CompositionFlags { m_General = Game.Prefabs.CompositionFlags.General.Invert } });
            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 81B: conflicted undo starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
            Check(globalUndo.GetSelectiveUiSnapshot(UndoAssetMask.All, delUndo).FinishedNotice == "UndoRoadConflict" &&
                  globalUndo.RedoHistoryDepth == 0,
                "scenario 81B: UndoRoadConflict aborts cleanly without pushing corrupt Redo");

            // StopActiveUndo mid-replay also discards pending inverse transaction
            Entity p3 = MakeStaticObject(em, 57130, propPrefab, new float3(40f, 0f, 0f));
            em.AddComponentData(p3, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            toolSys.activeTool.toolID = "Object Tool";
            UnityEngine.Time.frameCount = 2560;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.RemoveComponent<Game.Tools.Temp>(p3);
            em.AddComponentData(p3, new Game.Common.Created());
            em.AddComponentData(p3, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            em.RemoveComponent<Game.Common.Created>(p3);
            em.RemoveComponent<Game.Common.Applied>(p3);

            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 81B: stop test undo starts");
            var bStop = new Game.Tools.ToolOutputBarrier();
            globalUndo.TickReplay(em, bStop, terrainSys, null, null, null, delUndo, out _, isLeftHandTraffic: false);
            globalUndo.StopActiveUndo(delUndo);
            Check(globalUndo.RedoHistoryDepth == 0, "scenario 81B: StopActiveUndo discards incomplete inverse Redo");

            // Part C: EnableRedo = false prevents Redo capture and disables CanRedo
            Mod.Settings.EnableRedo = false;
            Entity p4 = MakeStaticObject(em, 57140, propPrefab, new float3(60f, 0f, 0f));
            em.AddComponentData(p4, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 2580;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.RemoveComponent<Game.Tools.Temp>(p4);
            em.AddComponentData(p4, new Game.Common.Created());
            em.AddComponentData(p4, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            em.RemoveComponent<Game.Common.Created>(p4);
            em.RemoveComponent<Game.Common.Applied>(p4);

            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 81C: EnableRedo=false undo starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
            Check(globalUndo.RedoHistoryDepth == 0 && !globalUndo.CanRedo(UndoAssetMask.All) &&
                  !globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo),
                "scenario 81C: EnableRedo=false leaves Redo empty and rejects StartOrResumeRedo");
        }
        finally
        {
            Mod.Settings.EnableRedo = origEnableRedo;
        }
    }

    private static void ScenarioBuildingRelocateUndoRedoRoundTrip()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var terrainSys = new Game.Simulation.TerrainSystem();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

        Entity bldPrefab = MakeObjectPrefab(em, 58000);
        em.AddComponentData(bldPrefab, new Game.Prefabs.BuildingData { m_Flags = Game.Prefabs.BuildingFlags.RequireRoad });
        Entity netPrefab = MakeNetPrefab(em, 58001);
        Entity areaPrefab = MakeAreaPrefab(em, 58002);

        float3 posA = new float3(10f, 0f, 20f);
        quaternion rotA = quaternion.identity;
        float3 posB = new float3(80f, 0f, 95f);
        quaternion rotB = quaternion.RotateY(1.2f);
        quaternion deltaRot = math.mul(rotB, math.inverse(rotA));
        float3 ToB(float3 pA) => posB + math.rotate(deltaRot, pA - posA);

        Entity bld = MakeStaticObject(em, 58010, bldPrefab, posA, building: true);
        em.AddComponentData(bld, new Game.Common.PseudoRandomSeed { m_Seed = 321 });
        em.AddComponentData(bld, new Game.Objects.Elevation { m_Elevation = 1.5f, m_Flags = Game.Objects.ElevationFlags.Lowered });

        // Physical InstalledUpgrade at local offset (4, 0, -3)
        float3 upgPosA = posA + new float3(4f, 0f, -3f);
        quaternion upgRotA = quaternion.RotateY(0.3f);
        Entity upgradeEnt = MakeStaticObject(em, 58012, bldPrefab, upgPosA, building: false);
        em.Set(upgradeEnt, new Game.Objects.Transform { m_Position = upgPosA, m_Rotation = upgRotA });
        em.AddComponentData(upgradeEnt, new Game.Common.Owner { m_Owner = bld });
        em.Buffer(bld, new Game.Buildings.InstalledUpgrade { m_Upgrade = upgradeEnt });

        // Owned SubNet (nodeStart -> nodeEnd) + LocalConnect node linked to external oldStreet
        float3 subStartA = posA + new float3(0f, 0f, 5f);
        float3 subEndA = posA + new float3(6f, 0f, 5f);
        Entity subNodeStart = em.Make(58013);
        em.AddComponentData(subNodeStart, new Game.Net.Node { m_Position = subStartA, m_Rotation = rotA });
        em.AddComponentData(subNodeStart, new Game.Net.LocalConnect());
        em.AddComponentData(subNodeStart, new Game.Common.Owner { m_Owner = bld });
        Entity subNodeEnd = em.Make(58014);
        em.AddComponentData(subNodeEnd, new Game.Net.Node { m_Position = subEndA, m_Rotation = rotA });
        em.AddComponentData(subNodeEnd, new Game.Common.Owner { m_Owner = bld });
        Entity subEdge = MakeRoadEdge3D(em, 58015, netPrefab, subNodeStart, subNodeEnd, subStartA, subEndA);
        em.AddComponentData(subEdge, new Game.Common.Owner { m_Owner = bld });
        em.Buffer(bld,
            new Game.Net.SubNet { m_SubNet = subNodeStart },
            new Game.Net.SubNet { m_SubNet = subNodeEnd },
            new Game.Net.SubNet { m_SubNet = subEdge });

        // Owned SubArea polygon
        float3 areaP0A = posA + new float3(-4f, 0f, -4f);
        float3 areaP1A = posA + new float3(4f, 0f, -4f);
        float3 areaP2A = posA + new float3(4f, 0f, 4f);
        Entity subArea = em.Make(58016);
        em.AddComponentData(subArea, new Game.Prefabs.PrefabRef { m_Prefab = areaPrefab });
        em.AddComponentData(subArea, new Game.Areas.Area());
        em.AddComponentData(subArea, new Game.Common.Owner { m_Owner = bld });
        em.Buffer(subArea,
            new Game.Areas.Node { m_Position = areaP0A },
            new Game.Areas.Node { m_Position = areaP1A },
            new Game.Areas.Node { m_Position = areaP2A });
        em.Buffer(bld, new Game.Areas.SubArea { m_Area = subArea });

        // External road at destination B whose ConnectedNode still points at subNodeStart
        Entity streetNode0 = MakeNetNodeWithPrefab(em, 58020, netPrefab, new float3(70f, 0f, 95f));
        Entity streetNode1 = MakeNetNodeWithPrefab(em, 58021, netPrefab, new float3(95f, 0f, 95f));
        Entity streetAtB = MakeRoadEdge3D(em, 58022, netPrefab, streetNode0, streetNode1, new float3(70f, 0f, 95f), new float3(95f, 0f, 95f));
        Entity keepExternalNode = MakeNetNodeWithPrefab(em, 58023, netPrefab, new float3(82f, 0f, 95f));
        em.Buffer(streetAtB,
            new Game.Net.ConnectedNode { m_Node = subNodeStart, m_CurvePosition = 0.4f },
            new Game.Net.ConnectedNode { m_Node = keepExternalNode, m_CurvePosition = 0.6f });
        em.Buffer(subNodeStart, new Game.Net.ConnectedEdge { m_Edge = subEdge }, new Game.Net.ConnectedEdge { m_Edge = streetAtB });

        // Simulate ObjectToolBaseSystem Temps during vanilla Relocate:
        // - tempRelocate on bld (Modify)
        // - TempFlags.Delete | Hidden on owned SubNet & SubArea (must NOT pollute DeletedSnapshot!)
        Entity tempRelocate = MakeStaticObject(em, 58011, bldPrefab, posB, building: true);
        em.AddComponentData(tempRelocate, new Game.Tools.Temp
        {
            m_Original = bld,
            m_Flags = Game.Tools.TempFlags.Modify | Game.Tools.TempFlags.Essential,
        });
        Entity tempDelSubEdge = MakeRoadEdge3D(em, 58030, netPrefab, subNodeStart, subNodeEnd, subStartA, subEndA);
        em.AddComponentData(tempDelSubEdge, new Game.Tools.Temp
        {
            m_Original = subEdge,
            m_Flags = Game.Tools.TempFlags.Delete | Game.Tools.TempFlags.Hidden,
        });
        Entity tempDelSubArea = em.Make(58031);
        em.AddComponentData(tempDelSubArea, new Game.Prefabs.PrefabRef { m_Prefab = areaPrefab });
        em.AddComponentData(tempDelSubArea, new Game.Tools.Temp
        {
            m_Original = subArea,
            m_Flags = Game.Tools.TempFlags.Delete | Game.Tools.TempFlags.Hidden,
        });

        UnityEngine.Time.frameCount = 2600;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);

        // Simulate vanilla ApplyObjectsSystem completing relocate to posB/rotB & moving owned hierarchy
        em.Set(bld, new Game.Objects.Transform { m_Position = posB, m_Rotation = rotB });
        em.Set(bld, new Game.Buildings.Building { m_RoadEdge = streetAtB, m_CurvePosition = 0.4f });
        em.Set(upgradeEnt, new Game.Objects.Transform { m_Position = ToB(upgPosA), m_Rotation = math.normalize(math.mul(deltaRot, upgRotA)) });
        em.Set(subNodeStart, new Game.Net.Node { m_Position = ToB(subStartA), m_Rotation = math.normalize(math.mul(deltaRot, rotA)) });
        em.Set(subNodeEnd, new Game.Net.Node { m_Position = ToB(subEndA), m_Rotation = math.normalize(math.mul(deltaRot, rotA)) });
        em.Set(subEdge, new Game.Net.Curve
        {
            m_Bezier = StraightLine(ToB(subStartA), ToB(subEndA)),
            m_Length = math.distance(ToB(subStartA), ToB(subEndA)),
        });
        em.Buffer(subArea,
            new Game.Areas.Node { m_Position = ToB(areaP0A) },
            new Game.Areas.Node { m_Position = ToB(areaP1A) },
            new Game.Areas.Node { m_Position = ToB(areaP2A) });
        em.DestroyEntity(tempRelocate);
        em.DestroyEntity(tempDelSubEdge);
        em.DestroyEntity(tempDelSubArea);

        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        GlobalUndoTransaction captured = globalUndo.PeekTopTransaction();
        Check(captured != null && captured.Kind == GlobalUndoActionKind.Relocate &&
              captured.RelocatePatches.Count == 1 && captured.CreatedEntities.Count == 0 && captured.DeletedSnapshot == null,
            "scenario 82: captured building relocate as pure Relocate step without owned SubNet/SubArea DeletedSnapshot pollution");

        // Also simulate stray Hidden component on building/upgrade to ensure in-place replay strips it cleanly
        em.AddComponentData(bld, new Game.Tools.Hidden());
        em.AddComponentData(upgradeEnt, new Game.Tools.Hidden());

        // Undo 1: true in-place rigid-body transform (ZERO CreationDefinition clones!), clears Hidden, prunes streetAtB
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 82: Undo 1 starts");
        var emittedDefs = new List<Game.Tools.CreationDefinition>();
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys, emittedDefs);

        Check(emittedDefs.Count == 0,
            "scenario 82: Undo 1 emits ZERO CreationDefinition carriers (no faded duplicate building)");
        Check(math.distancesq(em.GetComponentData<Game.Objects.Transform>(bld).m_Position, posA) < 1e-4f &&
              math.abs(math.dot(em.GetComponentData<Game.Objects.Transform>(bld).m_Rotation.value, rotA.value)) > 0.9999f &&
              !em.HasComponent<Game.Tools.Hidden>(bld) &&
              em.HasComponent<Game.Common.Updated>(bld),
            "scenario 82: Undo 1 moves building to posA/rotA in-place, clears Hidden, and marks Updated");
        Check(math.distancesq(em.GetComponentData<Game.Objects.Transform>(upgradeEnt).m_Position, upgPosA) < 1e-3f &&
              !em.HasComponent<Game.Tools.Hidden>(upgradeEnt) &&
              em.HasComponent<Game.Common.Updated>(upgradeEnt),
            "scenario 82: Undo 1 rigidly moves InstalledUpgrade back to posA, clears Hidden, and marks Updated");
        Check(math.distancesq(em.GetComponentData<Game.Net.Node>(subNodeStart).m_Position, subStartA) < 1e-3f &&
              math.distancesq(em.GetComponentData<Game.Net.Node>(subNodeEnd).m_Position, subEndA) < 1e-3f &&
              math.distancesq(em.GetComponentData<Game.Net.Curve>(subEdge).m_Bezier.a, subStartA) < 1e-3f &&
              math.distancesq(em.GetComponentData<Game.Net.Curve>(subEdge).m_Bezier.d, subEndA) < 1e-3f &&
              em.HasComponent<Game.Common.Updated>(subEdge) &&
              em.HasComponent<Game.Common.Updated>(subNodeStart),
            "scenario 82: Undo 1 rigidly transforms owned SubNet nodes and edge Curve back to posA");
        var restoredAreaNodes = em.GetBuffer<Game.Areas.Node>(subArea);
        Check(restoredAreaNodes.Length == 3 &&
              math.distancesq(restoredAreaNodes[0].m_Position, areaP0A) < 1e-3f &&
              math.distancesq(restoredAreaNodes[2].m_Position, areaP2A) < 1e-3f &&
              em.HasComponent<Game.Common.Updated>(subArea),
            "scenario 82: Undo 1 rigidly transforms owned SubArea polygon back to posA");
        var prunedStreetCn = em.GetBuffer<Game.Net.ConnectedNode>(streetAtB);
        Check(prunedStreetCn.Length == 1 && prunedStreetCn[0].m_Node == keepExternalNode &&
              em.HasComponent<Game.Common.Updated>(streetAtB),
            "scenario 82: Undo 1 prunes moved LocalConnect node from old street ConnectedNode buffer without dropping unrelated nodes");

        var refreshTargets = new List<UndoBuildingRefreshTarget>();
        Check(globalUndo.TryConsumeInPlaceBuildingRefresh(refreshTargets) && refreshTargets.Count == 1 &&
              refreshTargets[0].Prefab == bldPrefab && math.distancesq(refreshTargets[0].Position, posA) < 1e-4f,
            "scenario 82: Undo 1 queues building access refresh target at posA");
        Check(em.GetBuffer<Game.Buildings.InstalledUpgrade>(bld).Length == 1 &&
              em.GetBuffer<Game.Buildings.InstalledUpgrade>(bld)[0].m_Upgrade == upgradeEnt,
            "scenario 82: Undo 1 preserves InstalledUpgrade buffer in-place");
        Check(globalUndo.CanRedo(UndoAssetMask.All) && globalUndo.RedoHistoryDepth == 1,
            "scenario 82: Undo 1 populates symmetric Redo stack");

        // Redo 1: moves same entities back to posB/rotB in-place with ZERO CreationDefinition carriers
        Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 82: Redo 1 starts");
        emittedDefs.Clear();
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys, emittedDefs);
        Check(emittedDefs.Count == 0 &&
              math.distancesq(em.GetComponentData<Game.Objects.Transform>(bld).m_Position, posB) < 1e-4f &&
              math.distancesq(em.GetComponentData<Game.Objects.Transform>(upgradeEnt).m_Position, ToB(upgPosA)) < 1e-3f &&
              math.distancesq(em.GetComponentData<Game.Net.Node>(subNodeStart).m_Position, ToB(subStartA)) < 1e-3f &&
              math.distancesq(em.GetBuffer<Game.Areas.Node>(subArea)[0].m_Position, ToB(areaP0A)) < 1e-3f,
            "scenario 82: Redo 1 rigidly moves building, upgrade, SubNet, and SubArea back to posB in-place");
        Check(globalUndo.HistoryDepth == 1 && !globalUndo.CanRedo(UndoAssetMask.All),
            "scenario 82: Redo 1 restores Undo stack and clears Redo");

        // Undo 2: moves back to posA again
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 82: Undo 2 starts");
        emittedDefs.Clear();
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys, emittedDefs);
        Check(emittedDefs.Count == 0 &&
              math.distancesq(em.GetComponentData<Game.Objects.Transform>(bld).m_Position, posA) < 1e-4f &&
              math.distancesq(em.GetComponentData<Game.Net.Curve>(subEdge).m_Bezier.a, subStartA) < 1e-3f,
            "scenario 82: Undo 2 restores posA cleanly with zero duplicates");
    }

    private static void ScenarioBuildingRelocateConflictGuard()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var terrainSys = new Game.Simulation.TerrainSystem();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

        Entity bldPrefab = MakeObjectPrefab(em, 58100);
        float3 posA = new float3(5f, 0f, 5f);
        float3 posB = new float3(30f, 0f, 30f);
        float3 posC = new float3(60f, 0f, 60f);

        Entity bld = MakeStaticObject(em, 58110, bldPrefab, posA, building: true);
        Entity tRel = MakeStaticObject(em, 58111, bldPrefab, posB, building: true);
        em.AddComponentData(tRel, new Game.Tools.Temp { m_Original = bld, m_Flags = Game.Tools.TempFlags.Modify });

        UnityEngine.Time.frameCount = 2650;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.Set(bld, new Game.Objects.Transform { m_Position = posB, m_Rotation = quaternion.identity });
        em.DestroyEntity(tRel);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        // Simulate external Move It / manual relocation to posC
        em.Set(bld, new Game.Objects.Transform { m_Position = posC, m_Rotation = quaternion.identity });

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 83: Undo starts");
        var defs = new List<Game.Tools.CreationDefinition>();
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys, defs);
        var uiSnap = globalUndo.GetSelectiveUiSnapshot(UndoAssetMask.All, delUndo);
        Check(defs.Count == 0 && uiSnap.FinishedRestoredCount == 0 && uiSnap.FinishedSkippedCount == 1 &&
              globalUndo.RedoHistoryDepth == 0 &&
              math.distancesq(em.GetComponentData<Game.Objects.Transform>(bld).m_Position, posC) < 1e-4f,
            "scenario 83: external relocation triggers conflict skip cleanly with 0 carriers and 0 corrupt Redo");
    }

    private static void ScenarioDistrictModifyUndoRedoAndConflictGuard()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var terrainSys = new Game.Simulation.TerrainSystem();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Area Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

        Entity districtPrefab = MakeAreaPrefab(em, 58200);
        Entity policyPrefab = em.Make(58201);

        Entity district = em.Make(58210);
        em.AddComponentData(district, new Game.Prefabs.PrefabRef { m_Prefab = districtPrefab });
        em.AddComponentData(district, new Game.Areas.Area());
        em.AddComponentData(district, new Game.Areas.District());
        em.Buffer(district,
            new Game.Areas.Node { m_Position = new float3(0f, 0f, 0f) },
            new Game.Areas.Node { m_Position = new float3(40f, 0f, 0f) },
            new Game.Areas.Node { m_Position = new float3(40f, 0f, 40f) });
        em.Buffer(district,
            new Game.Tools.LocalNodeCache { m_Position = new float3(0f, 0f, 0f), m_ParentMesh = -1 },
            new Game.Tools.LocalNodeCache { m_Position = new float3(40f, 0f, 0f), m_ParentMesh = -1 },
            new Game.Tools.LocalNodeCache { m_Position = new float3(40f, 0f, 40f), m_ParentMesh = -1 });
        em.Buffer(district,
            new Game.Policies.Policy(policyPrefab, Game.Policies.PolicyFlags.Active, 1.5f));

        // Frame 1 & Frame 2 coalesced vertex drag in Area Tool
        Entity tArea = em.Make(58211);
        em.AddComponentData(tArea, new Game.Tools.Temp { m_Original = district, m_Flags = Game.Tools.TempFlags.Modify });
        toolSys.activeTool.brushing = true;
        UnityEngine.Time.frameCount = 2700;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.Buffer(district,
            new Game.Areas.Node { m_Position = new float3(0f, 0f, 0f) },
            new Game.Areas.Node { m_Position = new float3(60f, 0f, 0f) },
            new Game.Areas.Node { m_Position = new float3(40f, 0f, 40f) });
        globalUndo.OnPostApply(em, createdQ);

        UnityEngine.Time.frameCount = 2701;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.Buffer(district,
            new Game.Areas.Node { m_Position = new float3(0f, 0f, 0f) },
            new Game.Areas.Node { m_Position = new float3(80f, 0f, 0f) },
            new Game.Areas.Node { m_Position = new float3(40f, 0f, 40f) });
        em.Buffer(district,
            new Game.Tools.LocalNodeCache { m_Position = new float3(0f, 0f, 0f), m_ParentMesh = -1 },
            new Game.Tools.LocalNodeCache { m_Position = new float3(80f, 0f, 0f), m_ParentMesh = -1 },
            new Game.Tools.LocalNodeCache { m_Position = new float3(40f, 0f, 40f), m_ParentMesh = -1 });
        em.DestroyEntity(tArea);
        globalUndo.OnPostApply(em, createdQ);
        toolSys.activeTool.brushing = false;
        globalUndo.FlushOpenStroke();

        GlobalUndoTransaction captured = globalUndo.PeekTopTransaction();
        Check(captured != null && captured.Kind == GlobalUndoActionKind.District && captured.AreaDistrictChanges.Count == 1,
            "scenario 84: District vertex drag coalesces into 1 District modify change");

        // Undo -> restores original vertex (40,0,0) and preserves Policy buffer
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 84: Undo starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
        var restoredNodes = em.GetBuffer<Game.Areas.Node>(district);
        var restoredCache = em.GetBuffer<Game.Tools.LocalNodeCache>(district);
        var livePolicies = em.GetBuffer<Game.Policies.Policy>(district);
        Check(restoredNodes.Length == 3 && math.distancesq(restoredNodes[1].m_Position, new float3(40f, 0f, 0f)) < 1e-4f &&
              restoredCache.Length == 3 && math.distancesq(restoredCache[1].m_Position, new float3(40f, 0f, 0f)) < 1e-4f,
            "scenario 84: Undo restores original Node and LocalNodeCache positions in-place");
        Check(livePolicies.Length == 1 && livePolicies[0].m_Policy == policyPrefab && livePolicies[0].m_Adjustment == 1.5f,
            "scenario 84: District Policy buffer stays intact in-place");
        Check(em.HasComponent<Game.Common.Updated>(district) && globalUndo.CanRedo(UndoAssetMask.All),
            "scenario 84: District marked Updated and Redo populated");

        // Redo -> restores (80,0,0)
        Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 84: Redo starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
        Check(math.distancesq(em.GetBuffer<Game.Areas.Node>(district)[1].m_Position, new float3(80f, 0f, 0f)) < 1e-4f &&
              globalUndo.HistoryDepth == 1,
            "scenario 84: Redo moves vertex back to (80,0,0) and restores Undo step");

        // Conflict guard: mutate vertex externally to (120,0,0) before Undo 2
        em.Buffer(district,
            new Game.Areas.Node { m_Position = new float3(0f, 0f, 0f) },
            new Game.Areas.Node { m_Position = new float3(120f, 0f, 0f) },
            new Game.Areas.Node { m_Position = new float3(40f, 0f, 40f) });
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 84: conflicted Undo 2 starts");
        ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
        var uiSnap = globalUndo.GetSelectiveUiSnapshot(UndoAssetMask.All, delUndo);
        Check(uiSnap.FinishedRestoredCount == 0 && uiSnap.FinishedSkippedCount == 1 &&
              globalUndo.RedoHistoryDepth == 0 &&
              math.distancesq(em.GetBuffer<Game.Areas.Node>(district)[1].m_Position, new float3(120f, 0f, 0f)) < 1e-4f,
            "scenario 84: external boundary edit triggers conflict skip without overwriting (120,0,0)");
    }

    private static void ScenarioOverlayDistrictCreateDeleteUndoRedo()
    {
        // Case A: 1.7.0f1 OverlayDistrict Create (seedless!) Undo -> Redo (with policy preservation) -> Undo
        {
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var terrainSys = new Game.Simulation.TerrainSystem();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Area Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
            var permCreatedQ = em.CreateEntityQuery(
                ComponentType.ReadOnly<Game.Common.Created>(),
                ComponentType.ReadOnly<Game.Prefabs.PrefabRef>(),
                ComponentType.Exclude<Game.Common.Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>());

            Entity overlayPrefab = MakeAreaPrefab(em, 58300);
            Entity policyPrefab = em.Make(58301);

            Entity park = em.Make(58310);
            em.AddComponentData(park, new Game.Prefabs.PrefabRef { m_Prefab = overlayPrefab });
            em.AddComponentData(park, new Game.Areas.Area());
            em.AddComponentData(park, new Game.Areas.OverlayDistrict());
            em.Buffer(park,
                new Game.Areas.Node { m_Position = new float3(10f, 0f, 10f) },
                new Game.Areas.Node { m_Position = new float3(30f, 0f, 10f) },
                new Game.Areas.Node { m_Position = new float3(30f, 0f, 30f) });
            em.AddComponentData(park, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });

            UnityEngine.Time.frameCount = 2750;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.RemoveComponent<Game.Tools.Temp>(park);
            em.AddComponentData(park, new Game.Common.Created());
            em.AddComponentData(park, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            em.RemoveComponent<Game.Common.Created>(park);
            em.RemoveComponent<Game.Common.Applied>(park);

            // Simulate player enabling a park policy on the newly created OverlayDistrict before Undoing
            em.Buffer(park, new Game.Policies.Policy(policyPrefab, Game.Policies.PolicyFlags.Active, 2.0f));

            Check(globalUndo.PeekTopTransaction()?.Kind == GlobalUndoActionKind.District,
                "scenario 85A: Area Tool OverlayDistrict create records District step");

            // Undo 1: marks park Deleted and snapshots nodes + policy for Redo
            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 85A: Undo 1 starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
            Check(em.HasComponent<Game.Common.Deleted>(park) && globalUndo.CanRedo(UndoAssetMask.All),
                "scenario 85A: Undo 1 marks seedless OverlayDistrict Deleted and prepares Redo");
            em.DestroyEntity(park);

            // Redo 1: emits CreationDefinition + Node[] + ExpectArea (seedless!), observes recreated park, restores Policy!
            Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 85A: Redo 1 starts");
            var barrier = new Game.Tools.ToolOutputBarrier();
            Entity recreatedPark = Entity.Null;
            for (int iter = 0; iter < 10; iter++)
            {
                barrier.ClearBuffer();
                UnityEngine.Time.frameCount++;
                bool ticked = globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
                var defs = ReadEmittedComponents<Game.Tools.CreationDefinition>(barrier.CurrentBuffer);
                if (defs.Count == 1 && defs[0].m_Prefab == overlayPrefab)
                {
                    recreatedPark = em.CreateEntity();
                    em.AddComponentData(recreatedPark, new Game.Prefabs.PrefabRef { m_Prefab = overlayPrefab });
                    em.AddComponentData(recreatedPark, new Game.Areas.Area());
                    em.AddComponentData(recreatedPark, new Game.Areas.OverlayDistrict());
                    em.Buffer(recreatedPark,
                        new Game.Areas.Node { m_Position = new float3(10f, 0f, 10f) },
                        new Game.Areas.Node { m_Position = new float3(30f, 0f, 10f) },
                        new Game.Areas.Node { m_Position = new float3(30f, 0f, 30f) });
                    em.AddBuffer<Game.Policies.Policy>(recreatedPark);
                    em.AddComponentData(recreatedPark, new Game.Common.Created());
                    globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
                }
                if (completed || !ticked) break;
            }
            for (int f = 0; f < 5 && globalUndo.Remaps.HasPending; f++)
            {
                UnityEngine.Time.frameCount++;
                globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
            }
            Check(recreatedPark != Entity.Null &&
                  em.GetBuffer<Game.Policies.Policy>(recreatedPark).Length == 1 &&
                  em.GetBuffer<Game.Policies.Policy>(recreatedPark)[0].m_Policy == policyPrefab,
                "scenario 85A: Redo 1 recreated seedless OverlayDistrict via ExpectArea and restored Policy buffer");

            // Undo 2: resolves remapped Entity and deletes recreatedPark cleanly
            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 85A: Undo 2 starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
            Check(em.HasComponent<Game.Common.Deleted>(recreatedPark),
                "scenario 85A: Undo 2 resolves remapped seedless OverlayDistrict and deletes it");
        }

        // Case B: Bulldoze Tool deletes OverlayDistrict with policies -> Undo recreates + restores Policy -> Redo deletes
        {
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var terrainSys = new Game.Simulation.TerrainSystem();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Bulldoze Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
            var permCreatedQ = em.CreateEntityQuery(
                ComponentType.ReadOnly<Game.Common.Created>(),
                ComponentType.ReadOnly<Game.Prefabs.PrefabRef>(),
                ComponentType.Exclude<Game.Common.Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>());

            Entity overlayPrefab = MakeAreaPrefab(em, 58400);
            Entity policyPrefab = em.Make(58401);

            Entity park = em.Make(58410);
            em.AddComponentData(park, new Game.Prefabs.PrefabRef { m_Prefab = overlayPrefab });
            em.AddComponentData(park, new Game.Areas.Area());
            em.AddComponentData(park, new Game.Areas.OverlayDistrict());
            em.Buffer(park,
                new Game.Areas.Node { m_Position = new float3(50f, 0f, 50f) },
                new Game.Areas.Node { m_Position = new float3(70f, 0f, 50f) },
                new Game.Areas.Node { m_Position = new float3(70f, 0f, 70f) });
            em.Buffer(park, new Game.Policies.Policy(policyPrefab, Game.Policies.PolicyFlags.Active, 0f));

            // BulkDelete capture must still exclude OverlayDistrict (preserving Scenario 48 invariant)
            var bulkPlan = Cascade.Plan(em, new[] { park });
            Check(delUndo.CaptureDetachedSnapshot(em, bulkPlan).TotalCount == 0,
                "scenario 85B: BulkDelete capture still ignores OverlayDistrict");

            Entity tDel = em.Make(58411);
            em.AddComponentData(tDel, new Game.Tools.Temp { m_Original = park, m_Flags = Game.Tools.TempFlags.Delete });

            UnityEngine.Time.frameCount = 2800;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.DestroyEntity(park);
            em.DestroyEntity(tDel);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            Check(globalUndo.PeekTopTransaction()?.Kind == GlobalUndoActionKind.District,
                "scenario 85B: Bulldoze Tool deleting OverlayDistrict records District step");

            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 85B: Undo starts");
            var barrier = new Game.Tools.ToolOutputBarrier();
            Entity rebuiltPark = Entity.Null;
            for (int iter = 0; iter < 10; iter++)
            {
                barrier.ClearBuffer();
                UnityEngine.Time.frameCount++;
                bool ticked = globalUndo.TickReplay(em, barrier, terrainSys, null, null, null, delUndo, out bool completed, isLeftHandTraffic: false);
                var defs = ReadEmittedComponents<Game.Tools.CreationDefinition>(barrier.CurrentBuffer);
                if (defs.Count == 1 && defs[0].m_Prefab == overlayPrefab)
                {
                    rebuiltPark = em.CreateEntity();
                    em.AddComponentData(rebuiltPark, new Game.Prefabs.PrefabRef { m_Prefab = overlayPrefab });
                    em.AddComponentData(rebuiltPark, new Game.Areas.Area());
                    em.AddComponentData(rebuiltPark, new Game.Areas.OverlayDistrict());
                    em.Buffer(rebuiltPark,
                        new Game.Areas.Node { m_Position = new float3(50f, 0f, 50f) },
                        new Game.Areas.Node { m_Position = new float3(70f, 0f, 50f) },
                        new Game.Areas.Node { m_Position = new float3(70f, 0f, 70f) });
                    em.AddComponentData(rebuiltPark, new Game.Common.Created());
                    globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
                }
                if (completed || !ticked) break;
            }
            for (int f = 0; f < 5 && globalUndo.Remaps.HasPending; f++)
            {
                UnityEngine.Time.frameCount++;
                globalUndo.Remaps.Observe(em, permCreatedQ, UnityEngine.Time.frameCount);
            }
            Check(rebuiltPark != Entity.Null &&
                  em.HasBuffer<Game.Policies.Policy>(rebuiltPark) &&
                  em.GetBuffer<Game.Policies.Policy>(rebuiltPark).Length == 1 &&
                  em.GetBuffer<Game.Policies.Policy>(rebuiltPark)[0].m_Policy == policyPrefab,
                "scenario 85B: Undo recreates OverlayDistrict and restores Policy buffer via ExpectArea");

            Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 85B: Redo starts");
            ReplayGlobalUndoToCompletion(em, globalUndo, delUndo, terrainSys);
            Check(em.HasComponent<Game.Common.Deleted>(rebuiltPark),
                "scenario 85B: Redo deletes recreated OverlayDistrict");
        }
    }

    private static void ScenarioRelocateAndDistrictTrackToggles()
    {
        bool origRelocate = Mod.Settings.UndoTrackRelocate;
        bool origDistrict = Mod.Settings.UndoTrackAreaDistrict;
        try
        {
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

            Entity bldPrefab = MakeObjectPrefab(em, 58500);
            Entity bld = MakeStaticObject(em, 58510, bldPrefab, new float3(0f, 0f, 0f), building: true);
            Entity areaPrefab = MakeAreaPrefab(em, 58501);
            Entity district = em.Make(58520);
            em.AddComponentData(district, new Game.Prefabs.PrefabRef { m_Prefab = areaPrefab });
            em.AddComponentData(district, new Game.Areas.Area());
            em.AddComponentData(district, new Game.Areas.District());
            em.Buffer(district,
                new Game.Areas.Node { m_Position = new float3(0f, 0f, 0f) },
                new Game.Areas.Node { m_Position = new float3(20f, 0f, 0f) },
                new Game.Areas.Node { m_Position = new float3(20f, 0f, 20f) });

            Mod.Settings.UndoTrackRelocate = false;
            Mod.Settings.UndoTrackAreaDistrict = false;

            // Relocate when UndoTrackRelocate=false -> ignored
            Entity tRel = MakeStaticObject(em, 58511, bldPrefab, new float3(25f, 0f, 0f), building: true);
            em.AddComponentData(tRel, new Game.Tools.Temp { m_Original = bld, m_Flags = Game.Tools.TempFlags.Modify });
            UnityEngine.Time.frameCount = 2900;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.Set(bld, new Game.Objects.Transform { m_Position = new float3(25f, 0f, 0f), m_Rotation = quaternion.identity });
            em.DestroyEntity(tRel);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            Check(globalUndo.HistoryDepth == 0, "scenario 86: UndoTrackRelocate=false ignores building relocate");

            // District edit when UndoTrackAreaDistrict=false -> ignored
            toolSys.activeTool.toolID = "Area Tool";
            Entity tArea = em.Make(58521);
            em.AddComponentData(tArea, new Game.Tools.Temp { m_Original = district, m_Flags = Game.Tools.TempFlags.Modify });
            UnityEngine.Time.frameCount = 2910;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.Buffer(district,
                new Game.Areas.Node { m_Position = new float3(0f, 0f, 0f) },
                new Game.Areas.Node { m_Position = new float3(40f, 0f, 0f) },
                new Game.Areas.Node { m_Position = new float3(20f, 0f, 20f) });
            em.DestroyEntity(tArea);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            Check(globalUndo.HistoryDepth == 0, "scenario 86: UndoTrackAreaDistrict=false ignores district edit");

            // Build toggle still works while Relocate and District toggles are disabled
            toolSys.activeTool.toolID = "Object Tool";
            Entity bldNew = MakeStaticObject(em, 58530, bldPrefab, new float3(50f, 0f, 50f), building: true);
            em.AddComponentData(bldNew, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 2920;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.RemoveComponent<Game.Tools.Temp>(bldNew);
            em.AddComponentData(bldNew, new Game.Common.Created());
            em.AddComponentData(bldNew, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            Check(globalUndo.HistoryDepth == 1 && globalUndo.PeekTopTransaction().Kind == GlobalUndoActionKind.Build,
                "scenario 86: Build still records cleanly when Relocate and District tracking are off");
        }
        finally
        {
            Mod.Settings.UndoTrackRelocate = origRelocate;
            Mod.Settings.UndoTrackAreaDistrict = origDistrict;
        }
    }

    private static void ScenarioConsecutiveUndoRefreshAndSubAreaHeal()
    {
        var world = new World();
        var em = world.EntityManager;
        var refresh = new ConnectionRefreshCoordinator(world);
        var barrier = new Game.Tools.ToolOutputBarrier();

        Entity carWarnPrefab = em.Make(59001);
        Entity pedWarnPrefab = em.Make(59002);
        Entity roadWarnPrefab = em.Make(59003);
        Entity trafficCfg = em.Make(59004);
        em.AddComponentData(trafficCfg, new Game.Prefabs.TrafficConfigurationData
        {
            m_CarConnectionNotification = carWarnPrefab,
            m_PedestrianConnectionNotification = pedWarnPrefab,
            m_RoadConnectionNotification = roadWarnPrefab,
        });

        Entity bldPrefab = MakeObjectPrefab(em, 59010);
        Entity netPrefab = MakeNetPrefab(em, 59011);
        Entity areaPrefab = MakeAreaPrefab(em, 59012);

        // External road with stale ConnectedEdge entry to building's internal LocalConnect node
        Entity streetStart = MakeNetNodeWithPrefab(em, 59015, netPrefab, new float3(-20f, 0f, 0f));
        Entity streetEnd = MakeNetNodeWithPrefab(em, 59016, netPrefab, new float3(20f, 0f, 0f));
        Entity extStreet = MakeRoadEdge3D(em, 59017, netPrefab, streetStart, streetEnd, new float3(-20f, 0f, 0f), new float3(20f, 0f, 0f));

        // Building with owned internal driveway SubNet, internally-wired LocalConnect node, SubArea, and SubLane SubObject
        Entity bld = MakeStaticObject(em, 59020, bldPrefab, new float3(0f, 0f, 15f), building: true);
        em.Set(bld, new Game.Buildings.Building { m_RoadEdge = extStreet, m_CurvePosition = 0.5f });

        Entity pedIcon = em.Make(59021);
        em.AddComponentData(pedIcon, new Game.Prefabs.PrefabRef { m_Prefab = pedWarnPrefab });
        em.AddBuffer<Game.Notifications.IconElement>(bld).Add(new Game.Notifications.IconElement { m_Icon = pedIcon });

        Entity drvStart = MakeNetNodeWithPrefab(em, 59022, netPrefab, new float3(-4f, 0f, 12f));
        em.AddComponentData(drvStart, new Game.Common.Owner { m_Owner = bld });
        Entity drvEnd = MakeNetNodeWithPrefab(em, 59023, netPrefab, new float3(4f, 0f, 12f));
        em.AddComponentData(drvEnd, new Game.Common.Owner { m_Owner = bld });
        Entity drvEdge = MakeRoadEdge3D(em, 59024, netPrefab, drvStart, drvEnd, new float3(-4f, 0f, 12f), new float3(4f, 0f, 12f));
        em.AddComponentData(drvEdge, new Game.Common.Owner { m_Owner = bld });

        // Internally-wired parking/walkway LocalConnect node connected as a middle node on drvEdge AND stale on extStreet
        Entity lcInternal = MakeNetNodeWithPrefab(em, 59025, netPrefab, new float3(0f, 0f, 12f));
        em.AddComponentData(lcInternal, new Game.Common.Owner { m_Owner = bld });
        em.AddComponentData(lcInternal, new Game.Net.LocalConnect());
        em.Buffer(lcInternal,
            new Game.Net.ConnectedEdge { m_Edge = drvEdge },
            new Game.Net.ConnectedEdge { m_Edge = extStreet });

        // Internal non-LocalConnect SubLane junction node (safe to refresh in Stage 2)
        Entity internalLaneNode = MakeNetNodeWithPrefab(em, 59026, netPrefab, new float3(2f, 0f, 16f));
        em.AddComponentData(internalLaneNode, new Game.Common.Owner { m_Owner = bld });
        em.AddBuffer<Game.Net.SubLane>(internalLaneNode);

        em.Buffer(bld,
            new Game.Net.SubNet { m_SubNet = drvEdge },
            new Game.Net.SubNet { m_SubNet = lcInternal },
            new Game.Net.SubNet { m_SubNet = internalLaneNode });

        Entity subArea = em.Make(59027);
        em.AddComponentData(subArea, new Game.Prefabs.PrefabRef { m_Prefab = areaPrefab });
        em.AddComponentData(subArea, new Game.Areas.Area());
        em.AddComponentData(subArea, new Game.Common.Owner { m_Owner = bld });
        em.Buffer(bld, new Game.Areas.SubArea { m_Area = subArea });

        Entity laneSubObj = MakeStaticObject(em, 59028, bldPrefab, new float3(3f, 0f, 14f), building: false);
        em.AddComponentData(laneSubObj, new Game.Common.Owner { m_Owner = bld });
        em.AddBuffer<Game.Net.SubLane>(laneSubObj);
        em.Buffer(bld, new Game.Objects.SubObject { m_SubObject = laneSubObj });

        // 1. Stage 1 MarkBuildingExternalHookup skips internally-wired LocalConnect nodes so external streets cannot steal them
        barrier.ClearBuffer();
        var stage1Marked = new HashSet<Entity>();
        var stage1LocalNodes = new List<Entity>();
        var stage1Streets = new List<Entity>();
        refresh.MarkBuildingExternalHookup(
            barrier.CreateCommandBuffer(), stage1Marked, bld,
            includeUpgrades: true, includeInternalEdges: false, skipInternallyWiredLocalNodes: true,
            stage1LocalNodes, new HashSet<Entity>(), stage1Streets, new HashSet<Entity>());
        Check(!stage1LocalNodes.Contains(lcInternal) &&
              !barrier.CurrentBuffer.Commands.Any(c => c.Entity == lcInternal && c.Type == typeof(Game.Common.Updated)),
            "scenario 87: Stage 1 skips internally-wired LocalConnect node so external streets cannot steal it");

        // 2. Stage 2 & Stage 3A/3B: Stage 2 marks SubArea, SubLane SubObject, and non-LocalConnect internal lane node;
        //    Stage 3A purges ALL existing ConnectedEdges (including extStreet & drvEdge) on LocalConnect nodes.
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var buildingsField = typeof(ConnectionRefreshCoordinator).GetField("m_UndoAccessRefreshBuildings", flags);
        var passesField = typeof(ConnectionRefreshCoordinator).GetField("m_UndoAccessPassesRemaining", flags);
        var diagDelayField = typeof(ConnectionRefreshCoordinator).GetField("m_UndoDiagDelayFrames", flags);
        var attemptsField = typeof(ConnectionRefreshCoordinator).GetField("m_IsolatedHealAttempts", flags);

        var refreshBuildings = (Dictionary<Entity, bool>)buildingsField.GetValue(refresh);
        refreshBuildings[bld] = true;
        passesField.SetValue(refresh, 4);
        diagDelayField.SetValue(refresh, 1);

        // Pass 1 (Stage 2)
        barrier.ClearBuffer();
        refresh.Advance(barrier);
        Check(barrier.CurrentBuffer.Commands.Any(c => c.Entity == subArea && c.Type == typeof(Game.Common.Updated)) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == laneSubObj && c.Type == typeof(Game.Common.Updated)) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == internalLaneNode && c.Type == typeof(Game.Common.Updated)) &&
              !barrier.CurrentBuffer.Commands.Any(c => c.Entity == lcInternal),
            "scenario 87: Stage 2 refreshes SubArea, SubLane SubObject, and non-LocalConnect internal node while staying LocalConnect-free");

        // Advance to Pass 2 -> queues bld -> advance to Stage 3A
        for (int i = 0; i < 4; i++) { barrier.ClearBuffer(); refresh.Advance(barrier); }
        Check(refresh.IsolatedHealQueueCount == 1, "scenario 87: Pass 2 enqueues warned building into isolated heal");
        for (int i = 0; i < 4; i++) { barrier.ClearBuffer(); refresh.Advance(barrier); }
        Check(barrier.CurrentBuffer != null &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == lcInternal && c.Type == typeof(Game.Common.Updated)) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == drvEdge && c.Type == typeof(Game.Common.Updated)) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == extStreet && c.Type == typeof(Game.Common.Updated)),
            "scenario 87: Stage 3A marks LocalConnect node and ALL existing ConnectedEdges Updated to clear stale lockouts");

        // Advance to Stage 3B finalize pass
        for (int i = 0; i < 4; i++) { barrier.ClearBuffer(); refresh.Advance(barrier); }

        // 3. Simulate consecutive Undo exhaustion past attempt cap -> Schedule() resets attempts so consecutive Undo never starves
        var attempts = (Dictionary<Entity, int>)attemptsField.GetValue(refresh);
        attempts[bld] = 99;
        var delUndo = new SnapshotReplay();
        var history = new GlobalUndoManager();
        var pendingBldField = typeof(SnapshotReplay).GetField("m_PendingRefreshBuildings", flags);
        ((List<UndoBuildingRefreshTarget>)pendingBldField.GetValue(delUndo)).Add(
            new UndoBuildingRefreshTarget(bldPrefab, new float3(0f, 0f, 15f), quaternion.identity, "consecutive", extStreet));
        refresh.Schedule(delUndo, history);
        Check(attempts.Count == 0,
            "scenario 87: consecutive undo Schedule() resets m_IsolatedHealAttempts so previously healed buildings re-heal");

        // Also re-run Stage 2 + Pass 2 on bld after Stage 1 settles to confirm it enters IsolatedHealQueue again
        var refreshDelayField = typeof(ConnectionRefreshCoordinator).GetField("m_UndoRefreshDelayFrames", flags);
        var pendingTargetsField = typeof(ConnectionRefreshCoordinator).GetField("m_UndoRefreshBuildingTargets", flags);
        refreshDelayField.SetValue(refresh, 0);
        ((List<UndoBuildingRefreshTarget>)pendingTargetsField.GetValue(refresh)).Clear();
        passesField.SetValue(refresh, 4);
        diagDelayField.SetValue(refresh, 1);
        barrier.ClearBuffer();
        refresh.Advance(barrier); // Stage 2 Pass 1
        for (int i = 0; i < 4; i++) { barrier.ClearBuffer(); refresh.Advance(barrier); } // Pass 2
        Check(refresh.IsolatedHealQueueCount == 1,
            "scenario 87: previously healed building cleanly re-enters Stage 3A heal queue after consecutive undo");
    }

    private static void ScenarioWholeBuildingTempApplySingleAndConsecutive()
    {
        var em = new EntityManager();
        var replay = new SnapshotReplay { UseTempModeForBuildingUnits = true };
        var terrainSys = new Game.Simulation.TerrainSystem
        {
            Data = new Game.Simulation.TerrainHeightData { isCreated = true, HeightSampler = pos => 10f + pos.x * 0.1f },
        };

        Entity bldPrefabA = MakeObjectPrefab(em, 59100);
        Entity bldPrefabB = MakeObjectPrefab(em, 59101);
        Entity upgPrefab = MakeObjectPrefab(em, 59102);
        Entity areaPrefab = MakeAreaPrefab(em, 59103);
        Entity flatNetPrefab = MakeNetPrefab(em, 59104);
        em.Set(flatNetPrefab, new Game.Prefabs.NetGeometryData { m_Flags = Game.Net.GeometryFlags.FlattenTerrain });
        Entity groundNetPrefab = MakeNetPrefab(em, 59105);

        em.Buffer(bldPrefabA,
            new Game.Prefabs.SubNet
            {
                m_Prefab = flatNetPrefab,
                m_Curve = new Colossal.Mathematics.Bezier4x3(new float3(0f, 0f, 0f), new float3(2f, 0f, 0f), new float3(4f, 0f, 0f), new float3(6f, 0f, 0f)),
                m_NodeIndex = new int2(0, 1),
                m_ParentMesh = new int2(-1, -1),
            },
            new Game.Prefabs.SubNet
            {
                m_Prefab = groundNetPrefab,
                m_Curve = new Colossal.Mathematics.Bezier4x3(new float3(6f, 0f, 0f), new float3(8f, 0f, 0f), new float3(10f, 0f, 0f), new float3(12f, 0f, 0f)),
                m_NodeIndex = new int2(1, 2),
                m_ParentMesh = new int2(-1, -1),
            });
        em.Buffer(upgPrefab,
            new Game.Prefabs.SubNet
            {
                m_Prefab = groundNetPrefab,
                m_Curve = new Colossal.Mathematics.Bezier4x3(new float3(0f, 0f, 0f), new float3(1f, 0f, 0f), new float3(2f, 0f, 0f), new float3(3f, 0f, 0f)),
                m_NodeIndex = new int2(0, 1),
                m_ParentMesh = new int2(-1, -1),
            });
        em.Buffer(bldPrefabB,
            new Game.Prefabs.SubNet
            {
                m_Prefab = flatNetPrefab,
                m_Curve = new Colossal.Mathematics.Bezier4x3(new float3(0f, 0f, 0f), new float3(2f, 0f, 0f), new float3(4f, 0f, 0f), new float3(6f, 0f, 0f)),
                m_NodeIndex = new int2(0, 1),
                m_ParentMesh = new int2(-1, -1),
            });

        // Building A (with SubArea, 2 PrefabSubNets, physical Upgrade + upgrade SubArea + upgrade PrefabSubNet)
        Entity bldA = MakeStaticObject(em, 59110, bldPrefabA, new float3(20f, 12f, 20f), building: true);
        Entity bldAArea = em.Make(59111);
        em.AddComponentData(bldAArea, new Game.Prefabs.PrefabRef { m_Prefab = areaPrefab });
        em.AddComponentData(bldAArea, new Game.Areas.Area());
        em.AddComponentData(bldAArea, new Game.Common.Owner { m_Owner = bldA });
        em.Buffer(bldAArea,
            new Game.Areas.Node { m_Position = new float3(15f, 12f, 15f) },
            new Game.Areas.Node { m_Position = new float3(25f, 12f, 15f) },
            new Game.Areas.Node { m_Position = new float3(25f, 12f, 25f) });
        em.Buffer(bldA, new Game.Areas.SubArea { m_Area = bldAArea });
        em.Buffer(bldA, new Game.Net.SubNet());

        Entity upgA = MakeStaticObject(em, 59112, upgPrefab, new float3(24f, 12f, 22f), building: false);
        em.AddComponentData(upgA, new Game.Buildings.ServiceUpgrade());
        em.AddComponentData(upgA, new Game.Common.Owner { m_Owner = bldA });
        Entity upgAArea = em.Make(59113);
        em.AddComponentData(upgAArea, new Game.Prefabs.PrefabRef { m_Prefab = areaPrefab });
        em.AddComponentData(upgAArea, new Game.Areas.Area());
        em.AddComponentData(upgAArea, new Game.Common.Owner { m_Owner = upgA });
        em.Buffer(upgAArea,
            new Game.Areas.Node { m_Position = new float3(23f, 12f, 21f) },
            new Game.Areas.Node { m_Position = new float3(26f, 12f, 21f) },
            new Game.Areas.Node { m_Position = new float3(26f, 12f, 24f) });
        em.Buffer(upgA, new Game.Areas.SubArea { m_Area = upgAArea });
        em.Buffer(upgA, new Game.Net.SubNet());
        em.Buffer(bldA, new Game.Buildings.InstalledUpgrade { m_Upgrade = upgA });
        em.Buffer(bldA, new Game.Objects.SubObject { m_SubObject = upgA });

        // Building B (separate building far away, should STILL get its own isolated 2-frame Temp cycle)
        Entity bldB = MakeStaticObject(em, 59120, bldPrefabB, new float3(200f, 30f, 200f), building: true);
        em.Buffer(bldB, new Game.Net.SubNet());

        var roots = new HashSet<Entity> { bldA, bldB };
        var submitted = new HashSet<Entity> { bldA, bldAArea, upgA, upgAArea, bldB };
        var plan = new DeletionPlan(roots, submitted, new HashSet<Entity>(), new HashSet<Entity>(), new HashSet<Entity>(), new Dictionary<Entity, Entity>());
        replay.CaptureBeforeDelete(em, plan);
        em.DestroyEntity(bldAArea);
        em.DestroyEntity(upgAArea);
        em.DestroyEntity(upgA);
        em.DestroyEntity(bldA);
        em.DestroyEntity(bldB);

        UnityEngine.Time.frameCount = 4000;
        Check(replay.StartUndo(UndoAssetMask.Buildings), "scenario 88: StartUndo succeeds");

        // Frame F (4000): emits ONLY Building A whole unit (root + SubArea + 2 SubNets + physical upgrade + upg SubArea + upg SubNet = 7 defs)
        var ecbF = new EntityCommandBuffer();
        Check(replay.Step(em, ecbF, terrainSys, null, false, out bool doneF) && !doneF,
            "scenario 88: Frame F emits Building A and does not complete early");
        Check(replay.ConsumeTempBuildingEmitted(),
            "scenario 88: Frame F signals ConsumeTempBuildingEmitted() == true");
        Check(!replay.ConsumeTempBuildingEmitted(),
            "scenario 88: ConsumeTempBuildingEmitted() resets after consumption");

        var frameFDefs = new List<Entity>();
        foreach (var cmd in ecbF.Commands)
        {
            if (cmd.Kind == EntityCommandBuffer.Kind.Create) frameFDefs.Add(cmd.Entity);
        }
        bool allHaveCarrier = true;
        bool nonePermanent = true;
        bool noneDeleted = true;
        bool allUpdated = true;
        bool sawBldA = false;
        bool sawBldB = false;
        foreach (Entity d in frameFDefs)
        {
            bool hasCarrier = ecbF.Commands.Any(c => c.Entity == d && c.Type == typeof(UndoRestoreCarrier));
            bool hasUpdated = ecbF.Commands.Any(c => c.Entity == d && c.Type == typeof(Game.Common.Updated));
            bool hasDeleted = ecbF.Commands.Any(c => c.Entity == d && c.Type == typeof(Game.Common.Deleted));
            var cdefCmd = ecbF.Commands.FirstOrDefault(c => c.Entity == d && c.Type == typeof(Game.Tools.CreationDefinition));
            if (!hasCarrier) allHaveCarrier = false;
            if (!hasUpdated) allUpdated = false;
            if (hasDeleted) noneDeleted = false;
            if (cdefCmd != null)
            {
                var cdef = (Game.Tools.CreationDefinition)cdefCmd.Value;
                if ((cdef.m_Flags & Game.Tools.CreationFlags.Permanent) != 0) nonePermanent = false;
                if (cdef.m_Prefab == bldPrefabA) sawBldA = true;
                if (cdef.m_Prefab == bldPrefabB) sawBldB = true;
            }
        }
        Check(frameFDefs.Count == 7 && sawBldA && !sawBldB,
            "scenario 88: Frame F emits all 7 Building A unit items and isolates Building B");
        Check(allHaveCarrier && allUpdated && nonePermanent && noneDeleted,
            "scenario 88: all Building A Temp definitions carry UndoRestoreCarrier+Updated with zero Permanent and zero Deleted");

        // Frame F+1 (4001): strictly reserved for ApplyTool -> Step() must wait
        UnityEngine.Time.frameCount = 4001;
        var ecbF1 = new EntityCommandBuffer();
        Check(!replay.Step(em, ecbF1, terrainSys, null, false, out bool doneF1) && !doneF1 && ecbF1.Commands.Count == 0,
            "scenario 88: Frame F+1 waits for ApplyTool without emitting Building B");

        // Frame F+2 (4002): emits Building B whole unit (root + 1 SubNet = 2 defs)
        UnityEngine.Time.frameCount = 4002;
        var ecbF2 = new EntityCommandBuffer();
        Check(replay.Step(em, ecbF2, terrainSys, null, false, out bool doneF2) && !doneF2,
            "scenario 88: Frame F+2 emits Building B");
        Check(replay.ConsumeTempBuildingEmitted(),
            "scenario 88: Frame F+2 signals ConsumeTempBuildingEmitted() == true");
        int bDefs = ecbF2.Commands.Count(c => c.Kind == EntityCommandBuffer.Kind.Create);
        bool bHasPermanent = ecbF2.Commands.Any(c => c.Type == typeof(Game.Tools.CreationDefinition) &&
            (((Game.Tools.CreationDefinition)c.Value).m_Flags & Game.Tools.CreationFlags.Permanent) != 0);
        bool bHasDeleted = ecbF2.Commands.Any(c => c.Type == typeof(Game.Common.Deleted));
        Check(bDefs == 2 && !bHasPermanent && !bHasDeleted,
            "scenario 88: Building B emits 2 Temp definitions with zero Permanent and zero Deleted");

        // Frame F+3 (4003): reserved for Building B's ApplyTool
        UnityEngine.Time.frameCount = 4003;
        var ecbF3 = new EntityCommandBuffer();
        Check(!replay.Step(em, ecbF3, terrainSys, null, false, out bool doneF3) && !doneF3,
            "scenario 88: Frame F+3 waits for Building B ApplyTool");

        // Frame F+4 (4004): completes snapshot & marks queued building targets RestoredViaTempApply == true
        UnityEngine.Time.frameCount = 4004;
        var ecbF4 = new EntityCommandBuffer();
        Check(replay.Step(em, ecbF4, terrainSys, null, false, out bool doneF4) && doneF4,
            "scenario 88: Frame F+4 completes snapshot cleanly after both 2-frame Temp cycles");
        var refreshTargets = new List<UndoBuildingRefreshTarget>();
        Check(replay.TryConsumeConnectionRefresh(refreshTargets, null) &&
              refreshTargets.Count == 2 &&
              refreshTargets.All(t => t.RestoredViaTempApply),
            "scenario 88: queued refresh targets are flagged RestoredViaTempApply == true");
    }

    private static void ScenarioTempBuildingApplyLifecycleAndGuard()
    {
        bool prevRuntime = Mod.RuntimeActive;
        var prevReplay = Mod.Replay;
        try
        {
            Mod.RuntimeActive = true;

            var world = new World();
            var em = world.EntityManager;
            var tools = world.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
            var activeTool = new Game.Tools.ToolBaseSystem { toolID = "Bulldoze Tool" };
            tools.activeTool = activeTool;
            tools.actionMode = Game.GameMode.Game;

            var replaySys = world.GetOrCreateSystemManaged<UndoReplaySystem>();
            var guardSys = world.GetOrCreateSystemManaged<UndoTempGuardSystem>();
            replaySys.CreateForTest();
            guardSys.CreateForTest();

            // Record a single bulldozed building through the standard OnPreApply -> OnPostApply flow
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
            Entity bldPrefab = MakeObjectPrefab(em, 59200);
            Entity bld = MakeStaticObject(em, 59210, bldPrefab, new float3(40f, 10f, 40f), building: true);
            em.Buffer(bld, new Game.Net.SubNet());
            Entity tempDel = MakeStaticObject(em, 59211, bldPrefab, new float3(40f, 10f, 40f), building: true);
            em.AddComponentData(tempDel, new Game.Tools.Temp { m_Original = bld, m_Flags = Game.Tools.TempFlags.Delete });

            UnityEngine.Time.frameCount = 4990;
            replaySys.History.OnPreApply(em, tools, replaySys.Snapshots, tempQ, zoneQ);
            em.DestroyEntity(tempDel);
            em.DestroyEntity(bld);
            replaySys.History.OnPostApply(em, createdQ);
            replaySys.History.FlushOpenStroke();
            Check(replaySys.History.HistoryDepth == 1, "scenario 89: recorded bulldozed building into History");

            // Pre-existing foreign cursor definition from Bulldoze Tool on Frame F (5000)
            Entity foreignDefF = em.Make(59220);
            em.AddComponentData(foreignDefF, new Game.Tools.CreationDefinition
            {
                m_Original = em.Make(59221),
                m_Flags = Game.Tools.CreationFlags.Delete,
            });
            em.AddComponentData(foreignDefF, new Game.Common.Updated());

            UnityEngine.Time.frameCount = 5000;
            Check(replaySys.RequestUndo(), "scenario 89: RequestUndo starts single-building Temp undo");
            replaySys.UpdateForTest();

            Check(activeTool.applyMode == Game.Tools.ApplyMode.Clear,
                "scenario 89: Frame F forces activeTool.applyMode = ApplyMode.Clear to flush stray cursor Temps");
            Check(replaySys.SuppressCapture && replaySys.IsTempGuardActiveForFrame(5000),
                "scenario 89: Frame F enables SuppressCapture and PostTool TempGuard");

            // Simulate ToolOutputBarrier playback of Frame F definitions into EntityManager
            var barrier = world.GetOrCreateSystemManaged<Game.Tools.ToolOutputBarrier>();
            Entity undoCarrier = Entity.Null;
            foreach (var cmd in barrier.CurrentBuffer.Commands)
            {
                if (cmd.Kind == EntityCommandBuffer.Kind.Create)
                {
                    em.RawCreate(cmd.Entity.Index);
                    undoCarrier = cmd.Entity;
                }
                else if (cmd.Kind == EntityCommandBuffer.Kind.AddComponent)
                {
                    em.Components(cmd.Entity)[cmd.Type] = cmd.Value;
                }
            }
            Check(undoCarrier != Entity.Null && em.HasComponent<UndoRestoreCarrier>(undoCarrier),
                "scenario 89: Frame F materialized UndoRestoreCarrier CreationDefinition");

            // PostTool UndoTempGuardSystem on Frame F destroys foreign cursor definition while keeping UndoRestoreCarrier
            guardSys.UpdateForTest();
            Check(!em.Exists(foreignDefF) && em.Exists(undoCarrier),
                "scenario 89: PostTool UndoTempGuardSystem destroys foreign Bulldoze CreationDefinition and preserves UndoRestoreCarrier");

            // Simulate Modification1..End producing Temp building + touched street Temp with Cost, Warning, and Error
            Entity tempBld = MakeStaticObject(em, 59230, bldPrefab, new float3(40f, 10f, 40f), building: true);
            em.AddComponentData(tempBld, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create, m_Cost = 75000, m_Value = 75000 });
            em.AddComponentData(tempBld, new Game.Tools.Warning());
            em.AddComponentData(tempBld, new Game.Tools.Error());

            Entity tempStreet = em.Make(59231);
            em.AddComponentData(tempStreet, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Modify, m_Cost = 1200, m_Value = 1200 });
            em.AddComponentData(tempStreet, new Game.Tools.Warning());

            // Frame F+1 (5001): UndoReplaySystem strips Warning/Error, zeroes Cost/Value, marks carrier Deleted, and sets ApplyMode.Apply
            UnityEngine.Time.frameCount = 5001;
            Entity foreignDefF1 = em.Make(59232);
            em.AddComponentData(foreignDefF1, new Game.Tools.CreationDefinition { m_Flags = Game.Tools.CreationFlags.Delete });

            replaySys.UpdateForTest();
            Check(replaySys.SuppressCapture && replaySys.IsTempGuardActiveForFrame(5001),
                "scenario 89: Frame F+1 keeps SuppressCapture active and arms PostTool TempGuard");
            Check(activeTool.applyMode == Game.Tools.ApplyMode.Apply,
                "scenario 89: Frame F+1 sets activeTool.applyMode = ApplyMode.Apply for native ToolOutputSystem promotion");
            Check(em.GetComponentData<Game.Tools.Temp>(tempBld).m_Cost == 0 &&
                  em.GetComponentData<Game.Tools.Temp>(tempBld).m_Value == 0 &&
                  em.GetComponentData<Game.Tools.Temp>(tempStreet).m_Cost == 0 &&
                  em.GetComponentData<Game.Tools.Temp>(tempStreet).m_Value == 0,
                "scenario 89: Frame F+1 zeroes m_Cost and m_Value on all Temp entities before ApplyTool");
            Check(!em.HasComponent<Game.Tools.Warning>(tempBld) &&
                  !em.HasComponent<Game.Tools.Error>(tempBld) &&
                  !em.HasComponent<Game.Tools.Warning>(tempStreet),
                "scenario 89: Frame F+1 strips Warning and Error from all Temp entities before ApplyTool");
            Check(em.HasComponent<Game.Common.Deleted>(undoCarrier) && !em.HasComponent<Game.Common.Updated>(undoCarrier),
                "scenario 89: Frame F+1 marks UndoRestoreCarrier Deleted and strips Updated safely");

            // PostTool on Frame F+1 wipes any cursor tool CreationDefinition emitted during Frame F+1
            guardSys.UpdateForTest();
            Check(!em.Exists(foreignDefF1),
                "scenario 89: PostTool UndoTempGuardSystem strips foreign Frame F+1 CreationDefinition");

            // ConnectionRefreshCoordinator: healthy Temp-applied building incurs ZERO Stage 2 Updated churn
            var refresh = new ConnectionRefreshCoordinator(world);
            Entity healthyBld = MakeStaticObject(em, 59240, bldPrefab, new float3(40f, 10f, 40f), building: true);
            Entity streetEdge = em.Make(59241);
            em.AddComponentData(streetEdge, new Game.Net.Edge());
            em.Set(healthyBld, new Game.Buildings.Building { m_RoadEdge = streetEdge });
            const System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            ((Dictionary<Entity, bool>)typeof(ConnectionRefreshCoordinator).GetField("m_UndoAccessRefreshBuildings", bf).GetValue(refresh))[healthyBld] = true;
            ((HashSet<Entity>)typeof(ConnectionRefreshCoordinator).GetField("m_TempAppliedBuildings", bf).GetValue(refresh)).Add(healthyBld);
            typeof(ConnectionRefreshCoordinator).GetField("m_UndoAccessPassesRemaining", bf).SetValue(refresh, 4);
            typeof(ConnectionRefreshCoordinator).GetField("m_UndoDiagDelayFrames", bf).SetValue(refresh, 1);

            barrier.ClearBuffer();
            refresh.Advance(barrier);
            Check(barrier.CurrentBuffer == null || barrier.CurrentBuffer.Commands.Count == 0,
                "scenario 89: healthy Temp-applied building skips unnecessary Stage 2 Updated mutations and exits cleanly");

            replaySys.DestroyForTest();
        }
        finally
        {
            Mod.RuntimeActive = prevRuntime;
            Mod.Replay = prevReplay;
        }
    }

    private static Entity MakeRouteEntity(
        EntityManager em,
        int routeIdx,
        Entity routePrefab,
        UnityEngine.Color32 color,
        params (int wpIdx, float3 pos, Entity stop)[] waypoints)
    {
        Entity route = em.Make(routeIdx);
        em.AddComponentData(route, new Game.Routes.Route());
        em.AddComponentData(route, new Game.Prefabs.PrefabRef { m_Prefab = routePrefab });
        em.AddComponentData(route, new Game.Routes.Color { m_Color = color });
        var wpBuf = em.AddBuffer<Game.Routes.RouteWaypoint>(route);
        for (int i = 0; i < waypoints.Length; i++)
        {
            Entity wp = em.Make(waypoints[i].wpIdx);
            em.AddComponentData(wp, new Game.Routes.Waypoint { m_Index = i });
            em.AddComponentData(wp, new Game.Routes.Position { m_Position = waypoints[i].pos });
            em.AddComponentData(wp, new Game.Common.Owner { m_Owner = route });
            if (waypoints[i].stop != Entity.Null)
            {
                em.AddComponentData(wp, new Game.Routes.Connected { m_Connected = waypoints[i].stop });
            }
            wpBuf.Add(new Game.Routes.RouteWaypoint { m_Waypoint = wp });
        }
        return route;
    }

    private static void ScenarioRouteCreateModifyDeleteUndoRedo()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var barrier = new Game.Tools.ToolOutputBarrier();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Route Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

        Entity routePrefab = em.Make(59500);
        em.AddComponentData(routePrefab, new Game.Prefabs.RouteData());
        Entity stopPrefab = MakeObjectPrefab(em, 59501);
        Entity stopA = MakeStaticObject(em, 59510, stopPrefab, new float3(0f, 10f, 0f), building: false);
        Entity stopB = MakeStaticObject(em, 59511, stopPrefab, new float3(60f, 10f, 0f), building: false);
        Entity stopC = MakeStaticObject(em, 59512, stopPrefab, new float3(60f, 10f, 60f), building: false);
        var busBlue = new UnityEngine.Color32(32, 144, 255, 255);

        // 1. Route Create -> Undo emits CreationFlags.Delete Temp -> Redo recreates with closing loop & color
        Entity route1 = MakeRouteEntity(em, 59520, routePrefab, busBlue,
            (59521, new float3(0f, 10f, 0f), stopA),
            (59522, new float3(60f, 10f, 0f), stopB));
        Entity tempCreate = em.Make(59523);
        em.AddComponentData(tempCreate, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });

        UnityEngine.Time.frameCount = 6000;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.DestroyEntity(tempCreate);
        em.AddComponentData(route1, new Game.Common.Created());
        em.AddComponentData(route1, new Game.Common.Applied());
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();
        em.RemoveComponent<Game.Common.Created>(route1);
        em.RemoveComponent<Game.Common.Applied>(route1);

        Check(globalUndo.HistoryDepth == 1 && globalUndo.PeekTopTransaction().Kind == GlobalUndoActionKind.Route,
            "scenario 90A: Route creation recorded as GlobalUndoActionKind.Route");

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 90A: Undo starts");
        UnityEngine.Time.frameCount = 6010;
        barrier.ClearBuffer();
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneA1);
        Check(!doneA1 && globalUndo.ConsumeTempApplyRequested(),
            "scenario 90A: Undo emits route delete in Temp mode and requests Frame F+1 ApplyTool");
        var delDef = ReadEmittedComponents<Game.Tools.CreationDefinition>(barrier.CurrentBuffer);
        Check(delDef.Count == 1 && delDef[0].m_Original == route1 && (delDef[0].m_Flags & Game.Tools.CreationFlags.Delete) != 0,
            "scenario 90A: Route Create Undo emits CreationFlags.Delete targeting live route");

        // Simulate ApplyRoutesSystem deleting route1 on Frame F+1, then complete on Frame F+2
        em.DestroyEntity(route1);
        UnityEngine.Time.frameCount = 6012;
        barrier.ClearBuffer();
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneA2);
        Check(doneA2 && globalUndo.RedoHistoryDepth == 1,
            "scenario 90A: Route Create Undo completes cleanly and pushes Redo entry");

        // Redo recreates the route with ColorDefinition + closing waypoint[0] duplicate (2 stops -> 3 defs)
        Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 90A: Redo starts");
        UnityEngine.Time.frameCount = 6020;
        barrier.ClearBuffer();
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneR1);
        Check(!doneR1 && globalUndo.ConsumeTempApplyRequested(),
            "scenario 90A: Route Redo emits recreate Temp definition");
        var recDef = ReadEmittedComponents<Game.Tools.CreationDefinition>(barrier.CurrentBuffer);
        var recColor = ReadEmittedComponents<Game.Tools.ColorDefinition>(barrier.CurrentBuffer);
        var recWpCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Type == typeof(Game.Routes.WaypointDefinition));
        var recWps = recWpCmd?.Value as DynamicBuffer<Game.Routes.WaypointDefinition>;
        Check(recDef.Count == 1 && recDef[0].m_Original == Entity.Null && recDef[0].m_Prefab == routePrefab &&
              recColor.Count == 1 && recColor[0].m_Color == busBlue &&
              recWps != null && recWps.Count == 3 && recWps[0].m_Position.Equals(recWps[2].m_Position),
            "scenario 90A: Route Redo emits ColorDefinition and closing duplicate waypoint[0] for RouteFlags.Complete");

        // Simulate recreated permanent route landing at ModificationEnd so EntityRemapTable maps route1 -> route1Rebuilt
        Entity route1Rebuilt = MakeRouteEntity(em, 59530, routePrefab, busBlue,
            (59531, new float3(0f, 10f, 0f), stopA),
            (59532, new float3(60f, 10f, 0f), stopB));
        em.AddComponentData(route1Rebuilt, new Game.Common.Created());
        var remapQ = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Common.Created>(), ComponentType.ReadOnly<Game.Prefabs.PrefabRef>());
        globalUndo.Remaps.Observe(em, remapQ, 6021);
        globalUndo.Remaps.Observe(em, remapQ, 6025);
        Check(globalUndo.Remaps.Resolve(em, route1, routePrefab) == route1Rebuilt,
            "scenario 90A: EntityRemapTable maps deleted route to recreated permanent route via ExpectRoute");
        em.RemoveComponent<Game.Common.Created>(route1Rebuilt);

        UnityEngine.Time.frameCount = 6026;
        barrier.ClearBuffer();
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneR2);
        Check(doneR2, "scenario 90A: Route Redo completes");

        // 2. Route Modify (add stopC) -> Undo restores 2 stops -> Redo restores 3 stops
        Entity tempMod = em.Make(59540);
        em.AddComponentData(tempMod, new Game.Tools.Temp { m_Original = route1Rebuilt, m_Flags = Game.Tools.TempFlags.Modify });
        UnityEngine.Time.frameCount = 6040;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        // Simulate adding stopC
        Entity wpC = em.Make(59533);
        em.AddComponentData(wpC, new Game.Routes.Waypoint { m_Index = 2 });
        em.AddComponentData(wpC, new Game.Routes.Position { m_Position = new float3(60f, 10f, 60f) });
        em.AddComponentData(wpC, new Game.Common.Owner { m_Owner = route1Rebuilt });
        em.AddComponentData(wpC, new Game.Routes.Connected { m_Connected = stopC });
        em.GetBuffer<Game.Routes.RouteWaypoint>(route1Rebuilt).Add(new Game.Routes.RouteWaypoint { m_Waypoint = wpC });
        em.DestroyEntity(tempMod);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        Check(globalUndo.PeekTopTransaction().RouteChanges.Count == 1 &&
              globalUndo.PeekTopTransaction().RouteChanges[0].Mode == RouteChangeMode.Modify &&
              globalUndo.PeekTopTransaction().RouteChanges[0].TargetWaypoints.Length == 2 &&
              globalUndo.PeekTopTransaction().RouteChanges[0].ExpectedWaypoints.Length == 3,
            "scenario 90B: Route Modify captures 2-stop before and 3-stop after waypoints");

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 90B: Modify Undo starts");
        UnityEngine.Time.frameCount = 6050;
        barrier.ClearBuffer();
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneM1);
        var modDef = ReadEmittedComponents<Game.Tools.CreationDefinition>(barrier.CurrentBuffer);
        var modWpCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Type == typeof(Game.Routes.WaypointDefinition));
        var modWps = modWpCmd?.Value as DynamicBuffer<Game.Routes.WaypointDefinition>;
        Check(!doneM1 && globalUndo.ConsumeTempApplyRequested() &&
              modDef.Count == 1 && modDef[0].m_Original == route1Rebuilt &&
              modWps != null && modWps.Count == 2 && modWps[0].m_Connection == stopA && modWps[1].m_Connection == stopB,
            "scenario 90B: Route Modify Undo emits 2-stop WaypointDefinition (no closing duplicate) targeting existing route");
    }

    private static void ScenarioRouteDemolishedStopDegradationAndToggle()
    {
        bool origTrackRoutes = Mod.Settings.UndoTrackRoutes;
        try
        {
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var barrier = new Game.Tools.ToolOutputBarrier();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Bulldoze Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

            Entity routePrefab = em.Make(59600);
            em.AddComponentData(routePrefab, new Game.Prefabs.RouteData());
            Entity stopPrefab = MakeObjectPrefab(em, 59601);
            Entity stop1 = MakeStaticObject(em, 59610, stopPrefab, new float3(0f, 10f, 0f), building: false);
            Entity stop2 = MakeStaticObject(em, 59611, stopPrefab, new float3(40f, 10f, 0f), building: false);
            Entity stop3 = MakeStaticObject(em, 59612, stopPrefab, new float3(80f, 10f, 0f), building: false);

            // 1. Delete 3-stop route -> demolish stop2 -> Undo degrades cleanly to 2 surviving stops
            Entity route = MakeRouteEntity(em, 59620, routePrefab, new UnityEngine.Color32(255, 80, 80, 255),
                (59621, new float3(0f, 10f, 0f), stop1),
                (59622, new float3(40f, 10f, 0f), stop2),
                (59623, new float3(80f, 10f, 0f), stop3));
            Entity tempDel = em.Make(59624);
            em.AddComponentData(tempDel, new Game.Tools.Temp { m_Original = route, m_Flags = Game.Tools.TempFlags.Delete });

            UnityEngine.Time.frameCount = 6100;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.DestroyEntity(tempDel);
            em.DestroyEntity(route);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            Check(globalUndo.HistoryDepth == 1 && globalUndo.PeekTopTransaction().RouteChanges[0].Mode == RouteChangeMode.Delete,
                "scenario 91: Bulldozing a route captures RouteChangeMode.Delete");

            // Demolish middle stop2 before Undo
            em.DestroyEntity(stop2);
            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 91: Undo starts after stop2 demolished");
            UnityEngine.Time.frameCount = 6110;
            barrier.ClearBuffer();
            globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out _);
            var wpCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Type == typeof(Game.Routes.WaypointDefinition));
            var wps = wpCmd?.Value as DynamicBuffer<Game.Routes.WaypointDefinition>;
            Check(wps != null && wps.Count == 3 && wps[0].m_Connection == stop1 && wps[1].m_Connection == stop3 && wps[2].m_Connection == stop1,
                "scenario 91: demolished intermediate stop is skipped gracefully and remaining 2 stops form valid closed loop");

            // Finish replay
            UnityEngine.Time.frameCount = 6112;
            globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out _);

            // 2. UndoTrackRoutes = false suppresses route capture
            Mod.Settings.UndoTrackRoutes = false;
            toolSys.activeTool.toolID = "Route Tool";
            Entity routeIgnored = MakeRouteEntity(em, 59630, routePrefab, new UnityEngine.Color32(10, 200, 10, 255),
                (59631, new float3(0f, 10f, 0f), stop1),
                (59632, new float3(80f, 10f, 0f), stop3));
            Entity tempCreate2 = em.Make(59633);
            em.AddComponentData(tempCreate2, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 6120;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.DestroyEntity(tempCreate2);
            em.AddComponentData(routeIgnored, new Game.Common.Created());
            em.AddComponentData(routeIgnored, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            Check(globalUndo.HistoryDepth == 0,
                "scenario 91: UndoTrackRoutes = false prevents route capture");
        }
        finally
        {
            Mod.Settings.UndoTrackRoutes = origTrackRoutes;
        }
    }

    private static void ScenarioHistoryBoundsCameraJumpAndZeroCostOverlay()
    {
        bool prevRuntime = Mod.RuntimeActive;
        bool prevOverlay = Mod.Settings.EnableHistoryPreviewOverlay;
        var prevReplay = Mod.Replay;
        try
        {
            Mod.RuntimeActive = true;
            Mod.Settings.EnableHistoryPreviewOverlay = false;

            var world = new World();
            var em = world.EntityManager;
            var tools = world.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
            tools.activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" };
            tools.actionMode = Game.GameMode.Game;

            var camController = new Game.CameraController { controllerEnabled = true, pivot = new UnityEngine.Vector3(0f, 0f, 0f) };
            var camSys = world.GetOrCreateSystemManaged<Game.Rendering.CameraUpdateSystem>();
            camSys.activeCameraController = camController;

            var overlayRender = world.GetOrCreateSystemManaged<Game.Rendering.OverlayRenderSystem>();
            var replaySys = world.GetOrCreateSystemManaged<UndoReplaySystem>();
            var overlaySys = world.GetOrCreateSystemManaged<UndoPreviewOverlaySystem>();
            replaySys.CreateForTest();
            overlaySys.CreateForTest();

            // Record a multi-object Build step spanning (100, 15, 200) .. (140, 25, 280)
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
            Entity bldPrefab = MakeObjectPrefab(em, 59700);
            Entity b1 = MakeStaticObject(em, 59710, bldPrefab, new float3(100f, 15f, 200f), building: true);
            Entity b2 = MakeStaticObject(em, 59711, bldPrefab, new float3(140f, 25f, 280f), building: true);
            Entity t1 = MakeStaticObject(em, 59712, bldPrefab, new float3(100f, 15f, 200f), building: true);
            em.AddComponentData(t1, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });

            UnityEngine.Time.frameCount = 6200;
            replaySys.History.OnPreApply(em, tools, replaySys.Snapshots, tempQ, zoneQ);
            em.DestroyEntity(t1);
            em.AddComponentData(b1, new Game.Common.Created());
            em.AddComponentData(b1, new Game.Common.Applied());
            em.AddComponentData(b2, new Game.Common.Created());
            em.AddComponentData(b2, new Game.Common.Applied());
            replaySys.History.OnPostApply(em, createdQ);
            replaySys.History.FlushOpenStroke();

            var topTx = replaySys.History.PeekTopTransaction();
            Check(topTx != null && topTx.Bounds.HasBounds &&
                  math.distance(topTx.Bounds.FocusPoint, new float3(120f, 20f, 240f)) < 1e-3f &&
                  topTx.Bounds.SamplePoints != null && topTx.Bounds.SamplePoints.Length == 2,
                "scenario 92: ActionBounds computes exact Min/Max/FocusPoint and SamplePoints on finalize");

            // Camera jump focuses active gameplay CameraController.pivot
            Check(replaySys.FocusHistoryStep(topTx.StepId) &&
                  math.abs(camController.pivot.x - 120f) < 1e-3f &&
                  math.abs(camController.pivot.y - 20f) < 1e-3f &&
                  math.abs(camController.pivot.z - 240f) < 1e-3f,
                "scenario 92: FocusHistoryStep moves active gameplay CameraController.pivot to FocusPoint");

            // Disabled gameplay camera (e.g. cinematic mode) is untouched
            camController.controllerEnabled = false;
            camController.pivot = new UnityEngine.Vector3(1f, 2f, 3f);
            Check(!replaySys.FocusHistoryStep(topTx.StepId) && math.abs(camController.pivot.x - 1f) < 1e-3f,
                "scenario 92: FocusHistoryStep does not hijack disabled/cinematic camera");

            // Overlay preview OFF by default -> ZERO OverlayRenderSystem.GetBuffer calls even while hovered
            replaySys.SetHoveredHistoryStep(topTx.StepId);
            overlayRender.ResetCounters();
            overlaySys.UpdateForTest();
            Check(overlayRender.GetBufferCalls == 0 && overlayRender.DashedLineCalls == 0 && overlayRender.CircleCalls == 0,
                "scenario 92: EnableHistoryPreviewOverlay=false incurs zero OverlayRenderSystem calls");

            // Overlay preview ON + hovered -> draws 4 dashed lines + 1 center circle + 2 sample circles = 3 circles
            Mod.Settings.EnableHistoryPreviewOverlay = true;
            overlayRender.ResetCounters();
            overlaySys.UpdateForTest();
            Check(overlayRender.GetBufferCalls == 1 && overlayRender.DashedLineCalls == 4 && overlayRender.CircleCalls == 3,
                "scenario 92: EnableHistoryPreviewOverlay=true renders dashed bounds box, center ring, and sample dots");

            // Hover cleared (-1) -> back to zero calls
            replaySys.SetHoveredHistoryStep(-1);
            overlayRender.ResetCounters();
            overlaySys.UpdateForTest();
            Check(overlayRender.GetBufferCalls == 0,
                "scenario 92: clearing hovered step returns PreviewOverlaySystem to zero work");

            replaySys.DestroyForTest();
        }
        finally
        {
            Mod.Settings.EnableHistoryPreviewOverlay = prevOverlay;
            Mod.RuntimeActive = prevRuntime;
            Mod.Replay = prevReplay;
        }
    }

    private static Entity MakeSurfaceAreaEntity(
        EntityManager em,
        int id,
        Entity prefab,
        bool isLot,
        bool isExtractor,
        bool isSpace,
        Game.Areas.SurfaceLayer? layer,
        Entity owner,
        float3[] pts)
    {
        Entity e = em.Make(id);
        em.AddComponentData(e, new Game.Areas.Area());
        em.AddComponentData(e, new Game.Prefabs.PrefabRef { m_Prefab = prefab });
        em.AddComponentData(e, new Game.Common.PseudoRandomSeed { m_Seed = (ushort)(id & 0xFFFF) });
        if (isLot) em.AddComponentData(e, new Game.Areas.Lot());
        else if (isExtractor) em.AddComponentData(e, new Game.Areas.Extractor { m_ResourceAmount = 500f });
        else if (isSpace) em.AddComponentData(e, new Game.Areas.Space());
        else em.AddComponentData(e, new Game.Areas.Surface());
        if (layer.HasValue) em.AddComponentData(e, new Game.Areas.SurfaceLayerData(layer.Value));
        if (owner != Entity.Null) em.AddComponentData(e, new Game.Common.Owner { m_Owner = owner });
        var nodes = em.AddBuffer<Game.Areas.Node>(e);
        for (int i = 0; i < pts.Length; i++)
        {
            nodes.Add(new Game.Areas.Node { m_Position = pts[i], m_Elevation = 0f });
        }
        return e;
    }

    private static void ScenarioSurfaceLotSpaceUndoRedoAndOwnershipGuard()
    {
        bool prevTrackSurfaces = Mod.Settings.UndoTrackSurfacesAndLots;
        try
        {
            Mod.Settings.UndoTrackSurfacesAndLots = true;
            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var barrier = new Game.Tools.ToolOutputBarrier();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Area Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

            Entity surfacePrefab = em.Make(59800);
            em.AddComponentData(surfacePrefab, new Game.Prefabs.AreaData());
            Entity farmLotPrefab = em.Make(59801);
            em.AddComponentData(farmLotPrefab, new Game.Prefabs.AreaData());
            Entity bldPrefab = MakeObjectPrefab(em, 59802);

            float3[] polyA = { new float3(0, 0, 0), new float3(20, 0, 0), new float3(20, 0, 20), new float3(0, 0, 20) };
            float3[] polyB = { new float3(0, 0, 0), new float3(35, 0, 0), new float3(35, 0, 20), new float3(0, 0, 20) };

            // 1. Standalone Surface Create (Above layer) -> Undo deletes & captures inverse Delete -> Redo emits SurfaceLayerData.Above
            Entity surf = MakeSurfaceAreaEntity(em, 59810, surfacePrefab, false, false, false, Game.Areas.SurfaceLayer.Above, Entity.Null, polyA);
            Entity tempCreate = em.Make(59811);
            em.AddComponentData(tempCreate, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 6300;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.DestroyEntity(tempCreate);
            em.AddComponentData(surf, new Game.Common.Created());
            em.AddComponentData(surf, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            var txCreate = globalUndo.PeekTopTransaction();
            Check(txCreate != null && txCreate.Kind == GlobalUndoActionKind.SurfaceArea &&
                  txCreate.AreaDistrictChanges.Count == 1 && txCreate.CreatedEntities.Count == 0 &&
                  txCreate.AreaDistrictChanges[0].IsSurfaceOrLot &&
                  txCreate.AreaDistrictChanges[0].HasSurfaceLayer &&
                  txCreate.AreaDistrictChanges[0].SurfaceLayer == Game.Areas.SurfaceLayer.Above &&
                  txCreate.Bounds.HasBounds,
                "scenario 93A: standalone Surface Create classifies as SurfaceArea without duplicate CreatedEntities and preserves SurfaceLayerData & Bounds");

            em.RemoveComponent<Game.Common.Created>(surf);
            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 93A: Surface Create Undo starts");
            barrier.ClearBuffer();
            globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneC1);
            Check(doneC1 && barrier.CurrentBuffer.Commands.Any(c => c.Entity == surf && c.Type == typeof(Game.Common.Deleted)),
                "scenario 93A: Surface Create Undo deletes standalone Surface and pushes Redo");
            em.DestroyEntity(surf);

            Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 93A: Surface Create Redo starts");
            barrier.ClearBuffer();
            globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneC2);
            var layers = ReadEmittedComponents<Game.Areas.SurfaceLayerData>(barrier.CurrentBuffer);
            Check(doneC2 && layers.Count == 1 && layers[0].m_Layer == Game.Areas.SurfaceLayer.Above,
                "scenario 93A: Surface Redo recreates standalone Surface with SurfaceLayerData.Above preserved");

            // 2. Owned farm Extractor/Lot: Modify IS tracked; Bulldoze with parent building does NOT double-record in AreaDistrictChanges
            Entity farmMain = MakeStaticObject(em, 59820, bldPrefab, new float3(10, 0, 10), building: true);
            Entity ownedLot = MakeSurfaceAreaEntity(em, 59821, farmLotPrefab, isLot: true, isExtractor: false, isSpace: false, layer: null, owner: farmMain, pts: polyA);
            var subAreas = em.AddBuffer<Game.Areas.SubArea>(farmMain);
            subAreas.Add(new Game.Areas.SubArea { m_Area = ownedLot });

            // 2A. Reshape owned lot vertices -> Undo restores polyA
            Entity tempMod = em.Make(59822);
            em.AddComponentData(tempMod, new Game.Tools.Temp { m_Original = ownedLot, m_Flags = Game.Tools.TempFlags.Modify });
            UnityEngine.Time.frameCount = 6310;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            var lotNodes = em.GetBuffer<Game.Areas.Node>(ownedLot);
            lotNodes.Clear();
            for (int i = 0; i < polyB.Length; i++) lotNodes.Add(new Game.Areas.Node { m_Position = polyB[i], m_Elevation = 0f });
            em.DestroyEntity(tempMod);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            var txMod = globalUndo.PeekTopTransaction();
            Check(txMod != null && txMod.Kind == GlobalUndoActionKind.SurfaceArea &&
                  txMod.AreaDistrictChanges.Count == 1 &&
                  txMod.AreaDistrictChanges[0].Mode == AreaDistrictChangeMode.Modify &&
                  txMod.AreaDistrictChanges[0].HasOwner && txMod.AreaDistrictChanges[0].OwnerEntity == farmMain,
                "scenario 93B: reshaping an owned farm Lot records Modify with Owner metadata");

            Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 93B: owned Lot Modify Undo starts");
            barrier.ClearBuffer();
            globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneM);
            var setNodesCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Entity == ownedLot && c.Type == typeof(Game.Areas.Node));
            var restoredNodes = setNodesCmd?.Value as DynamicBuffer<Game.Areas.Node>;
            Check(doneM && restoredNodes != null && restoredNodes.Count == 4 && math.distance(restoredNodes[1].m_Position, polyA[1]) < 1e-3f,
                "scenario 93B: owned Lot Modify Undo restores original polygon vertices in-place");

            // 2B. Bulldozing parent farm building (which marks owned lot TempFlags.Delete) must NOT record owned lot in AreaDistrictChanges
            toolSys.activeTool.toolID = "Bulldoze Tool";
            Entity tempDelBld = em.Make(59823);
            em.AddComponentData(tempDelBld, new Game.Tools.Temp { m_Original = farmMain, m_Flags = Game.Tools.TempFlags.Delete });
            Entity tempDelLot = em.Make(59824);
            em.AddComponentData(tempDelLot, new Game.Tools.Temp { m_Original = ownedLot, m_Flags = Game.Tools.TempFlags.Delete });
            UnityEngine.Time.frameCount = 6320;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.DestroyEntity(tempDelBld);
            em.DestroyEntity(tempDelLot);
            em.DestroyEntity(ownedLot);
            em.DestroyEntity(farmMain);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            var txDelBld = globalUndo.PeekTopTransaction();
            Check(txDelBld != null && txDelBld.Kind == GlobalUndoActionKind.Bulldoze &&
                  txDelBld.AreaDistrictChanges.Count == 0 && txDelBld.DeletedCount > 0,
                "scenario 93C: bulldozing parent farm building never double-records owned Lot in AreaDistrictChanges");

            // 3. Disabling UndoTrackSurfacesAndLots suppresses Area Tool Space creation cleanly
            Mod.Settings.UndoTrackSurfacesAndLots = false;
            toolSys.activeTool.toolID = "Area Tool";
            int depthBefore = globalUndo.HistoryDepth;
            Entity space = MakeSurfaceAreaEntity(em, 59830, surfacePrefab, false, false, true, null, Entity.Null, polyA);
            Entity tempSpace = em.Make(59831);
            em.AddComponentData(tempSpace, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 6330;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.DestroyEntity(tempSpace);
            em.AddComponentData(space, new Game.Common.Created());
            em.AddComponentData(space, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();
            Check(globalUndo.HistoryDepth == depthBefore,
                "scenario 93D: UndoTrackSurfacesAndLots = false suppresses standalone Space creation without leaking into Build");
        }
        finally
        {
            Mod.Settings.UndoTrackSurfacesAndLots = prevTrackSurfaces;
        }
    }

    private static void ScenarioAreaToolVertexDragCoalescing()
    {
        bool prevCoalesce = Mod.Settings.CoalesceBrushStrokes;
        bool prevSurfaces = Mod.Settings.UndoTrackSurfacesAndLots;
        try
        {
            Mod.Settings.CoalesceBrushStrokes = true;
            Mod.Settings.UndoTrackSurfacesAndLots = true;

            var em = new EntityManager();
            var globalUndo = new GlobalUndoManager();
            var delUndo = new SnapshotReplay();
            var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Area Tool" } };
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

            Entity surfacePrefab = em.Make(59850);
            em.AddComponentData(surfacePrefab, new Game.Prefabs.AreaData());

            float3[] poly0 = { new float3(0, 0, 0), new float3(10, 0, 0), new float3(10, 0, 10) };
            float3[] poly1 = { new float3(0, 0, 0), new float3(18, 0, 0), new float3(18, 0, 10) };
            float3[] poly2 = { new float3(0, 0, 0), new float3(26, 0, 0), new float3(26, 0, 10) };
            Entity surf = MakeSurfaceAreaEntity(em, 59851, surfacePrefab, false, false, false, null, Entity.Null, poly0);

            // Frame 6400: drag poly0 -> poly1
            Entity t1 = em.Make(59852);
            em.AddComponentData(t1, new Game.Tools.Temp { m_Original = surf, m_Flags = Game.Tools.TempFlags.Modify });
            UnityEngine.Time.frameCount = 6400;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            var buf = em.GetBuffer<Game.Areas.Node>(surf);
            buf.Clear();
            for (int i = 0; i < poly1.Length; i++) buf.Add(new Game.Areas.Node { m_Position = poly1[i] });
            em.DestroyEntity(t1);
            globalUndo.OnPostApply(em, createdQ);

            // Frame 6401: continue drag poly1 -> poly2 within coalesce window
            Entity t2 = em.Make(59853);
            em.AddComponentData(t2, new Game.Tools.Temp { m_Original = surf, m_Flags = Game.Tools.TempFlags.Modify });
            UnityEngine.Time.frameCount = 6401;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            buf.Clear();
            for (int i = 0; i < poly2.Length; i++) buf.Add(new Game.Areas.Node { m_Position = poly2[i] });
            em.DestroyEntity(t2);
            globalUndo.OnPostApply(em, createdQ);
            globalUndo.FlushOpenStroke();

            var top = globalUndo.PeekTopTransaction();
            Check(globalUndo.HistoryDepth == 1 && top != null && top.AreaDistrictChanges.Count == 1 &&
                  math.distance(top.AreaDistrictChanges[0].TargetNodes[1].m_Position, poly0[1]) < 1e-3f &&
                  math.distance(top.AreaDistrictChanges[0].ExpectedNodes[1].m_Position, poly2[1]) < 1e-3f,
                "scenario 94: consecutive Area Tool vertex drags coalesce into 1 step preserving poly0 TargetNodes and poly2 ExpectedNodes");
        }
        finally
        {
            Mod.Settings.CoalesceBrushStrokes = prevCoalesce;
            Mod.Settings.UndoTrackSurfacesAndLots = prevSurfaces;
        }
    }

    private static void ScenarioServiceUpgradeAndIntersectionTrafficRules()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var barrier = new Game.Tools.ToolOutputBarrier();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

        // 1. Pure ServiceUpgrade creation classifies as GlobalUndoActionKind.ServiceUpgrade and Undo refreshes parent building
        Entity bldPrefab = MakeObjectPrefab(em, 59900);
        Entity upgPrefab = MakeObjectPrefab(em, 59901);
        Entity parentSchool = MakeStaticObject(em, 59910, bldPrefab, new float3(50, 0, 50), building: true);
        Entity extension = MakeStaticObject(em, 59911, upgPrefab, new float3(60, 0, 50), building: false);
        em.AddComponentData(extension, new Game.Buildings.ServiceUpgrade());
        em.AddComponentData(extension, new Game.Common.Owner { m_Owner = parentSchool });
        Entity tUpg = em.Make(59912);
        em.AddComponentData(tUpg, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });

        UnityEngine.Time.frameCount = 6500;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.DestroyEntity(tUpg);
        em.AddComponentData(extension, new Game.Common.Created());
        em.AddComponentData(extension, new Game.Common.Applied());
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        var txUpg = globalUndo.PeekTopTransaction();
        Check(txUpg != null && txUpg.Kind == GlobalUndoActionKind.ServiceUpgrade && txUpg.HasOnlyServiceUpgradeCreated,
            "scenario 95A: pure ServiceUpgrade placement classifies as GlobalUndoActionKind.ServiceUpgrade");

        em.RemoveComponent<Game.Common.Created>(extension);
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 95A: ServiceUpgrade Undo starts");
        barrier.ClearBuffer();
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out _);
        Check(barrier.CurrentBuffer.Commands.Any(c => c.Entity == extension && c.Type == typeof(Game.Common.Deleted)) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == parentSchool && c.Type == typeof(Game.Common.Updated)) &&
              !barrier.CurrentBuffer.Commands.Any(c => c.Entity == parentSchool && c.Type == typeof(Game.Common.Deleted)),
            "scenario 95A: ServiceUpgrade Undo deletes upgrade and marks surviving parent building Updated");

        // Finish WaitingPostDelete
        em.DestroyEntity(extension);
        UnityEngine.Time.frameCount = 6505;
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out _);
        UnityEngine.Time.frameCount = 6506;
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out _);
        UnityEngine.Time.frameCount = 6507;
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneUpg);
        Check(doneUpg, "scenario 95A: ServiceUpgrade Undo completes cleanly");

        // 2. Intersection Node TrafficLights + Crosswalk + Roundabout in-place Undo refreshes ConnectedEdges
        Entity netPrefab = em.Make(59920);
        em.AddComponentData(netPrefab, new Game.Prefabs.NetData());
        Entity nodeA = MakeJunctionAt(em, 59921, new float3(0, 0, 0));
        Entity nodeCenter = MakeJunctionAt(em, 59922, new float3(50, 0, 0));
        Entity nodeB = MakeJunctionAt(em, 59923, new float3(100, 0, 0));
        em.AddComponentData(nodeA, new Game.Prefabs.PrefabRef { m_Prefab = netPrefab });
        em.AddComponentData(nodeCenter, new Game.Prefabs.PrefabRef { m_Prefab = netPrefab });
        em.AddComponentData(nodeB, new Game.Prefabs.PrefabRef { m_Prefab = netPrefab });
        Entity edgeLeft = MakeEdge(em, 59924, netPrefab, nodeA, nodeCenter, 0f, 50f);
        Entity edgeRight = MakeEdge(em, 59925, netPrefab, nodeCenter, nodeB, 50f, 100f);
        Link(em, nodeA, edgeLeft);
        Link(em, nodeCenter, edgeLeft);
        Link(em, nodeCenter, edgeRight);
        Link(em, nodeB, edgeRight);

        toolSys.activeTool.toolID = "Upgrade Tool";
        Entity tempNode = em.Make(59926);
        em.AddComponentData(tempNode, new Game.Tools.Temp { m_Original = nodeCenter, m_Flags = Game.Tools.TempFlags.Upgrade });
        em.AddComponentData(tempNode, new Game.Net.Node { m_Position = new float3(50, 0, 0), m_Rotation = quaternion.identity });

        UnityEngine.Time.frameCount = 6520;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        // Apply TrafficLights + Crosswalk + Roundabout to intersection node
        em.AddComponentData(nodeCenter, new Game.Net.Upgraded
        {
            m_Flags = new Game.Prefabs.CompositionFlags(
                Game.Prefabs.CompositionFlags.General.TrafficLights | Game.Prefabs.CompositionFlags.General.Crosswalk | Game.Prefabs.CompositionFlags.General.Roundabout,
                default, default),
        });
        em.AddComponentData(nodeCenter, new Game.Net.Roundabout { m_Radius = 12f });
        em.DestroyEntity(tempNode);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        var txInter = globalUndo.PeekTopTransaction();
        Check(txInter != null && txInter.Kind == GlobalUndoActionKind.UpgradeReplace &&
              txInter.InPlaceNetPatches.ContainsKey(nodeCenter) &&
              !txInter.InPlaceNetPatches[nodeCenter].HasUpgraded &&
              !txInter.InPlaceNetPatches[nodeCenter].HasRoundabout,
            "scenario 95B: intersection node TrafficLights + Crosswalk + Roundabout edit records pre-upgrade in-place patch");

        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 95B: intersection Undo starts");
        barrier.ClearBuffer();
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneInter);
        Check(doneInter &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == nodeCenter && c.Type == typeof(Game.Net.Upgraded) && c.Kind == EntityCommandBuffer.Kind.RemoveComponent) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == nodeCenter && c.Type == typeof(Game.Net.Roundabout) && c.Kind == EntityCommandBuffer.Kind.RemoveComponent) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == edgeLeft && c.Type == typeof(Game.Common.Updated)) &&
              barrier.CurrentBuffer.Commands.Any(c => c.Entity == edgeRight && c.Type == typeof(Game.Common.Updated)),
            "scenario 95B: intersection Undo strips Upgraded & Roundabout in-place and marks both adjacent ConnectedEdges Updated");

        // Apply Undo mutations to EM, then Redo restores TrafficLights + Roundabout (radius 12)
        em.RemoveComponent<Game.Net.Upgraded>(nodeCenter);
        em.RemoveComponent<Game.Net.Roundabout>(nodeCenter);
        Check(globalUndo.StartOrResumeRedo(UndoAssetMask.All, delUndo), "scenario 95B: intersection Redo starts");
        barrier.ClearBuffer();
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneInterRedo);
        var redoRbt = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Entity == nodeCenter && c.Type == typeof(Game.Net.Roundabout));
        Check(doneInterRedo && redoRbt != null && ((Game.Net.Roundabout)redoRbt.Value).m_Radius == 12f,
            "scenario 95B: intersection Redo re-applies Roundabout radius 12f cleanly");
    }

    private static void ScenarioActionLabelResolverAndToastBindings()
    {
        bool prevRuntime = Mod.RuntimeActive;
        var prevReplay = Mod.Replay;
        var prevLoc = Mod.TestLocalizedEntryResolver;
        var prevCustom = ActionLabelResolver.CustomPrefabLabelResolver;
        try
        {
            Mod.RuntimeActive = true;
            ActionLabelResolver.CustomPrefabLabelResolver = null;
            Mod.TestLocalizedEntryResolver = key => key == "Assets.NAME[EU_ElementarySchool01]" ? "德国小学" : null;

            var world = new World();
            var em = world.EntityManager;
            var prefabs = world.GetOrCreateSystemManaged<Game.Prefabs.PrefabSystem>();
            var tools = world.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
            tools.activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" };
            tools.actionMode = Game.GameMode.Game;

            var replaySys = world.GetOrCreateSystemManaged<UndoReplaySystem>();
            var uiSys = world.GetOrCreateSystemManaged<UndoUISystem>();
            replaySys.CreateForTest();
            uiSys.CreateForTest();

            Entity schoolPrefab = MakeObjectPrefab(em, 59940);
            prefabs.Names[schoolPrefab] = "EU_ElementarySchool01";

            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
            Entity school = MakeStaticObject(em, 59941, schoolPrefab, new float3(30, 0, 30), building: true);
            Entity t1 = MakeStaticObject(em, 59942, schoolPrefab, new float3(30, 0, 30), building: true);
            em.AddComponentData(t1, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });

            UnityEngine.Time.frameCount = 6600;
            replaySys.History.OnPreApply(em, tools, replaySys.Snapshots, tempQ, zoneQ);
            em.DestroyEntity(t1);
            em.AddComponentData(school, new Game.Common.Created());
            em.AddComponentData(school, new Game.Common.Applied());
            replaySys.History.OnPostApply(em, createdQ);
            replaySys.History.FlushOpenStroke();

            uiSys.UpdateForTest();
            string histJson = uiSys.Value<string>("globalUndoHistoryJson");
            Check(replaySys.History.PeekTopTransaction().PrimaryLabel == "德国小学" &&
                  histJson.Contains("\"label\":\"德国小学\""),
                "scenario 96: ActionLabelResolver resolves localized PrefabSystem name once on finalize and serializes into HistoryJson");

            // Undo completion updates Toast bindings and copies PrimaryLabel onto inverse Redo transaction
            em.RemoveComponent<Game.Common.Created>(school);
            Check(replaySys.History.StartOrResumeUndo(UndoAssetMask.All, replaySys.Snapshots), "scenario 96: Undo starts");
            var barrier = world.GetOrCreateSystemManaged<Game.Tools.ToolOutputBarrier>();
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out _);
            em.DestroyEntity(school);
            UnityEngine.Time.frameCount = 6605;
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out _);
            UnityEngine.Time.frameCount = 6606;
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out _);
            UnityEngine.Time.frameCount = 6607;
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out bool doneUndo);

            uiSys.UpdateForTest();
            Check(doneUndo &&
                  uiSys.Value<bool>("optUndoToast") &&
                  uiSys.Value<int>("undoToastSeq") == 1 &&
                  !uiSys.Value<bool>("undoToastIsRedo") &&
                  uiSys.Value<string>("undoToastKind") == "build" &&
                  uiSys.Value<string>("undoToastLabel") == "德国小学" &&
                  replaySys.History.PeekTopRedoTransaction()?.PrimaryLabel == "德国小学",
                "scenario 96: Undo completion increments undoToastSeq with localized label and propagates label to Redo stack");

            replaySys.DestroyForTest();
        }
        finally
        {
            ActionLabelResolver.CustomPrefabLabelResolver = prevCustom;
            Mod.TestLocalizedEntryResolver = prevLoc;
            Mod.RuntimeActive = prevRuntime;
            Mod.Replay = prevReplay;
        }
    }

    private static void ScenarioStructuredSkipReasonsReporting()
    {
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var barrier = new Game.Tools.ToolOutputBarrier();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Bulldoze Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

        // 1. Route Delete Undo when ALL stops were demolished -> missing_stop:1
        Entity routePrefab = em.Make(59960);
        em.AddComponentData(routePrefab, new Game.Prefabs.RouteData());
        Entity stopPrefab = MakeObjectPrefab(em, 59961);
        Entity stop1 = MakeStaticObject(em, 59962, stopPrefab, new float3(0, 0, 0), building: false);
        Entity stop2 = MakeStaticObject(em, 59963, stopPrefab, new float3(50, 0, 0), building: false);
        Entity route = MakeRouteEntity(em, 59964, routePrefab, new UnityEngine.Color32(255, 0, 0, 255),
            (59965, new float3(0, 0, 0), stop1),
            (59966, new float3(50, 0, 0), stop2));
        Entity tDel = em.Make(59967);
        em.AddComponentData(tDel, new Game.Tools.Temp { m_Original = route, m_Flags = Game.Tools.TempFlags.Delete });

        UnityEngine.Time.frameCount = 6700;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.DestroyEntity(tDel);
        em.DestroyEntity(route);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        // Demolish both stops so <2 stops survive
        em.DestroyEntity(stop1);
        em.DestroyEntity(stop2);
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 97A: Route Undo starts");
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneRoute);
        GlobalUndoUiState uiRoute = globalUndo.GetGlobalUiState(toolSys);
        Check(doneRoute && uiRoute.ToastSkipReason == "missing_stop:1",
            "scenario 97A: skipped route with demolished stops reports ToastSkipReason='missing_stop:1'");

        // 2. Relocate Undo after building moved externally -> moved_target:1
        toolSys.activeTool.toolID = "Object Tool";
        Entity bldPrefab = MakeObjectPrefab(em, 59970);
        Entity bld = MakeStaticObject(em, 59971, bldPrefab, new float3(10, 0, 10), building: true);
        Entity tRel = em.Make(59972);
        em.AddComponentData(tRel, new Game.Tools.Temp { m_Original = bld, m_Flags = Game.Tools.TempFlags.Modify });
        UnityEngine.Time.frameCount = 6710;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.SetComponentData(bld, new Game.Objects.Transform { m_Position = new float3(40, 0, 40), m_Rotation = quaternion.identity });
        em.DestroyEntity(tRel);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        // External move invalidates ExpectedPosition
        em.SetComponentData(bld, new Game.Objects.Transform { m_Position = new float3(99, 0, 99), m_Rotation = quaternion.identity });
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 97B: Relocate Undo starts");
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneRel);
        GlobalUndoUiState uiRel = globalUndo.GetGlobalUiState(toolSys);
        Check(doneRel && uiRel.ToastSkipReason == "moved_target:1",
            "scenario 97B: externally moved relocate target reports ToastSkipReason='moved_target:1'");

        // 3. In-place road conflict -> road_conflict:1
        Entity netPrefab = em.Make(59980);
        em.AddComponentData(netPrefab, new Game.Prefabs.NetData());
        Entity n1 = MakeJunctionAt(em, 59981, new float3(0, 0, 0));
        Entity n2 = MakeJunctionAt(em, 59982, new float3(40, 0, 0));
        Entity edge = MakeEdge(em, 59983, netPrefab, n1, n2, 0f, 40f);
        toolSys.activeTool.toolID = "Upgrade Tool";
        Entity tNet = em.Make(59984);
        em.AddComponentData(tNet, new Game.Tools.Temp { m_Original = edge, m_Flags = Game.Tools.TempFlags.Upgrade });
        em.AddComponentData(tNet, new Game.Net.Edge { m_Start = n1, m_End = n2 });
        UnityEngine.Time.frameCount = 6720;
        globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
        em.AddComponentData(edge, new Game.Net.Upgraded
        {
            m_Flags = new Game.Prefabs.CompositionFlags(Game.Prefabs.CompositionFlags.General.Edge, Game.Prefabs.CompositionFlags.Side.WideSidewalk, default),
        });
        em.DestroyEntity(tNet);
        globalUndo.OnPostApply(em, createdQ);
        globalUndo.FlushOpenStroke();

        // External edit mutates edge prefab before Undo
        Entity otherNetPrefab = em.Make(59985);
        em.SetComponentData(edge, new Game.Prefabs.PrefabRef { m_Prefab = otherNetPrefab });
        Check(globalUndo.StartOrResumeUndo(UndoAssetMask.All, delUndo), "scenario 97C: Road Undo starts");
        globalUndo.TickReplay(em, barrier, null, null, null, null, delUndo, out bool doneRoad);
        GlobalUndoUiState uiRoad = globalUndo.GetGlobalUiState(toolSys);
        Check(doneRoad && uiRoad.ToastSkipReason == "road_conflict:1",
            "scenario 97C: external road edit reports ToastSkipReason='road_conflict:1'");
    }

    private static void ScenarioThirdPartyBuildModsAndMoveItYield()
    {
        var opts = GlobalUndoTrackOptions.AllEnabled;

        // Recognized third-party build mods capture cleanly and do NOT yield Ctrl+Z
        string[] friendlyTools = { "Anarchy Tool", "Line Tool", "Road Builder", "Find It", "Plop the Growables" };
        for (int i = 0; i < friendlyTools.Length; i++)
        {
            string tool = friendlyTools[i];
            Check(GlobalUndoPolicy.ShouldCaptureForTool(in opts, tool, tool, isReplayingUndo: false) &&
                  !GlobalUndoPolicy.ShouldYieldCtrlZ(tool, tool),
                $"scenario 98: third-party build mod '{tool}' is tracked cleanly without yielding Ctrl+Z");
        }

        // Move It yields Ctrl+Z and suppresses capture
        Check(!GlobalUndoPolicy.ShouldCaptureForTool(in opts, "Move It", "MoveIt.Tool.MIT_ToolSystem", isReplayingUndo: false) &&
              GlobalUndoPolicy.ShouldYieldCtrlZ("Move It", "MoveIt.Tool.MIT_ToolSystem"),
            "scenario 98: Move It continues to yield Ctrl+Z and suppress capture");

        // Line Tool multi-frame placements coalesce into a single undo transaction
        var em = new EntityManager();
        var globalUndo = new GlobalUndoManager();
        var delUndo = new SnapshotReplay();
        var toolSys = new Game.Tools.ToolSystem { activeTool = new Game.Tools.ToolBaseSystem { toolID = "Line Tool" } };
        CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
        Entity treePrefab = MakeObjectPrefab(em, 59990);

        for (int i = 0; i < 3; i++)
        {
            Entity tree = MakeStaticObject(em, 59991 + i * 2, treePrefab, new float3(i * 5f, 0f, 0f), building: false);
            Entity tmp = em.Make(59992 + i * 2);
            em.AddComponentData(tmp, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 6800 + i;
            globalUndo.OnPreApply(em, toolSys, delUndo, tempQ, zoneQ);
            em.DestroyEntity(tmp);
            em.AddComponentData(tree, new Game.Common.Created());
            em.AddComponentData(tree, new Game.Common.Applied());
            globalUndo.OnPostApply(em, createdQ);
            em.RemoveComponent<Game.Common.Created>(tree);
        }
        globalUndo.FlushOpenStroke();

        Check(globalUndo.HistoryDepth == 1 && globalUndo.PeekTopTransaction().CreatedEntities.Count == 3,
            "scenario 98: Line Tool consecutive tree placements coalesce into 1 step with 3 entities");
    }

    private static void ScenarioSpatialBuildingBatcherAndIsolation()
    {
        // 1. 200-building stress partition: grid 20x10 spaced 30m apart (adjacent buildings are <= 64m)
        var slots200 = new List<SpatialBuildingBatcher.SpatialBuildingSlot>(200);
        for (int gx = 0; gx < 20; gx++)
        {
            for (int gz = 0; gz < 10; gz++)
            {
                slots200.Add(new SpatialBuildingBatcher.SpatialBuildingSlot
                {
                    Position = new float3(gx * 30f, 0f, gz * 30f),
                    OriginalRoadEdge = new Entity { Index = 1000 + gx * 10 + gz, Version = 1 },
                });
            }
        }

        List<List<int>> waves = SpatialBuildingBatcher.PartitionIndicesIntoSpatialBatches(slots200);
        var seen = new HashSet<int>();
        bool allValid = true;
        foreach (var wave in waves)
        {
            if (wave.Count == 0 || wave.Count > SpatialBuildingBatcher.MaxSpatialBuildingsPerTempCycle) allValid = false;
            for (int i = 0; i < wave.Count; i++)
            {
                if (!seen.Add(wave[i])) allValid = false;
                for (int j = i + 1; j < wave.Count; j++)
                {
                    var a = slots200[wave[i]];
                    var b = slots200[wave[j]];
                    float dx = a.Position.x - b.Position.x;
                    float dz = a.Position.z - b.Position.z;
                    if (dx * dx + dz * dz <= SpatialBuildingBatcher.MinIsolationDistanceSq) allValid = false;
                    if (a.OriginalRoadEdge == b.OriginalRoadEdge) allValid = false;
                }
            }
        }
        Check(allValid && seen.Count == 200 && waves.Count <= 35,
            $"scenario 99A: 200-building spatial partition covers all 200 buildings in {waves.Count} isolated waves (<=8/wave, strictly >64m apart)");

        // 2. Live SnapshotReplay.Step test with 8 distant buildings (>100m) + 1 close neighbor (25m) + 1 shared-road building
        var em = new EntityManager();
        Entity bldPrefab = MakeObjectPrefab(em, 60000);
        var blds = new List<Entity>();
        var roadEdges = new Entity[10];
        for (int i = 0; i < 10; i++) roadEdges[i] = em.Make(60010 + i);

        // 8 distant buildings at x = 0, 120, 240, ..., 840 on distinct roads
        for (int i = 0; i < 8; i++)
        {
            Entity b = MakeStaticObject(em, 60100 + i, bldPrefab, new float3(i * 120f, 0f, 0f), building: true);
            em.SetComponentData(b, new Game.Buildings.Building { m_RoadEdge = roadEdges[i] });
            blds.Add(b);
        }
        // Building 9: only 25m away from Building 0 (<= 64m -> MUST NOT join Building 0's wave)
        Entity closeBld = MakeStaticObject(em, 60108, bldPrefab, new float3(25f, 0f, 0f), building: true);
        em.SetComponentData(closeBld, new Game.Buildings.Building { m_RoadEdge = roadEdges[8] });
        blds.Add(closeBld);
        // Building 10: 500m away from Building 0, but shares roadEdges[0] -> MUST NOT join Building 0's wave
        Entity sameRoadBld = MakeStaticObject(em, 60109, bldPrefab, new float3(0f, 0f, 500f), building: true);
        em.SetComponentData(sameRoadBld, new Game.Buildings.Building { m_RoadEdge = roadEdges[0] });
        blds.Add(sameRoadBld);

        var replay = new SnapshotReplay { UseTempModeForBuildingUnits = true, EnableSpatialBuildingBatching = false };
        var plan = Cascade.Plan(em, blds);
        var snapOff = replay.CaptureDetachedSnapshot(em, plan);
        var snapOn = replay.CaptureDetachedSnapshot(em, plan);
        foreach (var b in blds) em.DestroyEntity(b);

        // 2A. Default OFF: strictly 1 building per Frame F
        Check(replay.StartDetachedUndo(snapOff, UndoAssetMask.All), "scenario 99B: Undo starts with spatial batching OFF");
        UnityEngine.Time.frameCount = 7000;
        var ecbOff = new EntityCommandBuffer();
        replay.Step(em, ecbOff, out bool doneOff);
        var defsOff = ReadEmittedComponents<Game.Tools.CreationDefinition>(ecbOff);
        Check(!doneOff && defsOff.Count == 1 && (defsOff[0].m_Flags & Game.Tools.CreationFlags.Permanent) == 0,
            "scenario 99B: EnableSpatialBuildingBatching=false emits strictly 1 Temp building per cycle");
        replay.StopActiveUndo();

        // 2B. Opt-in ON: Wave 1 emits all 8 distant buildings in ONE Temp cycle; Wave 2 emits closeBld + sameRoadBld!
        replay.EnableSpatialBuildingBatching = true;
        Check(replay.StartDetachedUndo(snapOn, UndoAssetMask.All), "scenario 99C: Undo starts with spatial batching ON");
        UnityEngine.Time.frameCount = 7010;
        var ecbWave1 = new EntityCommandBuffer();
        replay.Step(em, ecbWave1, out bool doneW1);
        var defsW1 = ReadEmittedComponents<Game.Tools.CreationDefinition>(ecbWave1);
        var objsW1 = ReadEmittedComponents<Game.Tools.ObjectDefinition>(ecbWave1);
        bool wave1Isolated = defsW1.Count == 8 && objsW1.Count == 8;
        for (int i = 0; i < objsW1.Count && wave1Isolated; i++)
        {
            for (int j = i + 1; j < objsW1.Count; j++)
            {
                float dx = objsW1[i].m_Position.x - objsW1[j].m_Position.x;
                float dz = objsW1[i].m_Position.z - objsW1[j].m_Position.z;
                if (dx * dx + dz * dz <= SpatialBuildingBatcher.MinIsolationDistanceSq) wave1Isolated = false;
            }
        }
        Check(!doneW1 && wave1Isolated && replay.ConsumeTempBuildingEmitted(),
            "scenario 99C: Wave 1 batches all 8 mutually >64m distant buildings on distinct streets into 1 Temp wave");

        UnityEngine.Time.frameCount = 7012;
        var ecbWave2 = new EntityCommandBuffer();
        replay.Step(em, ecbWave2, out _);
        var defsW2 = ReadEmittedComponents<Game.Tools.CreationDefinition>(ecbWave2);
        Check(defsW2.Count == 2,
            "scenario 99C: Wave 2 emits the remaining 2 buildings (closeBld at (25,0) & sameRoadBld at (0,500), mutually >64m apart & distinct roads)");
    }

    private static void ScenarioCompactTerrainSubRectDiffStorage()
    {
        const int res = 256;
        var liveHeights = new ushort[res * res];
        for (int z = 0; z < res; z++)
            for (int x = 0; x < res; x++)
                liveHeights[z * res + x] = (ushort)(1000 + (z * 3 + x) % 500);

        var patch = new TerrainPatchData(res, res);
        var key = new TerrainTileKey(1, 1); // Tile covers [64..127] x [64..127]

        // 1. Small 12x12 dab at [70..81] x [72..83] -> 288 bytes (vs 8192 bytes full tile)
        Check(patch.TryCaptureSubRectFromSampler(key, 70, 81, 72, 83, (x, z) => liveHeights[z * res + x]),
            "scenario 100A: captures initial 12x12 sub-rect");
        var sub = patch.Tiles[key];
        Check(sub.LocalMinX == 6 && sub.LocalMinZ == 8 && sub.Width == 12 && sub.Height == 12 &&
              patch.EstimatedBytes == 12 * 12 * 2 && !sub.IsFullTile,
            "scenario 100A: sub-rect stores tight 12x12 slice (288 bytes, >96% reduction vs 64x64 tile)");

        // 2. Mutate heightmap inside first dab to 9999, then extend stroke to [78..93] x [72..87]
        ushort orig75_75 = liveHeights[75 * res + 75];
        ushort orig90_85 = liveHeights[85 * res + 90];
        for (int z = 72; z <= 83; z++)
            for (int x = 70; x <= 81; x++)
                liveHeights[z * res + x] = 9999;

        Check(patch.TryCaptureSubRectFromSampler(key, 78, 93, 72, 87, (x, z) => liveHeights[z * res + x]),
            "scenario 100B: overlapping brush frame expands sub-rect to union");
        Check(sub.LocalMinX == 6 && sub.LocalMinZ == 8 && sub.Width == 24 && sub.Height == 16,
            "scenario 100B: union rect spans [70..93] x [72..87] (24x16)");

        // Build GPU copy batch and verify lossless restore: (75,75) == orig75_75 (NOT 9999!), (90,85) == orig90_85
        var batches = patch.BuildCopyBatches((x, z) => liveHeights[z * res + x]);
        Check(batches.Count == 1 && batches[0].DstX == 70 && batches[0].DstY == 72 &&
              batches[0].Width == 24 && batches[0].Height == 16,
            "scenario 100B: BuildCopyBatches emits tight 24x16 GPU batch at (70,72)");
        ushort restored75_75 = batches[0].Pixels[(75 - 72) * 24 + (75 - 70)];
        ushort restored90_85 = batches[0].Pixels[(85 - 72) * 24 + (90 - 70)];
        Check(restored75_75 == orig75_75 && restored90_85 == orig90_85,
            "scenario 100B: First-Write-Wins preserved pre-stroke (75,75) and sampled newly exposed (90,85) losslessly");

        // 3. >75% dirty area automatically promotes to full 64x64 tile
        var key2 = new TerrainTileKey(2, 2); // [128..191] x [128..191]
        Check(patch.TryCaptureSubRectFromSampler(key2, 128, 185, 128, 185, (x, z) => liveHeights[z * res + x]) &&
              patch.Tiles[key2].IsFullTile && patch.Tiles[key2].Width == 64 && patch.Tiles[key2].Height == 64,
            "scenario 100C: dirty rect >75% of tile area promotes automatically to full 64x64 tile");
    }

    private static void ScenarioJumpToStepMultiStepUndoQueue()
    {
        bool prevRuntime = Mod.RuntimeActive;
        var prevReplay = Mod.Replay;
        try
        {
            Mod.RuntimeActive = true;
            var world = new World();
            var em = world.EntityManager;
            var tools = world.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
            tools.activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" };
            tools.actionMode = Game.GameMode.Game;

            var replaySys = world.GetOrCreateSystemManaged<UndoReplaySystem>();
            var barrier = world.GetOrCreateSystemManaged<Game.Tools.ToolOutputBarrier>();
            replaySys.CreateForTest();
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

            Entity propPrefab = MakeObjectPrefab(em, 60200);
            var stepIds = new List<int>();
            var createdProps = new List<Entity>();
            for (int i = 0; i < 5; i++)
            {
                Entity p = MakeStaticObject(em, 60210 + i * 2, propPrefab, new float3(i * 10f, 0f, 0f), building: false);
                Entity t = MakeStaticObject(em, 60211 + i * 2, propPrefab, new float3(i * 10f, 0f, 0f), building: false);
                em.AddComponentData(t, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
                UnityEngine.Time.frameCount = 7100 + i * 10;
                replaySys.History.OnPreApply(em, tools, replaySys.Snapshots, tempQ, zoneQ);
                em.DestroyEntity(t);
                em.AddComponentData(p, new Game.Common.Created());
                em.AddComponentData(p, new Game.Common.Applied());
                replaySys.History.OnPostApply(em, createdQ);
                em.RemoveComponent<Game.Common.Created>(p);
                replaySys.History.FlushOpenStroke();
                stepIds.Add(replaySys.History.PeekTopTransaction().StepId);
                createdProps.Add(p);
            }

            Check(replaySys.History.HistoryDepth == 5, "scenario 101: recorded 5 distinct history steps");
            Check(replaySys.RequestUndoToStep(stepIds[0]) && replaySys.HasActiveBatchUndo && replaySys.BatchUndoTotal == 5,
                "scenario 101: RequestUndoToStep(oldest) queues all 5 steps");

            // Drive replay loop across frames; destroy any entity receiving Deleted from ECB
            int frame = 7200;
            for (int tick = 0; tick < 80 && (replaySys.HasActiveBatchUndo || replaySys.History.HasActiveUndo); tick++)
            {
                UnityEngine.Time.frameCount = frame++;
                barrier.ClearBuffer();
                replaySys.UpdateForTest();
                if (barrier.CurrentBuffer != null)
                {
                    foreach (var cmd in barrier.CurrentBuffer.Commands)
                    {
                        if (cmd.Type == typeof(Game.Common.Deleted) && em.Exists(cmd.Entity))
                        {
                            em.DestroyEntity(cmd.Entity);
                        }
                    }
                }
            }

            bool allDeleted = createdProps.All(p => !em.Exists(p));
            Check(allDeleted && !replaySys.HasActiveBatchUndo &&
                  replaySys.History.HistoryDepth == 0 && replaySys.History.RedoHistoryDepth == 5,
                "scenario 101: all 5 steps undid sequentially via Jump-to-Step and pushed 5 symmetric Redo entries");

            replaySys.DestroyForTest();
        }
        finally
        {
            Mod.RuntimeActive = prevRuntime;
            Mod.Replay = prevReplay;
        }
    }

    private static void ScenarioJumpToStepConflictHardBrake()
    {
        bool prevRuntime = Mod.RuntimeActive;
        var prevReplay = Mod.Replay;
        try
        {
            Mod.RuntimeActive = true;
            var world = new World();
            var em = world.EntityManager;
            var tools = world.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
            tools.activeTool = new Game.Tools.ToolBaseSystem { toolID = "Object Tool" };
            tools.actionMode = Game.GameMode.Game;

            var replaySys = world.GetOrCreateSystemManaged<UndoReplaySystem>();
            var barrier = world.GetOrCreateSystemManaged<Game.Tools.ToolOutputBarrier>();
            replaySys.CreateForTest();
            CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);

            Entity propPrefab = MakeObjectPrefab(em, 60300);
            Entity netPrefab = em.Make(60301);
            em.AddComponentData(netPrefab, new Game.Prefabs.NetData());

            // Step 1 & Step 2: two props
            int step1Id = 0;
            for (int i = 0; i < 2; i++)
            {
                Entity p = MakeStaticObject(em, 60310 + i * 2, propPrefab, new float3(i * 10f, 0f, 0f), building: false);
                Entity t = MakeStaticObject(em, 60311 + i * 2, propPrefab, new float3(i * 10f, 0f, 0f), building: false);
                em.AddComponentData(t, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
                UnityEngine.Time.frameCount = 7300 + i * 10;
                replaySys.History.OnPreApply(em, tools, replaySys.Snapshots, tempQ, zoneQ);
                em.DestroyEntity(t);
                em.AddComponentData(p, new Game.Common.Created());
                em.AddComponentData(p, new Game.Common.Applied());
                replaySys.History.OnPostApply(em, createdQ);
                em.RemoveComponent<Game.Common.Created>(p);
                replaySys.History.FlushOpenStroke();
                if (i == 0) step1Id = replaySys.History.PeekTopTransaction().StepId;
            }

            // Step 3: road upgrade (which we will externally mutate to force UndoRoadConflict!)
            Entity n1 = MakeJunctionAt(em, 60320, new float3(0, 0, 20));
            Entity n2 = MakeJunctionAt(em, 60321, new float3(40, 0, 20));
            Entity edge = MakeEdge(em, 60322, netPrefab, n1, n2, 0f, 40f);
            tools.activeTool.toolID = "Upgrade Tool";
            Entity tEdge = em.Make(60323);
            em.AddComponentData(tEdge, new Game.Tools.Temp { m_Original = edge, m_Flags = Game.Tools.TempFlags.Upgrade });
            em.AddComponentData(tEdge, new Game.Net.Edge { m_Start = n1, m_End = n2 });
            UnityEngine.Time.frameCount = 7330;
            replaySys.History.OnPreApply(em, tools, replaySys.Snapshots, tempQ, zoneQ);
            em.AddComponentData(edge, new Game.Net.Upgraded
            {
                m_Flags = new Game.Prefabs.CompositionFlags(Game.Prefabs.CompositionFlags.General.Edge, Game.Prefabs.CompositionFlags.Side.WideSidewalk, default),
            });
            em.DestroyEntity(tEdge);
            replaySys.History.OnPostApply(em, createdQ);
            replaySys.History.FlushOpenStroke();

            // Step 4: top prop
            tools.activeTool.toolID = "Object Tool";
            Entity p4 = MakeStaticObject(em, 60330, propPrefab, new float3(50f, 0f, 0f), building: false);
            Entity t4 = MakeStaticObject(em, 60331, propPrefab, new float3(50f, 0f, 0f), building: false);
            em.AddComponentData(t4, new Game.Tools.Temp { m_Flags = Game.Tools.TempFlags.Create });
            UnityEngine.Time.frameCount = 7340;
            replaySys.History.OnPreApply(em, tools, replaySys.Snapshots, tempQ, zoneQ);
            em.DestroyEntity(t4);
            em.AddComponentData(p4, new Game.Common.Created());
            em.AddComponentData(p4, new Game.Common.Applied());
            replaySys.History.OnPostApply(em, createdQ);
            em.RemoveComponent<Game.Common.Created>(p4);
            replaySys.History.FlushOpenStroke();

            // External edit mutates edge prefab so Step 3 will hit UndoRoadConflict
            Entity otherNetPrefab = em.Make(60335);
            em.SetComponentData(edge, new Game.Prefabs.PrefabRef { m_Prefab = otherNetPrefab });

            Check(replaySys.RequestUndoToStep(step1Id) && replaySys.BatchUndoTotal == 4,
                "scenario 102: Jump-to-Step starts 4-step batch");

            int frame = 7400;
            for (int tick = 0; tick < 50 && (replaySys.HasActiveBatchUndo || replaySys.History.HasActiveUndo); tick++)
            {
                UnityEngine.Time.frameCount = frame++;
                barrier.ClearBuffer();
                replaySys.UpdateForTest();
                if (barrier.CurrentBuffer != null)
                {
                    foreach (var cmd in barrier.CurrentBuffer.Commands)
                    {
                        if (cmd.Type == typeof(Game.Common.Deleted) && em.Exists(cmd.Entity))
                        {
                            em.DestroyEntity(cmd.Entity);
                        }
                    }
                }
            }

            var uiAfter = replaySys.History.GetSelectiveUiSnapshot(UndoAssetMask.All, replaySys.Snapshots);
            Check(!em.Exists(p4) &&
                  uiAfter.FinishedNotice == "UndoRoadConflict" &&
                  !replaySys.HasActiveBatchUndo &&
                  replaySys.History.HistoryDepth == 2,
                "scenario 102: Jump-to-Step hard-brakes immediately on Step 3 UndoRoadConflict, leaving Steps 1 & 2 safely untouched");

            // Pause immediately cancels an active batch queue
            Check(replaySys.RequestUndoToStep(step1Id) && replaySys.HasActiveBatchUndo,
                "scenario 102: second 2-step batch starts");
            replaySys.Pause();
            Check(!replaySys.HasActiveBatchUndo && replaySys.BatchUndoTotal == 0,
                "scenario 102: Pause() clears remaining batch undo queue immediately");

            replaySys.DestroyForTest();
        }
        finally
        {
            Mod.RuntimeActive = prevRuntime;
            Mod.Replay = prevReplay;
        }
    }

    private static void ScenarioRouteStyleMetadataWatcherUndoRedo()
    {
        bool prevRuntime = Mod.RuntimeActive;
        bool prevRouteStyle = Mod.Settings.UndoTrackRouteStyle;
        bool prevPolicies = Mod.Settings.UndoTrackPoliciesAndNames;
        var prevReplay = Mod.Replay;
        try
        {
            Mod.RuntimeActive = true;
            Mod.Settings.UndoTrackRouteStyle = false;
            Mod.Settings.UndoTrackPoliciesAndNames = false;

            var world = new World();
            var em = world.EntityManager;
            var tools = world.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
            tools.activeTool = new Game.Tools.ToolBaseSystem { toolID = "Default Tool" };
            tools.actionMode = Game.GameMode.Game;

            var replaySys = world.GetOrCreateSystemManaged<UndoReplaySystem>();
            var watchSys = world.GetOrCreateSystemManaged<UndoMetadataWatchSystem>();
            var barrier = world.GetOrCreateSystemManaged<Game.Tools.ToolOutputBarrier>();
            replaySys.CreateForTest();
            watchSys.CreateForTest();

            Entity routePrefab = em.Make(60400);
            Entity vehPrefabA = em.Make(60401);
            Entity vehPrefabB = em.Make(60402);
            Entity route = em.Make(60410);
            em.AddComponentData(route, new Game.Routes.Route());
            em.AddComponentData(route, new Game.Prefabs.PrefabRef { m_Prefab = routePrefab });
            em.AddComponentData(route, new Game.Routes.Color { m_Color = new UnityEngine.Color32(255, 0, 0, 255) });
            var vBuf = em.AddBuffer<Game.Routes.VehicleModel>(route);
            vBuf.Add(new Game.Routes.VehicleModel { m_PrimaryPrefab = vehPrefabA });
            var mBuf = em.AddBuffer<Game.Routes.RouteModifier>(route);
            mBuf.Add(new Game.Routes.RouteModifier { m_Delta = new float2(10f, 0f) });

            tools.selected = route;

            // 1. Default OFF: zero polls even across 10 updates
            for (int f = 7500; f < 7510; f++)
            {
                UnityEngine.Time.frameCount = f;
                watchSys.UpdateForTest();
            }
            Check(watchSys.PollCountForTest == 0 && replaySys.History.HistoryDepth == 0,
                "scenario 103A: UndoMetadataWatchSystem does zero work when both opt-in toggles are false");

            // 2. Enable UndoTrackRouteStyle: baseline frame, then drag color/model/modifier over 3 frames -> 1 coalesced step after 15-frame debounce
            Mod.Settings.UndoTrackRouteStyle = true;
            UnityEngine.Time.frameCount = 7520;
            watchSys.UpdateForTest(); // Baseline captured

            UnityEngine.Time.frameCount = 7521;
            em.SetComponentData(route, new Game.Routes.Color { m_Color = new UnityEngine.Color32(0, 128, 255, 255) });
            watchSys.UpdateForTest();

            UnityEngine.Time.frameCount = 7522;
            vBuf.Clear();
            vBuf.Add(new Game.Routes.VehicleModel { m_PrimaryPrefab = vehPrefabB });
            watchSys.UpdateForTest();

            UnityEngine.Time.frameCount = 7523;
            mBuf.Clear();
            mBuf.Add(new Game.Routes.RouteModifier { m_Delta = new float2(25f, 0f) });
            watchSys.UpdateForTest();

            // Not flushed yet before 15 frames elapsed
            UnityEngine.Time.frameCount = 7530;
            watchSys.UpdateForTest();
            Check(replaySys.History.HistoryDepth == 0, "scenario 103B: debounce holds dirty slider changes before 15 idle frames");

            // Frame 7538 (7523 + 15): flushes 1 coalesced Metadata transaction
            UnityEngine.Time.frameCount = 7538;
            watchSys.UpdateForTest();
            var top = replaySys.History.PeekTopTransaction();
            Check(replaySys.History.HistoryDepth == 1 && top != null && top.Kind == GlobalUndoActionKind.Metadata &&
                  top.MetadataChanges.Count == 1 &&
                  (top.MetadataChanges[0].Flags & (MetadataChangeFlags.RouteColor | MetadataChangeFlags.RouteVehicleModel | MetadataChangeFlags.RouteModifiers)) ==
                  (MetadataChangeFlags.RouteColor | MetadataChangeFlags.RouteVehicleModel | MetadataChangeFlags.RouteModifiers),
                "scenario 103B: debounced route style changes coalesce into 1 Metadata transaction capturing Color, VehicleModel & RouteModifier");

            // Undo restores Red + vehPrefabA + delta(10,0) + Updated
            Check(replaySys.History.StartOrResumeUndo(UndoAssetMask.All, replaySys.Snapshots), "scenario 103C: Route style Undo starts");
            barrier.ClearBuffer();
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out bool doneUndo);
            var colCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Entity == route && c.Type == typeof(Game.Routes.Color));
            var vehCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Entity == route && c.Type == typeof(Game.Routes.VehicleModel));
            var modCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Entity == route && c.Type == typeof(Game.Routes.RouteModifier));
            var vehRestored = vehCmd?.Value as DynamicBuffer<Game.Routes.VehicleModel>;
            var modRestored = modCmd?.Value as DynamicBuffer<Game.Routes.RouteModifier>;
            Check(doneUndo && colCmd != null && ((Game.Routes.Color)colCmd.Value).m_Color.r == 255 &&
                  vehRestored != null && vehRestored.Count == 1 && vehRestored[0].m_PrimaryPrefab == vehPrefabA &&
                  modRestored != null && modRestored.Count == 1 && math.abs(modRestored[0].m_Delta.x - 10f) < 1e-3f &&
                  barrier.CurrentBuffer.Commands.Any(c => c.Entity == route && c.Type == typeof(Game.Common.Updated)),
                "scenario 103C: Route style Undo restores Color, VehicleModel, RouteModifier and marks Updated");

            // Apply undo state to EM -> Redo restores Blue + vehPrefabB + delta(25,0)
            em.SetComponentData(route, new Game.Routes.Color { m_Color = new UnityEngine.Color32(255, 0, 0, 255) });
            vBuf.Clear(); vBuf.Add(new Game.Routes.VehicleModel { m_PrimaryPrefab = vehPrefabA });
            mBuf.Clear(); mBuf.Add(new Game.Routes.RouteModifier { m_Delta = new float2(10f, 0f) });
            Check(replaySys.History.StartOrResumeRedo(UndoAssetMask.All, replaySys.Snapshots), "scenario 103D: Route style Redo starts");
            barrier.ClearBuffer();
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out bool doneRedo);
            var redoCol = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Entity == route && c.Type == typeof(Game.Routes.Color));
            Check(doneRedo && redoCol != null && ((Game.Routes.Color)redoCol.Value).m_Color.b == 255,
                "scenario 103D: Route style Redo re-applies Blue route style cleanly");

            replaySys.DestroyForTest();
        }
        finally
        {
            Mod.Settings.UndoTrackRouteStyle = prevRouteStyle;
            Mod.Settings.UndoTrackPoliciesAndNames = prevPolicies;
            Mod.RuntimeActive = prevRuntime;
            Mod.Replay = prevReplay;
        }
    }

    private static void ScenarioPolicyAndCustomNameUndoRedo()
    {
        bool prevRuntime = Mod.RuntimeActive;
        bool prevPolicies = Mod.Settings.UndoTrackPoliciesAndNames;
        var prevReplay = Mod.Replay;
        try
        {
            Mod.RuntimeActive = true;
            Mod.Settings.UndoTrackPoliciesAndNames = true;

            var world = new World();
            var em = world.EntityManager;
            var tools = world.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
            tools.activeTool = new Game.Tools.ToolBaseSystem { toolID = "Default Tool" };
            tools.actionMode = Game.GameMode.Game;
            var nameSys = world.GetOrCreateSystemManaged<Game.UI.NameSystem>();

            var replaySys = world.GetOrCreateSystemManaged<UndoReplaySystem>();
            var watchSys = world.GetOrCreateSystemManaged<UndoMetadataWatchSystem>();
            var barrier = world.GetOrCreateSystemManaged<Game.Tools.ToolOutputBarrier>();
            replaySys.CreateForTest();
            watchSys.CreateForTest();

            Entity distPrefab = em.Make(60500);
            Entity policyPrefab = em.Make(60501);
            Entity district = em.Make(60510);
            em.AddComponentData(district, new Game.Areas.Area());
            em.AddComponentData(district, new Game.Areas.District());
            em.AddComponentData(district, new Game.Prefabs.PrefabRef { m_Prefab = distPrefab });
            var pBuf = em.AddBuffer<Game.Policies.Policy>(district);

            // Select district -> baseline
            tools.selected = district;
            UnityEngine.Time.frameCount = 7600;
            watchSys.UpdateForTest();

            // Enable a policy & set custom name, then deselect (triggers immediate flush!)
            pBuf.Add(new Game.Policies.Policy(policyPrefab, Game.Policies.PolicyFlags.Active, 1f));
            nameSys.SetCustomName(district, "星辰新区");
            UnityEngine.Time.frameCount = 7601;
            watchSys.UpdateForTest();

            tools.selected = Entity.Null;
            UnityEngine.Time.frameCount = 7602;
            watchSys.UpdateForTest();

            var top = replaySys.History.PeekTopTransaction();
            Check(replaySys.History.HistoryDepth == 1 && top != null && top.Kind == GlobalUndoActionKind.Metadata &&
                  top.PrimaryLabel == "星辰新区" &&
                  (top.MetadataChanges[0].Flags & (MetadataChangeFlags.Policies | MetadataChangeFlags.CustomName)) ==
                  (MetadataChangeFlags.Policies | MetadataChangeFlags.CustomName),
                "scenario 104A: deselecting immediately flushes District Policy + CustomName Metadata transaction with PrimaryLabel");

            // Undo reverts Policy buffer to empty AND clears custom name via NameSystem
            Check(replaySys.History.StartOrResumeUndo(UndoAssetMask.All, replaySys.Snapshots), "scenario 104B: Policy/Name Undo starts");
            barrier.ClearBuffer();
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out bool doneUndo, false, nameSys);
            var polCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Entity == district && c.Type == typeof(Game.Policies.Policy));
            var polRestored = polCmd?.Value as DynamicBuffer<Game.Policies.Policy>;
            Check(doneUndo && polRestored != null && polRestored.Count == 0 &&
                  !nameSys.TryGetCustomName(district, out _),
                "scenario 104B: Undo clears district Policy buffer and restores empty default name");

            // Apply empty policy buffer to EM -> Redo restores Policy & "星辰新区"
            pBuf.Clear();
            Check(replaySys.History.StartOrResumeRedo(UndoAssetMask.All, replaySys.Snapshots), "scenario 104C: Policy/Name Redo starts");
            barrier.ClearBuffer();
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out bool doneRedo, false, nameSys);
            var polRedoCmd = barrier.CurrentBuffer.Commands.FirstOrDefault(c => c.Entity == district && c.Type == typeof(Game.Policies.Policy));
            var polRedo = polRedoCmd?.Value as DynamicBuffer<Game.Policies.Policy>;
            Check(doneRedo && polRedo != null && polRedo.Count == 1 && polRedo[0].m_Policy == policyPrefab &&
                  nameSys.TryGetCustomName(district, out string redoName) && redoName == "星辰新区",
                "scenario 104C: Redo restores Policy and custom name '星辰新区'");

            // External rename causes conflict guard to skip safely without overwriting
            pBuf.Add(new Game.Policies.Policy(policyPrefab, Game.Policies.PolicyFlags.Active, 1f));
            nameSys.SetCustomName(district, "手动改名");
            Check(replaySys.History.StartOrResumeUndo(UndoAssetMask.All, replaySys.Snapshots), "scenario 104D: Conflict Undo starts");
            barrier.ClearBuffer();
            replaySys.History.TickReplay(em, barrier, null, null, null, null, replaySys.Snapshots, out bool doneConflict, false, nameSys);
            var uiState = replaySys.History.GetGlobalUiState(tools);
            Check(doneConflict && nameSys.TryGetCustomName(district, out string keptName) && keptName == "手动改名" &&
                  uiState.ToastSkipReason == "moved_target:1",
                "scenario 104D: external custom-name drift skips safely without clobbering and reports moved_target:1");

            replaySys.DestroyForTest();
        }
        finally
        {
            Mod.Settings.UndoTrackPoliciesAndNames = prevPolicies;
            Mod.RuntimeActive = prevRuntime;
            Mod.Replay = prevReplay;
        }
    }
}
