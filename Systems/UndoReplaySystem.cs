using System;
using System.Reflection;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Input;
using Game.Rendering;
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
        private EntityQuery m_WarningTemps;
        private EntityQuery m_ErrorTemps;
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
        private int m_BatchUndoRemaining;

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
        internal bool CanStart => CanUse && Compatibility.CanReplay && !YieldsToTool &&
            !(m_BulkCapture?.BlocksReplay ?? false) && !History.Remaps.HasPending && !History.IsReplaying &&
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
                m_WarningTemps = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Warning>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>() },
                });
                m_ErrorTemps = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Error>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>() },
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
            m_BatchUndoRemaining = 0;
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
            m_BatchUndoRemaining = steps - 1;
            if (!History.StartOrResumeUndo(SelectedCategories, Snapshots))
            {
                ClearBatchUndoQueue();
                return false;
            }
            return true;
        }

        internal bool RequestRedo()
        {
            ClearBatchUndoQueue();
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

            CameraUpdateSystem cameraSystem = World.GetExistingSystemManaged<CameraUpdateSystem>();
            if (cameraSystem == null) return false;
            if (cameraSystem.activeCameraController is CameraController gameplay && gameplay.controllerEnabled)
            {
                gameplay.pivot = new Vector3(bounds.FocusPoint.x, bounds.FocusPoint.y, bounds.FocusPoint.z);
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
                CompletePendingTempBuildingApply(frame);
                return;
            }

            // Jump-to-Step batch queue: wait until prior step's Temp apply, EntityRemapTable,
            // ConnectionRefresh, and OrphanCarrierCleanup have all settled before launching next step.
            if (m_BatchUndoRemaining > 0 && !History.HasActiveUndo && !History.IsPaused &&
                !History.Remaps.HasPending && !m_Refresh.HasPending && !m_Cleanup.HasPending &&
                m_LastWriteFrame != frame)
            {
                if (CanStart && History.StartOrResumeUndo(SelectedCategories, Snapshots))
                {
                    m_BatchUndoRemaining--;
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
                Snapshots.UseTempModeForBuildingUnits = s_ApplyModeSetter != null && activeTool != null;
                Snapshots.EnableSpatialBuildingBatching = Mod.Settings != null && Mod.Settings.EnableSpatialBuildingBatching;
                var cityConfig = World.GetExistingSystemManaged<Game.City.CityConfigurationSystem>();
                History.TickReplay(EntityManager, m_Barrier, World.GetExistingSystemManaged<TerrainSystem>(),
                    World.GetExistingSystemManaged<WaterSystem>(),
                    World.GetExistingSystemManaged<Game.Objects.SearchSystem>(),
                    World.GetExistingSystemManaged<Game.Net.SearchSystem>(),
                    Snapshots, out bool completed,
                    cityConfig != null && cityConfig.leftHandTraffic,
                    World.GetExistingSystemManaged<Game.UI.NameSystem>());
                if (Snapshots.ConsumeTempBuildingEmitted() || History.ConsumeTempApplyRequested())
                {
                    m_TempCyclePendingApply = true;
                    m_TempEmitFrame = frame;
                    TrySetToolApplyMode(activeTool, ApplyMode.Clear);
                }
                if (completed)
                {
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

        private void CompletePendingTempBuildingApply(int frame)
        {
            Dependency.Complete();
            m_LastWriteFrame = frame;
            m_TempCyclePendingApply = false;
            m_TempApplyFrame = frame;

            // Zero Temp cost & value so ToolApplySystem deducts $0 and does not credit/penalize PlayerMoney.
            if (!m_TempEntities.IsEmptyIgnoreFilter)
            {
                using (NativeArray<Entity> temps = m_TempEntities.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < temps.Length; i++)
                    {
                        Entity e = temps[i];
                        Temp t = EntityManager.GetComponentData<Temp>(e);
                        if (t.m_Cost != 0 || t.m_Value != 0)
                        {
                            t.m_Cost = 0;
                            t.m_Value = 0;
                            EntityManager.SetComponentData(e, t);
                        }
                    }
                }
            }

            // Strip Warning & Error directly before ToolOutputSystem runs ApplyTool so ToolApplySystem
            // never deletes warning-tagged Temp entities during promotion.
            if (!m_WarningTemps.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<Warning>(m_WarningTemps);
            }
            if (!m_ErrorTemps.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<Error>(m_ErrorTemps);
            }

            // Clean up Frame F's UndoRestoreCarrier CreationDefinitions safely via Deleted (idempotent with
            // any active tool's DestroyDefinitions ECB in ToolOutputBarrier) and strip Updated so they cannot re-run.
            if (!m_TempCarriers.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<Updated>(m_TempCarriers);
                EntityManager.AddComponent<Deleted>(m_TempCarriers);
            }

            ToolBaseSystem activeTool = Tools?.activeTool;
            if (!m_TempEntities.IsEmptyIgnoreFilter && activeTool != null && TrySetToolApplyMode(activeTool, ApplyMode.Apply))
            {
                m_TempRequireToolRefresh = true;
                return;
            }

            if (activeTool != null)
            {
                TrySetToolApplyMode(activeTool, ApplyMode.Clear);
            }
            StatusLogger.Write($"[State: undo-temp-apply-skipped, Frame: {frame}, HasTemps: {!m_TempEntities.IsEmptyIgnoreFilter}, HasTool: {activeTool != null}]");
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
            SetEnabled(m_Pause, canUse && History.HasActiveUndo);
            SetEnabled(m_Stop, canUse && History.HasActiveUndo);
            if (!canUse) return;

            if (m_Stop?.WasPressedThisFrame() == true && History.HasActiveUndo) Stop();
            else if (m_Pause?.WasPressedThisFrame() == true && History.HasActiveUndo)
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
