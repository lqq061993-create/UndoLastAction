using System.Collections.Generic;
using Colossal.IO.AssetDatabase;
using Colossal.Localization;
using Game;
using Game.Modding;
using Game.SceneFlow;

namespace UndoLastAction
{
    public sealed class Mod : IMod
    {
        public const string ModName = "UndoLastAction";
        public const string DisplayName = "撤回上一步（测试版）";
        public const string ModVersion = "0.1.2";
        internal static Settings Settings { get; private set; }
        internal static bool RuntimeActive { get; private set; }
        internal static UndoReplaySystem Replay { get; set; }

        private static readonly Dictionary<string, ModLocaleSource> s_LocaleSources =
            new Dictionary<string, ModLocaleSource>();
        private static LocalizationManager s_LocalizationManager;
        private static InterfaceLanguage s_AppliedLanguage;

        public void OnLoad(UpdateSystem updateSystem)
        {
            Compatibility.Initialize();
            Settings = new Settings(this);
            Settings.RegisterKeyBindings();
            AssetDatabase.global.LoadSettings(ModName, Settings, new Settings(this));
            LegacySettingsMigrator.RestoreShortcuts(Settings, Settings);
            LegacySettingsMigrator.ImportOnce(this, Settings);
            RegisterLocalizations();
            Settings.RegisterInOptionsUI();

            RuntimeActive = true;
            updateSystem.UpdateBefore<UndoReplaySystem, Game.Tools.ToolOutputSystem>(SystemUpdatePhase.ToolUpdate);
            if (Compatibility.CanReplay)
            {
                updateSystem.UpdateBefore<UndoTempGuardSystem, Game.Tools.CourseSplitSystem>(SystemUpdatePhase.PostTool);
                updateSystem.UpdateAt<UndoRemapObserveSystem>(SystemUpdatePhase.ModificationEnd);
            }
            if (Compatibility.CanCapture)
            {
                updateSystem.UpdateAt<UndoPreApplySystem>(SystemUpdatePhase.ApplyTool);
                updateSystem.UpdateAt<UndoPostApplySystem>(SystemUpdatePhase.PostTool);
                updateSystem.UpdateAt<UndoMetadataWatchSystem>(SystemUpdatePhase.MainLoop);
            }
            updateSystem.UpdateAt<UndoUISystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateBefore<UndoPreviewOverlaySystem, Game.Rendering.OverlayRenderSystem>(SystemUpdatePhase.Rendering);
        }

        public void OnDispose()
        {
            RuntimeActive = false;
            UndoBridgePublisher.Unpublish();
            Replay?.Reset();
            Replay = null;
            Settings?.UnregisterInOptionsUI();
            Settings = null;

            if (s_LocalizationManager != null)
            {
                foreach (var source in s_LocaleSources)
                    s_LocalizationManager.RemoveSource(source.Key, source.Value);

                s_LocaleSources.Clear();
                s_LocalizationManager = null;
            }
        }

        private static void RegisterLocalizations()
        {
            LocalizationManager loc = GameManager.instance?.localizationManager;
            if (loc == null || Settings == null)
            {
                return;
            }

            s_LocalizationManager = loc;
            s_AppliedLanguage = Settings.Language;
            foreach (string locale in loc.GetSupportedLocales())
            {
                var source = new ModLocaleSource(Settings, locale);
                s_LocaleSources.Add(locale, source);
                loc.AddSource(locale, source);
            }
        }

        internal static void ApplyInterfaceLanguage(Settings settings)
        {
            if (settings != Settings || s_LocalizationManager == null || s_AppliedLanguage == settings.Language)
                return;

            s_AppliedLanguage = settings.Language;
            s_LocalizationManager.ReloadActiveLocale();
        }

        internal static string ResolveLocalizedEntry(string entryId)
        {
            if (string.IsNullOrEmpty(entryId) || s_LocalizationManager?.activeDictionary == null)
            {
                return null;
            }

            return s_LocalizationManager.activeDictionary.TryGetValue(entryId, out string value) ? value : null;
        }
    }
}
