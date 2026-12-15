using System;
using System.IO;
using System.Security.Cryptography;
using static APIShared.Multiplayer.MultiplayerResyncDataPacket;

namespace APIShared.Multiplayer
{
    // One immutable capture per slot. The session gate serializes file access and retirement.
    // Keep small repairs entirely in memory. Reserve one record of working space when spilling.
    internal sealed class ResyncSnapshot : IDisposable
    {
        private sealed class Entry
        {
            internal byte[] Bytes, Digest;
            internal int Length;
            internal long Offset;
        }

        private readonly Entry[] entries;
        private FileStream spill;
        private bool disposed;
        internal int BufferedBytes { get; private set; }
        internal string SpillPath => spill?.Name;
        internal ResyncSnapshot(int count) { entries = new Entry[count]; }
        internal bool Has(int index) => entries[index] != null;
        internal int Length(int index) => entries[index].Length;
        internal ReadOnlySpan<byte> Digest(int index) => entries[index].Digest;

        internal void Remove(int index)
        {
            BufferedBytes -= entries[index]?.Bytes?.Length ?? 0;
            entries[index] = null;
        }

        internal void Store(int index, byte[] bytes, bool takeOwnership = false)
        {
            if (disposed || Has(index) || bytes.Length > MaxRecordBytes)
                throw new InvalidOperationException("Invalid resync snapshot write.");
            var entry = new Entry { Length = bytes.Length };
            if (BufferedBytes + bytes.Length <= (spill == null ? BufferBudget : BufferBudget - MaxRecordBytes))
            {
                entry.Bytes = takeOwnership ? bytes : (byte[])bytes.Clone();
                entry.Digest = Hash(entry.Bytes);
                BufferedBytes += bytes.Length;
            }
            else
            {
                ReserveScratch();
                entry.Digest = Hash(bytes);
                Write(entry, bytes);
            }
            entries[index] = entry;
        }

        // A receiving client may have retained almost an entire matching snapshot.
        // Make room before allocating the next changed record.
        internal void ReserveIncoming(int length)
        {
            if (BufferedBytes + length > BufferBudget) ReserveScratch();
        }

        private void ReserveScratch()
        {
            if (spill != null) return;
            spill = new FileStream(Path.Combine(Path.GetTempPath(), "APIShared-resync-" + Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, Window * ChunkBytes, FileOptions.DeleteOnClose);
            foreach (var entry in entries)
            {
                if (BufferedBytes <= BufferBudget - MaxRecordBytes) break;
                if (entry?.Bytes == null || entry.Length == 0) continue;
                Write(entry, entry.Bytes);
                BufferedBytes -= entry.Length;
                entry.Bytes = null;
            }
        }

        private void Write(Entry entry, byte[] bytes)
        {
            entry.Offset = spill.Seek(0, SeekOrigin.End);
            spill.Write(bytes, 0, bytes.Length);
        }

        internal byte[] Slice(int index, int start, int count)
        {
            var entry = entries[index];
            if (start < 0 || count < 0 || start > entry.Length - count)
                throw new InvalidDataException("Invalid snapshot range.");
            if (entry.Bytes != null) return entry.Bytes.AsSpan(start, count).ToArray();
            if (spill.Position != entry.Offset + start) spill.Position = entry.Offset + start;
            var bytes = new byte[count];
            for (int read = 0; read < count;)
            {
                int n = spill.Read(bytes, read, count - read);
                if (n == 0) throw new EndOfStreamException("Truncated resync snapshot.");
                read += n;
            }
            return bytes;
        }

        internal byte[] Read(int index)
        {
            var entry = entries[index];
            if (entry.Bytes != null) return entry.Bytes;
            byte[] bytes = Slice(index, 0, entry.Length);
            if (!Digest(index).SequenceEqual(Hash(bytes))) throw new InvalidDataException("Damaged temporary resync data.");
            return bytes;
        }

        private static byte[] Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Array.Clear(entries, 0, entries.Length);
            BufferedBytes = 0;
            var file = spill;
            spill = null;
            file?.Dispose();
        }
    }
}
