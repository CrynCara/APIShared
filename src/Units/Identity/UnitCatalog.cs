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
        /// <summary>Unique key "&lt;OwnerGuid&gt;:&lt;VariantId&gt;". Two mods may use the same VariantId; their keys still differ.</summary>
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

        /// <summary>Builds the key of a registration.</summary>
        public static string KeyOf(string ownerGuid, string variantId) => ownerGuid + Separator + variantId;

        /// <summary>Every registration of every owner in registration order. Registrations happen at startup; the list only grows.
        /// Detached and retainable; lock-free.</summary>
        public static IReadOnlyList<UnitCatalogEntry> Entries => Array.AsReadOnly(UnitIdentityRuntime.Instance.Catalog);

        /// <summary>Number of registrations so far; a cheap change marker for caches.</summary>
        public static int Count => UnitIdentityRuntime.Instance.Catalog.Length;

        /// <summary>Resolves a name from a configuration file: a full key (exact, ordinal), else a bare VariantId (case-insensitive)
        /// registered by exactly one owner.</summary>
        /// <remarks>False with a reason naming every candidate key when the bare name is ambiguous, or when nothing matches
        /// (for example the mod is not installed). Callers should keep such entries and log the reason once.</remarks>
        public static bool TryResolve(string name, out UnitCatalogEntry entry, out string reason)
        {
            return Resolve(UnitIdentityRuntime.Instance.Catalog, name, out entry, out reason);
        }

        internal static bool Resolve(UnitCatalogEntry[] all, string name, out UnitCatalogEntry entry, out string reason)
        {
            entry = default;
            if (string.IsNullOrWhiteSpace(name)) { reason = "Empty unit name."; return false; }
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
