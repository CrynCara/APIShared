using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using APIShared.Internal;
using R3;
using SHCDESE.Interop;

namespace APIShared.Buildings
{
    /// <summary>A process-lifetime contribution to the AI building-access exemptions.</summary>
    public sealed class AiBuildingAccessExemptionHandle
    {
        internal AiBuildingAccessSelection Selection = AiBuildingAccessSelection.Empty;
        internal AiBuildingAccessExemptionHandle() { }

        /// <summary>Replaces this owner's complete contribution. Null or an empty collection withdraws it.</summary>
        /// <remarks>Call on the Unity thread. The collection is copied into a mask.
        /// Invalid input retains the prior contribution. Changes are considered at the next world admission.</remarks>
        public bool TrySetTypes(IReadOnlyCollection<eStructs> types, out string reason) =>
            AiBuildingAccessExemptions.TrySetTypes(this, types, out reason);
    }

    /// <summary>Registers building types that AI lords can build and retain without a path to their keep.</summary>
    /// <remarks>Applies to the AI construction-access and inaccessible-building demolition decisions.
    /// Workplace routing, construction costs, geometry and other demolition causes use their own rules.
    /// Vanilla exemptions are accepted as no-ops. Additional types require an audited standalone native record.
    /// Every peer must request the same effective list, which is held for the life of the admitted world.</remarks>
    public static class AiBuildingAccessExemptions
    {
        private static readonly AiBuildingAccessRegistry Registry = new AiBuildingAccessRegistry();
        private static long activeSession;
        private static bool activeExemptions;
        private static IDisposable monitoring;

        /// <summary>Whether the two native hook sites are ready on this process.</summary>
        public static bool IsAvailable => AiBuildingAccessNativeRuntime.IsAvailable;

        /// <summary>Why native activation is unavailable, or an empty string when ready.</summary>
        public static string UnavailableReason => AiBuildingAccessNativeRuntime.UnavailableReason;

        /// <summary>Registers a unique process-lifetime owner and local ID with an initially empty contribution.</summary>
        /// <remarks>Call on the Unity thread. Registration is independent of native readiness.
        /// Owner and registration ID are compared ordinally.</remarks>
        public static bool TryRegister(string ownerGuid, string registrationId,
            out AiBuildingAccessExemptionHandle handle, out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread)
            {
                handle = null;
                reason = "AI building access registrations require the Unity thread.";
                return false;
            }
            return Registry.TryRegister(ownerGuid, registrationId, out handle, out reason);
        }

        internal static bool TrySetTypes(AiBuildingAccessExemptionHandle handle, IReadOnlyCollection<eStructs> types,
            out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread)
            {
                reason = "AI building access contributions require the Unity thread.";
                return false;
            }
            return Registry.TrySetTypes(handle, types, out reason);
        }

        internal static AiBuildingAccessSelection CaptureRequested() => Registry.Requested;

        internal static void SubscribeNativeRecheck()
        {
            if (monitoring != null) return;
            monitoring = MissionEvents.Started.Subscribe(note =>
            {
                object monitor = EngineMonitor.Current;
                if (monitor == null) return;
                bool faulted;
                lock (monitor)
                {
                    if (note.Context.SessionId != activeSession || !activeExemptions) return;
                    faulted = !AiBuildingAccessNativeRuntime.Recheck();
                    if (faulted) activeExemptions = false;
                }
                if (faulted && note.Context.Mode.IsRealMultiplayer)
                    Multiplayer.SimulationAgreement.ReportFault(APISharedPlugin.PluginGuid, "ai-building-access",
                        "hook-overwritten", "An admitted AI building access hook was overwritten.");
            });
        }

        // The native load owner calls these under the engine monitor. An obsolete retirement
        // must never clear a replacement world's policy.
        internal static bool TryArm(long sessionId, AiBuildingAccessSelection selection)
        {
            if (sessionId <= 0 || selection == null) return false;
            if (!AiBuildingAccessNativeRuntime.Publish(selection.Low, selection.High)) return false;
            activeSession = sessionId;
            activeExemptions = selection.Digest != null;
            return true;
        }

        internal static void Retire(long sessionId)
        {
            if (activeSession != sessionId || sessionId == 0) return;
            AiBuildingAccessNativeRuntime.Publish(0, 0);
            activeSession = 0;
            activeExemptions = false;
        }
    }

    internal sealed class AiBuildingAccessRegistry
    {
        private readonly Dictionary<(string Owner, string Id), AiBuildingAccessExemptionHandle> handles =
            new Dictionary<(string Owner, string Id), AiBuildingAccessExemptionHandle>();
        private AiBuildingAccessSelection requested = AiBuildingAccessSelection.Empty;

        internal AiBuildingAccessSelection Requested => System.Threading.Volatile.Read(ref requested);

        internal bool TryRegister(string owner, string id, out AiBuildingAccessExemptionHandle handle, out string reason)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id))
            {
                reason = "A nonempty owner GUID and registration ID are required.";
                return false;
            }
            if (handles.ContainsKey((owner, id)))
            {
                reason = "This owner and registration ID are already registered.";
                return false;
            }
            handle = new AiBuildingAccessExemptionHandle();
            handles.Add((owner, id), handle);
            reason = string.Empty;
            return true;
        }

        internal bool TrySetTypes(AiBuildingAccessExemptionHandle handle, IReadOnlyCollection<eStructs> types,
            out string reason)
        {
            if (!AiBuildingAccessSelection.TryCreate(types, out var selection, out reason)) return false;
            if (selection.Low == handle.Selection.Low && selection.High == handle.Selection.High) return true;

            handle.Selection = selection;
            ulong low = 0;
            ulong high = 0;
            foreach (var registered in handles.Values)
            {
                low |= registered.Selection.Low;
                high |= registered.Selection.High;
            }
            if (low != requested.Low || high != requested.High)
                System.Threading.Volatile.Write(ref requested, AiBuildingAccessSelection.FromMask(low, high));
            return true;
        }
    }

    internal sealed class AiBuildingAccessSelection
    {
        // Canonical 0x2E4FE0 DWORD rows 1 .. STRUCT_MAX-1, hash FBCB9319.
        // Keep this catalog independent of local hook readiness so a peer can report its requested rules.
        internal const ulong VanillaLow = 0xFFFFFF8004000706UL;
        internal const ulong VanillaHigh = 0x00000FFFFFFFFFBFUL;
        internal static readonly AiBuildingAccessSelection Empty = new AiBuildingAccessSelection(0, 0, null);
        internal readonly ulong Low;
        internal readonly ulong High;
        internal readonly string Digest;

        private AiBuildingAccessSelection(ulong low, ulong high, string digest)
        {
            Low = low;
            High = high;
            Digest = digest;
        }

        internal static AiBuildingAccessSelection FromMask(ulong low, ulong high)
        {
            if ((low | high) == 0) return Empty;
            string key = "APIShared.AiBuildingAccess/1:" + low.ToString("x16", CultureInfo.InvariantCulture) +
                high.ToString("x16", CultureInfo.InvariantCulture);
            using (var sha = SHA256.Create())
                return new AiBuildingAccessSelection(low, high,
                    BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes(key))).Replace("-", "").ToLowerInvariant());
        }

        internal static bool TryCreate(IReadOnlyCollection<eStructs> types, out AiBuildingAccessSelection selection,
            out string reason)
        {
            selection = Empty;
            ulong low = 0;
            ulong high = 0;
            if (types != null)
            {
                foreach (eStructs type in types)
                {
                    int row = (int)type;
                    if (row <= (int)eStructs.STRUCT_NULL || row >= (int)eStructs.STRUCT_MAX ||
                        !Enum.IsDefined(typeof(eStructs), type))
                    {
                        reason = "The target is not a native building type: " + type;
                        return false;
                    }
                    ulong bit = 1UL << (row & 63);
                    if (((row < 64 ? VanillaLow : VanillaHigh) & bit) != 0) continue;

                    // The default constructor creates one record for each of these types. Worker
                    // movement still uses the original entrance logic if the caller opts in.
                    if (type != eStructs.STRUCT_STABLES && type != eStructs.STRUCT_WELL &&
                        type != eStructs.STRUCT_INN && type != eStructs.STRUCT_HEALER)
                    {
                        reason = "The type has no audited standalone AI building access exemption: " + type;
                        return false;
                    }
                    if (row < 64) low |= bit;
                    else high |= bit;
                }
            }
            selection = FromMask(low, high);
            reason = string.Empty;
            return true;
        }
    }
}
