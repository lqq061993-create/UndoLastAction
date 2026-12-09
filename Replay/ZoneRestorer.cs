using System;
using System.Collections.Generic;
using Colossal.Collections;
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
using Game.Zones;
using ZoneCell = Game.Zones.Cell;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal sealed partial class GlobalUndoManager
    {
        private static void ExecuteZoneRestorePhase(
            EntityManager em,
            EntityCommandBuffer ecb,
            GlobalUndoTransaction tx,
            GlobalUndoTransaction inverseTx,
            out int restored,
            out int skipped)
        {
            restored = 0;
            skipped = 0;

            foreach (var block in tx.ZoneChanges)
            {
                Entity blockEnt = block.Key;
                if (!TryReadZoneBlock(em, blockEnt, block.Value, out DynamicBuffer<ZoneCell> buffer, readOnly: false))
                {
                    skipped++;
                    continue;
                }

                bool changed = false;
                bool conflict = false;
                ZoneBlockSnapshot inverseBlock = null;
                foreach (var entry in block.Value.Cells)
                {
                    ZoneCell cell = buffer[entry.Key];
                    ZoneCellChange change = entry.Value;
                    if (change.Before.m_Zone.m_Index == change.After.m_Zone.m_Index) continue;
                    if (cell.m_Zone.m_Index != change.After.m_Zone.m_Index)
                    {
                        conflict = true;
                        continue;
                    }

                    cell.m_Zone = change.Before.m_Zone;
                    buffer[entry.Key] = cell;
                    changed = true;

                    if (inverseTx != null)
                    {
                        if (inverseBlock == null && !inverseTx.ZoneChanges.TryGetValue(blockEnt, out inverseBlock))
                        {
                            inverseBlock = new ZoneBlockSnapshot { Size = block.Value.Size };
                            inverseTx.ZoneChanges[blockEnt] = inverseBlock;
                        }
                        inverseBlock.Cells[entry.Key] = new ZoneCellChange
                        {
                            Before = change.After,
                            After = change.Before,
                        };
                    }
                }

                // Progress is measured in blocks. Report a partially restored block as skipped.
                if (conflict) skipped++;
                else if (changed) restored++;
                if (!changed) continue;

                if (!em.HasComponent<Updated>(blockEnt))
                {
                    ecb.AddComponent<Updated>(blockEnt);
                }
                if (!em.HasComponent<BatchesUpdated>(blockEnt))
                {
                    ecb.AddComponent<BatchesUpdated>(blockEnt);
                }
            }
        }
    }

}
