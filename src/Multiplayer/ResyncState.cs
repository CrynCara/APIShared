using System;
using System.Collections.Generic;
using System.IO;

namespace APIShared.Multiplayer
{
    /// <summary>Engine-thread state. Replace Value on mutation, including at mission boundaries.
    /// The value must be immutable and detached. Capture returns canonical private bytes and
    /// prepare must reject malformed values without side effects. Do not retain native pointers.</summary>
    public sealed class ResyncState<T>
    {
        private readonly Func<T, byte[]> encode;
        private readonly Func<ReadOnlyMemory<byte>, T> decode;
        private T value;
        private byte[] cached;
        internal readonly int MaximumBytes;

        /// <summary>Creates a process-owned state with an explicit bounded codec.</summary>
        public ResyncState(T initial, int maximumBytes, Func<T, byte[]> capture, Func<ReadOnlyMemory<byte>, T> prepare)
        {
            if (maximumBytes < 1 || maximumBytes > MultiplayerResyncDataPacket.MaxRecordBytes)
                throw new ArgumentOutOfRangeException(nameof(maximumBytes));
            MaximumBytes = maximumBytes;
            encode = capture ?? throw new ArgumentNullException(nameof(capture));
            decode = prepare ?? throw new ArgumentNullException(nameof(prepare));
            value = initial;
        }

        /// <summary>Use on the serialized simulation thread. Assigning invalidates the cached encoding.</summary>
        public T Value { get => value; set { this.value = value; cached = null; } }
        internal byte[] Capture()
        {
            if (cached == null)
            {
                var bytes = encode(value);
                if (bytes == null || bytes.Length > MaximumBytes) throw new InvalidDataException("Invalid state size.");
                cached = bytes;
            }
            return (byte[])cached.Clone();
        }
        internal T Prepare(ReadOnlyMemory<byte> data)
        {
            if (data.Length > MaximumBytes) throw new InvalidDataException("Invalid state size.");
            return decode(data);
        }
        internal void Commit(T replacement) => Value = replacement;
    }

    /// <summary>Canonical little-endian codecs. Use simulation ticks for deadlines and stable
    /// identities (for example generation and slot packed into a long) for object keys.</summary>
    public static class ResyncState
    {
        /// <summary>A signed counter, identity or tick deadline.</summary>
        public static ResyncState<long> Counter(long initial = 0) =>
            new ResyncState<long>(initial, 8, BitConverter.GetBytes,
                bytes => bytes.Length == 8 ? BitConverter.ToInt64(bytes.ToArray(), 0) : throw new InvalidDataException());

        /// <summary>Ordered sequence. Publish immutable copies only.</summary>
        public static ResyncState<IReadOnlyList<long>> List(int capacity) =>
            new ResyncState<IReadOnlyList<long>>(Array.AsReadOnly(Array.Empty<long>()), checked(capacity * 8),
                items => {
                    if (items.Count > capacity) throw new InvalidDataException();
                    using (var stream = new MemoryStream())
                    using (var writer = new BinaryWriter(stream))
                    {
                        foreach (long item in items) writer.Write(item);
                        return stream.ToArray();
                    }
                }, bytes => {
                    if (bytes.Length % 8 != 0) throw new InvalidDataException();
                    var items = new long[bytes.Length / 8];
                    Buffer.BlockCopy(bytes.ToArray(), 0, items, 0, bytes.Length);
                    return Array.AsReadOnly(items);
                });

        /// <summary>Signed keys in strictly increasing order. Publish immutable copies only.</summary>
        public static ResyncState<IReadOnlyDictionary<long, long>> Map(int capacity) =>
            new ResyncState<IReadOnlyDictionary<long, long>>(
                new System.Collections.ObjectModel.ReadOnlyDictionary<long, long>(new SortedDictionary<long, long>()),
                checked(capacity * 16), entries => {
                    if (entries.Count > capacity) throw new InvalidDataException();
                    using (var stream = new MemoryStream())
                    using (var writer = new BinaryWriter(stream))
                    {
                        var keys = new List<long>(entries.Keys);
                        keys.Sort();
                        foreach (long key in keys) { writer.Write(key); writer.Write(entries[key]); }
                        return stream.ToArray();
                    }
                }, bytes => {
                    if (bytes.Length % 16 != 0) throw new InvalidDataException();
                    var result = new SortedDictionary<long, long>();
                    using (var reader = new BinaryReader(new MemoryStream(bytes.ToArray())))
                    {
                        long previous = 0;
                        for (int i = 0; i < bytes.Length; i += 16)
                        {
                            long key = reader.ReadInt64();
                            if (i != 0 && key <= previous) throw new InvalidDataException();
                            result.Add(key, reader.ReadInt64());
                            previous = key;
                        }
                    }
                    return new System.Collections.ObjectModel.ReadOnlyDictionary<long, long>(result);
                });
    }
}
