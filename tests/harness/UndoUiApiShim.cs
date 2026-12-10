using System;
using System.Collections.Generic;

namespace Colossal.UI.Binding
{
    public interface ITestBinding
    {
        string Key { get; }
    }

    public sealed class ValueBinding<T> : ITestBinding
    {
        public string Key { get; }
        public T Value { get; private set; }

        public ValueBinding(string group, string key, T value)
        {
            Key = key;
            Value = value;
        }

        public void Update(T value) => Value = value;
    }

    public sealed class TriggerBinding : ITestBinding
    {
        public string Key { get; }
        public Action Invoke { get; }
        public TriggerBinding(string group, string key, Action action)
        {
            Key = key;
            Invoke = action;
        }
    }

    public sealed class TriggerBinding<T> : ITestBinding
    {
        public string Key { get; }
        public Action<T> Invoke { get; }
        public TriggerBinding(string group, string key, Action<T> action)
        {
            Key = key;
            Invoke = action;
        }
    }

    public sealed class TriggerBinding<T, U> : ITestBinding
    {
        public string Key { get; }
        public TriggerBinding(string group, string key, Action<T, U> action) => Key = key;
    }
}

namespace Game.UI
{
    using Colossal.UI.Binding;
    using Unity.Entities;

    public abstract class UISystemBase : GameSystemBase
    {
        internal readonly Dictionary<string, ITestBinding> Bindings = new Dictionary<string, ITestBinding>();
        protected void AddBinding(ITestBinding binding) => Bindings.Add(binding.Key, binding);
        internal T Value<T>(string key) => ((ValueBinding<T>)Bindings[key]).Value;
    }

    public sealed class NameSystem
    {
        private readonly Dictionary<Entity, string> m_CustomNames = new Dictionary<Entity, string>();

        public bool TryGetCustomName(Entity entity, out string customName)
        {
            if (m_CustomNames.TryGetValue(entity, out string found) && !string.IsNullOrEmpty(found))
            {
                customName = found;
                return true;
            }
            customName = string.Empty;
            return false;
        }

        public void SetCustomName(Entity entity, string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                m_CustomNames.Remove(entity);
            }
            else
            {
                m_CustomNames[entity] = name;
            }
        }
    }
}

namespace Game.City
{
    public sealed class CityConfigurationSystem
    {
        public bool leftHandTraffic;
    }
}

namespace UnityEngine
{
    public static class Application
    {
        public static bool isFocused = true;
    }
}

namespace UndoLastAction
{
    internal static partial class Mod
    {
        internal static bool RuntimeActive = true;
        internal static UndoReplaySystem Replay;
        internal static Func<string, string> TestLocalizedEntryResolver;

        internal static string ResolveLocalizedEntry(string entryId)
        {
            return TestLocalizedEntryResolver?.Invoke(entryId);
        }
    }
}
