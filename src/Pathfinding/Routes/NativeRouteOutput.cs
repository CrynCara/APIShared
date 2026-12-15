using System;

namespace APIShared.Pathfinding
{
    /// <summary>Publication mechanics for the audited native path-manager buffer and direction count.</summary>
    public static unsafe class NativeRouteOutput
    {
        internal const int BufferOffset = 0x155F60, LengthOffset = 0x155F68;
        internal const int BufferCapacity = 1000;

        /// <summary>Writes low-nibble-first directions, clears the requested tail, then publishes the
        /// direction count. The caller must already have validated the native layout, live buffer owner,
        /// writable span and route policy under the original synchronous pathing context.</summary>
        public static void WriteVerified(IntPtr manager, IntPtr expectedBuffer, ReadOnlySpan<byte> packed,
            int directionCount, int bytesToReplace)
        {
            if (manager == IntPtr.Zero || expectedBuffer == IntPtr.Zero || (uint)bytesToReplace > BufferCapacity ||
                (uint)directionCount > 2 * BufferCapacity || packed.Length != (directionCount + 1) / 2 ||
                packed.Length > bytesToReplace)
                throw new ArgumentException("Invalid route buffer or direction count.");
            if (*(IntPtr*)((byte*)manager + BufferOffset) != expectedBuffer)
                throw new InvalidOperationException("The native route's output buffer changed.");
            var output = new Span<byte>((void*)expectedBuffer, bytesToReplace);
            packed.CopyTo(output);
            output.Slice(packed.Length).Clear();
            *(int*)((byte*)manager + LengthOffset) = directionCount;
        }

        /// <summary>Restores a verified caller-owned snapshot during that same synchronous operation,
        /// including the original buffer pointer and direction count. Allows an empty byte snapshot.</summary>
        public static void RestoreVerified(IntPtr manager, IntPtr buffer, ReadOnlySpan<byte> saved, int directionCount)
        {
            if (manager == IntPtr.Zero || buffer == IntPtr.Zero || saved.Length > BufferCapacity)
                throw new ArgumentException("Invalid route output snapshot.");
            saved.CopyTo(new Span<byte>((void*)buffer, saved.Length));
            *(IntPtr*)((byte*)manager + BufferOffset) = buffer;
            *(int*)((byte*)manager + LengthOffset) = directionCount;
        }
    }
}
