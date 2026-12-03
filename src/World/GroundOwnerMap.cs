using System;
using System.Threading;

namespace APIShared
{
    /// <summary>A disposable request for the prepared owner of the nearest owned building, measured in
    /// tiles by the larger of the two axis offsets. Equidistant buildings of different owners give zero.</summary>
    public sealed partial class GroundOwnerMap : IDisposable
    {
        /// <summary>Largest supported radius in tiles.</summary>
        public const int MaxRadius = 10;

        internal sealed class Table
        {
            internal readonly byte[] Cells;
            internal readonly bool[] Playable;
            internal readonly int Width, Height, Radius;

            internal Table(byte[] cells, bool[] playable, int width, int height, int radius)
            {
                Cells = cells;
                Playable = playable;
                Width = width;
                Height = height;
                Radius = radius;
            }
        }

        private Action<GroundOwnerMap> release;
        private Table table;
        private long version;

        internal GroundOwnerMap(int radius, Action<GroundOwnerMap> release)
        {
            Radius = radius;
            this.release = release;
        }

        /// <summary>Search radius in tiles, from 1 to <see cref="MaxRadius"/>.</summary>
        public int Radius { get; }

        /// <summary>Whether a completed table for this request and the current world is available.</summary>
        public bool IsReady => Volatile.Read(ref table) != null;

        /// <summary>Changes when this request receives or loses a published table.</summary>
        public long Version => Interlocked.Read(ref version);

        /// <summary>Gets the one-based owner, or zero when absent, tied, out of range or unavailable.
        /// Callable on any thread. This operation only reads the published table.</summary>
        public int OwnerAt(int x, int y)
        {
            Table current = Volatile.Read(ref table);
            if (current == null || (uint)x >= (uint)current.Width || (uint)y >= (uint)current.Height) return 0;
            int index = y * current.Width + x;
            if (!current.Playable[index]) return 0;
            int cell = current.Cells[index];
            int owner = cell & 15;
            return owner != GroundOwnerGrid.Tie && (cell >> 4) <= Radius ? owner : 0;
        }

        /// <summary>Releases this request and clears its table. Idempotent and callable on any thread.</summary>
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke(this);

        internal void Publish(Table next)
        {
            if (ReferenceEquals(Interlocked.Exchange(ref table, next), next)) return;
            Interlocked.Increment(ref version);
        }
    }
}
