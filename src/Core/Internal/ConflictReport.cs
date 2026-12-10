using System;
using System.Collections.Generic;

namespace APIShared.Internal
{
    // The one place where a service reports that two mods wanted the same thing and which one it kept (issue #47). Each
    // combination is logged once per process; a list for players can be fed from here. Call it when the outcome is
    // decided, never on a path that runs per query.
    internal static class ConflictReport
    {
        private static readonly HashSet<string> reported = new HashSet<string>(StringComparer.Ordinal);

        internal static bool Record(string service, string value, string kept, string refused, string handling)
        {
            string line = service + ": " + value + ": " + refused + " conflicts with " + kept + "; " + handling + ".";
            lock (reported) if (!reported.Add(line)) return false;
            try { NativeApiLog.Warning(ApiSharedRuntime.ProcessInstance.Logger, "MOD_CONFLICT: " + line); } catch { }
            return true;
        }
    }
}
