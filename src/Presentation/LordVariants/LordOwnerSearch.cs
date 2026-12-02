using System;

namespace APIShared.Presentation
{
    /// <summary>Pure nearest-owner ring search around a tile; no game state.</summary>
    internal static class LordOwnerSearch
    {
        // Stop at the first occupied ring. Ties between different owners leave the tile unresolved.
        internal static int Nearest(int x, int y, int radius, Func<int, int, int> ownerAt) =>
            Nearest(x, y, radius, ownerAt, out _);

        internal static int Nearest(int x, int y, int radius, Func<int, int, int> ownerAt, out int ring)
        {
            for (int distance = 1; distance <= radius; distance++)
            {
                int owner = 0;
                for (int offset = -distance; offset <= distance; offset++)
                {
                    if (Conflicts(ref owner, ownerAt(x + offset, y - distance)) ||
                        Conflicts(ref owner, ownerAt(x + offset, y + distance)))
                    { ring = distance; return -1; }
                }
                for (int offset = 1 - distance; offset < distance; offset++)
                {
                    if (Conflicts(ref owner, ownerAt(x - distance, y + offset)) ||
                        Conflicts(ref owner, ownerAt(x + distance, y + offset)))
                    { ring = distance; return -1; }
                }
                if (owner > 0) { ring = distance; return owner; }
            }
            ring = 0;
            return -1;
        }

        private static bool Conflicts(ref int owner, int candidate)
        {
            if (candidate <= 0) return false;
            if (owner > 0 && owner != candidate) return true;
            owner = candidate;
            return false;
        }
    }
}
