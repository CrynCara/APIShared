using System;
using System.Threading;
using APIShared.Audio;
using APIShared.Internal;
using BepInEx.Logging;

namespace APIShared.Units
{
    // Applies UnitVariantValues.VoiceBank: one APIShared UnitVoiceEvents registration (lowest order, so mod callbacks still decide
    // last) replaces the voice of a request whose source names a unit (UnitVoiceSource.UnitId) marked as a variant with a bank.
    // The registration exists only while some variant names a bank, because it raises the voice capture's demand.
    internal static class UnitVariantVoices
    {
        internal const string RegistrationId = "unit-variant-voices";
        /// <summary>Counters for game tests (read by reflection): voices replaced, requests of a variant with a bank but no
        /// matching line/cue, and replacements refused because the owner's resource was not ready.</summary>
        internal static long VariantVoicesApplied, VariantVoicesUnmapped, VariantVoicesNotReady;
        private static readonly object Gate = new object();
        private static UnitVoiceRegistration registration;
        private static ManualLogSource log;
        private static int reportedFailure;

        internal static void Configure(ManualLogSource logger) => log = logger;

        // Called whenever the type rows change: registers on first use, then only toggles activation.
        internal static void Publish(bool any)
        {
            lock (Gate)
            {
                if (registration != null) { registration.SetEnabled(any); return; }
                if (!any) return;
                if (!UnitVoiceEvents.TryRegister(APISharedPlugin.PluginGuid, RegistrationId, Pre, null, out registration, out string reason, int.MinValue))
                {
                    registration = null;
                    if (Interlocked.Exchange(ref reportedFailure, 1) == 0)
                        NativeApiLog.Error(log, "Variant voice banks unavailable: " + reason);
                    return;
                }
                NativeApiLog.Info(log, "Variant voice banks active (UnitVoiceEvents registration " + RegistrationId + ").");
            }
        }

        private static void Pre(UnitVoicePreEventArgs args)
        {
            UnitVoiceSource source = args.Context.Source;
            if (source.VariantOwner == null) return;
            UnitVariantValues row = UnitVariantValuesRuntime.Row(source.VariantOwner, source.VariantId);
            string bank = row?.VoiceBank;
            if (bank == null || !UnitVoiceCatalog.TryGetCue(source.OriginalCueKey, out UnitVoiceCue cue)) return;
            if (bank.IndexOf(':') >= 0)
            {
                UnitVoiceResourceHandle line = UnitVoiceAttribution.PickLine(UnitVoiceCatalog.Cues, cue, UnitVoiceBanks.Lines(bank, cue.Situation));
                if (line == null) { Interlocked.Increment(ref VariantVoicesUnmapped); return; }
                if (args.TryReplaceResource(line)) Interlocked.Increment(ref VariantVoicesApplied);
                else Interlocked.Increment(ref VariantVoicesNotReady);
                return;
            }
            if (string.Equals(bank, cue.VoiceBankKey, StringComparison.Ordinal)) return;
            UnitVoiceCue target = UnitVoiceAttribution.MapToBank(UnitVoiceCatalog.Cues, cue, bank, c => UnitVoiceCatalog.SpeechFolder(c) != null);
            if (target != null && args.TryReplaceVanillaCue(target)) Interlocked.Increment(ref VariantVoicesApplied);
            else Interlocked.Increment(ref VariantVoicesUnmapped);
        }
    }
}
