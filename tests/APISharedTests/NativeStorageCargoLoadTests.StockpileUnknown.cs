using System;
using System.Collections.Generic;
using APIShared.Economy;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    // #196, third check: a 4/4 stockpile record that carries an entry this build does not know keeps
    // that entry intact on a successful re-save, and a capture that would fall back to an older schema
    // while the entry is retained is refused instead of silently dropping it.
    public sealed partial class NativeStorageCargoLoadTests
    {
        private sealed class VersionedHarness
        {
            internal readonly NativeStoragePreparedLoad Prepared = new NativeStoragePreparedLoad();
            internal readonly VersionedSaveDataRegistry Registry;
            internal Func<VersionedSaveContext, byte[]> Save;
            internal Action<byte[]> Load;
            internal VersionedHarness(IReadOnlyList<NativeStorageGoodRegistration> definitions, SortedDictionary<string, byte[]> capture,
                int recordVersion, int minimumReader)
            {
                Registry = new VersionedSaveDataRegistry((id, save, load) => { Save = save; Load = load; return true; }, _ => { }, _ => { });
                var registration = new VersionedSaveDataRegistration("stockpile.test", "stockpile-unknown", NativeStorageState.StockpileRecordVersion, 1,
                    new[] { "ledger", "stores" },
                    writer =>
                    {
                        writer.UseVersion(recordVersion, minimumReader);
                        writer.Write("ledger", capture["ledger"]); writer.Write("stores", capture["stores"]);
                        return true;
                    }, _ => { })
                { Scope = VersionedSaveScope.SaveGamesAndMaps, Prepared = load => Prepared.Prepare(definitions, load) };
                Assert.IsTrue(Registry.TryRegister(registration, out _, out string reason), reason);
            }
            internal void Read(byte[] record)
            {
                Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "stockpile.sav");
                Load(record);
                Registry.PrepareLoad(); Registry.EndLoad();
            }
            internal byte[] SaveCurrent() => Save(new VersionedSaveContext(true, false, "stockpile.sav"));
        }

        private static readonly byte[] FutureEntry = { 7, 7, 7, 1, 2, 3 };

        private static byte[] RecordFourWithUnknownEntry(NativeStorageState state)
        {
            var entries = Entries(state);
            entries["future.extension"] = FutureEntry;
            return VersionedSaveRecordCodec.Encode(4, 4, entries);
        }

        [TestMethod]
        public void RecordFourKeepsAnUnknownEntryOnASuccessfulResave()
        {
            var state = StockpileState();
            byte[] original = RecordFourWithUnknownEntry(state);
            var harness = new VersionedHarness(state.GetRegistrations(), Entries(state), 4, 4);
            harness.Read(original);
            Assert.IsFalse(harness.Prepared.Blocked, harness.Prepared.Reason);
            byte[] saved = harness.SaveCurrent();
            var decoded = VersionedSaveRecordCodec.Decode(saved, 4);
            Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, decoded.Status, decoded.Detail);
            Assert.AreEqual(4, decoded.RecordVersion); Assert.AreEqual(4, decoded.MinimumReaderVersion);
            Assert.IsTrue(decoded.Entries.TryGet("future.extension", out byte[] kept), "The unknown entry is written back.");
            CollectionAssert.AreEqual(FutureEntry, kept);
        }

        [TestMethod]
        [DataRow(2, 2)]
        [DataRow(1, 1)]
        public void OlderSchemaCaptureWithARetainedUnknownEntryIsRefusedAndKeepsTheRecord(int recordVersion, int minimumReader)
        {
            var state = StockpileState();
            byte[] original = RecordFourWithUnknownEntry(state);
            var harness = new VersionedHarness(state.GetRegistrations(), Entries(state), recordVersion, minimumReader);
            harness.Read(original);
            Assert.IsFalse(harness.Prepared.Blocked, harness.Prepared.Reason);
            byte[] saved = harness.SaveCurrent();
            // Either the replacement is refused and the loaded bytes stay, or nothing is written; the unknown
            // entry is never dropped by an older-schema record.
            if (saved != null)
            {
                var decoded = VersionedSaveRecordCodec.Decode(saved, 4);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, decoded.Status, decoded.Detail);
                Assert.AreEqual(4, decoded.RecordVersion, "No older-schema record replaces the 4/4 record.");
                Assert.IsTrue(decoded.Entries.TryGet("future.extension", out byte[] kept));
                CollectionAssert.AreEqual(FutureEntry, kept);
            }
        }
    }
}
