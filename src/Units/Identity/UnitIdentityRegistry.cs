using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace APIShared.Units
{
    internal sealed class UnitVariantDefinition
    {
        internal readonly string Owner, Id, Key;
        internal readonly int NativeType;
        internal UnitVariantDefinition(string owner, string id, int nativeType)
        { Owner = owner; Id = id; NativeType = nativeType; Key = KeyFor(owner, id); }
        internal static string KeyFor(string owner, string id) => owner.Length + ":" + owner + id;
    }

    internal struct UnitIdentityProbe
    {
        internal bool Alive;
        // Not dead, but not in the "alive" state either: a recruit changes from peasant to carrier through such states (the native
        // transformation, 0x195D10), and a mark must survive those ticks.
        internal bool Transient;
        internal uint GlobalId;
        internal int NativeType, TransformType;
        internal bool Matches(uint globalId, int carrier, int peasant, out bool pending)
        {
            bool present = (Alive || Transient) && GlobalId == globalId && globalId != 0;
            pending = present && NativeType == peasant && NativeType != carrier && TransformType == carrier;
            return present && (NativeType == carrier || pending);
        }
    }

    internal sealed class UnitIdentityRow
    {
        internal string Owner, Variant;
        internal int NativeType, UnitId;
        internal uint GlobalId;
        internal bool Pending;
        internal UnitIdentitySnapshot Snapshot => new UnitIdentitySnapshot(Owner, Variant, NativeType, UnitId, GlobalId, Pending);
    }

    internal enum UnitIdentityRepairMode : byte
    {
        Active = 0,
        Unreadable = 1,
        TooNew = 2,
        Unregistered = 3
    }

    // Engine-independent identity state. Runtime serializes every write through the real engine monitor;
    // published views are never mutated, so presentation reads take no simulation lock. A single mark, unmark
    // or pending change publishes incrementally (UnitIdentityPublication); binding, restore and broad
    // reconciliation rebuild once.
    // Only marked slots are reconciled. Missing definitions remain dormant reservations and survive saves.
    internal sealed class UnitIdentityRegistry
    {
        internal const int MaximumMarks = 16384, MaximumBytes = 1048576;
        internal const int MaximumRepairBytes = MaximumBytes + MaximumMarks + CatalogDigestBytes;
        private const int CatalogDigestBytes = 32;
        private const int SaveMagic = 0x31444955, RepairMagic = 0x31524955; // UID1 / UIR1
        private readonly Func<int, UnitIdentityProbe> read;
        private readonly Func<object> world;
        private readonly Func<bool> canMutate;
        private readonly Func<long> worldSession;
        private readonly int peasant;
        private readonly Dictionary<string, UnitVariantDefinition> definitions = new Dictionary<string, UnitVariantDefinition>(StringComparer.Ordinal);
        private Dictionary<int, UnitIdentityRow> marks = new Dictionary<int, UnitIdentityRow>();
        private readonly List<int> removed = new List<int>();
        private readonly List<UnitIdentityRow> changedRows = new List<UnitIdentityRow>();
        // Above this many changes in one reconciliation a single rebuild is cheaper than incremental updates.
        private const int IncrementalReconcileLimit = 32;
        private object boundWorld;
        private IReadOnlyList<UnitIdentityRow> stagedRestore;
        private long stagedSession;
        private int encodedBytes = 8;
        private int reservedRows, reservedBytes;
        private long reservationGeneration;
        private UnitIdentityPublication published = UnitIdentityPublication.Empty;
        private static readonly IReadOnlyList<UnitIdentitySnapshot> Empty = Array.AsReadOnly(Array.Empty<UnitIdentitySnapshot>());

        internal UnitIdentityRegistry(Func<int, UnitIdentityProbe> reader, Func<object> currentWorld, Func<bool> mutationContext, int peasantType,
            Func<long> currentWorldSession = null)
        { read = reader; world = currentWorld; canMutate = mutationContext; peasant = peasantType; worldSession = currentWorldSession ?? (() => 0); }
        internal static bool ValidText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 128) return false;
            for (int i = 0; i < text.Length; i++)
            {
                if (!char.IsSurrogate(text[i])) continue;
                if (!char.IsHighSurrogate(text[i]) || i + 1 == text.Length || !char.IsLowSurrogate(text[++i])) return false;
            }
            return true;
        }
        internal bool TryGetDefinition(string owner, string id, out UnitVariantDefinition definition) =>
            definitions.TryGetValue(UnitVariantDefinition.KeyFor(owner, id), out definition);
        internal bool Register(string owner, string id, int type, out UnitVariantDefinition definition, out string reason)
        {
            definition = null;
            if (!ValidText(owner) || !ValidText(id) || type < 0 || type > ushort.MaxValue)
            { reason = "Owner and variant IDs need 1–128 nonblank characters and a native carrier in 0–65535."; return false; }
            string key = UnitVariantDefinition.KeyFor(owner, id);
            if (definitions.ContainsKey(key)) { reason = "This owner already registered the variant ID."; return false; }
            definition = new UnitVariantDefinition(owner, id, type); definitions.Add(key, definition);
            reason = string.Empty; return true;
        }

        internal static bool AllowsMutation(bool holdsMonitor, bool knownWorld, bool multiplayer, bool nativeTick,
            bool authenticatedChore, bool repairInProgress = false) =>
            holdsMonitor && knownWorld && (!multiplayer || authenticatedChore || nativeTick && !repairInProgress);

        internal static bool RepairHasActiveLedger(UnitIdentityRepairMode local, ReadOnlySpan<byte> host)
        {
            if (local == UnitIdentityRepairMode.Active && host.Length >= 8 + CatalogDigestBytes) return true;
            if (local == UnitIdentityRepairMode.Unregistered && host.IsEmpty) return false;
            if ((local == UnitIdentityRepairMode.Unreadable || local == UnitIdentityRepairMode.TooNew) &&
                host.Length == 1 && host[0] == (byte)local) return false;
            throw new InvalidDataException("Peers disagree on whether unit variant identities are available for repair.");
        }

        private bool Admit(out string reason)
        {
            if (!canMutate()) { reason = "The current native world and an authorized engine-monitor context are required."; return false; }
            object current = world();
            if (current == null) { reason = "No confirmed native world is available."; return false; }
            if (!ApplyPrepared()) { reason = "Identity restore belongs to another native load; mutation was refused."; return false; }
            if (!ReferenceEquals(current, world())) { reason = "The native world changed."; return false; }
            if (!ReferenceEquals(current, boundWorld)) BindWorld(current, Array.Empty<UnitIdentityRow>());
            reason = string.Empty; return true;
        }

        internal bool Mark(UnitVariantDefinition definition, int slot, uint globalId, out string reason) =>
            MarkCore(definition, slot, globalId, 0, 0, out reason);

        internal UnitIdentityAcquisitionResult MarkAfter(UnitVariantDefinition definition, UnitIdentityAcquisition acquire, out string reason)
        {
            if (acquire == null) throw new ArgumentNullException(nameof(acquire));
            if (!Admit(out reason)) return UnitIdentityAcquisitionResult.NotInvoked;
            int bytes = RowBytes(definition.Owner, definition.Id);
            if (!HasCapacity(marks.Count + 1, encodedBytes + bytes))
            {
                reason = "The identity row or serialized byte limit would be exceeded.";
                return UnitIdentityAcquisitionResult.NotInvoked;
            }

            // The future native slot is unknown, so reserve the full cost of adding a row.
            // Neither that row nor its reservation is exposed to snapshots or save capture.
            object expectedWorld = boundWorld;
            long generation = reservationGeneration;
            reservedRows++;
            reservedBytes += bytes;
            try
            {
                if (!acquire(out int slot, out uint globalId, out reason)) return UnitIdentityAcquisitionResult.NoVerifiedReceipt;
                if (generation != reservationGeneration || !ReferenceEquals(expectedWorld, world()))
                {
                    reason = "The native world changed during identity acquisition.";
                    return UnitIdentityAcquisitionResult.IdentityRejected;
                }
                return MarkCore(definition, slot, globalId, generation, bytes, out reason)
                    ? UnitIdentityAcquisitionResult.Marked : UnitIdentityAcquisitionResult.IdentityRejected;
            }
            finally
            {
                // Reentrant load or world replacement clears the old budget exactly once.
                if (generation == reservationGeneration)
                {
                    reservedRows--;
                    reservedBytes -= bytes;
                }
            }
        }

        private bool HasCapacity(int rows, int bytes, int credit = 0) =>
            rows + reservedRows - (credit == 0 ? 0 : 1) <= MaximumMarks &&
            bytes + reservedBytes - credit <= MaximumBytes;

        private bool MarkCore(UnitVariantDefinition definition, int slot, uint globalId, long generation, int credit, out string reason)
        {
            if (!Admit(out reason)) return false;
            object current = boundWorld;
            if (credit != 0 && generation != reservationGeneration)
            { reason = "The native world changed during identity acquisition."; return false; }
            if (slot <= 0 || !read(slot).Matches(globalId, definition.NativeType, peasant, out bool pending))
            { reason = "The exact live unit does not have this carrier or a matching pending peasant transformation."; return false; }
            if (!ReferenceEquals(current, world()) || (credit != 0 && generation != reservationGeneration))
            { reason = "The native world changed while verifying the unit."; return false; }
            if (marks.TryGetValue(slot, out var old))
            {
                if (old.GlobalId == globalId)
                {
                    if (old.Owner != definition.Owner || old.Variant != definition.Id || old.NativeType != definition.NativeType)
                    { reason = "Identity conflict: unit belongs to " + old.Owner + "/" + old.Variant + "."; return false; }
                    if (old.Pending != pending) { old.Pending = pending; PublishMark(definition.Key, old, definition.Key); }
                    reason = string.Empty; return true;
                }
            }
            int nextCount = marks.Count + (old == null ? 1 : 0);
            int nextBytes = encodedBytes - (old == null ? 0 : RowBytes(old.Owner, old.Variant)) + RowBytes(definition.Owner, definition.Id);
            if (!HasCapacity(nextCount, nextBytes, credit))
            { reason = "The identity row or serialized byte limit would be exceeded."; return false; }
            // Only now replace a stale slot: a failed budget check preserves the previous state.
            var row = new UnitIdentityRow { Owner = definition.Owner, Variant = definition.Id, NativeType = definition.NativeType,
                UnitId = slot, GlobalId = globalId, Pending = pending };
            string previousKey = old == null ? null : PublishedKey(old);
            marks[slot] = row;
            encodedBytes = nextBytes; PublishMark(definition.Key, row, previousKey); reason = string.Empty; return true;
        }

        internal bool Unmark(UnitVariantDefinition definition, int slot, uint globalId, out string reason)
        {
            if (!Admit(out reason)) return false;
            if (slot <= 0 || globalId == 0) { reason = "A positive slot and nonzero GlobalId are required."; return false; }
            if (!marks.TryGetValue(slot, out var old)) return true;
            if (old.GlobalId != globalId || old.Owner != definition.Owner || old.Variant != definition.Id)
            { reason = "Only this variant's exact mark can be removed."; return false; }
            encodedBytes -= RowBytes(old.Owner, old.Variant); marks.Remove(slot); PublishUnmark(definition.Key, slot); return true;
        }

        // A null owner reads any owner's mark (UnitCatalog); owner-bound clients always pass their own GUID.
        internal bool TryGet(string owner, int slot, uint globalId, out UnitIdentitySnapshot identity)
        {
            identity = default;
            var snapshot = Volatile.Read(ref published);
            object current = world();
            if (current == null || !ReferenceEquals(snapshot.World, current) || globalId == 0 ||
                !snapshot.TryGetMark(slot, out var found) || found.GlobalId != globalId || (owner != null && found.OwnerGuid != owner) ||
                !ReferenceEquals(current, world())) return false;
            identity = found; return true;
        }
        internal bool TryGetLive(string owner, int slot, uint globalId, out UnitIdentitySnapshot identity)
        {
            identity = default;
            if (!ApplyPrepared()) return false;
            object current = world();
            if (current == null || !ReferenceEquals(current, boundWorld) || !TryGet(owner, slot, globalId, out var found) ||
                !read(slot).Matches(globalId, found.NativeType, peasant, out bool pending) || !ReferenceEquals(current, world())) return false;
            identity = new UnitIdentitySnapshot(found.OwnerGuid, found.VariantId, found.NativeType, slot, globalId, pending); return true;
        }
        internal bool IsCurrentWorldReady
        {
            get
            {
                var snapshot = Volatile.Read(ref published);
                object current = world();
                return current != null && ReferenceEquals(snapshot.World, current) && ReferenceEquals(current, world());
            }
        }
        internal IReadOnlyList<UnitIdentitySnapshot> Members(UnitVariantDefinition definition)
        {
            var snapshot = Volatile.Read(ref published);
            object current = world();
            return current != null && ReferenceEquals(snapshot.World, current) && snapshot.TryGetMembers(definition.Key, out var result) &&
                ReferenceEquals(current, world()) ? result : Empty;
        }

        internal void Clear()
        {
            if (marks.Count > 0) { Interlocked.Increment(ref ClearsWithMarks); Interlocked.Add(ref MarksCleared, marks.Count); }
            marks.Clear(); boundWorld = null; stagedRestore = null; stagedSession = 0; encodedBytes = 8;
            ClearReservations();
            Publish();
        }

        private void ClearReservations()
        {
            reservedRows = reservedBytes = 0;
            reservationGeneration++;
        }
        // Archive preparation only stages decoded values. The first admitted mutation after native-world
        // publication applies these too, so an earlier NativeLoaded observer cannot lose a successful mark
        // when the service's own lifecycle observer runs later.
        internal void StageRestore(IReadOnlyList<UnitIdentityRow> restored, long session = 0)
        { stagedRestore = restored; stagedSession = session; }
        internal bool ApplyPrepared()
        {
            object current = world();
            if (current == null) return false;
            if (stagedRestore != null)
            {
                if (stagedSession != worldSession()) return false;
                BindWorld(current, stagedRestore);
            }
            else if (!ReferenceEquals(current, boundWorld)) BindWorld(current, Array.Empty<UnitIdentityRow>());
            return true;
        }
        internal void BindWorld(object current, IReadOnlyList<UnitIdentityRow> restored)
        {
            var next = new Dictionary<int, UnitIdentityRow>();
            int nextBytes = 8;
            foreach (var item in restored)
                if (read(item.UnitId).Matches(item.GlobalId, item.NativeType, peasant, out bool pending))
                {
                    item.Pending = pending; next.Add(item.UnitId, item);
                    nextBytes += RowBytes(item.Owner, item.Variant);
                }
            if (next.Count > MaximumMarks || nextBytes > MaximumBytes) throw new InvalidDataException("Identity restore exceeds its byte or row limit.");
            marks = next; boundWorld = current; stagedRestore = null; stagedSession = 0; encodedBytes = nextBytes;
            ClearReservations();
            Publish();
        }
        /// <summary>Counters for game tests (read by reflection): marks dropped by reconciliation, clears that dropped marks,
        /// world changes seen by reconciliation, and the mark count at the last reconciliation.</summary>
        internal static long ReconcileRemovals, ClearsWithMarks, MarksCleared, WorldChanges, LastMarkCount;
        internal void Reconcile()
        {
            object current = world();
            if (current == null || !ReferenceEquals(current, boundWorld)) { if (boundWorld != null) { Interlocked.Increment(ref WorldChanges); Clear(); } return; }
            LastMarkCount = marks.Count;
            removed.Clear(); changedRows.Clear();
            foreach (var item in marks.Values)
            {
                UnitIdentityProbe probe = read(item.UnitId);
                if (!probe.Matches(item.GlobalId, item.NativeType, peasant, out bool pending)) { removed.Add(item.UnitId); Interlocked.Increment(ref ReconcileRemovals); }
                else if (item.Pending != pending) { item.Pending = pending; changedRows.Add(item); }
            }
            if (removed.Count == 0 && changedRows.Count == 0) return;
            bool incremental = removed.Count + changedRows.Count <= IncrementalReconcileLimit;
            foreach (int slot in removed)
            {
                var old = marks[slot]; encodedBytes -= RowBytes(old.Owner, old.Variant); marks.Remove(slot);
                if (incremental) { string key = PublishedKey(old); if (key != null) PublishUnmark(key, slot); }
            }
            if (!incremental) { changedRows.Clear(); Publish(); return; }
            foreach (var item in changedRows) { string key = PublishedKey(item); if (key != null) PublishMark(key, item, key); }
            changedRows.Clear();
        }
        // Complete rebuild. Only rows of a registered variant with its carrier are visible; others stay dormant.
        private void Publish() => Volatile.Write(ref published, BuildPublication(boundWorld, marks));

        private UnitIdentityPublication BuildPublication(object current, Dictionary<int, UnitIdentityRow> rows)
        {
            var visible = new List<KeyValuePair<string, UnitIdentitySnapshot>>(rows.Count);
            foreach (var item in rows.Values)
            {
                string key = UnitVariantDefinition.KeyFor(item.Owner, item.Variant);
                if (!definitions.TryGetValue(key, out var definition) || definition.NativeType != item.NativeType) continue;
                visible.Add(new KeyValuePair<string, UnitIdentitySnapshot>(key, item.Snapshot));
            }
            return UnitIdentityPublication.Build(current, visible);
        }

        // One visible row added or replaced at its slot. previousKey is the variant key of the row the slot
        // published before, or null. Callers pass a row of a registered definition with its own carrier.
        private void PublishMark(string key, UnitIdentityRow row, string previousKey) =>
            Volatile.Write(ref published, published.With(boundWorld, key, row.Snapshot, previousKey));

        private void PublishUnmark(string key, int slot) =>
            Volatile.Write(ref published, published.Without(boundWorld, key, slot));

        // The variant key under which this exact row is currently published, or null for a dormant row.
        private string PublishedKey(UnitIdentityRow row)
        {
            if (!published.TryGetMark(row.UnitId, out var found) || found.GlobalId != row.GlobalId) return null;
            return UnitVariantDefinition.KeyFor(found.OwnerGuid, found.VariantId);
        }

        // BinaryWriter encodes each UTF-8 string's byte length with a 7-bit prefix.
        // Reservation uses the exact wire cost, including dormant rows, before changing any mark.
        private static int RowBytes(string owner, string variant) => StringBytes(owner) + StringBytes(variant) + 12;
        private static int StringBytes(string value)
        {
            int length = Encoding.UTF8.GetByteCount(value), prefix = 1;
            for (int rest = length; rest >= 128; rest >>= 7) prefix++;
            return length + prefix;
        }

        // Stable text keys and unsigned native IDs, never registration indexes. The bounded complete
        // payload is decoded before a caller can replace live state; malformed loads cannot partly apply.
        internal byte[] Capture()
        {
            object expected = world();
            if (expected == null || !ApplyPrepared()) return null;
            Reconcile();
            if (!ReferenceEquals(expected, world())) return null;
            byte[] bytes = Encode();
            return ReferenceEquals(expected, world()) ? bytes : null;
        }
        internal byte[] CaptureRepair()
        {
            object current = RequireRepairWorld();
            var valid = new List<UnitIdentityRow>(marks.Count);
            foreach (var item in marks.Values)
                if (read(item.UnitId).Matches(item.GlobalId, item.NativeType, peasant, out bool pending))
                    valid.Add(new UnitIdentityRow { Owner = item.Owner, Variant = item.Variant, NativeType = item.NativeType,
                        UnitId = item.UnitId, GlobalId = item.GlobalId, Pending = pending });
            if (!ReferenceEquals(current, world()))
                throw new InvalidOperationException("The unit identity world changed during repair capture.");
            return Encode(valid, CatalogDigest());
        }

        internal PreparedRepair PrepareRepair(byte[] bytes)
        {
            object current = RequireRepairWorld();
            var restored = Decode(bytes, CatalogDigest());
            var next = new Dictionary<int, UnitIdentityRow>(restored.Count);
            int nextBytes = 8;
            foreach (var item in restored)
            {
                if (!read(item.UnitId).Matches(item.GlobalId, item.NativeType, peasant, out bool pending) ||
                    item.Pending != pending)
                    throw new InvalidDataException("A host variant mark does not match the repaired unit at slot " + item.UnitId + ".");
                next.Add(item.UnitId, item);
                nextBytes += RowBytes(item.Owner, item.Variant);
            }
            if (nextBytes > MaximumBytes)
                throw new InvalidDataException("Unit identity repair exceeds the saved byte limit.");
            if (!ReferenceEquals(current, world()))
                throw new InvalidOperationException("The unit identity world changed during repair preparation.");
            return new PreparedRepair(next, nextBytes, BuildPublication(current, next));
        }

        private object RequireRepairWorld()
        {
            object current = world();
            if (current == null || !ReferenceEquals(current, boundWorld) || stagedRestore != null || reservedRows != 0)
                throw new InvalidOperationException("Unit identity repair requires a bound native world with no pending restore or acquisition.");
            return current;
        }

        internal void CommitRepair(PreparedRepair prepared)
        {
            marks = prepared.Marks;
            encodedBytes = prepared.EncodedBytes;
            Volatile.Write(ref published, prepared.Publication);
        }

        internal sealed class PreparedRepair
        {
            internal PreparedRepair(Dictionary<int, UnitIdentityRow> marks, int encodedBytes, UnitIdentityPublication publication)
            { Marks = marks; EncodedBytes = encodedBytes; Publication = publication; }

            internal Dictionary<int, UnitIdentityRow> Marks { get; }
            internal int EncodedBytes { get; }
            internal UnitIdentityPublication Publication { get; }
        }

        private byte[] CatalogDigest()
        {
            var keys = new List<string>(definitions.Keys);
            keys.Sort(StringComparer.Ordinal);
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true)))
            using (var hash = SHA256.Create())
            {
                foreach (string key in keys)
                {
                    writer.Write(key);
                    writer.Write(definitions[key].NativeType);
                }
                writer.Flush();
                return hash.ComputeHash(stream.GetBuffer(), 0, (int)stream.Length);
            }
        }

        internal byte[] Encode() => Encode(new List<UnitIdentityRow>(marks.Values), catalogDigest: null);

        private byte[] Encode(List<UnitIdentityRow> ordered, byte[] catalogDigest)
        {
            ordered.Sort((a, b) => { int c = StringComparer.Ordinal.Compare(a.Owner, b.Owner); if (c != 0) return c;
                c = StringComparer.Ordinal.Compare(a.Variant, b.Variant); return c != 0 ? c : a.UnitId.CompareTo(b.UnitId); });
            bool repair = catalogDigest != null;
            using (var stream = new MemoryStream(encodedBytes + (repair ? CatalogDigestBytes + ordered.Count : 0)))
            using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true)))
            {
                writer.Write(repair ? RepairMagic : SaveMagic);
                writer.Write(ordered.Count);
                if (repair) writer.Write(catalogDigest);
                foreach (var item in ordered)
                {
                    writer.Write(item.Owner); writer.Write(item.Variant); writer.Write(item.NativeType); writer.Write(item.UnitId); writer.Write(item.GlobalId);
                    if (repair) writer.Write(item.Pending);
                }
                writer.Flush();
                if (stream.Length > (repair ? MaximumRepairBytes : MaximumBytes))
                    throw new InvalidDataException("Identity payload exceeds its byte limit.");
                return stream.ToArray();
            }
        }

        internal static IReadOnlyList<UnitIdentityRow> Decode(byte[] bytes) => Decode(bytes, expectedCatalog: null);

        private static IReadOnlyList<UnitIdentityRow> Decode(byte[] bytes, byte[] expectedCatalog)
        {
            bool repair = expectedCatalog != null;
            int prefix = 8 + (repair ? CatalogDigestBytes : 0);
            if (bytes == null || bytes.Length < prefix || bytes.Length > (repair ? MaximumRepairBytes : MaximumBytes))
                throw new InvalidDataException("Invalid identity payload length.");
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream, new UTF8Encoding(false, true)))
            {
                if (reader.ReadInt32() != (repair ? RepairMagic : SaveMagic)) throw new InvalidDataException("Unsupported identity payload.");
                int count = reader.ReadInt32();
                if (count < 0 || count > MaximumMarks || count > (bytes.Length - prefix) / (repair ? 17 : 16))
                    throw new InvalidDataException("Invalid identity count.");
                if (repair && !reader.ReadBytes(CatalogDigestBytes).AsSpan().SequenceEqual(expectedCatalog))
                    throw new InvalidDataException("The host unit variant catalog differs.");
                var rows = new List<UnitIdentityRow>(count); var slots = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    var item = new UnitIdentityRow { Owner = reader.ReadString(), Variant = reader.ReadString(),
                        NativeType = reader.ReadInt32(), UnitId = reader.ReadInt32(), GlobalId = reader.ReadUInt32() };
                    if (!ValidText(item.Owner) || !ValidText(item.Variant) || item.NativeType < 0 || item.NativeType > ushort.MaxValue ||
                        item.UnitId <= 0 || item.GlobalId == 0 || !slots.Add(item.UnitId)) throw new InvalidDataException("Invalid or duplicate identity row.");
                    if (repair)
                    {
                        byte pending = reader.ReadByte();
                        if (pending > 1) throw new InvalidDataException("Invalid pending unit identity value.");
                        item.Pending = pending != 0;
                    }
                    rows.Add(item);
                }
                if (stream.Position != stream.Length) throw new InvalidDataException("Trailing identity data.");
                return rows.AsReadOnly();
            }
        }
    }
}
