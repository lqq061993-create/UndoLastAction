using System;
using System.Collections.Generic;
using System.Reflection;

namespace UndoLastAction
{
    internal static class LoadedMods
    {
        private static int s_Next;
        private static bool s_Checked, s_Conflict;

        internal static bool HasConflict
        {
            get
            {
                int now = Environment.TickCount;
                if (!s_Checked || unchecked(now - s_Next) >= 0)
                {
                    s_Checked = true;
                    s_Next = unchecked(now + 10000);
                    s_Conflict = Detect(Names());
                }
                return s_Conflict;
            }
        }

        private static IEnumerable<string> Names()
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                yield return assembly.GetName().Name;
            }
        }

        internal static bool Detect(IEnumerable<string> names)
        {
            int copies = 0;
            foreach (string name in names)
            {
                if (string.Equals(name, "MarqueeDelete", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(name, "UndoLastAction", StringComparison.OrdinalIgnoreCase) && ++copies > 1) return true;
            }
            return false;
        }
    }
}
