using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using APIShared.Multiplayer;

namespace APIShared.Buildings
{
    public static partial class HumanConstructionCosts
    {
        private const int MaximumRepairBytes = 16 * 1024 * 1024;
        private const int MaximumLedgerChunks =
            (HumanConstructionLedger.MaximumReceipts + HumanConstructionLedger.ChunkSize - 1) / HumanConstructionLedger.ChunkSize;
        private const byte ActiveCharges = 1, UnwritableArchive = 2;
        private static HumanConstructionLedger[] repairedLedgers = Array.Empty<HumanConstructionLedger>();

        internal static HumanConstructionLedger GetLedger(HumanConstructionCostRegistration registration)
        {
            // Registrations append on the Unity thread. A registration created
            // after Prepare has an empty ledger and remains available after Commit.
            var published = Volatile.Read(ref repairedLedgers);
            return registration.LedgerIndex < published.Length ? published[registration.LedgerIndex] : registration.InitialLedger;
        }

        internal static void RegisterResync()
        {
            if (!MultiplayerResyncData.TryRegister<HumanConstructionLedger[]>(APISharedPlugin.PluginGuid,
                "human-construction-payments", 1, MaximumRepairBytes, CaptureRepair, PrepareRepair, CommitRepair, out string reason))
                throw new InvalidOperationException("Human construction payment repair unavailable: " + reason);
        }

        private static byte[] CaptureRepair()
        {
            lock (Gate)
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                var canonical = (HumanConstructionCostRegistration[])registrations.Clone();
                Array.Sort(canonical, (left, right) =>
                {
                    int owner = string.CompareOrdinal(left.OwnerGuid, right.OwnerGuid);
                    return owner != 0 ? owner : string.CompareOrdinal(left.RegistrationId, right.RegistrationId);
                });
                writer.Write(canonical.Length);
                foreach (var registration in canonical)
                {
                    writer.Write(registration.OwnerGuid);
                    writer.Write(registration.RegistrationId);
                    writer.Write(ChargeState(registration));
                    var chunks = registration.Ledger.Encode(identityValidator);
                    writer.Write(chunks.Count);
                    foreach (var chunk in chunks)
                    {
                        if (stream.Length + sizeof(int) + chunk.Length > MaximumRepairBytes)
                            throw new InvalidDataException("Construction payment repair exceeds its transfer limit.");
                        writer.Write(chunk.Length);
                        writer.Write(chunk);
                    }
                }
                return stream.ToArray();
            }
        }

        private static HumanConstructionLedger[] PrepareRepair(ReadOnlyMemory<byte> data)
        {
            lock (Gate)
            using (var stream = new MemoryStream(data.ToArray(), writable: false))
            using (var reader = new BinaryReader(stream))
            {
                if (data.Length < sizeof(int)) throw new InvalidDataException("Missing construction payment repair count.");
                int registrationCount = reader.ReadInt32();
                // Every row has at least two length prefixes, flags and a chunk count.
                if (registrationCount < 0 || registrationCount > (stream.Length - stream.Position) / 7)
                    throw new InvalidDataException("Invalid construction payment repair registration count.");
                var localOwners = new Dictionary<(string Owner, string Id), HumanConstructionCostRegistration>();
                var replacement = new HumanConstructionLedger[registrations.Length];
                foreach (var registration in registrations)
                    localOwners.Add((registration.OwnerGuid, registration.RegistrationId), registration);
                var seen = new HashSet<(string Owner, string Id)>();
                for (int i = 0; i < registrationCount; i++)
                {
                    var key = (Owner: reader.ReadString(), Id: reader.ReadString());
                    if (string.IsNullOrWhiteSpace(key.Owner) || string.IsNullOrWhiteSpace(key.Id) ||
                        key.Owner.Length > 128 || key.Id.Length > 128 || !seen.Add(key))
                        throw new InvalidDataException("Invalid construction payment repair registration identity.");
                    byte state = reader.ReadByte();
                    if (state > (ActiveCharges | UnwritableArchive) || state == UnwritableArchive)
                        throw new InvalidDataException("Invalid construction payment repair charge state.");

                    int count = reader.ReadInt32();
                    if (count < 0 || count > MaximumLedgerChunks)
                        throw new InvalidDataException("Invalid construction payment repair chunk count.");
                    if (!localOwners.TryGetValue(key, out var registration))
                    {
                        if (state != 0 || count != 0)
                            throw new InvalidDataException("Missing construction payment registration " + key.Owner + "/" + key.Id + ".");
                        continue;
                    }
                    if (state != ChargeState(registration))
                        throw new InvalidDataException("Construction payment charge eligibility differs for " + key.Owner + "/" + key.Id + ".");
                    var chunks = new byte[count][];
                    for (int chunk = 0; chunk < count; chunk++)
                    {
                        int length = reader.ReadInt32();
                        if (length < sizeof(int) || length > HumanConstructionLedger.MaximumChunkBytes || length > stream.Length - stream.Position)
                            throw new InvalidDataException("Invalid construction payment repair chunk length.");
                        chunks[chunk] = reader.ReadBytes(length);
                    }
                    var ledger = new HumanConstructionLedger();
                    ledger.Restore(chunks);
                    // The host captured matching owners only. Filtering on this peer
                    // would silently publish different refundable amounts after repair.
                    if (!ledger.OwnersMatch(identityValidator))
                        throw new InvalidDataException("Construction payment owner or object identity differs in the repaired world.");
                    replacement[registration.LedgerIndex] = ledger;
                }
                if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected construction payment repair bytes.");
                foreach (var registration in registrations)
                {
                    if (replacement[registration.LedgerIndex] != null) continue;
                    if (ChargeState(registration) != 0 || registration.Ledger.HasPayableReceipt(identityValidator))
                        throw new InvalidDataException("Host has no construction payment registration " +
                            registration.OwnerGuid + "/" + registration.RegistrationId + ".");
                    replacement[registration.LedgerIndex] = new HumanConstructionLedger();
                }
                return replacement;
            }
        }

        private static byte ChargeState(HumanConstructionCostRegistration registration) =>
            !registration.Active || !registration.HasCosts ? (byte)0 :
                registration.ArchiveWritable ? ActiveCharges : (byte)(ActiveCharges | UnwritableArchive);

        private static void CommitRepair(HumanConstructionLedger[] replacement) => Volatile.Write(ref repairedLedgers, replacement);
    }
}
