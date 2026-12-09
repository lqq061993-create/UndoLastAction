using Game;
using Game.Tools;
using Unity.Entities;

namespace UndoLastAction
{
    /// <summary>
    /// Runs in <see cref="SystemUpdatePhase.PostTool"/> right before <see cref="CourseSplitSystem"/>
    /// (after <see cref="ToolOutputBarrier"/> has materialized all <see cref="CreationDefinition"/>s
    /// from <see cref="SystemUpdatePhase.ToolUpdate"/>). During a whole-building <c>Temp -> ApplyTool</c>
    /// cycle, destroys any foreign cursor-tool <see cref="CreationDefinition"/>s that do not carry
    /// <see cref="UndoRestoreCarrier"/> so active tools (e.g. Bulldoze/Object/Net hover previews) never
    /// leak into the undo building's <c>Temp</c> batch or its apply frame.
    /// </summary>
    public sealed class UndoTempGuardSystem : GameSystemBase
    {
        private EntityQuery m_ForeignDefinitions;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_ForeignDefinitions = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CreationDefinition>() },
                None = new[] { ComponentType.ReadOnly<UndoRestoreCarrier>() },
            });
        }

        protected override void OnUpdate()
        {
            UndoReplaySystem replay = World.GetExistingSystemManaged<UndoReplaySystem>();
            if (replay == null || !replay.CanUse || !replay.IsTempGuardActiveForFrame(UnityEngine.Time.frameCount))
            {
                return;
            }

            if (m_ForeignDefinitions.IsEmptyIgnoreFilter)
            {
                return;
            }

            Dependency.Complete();
            EntityManager.DestroyEntity(m_ForeignDefinitions);
        }
    }
}
