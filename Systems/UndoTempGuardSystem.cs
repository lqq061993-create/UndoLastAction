using Game;

namespace UndoLastAction
{
    /// <summary>
    /// Check once the command buffer has materialized its definitions, before the game generates previews.
    /// A foreign tool retains ownership of its definitions even when undo cannot proceed.
    /// </summary>
    public sealed class UndoTempGuardSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
            UndoReplaySystem replay = World.GetExistingSystemManaged<UndoReplaySystem>();
            if (replay == null || !replay.CanUse || !replay.IsTempGuardActiveForFrame(UnityEngine.Time.frameCount))
                return;
            Dependency.Complete();
            replay.CheckTempDefinitions();
        }
    }
}
