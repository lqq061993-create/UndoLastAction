using System;
using System.Collections.Generic;
using Game.Prefabs;
using Unity.Entities;

namespace UndoLastAction
{
    internal sealed partial class SnapshotReplay
    {
        internal static bool TryGetPrimaryPrefab(DetachedSnapshot wrap, out Entity prefab)
        {
            prefab = Entity.Null;
            if (wrap?.RawSnapshot is not UndoSnapshot snap)
            {
                return false;
            }

            if (snap.Buildings.Count > 0 && snap.Buildings[0].Prefab != Entity.Null)
            {
                prefab = snap.Buildings[0].Prefab;
                return true;
            }
            if (snap.Nets.Count > 0 && snap.Nets[0].Prefab != Entity.Null)
            {
                prefab = snap.Nets[0].Prefab;
                return true;
            }
            if (snap.Areas.Count > 0 && snap.Areas[0].Prefab != Entity.Null)
            {
                prefab = snap.Areas[0].Prefab;
                return true;
            }
            if (snap.Objects.Count > 0 && snap.Objects[0].Prefab != Entity.Null)
            {
                prefab = snap.Objects[0].Prefab;
                return true;
            }
            return false;
        }
    }

    internal static class ActionLabelResolver
    {
        private const int MaxLabelLength = 36;

        /// <summary>
        /// Optional override hook for offline tests to inject deterministic prefab display names
        /// without requiring a live CS2 PrefabSystem or LocalizationManager.
        /// </summary>
        internal static Func<Entity, string> CustomPrefabLabelResolver { get; set; }

        internal static string ResolveTransactionLabel(GlobalUndoTransaction tx)
        {
            if (tx == null)
            {
                return string.Empty;
            }

            if (!string.IsNullOrEmpty(tx.PrimaryLabel))
            {
                return tx.PrimaryLabel;
            }

            Entity primaryPrefab = PickPrimaryPrefab(tx);
            if (primaryPrefab == Entity.Null)
            {
                return string.Empty;
            }

            string resolved = ResolvePrefabDisplayName(primaryPrefab);
            return SanitizeLabel(resolved);
        }

        internal static Entity PickPrimaryPrefab(GlobalUndoTransaction tx)
        {
            if (tx == null)
            {
                return Entity.Null;
            }

            foreach (var kv in tx.RelocatePatches)
            {
                if (kv.Value.Prefab != Entity.Null) return kv.Value.Prefab;
            }

            for (int i = 0; i < tx.RouteChanges.Count; i++)
            {
                if (tx.RouteChanges[i].Prefab != Entity.Null) return tx.RouteChanges[i].Prefab;
            }

            for (int i = 0; i < tx.AreaDistrictChanges.Count; i++)
            {
                if (tx.AreaDistrictChanges[i].Prefab != Entity.Null) return tx.AreaDistrictChanges[i].Prefab;
            }

            for (int i = 0; i < tx.MetadataChanges.Count; i++)
            {
                if (tx.MetadataChanges[i].Prefab != Entity.Null) return tx.MetadataChanges[i].Prefab;
            }

            for (int i = 0; i < tx.CreatedEntities.Count; i++)
            {
                if (tx.CreatedEntities[i].Prefab != Entity.Null) return tx.CreatedEntities[i].Prefab;
            }

            foreach (var kv in tx.InPlaceNetPatches)
            {
                if (kv.Value.Prefab != Entity.Null) return kv.Value.Prefab;
            }

            if (tx.DeletedSnapshot != null && SnapshotReplay.TryGetPrimaryPrefab(tx.DeletedSnapshot, out Entity delPrefab))
            {
                return delPrefab;
            }

            return Entity.Null;
        }

        internal static string ResolvePrefabDisplayName(Entity prefab)
        {
            if (prefab == Entity.Null)
            {
                return string.Empty;
            }

            if (CustomPrefabLabelResolver != null)
            {
                string custom = CustomPrefabLabelResolver(prefab);
                if (!string.IsNullOrWhiteSpace(custom))
                {
                    return custom;
                }
            }

            PrefabSystem prefabSystem = Mod.Replay?.Prefabs;
            if (prefabSystem == null)
            {
                return string.Empty;
            }

            string rawName;
            try
            {
                rawName = prefabSystem.GetPrefabName(prefab);
            }
            catch (Exception)
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(rawName))
            {
                return string.Empty;
            }

            string localized = Mod.ResolveLocalizedEntry("Assets.NAME[" + rawName + "]");
            if (!string.IsNullOrWhiteSpace(localized))
            {
                return localized;
            }

            localized = Mod.ResolveLocalizedEntry("Assets.SUB_SERVICE_NAME[" + rawName + "]");
            if (!string.IsNullOrWhiteSpace(localized))
            {
                return localized;
            }

            return rawName;
        }

        internal static string SanitizeLabel(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string trimmed = raw.Trim();
            if (trimmed.Length > MaxLabelLength)
            {
                trimmed = trimmed.Substring(0, MaxLabelLength - 1).TrimEnd() + "…";
            }
            return trimmed;
        }
    }
}
