using Game;
using Game.UI;
using Unity.Entities;

namespace UndoLastAction
{
    /// <summary>
    /// Opt-in metadata change watcher for route styling (color/vehicle model/route modifiers),
    /// district policies, and entity custom names.
    /// Both <see cref="Settings.UndoTrackRouteStyle"/> and <see cref="Settings.UndoTrackPoliciesAndNames"/>
    /// default to <c>false</c>; when both are off this system exits immediately without touching
    /// <see cref="EntityManager"/>, <see cref="NameSystem"/>, or <see cref="Game.Tools.ToolSystem"/>.
    /// </summary>
    public sealed class UndoMetadataWatchSystem : GameSystemBase
    {
        private readonly MetadataWatcherState m_Watcher = new MetadataWatcherState();
        private NameSystem m_NameSystem;
        internal int PollCountForTest { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_NameSystem = World.GetExistingSystemManaged<NameSystem>();
        }

        protected override void OnUpdate()
        {
            Settings settings = Mod.Settings;
            if (settings == null || !settings.EnableGlobalUndo ||
                (!settings.UndoTrackRouteStyle && !settings.UndoTrackPoliciesAndNames))
            {
                if (m_Watcher.WatchedEntity != Entity.Null)
                {
                    m_Watcher.Reset();
                }
                return;
            }

            UndoReplaySystem replay = Mod.Replay;
            if (replay == null || !replay.CanUse || replay.Tools == null || !Compatibility.CanCapture)
            {
                m_Watcher.Reset();
                return;
            }

            if (m_NameSystem == null)
            {
                m_NameSystem = World.GetExistingSystemManaged<NameSystem>();
            }

            PollCountForTest++;
            Entity selected = replay.Tools.selected;
            if (m_Watcher.Observe(
                    EntityManager,
                    m_NameSystem,
                    selected,
                    settings.UndoTrackRouteStyle,
                    settings.UndoTrackPoliciesAndNames,
                    replay.SuppressCapture,
                    UnityEngine.Time.frameCount,
                    out MetadataChangeRecord committed))
            {
                replay.History.PushMetadataChange(EntityManager, in committed);
            }
        }
    }
}
