using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace APIShared.Multiplayer
{
    internal static class SimulationAgreementPolicy
    {
        internal const string ResyncCohortKeyPrefix = "APIShared_Serp/resync-data-v1.";
        private const string AiBuildingAccessKeyPrefix = "APIShared_Serp/ai-building-access-v1.";
        private const string VanillaAiBuildingAccessSuffix = ".vanilla";
        internal const string AiBuildingAccessMismatch = "Players reported different AI building access rules.";

        private const string FaultDetailsVersion = "d1";
        private const int MaximumIdentifierLength = 96;
        private const int MaximumFaultDetailsLength = 20 + 3 * MaximumIdentifierLength + 6;

        internal static bool ValidId(string value) => ValidFaultId(value, allowPath: false);

        private static bool ValidFaultId(string value, bool allowPath) =>
            !string.IsNullOrEmpty(value) && value.Length <= MaximumIdentifierLength && value[0] != '/' &&
            value.All(c => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' ||
                c >= '0' && c <= '9' || c == '-' || c == '_' || c == '.' || allowPath && c == '/');

        internal static string EncodeFaultDetails(long epoch, string owner, string feature, string cause)
        {
            if (!ValidId(cause)) return null;
            string ownerId = ValidId(owner) ? owner : "unknown";
            string featureId = ValidFaultId(feature, allowPath: true) ? feature : "unknown";
            return FormattableString.Invariant($"{FaultDetailsVersion}|{epoch}|{ownerId}|{featureId}|{cause}");
        }

        internal static string ReadFaultDetails(long epoch, string data)
        {
            if (data == null || data.Length > MaximumFaultDetailsLength ||
                !data.StartsWith(FaultDetailsVersion + "|", StringComparison.Ordinal))
                return null;
            string[] parts = data.Split('|');
            return parts.Length == 5 && parts[1] == epoch.ToString(CultureInfo.InvariantCulture) &&
                ValidId(parts[2]) && ValidFaultId(parts[3], allowPath: true) && ValidId(parts[4])
                ? $"owner={parts[2]} feature={parts[3]} reasonCode={parts[4]}"
                : null;
        }

        internal static bool IsResyncDigest(string digest) => digest != null && digest.Length == 64 &&
            digest.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');

        internal static string AiBuildingAccessKey(string digest) =>
            digest == null ? null : AiBuildingAccessKeyPrefix + digest;

        internal static string NativeAdmissionFaultIdentity(long epoch, string preparationToken) =>
            epoch > 0 && !string.IsNullOrEmpty(preparationToken)
                ? epoch.ToString(CultureInfo.InvariantCulture) + ":" + preparationToken
                : null;

        internal static bool MatchesNativeAdmissionFault(string data, long epoch, string preparationToken)
        {
            string identity = NativeAdmissionFaultIdentity(epoch, preparationToken);
            return identity != null && string.Equals(data, identity, StringComparison.Ordinal);
        }

        internal static string FirstAdmissionFaultToken(string data)
        {
            if (data == null || !data.StartsWith("1:", StringComparison.Ordinal)) return null;
            string token = data.Substring(2);
            return token.Length == 32 && Guid.TryParseExact(token, "N", out _) ? token : null;
        }

        internal static bool HaveDifferentAiBuildingAccessReports(string local, string remote) =>
            TryParse(local, out var own) && TryParse(remote, out var peer) &&
            FindAiBuildingAccessKey(own) != FindAiBuildingAccessKey(peer);

        internal static bool IsVanillaAiBuildingAccessDecision(string entry) =>
            IsAiBuildingAccess(entry) && entry.EndsWith(VanillaAiBuildingAccessSuffix, StringComparison.Ordinal);

        internal static bool MatchesAiBuildingAccessDecision(string manifest, string decision)
        {
            if (!TryParse(manifest, out var own) || decision == null) return false;
            string key = FindAiBuildingAccessKey(own);
            string requested = decision.Split(';').FirstOrDefault(IsAiBuildingAccess);
            return key == requested || key != null && requested == key + VanillaAiBuildingAccessSuffix;
        }

        internal static bool TryDecide(string local, IEnumerable<string> reports, out string enabled, out string reason)
            => TryDecide(local, reports, out enabled, out reason, out _);

        internal static bool TryDecide(string local, IEnumerable<string> reports, out string enabled,
            out string reason, out bool waiting)
        {
            enabled = "";
            waiting = false;
            reason = "Players reported different simulation capability registrations.";
            if (!TryParse(local, out var own)) return false;
            if (own.Any(pair => IsResyncCohort(pair.Key) && pair.Value != "r1"))
            {
                reason = "The required multiplayer resync data service is unavailable.";
                return false;
            }
            var required = own.Where(pair => pair.Value[0] == 'r').ToArray();
            var states = new List<Dictionary<string, string>>();
            string aiBuildingAccess = FindAiBuildingAccessKey(own);
            bool missing = false;
            foreach (string report in reports)
            {
                if (report == null) { missing = true; continue; }
                if (!TryParse(report, out var state)) return false;
                if (FindAiBuildingAccessKey(state) != aiBuildingAccess)
                {
                    reason = AiBuildingAccessMismatch;
                    return false;
                }
                if (state.Count(pair => pair.Value[0] == 'r') != required.Length ||
                    required.Any(pair => !state.TryGetValue(pair.Key, out string value) || value[0] != 'r'))
                    return false;
                states.Add(state);
            }

            foreach (var pair in required.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                if (!states.Any(state => state[pair.Key] != pair.Value)) continue;
                reason = "Players have different readiness for simulation fix " + pair.Key + ".";
                return false;
            }
            if (missing && (required.Any() || aiBuildingAccess != null))
            {
                waiting = true;
                reason = aiBuildingAccess != null ? "Waiting for all players to report AI building access rules."
                    : "Waiting for all players to report required simulation fixes.";
                return false;
            }
            if (!missing)
            {
                var accepted = own.Where(pair => pair.Value[1] == '1' &&
                    states.All(state => state.TryGetValue(pair.Key, out string value) &&
                        value[0] == pair.Value[0] && value[1] == '1')).Select(pair => pair.Key).ToList();
                // Keep the agreed identity even when a peer cannot apply the rules. A stale
                // local list must not be accepted just because the effective rule was Vanilla.
                if (aiBuildingAccess != null && !accepted.Contains(aiBuildingAccess))
                    accepted.Add(aiBuildingAccess + VanillaAiBuildingAccessSuffix);
                enabled = string.Join(";", accepted.OrderBy(key => key, StringComparer.Ordinal));
            }
            reason = null;
            return true;
        }

        internal static bool Accepts(string manifest, string enabled)
        {
            if (!TryParse(manifest, out var own) || enabled == null) return false;
            var selected = new HashSet<string>(StringComparer.Ordinal);
            if (enabled.Length != 0)
                foreach (string entry in enabled.Split(';'))
                {
                    bool vanillaAccess = IsVanillaAiBuildingAccessDecision(entry);
                    string key = vanillaAccess ? entry.Substring(0, entry.Length - VanillaAiBuildingAccessSuffix.Length) : entry;
                    if (!own.TryGetValue(key, out string state) || !vanillaAccess && state[1] != '1' || !selected.Add(key))
                        return false;
                }
            return own.All(pair => IsResyncCohort(pair.Key) || IsAiBuildingAccess(pair.Key)
                ? selected.Contains(pair.Key)
                : pair.Value[0] != 'r' || (pair.Value[1] == '1') == selected.Contains(pair.Key));
        }

        private static bool IsResyncCohort(string key) =>
            key.StartsWith(ResyncCohortKeyPrefix, StringComparison.Ordinal);

        internal static bool IsAiBuildingAccess(string key) =>
            key.StartsWith(AiBuildingAccessKeyPrefix, StringComparison.Ordinal);

        private static string FindAiBuildingAccessKey(Dictionary<string, string> manifest) =>
            manifest.Keys.FirstOrDefault(IsAiBuildingAccess);

        private static bool TryParse(string manifest, out Dictionary<string, string> entries)
        {
            entries = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(manifest)) return false;
            bool sawAiBuildingAccess = false;
            foreach (string entry in manifest.Split(';'))
            {
                int assignment = entry.IndexOf('=');
                if (assignment <= 0 || entry.Length != assignment + 3 ||
                    (entry[assignment + 1] != 'r' && entry[assignment + 1] != 'o') ||
                    (entry[assignment + 2] != '0' && entry[assignment + 2] != '1') || entries.Count == 33)
                    return false;
                string key = entry.Substring(0, assignment);
                if (entries.ContainsKey(key) || IsResyncCohort(key) &&
                    (entry[assignment + 1] != 'r' || !IsResyncDigest(key.Substring(ResyncCohortKeyPrefix.Length))))
                    return false;
                if (IsAiBuildingAccess(key))
                {
                    if (sawAiBuildingAccess || entry[assignment + 1] != 'o' ||
                        !IsResyncDigest(key.Substring(AiBuildingAccessKeyPrefix.Length))) return false;
                    sawAiBuildingAccess = true;
                }
                entries.Add(key, entry.Substring(assignment + 1));
            }
            return entries.Count != 0 && (entries.Count <= 32 || sawAiBuildingAccess);
        }
    }
}
