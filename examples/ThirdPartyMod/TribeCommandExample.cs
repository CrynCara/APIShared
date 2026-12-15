using System;
using APIShared;
using APIShared.Units;

namespace ThirdPartyMod
{
    internal static class TribeCommandExample
    {
        // Register on the Unity thread during plugin startup, using your own stable GUID.
        internal static bool Register(string pluginGuid, Action<string> log, out string reason)
        {
            return TribeCommandEvents.TryRegister(pluginGuid, "observe-target-orders", begin: null,
                returned: null, end: null, acceptedTarget: args =>
                    log("Final target preparation for group " + args.TribeId + " (" + args.AICommand + ")"),
                reason: out reason);
        }

        // Register during LibraryLoaded and retain the handle to control logical activation.
        internal static bool ObserveWaypoints(string pluginGuid, Action<NativeWaypoint> observe,
            out NativeCallRegistration<NativeWaypoint, NativeCommandResult> registration, out string reason)
        {
            if (!NativePlayerCommands.AppendWaypoint.TryRegister(pluginGuid, "observe-waypoint-write",
                    (waypoint, next) => {
                        var result = next.Continue(waypoint);
                        observe(waypoint);
                        return result;
                    }, out registration, out reason)) return false;
            registration.SetEnabled(true);
            return true;
        }
    }
}
