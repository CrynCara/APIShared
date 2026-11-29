using System;
using System.Collections.Generic;

namespace APIShared.Presentation
{
    /// <summary>Pure per-player ordering of graphic variant packages; no game state.</summary>
    internal static class LordVariantSelection
    {
        /// <summary>
        /// Returns the packages matching <paramref name="who"/>, most specific first, each at most once.
        /// Stages: custom lord name; AI lord (only when the player has no custom name); lord graphics type
        /// (AI players only); culture (known cultures only; humans only with IncludeHumans); all AI players (humans only with IncludeHumans). Within a stage the
        /// registration order of <paramref name="packages"/> is kept.
        /// </summary>
        internal static IReadOnlyList<T> Order<T>(IReadOnlyList<T> packages, Func<T, LordVariantSelector> selector, LordIdentity who)
        {
            var result = new List<T>();
            var taken = new bool[packages.Count];
            bool hasCustom = !string.IsNullOrEmpty(who.CustomLord);
            for (int stage = 0; stage < 5; stage++)
                for (int i = 0; i < packages.Count; i++)
                {
                    if (taken[i]) continue;
                    var s = selector(packages[i]);
                    bool hit;
                    switch (stage)
                    {
                        case 0: hit = hasCustom && Contains(s.CustomLords, who.CustomLord); break;
                        case 1: hit = !hasCustom && !string.IsNullOrEmpty(who.AiLord) && Contains(s.AiLords, who.AiLord); break;
                        case 2: hit = who.IsAi && who.GraphicsType >= 0 && Contains(s.LordGraphicsTypes, who.GraphicsType); break;
                        case 3: hit = s.Cultures.Count > 0 && who.Culture != LordCulture.Unknown && (who.IsAi || s.IncludeHumans) && Contains(s.Cultures, who.Culture); break;
                        default: hit = s.AllAi && (who.IsAi || s.IncludeHumans); break;
                    }
                    if (!hit) continue;
                    taken[i] = true;
                    result.Add(packages[i]);
                }
            return result;
        }

        private static bool Contains(IReadOnlyList<string> list, string value)
        {
            for (int i = 0; i < list.Count; i++)
                if (string.Equals(list[i], value, StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool Contains(IReadOnlyList<LordCulture> list, LordCulture value)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i] == value) return true;
            return false;
        }

        private static bool Contains(IReadOnlyList<int> list, int value)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i] == value) return true;
            return false;
        }
    }
}
