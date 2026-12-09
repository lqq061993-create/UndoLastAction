using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.IO.AssetDatabase;
using Game.Input;
using Game.Modding;

namespace UndoLastAction
{
    internal static class LegacySettingsMigrator
    {
        internal static void ImportOnce(IMod mod, Settings current)
        {
            if (!current.LegacyImportComplete) Import(mod, current);
        }

        internal static void Import(IMod mod, Settings current)
        {
            // The old settings asset can contain only changed fields. Seed both objects with
            // the current preferences so absent fields and absent files keep their values.
            var legacy = new Settings(mod);
            var defaults = new Settings(mod);
            CopyPreferences(current, legacy);
            CopyPreferences(current, defaults);
            AssetDatabase.global.LoadSettings("MarqueeDelete", legacy, defaults);

            CopyPreferences(legacy, current);
            RestoreShortcuts(current, legacy);
            current.LegacyImportComplete = true;
            current.ApplyAndSave();
        }

        internal static void CopyPreferences(Settings source, Settings target)
        {
            target.EnableGlobalUndo = source.EnableGlobalUndo;
            target.UndoTrackBuild = source.UndoTrackBuild;
            target.UndoTrackBulldoze = source.UndoTrackBulldoze;
            target.UndoTrackUpgrade = source.UndoTrackUpgrade;
            target.UndoTrackZone = source.UndoTrackZone;
            target.UndoTrackTerrain = source.UndoTrackTerrain;
            target.MaxUndoHistorySteps = GlobalUndoPolicy.ClampHistoryDepth(source.MaxUndoHistorySteps);
            target.EnableUndoProgressFx = source.EnableUndoProgressFx;
            target.UndoBuildings = source.UndoBuildings;
            target.UndoNetworks = source.UndoNetworks;
            target.UndoAreas = source.UndoAreas;
            target.UndoTrees = source.UndoTrees;
            target.UndoProps = source.UndoProps;
            target.UndoDecals = source.UndoDecals;
            if (Enum.IsDefined(typeof(InterfaceLanguage), source.Language)) target.Language = source.Language;
        }

        internal static void RestoreShortcuts(Settings target, Settings saved)
        {
            // The old settings object is only a source of key paths and modifiers.
            // The new action and binding IDs come from the registered UndoLastAction map.
            target.UndoBinding = Rebind(target, Settings.UndoActionName, saved.UndoBinding, target.UndoBinding);
            target.TogglePauseUndoBinding = Rebind(target, Settings.TogglePauseUndoActionName, saved.TogglePauseUndoBinding, target.TogglePauseUndoBinding);
            target.StopUndoBinding = Rebind(target, Settings.StopUndoActionName, saved.StopUndoBinding, target.StopUndoBinding);
        }

        private static ProxyBinding Rebind(Settings target, string actionName, ProxyBinding saved, ProxyBinding fallback)
        {
            var input = InputManager.instance;
            var action = target.GetAction(actionName);
            if (input == null || action == null) return fallback;

            var registered = action.bindings.FirstOrDefault();
            var comparer = EqualityComparer<ProxyBinding>.Default;
            if (comparer.Equals(registered, default)) return fallback;
            if (comparer.Equals(saved, default) ||
                (Equals(saved.path, registered.path) && Equals(saved.modifiers, registered.modifiers)))
                return registered;

            var bindingToApply = registered.Copy();
            bindingToApply.path = saved.path;
            bindingToApply.modifiers = saved.modifiers;
            input.SetBinding(bindingToApply, out _);
            return action.bindings.FirstOrDefault();
        }
    }
}
