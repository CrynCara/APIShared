using System;
using System.Collections.Generic;
using APIShared.Units;

namespace ThirdPartyMod
{
    // A balance file names other mods' troops ("xcara.sultansbarracks:mamluk", or a bare "mamluk" while only one mod has it).
    // Mods register their variants during startup, after this mod may already have read its file, and a mod may be absent.
    // So: keep every configured name, resolve again whenever UnitCatalog.Count changes, and log each refusal once.
    internal sealed class UnitCatalogExample
    {
        private readonly Dictionary<string, int> configured = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly HashSet<string> reported = new HashSet<string>(StringComparer.Ordinal);
        private readonly Action<string> log;
        private int resolvedAt = -1;

        internal UnitCatalogExample(Action<string> log) { this.log = log; }

        // From the mod's own file. Unresolved names stay here and may resolve on a later call.
        internal void Configure(string name, int value) => configured[name] = value;

        // Call from a read site (e.g. a damage event) with the unit's exact identity.
        internal bool TryGetValue(int unitId, uint globalId, out int value)
        {
            value = 0;
            if (UnitCatalog.Count != resolvedAt) Resolve();
            return UnitCatalog.TryGet(unitId, globalId, out UnitIdentitySnapshot identity) &&
                byKey.TryGetValue(UnitCatalog.KeyOf(identity.OwnerGuid, identity.VariantId), out value);
        }

        private void Resolve()
        {
            resolvedAt = UnitCatalog.Count;
            byKey.Clear();
            foreach (var item in configured)
            {
                if (UnitCatalog.TryResolve(item.Key, out UnitCatalogEntry entry, out string reason)) byKey[entry.Key] = item.Value;
                else if (resolvedAt > 0 && reported.Add(item.Key + "|" + reason)) log(reason); // nothing registered yet: stay quiet
            }
        }
    }
}
