using System;
using System.Collections.Generic;
using System.Reflection;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Input;
using Game.Rendering;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace UndoLastAction
{
    public sealed class UndoReplaySystem : GameSystemBase
    {
        private static readonly MethodInfo s_ApplyModeSetter =
            typeof(ToolBaseSystem).GetProperty("applyMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);

        internal readonly GlobalUndoManager History = new GlobalUndoManager();
        internal readonly SnapshotReplay Snapshots = new SnapshotReplay();
        internal ToolSystem Tools { get; private set; }
        internal Game.Prefabs.PrefabSystem Prefabs { get; private set; }
        private ToolOutputBarrier m_Barrier;
        private EntityQuery m_Carriers;
        private EntityQuery m_TempCarriers;
        private EntityQuery m_TempEntities;
        private EntityQuery m_ForeignDefinitions;
        private ToolBaseSystem m_EmitTool;
        private bool m_TempConflict;
        private bool m_BuildingPreview;
        private int m_RouteRetryDelay;
        internal bool WaitingForRoutePreview { get; private set; }
        private ConnectionRefreshCoordinator m_Refresh;
        private OrphanCarrierCleanup m_Cleanup;
        private BulkDeleteCaptureHost m_BulkCapture;
        private ProxyAction m_Undo;
        private ProxyAction m_Redo;
        private ProxyAction m_Pause;
        private ProxyAction m_Stop;
        private int m_LastWriteFrame = -1;
        private bool m_TempCyclePendingApply;
        private int m_TempEmitFrame = -1;
        private int m_TempApplyFrame = -1;
        private bool m_TempRequireToolRefresh;
        private int m_HoveredStepId = -1;
        private int m_BatchUndoTotal;
        private int m_BatchUndoCompleted;
        private readonly Queue<int> m_BatchSteps = new Queue<int>();
        private int m_BatchUndoRemaining => m_BatchSteps.Count;

        internal int HoveredStepId => m_HoveredStepId;
        internal int BatchUndoTotal => m_BatchUndoTotal;
        internal int BatchUndoCurrent => m_BatchUndoTotal > 1 ? Math.Min(m_BatchUndoTotal, m_BatchUndoCompleted + 1) : 0;
        internal bool HasActiveBatchUndo => m_BatchUndoTotal > 1 && (m_BatchUndoRemaining > 0 || History.HasActiveUndo);
        internal bool InputBlocked { get; set; }
        internal bool CanUse => Mod.RuntimeActive && Tools != null && (Tools.actionMode & GameMode.GameOrEditor) != 0;
        internal bool IsTempGuardActiveForFrame(int frame) => m_TempEmitFrame == frame || m_TempApplyFrame == frame;
        internal bool SuppressCapture => History.HasActiveUndo || History.Remaps.HasPending ||
            m_BatchUndoRemaining > 0 ||
            m_TempCyclePendingApply || m_TempEmitFrame == UnityEngine.Time.frameCount ||
            m_TempApplyFrame == UnityEngine.Time.frameCount ||
            m_LastWriteFrame == UnityEngine.Time.frameCount || (m_BulkCapture?.IsSubmitting ?? false);
        internal bool YieldsToTool
        {
            get
            {
                ToolBaseSystem active = Tools?.activeTool;
                return active != null && GlobalUndoPolicy.ShouldYieldCtrlZ(active.toolID, active.GetType().FullName);
            }
        }

        internal bool HasPendingWrites => History.HasActiveUndo || History.Remaps.HasPending ||
            m_BatchUndoRemaining > 0 ||
            m_TempCyclePendingApply || m_TempEmitFrame == UnityEngine.Time.frameCount ||
            m_TempApplyFrame == UnityEngine.Time.frameCount ||
            (m_Refresh?.HasPending ?? false) || (m_Cleanup?.HasPending ?? false) || m_LastWriteFrame == UnityEngine.Time.frameCount;
        // Yield new shortcuts to external tools, without discarding a previously confirmed jump.
        internal bool CanStart => !HasActiveBatchUndo && !YieldsToTool && CanStartStep;
        private bool CanStartStep => CanUse && Compatibility.CanReplay &&
            !(m_BulkCapture?.IsSubmitting ?? false) && !History.Remaps.HasPending && !History.IsReplaying &&
            !m_TempCyclePendingApply;
        internal UndoAssetMask SelectedCategories => Mod.Settings?.BuildUndoMask() ?? UndoAssetMask.All;

        protected override void OnCreate()
        {
            base.OnCreate();
            Tools = World.GetOrCreateSystemManaged<ToolSystem>();
            Prefabs = World.GetExistingSystemManaged<Game.Prefabs.PrefabSystem>();
            m_Refresh = new ConnectionRefreshCoordinator(World);
            m_Cleanup = new OrphanCarrierCleanup();
            if (Compatibility.CanReplay)
            {
                m_Barrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
                m_Carriers = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<UndoRestoreCarrier>(), ComponentType.ReadOnly<CreationDefinition>() },
                    None = new[] { ComponentType.ReadOnly<Updated>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
                });
                m_TempCarriers = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<UndoRestoreCarrier>(), ComponentType.ReadOnly<CreationDefinition>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>() },
                });
                m_TempEntities = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadWrite<Temp>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>() },
                });
                m_ForeignDefinitions = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<CreationDefinition>() },
                    None = new[] { ComponentType.ReadOnly<UndoRestoreCarrier>(), ComponentType.ReadOnly<Deleted>() },
                });
            }
            Snapshots.Remaps = History.Remaps;
            m_BulkCapture = new BulkDeleteCaptureHost(World, History, () => CanUse && Compatibility.CanReplay,
                () => HasPendingWrites, () => History.IsPaused);
            Mod.Replay = this;
            UndoBridgePublisher.Publish(m_BulkCapture);
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            Reset();
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnDestroy()
        {
            UndoBridgePublisher.Unpublish(m_BulkCapture);
            Reset();
            if (ReferenceEquals(Mod.Replay, this)) Mod.Replay = null;
            base.OnDestroy();
        }

        internal void Reset()
        {
            History.ClearHistory(Snapshots);
            m_BulkCapture?.Reset();
            m_Refresh = new ConnectionRefreshCoordinator(World);
            m_Cleanup = new OrphanCarrierCleanup();
            m_LastWriteFrame = -1;
            m_TempCyclePendingApply = false;
            m_EmitTool = null;
            m_TempConflict = false;
            WaitingForRoutePreview = false;
            m_RouteRetryDelay = 0;
            m_TempEmitFrame = -1;
            m_TempApplyFrame = -1;
            m_TempRequireToolRefresh = false;
            m_HoveredStepId = -1;
            ClearBatchUndoQueue();
            InputBlocked = false;
            SetEnabled(m_Undo, false);
            SetEnabled(m_Redo, false);
            SetEnabled(m_Pause, false);
            SetEnabled(m_Stop, false);
        }

        internal void ClearBatchUndoQueue()
        {
            m_BatchUndoTotal = 0;
            m_BatchUndoCompleted = 0;
            m_BatchSteps.Clear();
        }

        internal bool RequestUndo()
        {
            if (!CanStart) return false;
            return History.StartOrResumeUndo(SelectedCategories, Snapshots);
        }

        internal bool RequestUndoToStep(int targetStepId)
        {
            if (!CanStart || History.HasActiveUndo || targetStepId <= 0)
            {
                return false;
            }

            History.FlushOpenStroke();
            int steps = History.CountStepsToUndoThrough(targetStepId);
            if (steps <= 0)
            {
                return false;
            }
            if (steps == 1)
            {
                ClearBatchUndoQueue();
                return RequestUndo();
            }

            m_BatchUndoTotal = steps;
            m_BatchUndoCompleted = 0;
            // Pin the exact history entries. A partial restore may leave the same step on top.
            for (int i = 1; i < steps; i++) m_BatchSteps.Enqueue(History.StepIdAtDepth(i));
            if (!History.StartOrResumeUndo(SelectedCategories, Snapshots))
            {
                ClearBatchUndoQueue();
                return false;
            }
            return true;
        }

        internal bool RequestRedo()
        {
            if (!CanStart) return false;
            return History.StartOrResumeRedo(SelectedCategories, Snapshots);
        }

        internal void Pause()
        {
            ClearBatchUndoQueue();
            History.PauseActiveUndo(Snapshots);
        }

        internal void Stop()
        {
            ClearBatchUndoQueue();
            if (m_TempCyclePendingApply && History.HasActiveUndo)
            {
                m_TempConflict = true;
                RejectPreview();
            }
            WaitingForRoutePreview = false;
            m_RouteRetryDelay = 0;
            if (History.StopActiveUndo(Snapshots))
                m_Refresh.Schedule(Snapshots, History);
        }

        internal void SetHoveredHistoryStep(int stepId)
        {
            m_HoveredStepId = stepId > 0 ? stepId : -1;
        }

        internal bool FocusHistoryStep(int stepId)
        {
            if (!CanUse || stepId <= 0) return false;
            if (!History.TryGetStepBounds(stepId, out _, out ActionBounds bounds) || !bounds.HasBounds)
            {
                return false;
            }

            return FocusPosition(bounds.FocusPoint);
        }

        internal bool FocusRestoreIssue()
        {
            var at = History.Remaps.IssuePosition;
            return CanUse && History.HasSubmissionNotice && !HasActiveBatchUndo &&
                !History.HasActiveUndo && !History.Remaps.HasPending && at.HasValue && FocusPosition(at.Value);
        }

        private bool FocusPosition(Unity.Mathematics.float3 point)
        {
            CameraUpdateSystem cameraSystem = World.GetExistingSystemManaged<CameraUpdateSystem>();
            if (cameraSystem == null) return false;
            if (cameraSystem.activeCameraController is CameraController gameplay && gameplay.controllerEnabled)
            {
                gameplay.pivot = new Vector3(point.x, point.y, point.z);
                return true;
            }
            return false;
        }

        protected override void OnUpdate()
        {
            if (!CanUse)
            {
                SetEnabled(m_Undo, false);
                SetEnabled(m_Redo, false);
                SetEnabled(m_Pause, false);
                SetEnabled(m_Stop, false);
                return;
            }

            History.TickCoalescer(Tools, UnityEngine.Time.frameCount);
            ProcessHotkeys();
            if (m_Barrier == null) return;

            int frame = UnityEngine.Time.frameCount;
            if (m_TempCyclePendingApply)
            {
                CompletePendingPreview(frame);
                return;
            }

            // Jump-to-Step batch queue: wait until prior step's Temp apply, EntityRemapTable,
            // ConnectionRefresh, and OrphanCarrierCleanup have all settled before launching next step.
            if (m_BatchUndoRemaining > 0 && !History.HasActiveUndo && !History.IsPaused &&
                !History.Remaps.HasPending && !m_Refresh.HasPending && !m_Cleanup.HasPending &&
                m_LastWriteFrame != frame)
            {
                // Verification is advisory. The pinned step and replay safety gates still apply.
                if (CanStartStep && History.PeekTopTransaction()?.StepId == m_BatchSteps.Peek() &&
                    History.StartOrResumeUndo(SelectedCategories, Snapshots))
                {
                    m_BatchSteps.Dequeue();
                }
                else
                {
                    ClearBatchUndoQueue();
                }
            }

            bool hadReplay = History.IsReplaying;
            bool hasRefresh = Compatibility.CanReplay && m_Refresh.HasPending;
            bool hasCleanup = Compatibility.CanReplay && m_Cleanup.HasPending;
            if (!hadReplay && !hasRefresh && !hasCleanup)
            {
                if (m_TempRequireToolRefresh)
                {
                    m_TempRequireToolRefresh = false;
                    Tools?.RequireFullUpdate();
                }
                return;
            }

            Dependency.Complete();
            if (hasRefresh || hasCleanup)
            {
                m_LastWriteFrame = frame;
                m_Refresh.Advance(m_Barrier);
            }

            if (hadReplay)
            {
                m_LastWriteFrame = frame;
                ToolBaseSystem activeTool = Tools?.activeTool;
                bool applying = activeTool?.applyMode == ApplyMode.Apply || Tools.applyMode == ApplyMode.Apply;
                bool clearPreview = !applying && !YieldsToTool && s_ApplyModeSetter != null && activeTool != null &&
                    m_TempEntities.IsEmptyIgnoreFilter && m_ForeignDefinitions.IsEmptyIgnoreFilter;
                // Routes require native Apply. Buildings can use the existing permanent
                // emitter and connection repair without taking over the current tool.
                WaitingForRoutePreview = History.NeedsRoutePreview && (!clearPreview ||
                    (m_RouteRetryDelay > 0 && History.RouteRetryPending));
                if (applying || WaitingForRoutePreview) return;
                Snapshots.UseTempModeForBuildingUnits = clearPreview;
                Snapshots.EnableSpatialBuildingBatching = Mod.Settings != null && Mod.Settings.EnableSpatialBuildingBatching;
                var cityConfig = World.GetExistingSystemManaged<Game.City.CityConfigurationSystem>();
                History.TickReplay(EntityManager, m_Barrier, World.GetExistingSystemManaged<TerrainSystem>(),
                    World.GetExistingSystemManaged<WaterSystem>(),
                    World.GetExistingSystemManaged<Game.Objects.SearchSystem>(),
                    World.GetExistingSystemManaged<Game.Net.SearchSystem>(),
                    Snapshots, out bool completed,
                    cityConfig != null && cityConfig.leftHandTraffic,
                    World.GetExistingSystemManaged<Game.UI.NameSystem>());
                m_BuildingPreview = Snapshots.ConsumeTempBuildingEmitted();
                if (m_BuildingPreview || History.ConsumeTempApplyRequested())
                {
                    m_TempCyclePendingApply = true;
                    m_TempEmitFrame = frame;
                    m_EmitTool = activeTool;
                    m_TempConflict = !m_TempEntities.IsEmptyIgnoreFilter || !m_ForeignDefinitions.IsEmptyIgnoreFilter;
                    if (!m_TempConflict && !TrySetToolApplyMode(activeTool, ApplyMode.Clear)) m_TempConflict = true;
                }
                if (completed)
                {
                    m_RouteRetryDelay = 0;
                    m_Refresh.Schedule(Snapshots, History);
                    if (m_BatchUndoTotal > 0)
                    {
                        SelectiveUndoUiSnapshot doneUi = History.GetSelectiveUiSnapshot(SelectedCategories, Snapshots);
                        bool hardAbort =
                            History.IsPaused ||
                            doneUi.FinishedNotice == "UndoRoadConflict" ||
                            doneUi.FinishedNotice == "UndoError" ||
                            doneUi.FinishedNotice == "UndoUnavailable" ||
                            doneUi.FinishedNotice == "UndoStalled" ||
                            doneUi.FinishedNotice == "UndoStopped" ||
                            doneUi.FinishedNotice == "UndoBarrierTimeout";
                        if (hardAbort)
                        {
                            ClearBatchUndoQueue();
                        }
                        else
                        {
                            m_BatchUndoCompleted++;
                            if (m_BatchUndoRemaining <= 0)
                            {
                                ClearBatchUndoQueue();
                            }
                        }
                    }
                    if (m_TempRequireToolRefresh && !m_TempCyclePendingApply)
                    {
                        m_TempRequireToolRefresh = false;
                        Tools?.RequireFullUpdate();
                    }
                }
                else if (History.IsPaused && m_BatchUndoTotal > 0)
                {
                    ClearBatchUndoQueue();
                }
            }

            if (Compatibility.CanReplay && (hadReplay || hasCleanup) && !m_TempCyclePendingApply)
                m_Cleanup.Advance(EntityManager, m_Carriers, m_Barrier, hadReplay);
        }

        internal void CheckTempDefinitions()
        {
            if (m_TempCyclePendingApply && !m_ForeignDefinitions.IsEmptyIgnoreFilter) m_TempConflict = true;
        }

        private void CompletePendingPreview(int frame)
        {
            Dependency.Complete();
            m_LastWriteFrame = frame;
            m_TempCyclePendingApply = false;
            m_TempApplyFrame = frame;
            ToolBaseSystem tool = Tools?.activeTool;
            bool isolated = History.IsReplaying && !m_TempConflict && frame == m_TempEmitFrame + 1 && tool != null &&
                ReferenceEquals(tool, m_EmitTool) && tool.applyMode != ApplyMode.Apply &&
                m_ForeignDefinitions.IsEmptyIgnoreFilter && Compatibility.CanReplay;
            m_EmitTool = null;

            using (var carriers = m_TempCarriers.ToEntityArray(Allocator.Temp))
            using (var temps = m_TempEntities.ToEntityArray(Allocator.Temp))
            {
                // ApplyMode is global. Validate the complete preview BEFORE editing even one entity.
                isolated = isolated && OwnsEntirePreview(carriers, temps);
                for (int i = 0; i < carriers.Length; i++)
                {
                    Entity carrier = carriers[i];
                    if (EntityManager.GetComponentData<UndoRestoreCarrier>(carrier).Frame != m_TempEmitFrame) continue;
                    EntityManager.RemoveComponent<Updated>(carrier);
                    EntityManager.AddComponent<Deleted>(carrier);
                }

                if (isolated && TrySetToolApplyMode(tool, ApplyMode.Apply))
                {
                    for (int i = 0; i < temps.Length; i++)
                    {
                        Entity e = temps[i];
                        Temp t = EntityManager.GetComponentData<Temp>(e);
                        t.m_Cost = t.m_Value = 0;
                        EntityManager.SetComponentData(e, t);
                        if (EntityManager.HasComponent<Warning>(e)) EntityManager.RemoveComponent<Warning>(e);
                        if (EntityManager.HasComponent<Error>(e)) EntityManager.RemoveComponent<Error>(e);
                    }
                    if (m_BuildingPreview) Snapshots.FinishBuildingPreview(true);
                    m_RouteRetryDelay = 0;
                    m_TempRequireToolRefresh = true;
                    return;
                }
            }

            if (History.HasActiveUndo)
            {
                RejectPreview();
                m_TempRequireToolRefresh = true;
                if (m_BuildingPreview || m_RouteRetryDelay == 4)
                    StatusLogger.Write($"[State: undo-preview-retry, Frame: {frame}, DirectBuilding: {m_BuildingPreview}]");
            }
        }

        private void RejectPreview()
        {
            History.Remaps.CancelFrame(m_TempEmitFrame);
            if (m_BuildingPreview) Snapshots.FinishBuildingPreview(false);
            else
            {
                m_RouteRetryDelay = m_RouteRetryDelay == 0 ? 4 : Math.Min(60, m_RouteRetryDelay * 2);
                History.RetryRoutePreview(m_RouteRetryDelay);
            }
        }

        private bool OwnsEntirePreview(NativeArray<Entity> carriers, NativeArray<Entity> temps)
        {
            if (temps.Length == 0 || carriers.Length == 0) return false;
            var matched = new HashSet<Entity>();
            var roots = new HashSet<Entity>();
            for (int i = 0; i < temps.Length; i++)
            {
                Entity e = temps[i];
                if (EntityManager.HasComponent<Owner>(e) ||
                    (EntityManager.HasComponent<Game.Net.Edge>(e) && EntityManager.HasComponent<Game.Net.Curve>(e))) continue;
                Temp temp = EntityManager.GetComponentData<Temp>(e);
                Entity match = Entity.Null;
                for (int j = 0; j < carriers.Length; j++)
                {
                    Entity carrier = carriers[j];
                    if (EntityManager.GetComponentData<UndoRestoreCarrier>(carrier).Frame != m_TempEmitFrame ||
                        EntityManager.HasComponent<OwnerDefinition>(carrier) || !MatchesPreview(carrier, e, temp)) continue;
                    if (match != Entity.Null) return false;
                    match = carrier;
                }
                if (match == Entity.Null || !matched.Add(match)) return false;
                roots.Add(e);
            }

            // A spatial wave can generate just a subset of the requested buildings.
            // Never mark a missing building as submitted or create a phantom redo entry.
            if (roots.Count != (m_BuildingPreview ? Snapshots.PreviewBuildingCount : 1)) return false;

            // Some generated driveways have no Owner yet. Require a direct SubNet reference
            // from a verified building AND one exact, owner-qualified course from this frame.
            var driveways = new HashSet<Entity>();
            for (int i = 0; i < temps.Length; i++)
            {
                Entity e = temps[i];
                if (roots.Contains(e) || EntityManager.HasComponent<Owner>(e)) continue;
                if (!MatchesDriveway(e, roots, carriers, matched)) return false;
                driveways.Add(e);
            }
            roots.UnionWith(driveways);
            // A child must be owned by a confirmed root, never merely close to the building.
            for (int i = 0; i < temps.Length; i++)
            {
                Entity e = temps[i];
                for (int depth = 0; !roots.Contains(e); depth++)
                {
                    if (depth >= 32 || e == Entity.Null || !EntityManager.Exists(e) ||
                        !EntityManager.HasComponent<Temp>(e) || EntityManager.HasComponent<Deleted>(e) ||
                        !EntityManager.HasComponent<Owner>(e)) return false;
                    e = EntityManager.GetComponentData<Owner>(e).m_Owner;
                }
            }
            return roots.Count > 0;
        }

        private bool MatchesDriveway(Entity edge, HashSet<Entity> roots, NativeArray<Entity> carriers, HashSet<Entity> matched)
        {
            Temp temp = EntityManager.GetComponentData<Temp>(edge);
            if (temp.m_Original != Entity.Null || (temp.m_Flags & TempFlags.Create) == 0 ||
                (temp.m_Flags & (TempFlags.Delete | TempFlags.Modify | TempFlags.Replace)) != 0 ||
                !EntityManager.HasComponent<Game.Net.Edge>(edge) || !EntityManager.HasComponent<Game.Net.Curve>(edge) ||
                !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(edge)) return false;
            Entity building = Entity.Null;
            foreach (Entity root in roots)
            {
                if (!EntityManager.HasComponent<Game.Buildings.Building>(root) ||
                    !EntityManager.HasBuffer<Game.Net.SubNet>(root)) continue;
                var subs = EntityManager.GetBuffer<Game.Net.SubNet>(root, true);
                for (int j = 0; j < subs.Length; j++)
                {
                    if (subs[j].m_SubNet != edge) continue;
                    if (building != Entity.Null) return false;
                    building = root;
                }
            }
            if (building == Entity.Null) return false;
            var tr = EntityManager.GetComponentData<Game.Objects.Transform>(building);
            var curve = EntityManager.GetComponentData<Game.Net.Curve>(edge).m_Bezier;
            Entity match = Entity.Null;
            for (int j = 0; j < carriers.Length; j++)
            {
                Entity c = carriers[j];
                if (EntityManager.GetComponentData<UndoRestoreCarrier>(c).Frame != m_TempEmitFrame ||
                    !EntityManager.HasComponent<OwnerDefinition>(c) || !EntityManager.HasComponent<NetCourse>(c)) continue;
                var def = EntityManager.GetComponentData<CreationDefinition>(c);
                var owner = EntityManager.GetComponentData<OwnerDefinition>(c);
                var path = EntityManager.GetComponentData<NetCourse>(c).m_Curve;
                if (def.m_Original != Entity.Null ||
                    def.m_Prefab != EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(edge).m_Prefab ||
                    owner.m_Prefab != EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(building).m_Prefab ||
                    !owner.m_Position.Equals(tr.m_Position) || !owner.m_Rotation.Equals(tr.m_Rotation) ||
                    !curve.a.Equals(path.a) || !curve.b.Equals(path.b) || !curve.c.Equals(path.c) || !curve.d.Equals(path.d)) continue;
                if (match != Entity.Null) return false;
                match = c;
            }
            return match != Entity.Null && matched.Add(match);
        }

        private bool MatchesPreview(Entity carrier, Entity e, Temp temp)
        {
            CreationDefinition def = EntityManager.GetComponentData<CreationDefinition>(carrier);
            if (def.m_Original != temp.m_Original || !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(e) ||
                EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(e).m_Prefab != def.m_Prefab) return false;
            if (EntityManager.HasBuffer<WaypointDefinition>(carrier))
            {
                if (!EntityManager.HasComponent<Route>(e)) return false;
                if (def.m_Original != Entity.Null)
                    return ((def.m_Flags & CreationFlags.Delete) != 0) == ((temp.m_Flags & TempFlags.Delete) != 0);
                if ((temp.m_Flags & TempFlags.Create) == 0 || !EntityManager.HasBuffer<RouteWaypoint>(e)) return false;
                var expected = EntityManager.GetBuffer<WaypointDefinition>(carrier, true);
                var actual = EntityManager.GetBuffer<RouteWaypoint>(e, true);
                // The generator can consume the closing copy that the emitter appends
                // to a newly created loop. Accept only that exact duplicate, never a lost stop.
                if (actual.Length == 0) return false;
                if (actual.Length != expected.Length)
                {
                    if (actual.Length < 2 || expected.Length != actual.Length + 1) return false;
                    var closing = expected[actual.Length];
                    if (closing.m_Connection != expected[0].m_Connection ||
                        closing.m_Original != expected[0].m_Original ||
                        !closing.m_Position.Equals(expected[0].m_Position)) return false;
                }
                for (int i = 0; i < actual.Length; i++)
                {
                    Entity waypoint = actual[i].m_Waypoint;
                    if (!EntityManager.HasComponent<Game.Routes.Position>(waypoint)) return false;
                    var position = EntityManager.GetComponentData<Game.Routes.Position>(waypoint).m_Position;
                    if (!(Unity.Mathematics.math.distancesq(expected[i].m_Position, position) <= 0.25f)) return false;
                }
                return true;
            }
            if (!EntityManager.HasComponent<ObjectDefinition>(carrier) ||
                !EntityManager.HasComponent<Game.Objects.Transform>(e) || (temp.m_Flags & TempFlags.Create) == 0) return false;
            return Unity.Mathematics.math.distancesq(
                EntityManager.GetComponentData<ObjectDefinition>(carrier).m_Position,
                EntityManager.GetComponentData<Game.Objects.Transform>(e).m_Position) < 0.0001f;
        }

        private static bool TrySetToolApplyMode(ToolBaseSystem tool, ApplyMode mode)
        {
            if (tool == null || s_ApplyModeSetter == null) return false;
            try
            {
                s_ApplyModeSetter.Invoke(tool, new object[] { mode });
                return true;
            }
            catch (Exception ex)
            {
                StatusLogger.Write($"[State: undo-temp-applymode-error, Mode: {mode}, Error: {ex.GetType().Name}]");
                return false;
            }
        }

        private void ProcessHotkeys()
        {
            if (Mod.Settings == null || !Compatibility.CanAccessUi) return;
            m_Undo ??= Mod.Settings.GetAction(Settings.UndoActionName);
            m_Redo ??= Mod.Settings.GetAction(Settings.RedoActionName);
            m_Pause ??= Mod.Settings.GetAction(Settings.TogglePauseUndoActionName);
            m_Stop ??= Mod.Settings.GetAction(Settings.StopUndoActionName);

            bool canUse = GlobalUndoPolicy.CanUseHotkeys(
                Application.isFocused, InputManager.instance?.hasInputFieldFocus ?? true, InputBlocked, YieldsToTool);
            bool canUndo = canUse && CanStart && History.CanUndo(SelectedCategories);
            bool canRedo = canUse && CanStart && History.CanRedo(SelectedCategories);
            SetEnabled(m_Undo, canUndo);
            SetEnabled(m_Redo, canRedo);
            bool canInterrupt = canUse && (History.HasActiveUndo || HasActiveBatchUndo);
            SetEnabled(m_Pause, canInterrupt);
            SetEnabled(m_Stop, canInterrupt);
            if (!canUse) return;

            if (m_Stop?.WasPressedThisFrame() == true && canInterrupt) Stop();
            else if (m_Pause?.WasPressedThisFrame() == true && canInterrupt)
            {
                if (History.IsPaused)
                {
                    if (History.ActiveIsRedo) RequestRedo();
                    else RequestUndo();
                }
                else Pause();
            }
            else if (canUndo && m_Undo?.WasPressedThisFrame() == true) RequestUndo();
            else if (canRedo && m_Redo?.WasPressedThisFrame() == true) RequestRedo();
        }

        private static void SetEnabled(ProxyAction action, bool enabled)
        {
            if (action != null) action.shouldBeEnabled = enabled;
        }
    }
}
