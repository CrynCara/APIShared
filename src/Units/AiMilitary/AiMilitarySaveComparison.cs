using System;
using System.IO;
using System.Linq;
using APIShared.Savegames;
using APIShared.Units.AiMilitary.Quota;

namespace APIShared.Units.AiMilitary
{
    internal static class AiMilitarySaveComparison
    {
        internal const string RecordId = "APIShared_AiMilitary";

        // The fold serial number exists in the version-1 archive for compatibility.
        // Only the presence flag and count vector can affect recruitment decisions.
        // Leave the archive bytes intact and canonicalize only the comparison input.
        internal static byte[] GetComparableBytes(byte[] stored)
        {
            const int recordVersion = 1;
            var decoded = VersionedSaveRecordCodec.Decode(stored, recordVersion);
            if (decoded.Status != VersionedSaveRecordCodec.DecodeStatus.Valid ||
                decoded.RecordVersion != recordVersion || decoded.MinimumReaderVersion != recordVersion ||
                !decoded.Entries.Contains("units") || !decoded.Entries.Contains("additional") ||
                !decoded.Entries.Contains("orders") || !decoded.Entries.TryGet("quota", out byte[] quota))
                return stored;

            const int foldOffset = sizeof(int) + sizeof(byte);
            const int quotaVectorBytes = AiQuotaSnapshot.Players * AiQuotaSnapshot.Columns * sizeof(int);
            const int engineeringLengthOffset = foldOffset + sizeof(long) + 2 * quotaVectorBytes;
            const int engineeringOffset = engineeringLengthOffset + sizeof(int);
            const int engineeringHeaderBytes = 4 * sizeof(int); // Version and three collection counts.
            if (quota.Length < engineeringOffset + engineeringHeaderBytes)
                return stored;

            using (var stream = new MemoryStream(quota, false))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadInt32() != 1 || quota[sizeof(int)] > 1)
                    return stored;
                try
                {
                    if (AiQuotaSnapshot.Read(reader).Fold == 0)
                        return stored;
                }
                catch (InvalidDataException) { return stored; }

                stream.Position = engineeringLengthOffset;
                if (reader.ReadInt32() != quota.Length - engineeringOffset || reader.ReadInt32() != 1)
                    return stored;
            }

            // The archive reader accepts extensions to the envelope. Re-encoding
            // must preserve the original bytes before we change the serial and CRC.
            var entries = decoded.Entries.Items.ToArray();
            if (!stored.SequenceEqual(VersionedSaveRecordCodec.Encode(recordVersion, recordVersion, entries)))
                return stored;

            var comparableQuota = (byte[])quota.Clone();
            Array.Clear(comparableQuota, foldOffset, sizeof(long));
            decoded.Entries.SetOwned("quota", comparableQuota);
            return VersionedSaveRecordCodec.Encode(recordVersion, recordVersion, decoded.Entries.Items.ToArray());
        }
    }
}
