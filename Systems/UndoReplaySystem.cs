using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Input;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using UnityEngine;

namespace UndoLastAction
{
    public sealed class UndoReplaySystem : GameSystemBase
    {
        internal readonly GlobalUndoManager History = new GlobalUndoManager();
        internal readonly SnapshotReplay Snapshots = new SnapshotReplay();
        internal ToolSystem Tools { get; private set; }
        private ToolOutputBarrier m_Barrier;
        private EntityQuery m_Carriers;
        private ConnectionRefreshCoordinator m_Refresh;
        private OrphanCarrierCleanup m_Cleanup;
        private BulkDeleteCaptureHost m_BulkCapture;
        private ProxyAction m_Undo;
        private ProxyAction m_Redo;
        private ProxyAction m_Pause;
        private ProxyAction m_Stop;
        private int m_LastWriteFrame = -1;

        internal bool InputBlocked { get; set; }
        internal bool CanUse => Mod.RuntimeActive && Tools != null && (Tools.actionMode & GameMode.GameOrEditor) != 0;
        internal bool SuppressCapture => History.HasActiveUndo || History.Remaps.HasPending ||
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
            (m_Refresh?.HasPending ?? false) || (m_Cleanup?.HasPending ?? false) || m_LastWriteFrame == UnityEngine.Time.frameCount;
        internal bool CanStart => CanUse && Compatibility.CanReplay && !YieldsToTool &&
            !(m_BulkCapture?.BlocksReplay ?? false) && !History.Remaps.HasPending && !History.IsReplaying;
        internal UndoAssetMask SelectedCategories => Mod.Settings?.BuildUndoMask() ?? UndoAssetMask.All;

        protected override void OnCreate()
        {
            base.OnCreate();
            Tools = World.GetOrCreateSystemManaged<ToolSystem>();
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
            InputBlocked = false;
            SetEnabled(m_Undo, false);
            SetEnabled(m_Redo, false);
            SetEnabled(m_Pause, false);
            SetEnabled(m_Stop, false);
        }

        internal bool RequestUndo()
        {
            if (!CanStart) return false;
            return History.StartOrResumeUndo(SelectedCategories, Snapshots);
        }

        internal bool RequestRedo()
        {
            if (!CanStart) return false;
            return History.StartOrResumeRedo(SelectedCategories, Snapshots);
        }

        internal void Pause() => History.PauseActiveUndo(Snapshots);

        internal void Stop()
        {
            if (History.StopActiveUndo(Snapshots))
                m_Refresh.Schedule(Snapshots, History);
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

            bool hadReplay = History.IsReplaying;
            bool hasRefresh = Compatibility.CanReplay && m_Refresh.HasPending;
            bool hasCleanup = Compatibility.CanReplay && m_Cleanup.HasPending;
            if (!hadReplay && !hasRefresh && !hasCleanup) return;

            Dependency.Complete();
            if (hasRefresh || hasCleanup)
            {
                m_LastWriteFrame = UnityEngine.Time.frameCount;
                m_Refresh.Advance(m_Barrier);
            }

            if (hadReplay)
            {
                m_LastWriteFrame = UnityEngine.Time.frameCount;
                var cityConfig = World.GetExistingSystemManaged<Game.City.CityConfigurationSystem>();
                History.TickReplay(EntityManager, m_Barrier, World.GetExistingSystemManaged<TerrainSystem>(),
                    World.GetExistingSystemManaged<WaterSystem>(),
                    World.GetExistingSystemManaged<Game.Objects.SearchSystem>(),
                    World.GetExistingSystemManaged<Game.Net.SearchSystem>(),
                    Snapshots, out bool completed,
                    cityConfig != null && cityConfig.leftHandTraffic);
                if (completed) m_Refresh.Schedule(Snapshots, History);
            }

            if (Compatibility.CanReplay && (hadReplay || hasCleanup))
                m_Cleanup.Advance(EntityManager, m_Carriers, m_Barrier, hadReplay);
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
