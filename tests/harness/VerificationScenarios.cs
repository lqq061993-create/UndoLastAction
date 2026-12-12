using System;
using System.Diagnostics;
using Game.Common;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using UndoLastAction;

internal static partial class HarnessProgram
{
    private static void VerifyRebuiltAssets()
    {
        var em = new EntityManager();
        var table = new EntityRemapTable();
        var query = em.CreateEntityQuery(ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<PrefabRef>());
        Entity prefab = MakeObjectPrefab(em, 61000);
        Entity old = em.Make(61001), road = em.Make(61002);
        em.DestroyEntity(old);
        em.Set(road, new Game.Net.Edge());
        Entity building = MakeStaticObject(em, 61003, prefab, float3.zero, true);
        em.Set(building, new Created());
        em.Set(building, new PseudoRandomSeed { m_Seed = 77 });
        int frame = UnityEngine.Time.frameCount;
        void Start()
        {
            table.Clear();
            table.BeginVerification("building");
            table.ExpectObject(old, prefab, 77, float3.zero, quaternion.identity, default, true, road);
            table.Observe(em, query, frame);
        }
        Start();
        table.Observe(em, query, frame + 4);
        Check(table.HasPending, "allow the driveway to settle");
        table.Observe(em, query, frame + 12);
        Check(table.Verification == "0|1|0|0|entrance|61001|0" && table.Resolve(em, old, prefab) == old,
            "a missing entrance identifies its building and prevents remapping");
        Start();
        em.Set(building, new Game.Buildings.Building { m_RoadEdge = road });
        table.Observe(em, query, frame + 4);
        Check(table.Verification == "1|0|0|0|" && table.Resolve(em, old, prefab) == building, "connected building verified");
        Start();
        em.Set(building, new Owner { m_Owner = road });
        table.Observe(em, query, frame + 4);
        Check(table.NeedsReview && table.Verification.Contains("owner|61001"), "owner changed during observation");
        em.RemoveComponent<Owner>(building);
        Start();
        em.Set(building, new PrefabRef { m_Prefab = road });
        table.Observe(em, query, frame + 4);
        Check(table.NeedsReview && table.Resolve(em, old, prefab) == old, "last-frame replacement cannot inherit a remap");
        table.Clear();
        Check(table.Verification == "", "world reset discards verification");
    }

    private static void VerifyRebuiltRoute()
    {
        var em = new EntityManager();
        var table = new EntityRemapTable();
        var query = em.CreateEntityQuery(ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<PrefabRef>());
        Entity old = em.Make(62000), prefab = em.Make(62001), stop = em.Make(62002);
        em.DestroyEntity(old);
        var pos = new float3(10, 0, 0);
        Entity route = MakeRouteEntity(em, 62003, prefab, default, (62004, float3.zero, stop), (62005, pos, stop));
        em.Set(route, new Created());
        var target = new[] { new RouteWaypointSnapshot { ConnectedEntity = stop },
            new RouteWaypointSnapshot { ConnectedEntity = stop, Position = pos },
            new RouteWaypointSnapshot { ConnectedEntity = stop, Position = pos * 2 } };
        int frame = UnityEngine.Time.frameCount;
        table.ExpectRoute(old, prefab, target);
        table.Observe(em, query, frame);
        table.Observe(em, query, frame + 4);
        Check(table.Verification == "0|1|0|0|stop|62000|3" && table.Resolve(em, old, prefab) == old,
            "first waypoint alone cannot certify a route with a missing stop");
        Check(table.IssuePosition is float3 point && point.x == 20, "locate the missing third stop");
        var world = new World();
        var tools = world.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
        tools.actionMode = Game.GameMode.Game;
        var camera = new Game.CameraController { controllerEnabled = true };
        world.GetOrCreateSystemManaged<Game.Rendering.CameraUpdateSystem>().activeCameraController = camera;
        var replay = world.GetOrCreateSystemManaged<UndoReplaySystem>();
        bool oldActive = Mod.RuntimeActive;
        Mod.RuntimeActive = true;
        replay.CreateForTest();
        try
        {
            replay.History.Remaps.OmitStop(old, 3, pos * 2);
            Check(replay.FocusRestoreIssue() && camera.pivot.x == 20, "jump to the omitted stop position");
            camera.controllerEnabled = false;
            Check(!replay.FocusRestoreIssue(), "disabled camera is left alone");
            replay.Reset();
            Check(!replay.History.Remaps.IssuePosition.HasValue, "world reset clears old issue location");
        }
        finally { replay.DestroyForTest(); Mod.RuntimeActive = oldActive; }
        table.BeginVerification("modify");
        Check(table.IssuePosition == null, "do not retain coordinates from the last operation");
        table.ExpectRoute(route, prefab, target, inPlace: true);
        em.RemoveComponent<Game.Routes.Connected>(em.GetBuffer<Game.Routes.RouteWaypoint>(route)[1].m_Waypoint);
        table.Observe(em, query, frame + 4);
        Check(table.Verification == "0|1|0|0|stop|62003|2", "in-place route checks every connection without Created");
    }

    private static void VerifyNetworkAndCoverage()
    {
        var em = new EntityManager();
        var table = new EntityRemapTable();
        var query = em.CreateEntityQuery(ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<PrefabRef>());
        Entity prefab = em.Make(63000), old = em.Make(63001), road = em.Make(63002);
        Entity a = em.Make(63003), b = em.Make(63004);
        em.DestroyEntity(old);
        var path = new Colossal.Mathematics.Bezier4x3(float3.zero, new float3(1), new float3(2), new float3(3));
        em.Set(road, new Created());
        em.Set(road, new PrefabRef { m_Prefab = prefab });
        em.Set(road, new PseudoRandomSeed { m_Seed = 10 });
        em.Set(road, new Game.Net.Edge { m_Start = a, m_End = b });
        em.Set(road, new Game.Net.Curve { m_Bezier = path });
        em.Set(a, new Game.Net.Node());
        em.Set(b, new Game.Net.Node { m_Position = path.d });
        em.Buffer(a, new Game.Net.ConnectedEdge { m_Edge = road });
        void Observe()
        {
            table.Clear();
            table.ExpectNet(old, prefab, 10, path);
            table.Observe(em, query, UnityEngine.Time.frameCount);
            table.Observe(em, query, UnityEngine.Time.frameCount + 4);
        }
        Observe();
        Check(table.Verification == "0|1|0|0|junction|63001|0", "an edge needs both endpoint links");
        em.Buffer(b, new Game.Net.ConnectedEdge { m_Edge = road });
        Observe();
        Check(table.Resolve(em, old, prefab) == road && !table.NeedsReview, "both endpoints link back to the generated road");

        var replay = new SnapshotReplay();
        Entity prop = MakeStaticObject(em, 63005, MakeObjectPrefab(em, 63006), float3.zero);
        Entity invalid = em.Make(63007);
        em.Set(invalid, new Game.Net.Edge());
        var plan = Cascade.Plan(em, new[] { prop, invalid });
        replay.PrepareBatchedCapture(em, plan, estimateOnly: true);
        var estimates = replay.GetPreparedCoverage();
        Check(replay.FrozenCaptureRootsForTest == 0, "coverage preview retains no replayable roots");
        replay.PrepareBatchedCapture(em, plan);
        Check(estimates.Equals(replay.GetPreparedCoverage()), "lightweight preview agrees with a fresh capture");
        replay.RecordSubmittedBatch(em, plan, frozenOnly: true);
        var actual = replay.FinalizeDeferredCaptureDetached();
        Check(estimates.captured == 1 && estimates.uncaptured.Networks == 1 &&
            actual.TotalCount == estimates.captured && actual.NotCaptured.Equals(estimates.uncaptured),
            "single-pass estimates and final counts agree on unsupported roots");
        em.Set(prop, new Deleted());
        replay.PrepareBatchedCapture(em, plan);
        Check(replay.GetPreparedCoverage().captured == 0, "a later capture reads live state even for the same selection");
    }

    private static void BenchmarkCoverage()
    {
        foreach (int size in new[] { 128, 1000, 5000 })
        {
            var world = new World();
            var em = world.EntityManager;
            var host = new BulkDeleteCaptureHost(world, new GlobalUndoManager(), () => true, () => false, () => false);
            var prefab = MakeObjectPrefab(em, 70000);
            var items = new Entity[size];
            for (int i = 0; i < size; i++) items[i] = MakeStaticObject(em, 70001 + i, prefab, new float3(i, 0, 0));
            var preflight = new double[10];
            var snapshot = new double[10];
            var allocated = new double[10];
            for (int i = -3; i < 10; i++)
            {
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                var p = host.Preflight(world, em, "bench", i, items, items, items, false);
                long split = Stopwatch.GetTimestamp();
                var c = host.BeginCapture(world, em, "bench", i, items, items, false);
                long end = Stopwatch.GetTimestamp();
                if (p.capturedEst != size || c.captured != size || p.isPartial || c.isPartial || !c.ok)
                    throw new InvalidOperationException("coverage mismatch");
                if (i >= 0)
                {
                    preflight[i] = (split - start) * 1000d / Stopwatch.Frequency;
                    snapshot[i] = (end - split) * 1000d / Stopwatch.Frequency;
                    allocated[i] = GC.GetAllocatedBytesForCurrentThread() - bytes;
                }
                host.NotifyReset(world, c.ticketId, "bench");
            }
            static string Stats(double[] a) { Array.Sort(a); return $"{(a[4] + a[5]) / 2:F3}/{a[9]:F3}"; }
            Console.WriteLine($"n={size} median/max preflightMs={Stats(preflight)} snapshotMs={Stats(snapshot)} allocatedBytes={Stats(allocated)}");
            host.Dispose();
        }
    }
}
