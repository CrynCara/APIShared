using System;

namespace APIShared.Presentation
{
    /// <summary>Pure nearest-owner ring search around a tile; no game state.</summary>
    internal static class LordOwnerSearch
    {
        /// <summary>
        /// Returns the first positive owner found on rings d = 1..<paramref name="radius"/> around (<paramref name="x"/>, <paramref name="y"/>),
        /// or -1. Each ring scans rows dy = -d..d, then columns dx = -d..d, and only its border points
        /// (max(|dx|, |dy|) == d). The own tile is never consulted; owners &lt;= 0 mean "no owner".
        /// </summary>
        internal static int Nearest(int x, int y, int radius, Func<int, int, int> ownerAt) => Nearest(x, y, radius, ownerAt, out _);

        /// <summary>As <see cref="Nearest(int, int, int, Func{int, int, int})"/>; <paramref name="ring"/> is the ring the
        /// owner was found on, or 0 without one.</summary>
        internal static int Nearest(int x, int y, int radius, Func<int, int, int> ownerAt, out int ring)
        {
            for (int d = 1; d <= radius; d++)
                for (int dy = -d; dy <= d; dy++)
                    for (int dx = -d; dx <= d; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != d) continue;
                        int o = ownerAt(x + dx, y + dy);
                        if (o > 0) { ring = d; return o; }
                    }
            ring = 0;
            return -1;
        }
    }
}
