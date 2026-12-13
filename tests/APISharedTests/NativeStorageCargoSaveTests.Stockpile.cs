using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    // #196: a world with stockpile goods and issued cargo goes through the same atomic production
    // save and post-write archive check (NativeStorageProductionSave.VerifyArchive -> MatchesRecord)
    // as every other ordinary capture. That check formerly decoded with reader 3 and would have
    // refused the 4/4 record; it now decodes with the stockpile record version.
    public partial class NativeStorageCargoSaveTests
    {
        private static VersionedSaveWriter CaptureRecordFour(NativeStorageProductionSave frozen)
        {
            Assert.IsTrue(VersionedSaveKnownEntries.TryCreate(new[] { "ledger", "stores" }, out var known, out string reason), reason);
            var writer = new VersionedSaveWriter(known, true, false, "synthetic", NativeStorageState.ProtectedStockpileRecordVersion, 1);
            frozen.Write(writer); writer.Close(); return writer;
        }

        [TestMethod]
        public void StockpileWithIssuedCargoFreezesRecordFourAndPassesThePostWriteCheck()
        {
            NativeStorageState state = State(out var good);
            Assert.IsTrue(state.TryRegisterStockpile(new CustomGoodId("stockpile.owner", "wax"), 48, StockpileMarker.PadVisualCode, out string reason), reason);
            Create(state, good);
            Assert.IsTrue(state.HasCargoHistory);
            var frozen = new NativeStorageProductionSave(state, new object());
            Assert.AreEqual(2, frozen.ReaderVersion, "The stores payload keeps the cargo schema 2.");
            VersionedSaveWriter writer = CaptureRecordFour(frozen);
            Assert.AreEqual(4, writer.RecordVersion); Assert.AreEqual(4, writer.MinimumReaderVersion);
            byte[] record = Record(writer);
            // What the former check (reader 3) would have seen.
            Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.TooNew, VersionedSaveRecordCodec.Decode(record, 3).Status);
            Assert.IsTrue(frozen.MatchesRecord(record), "The post-write check accepts the exact 4/4 record.");
            // A relabeled envelope or another payload is still refused.
            Assert.IsFalse(frozen.MatchesRecord(VersionedSaveRecordCodec.Encode(2, 2, writer.Written)));
            Assert.IsFalse(frozen.MatchesRecord(VersionedSaveRecordCodec.Encode(4, 2, writer.Written)));
            var altered = new System.Collections.Generic.SortedDictionary<string, byte[]>(System.StringComparer.Ordinal);
            foreach (var entry in writer.Written) altered[entry.Key] = (byte[])entry.Value.Clone();
            altered["stores"][altered["stores"].Length - 1] ^= 0xFF;
            Assert.IsFalse(frozen.MatchesRecord(VersionedSaveRecordCodec.Encode(4, 4, altered)), "Different saved stores do not match the frozen pair.");
        }

        [TestMethod]
        public void ProtectedCaptureWithStockpileDataUsesRecordFive()
        {
            NativeStorageState state = State(out var good);
            Assert.IsTrue(state.TryRegisterStockpile(new CustomGoodId("stockpile.owner", "wax"), 48, StockpileMarker.PadVisualCode, out string reason), reason);
            Create(state, good);
            var frozen = new NativeStorageProductionSave(state, new object(), true);
            VersionedSaveWriter writer = CaptureRecordFour(frozen);
            Assert.AreEqual(5, writer.RecordVersion); Assert.AreEqual(5, writer.MinimumReaderVersion);
            byte[] record = Record(writer);
            foreach (int older in new[] { 2, 3, 4 })
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.TooNew, VersionedSaveRecordCodec.Decode(record, older).Status);
            Assert.IsTrue(frozen.MatchesRecord(record));
            Assert.IsFalse(frozen.MatchesRecord(VersionedSaveRecordCodec.Encode(3, 3, writer.Written)), "The section never travels in the older protected container.");
            Assert.IsFalse(frozen.MatchesRecord(VersionedSaveRecordCodec.Encode(4, 4, writer.Written)));
            // Without stockpile goods the protected container is unchanged.
            var plain = new NativeStorageProductionSave(State(out _), new object(), true);
            Assert.AreEqual(3, CaptureRecordFour(plain).RecordVersion);
        }
    }
}
