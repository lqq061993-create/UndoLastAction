using System;
using System.Collections.Generic;
using Game.Common;
using Game.Policies;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Game.UI;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using RouteColor = Game.Routes.Color;

namespace UndoLastAction
{
    internal sealed class MetadataEntitySnapshot
    {
        public Entity Entity;
        public Entity Prefab;
        public bool HasRouteColor;
        public Color32 RouteColor;
        public bool HasVehicleModels;
        public VehicleModel[] VehicleModels;
        public bool HasRouteModifiers;
        public RouteModifier[] RouteModifiers;
        public bool HasPolicies;
        public Policy[] Policies;
        public bool HasCustomName;
        public string CustomName = string.Empty;
    }

    /// <summary>
    /// Selected-entity-only metadata change watcher with debounce coalescing (zero full-map scans).
    /// Watches only <c>ToolSystem.selected</c> when at least one opt-in metadata toggle is enabled.
    /// </summary>
    internal sealed class MetadataWatcherState
    {
        public const int DefaultDebounceFrames = 15;

        public int DebounceFrames { get; }
        public Entity WatchedEntity { get; private set; }
        private MetadataEntitySnapshot m_Baseline;
        private MetadataEntitySnapshot m_Latest;
        private bool m_Dirty;
        private int m_LastChangeFrame = -1;

        public MetadataWatcherState(int debounceFrames = DefaultDebounceFrames)
        {
            DebounceFrames = debounceFrames > 0 ? debounceFrames : DefaultDebounceFrames;
        }

        public void Reset()
        {
            WatchedEntity = Entity.Null;
            m_Baseline = null;
            m_Latest = null;
            m_Dirty = false;
            m_LastChangeFrame = -1;
        }

        public bool Observe(
            EntityManager em,
            NameSystem nameSystem,
            Entity selectedEntity,
            bool trackRouteStyle,
            bool trackPoliciesAndNames,
            bool suppressCapture,
            int currentFrame,
            out MetadataChangeRecord committed)
        {
            committed = default;

            if (!trackRouteStyle && !trackPoliciesAndNames)
            {
                Reset();
                return false;
            }

            if (suppressCapture)
            {
                if (selectedEntity != Entity.Null && IsWatchableEntity(em, selectedEntity))
                {
                    WatchedEntity = selectedEntity;
                    m_Baseline = CaptureSnapshot(em, nameSystem, selectedEntity, trackRouteStyle, trackPoliciesAndNames);
                    m_Latest = m_Baseline;
                }
                else
                {
                    WatchedEntity = Entity.Null;
                    m_Baseline = null;
                    m_Latest = null;
                }
                m_Dirty = false;
                m_LastChangeFrame = -1;
                return false;
            }

            // Selection switched away from the watched entity: flush any pending debounced edit first.
            if (selectedEntity != WatchedEntity)
            {
                bool emitted = false;
                if (m_Dirty && m_Baseline != null && m_Latest != null &&
                    TryBuildDiffRecord(m_Baseline, m_Latest, trackRouteStyle, trackPoliciesAndNames, out committed))
                {
                    emitted = true;
                }

                m_Dirty = false;
                m_LastChangeFrame = -1;
                if (selectedEntity != Entity.Null && IsWatchableEntity(em, selectedEntity))
                {
                    WatchedEntity = selectedEntity;
                    m_Baseline = CaptureSnapshot(em, nameSystem, selectedEntity, trackRouteStyle, trackPoliciesAndNames);
                    m_Latest = m_Baseline;
                }
                else
                {
                    WatchedEntity = Entity.Null;
                    m_Baseline = null;
                    m_Latest = null;
                }
                return emitted;
            }

            if (WatchedEntity == Entity.Null)
            {
                return false;
            }

            if (!IsWatchableEntity(em, WatchedEntity))
            {
                Reset();
                return false;
            }

            MetadataEntitySnapshot current = CaptureSnapshot(em, nameSystem, WatchedEntity, trackRouteStyle, trackPoliciesAndNames);
            if (m_Baseline == null)
            {
                m_Baseline = current;
                m_Latest = current;
                m_Dirty = false;
                return false;
            }

            if (!SnapshotsEqual(m_Latest, current, trackRouteStyle, trackPoliciesAndNames))
            {
                m_Latest = current;
                m_Dirty = !SnapshotsEqual(m_Baseline, m_Latest, trackRouteStyle, trackPoliciesAndNames);
                m_LastChangeFrame = currentFrame;
                return false;
            }

            if (m_Dirty && m_LastChangeFrame >= 0 && currentFrame - m_LastChangeFrame >= DebounceFrames)
            {
                bool emitted = TryBuildDiffRecord(m_Baseline, m_Latest, trackRouteStyle, trackPoliciesAndNames, out committed);
                m_Baseline = current;
                m_Latest = current;
                m_Dirty = false;
                m_LastChangeFrame = -1;
                return emitted;
            }

            return false;
        }

        private static bool IsWatchableEntity(EntityManager em, Entity entity) =>
            entity != Entity.Null && em.Exists(entity) && !em.HasComponent<Deleted>(entity) && !em.HasComponent<Temp>(entity);

        internal static MetadataEntitySnapshot CaptureSnapshot(
            EntityManager em,
            NameSystem nameSystem,
            Entity entity,
            bool trackRouteStyle,
            bool trackPoliciesAndNames)
        {
            var snap = new MetadataEntitySnapshot
            {
                Entity = entity,
                Prefab = em.HasComponent<PrefabRef>(entity) ? em.GetComponentData<PrefabRef>(entity).m_Prefab : Entity.Null,
            };

            if (trackRouteStyle && em.HasComponent<Game.Routes.Route>(entity))
            {
                if (em.HasComponent<RouteColor>(entity))
                {
                    snap.HasRouteColor = true;
                    snap.RouteColor = em.GetComponentData<RouteColor>(entity).m_Color;
                }
                if (em.HasBuffer<VehicleModel>(entity))
                {
                    snap.HasVehicleModels = true;
                    DynamicBuffer<VehicleModel> buf = em.GetBuffer<VehicleModel>(entity, isReadOnly: true);
                    snap.VehicleModels = CopyBuffer(buf);
                }
                if (em.HasBuffer<RouteModifier>(entity))
                {
                    snap.HasRouteModifiers = true;
                    DynamicBuffer<RouteModifier> buf = em.GetBuffer<RouteModifier>(entity, isReadOnly: true);
                    snap.RouteModifiers = CopyBuffer(buf);
                }
            }

            if (trackPoliciesAndNames)
            {
                if (em.HasBuffer<Policy>(entity))
                {
                    snap.HasPolicies = true;
                    DynamicBuffer<Policy> buf = em.GetBuffer<Policy>(entity, isReadOnly: true);
                    snap.Policies = CopyBuffer(buf);
                }
                if (nameSystem != null)
                {
                    try
                    {
                        if (nameSystem.TryGetCustomName(entity, out string customName) && !string.IsNullOrEmpty(customName))
                        {
                            snap.HasCustomName = true;
                            snap.CustomName = customName;
                        }
                    }
                    catch (Exception)
                    {
                        // Ignore entities not registered in NameSystem.
                    }
                }
            }

            return snap;
        }

        internal static bool TryBuildDiffRecord(
            MetadataEntitySnapshot before,
            MetadataEntitySnapshot after,
            bool trackRouteStyle,
            bool trackPoliciesAndNames,
            out MetadataChangeRecord record)
        {
            record = default;
            if (before == null || after == null || before.Entity != after.Entity || before.Entity == Entity.Null)
            {
                return false;
            }

            MetadataChangeFlags flags = MetadataChangeFlags.None;

            if (trackRouteStyle)
            {
                if (before.HasRouteColor && after.HasRouteColor && !ColorsEqual(before.RouteColor, after.RouteColor))
                {
                    flags |= MetadataChangeFlags.RouteColor;
                }
                if (before.HasVehicleModels && after.HasVehicleModels && !VehicleModelsEqual(before.VehicleModels, after.VehicleModels))
                {
                    flags |= MetadataChangeFlags.RouteVehicleModel;
                }
                if (before.HasRouteModifiers && after.HasRouteModifiers && !RouteModifiersEqual(before.RouteModifiers, after.RouteModifiers))
                {
                    flags |= MetadataChangeFlags.RouteModifiers;
                }
            }

            if (trackPoliciesAndNames)
            {
                if (before.HasPolicies && after.HasPolicies && !PoliciesEqual(before.Policies, after.Policies))
                {
                    flags |= MetadataChangeFlags.Policies;
                }
                if (before.HasCustomName != after.HasCustomName ||
                    !string.Equals(before.CustomName ?? string.Empty, after.CustomName ?? string.Empty, StringComparison.Ordinal))
                {
                    flags |= MetadataChangeFlags.CustomName;
                }
            }

            if (flags == MetadataChangeFlags.None)
            {
                return false;
            }

            record = new MetadataChangeRecord
            {
                Entity = before.Entity,
                Prefab = after.Prefab != Entity.Null ? after.Prefab : before.Prefab,
                Flags = flags,
                TargetRouteColor = before.RouteColor,
                ExpectedRouteColor = after.RouteColor,
                TargetVehicleModels = before.VehicleModels,
                ExpectedVehicleModels = after.VehicleModels,
                TargetRouteModifiers = before.RouteModifiers,
                ExpectedRouteModifiers = after.RouteModifiers,
                TargetPolicies = before.Policies,
                ExpectedPolicies = after.Policies,
                TargetHasCustomName = before.HasCustomName,
                TargetCustomName = before.CustomName ?? string.Empty,
                ExpectedHasCustomName = after.HasCustomName,
                ExpectedCustomName = after.CustomName ?? string.Empty,
            };
            return true;
        }

        internal static bool SnapshotsEqual(
            MetadataEntitySnapshot a,
            MetadataEntitySnapshot b,
            bool trackRouteStyle,
            bool trackPoliciesAndNames)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Entity != b.Entity) return false;
            if (trackRouteStyle)
            {
                if (a.HasRouteColor != b.HasRouteColor || (a.HasRouteColor && !ColorsEqual(a.RouteColor, b.RouteColor))) return false;
                if (a.HasVehicleModels != b.HasVehicleModels || !VehicleModelsEqual(a.VehicleModels, b.VehicleModels)) return false;
                if (a.HasRouteModifiers != b.HasRouteModifiers || !RouteModifiersEqual(a.RouteModifiers, b.RouteModifiers)) return false;
            }
            if (trackPoliciesAndNames)
            {
                if (a.HasPolicies != b.HasPolicies || !PoliciesEqual(a.Policies, b.Policies)) return false;
                if (a.HasCustomName != b.HasCustomName ||
                    !string.Equals(a.CustomName ?? string.Empty, b.CustomName ?? string.Empty, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        internal static bool ColorsEqual(Color32 a, Color32 b) =>
            a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

        internal static bool VehicleModelsEqual(VehicleModel[] a, VehicleModel[] b)
        {
            int lenA = a != null ? a.Length : 0;
            int lenB = b != null ? b.Length : 0;
            if (lenA != lenB) return false;
            for (int i = 0; i < lenA; i++)
            {
                if (a[i].m_PrimaryPrefab != b[i].m_PrimaryPrefab ||
                    a[i].m_SecondaryPrefab != b[i].m_SecondaryPrefab)
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool RouteModifiersEqual(RouteModifier[] a, RouteModifier[] b)
        {
            int lenA = a != null ? a.Length : 0;
            int lenB = b != null ? b.Length : 0;
            if (lenA != lenB) return false;
            for (int i = 0; i < lenA; i++)
            {
                if (math.distancesq(a[i].m_Delta, b[i].m_Delta) > 1e-6f)
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool PoliciesEqual(Policy[] a, Policy[] b)
        {
            int lenA = a != null ? a.Length : 0;
            int lenB = b != null ? b.Length : 0;
            if (lenA != lenB) return false;
            for (int i = 0; i < lenA; i++)
            {
                if (a[i].m_Policy != b[i].m_Policy ||
                    a[i].m_Flags != b[i].m_Flags ||
                    math.abs(a[i].m_Adjustment - b[i].m_Adjustment) > 1e-4f)
                {
                    return false;
                }
            }
            return true;
        }

        private static T[] CopyBuffer<T>(DynamicBuffer<T> buf) where T : unmanaged, IBufferElementData
        {
            if (buf.Length == 0) return Array.Empty<T>();
            var arr = new T[buf.Length];
            for (int i = 0; i < buf.Length; i++)
            {
                arr[i] = buf[i];
            }
            return arr;
        }
    }

    internal sealed partial class GlobalUndoManager
    {
        internal void PushMetadataChange(EntityManager em, in MetadataChangeRecord rec, string sourceToolId = "Info Panel")
        {
            if (rec.Entity == Entity.Null || rec.Flags == MetadataChangeFlags.None)
            {
                return;
            }

            FlushOpenStroke();
            ClearFinishedNotice();

            var tx = new GlobalUndoTransaction
            {
                StepId = m_NextStepId++,
                Kind = GlobalUndoActionKind.Metadata,
                SourceToolId = sourceToolId ?? "Info Panel",
                CreatedUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                PendingCapturedPositions = new List<float3>(4),
            };
            tx.MetadataChanges.Add(rec);
            TryAppendEntityPosition(em, rec.Entity, tx.PendingCapturedPositions);

            if ((rec.Flags & MetadataChangeFlags.CustomName) != 0)
            {
                string preferred = rec.ExpectedHasCustomName && !string.IsNullOrWhiteSpace(rec.ExpectedCustomName)
                    ? rec.ExpectedCustomName
                    : rec.TargetCustomName;
                if (!string.IsNullOrWhiteSpace(preferred))
                {
                    tx.PrimaryLabel = ActionLabelResolver.SanitizeLabel(preferred);
                }
            }

            PushTransactionInternal(tx);
        }
    }
}
