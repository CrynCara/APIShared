using System;
using System.Collections.Generic;

namespace APIShared.Units
{
    /// <summary>One registered troop variant, as every mod sees it.</summary>
    public readonly struct UnitCatalogEntry
    {
        internal UnitCatalogEntry(string ownerGuid, string variantId, int nativeType)
        { OwnerGuid = ownerGuid; VariantId = variantId; NativeType = nativeType; Key = UnitCatalog.KeyOf(ownerGuid, variantId); }
        /// <summary>Registering plugin GUID.</summary>
        public string OwnerGuid { get; }
        /// <summary>Owner-local variant ID.</summary>
        public string VariantId { get; }
        /// <summary>Existing native carrier type.</summary>
        public int NativeType { get; }
        /// <summary>Canonical key "&lt;OwnerGuid&gt;:&lt;VariantId&gt;" (<see cref="UnitCatalog.KeyOf"/>). Two mods may use the same
        /// VariantId; their keys still differ, and no two registrations share a key.</summary>
        public string Key { get; }
    }

    /// <summary>Read-only, cross-owner view of the shared troop variant registry, for mods that configure other mods' troops
    /// (balance tables, AI files, user interfaces) without a code change per troop.</summary>
    /// <remarks>Registration, marking and unmarking stay owner-bound (<see cref="UnitIdentityClient"/>). Nothing here mutates.
    /// Names in configuration files resolve by <see cref="TryResolve"/>: the full key always works; the bare VariantId works only
    /// while exactly one owner registered it, so a second mod adding the same name never silently takes over a setting.</remarks>
    public static class UnitCatalog
    {
        /// <summary>Separator between owner GUID and variant ID in a key.</summary>
        public const char Separator = ':';

        /// <summary>Builds the canonical text key of a registration: both parts percent-encoded (UTF-8; letters, digits and
        /// <c>-._~</c> stay as they are), joined by <see cref="Separator"/>. Usual IDs keep their plain form
        /// (<c>mod.guid:mamluk</c>); every accepted pair still gets its own key, even with ':' or spaces in it.</summary>
        /// <exception cref="ArgumentException">An ID the registry would refuse.</exception>
        public static string KeyOf(string ownerGuid, string variantId)
        {
            if (!UnitIdentityRegistry.ValidText(ownerGuid))
                throw new ArgumentException("Invalid owner GUID.", nameof(ownerGuid));
            if (!UnitIdentityRegistry.ValidText(variantId))
                throw new ArgumentException("Invalid variant ID.", nameof(variantId));
            return EncodeKeyPart(ownerGuid) + Separator + EncodeKeyPart(variantId);
        }

        private static string EncodeKeyPart(string text)
        {
            const string hex = "0123456789ABCDEF";
            var result = new System.Text.StringBuilder(text.Length);
            foreach (byte value in System.Text.Encoding.UTF8.GetBytes(text))
            {
                if ((value >= 'A' && value <= 'Z') || (value >= 'a' && value <= 'z') ||
                    (value >= '0' && value <= '9') || value == '-' || value == '.' ||
                    value == '_' || value == '~')
                {
                    result.Append((char)value);
                    continue;
                }

                result.Append('%').Append(hex[value >> 4]).Append(hex[value & 15]);
            }
            return result.ToString();
        }

        /// <summary>Exact lookup for code: the registration of this owner and variant ID (both ordinal, untrimmed).</summary>
        public static bool TryFind(string ownerGuid, string variantId, out UnitCatalogEntry entry) =>
            Find(UnitIdentityRuntime.Instance.Catalog, ownerGuid, variantId, out entry);

        internal static bool Find(UnitCatalogEntry[] all, string ownerGuid, string variantId, out UnitCatalogEntry entry)
        {
            foreach (var e in all)
                if (string.Equals(e.OwnerGuid, ownerGuid, StringComparison.Ordinal) && string.Equals(e.VariantId, variantId, StringComparison.Ordinal))
                { entry = e; return true; }
            entry = default; return false;
        }

        /// <summary>Every registration of every owner in registration order. Registrations happen at startup; the list only grows.
        /// Detached and retainable; lock-free.</summary>
        public static IReadOnlyList<UnitCatalogEntry> Entries => Array.AsReadOnly(UnitIdentityRuntime.Instance.Catalog);

        /// <summary>Number of registrations so far; a cheap change marker for caches.</summary>
        public static int Count => UnitIdentityRuntime.Instance.Catalog.Length;

        /// <summary>Resolves a name from a configuration file: the canonical key (<see cref="KeyOf"/>, exact and ordinal), else a
        /// bare VariantId (trimmed, case-insensitive) registered by exactly one owner.</summary>
        /// <remarks>False with a reason naming every candidate key when the bare name is ambiguous, or when nothing matches
        /// (for example the mod is not installed). Bare names are a convenience for people typing a file: persist the full key,
        /// so installing or removing another mod cannot rebind a saved setting. Callers should keep unresolved entries, log the
        /// reason once and resolve again when <see cref="Count"/> changes.</remarks>
        public static bool TryResolve(string name, out UnitCatalogEntry entry, out string reason)
        {
            return Resolve(UnitIdentityRuntime.Instance.Catalog, name, out entry, out reason);
        }

        internal static bool Resolve(UnitCatalogEntry[] all, string name, out UnitCatalogEntry entry, out string reason)
        {
            entry = default;
            if (string.IsNullOrWhiteSpace(name)) { reason = "Empty unit name."; return false; }
            // The exact canonical key comes before any alias processing; a key never needs trimming.
            foreach (var e in all)
                if (string.Equals(e.Key, name, StringComparison.Ordinal)) { entry = e; reason = string.Empty; return true; }
            name = name.Trim();
            foreach (var e in all)
                if (string.Equals(e.Key, name, StringComparison.Ordinal)) { entry = e; reason = string.Empty; return true; }
            List<string> hits = null;
            foreach (var e in all)
                if (string.Equals(e.VariantId, name, StringComparison.OrdinalIgnoreCase))
                { if (hits == null) entry = e; (hits ?? (hits = new List<string>())).Add(e.Key); }
            if (hits == null) { reason = "No installed mod registered the unit '" + name + "'."; return false; }
            if (hits.Count == 1) { reason = string.Empty; return true; }
            entry = default;
            reason = "'" + name + "' is registered by " + hits.Count + " mods; write the full key: " + string.Join(", ", hits) + ".";
            return false;
        }

        /// <summary>A copy of a registered variant's values (type row), or null when its owner set none.</summary>
        public static UnitVariantValues GetValues(UnitCatalogEntry entry) =>
            entry.OwnerGuid == null ? null : UnitVariantValuesRuntime.Get(entry.OwnerGuid, entry.VariantId);

        /// <summary>Published variant of an exact unit, whichever mod marked it. Lock-free presentation read, as
        /// <see cref="UnitIdentityClient.TryGet"/>; pass the GlobalId observed at the caller's own boundary.</summary>
        public static bool TryGet(int unitId, uint globalId, out UnitIdentitySnapshot identity) =>
            UnitIdentityRuntime.Instance.TryGetAny(unitId, globalId, out identity);

        /// <summary>Live variant of an exact unit, whichever mod marked it, while the caller holds the engine monitor;
        /// as <see cref="UnitIdentityClient.TryGetLive"/>. Use for simulation decisions.</summary>
        public static bool TryGetLive(int unitId, uint globalId, out UnitIdentitySnapshot identity) =>
            UnitIdentityRuntime.Instance.TryGetLiveAny(unitId, globalId, out identity);
    }
}
