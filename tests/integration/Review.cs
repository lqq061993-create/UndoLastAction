// Regression probes. Run only against the offline ECS substitutes, never in a live city.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using System.Text.Json;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using UndoLastAction;
using B = BulkDelete;

internal static class ReviewEntry
{
    public static int Main(string[] args) => HarnessProgram.RunAudit(args.Contains("--bridge-only"));
}

internal static partial class HarnessProgram
{
    private static int passed, failed;
    private static void Expect(string id, bool ok, string evidence)
    {
        if (ok) passed++; else failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {id} | {evidence}");
    }
    private static void RequireSetup(bool ok, string info)
    {
        if (!ok) throw new InvalidOperationException("Fixture invalid: " + info);
    }
    public static int RunAudit(bool bridgeOnly)
    {
        Mod.Settings = new Settings(null);
        Mod.Settings.SetDefaults();
        Mod.Settings.MaxUndoHistorySteps = 20;
        Mod.RuntimeActive = true;
        var tiers = (CompatibilityTier[])typeof(Compatibility).GetField("s_Tiers",
            BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        Array.Fill(tiers, CompatibilityTier.Verified);
        BridgeTrial("static");
        BridgeTrial("vehicle");
        BridgeTrial("creature");
        BridgeTrial("mixed");
        BridgeTrial("recordFault");
        BridgeTrial("finalFault");
        LostHost();
        EmptyCoverageAndHostReplacement();
        if (bridgeOnly) return Summary();
#if FACILITIES
        foreach (string mode in new[] { "partial", "cross", "retained" }) JunctionTrial(mode);
        BuildingWaveTrial(false);
        BuildingWaveTrial(true);
        RouteRetryTrial();
        FacilityRoundTrip();
        CheckConflictSignals();
        BridgeTrial("seventeen");
        foreach (string kind in new[] { "baseline", "interleaved", "reviewGap", "externalGap", "redoGap", "jumpGap", "stopGap", "history", "stop", "pausedRedo" })
            HistoryTrial(kind);
        foreach (string mode in new[] { "switch", "definition", "hover", "unrelated", "late", "occupied", "stopPending", "isolated", "diagnostic", "lateRoot", "route", "wrongRoute", "driveway", "foreignEdge", "wrongCurve" }) TempScope(mode);
        return Summary();
#else
        throw new InvalidOperationException("The full suite requires both 0.2.0 repositories. For older versions pass --bridge-only.");
#endif
    }
#if FACILITIES
    private static void CheckConflictSignals()
    {
        string[] pair = { "BulkDelete", "UndoLastAction" };
        Expect("two-independent-mods", !LoadedMods.Detect(pair) && !B.LoadedMods.Detect(pair), "pair allowed");
        Expect("duplicate-load", LoadedMods.Detect(new[] { "UndoLastAction", "UndoLastAction" }) &&
            B.LoadedMods.Detect(new[] { "BulkDelete", "bulkdelete" }), "case insensitive");
        Expect("legacy-load", LoadedMods.Detect(new[] { "MarqueeDelete" }) &&
            B.LoadedMods.Detect(new[] { "MarqueeDelete" }), "legacy assembly");
    }

    private static void FacilityRoundTrip()
    {
        var w = new World();
        var em = w.EntityManager;
        var history = new GlobalUndoManager();
        var host = new BulkDeleteCaptureHost(w, history, () => true, () => false, () => false);
        var standalone = new B.FacilityHistory();
        Expect("facility-standalone", !standalone.Enabled && standalone.Unchanged, "manual recovery shown");
        UndoBridgePublisher.Publish(host);
        var ticket = new B.FacilityHistory();
        try
        {
            var record = AppDomain.CurrentDomain.GetData("City2.UndoBridge.Facilities.v1")
                as Func<World, string, IReadOnlyDictionary<Entity, Game.Net.Upgraded>, bool>;
            Expect("facility-bridge", record != null, "independent extension, v1 table unchanged");
            if (record == null) return;
            var prefab = em.Make(73000);
            var a = MakeStaticObject(em, 73001, prefab, float3.zero);
            var b = MakeStaticObject(em, 73002, prefab, new float3(20, 0, 0));
            var road = MakeStaticObject(em, 73003, prefab, float3.zero);
            foreach (var node in new[] { a, b })
            {
                em.Set(node, new Game.Net.Node { m_Rotation = quaternion.identity });
                em.Buffer(node, new Game.Net.ConnectedEdge { m_Edge = road });
            }
            em.Set(road, new Game.Net.Edge { m_Start = a, m_End = b });
            var light = new Game.Net.Upgraded();
            light.m_Flags.m_General = (Game.Prefabs.CompositionFlags.General)32768;
            var walk = new Game.Net.Upgraded();
            walk.m_Flags.m_Left = (Game.Prefabs.CompositionFlags.Side)134217728;
            walk.m_Flags.m_Right = Game.Prefabs.CompositionFlags.Side.ParkingSpaces;
            var before = walk;
            before.m_Flags.m_Left = (Game.Prefabs.CompositionFlags.Side)67108864;
            em.Set(road, before);
            var batch = new Dictionary<Entity, Game.Net.Upgraded> { [a] = light };
            Expect("foreign-world", !record(new World(), "junction", batch), "wrong world refused");
            Expect("facility-host-change", !standalone.TryRecord(w, batch) && history.HistoryDepth == 0, "reconfirm");
            var layout = B.FacilityLayout.Read(em, road);
            var sideRoad = em.Make(73005);
            em.Set(sideRoad, new Game.Net.Edge { m_Start = b, m_End = em.Make(73007) });
            em.Set(sideRoad, new Game.Prefabs.PrefabRef { m_Prefab = prefab });
            em.GetBuffer<Game.Net.ConnectedEdge>(b).Clear();
            em.GetBuffer<Game.Net.ConnectedEdge>(b).Add(new Game.Net.ConnectedEdge { m_Edge = sideRoad });
            Expect("facility-half-disconnected", B.FacilityLayout.Read(em, road) == null, "both endpoints must reference the edge");
            em.GetBuffer<Game.Net.ConnectedEdge>(b).Clear();
            em.GetBuffer<Game.Net.ConnectedEdge>(b).Add(new Game.Net.ConnectedEdge { m_Edge = road });
            var invalid = new Dictionary<Entity, Game.Net.Upgraded> { [a] = light, [b] = walk };
            Expect("facility-invalid-batch", !ticket.TryRecord(w, invalid) && history.HistoryDepth == 0,
                "reject unrelated changes atomically");
            RequireSetup(ticket.TryRecord(w, batch), "record light");
            Expect("facility-duplicate", !ticket.TryRecord(w, batch) && history.HistoryDepth == 1, "reject duplicate target");
            em.Set(a, light);
            batch.Clear();
            batch[road] = walk;
            RequireSetup(ticket.TryRecord(w, batch), "record crossing");
            em.Set(road, walk);
            Expect("facility-group", history.HistoryDepth == 1 && history.PeekTopTransaction().InPlaceNetCount == 2,
                "two batches in one operation");
            var snap = new SnapshotReplay();
            var barrier = new ToolOutputBarrier();
            void Replay(bool redo)
            {
                barrier.ClearBuffer();
                UnityEngine.Time.frameCount++;
                RequireSetup(redo ? history.StartOrResumeRedo(UndoAssetMask.All, snap) :
                    history.StartOrResumeUndo(UndoAssetMask.All, snap), "start facility replay");
                history.TickReplay(em, barrier, null, null, null, null, snap, out _);
                if (barrier.CurrentBuffer == null) return;
                foreach (var cmd in barrier.CurrentBuffer.Commands)
                {
                    RequireSetup(cmd.Type == typeof(Game.Common.Updated) || cmd.Type == typeof(Game.Net.Upgraded), "only settings and refresh");
                    if (cmd.Type != typeof(Game.Net.Upgraded)) continue;
                    if (cmd.Kind == EntityCommandBuffer.Kind.RemoveComponent) em.RemoveComponent<Game.Net.Upgraded>(cmd.Entity);
                    else em.Set(cmd.Entity, (Game.Net.Upgraded)cmd.Value);
                }
            }
            Replay(false);
            Expect("facility-undo", !em.HasComponent<Game.Net.Upgraded>(a) &&
                em.GetComponentData<Game.Net.Upgraded>(road).m_Flags.Equals(before.m_Flags), "original override, opposite side intact");
            Replay(true);
            Expect("facility-redo", em.HasComponent<Game.Net.Upgraded>(a) &&
                em.GetComponentData<Game.Net.Upgraded>(road).m_Flags.Equals(walk.m_Flags), "reapply both");
            var replacement = em.Make(73006);
            em.Set(road, new Game.Prefabs.PrefabRef { m_Prefab = replacement });
            Expect("facility-replaced", !layout.Matches(B.FacilityLayout.Read(em, road)), "prefab changed");
            em.Set(road, new Game.Prefabs.PrefabRef { m_Prefab = prefab });
            var extra = em.Make(73004);
            em.Set(extra, new Game.Net.Edge { m_Start = b, m_End = a });
            em.GetBuffer<Game.Net.ConnectedEdge>(b).Add(new Game.Net.ConnectedEdge { m_Edge = extra });
            Expect("facility-preflight-drift", !layout.Matches(B.FacilityLayout.Read(em, road)), "changed road adjacency");
            Replay(false);
            Expect("facility-topology-conflict", barrier.CurrentBuffer == null && em.HasComponent<Game.Net.Upgraded>(a),
                "changed endpoint aborts the whole group");
        }
        finally { UndoBridgePublisher.Unpublish(host); }
        Expect("facility-detach", !ticket.Unchanged && AppDomain.CurrentDomain.GetData("City2.UndoBridge.Facilities.v1") == null, "released");
    }

#endif
    private static int Summary()
    {
        Console.WriteLine($"SUMMARY | passed={passed} failed={failed} total={passed + failed}");
        return failed == 0 ? 0 : 1;
    }
    private static void BridgeTrial(string kind)
    {
        var world = new World();
        var em = world.EntityManager;
        var history = new GlobalUndoManager();
        var host = new BulkDeleteCaptureHost(world, history, () => true, () => false, () => false);
        var logs = new List<string>();
        var client = new B.UndoBridgeClient(_ => false, logs.Add);
        var session = new B.UndoCaptureSession(client);
        UndoBridgePublisher.Publish(host);
        try
        {
            var table = (Dictionary<string, Delegate>)AppDomain.CurrentDomain.GetData(UndoBridgePublisher.Key);
            int batches = 0, resets = 0, finish = 0, finishArg = -1;
            var record = (Action<World, string, int, IReadOnlyCollection<Entity>>)table["recordBatch"];
            var reset = (Action<World, string, string>)table["notifyReset"];
            var finalize = (Func<World, string, int, string, (bool, int, int)>)table["finalizeCapture"];
            table["recordBatch"] = (Action<World, string, int, IReadOnlyCollection<Entity>>)((w, id, n, items) =>
            {
                batches++;
                if ((kind == "recordFault" || kind == "seventeen") && batches == 2) throw new Exception("test: second batch");
                record(w, id, n, items);
            });
            table["notifyReset"] = (Action<World, string, string>)((w, id, reason) =>
            {
                resets++; reset(w, id, reason);
            });
            table["finalizeCapture"] = (Func<World, string, int, string, (bool, int, int)>)((w, id, n, reason) =>
            {
                finish++; finishArg = n;
                if (kind == "finalFault") throw new Exception("test: finalization");
                return finalize(w, id, n, reason);
            });
            var prefab = MakeObjectPrefab(em, 11000);
            var a = MakeStaticObject(em, 11001, prefab, float3.zero);
            var b = MakeStaticObject(em, 11002, prefab, new float3(8, 0, 0));
            var v = MakeStaticObject(em, 11003, prefab, new float3(4, 0, 0));
            if (kind == "creature") em.AddComponentData(v, new Game.Creatures.Creature());
            else em.AddComponentData(v, new Game.Vehicles.Vehicle());
            Entity[] items = (kind == "vehicle" || kind == "creature") ? new[] { v } : kind == "mixed" ? new[] { a, v } : new[] { a, b };
            if (kind == "seventeen")
            {
                items = Enumerable.Range(1, 17).Select(i => MakeStaticObject(em, 12000 + i, prefab, new float3(i, 0, 0))).ToArray();
                var approval = session.Prepare(world, em, "audit17", 8, items, items, items, false, new B.PartialUndoGateState(), false);
                RequireSetup(approval.CanDelete && approval.CapturedCount == 17, "full 17 entry estimate");
                session.Record(world, items.Take(8).ToArray());
                session.Record(world, items.Skip(8).Take(8).ToArray());
                bool stop = session.CheckBeforeWrite(world) != null;
                bool savedAll = session.Finish(world, "record_failed");
                var snapshot = history.PeekTopTransaction()?.DeletedSnapshot;
                Expect("history-prefix", stop && !savedAll && finishArg == 2 && session.SavedCount == 8 &&
                    session.HistoryState == "partial" && snapshot?.TotalCount == 8 && snapshot.OperationId == "audit17",
                    $"batches={batches} saved={session.SavedCount} history={snapshot?.TotalCount} operation={snapshot?.OperationId}");
                return;
            }
            RequireSetup(client.QueryStatus(world).CanRecordBulkDelete, "bridge connection");
            var p = session.Prepare(world, em, "audit", 7, items, items, items, false, new B.PartialUndoGateState(), false);
            bool blocked = false, settled = true;
            if (p.CanDelete)
            {
                if (kind == "static")
                {
                    var status = client.QueryStatus(world);
                    bool optionsTabWarning = !status.CanRecordBulkDelete && !status.BlocksDemolition;
                    Expect("own-ticket-ui-inputs", !optionsTabWarning,
                        $"connected={status.Available} canRecord={status.CanRecordBulkDelete} blocksDemolition={status.BlocksDemolition} optionsTabUnavailableCondition={optionsTabWarning}");
                }
                foreach (var item in items) session.Record(world, new[] { item });
                blocked = session.CheckBeforeWrite(world) != null;
                settled = session.Finish(world, "complete");
            }
            string state = $"allowed={p.CanDelete} captured={p.CapturedCount} uncovered={p.UncapturedCount} history={history.HistoryDepth} batches={batches} resets={resets} finalCalls={finish} nextWriteBlocked={blocked} logLines={logs.Count}";
            if (kind == "static")
            {
                Expect("normal-bridge", p.CanDelete && p.CapturedCount == 2 && history.HistoryDepth == 1 && batches == 2, state);
                Expect("v1-finish-argument", finishArg == batches, $"submittedBatches={batches} argument3={finishArg} outstanding=0");
            }
            else if (kind == "vehicle" || kind == "creature" || kind == "mixed")
            {
                Expect(kind + "-needs-consent", !p.CanDelete && p.UncapturedCount == 1 && p.CapturedCount == (kind == "mixed" ? 1 : 0), state);
                var gate = new B.PartialUndoGateState();
                gate.Arm(7, false, p.CapturedCount, p.UncapturedCount, p.Reason);
                var accepted = session.Prepare(world, em, "consent", 7, items, items, items, false, gate, true);
                RequireSetup(accepted.CanDelete, "confirm dynamic selection");
                session.Record(world, items);
                bool done = session.Finish(world, "complete");
                Expect(kind + "-consent", done && accepted.UncapturedCount == 1 &&
                    history.HistoryDepth == (kind == "mixed" ? 1 : 0) && !host.BlocksReplay,
                    $"settled={done} history={history.HistoryDepth} missed={accepted.UncapturedCount}");
            }
            else if (kind == "recordFault")
                Expect("record-failure-detected", blocked && !settled && history.HistoryDepth == 1 && resets == 0 && finishArg == 2, state);
            else
                Expect("finish-failure-propagated", !settled && history.HistoryDepth == 0 && resets == 1, state);
        }
        finally { client.Detach(); UndoBridgePublisher.Unpublish(host); }
    }
    private static void EmptyCoverageAndHostReplacement()
    {
        var w = new World();
        var em = w.EntityManager;
        var client = new B.UndoBridgeClient(_ => false);
        var session = new B.UndoCaptureSession(client);
        var host = new BulkDeleteCaptureHost(w, new GlobalUndoManager(), () => true, () => false, () => false);
        UndoBridgePublisher.Publish(host);
        try
        {
            var roots = new[] { em.Make(2200) };
            var gate = new B.PartialUndoGateState();
            var empty = session.Prepare(w, em, "empty", 1, roots, roots, roots, false, gate, false);
            Expect("zero-coverage", !empty.CanDelete && empty.UncapturedCount > 0,
                $"allowed={empty.CanDelete} uncovered={empty.UncapturedCount}");
            session.Reset(w, "test");
            roots[0] = MakeStaticObject(em, 2201, MakeObjectPrefab(em, 2202), float3.zero);
            RequireSetup(session.Prepare(w, em, "live", 2, roots, roots, roots, false, gate, false).CanDelete, "start capture");
            session.Record(w, roots);
            host = new BulkDeleteCaptureHost(w, new GlobalUndoManager(), () => true, () => false, () => false);
            UndoBridgePublisher.Publish(host);
            bool blocked = session.CheckBeforeWrite(w) != null;
            bool finished = session.Finish(w, "replaced");
            Expect("replacement-host", blocked && !finished && !host.BlocksReplay,
                $"blocked={blocked} finished={finished}");
        }
        finally { client.Detach(); UndoBridgePublisher.Unpublish(host); }
    }

    private static void LostHost()
    {
        var world = new World();
        var em = world.EntityManager;
        var client = new B.UndoBridgeClient(_ => false);
        var session = new B.UndoCaptureSession(client);
        var gate = new B.PartialUndoGateState();
        var prop = MakeStaticObject(em, 2100, MakeObjectPrefab(em, 2102), float3.zero);
        var edge = em.Make(2101);
        em.AddComponentData(edge, new Game.Net.Edge()); // Lacks curve data, forcing one unsupported record.
        var items = new[] { prop, edge };
        var host = new BulkDeleteCaptureHost(world, new GlobalUndoManager(), () => true, () => false, () => false);
        UndoBridgePublisher.Publish(host);
        try
        {
            var p = session.Prepare(world, em, "partial", 17, items, items, items, false, gate, false);
            RequireSetup(!p.CanDelete && p.UncapturedCount == 1 && p.CapturedCount == 1, "partial dialog");
            gate.Arm(17, false, p.CapturedCount, p.UncapturedCount, p.Reason);
            Expect("partial-before-host-loss", !p.CanDelete && gate.Matches(17),
                $"allowed={p.CanDelete} recorded={p.CapturedCount} uncovered={p.UncapturedCount} reason={p.Reason}");
            UndoBridgePublisher.Unpublish(host);
            var after = session.Prepare(world, em, "confirmed", 17, items, items, items, false, gate, true);
            Expect("loss-of-host-before-confirm", !after.CanDelete,
                $"original=1/2 covered, hostRemoved=True allowed={after.CanDelete} captured={after.CapturedCount} uncovered={after.UncapturedCount}");
        }
        finally { client.Detach(); UndoBridgePublisher.Unpublish(host); }
    }
#if FACILITIES
    // A new branch cuts a road in two. Exercise promotion without both query tags,
    // the original surviving as a shortened segment, and a four-way junction.
    private static void JunctionTrial(string mode)
    {
        var em = new EntityManager();
        var history = new GlobalUndoManager();
        var replay = new SnapshotReplay();
        var tools = new ToolSystem { activeTool = new ToolBaseSystem { toolID = "Net Tool" } };
        CreateGlobalUndoQueries(em, out var temps, out var zones, out _, out var created);
        var prefab = em.Make(82000);
        em.Set(prefab, new Game.Prefabs.NetData { m_ConnectLayers = Game.Net.Layer.Road });
        var a = MakeNetNodeWithPrefab(em, 82001, prefab, float3.zero);
        var b = MakeNetNodeWithPrefab(em, 82002, prefab, new float3(100, 0, 0));
        var m = MakeNetNodeWithPrefab(em, 82003, prefab, new float3(50, 0, 0));
        var c = MakeNetNodeWithPrefab(em, 82004, prefab, new float3(50, 0, 60));
        var d = MakeNetNodeWithPrefab(em, 82005, prefab, new float3(50, 0, -60));
        Entity Road(int id, Entity start, Entity end) => MakeRoadEdge3D(em, id, prefab, start, end,
            em.GetComponentData<Game.Net.Node>(start).m_Position, em.GetComponentData<Game.Net.Node>(end).m_Position);
        var original = Road(82010, a, b);
        Link(em, a, original);
        Link(em, b, original);
        bool retained = mode == "retained";
        var change = em.Make(82011);
        em.Set(change, new Temp { m_Original = original, m_Flags = retained ? TempFlags.Modify : TempFlags.Delete });
        var left = retained ? original : Road(82012, a, m);
        var right = Road(82013, m, b);
        var branch = Road(82014, m, c);
        var added = new List<Entity> { right, branch, m, c };
        if (!retained) added.Add(left);
        var other = Entity.Null;
        if (mode == "cross") { other = Road(82015, d, m); added.Add(other); added.Add(d); }
        foreach (var e in added) em.Set(e, new Temp { m_Flags = TempFlags.Create });
        UnityEngine.Time.frameCount += 10;
        history.OnPreApply(em, tools, replay, temps, zones);
        em.DestroyEntity(change);
        if (retained)
        {
            em.Set(original, new Game.Net.Edge { m_Start = a, m_End = m });
            em.Set(original, new Game.Net.Curve { m_Bezier = StraightLine(float3.zero, new float3(50, 0, 0)), m_Length = 50 });
        }
        else em.Set(original, new Game.Common.Deleted());
        foreach (var e in added)
        {
            em.RemoveComponent<Temp>(e);
            em.Set(e, new Game.Common.Created());
            if (e != right || mode == "retained") em.Set(e, new Game.Common.Applied());
        }
        em.Buffer(a, new Game.Net.ConnectedEdge { m_Edge = left });
        em.Buffer(b, new Game.Net.ConnectedEdge { m_Edge = right });
        Link(em, m, left); Link(em, m, right); Link(em, m, branch); Link(em, c, branch);
        if (other != Entity.Null) { Link(em, d, other); Link(em, m, other); }
        history.OnPostApply(em, created);
        history.FlushOpenStroke();
        var tx = history.PeekTopTransaction();
        Expect("junction-record-" + mode, tx != null && tx.DeletedCount == 0 &&
            tx.CreatedEntities.Count == (other == Entity.Null ? 1 : 2) &&
            tx.CreatedEntities.All(x => x.Entity == branch || x.Entity == other) &&
            !tx.InPlaceNetPatches.ContainsKey(left) && tx.PreservedSplitRefreshTargets.Contains(right),
            $"created={tx?.CreatedEntities.Count} deleted={tx?.DeletedCount}");
        RequireSetup(history.StartOrResumeUndo(UndoAssetMask.All, replay), "undo junction");
        var creations = new List<CreationDefinition>();
        ReplayGlobalUndoToCompletion(em, history, replay, new Game.Simulation.TerrainSystem(), creations);
        Expect("junction-no-rebuild-" + mode, creations.Count == 0 &&
            history.PeekTopRedoTransaction()?.DeletedCount == (other == Entity.Null ? 1 : 2),
            $"rebuild requests={creations.Count}, redo roots={history.PeekTopRedoTransaction()?.DeletedCount}");
        Expect("junction-preserved-" + mode, !em.HasComponent<Game.Common.Deleted>(left) &&
            !em.HasComponent<Game.Common.Deleted>(right) && !em.HasComponent<Game.Common.Deleted>(m) &&
            em.GetComponentData<Game.Net.Edge>(left).m_End == m && em.HasComponent<Game.Common.Deleted>(branch) &&
            (other == Entity.Null || em.HasComponent<Game.Common.Deleted>(other)), "keep main road, remove branches");
    }

    private static UndoReplaySystem NewReplay(World w)
    {
        var tools = w.GetOrCreateSystemManaged<ToolSystem>();
        tools.activeTool = new ToolBaseSystem { toolID = "Object Tool" };
        tools.actionMode = Game.GameMode.Game;
        var r = w.GetOrCreateSystemManaged<UndoReplaySystem>();
        r.CreateForTest();
        return r;
    }
    private static void HistoryTrial(string kind)
    {
        var w = new World();
        var em = w.EntityManager;
        var sys = NewReplay(w);
        try
        {
            var tools = w.GetOrCreateSystemManaged<ToolSystem>();
            var barrier = w.GetOrCreateSystemManaged<ToolOutputBarrier>();
            CreateGlobalUndoQueries(em, out var temps, out var zones, out _, out var created);
            var prefab = MakeObjectPrefab(em, 41000);
            var ids = new List<int>();
            var props = new List<Entity>();
            int n = kind == "history" ? 20 : 5;
            for (int i = 0; i < n; i++)
            {
                var pos = new float3(i * 10f, 0, 0);
                var p = MakeStaticObject(em, 41010 + 2 * i, prefab, pos);
                var t = MakeStaticObject(em, 41011 + 2 * i, prefab, pos);
                em.AddComponentData(t, new Temp { m_Flags = TempFlags.Create });
                UnityEngine.Time.frameCount += 10;
                sys.History.OnPreApply(em, tools, sys.Snapshots, temps, zones);
                em.DestroyEntity(t);
                em.AddComponentData(p, new Game.Common.Created());
                em.AddComponentData(p, new Game.Common.Applied());
                sys.History.OnPostApply(em, created);
                em.RemoveComponent<Game.Common.Created>(p);
                sys.History.FlushOpenStroke();
                ids.Add(sys.History.PeekTopTransaction().StepId);
                props.Add(p);
            }
            RequireSetup(sys.History.HistoryDepth == n, "history setup");
            if (kind == "history")
            {
                var ui = sys.History.GetGlobalUiState(tools);
                using var doc = JsonDocument.Parse(ui.HistoryJson);
                int rows = doc.RootElement.GetArrayLength();
                Expect("visible-history", rows == n, $"depth={ui.HistoryDepth} rows={rows}");
                return;
            }
            if (kind == "stop")
            {
                RequireSetup(sys.RequestUndo(), "start before stop");
                sys.Stop();
                Expect("stop-before-first-write", sys.History.HistoryDepth == n,
                    $"depthBefore={n} depthAfter={sys.History.HistoryDepth} redo={sys.History.RedoHistoryDepth} objects={props.Count(em.Exists)}");
                return;
            }
            Mod.Settings.EnableRestoreDiagnostics = kind == "reviewGap";
            RequireSetup(sys.RequestUndoToStep(ids[2]), "start jump");
            bool injected = false, accepted = false;
            for (int frame = 0; frame < 100 && (sys.HasActiveBatchUndo || sys.History.HasActiveUndo); frame++)
            {
                UnityEngine.Time.frameCount++;
                barrier.ClearBuffer();
                if ((kind.EndsWith("Gap") || kind == "interleaved") && !injected && !sys.History.HasActiveUndo && sys.HasActiveBatchUndo)
                {
                    if (kind == "interleaved")
                    {
                        var ui = w.GetOrCreateSystemManaged<UndoUISystem>();
                        ui.CreateForTest();
                        ui.UpdateForTest();
                        Expect("queue-ui", ui.Value<bool>("undoBusy") && ui.Value<bool>("undoInProgress") &&
                            !ui.Value<bool>("canUndo") && !ui.Value<bool>("canRedo"),
                            $"busy={ui.Value<bool>("undoBusy")} progress={ui.Value<bool>("undoInProgress")}");
                        ui.DestroyForTest();
                    }
                    injected = true;
                    if (kind == "reviewGap")
                    {
                        sys.History.Remaps.OmitStop(props[4], 1, float3.zero);
                        RequireSetup(sys.History.Remaps.NeedsReview, "diagnostic between steps");
                    }
                    else if (kind == "externalGap") tools.activeTool.toolID = "Move It";
                    else if (kind == "stopGap") sys.Stop();
                    else if (kind == "redoGap") accepted = sys.RequestRedo();
                    else if (kind == "jumpGap") accepted = sys.RequestUndoToStep(ids[0]);
                    else accepted = sys.RequestUndo();
                }
                sys.UpdateForTest();
                if (barrier.CurrentBuffer != null)
                    foreach (var c in barrier.CurrentBuffer.Commands)
                        if (c.Type == typeof(Game.Common.Deleted) && em.Exists(c.Entity)) em.DestroyEntity(c.Entity);
            }
            if (kind == "pausedRedo")
            {
                RequireSetup(sys.RequestRedo(), "start redo");
                sys.Pause();
                bool advertised = sys.History.CanUndo(sys.SelectedCategories);
                bool result = sys.RequestUndo();
                Expect("paused-redo-undo-availability", advertised == result,
                    $"activeRedo={sys.History.ActiveIsRedo} paused={sys.History.IsPaused} CanUndo={advertised} RequestUndo={result}");
                sys.Stop();
                Expect("stop-paused-redo", sys.History.RedoHistoryDepth == 3, $"redo={sys.History.RedoHistoryDepth}");
                return;
            }
            int left = props.Count(em.Exists);
            Expect("jump-" + kind, !accepted && (kind == "baseline" || injected) &&
                left == (kind == "stopGap" ? 4 : 2) && sys.History.HistoryDepth == left && sys.History.RedoHistoryDepth == 5 - left,
                $"target=3/5 extraRequest={injected} accepted={accepted} remaining={left} history={sys.History.HistoryDepth} redo={sys.History.RedoHistoryDepth}");
        }
        finally { sys.DestroyForTest(); }
    }
    private static Entity MaterializePreview(EntityManager em, ToolOutputBarrier barrier)
    {
        Entity carrier = Entity.Null;
        foreach (var cmd in barrier.CurrentBuffer.Commands)
        {
            if (cmd.Kind == EntityCommandBuffer.Kind.Create)
            {
                em.RawCreate(cmd.Entity.Index);
                carrier = cmd.Entity;
            }
            else if (cmd.Kind == EntityCommandBuffer.Kind.AddComponent)
                em.Components(cmd.Entity)[cmd.Type] = cmd.Value;
            else if (cmd.Kind == EntityCommandBuffer.Kind.AddBuffer && cmd.Type == typeof(Game.Routes.WaypointDefinition))
                em.SetBuffer(cmd.Entity, (DynamicBuffer<Game.Routes.WaypointDefinition>)cmd.Value);
        }
        return carrier;
    }

    private static void RouteRetryTrial()
    {
        var w = new World();
        var em = w.EntityManager;
        var sys = NewReplay(w);
        try
        {
            var tools = w.GetOrCreateSystemManaged<ToolSystem>();
            var barrier = w.GetOrCreateSystemManaged<ToolOutputBarrier>();
            tools.activeTool.toolID = "Bulldoze Tool";
            CreateGlobalUndoQueries(em, out var temps, out var zones, out _, out var created);
            var prefab = em.Make(84000);
            em.Set(prefab, new Game.Prefabs.RouteData());
            var stopPrefab = MakeObjectPrefab(em, 84001);
            var pos = new float3(40, 0, 0);
            var a = MakeStaticObject(em, 84002, stopPrefab, float3.zero);
            var b = MakeStaticObject(em, 84003, stopPrefab, pos);
            var omitted = MakeStaticObject(em, 84020, stopPrefab, pos * 0.5f);
            var original = MakeRouteEntity(em, 84004, prefab, default, (84005, float3.zero, a),
                (84021, pos * 0.5f, omitted), (84006, pos, b));
            var deletion = em.Make(84007);
            em.Set(deletion, new Temp { m_Original = original, m_Flags = TempFlags.Delete });
            UnityEngine.Time.frameCount += 10;
            sys.History.OnPreApply(em, tools, sys.Snapshots, temps, zones);
            em.DestroyEntity(deletion);
            em.DestroyEntity(original);
            sys.History.OnPostApply(em, created);
            sys.History.FlushOpenStroke();
            em.DestroyEntity(omitted);
            Mod.Settings.EnableRestoreDiagnostics = true;
            RequireSetup(sys.RequestUndo(), "route undo");
            var foreign = em.Make(84008);
            em.Set(foreign, new Temp { m_Cost = 233, m_Flags = TempFlags.Modify });
            void Tick()
            {
                barrier.ClearBuffer();
                UnityEngine.Time.frameCount++;
                sys.UpdateForTest();
            }
            Tick();
            Expect("route-wait", sys.WaitingForRoutePreview && sys.History.HasActiveUndo &&
                barrier.CurrentBuffer == null && tools.applyMode != ApplyMode.Apply, "no writes during hover");
            em.RemoveComponent<Temp>(foreign);
            Tick();
            var carrier = MaterializePreview(em, barrier);
            em.Set(foreign, new Temp { m_Cost = 233, m_Flags = TempFlags.Modify });
            Tick();
            Expect("route-late", sys.History.HasActiveUndo && !sys.History.Remaps.HasPending &&
                em.GetComponentData<Temp>(foreign).m_Cost == 233 &&
                sys.History.GetSelectiveUiSnapshot(sys.SelectedCategories, sys.Snapshots).RestoredCount == 0,
                "rejected preview is not counted");
            em.DestroyEntity(carrier);
            em.RemoveComponent<Temp>(foreign);
            for (int i = 0; i < 10; i++)
            {
                Tick();
                if (sys.IsTempGuardActiveForFrame(UnityEngine.Time.frameCount)) break;
            }
            RequireSetup(barrier.CurrentBuffer != null, "automatic route retry");
            MaterializePreview(em, barrier);
            var restored = MakeRouteEntity(em, 84010, prefab, default, (84011, float3.zero, a), (84012, pos, b));
            em.Set(restored, new Temp { m_Flags = TempFlags.Create });
            Tick();
            Expect("route-closed-loop", tools.applyMode == ApplyMode.Apply, "game consumed the closing copy");
            typeof(ToolBaseSystem).GetProperty("applyMode").SetValue(tools.activeTool, ApplyMode.None);
            em.RemoveComponent<Temp>(restored);
            for (int i = 0; i < 5 && sys.History.HasActiveUndo; i++) Tick();
            Expect("route-missing-once", sys.History.Remaps.Verification.Split('|')[3] == "1",
                sys.History.Remaps.Verification);
            Expect("route-one-inverse", sys.History.PeekTopRedoTransaction()?.RouteChanges.Count == 1,
                "one successful route, one inverse");
        }
        finally { Mod.Settings.EnableRestoreDiagnostics = false; sys.DestroyForTest(); }
    }

    private static void BuildingWaveTrial(bool spatial)
    {
        var w = new World();
        var em = w.EntityManager;
        var sys = NewReplay(w);
        bool previous = Mod.Settings.EnableSpatialBuildingBatching;
        try
        {
            Mod.Settings.EnableSpatialBuildingBatching = spatial;
            var tools = w.GetOrCreateSystemManaged<ToolSystem>();
            var barrier = w.GetOrCreateSystemManaged<ToolOutputBarrier>();
            var prefab = MakeObjectPrefab(em, 83000);
            var roots = new List<Entity>();
            int count = spatial ? 6 : 3;
            for (int i = 0; i < count; i++)
                roots.Add(MakeStaticObject(em, 83001 + i, prefab, new float3(100 * i, 0, 0), true));
            sys.History.PushBulkDelete(sys.Snapshots.CaptureDetachedSnapshot(em, Cascade.Plan(em, roots)));
            foreach (var root in roots) em.DestroyEntity(root);
            RequireSetup(sys.RequestUndo(), "start building wave");
            var emitted = new List<float>();
            int waves = 0;
            for (int i = 0; i < 60 && sys.History.HasActiveUndo; i++)
            {
                UnityEngine.Time.frameCount++;
                barrier.ClearBuffer();
                sys.UpdateForTest();
                if (barrier.CurrentBuffer == null) continue;
                var defs = ReadEmittedComponents<ObjectDefinition>(barrier.CurrentBuffer);
                if (defs.Count == 0) continue;
                if (!sys.IsTempGuardActiveForFrame(UnityEngine.Time.frameCount))
                {
                    foreach (var def in defs) emitted.Add(def.m_Position.x);
                    continue;
                }
                var carrier = MaterializePreview(em, barrier);
                bool accept = !spatial && waves == 0;
                waves++;
                var own = MakeStaticObject(em, 83010, prefab, defs[0].m_Position, true);
                em.Set(own, new Temp { m_Flags = TempFlags.Create });
                if (!accept && defs.Count == 1) tools.activeTool = new ToolBaseSystem { toolID = "Net Tool" };
                UnityEngine.Time.frameCount++;
                barrier.ClearBuffer();
                sys.UpdateForTest();
                Expect("wave-apply-" + spatial + "-" + waves, (tools.applyMode == ApplyMode.Apply) == accept,
                    $"preview roots={defs.Count}");
                if (accept) emitted.Add(defs[0].m_Position.x);
                typeof(ToolBaseSystem).GetProperty("applyMode").SetValue(tools.activeTool, ApplyMode.None);
                em.DestroyEntity(own);
                em.DestroyEntity(carrier);
            }
            var result = sys.History.GetSelectiveUiSnapshot(sys.SelectedCategories, sys.Snapshots);
            Expect("wave-once-" + spatial, !sys.History.HasActiveUndo && emitted.Count == count &&
                emitted.Distinct().Count() == count && result.FinishedRestoredCount == count &&
                sys.History.PeekTopRedoTransaction()?.CreatedEntities.Count == count,
                $"waves={waves} emitted={emitted.Count} total={result.FinishedRestoredCount}");
        }
        finally { Mod.Settings.EnableSpatialBuildingBatching = previous; sys.DestroyForTest(); }
    }

    private static void TempScope(string mode)
    {
        var w = new World();
        var em = w.EntityManager;
        var sys = NewReplay(w);
        try
        {
            var guard = w.GetOrCreateSystemManaged<UndoTempGuardSystem>();
            guard.CreateForTest();
            var prefab = MakeObjectPrefab(em, 52000);
            var b = MakeStaticObject(em, 52001, prefab, new float3(10, 0, 5), true);
            em.Buffer(b, new Game.Net.SubNet());
            var tools = w.GetOrCreateSystemManaged<ToolSystem>();
            bool single = mode == "isolated" || mode == "diagnostic" || mode == "lateRoot";
            if (single)
            {
                tools.activeTool.toolID = "Bulldoze Tool";
                em.Set(b, new Game.Common.PseudoRandomSeed { m_Seed = 888 });
                CreateGlobalUndoQueries(em, out var tempQ, out var zoneQ, out _, out var createdQ);
                var deletion = em.Make(52020);
                em.Set(deletion, new Temp { m_Original = b, m_Flags = TempFlags.Delete });
                sys.History.OnPreApply(em, tools, sys.Snapshots, tempQ, zoneQ);
                em.DestroyEntity(deletion);
                em.DestroyEntity(b);
                sys.History.OnPostApply(em, createdQ);
                sys.History.FlushOpenStroke();
            }
            else
            {
                sys.History.PushBulkDelete(sys.Snapshots.CaptureDetachedSnapshot(em, Cascade.Plan(em, new[] { b })));
                em.DestroyEntity(b);
            }
            var foreignDef = em.Make(52002);
            if (mode == "hover") em.Set(foreignDef, new Temp { m_Flags = TempFlags.Modify, m_Cost = 142 });
            if (mode == "definition") em.AddComponentData(foreignDef, new CreationDefinition { m_Flags = CreationFlags.Delete });
            UnityEngine.Time.frameCount += 10;
            Mod.Settings.EnableRestoreDiagnostics = mode == "diagnostic" || mode == "switch";
            RequireSetup(sys.RequestUndo(), "start building");
            sys.UpdateForTest();
            var barrier = w.GetOrCreateSystemManaged<ToolOutputBarrier>();
            int PermanentRoots() => barrier.CurrentBuffer == null ? 0 :
                ReadEmittedComponents<CreationDefinition>(barrier.CurrentBuffer)
                    .Count(def => def.m_Prefab == prefab && (def.m_Flags & CreationFlags.Permanent) != 0);
            if (mode == "definition" || mode == "hover")
            {
                Expect("direct-" + mode, !sys.IsTempGuardActiveForFrame(UnityEngine.Time.frameCount) &&
                    PermanentRoots() == 1 && tools.applyMode == ApplyMode.None &&
                    (mode == "definition" ? em.HasComponent<CreationDefinition>(foreignDef) :
                        em.GetComponentData<Temp>(foreignDef).m_Cost == 142), "bypass global previews");
                return;
            }
            RequireSetup(sys.IsTempGuardActiveForFrame(UnityEngine.Time.frameCount), "temp frame");
            Entity carrier = MaterializePreview(em, barrier);
            RequireSetup(carrier != Entity.Null && em.HasComponent<UndoRestoreCarrier>(carrier), "undo carrier");
            guard.UpdateForTest();
            if (mode == "late") em.AddComponentData(foreignDef, new CreationDefinition { m_Flags = CreationFlags.Delete });
            var own = MakeStaticObject(em, 52004, prefab, new float3(10, 0, 5), true);
            em.AddComponentData(own, new Temp { m_Cost = 4520, m_Flags = TempFlags.Create });
            if (mode == "route" || mode == "wrongRoute")
            {
                // Exercise the route branch of the same global preview guard.
                em.RemoveComponent<ObjectDefinition>(carrier);
                em.RemoveComponent<Game.Buildings.Building>(own);
                em.AddComponentData(own, new Game.Routes.Route());
                var first = em.Make(52005);
                em.Buffer(carrier, new Game.Routes.WaypointDefinition { m_Position = new float3(4, 0, 5) });
                em.Buffer(own, new Game.Routes.RouteWaypoint { m_Waypoint = first });
                em.AddComponentData(first, new Game.Routes.Position { m_Position = new float3(mode == "route" ? 4 : 44, 0, 5) });
            }
            if (mode == "driveway" || mode == "foreignEdge" || mode == "wrongCurve")
            {
                var edge = em.Make(52006);
                var roadPrefab = em.Make(52007);
                var path = new Colossal.Mathematics.Bezier4x3(float3.zero, new float3(1), new float3(2), new float3(3));
                em.Set(edge, new Temp { m_Cost = 20, m_Flags = TempFlags.Create });
                em.Set(edge, new Game.Net.Edge());
                em.Set(edge, new Game.Net.Curve { m_Bezier = path });
                em.Set(edge, new Game.Prefabs.PrefabRef { m_Prefab = roadPrefab });
                if (mode != "foreignEdge") em.Buffer(own, new Game.Net.SubNet { m_SubNet = edge });
                var c = em.Make(52008);
                em.Set(c, new UndoRestoreCarrier { Frame = UnityEngine.Time.frameCount });
                em.Set(c, new CreationDefinition { m_Prefab = roadPrefab });
                em.Set(c, new OwnerDefinition { m_Prefab = prefab, m_Position = new float3(10, 0, 5), m_Rotation = quaternion.identity });
                if (mode == "wrongCurve") path.d.x++;
                em.Set(c, new NetCourse { m_Curve = path });
            }
            var unrelated = em.Make(52003);
            if (mode == "unrelated") em.AddComponentData(unrelated, new Temp { m_Cost = 987, m_Value = 654, m_Flags = TempFlags.Modify });
            em.AddComponentData(unrelated, new Warning());
            em.AddComponentData(unrelated, new Error());
            if (mode == "stopPending") sys.Stop();
            if (mode == "occupied") em.Set(foreignDef, new CreationDefinition { m_Flags = CreationFlags.Delete });
            if (mode == "switch") tools.activeTool = new ToolBaseSystem { toolID = "Net Tool" };
            UnityEngine.Time.frameCount++;
            sys.UpdateForTest();
            bool ok = single || mode == "route" || mode == "driveway";
            bool untouched = mode != "unrelated" || (em.GetComponentData<Temp>(unrelated).m_Cost == 987 &&
                em.GetComponentData<Temp>(unrelated).m_Value == 654);
            bool warning = em.HasComponent<Warning>(unrelated), error = em.HasComponent<Error>(unrelated);
            var state = sys.History.GetSelectiveUiSnapshot(sys.SelectedCategories, sys.Snapshots);
            Expect("temp-" + mode, em.Exists(foreignDef) && untouched && warning && error &&
                (tools.applyMode == ApplyMode.Apply) == ok && em.GetComponentData<Temp>(own).m_Cost == (ok ? 0 : 4520) &&
                (ok || (mode == "stopPending" ? !sys.History.HasActiveUndo && state.FinishedNotice == "UndoStopped" :
                    sys.History.HasActiveUndo && sys.History.RedoHistoryDepth == 0 && state.RestoredCount == 0 &&
                    string.IsNullOrEmpty(state.FinishedNotice))),
                $"definition={em.Exists(foreignDef)} untouched={untouched} warning={warning} error={error} mode={tools.applyMode} history={sys.History.HistoryDepth} notice={state.FinishedNotice}");
            if (single)
            {
                // Exercise both a missing Created event and a late permanent building.
                Entity rebuilt = Entity.Null;
                var query = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Common.Created>());
                em.DestroyEntity(own);
                // Simulate the game consuming the one-frame Apply pulse.
                typeof(ToolBaseSystem).GetProperty("applyMode").SetValue(tools.activeTool, ApplyMode.None);
                var camera = new Game.CameraController { controllerEnabled = true };
                w.GetOrCreateSystemManaged<Game.Rendering.CameraUpdateSystem>().activeCameraController = camera;
                var ui = w.GetOrCreateSystemManaged<UndoUISystem>();
                ui.CreateForTest();
                for (int i = 0; i < 15; i++)
                {
                    UnityEngine.Time.frameCount++;
                    barrier.ClearBuffer();
                    sys.UpdateForTest();
                    if (mode == "lateRoot" && i == 4) // frame six after submission
                    {
                        rebuilt = MakeStaticObject(em, 52021, prefab, new float3(10, 0, 5), true);
                        em.Set(rebuilt, new Game.Common.PseudoRandomSeed { m_Seed = 888 });
                        em.Set(rebuilt, new Game.Common.Created());
                    }
                    sys.History.Remaps.Observe(em, query, UnityEngine.Time.frameCount);
                    if (rebuilt != Entity.Null && i == 4) em.RemoveComponent<Game.Common.Created>(rebuilt);
                }
                ui.UpdateForTest();
                bool enabled = mode == "diagnostic";
                var notice = ui.Value<string>("undoFinishedNotice");
                Expect("single-" + mode, notice == (enabled ? "RestoreReview" : "UndoSubmitted") &&
                    !sys.History.HasActiveUndo && !sys.History.Remaps.HasPending &&
                    ui.Value<bool>("canFocusIssue") == enabled &&
                    (ui.Value<string>("restoreVerification").Length > 0) == enabled &&
                    sys.FocusRestoreIssue() == enabled && camera.pivot.x == (enabled ? 10 : 0), $"notice={notice}");
                if (mode == "lateRoot")
                {
                    RequireSetup(sys.RequestRedo(), "redo restored building");
                    ReplayGlobalUndoToCompletion(em, sys.History, sys.Snapshots, new Game.Simulation.TerrainSystem());
                    Expect("late-root-redo", em.HasComponent<Game.Common.Deleted>(rebuilt) && sys.History.HistoryDepth == 1,
                        "redo targets the late building and retains its undo snapshot");
                }
                if (enabled)
                {
                    camera.controllerEnabled = false;
                    Expect("camera-disabled", !sys.FocusRestoreIssue(), "disabled camera is left alone");
                    camera.controllerEnabled = true;
                    Mod.Settings.EnableRestoreDiagnostics = false;
                    ui.UpdateForTest();
                    Expect("hide-existing-review", !ui.Value<bool>("canFocusIssue") &&
                        ui.Value<string>("undoFinishedNotice") == "UndoSubmitted" &&
                        ui.Value<string>("restoreVerification") == "" && !sys.FocusRestoreIssue(), "live toggle");
                }
                ui.DestroyForTest();
            }
            if (!ok)
            {
                Expect("no-stale-" + mode, !sys.History.Remaps.HasPending && !sys.FocusRestoreIssue(), "preview rejected");
                em.DestroyEntity(own);
                if (mode == "occupied") MakeStaticObject(em, 52030, prefab, new float3(10, 0, 5), true);
                int submitted = 0;
                for (int i = 0; i < 12; i++)
                {
                    barrier.ClearBuffer();
                    UnityEngine.Time.frameCount++;
                    sys.UpdateForTest();
                    submitted += PermanentRoots();
                }
                var result = sys.History.GetSelectiveUiSnapshot(sys.SelectedCategories, sys.Snapshots);
                bool shouldRestore = mode != "stopPending" && mode != "occupied";
                Expect("continue-" + mode, !sys.History.HasActiveUndo && submitted == (shouldRestore ? 1 : 0) &&
                    result.FinishedRestoredCount == submitted && sys.History.RedoHistoryDepth == submitted &&
                    (mode != "stopPending" || sys.History.HistoryDepth == 1) &&
                    (mode != "occupied" || result.FinishedSkippedCount == 1),
                    $"direct={submitted} restored={result.FinishedRestoredCount} redo={sys.History.RedoHistoryDepth}");
            }
        }
        finally { sys.DestroyForTest(); }
    }
#endif
}
