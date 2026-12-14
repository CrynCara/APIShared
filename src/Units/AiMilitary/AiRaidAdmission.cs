using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using APIShared.Multiplayer;
using APIShared.Units.AiMilitary.Native;
using BepInEx.Logging;
using SHCDESE.Interop;

namespace APIShared.Units.AiMilitary
{
    /// <summary>Audited native raid profiles for additional troop types.</summary>
    public enum AiRaidProfile
    {
        /// <summary>The ordinary melee building-attack group used by swordsmen.</summary>
        Melee = 1
    }

    /// <summary>Registers additional native AI raid classifications. A mission uses a fixed set of
    /// rules. Existing group membership and the lord's recruitment configuration are preserved.</summary>
    public static class AiRaidAdmission
    {
        private sealed class Registration
        {
            internal string Owner, Id;
            internal Func<bool> Enabled;
            internal int FaultReported;
        }

        private static readonly object Gate = new object();
        private static Registration[] registrations = Array.Empty<Registration>();
        private static ManualLogSource logger;
        private static bool available;
        private static int liveFailureReported;
        private static long localSession;
        private static bool localAdmission, multiplayerAdmission;

        /// <summary>Registers an owner-local rule on the Unity thread. The predicate must be
        /// side-effect free and safe on the lobby or mission-initialization caller. Exceptions
        /// disable that contribution. Registration can precede native capability publication.</summary>
        public static bool TryRegister(string ownerGuid, string registrationId, eChimps unitType,
            AiRaidProfile profile, Func<bool> isEnabled, out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread || string.IsNullOrWhiteSpace(ownerGuid) ||
                string.IsNullOrWhiteSpace(registrationId) || isEnabled == null)
            {
                reason = "Raid registration requires the Unity thread, owner, ID and an activation predicate.";
                return false;
            }
            if (unitType != eChimps.CHIMP_TYPE_TUNNELER || profile != AiRaidProfile.Melee)
            {
                reason = "This unit type and raid profile have no audited native execution contract.";
                return false;
            }
            lock (Gate)
            {
                var existing = registrations;
                foreach (var rule in existing)
                    if (rule.Owner == ownerGuid && rule.Id == registrationId)
                    {
                        reason = "This owner already registered the ID.";
                        return false;
                    }
                var next = new Registration[existing.Length + 1];
                Array.Copy(existing, next, existing.Length);
                next[existing.Length] = new Registration { Owner = ownerGuid, Id = registrationId, Enabled = isEnabled };
                Volatile.Write(ref registrations, next);
            }
            reason = string.Empty;
            return true;
        }

        /// <summary>Withdraws a rule owned by the caller on the Unity thread. This changes subsequent
        /// mission admissions and leaves the current mission's effective rules and troops intact.</summary>
        public static bool TryUnregister(string ownerGuid, string registrationId)
        {
            if (!UnityMainThreadDispatch.IsMainThread) return false;
            lock (Gate)
            {
                var existing = registrations;
                for (int index = 0; index < existing.Length; index++)
                {
                    if (existing[index].Owner != ownerGuid || existing[index].Id != registrationId) continue;
                    var next = new Registration[existing.Length - 1];
                    Array.Copy(existing, next, index);
                    Array.Copy(existing, index + 1, next, index, next.Length - index);
                    Volatile.Write(ref registrations, next);
                    return true;
                }
            }
            return false;
        }

        internal static bool AllowsAdditionalType(eChimps type) =>
            type == eChimps.CHIMP_TYPE_TUNNELER && AiRaidAdmissionNative.IsActive;

        internal static void RegisterAgreement(ManualLogSource log)
        {
            logger = log;
            // The manifest requires identical keys even for optional entries. The key belongs
            // to the audited combination, regardless of which mods request it on each peer.
            SimulationAgreement.Register(APISharedPlugin.PluginGuid, "raid-tunneler-melee-v1",
                required: false, isReady: IsRequested, apply: enabled =>
                {
                    multiplayerAdmission = enabled;
                    Publish();
                }, readyOnRestart: IsAvailable);
        }

        internal static void BindLifecycle()
        {
            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out var lifecycle, out var diagnostic) ||
                !lifecycle.TryRegisterObserver("ai-raid-admission", null, Ended, Initializing, out diagnostic))
                throw new InvalidOperationException("AI raid admission lifecycle unavailable: " + diagnostic.Reason);
            Volatile.Write(ref available, true);
        }

        private static bool IsRequested()
        {
            if (!IsAvailable()) return false;
            return EvaluateRequests();
        }

        private static bool IsAvailable()
        {
            if (!Volatile.Read(ref available)) return false;
            if (AiRaidAdmissionNative.HasLiveEntries) return true;
            if (Interlocked.Exchange(ref liveFailureReported, 1) == 0)
                NativeApiLog.Error(logger, "AI raid admission disabled because a live native hook span changed.");
            return false;
        }

        private static bool EvaluateRequests()
        {
            bool requested = false;
            foreach (var rule in Volatile.Read(ref registrations))
            {
                try { requested |= rule.Enabled(); }
                catch (Exception error)
                {
                    if (Interlocked.Exchange(ref rule.FaultReported, 1) == 0)
                        NativeApiLog.Error(logger, "AI raid registration " + rule.Owner + "/" + rule.Id + " failed: " + error);
                }
            }
            return requested;
        }

        private static void Initializing(MissionLifecycleNotification notification)
        {
            if (notification.IsBeforeInitialization) AiRaidAdmissionNative.ClearVariantState();
            if (!notification.IsBeforeInitialization || notification.Context.Mode.IsRealMultiplayer ||
                notification.Context.SessionId == localSession) return;
            localSession = notification.Context.SessionId;
            localAdmission = IsRequested();
            Publish();
        }

        private static void Ended(MissionLifecycleNotification notification)
        {
            AiRaidAdmissionNative.ClearVariantState();
            if (notification.Context.SessionId != localSession) return;
            localSession = 0;
            localAdmission = false;
            Publish();
        }

        private static void Publish() => AiRaidAdmissionNative.SetActive(localAdmission || multiplayerAdmission);
    }
}
