using System;
using System.Collections.Generic;
using System.Threading;

namespace APIShared.Audio
{
    /// <summary>Owner-registered replacement voice banks: prepared voice resources per voice situation, addressed by the key
    /// "&lt;ownerGuid&gt;:&lt;bankId&gt;". A troop variant names one in <see cref="APIShared.Units.UnitVariantValues.VoiceBank"/>,
    /// and APIShared then replaces the voices of units marked as that variant automatically.</summary>
    /// <remarks>Registration works from any thread, also before a mission and before the resources are ready; it replaces an
    /// earlier registration of the same key as a whole (copy-on-write, lock-free reads during playback). Do not register from
    /// UnitVoiceEvents callbacks. A line is chosen per original cue: the original's position among the carrier bank's cues of the
    /// same situation, modulo the number of lines registered for that situation. A resource that is not ready, a situation
    /// without lines or an unregistered bank keeps the original voice. Handles must belong to the registering owner; map
    /// resources end with their map, as their handles do.</remarks>
    public static class UnitVoiceBanks
    {
        private static Dictionary<string, Dictionary<UnitVoiceSituation, UnitVoiceResourceHandle[]>> banks =
            new Dictionary<string, Dictionary<UnitVoiceSituation, UnitVoiceResourceHandle[]>>(StringComparer.Ordinal);
        private static readonly object Gate = new object();

        /// <summary>The key a variant's VoiceBank uses for an owner's bank.</summary>
        /// <exception cref="ArgumentException">An empty owner or bank ID, or an owner GUID containing ':'.</exception>
        public static string KeyOf(string ownerGuid, string bankId)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid) || ownerGuid.IndexOf(':') >= 0) throw new ArgumentException("Invalid owner GUID.", nameof(ownerGuid));
            if (string.IsNullOrWhiteSpace(bankId)) throw new ArgumentException("Invalid bank ID.", nameof(bankId));
            return ownerGuid + ":" + bankId;
        }

        /// <summary>Registers or replaces the bank "&lt;ownerGuid&gt;:&lt;bankId&gt;" from its voice lines; lines of one situation
        /// keep their enumeration order. Every line needs a defined situation other than Unknown and a handle of this owner.
        /// Returns false with a reason and changes nothing on invalid input.</summary>
        public static bool TryRegister(string ownerGuid, string bankId, IEnumerable<UnitVoiceBankLine> lines, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid) || ownerGuid.IndexOf(':') >= 0) { reason = "The owner GUID must be set and must not contain ':'."; return false; }
            if (string.IsNullOrWhiteSpace(bankId)) { reason = "A bank ID is required."; return false; }
            if (lines == null) { reason = "Voice lines are required."; return false; }
            if (UnitVoiceEvents.InCallback) { reason = "Register voice banks outside UnitVoiceEvents callbacks."; return false; }
            var grouped = new Dictionary<UnitVoiceSituation, List<UnitVoiceResourceHandle>>();
            foreach (UnitVoiceBankLine line in lines)
            {
                if (line.Situation == UnitVoiceSituation.Unknown || !Enum.IsDefined(typeof(UnitVoiceSituation), line.Situation))
                { reason = "Unknown voice situation: " + line.Situation; return false; }
                if (line.Resource == null || !string.Equals(line.Resource.OwnerGuid, ownerGuid, StringComparison.Ordinal))
                { reason = "Voice lines must be resource handles of the registering owner."; return false; }
                if (!grouped.TryGetValue(line.Situation, out var list)) grouped.Add(line.Situation, list = new List<UnitVoiceResourceHandle>());
                list.Add(line.Resource);
            }
            if (grouped.Count == 0) { reason = "At least one voice line is required."; return false; }
            var copy = new Dictionary<UnitVoiceSituation, UnitVoiceResourceHandle[]>();
            foreach (var row in grouped) copy.Add(row.Key, row.Value.ToArray());
            string key = ownerGuid + ":" + bankId;
            lock (Gate)
            {
                var next = new Dictionary<string, Dictionary<UnitVoiceSituation, UnitVoiceResourceHandle[]>>(banks, StringComparer.Ordinal);
                next[key] = copy;
                Volatile.Write(ref banks, next);
            }
            reason = string.Empty; return true;
        }

        /// <summary>Whether a bank with this key is registered.</summary>
        public static bool IsRegistered(string key) => key != null && Volatile.Read(ref banks).ContainsKey(key);

        internal static UnitVoiceResourceHandle[] Lines(string key, UnitVoiceSituation situation) =>
            key != null && Volatile.Read(ref banks).TryGetValue(key, out var bank) && bank.TryGetValue(situation, out var lines) ? lines : null;
    }

    /// <summary>One line of a <see cref="UnitVoiceBanks"/> bank: a prepared resource spoken for a voice situation.</summary>
    public readonly struct UnitVoiceBankLine
    {
        /// <summary>Creates a line.</summary>
        public UnitVoiceBankLine(UnitVoiceSituation situation, UnitVoiceResourceHandle resource) { Situation = situation; Resource = resource; }
        /// <summary>The situation this line answers (the situation of the original cue file).</summary>
        public UnitVoiceSituation Situation { get; }
        /// <summary>The owner's prepared resource.</summary>
        public UnitVoiceResourceHandle Resource { get; }
    }

    // Pure rules of unit-level voice attribution and of the bank-to-bank cue mapping (no game access).
    internal static class UnitVoiceAttribution
    {
        internal readonly struct Member
        {
            internal Member(int unitId, uint globalId, string owner, string variant)
            { UnitId = unitId; GlobalId = globalId; Owner = owner; Variant = variant; }
            internal int UnitId { get; }
            internal uint GlobalId { get; }
            internal string Owner { get; }
            internal string Variant { get; }
        }

        // Groups the units by troop variant (unmarked units form one group) and returns the index of the lowest unit ID of the group
        // holding a strict majority, or -1 when no group does (mixed selection: no single unit speaks).
        internal static int PickMajority(IReadOnlyList<Member> members)
        {
            if (members == null || members.Count == 0) return -1;
            for (int i = 0; i < members.Count; i++)
            {
                int same = 0, lowest = i;
                for (int j = 0; j < members.Count; j++)
                {
                    if (!SameGroup(members[i], members[j])) continue;
                    same++;
                    if (members[j].UnitId < members[lowest].UnitId) lowest = j;
                }
                if (same * 2 > members.Count) return lowest;
            }
            return -1;
        }

        private static bool SameGroup(Member a, Member b) =>
            string.Equals(a.Owner, b.Owner, StringComparison.Ordinal) && string.Equals(a.Variant, b.Variant, StringComparison.Ordinal);

        // Position of the cue among its bank's cues of the same situation (catalog order), or -1.
        internal static int SituationIndex(IReadOnlyList<UnitVoiceCue> cues, UnitVoiceCue cue)
        {
            if (cue == null || cue.Situation == UnitVoiceSituation.Unknown) return -1;
            int index = 0;
            foreach (UnitVoiceCue other in cues)
            {
                if (!string.Equals(other.VoiceBankKey, cue.VoiceBankKey, StringComparison.Ordinal) || other.Situation != cue.Situation) continue;
                if (ReferenceEquals(other, cue)) return index;
                index++;
            }
            return -1;
        }

        // The routable cue of the target native bank for the same situation and position (modulo its count); null when the target
        // bank is the cue's own bank, has no routable cue of that situation or the cue's situation is unknown.
        internal static UnitVoiceCue MapToBank(IReadOnlyList<UnitVoiceCue> cues, UnitVoiceCue cue, string targetBank, Func<UnitVoiceCue, bool> routable)
        {
            if (cue == null || targetBank == null || string.Equals(cue.VoiceBankKey, targetBank, StringComparison.Ordinal)) return null;
            int index = SituationIndex(cues, cue);
            if (index < 0) return null;
            var targets = new List<UnitVoiceCue>();
            foreach (UnitVoiceCue other in cues)
                if (string.Equals(other.VoiceBankKey, targetBank, StringComparison.Ordinal) && other.Situation == cue.Situation && routable(other))
                    targets.Add(other);
            return targets.Count == 0 ? null : targets[index % targets.Count];
        }

        // The registered line for the cue's situation and position (modulo the line count); null without lines.
        internal static T PickLine<T>(IReadOnlyList<UnitVoiceCue> cues, UnitVoiceCue cue, T[] lines) where T : class
        {
            if (lines == null || lines.Length == 0) return null;
            int index = SituationIndex(cues, cue);
            return index < 0 ? null : lines[index % lines.Length];
        }

        // A variant's VoiceBank value: a native bank key from UnitVoiceCatalog.VoiceBanks or "<ownerGuid>:<bankId>".
        internal static bool ValidBankName(string value, Func<string, bool> nativeBank, out bool custom)
        {
            custom = false;
            if (string.IsNullOrWhiteSpace(value)) return false;
            int at = value.IndexOf(':');
            if (at < 0) return nativeBank(value);
            custom = true;
            return at > 0 && at < value.Length - 1;
        }
    }
}
