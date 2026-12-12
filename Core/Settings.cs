using Colossal.IO.AssetDatabase;
using Game.Input;
using Game.Modding;
using Game.Settings;

namespace UndoLastAction
{
    public enum InterfaceLanguage { FollowGame, SimplifiedChinese, English }

    [FileLocation("UndoLastAction")]
    [SettingsUITabOrder(TabGeneral, TabHotkeys)]
    [SettingsUIGroupOrder(GroupGlobalUndo, GroupUndo, GroupHotkeysUndo)]
    [SettingsUIShowGroupName(GroupGlobalUndo, GroupUndo, GroupHotkeysUndo)]
    [SettingsUIKeyboardAction(UndoActionName, ActionType.Button, canBeEmpty: true)]
    [SettingsUIKeyboardAction(RedoActionName, ActionType.Button, canBeEmpty: true)]
    [SettingsUIKeyboardAction(TogglePauseUndoActionName, ActionType.Button, canBeEmpty: true)]
    [SettingsUIKeyboardAction(StopUndoActionName, ActionType.Button, canBeEmpty: true)]
    public class Settings : ModSetting
    {
        public const string TabGeneral = "General";
        public const string TabHotkeys = "Hotkeys";
        public const string GroupGlobalUndo = "GlobalUndo";
        public const string GroupUndo = "Undo";
        public const string GroupHotkeysUndo = "HotkeysUndo";

        public const string UndoActionName = "UndoLastAction";
        public const string RedoActionName = "RedoLastAction";
        public const string TogglePauseUndoActionName = "TogglePauseUndoLastAction";
        public const string StopUndoActionName = "StopUndoLastAction";

        private readonly IMod m_Mod;

        public Settings(IMod mod) : base(mod)
        {
            m_Mod = mod;
            SetDefaults();
        }

        [SettingsUIHidden]
        public bool LegacyImportComplete { get; set; }

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public InterfaceLanguage Language { get; set; }

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool EnableGlobalUndo { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool EnableRedo { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool CoalesceBrushStrokes { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackBuild { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackBulldoze { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackUpgrade { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackZone { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackTerrain { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackRelocate { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackAreaDistrict { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackSurfacesAndLots { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackRoutes { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackRouteStyle { get; set; } = false;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool UndoTrackPoliciesAndNames { get; set; } = false;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool EnableSpatialBuildingBatching { get; set; } = false;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool EnableUndoToast { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool EnableHistoryPreviewOverlay { get; set; } = false;

        // Only replays started during the current opt-in may publish diagnostics.
        internal object RestoreDiagnosticsSession { get; private set; }

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool EnableRestoreDiagnostics
        {
            get => RestoreDiagnosticsSession != null;
            set
            {
                if (value != EnableRestoreDiagnostics)
                    RestoreDiagnosticsSession = value ? new object() : null;
            }
        }

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        [SettingsUISlider(min = 1f, max = 20f, step = 1f)]
        public int MaxUndoHistorySteps { get; set; } = 10;


        [SettingsUISection(TabGeneral, GroupUndo)]
        public bool UndoBuildings { get; set; }

        [SettingsUISection(TabGeneral, GroupUndo)]
        public bool UndoNetworks { get; set; }

        [SettingsUISection(TabGeneral, GroupUndo)]
        public bool UndoAreas { get; set; }

        [SettingsUISection(TabGeneral, GroupUndo)]
        public bool UndoTrees { get; set; }

        [SettingsUISection(TabGeneral, GroupUndo)]
        public bool UndoProps { get; set; }

        [SettingsUISection(TabGeneral, GroupUndo)]
        public bool UndoDecals { get; set; }


        [SettingsUISection(TabHotkeys, GroupHotkeysUndo)]
        [SettingsUIKeyboardBinding(BindingKeyboard.Z, UndoActionName, ctrl: true)]
        public ProxyBinding UndoBinding { get; set; }

        [SettingsUISection(TabHotkeys, GroupHotkeysUndo)]
        [SettingsUIKeyboardBinding(BindingKeyboard.Y, RedoActionName, ctrl: true)]
        public ProxyBinding RedoBinding { get; set; }

        [SettingsUISection(TabHotkeys, GroupHotkeysUndo)]
        [SettingsUIKeyboardBinding(TogglePauseUndoActionName)]
        public ProxyBinding TogglePauseUndoBinding { get; set; }

        [SettingsUISection(TabHotkeys, GroupHotkeysUndo)]
        [SettingsUIKeyboardBinding(StopUndoActionName)]
        public ProxyBinding StopUndoBinding { get; set; }

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        public bool EnableUndoProgressFx { get; set; }

        [SettingsUIHidden]
        public bool UseWhiteGlass { get; set; } = true;

        [SettingsUISection(TabGeneral, GroupGlobalUndo)]
        [SettingsUIButton]
        [SettingsUIConfirmation]
        public bool ReimportLegacySettings
        {
            set
            {
                if (value) LegacySettingsMigrator.Import(m_Mod, this);
            }
        }

        public override void SetDefaults()
        {
            Language = InterfaceLanguage.FollowGame;
            EnableGlobalUndo = true;
            EnableRedo = true;
            CoalesceBrushStrokes = true;
            UndoTrackBuild = true;
            UndoTrackBulldoze = true;
            UndoTrackUpgrade = true;
            UndoTrackZone = true;
            UndoTrackTerrain = true;
            UndoTrackRelocate = true;
            UndoTrackAreaDistrict = true;
            UndoTrackSurfacesAndLots = true;
            UndoTrackRoutes = true;
            UndoTrackRouteStyle = false;
            UndoTrackPoliciesAndNames = false;
            EnableSpatialBuildingBatching = false;
            EnableUndoToast = true;
            EnableHistoryPreviewOverlay = false;
            EnableRestoreDiagnostics = false;
            MaxUndoHistorySteps = GlobalUndoPolicy.DefaultHistoryDepth;
            EnableUndoProgressFx = false;
            UseWhiteGlass = true;
            UndoBuildings = UndoNetworks = UndoAreas = UndoTrees = UndoProps = UndoDecals = true;
        }

        public override void Apply()
        {
            base.Apply();
            Mod.ApplyInterfaceLanguage(this);
        }

        public UndoAssetMask BuildUndoMask()
        {
            UndoAssetMask mask = UndoAssetMask.None;
            if (UndoBuildings) mask |= UndoAssetMask.Buildings;
            if (UndoNetworks) mask |= UndoAssetMask.Networks;
            if (UndoAreas) mask |= UndoAssetMask.Areas;
            if (UndoTrees) mask |= UndoAssetMask.Trees;
            if (UndoProps) mask |= UndoAssetMask.Props;
            if (UndoDecals) mask |= UndoAssetMask.Decals;
            return mask;
        }
    }
}
