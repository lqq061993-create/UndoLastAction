using Game;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Game.Vehicles;
using Unity.Entities;

namespace UndoLastAction
{
    /// <summary>
    /// Observes permanently rebuilt entities (roads, buildings, objects, areas) at
    /// <see cref="SystemUpdatePhase.ModificationEnd"/> after <c>Generate*System</c> and
    /// <c>Modification2B</c> finish spawning them without <see cref="Applied"/> and before
    /// <c>CleanUpSystem</c> strips <see cref="Created"/>.
    /// </summary>
    public sealed class UndoRemapObserveSystem : GameSystemBase
    {
        private EntityQuery m_PermanentCreated;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_PermanentCreated = GetEntityQuery(
                ComponentType.ReadOnly<Created>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Vehicle>(),
                ComponentType.Exclude<Creature>(),
                ComponentType.Exclude<Moving>(),
                ComponentType.Exclude<Lane>());
        }

        protected override void OnUpdate()
        {
            UndoReplaySystem replay = World.GetExistingSystemManaged<UndoReplaySystem>();
            if (replay == null || !replay.CanUse || !replay.History.Remaps.HasPending)
            {
                return;
            }

            Dependency.Complete();
            replay.History.Remaps.Observe(EntityManager, m_PermanentCreated, UnityEngine.Time.frameCount);
        }
    }
}
