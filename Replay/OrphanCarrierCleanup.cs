using System;
using System.Collections.Generic;
using System.Diagnostics;
using Colossal.Mathematics;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using NetSubLane = Game.Net.SubLane;
using ObjElevation = Game.Objects.Elevation;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal struct UndoRestoreCarrier : IComponentData { internal int Frame; }

    internal sealed class OrphanCarrierCleanup
    {
        private int m_PendingFrames;

        internal static Entity CreateCarrier(EntityCommandBuffer buffer)
        {
            Entity carrier = buffer.CreateEntity();
            buffer.AddComponent(carrier, new UndoRestoreCarrier { Frame = UnityEngine.Time.frameCount });
            return carrier;
        }

        internal bool HasPending => m_PendingFrames > 0;

        internal void Advance(EntityManager manager, EntityQuery carriers, ToolOutputBarrier barrier, bool hadReplay)
        {
            if (hadReplay) m_PendingFrames = 4;
            else if (m_PendingFrames > 0) m_PendingFrames--;
            if (m_PendingFrames == 0 || carriers.IsEmptyIgnoreFilter) return;

            using (var entities = carriers.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                EntityCommandBuffer commands = default;
                bool hasCommands = false;
                foreach (Entity entity in entities)
                {
                    if (!manager.Exists(entity) ||
                        (manager.GetComponentData<CreationDefinition>(entity).m_Flags & CreationFlags.Permanent) == 0)
                        continue;
                    if (!hasCommands)
                    {
                        commands = barrier.CreateCommandBuffer();
                        hasCommands = true;
                    }
                    commands.AddComponent<Deleted>(entity);
                }
            }
        }
    }

}
