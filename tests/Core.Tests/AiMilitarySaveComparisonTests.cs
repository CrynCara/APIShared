using APIShared.Savegames;
using APIShared.Units.AiMilitary;
using APIShared.Units.AiMilitary.Quota;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Core.Tests;

[TestClass]
public sealed class AiMilitarySaveComparisonTests
{
    [TestMethod]
    public void SameQuotaStateWithDifferentFoldHistoriesMatchesWithoutChangingEitherSave()
    {
        byte[] host = MakeRecord(folds: 5);
        byte[] client = MakeRecord(folds: 2);
        byte[] hostBefore = (byte[])host.Clone();
        byte[] clientBefore = (byte[])client.Clone();

        Assert.IsFalse(host.SequenceEqual(client));
        byte[] normalizedHost = AiMilitarySaveComparison.GetComparableBytes(host);
        byte[] normalizedClient = AiMilitarySaveComparison.GetComparableBytes(client);

        CollectionAssert.AreEqual(normalizedHost, normalizedClient);
        CollectionAssert.AreEqual(hostBefore, host);
        CollectionAssert.AreEqual(clientBefore, client);
        Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, VersionedSaveRecordCodec.Decode(normalizedHost, 1).Status);
        Assert.AreSame(normalizedHost, AiMilitarySaveComparison.GetComparableBytes(normalizedHost));
    }

    [TestMethod]
    public void QuotaDifferencesStillCompareUnequal()
    {
        byte[] source = MakeRecord(folds: 3);
        byte[] differentContributions = MakeRecord(folds: 2, extraDefenders: 2);
        byte[] differentPhysicalCount = MakeRecord(folds: 2, physicalDefenders: 8);

        byte[] normalized = AiMilitarySaveComparison.GetComparableBytes(source);
        Assert.IsFalse(normalized.SequenceEqual(AiMilitarySaveComparison.GetComparableBytes(differentContributions)));
        Assert.IsFalse(normalized.SequenceEqual(AiMilitarySaveComparison.GetComparableBytes(differentPhysicalCount)));
    }

    [TestMethod]
    public void UnknownSchemasAndCorruptRecordsKeepTheirOriginalBytes()
    {
        byte[] futureRecord = MakeRecord(folds: 1, recordVersion: 2);
        byte[] futureQuota = MakeRecord(folds: 1, quotaVersion: 2);
        byte[] corrupt = MakeRecord(folds: 1);
        corrupt[^1] ^= 0x80; // Invalidates the record CRC.

        Assert.AreSame(futureRecord, AiMilitarySaveComparison.GetComparableBytes(futureRecord));
        Assert.AreSame(futureQuota, AiMilitarySaveComparison.GetComparableBytes(futureQuota));
        Assert.AreSame(corrupt, AiMilitarySaveComparison.GetComparableBytes(corrupt));
    }

    private static byte[] MakeRecord(int folds, int extraDefenders = 1, int physicalDefenders = 3,
        int recordVersion = 1, int quotaVersion = 1)
    {
        var snapshot = new AiQuotaSnapshot();
        for (int i = 0; i < folds; i++)
            snapshot.BeginFold();
        for (int i = 0; i < extraDefenders; i++)
            snapshot.Count(player: 1, type: 11, role: 1);

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(quotaVersion);
        snapshot.Write(writer);
        for (int player = 0; player < AiQuotaSnapshot.Players; player++)
            for (int column = 0; column < AiQuotaSnapshot.Columns; column++)
                writer.Write(player == 1 && column == AiQuotaSnapshot.Defender ? physicalDefenders : 0);
        writer.Write(4 * sizeof(int));
        writer.Write(1); // Engineering version with empty builds, products and candidates.
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);

        return VersionedSaveRecordCodec.Encode(recordVersion, 1, new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["additional"] = new byte[] { 1, 0, 0, 0, 0, 0, 0, 0 },
            ["orders"] = new byte[] { 0x41, 0x49, 0x4F, 0x31, 0, 0, 0, 0 },
            ["quota"] = stream.ToArray(),
            ["units"] = new byte[] { 1, 0, 0, 0, 0, 0, 0, 0 }
        });
    }
}
