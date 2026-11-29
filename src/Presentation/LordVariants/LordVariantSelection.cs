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
            for (int stage = 0; stage < 5; stage++)
                for (int i = 0; i < packages.Count; i++)
                {
                    if (taken[i]) continue;
                    if (Rank(selector(packages[i]), who) != stage) continue;
                    taken[i] = true;
                    result.Add(packages[i]);
                }
            return result;
        }

        internal static int Rank(LordVariantSelector selector, LordIdentity who)
        {
            bool hasCustom = !string.IsNullOrEmpty(who.CustomLord);
            if (hasCustom && Contains(selector.CustomLords, who.CustomLord)) return 0;
            if (!hasCustom && !string.IsNullOrEmpty(who.AiLord) && Contains(selector.AiLords, who.AiLord)) return 1;
            if (who.IsAi && who.GraphicsType >= 0 && Contains(selector.LordGraphicsTypes, who.GraphicsType)) return 2;
            if (!who.IsAi && !selector.IncludeHumans) return int.MaxValue;
            if (who.Culture != LordCulture.Unknown && Contains(selector.Cultures, who.Culture)) return 3;
            return selector.AllAi ? 4 : int.MaxValue;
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
