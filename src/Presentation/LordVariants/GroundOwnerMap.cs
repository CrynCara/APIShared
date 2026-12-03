using System.Threading;

namespace APIShared.Presentation
{
    /// <summary>Supplies the shared ground owner map for a radius (test seam of the variant service).</summary>
    internal delegate bool GroundOwnerMapProvider(int radius, out GroundOwnerMap map, out string reason);

    /// <summary>
    /// A prepared owner per ground tile: the owner of the nearest building within <see cref="Radius"/> tiles,
    /// measured as max(|dx|, |dy|). Tiles at equal distance to buildings of different players, tiles outside the
    /// radius and tiles before the first completed scan report 0. Use <see cref="OwnerAt"/> as a package's
    /// <c>resolveOwner</c>; it only reads the published table and never reads the game.
    /// </summary>
    /// <remarks>
    /// Maps are shared per radius and process-lived. APIShared scans the building grid only while at least one map
    /// exists and a mission is loaded, after mission start and after a building is spawned, deleted, bulldozed or
    /// captured. A scan is spread over several rendered frames and replaces the table atomically when complete, so a
    /// lookup sees either the previous or the new table. Mission start and end clear the table. Ground tiles that are already drawn keep their image until the game repaints
    /// them; an owner change alone does not force a repaint. Free-standing walls are not buildings and do not count.
    /// </remarks>
    public sealed partial class GroundOwnerMap
    {
        /// <summary>Largest supported radius.</summary>
        public const int MaxRadius = 10;

        private sealed class Table
        {
            internal readonly byte[] Owners;
            internal readonly int Width, Height;
            internal Table(byte[] owners, int width, int height) { Owners = owners; Width = width; Height = height; }
        }

        private Table table;
        private long version;

        internal GroundOwnerMap(int radius) { Radius = radius; }

        /// <summary>Search radius in tiles (1..<see cref="MaxRadius"/>).</summary>
        public int Radius { get; }

        /// <summary>True while a completed scan of the current mission is published.</summary>
        public bool IsReady => Volatile.Read(ref table) != null;

        /// <summary>Increases with every published or cleared table; lets callers notice new results cheaply.</summary>
        public long Version => Interlocked.Read(ref version);

        /// <summary>The prepared one-based owner of a game tile, or 0. Any thread; no allocation, no game reads.</summary>
        public int OwnerAt(int x, int y)
        {
            Table current = Volatile.Read(ref table);
            if (current == null || (uint)x >= (uint)current.Width || (uint)y >= (uint)current.Height) return 0;
            return current.Owners[y * current.Width + x];
        }

        internal void Publish(byte[] owners, int width, int height)
        {
            Volatile.Write(ref table, owners == null ? null : new Table(owners, width, height));
            Interlocked.Increment(ref version);
        }
    }
}
