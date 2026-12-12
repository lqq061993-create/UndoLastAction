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
        BridgeTrial("seventeen");
        foreach (string kind in new[] { "baseline", "interleaved", "redoGap", "jumpGap", "stopGap", "history", "stop", "pausedRedo" })
            HistoryTrial(kind);
        foreach (string mode in new[] { "switch", "definition", "unrelated", "late", "isolated", "route", "wrongRoute", "driveway", "foreignEdge", "wrongCurve" }) TempScope(mode);
        return Summary();
    }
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
                    if (kind == "stopGap") sys.Stop();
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
            sys.History.PushBulkDelete(sys.Snapshots.CaptureDetachedSnapshot(em, Cascade.Plan(em, new[] { b })));
            em.DestroyEntity(b);
            var foreignDef = em.Make(52002);
            if (mode == "definition") em.AddComponentData(foreignDef, new CreationDefinition { m_Flags = CreationFlags.Delete });
            UnityEngine.Time.frameCount += 10;
            RequireSetup(sys.RequestUndo(), "start building");
            sys.UpdateForTest();
            RequireSetup(sys.IsTempGuardActiveForFrame(UnityEngine.Time.frameCount), "temp frame");
            var barrier = w.GetOrCreateSystemManaged<ToolOutputBarrier>();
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
            }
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
            var tools = w.GetOrCreateSystemManaged<ToolSystem>();
            if (mode == "switch") tools.activeTool = new ToolBaseSystem { toolID = "Net Tool" };
            UnityEngine.Time.frameCount++;
            sys.UpdateForTest();
            bool ok = mode == "isolated" || mode == "route" || mode == "driveway";
            bool untouched = mode != "unrelated" || (em.GetComponentData<Temp>(unrelated).m_Cost == 987 &&
                em.GetComponentData<Temp>(unrelated).m_Value == 654);
            bool warning = em.HasComponent<Warning>(unrelated), error = em.HasComponent<Error>(unrelated);
            var state = sys.History.GetSelectiveUiSnapshot(sys.SelectedCategories, sys.Snapshots);
            Expect("temp-" + mode, em.Exists(foreignDef) && untouched && warning && error &&
                (tools.applyMode == ApplyMode.Apply) == ok && em.GetComponentData<Temp>(own).m_Cost == (ok ? 0 : 4520) &&
                (ok || (!sys.History.HasActiveUndo && sys.History.RedoHistoryDepth == 0 &&
                    sys.History.HistoryDepth == 1 && state.FinishedNotice == "UndoTempConflict")),
                $"definition={em.Exists(foreignDef)} untouched={untouched} warning={warning} error={error} mode={tools.applyMode} history={sys.History.HistoryDepth} notice={state.FinishedNotice}");
            if (mode == "switch")
            {
                em.DestroyEntity(own);
                barrier.ClearBuffer();
                UnityEngine.Time.frameCount += 2;
                RequireSetup(sys.RequestUndo(), "conflicted building can be retried");
                sys.UpdateForTest();
                var retry = sys.History.GetSelectiveUiSnapshot(sys.SelectedCategories, sys.Snapshots);
                Expect("temp-retry-progress", retry.RestoredCount == 1 && retry.ActiveTotalCount == 1,
                    $"submitted={retry.RestoredCount} total={retry.ActiveTotalCount}");
            }
        }
        finally { sys.DestroyForTest(); }
    }
}
