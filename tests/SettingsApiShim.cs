using System;
using System.Collections.Generic;

namespace Game.Modding
{
    public interface IMod { }
}

namespace Game.Input
{
    public enum ActionType { Button }
    public enum BindingKeyboard { Z, Y }
    public sealed class ProxyBinding
    {
        public string action;
        public string path;
        public int modifiers;
        public ProxyBinding Copy() => (ProxyBinding)MemberwiseClone();
    }

    public sealed class ProxyAction
    {
        public readonly ProxyBinding[] bindings;
        public bool shouldBeEnabled;
        public ProxyAction(ProxyBinding binding) => bindings = new[] { binding };
        public bool WasPressedThisFrame() => false;
    }

    public sealed class InputManager
    {
        public static InputManager instance = new InputManager();
        public bool hasInputFieldFocus;
        internal readonly Dictionary<string, ProxyAction> Actions = new Dictionary<string, ProxyAction>();

        public void SetBinding(ProxyBinding binding, out ProxyBinding applied)
        {
            if (!Actions.TryGetValue(binding.action, out ProxyAction action))
                throw new InvalidOperationException("The binding does not point to a registered action.");
            action.bindings[0] = applied = binding;
        }
    }
}

namespace Game.Settings
{
    using Game.Input;
    using Game.Modding;

    public class ModSetting
    {
        public ModSetting(IMod mod) { }
        public virtual void Apply() { }
        public virtual void SetDefaults() { }
        public ProxyAction GetAction(string name) =>
            InputManager.instance.Actions.TryGetValue(name, out var action) ? action : null;
        public string GetSettingsLocaleID() => "settings";
        public string GetBindingMapLocaleID() => "bindings";
        public string GetOptionTabLocaleID(string key) => "tab:" + key;
        public string GetOptionGroupLocaleID(string key) => "group:" + key;
        public string GetOptionLabelLocaleID(string key) => "label:" + key;
        public string GetOptionDescLocaleID(string key) => "description:" + key;
        public string GetOptionWarningLocaleID(string key) => "warning:" + key;
        public string GetBindingKeyLocaleID(string key) => "binding:" + key;
        public string GetEnumValueLocaleID<T>(T value) => "enum:" + value;
        public void ApplyAndSave() => Apply();
    }

    public sealed class SettingsUITabOrderAttribute : Attribute { public SettingsUITabOrderAttribute(params string[] tabs) { } }
    public sealed class SettingsUIGroupOrderAttribute : Attribute { public SettingsUIGroupOrderAttribute(params string[] groups) { } }
    public sealed class SettingsUIShowGroupNameAttribute : Attribute { public SettingsUIShowGroupNameAttribute(params string[] groups) { } }
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class SettingsUIKeyboardActionAttribute : Attribute
    {
        public SettingsUIKeyboardActionAttribute(string name, ActionType kind, bool canBeEmpty) { }
    }
    public sealed class SettingsUIKeyboardBindingAttribute : Attribute
    {
        public SettingsUIKeyboardBindingAttribute(BindingKeyboard key, string name, bool ctrl) { }
        public SettingsUIKeyboardBindingAttribute(string name) { }
    }
    public sealed class SettingsUIButtonAttribute : Attribute { }
    public sealed class SettingsUIConfirmationAttribute : Attribute { }
    public sealed class SettingsUIHiddenAttribute : Attribute { }
    public sealed class SettingsUISectionAttribute : Attribute { public SettingsUISectionAttribute(string tab, string group) { } }
    public sealed class SettingsUISliderAttribute : Attribute
    {
        public float min { get; set; }
        public float max { get; set; }
        public float step { get; set; }
    }
}

namespace Colossal.IO.AssetDatabase
{
    public sealed class FileLocationAttribute : Attribute { public FileLocationAttribute(string name) { } }
    public sealed class AssetDatabase
    {
        public static readonly AssetDatabase global = new AssetDatabase();
        internal Action<string, object, object> OnLoad;
        public void LoadSettings(string name, object settings, object defaults) => OnLoad?.Invoke(name, settings, defaults);
    }
}

namespace UndoLastAction
{
    internal static partial class Mod
    {
        internal static Settings Settings { get; set; }
        internal static void ApplyInterfaceLanguage(Settings settings) { }
    }
}

namespace Colossal
{
    public interface IDictionaryEntryError { }

    public interface IDictionarySource
    {
        IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts);
        void Unload();
    }
}
