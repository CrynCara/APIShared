using System;
using System.Collections.Generic;

namespace APIShared.Presentation
{
    /// <summary>Whether a lord's visuals belong to a European or a non-European culture.</summary>
    public enum LordCulture
    {
        /// <summary>The culture could not be determined.</summary>
        Unknown,
        /// <summary>European lord (e.g. the Pig, the Wolf).</summary>
        European,
        /// <summary>Non-European lord (e.g. the Sultan, the Caliph).</summary>
        NonEuropean
    }

    /// <summary>Describes which players a graphic variant package applies to. Immutable; inputs are copied.</summary>
    public sealed class LordVariantSelector
    {
        private static readonly string[] NoNames = new string[0];
        private static readonly int[] NoTypes = new int[0];
        private static readonly LordCulture[] NoCultures = new LordCulture[0];

        /// <summary>Creates a selector. Null lists are treated as empty.</summary>
        public LordVariantSelector(IEnumerable<string> customLords = null, IEnumerable<string> aiLords = null,
            IEnumerable<int> lordGraphicsTypes = null, IEnumerable<LordCulture> cultures = null,
            bool allAi = false, bool includeHumans = false)
        {
            CustomLords = customLords == null ? NoNames : new List<string>(customLords).ToArray();
            AiLords = aiLords == null ? NoNames : new List<string>(aiLords).ToArray();
            LordGraphicsTypes = lordGraphicsTypes == null ? NoTypes : new List<int>(lordGraphicsTypes).ToArray();
            Cultures = cultures == null ? NoCultures : new List<LordCulture>(cultures).ToArray();
            AllAi = allAi;
            IncludeHumans = includeHumans;
        }

        /// <summary>Custom lord names (ordinal, case-sensitive) that select the package.</summary>
        public IReadOnlyList<string> CustomLords { get; }
        /// <summary>Vanilla AI lord names (e.g. SK_ABBOT) that select the package; only used for players without a custom lord name.</summary>
        public IReadOnlyList<string> AiLords { get; }
        /// <summary>Lord graphics types that select the package for AI players.</summary>
        public IReadOnlyList<int> LordGraphicsTypes { get; }
        /// <summary>Cultures that select the package (after the graphics-type stage, before all-AI); empty means no culture stage. Humans match only with <see cref="IncludeHumans"/>.</summary>
        public IReadOnlyList<LordCulture> Cultures { get; }
        /// <summary>True when the package applies to every AI player.</summary>
        public bool AllAi { get; }
        /// <summary>True when <see cref="AllAi"/> and <see cref="Cultures"/> also cover human players.</summary>
        public bool IncludeHumans { get; }
    }

    /// <summary>Immutable description of the lord a player currently has.</summary>
    internal readonly struct LordIdentity
    {
        /// <summary>Creates an identity. Null names are treated as empty.</summary>
        public LordIdentity(string customLord, string aiLord, int graphicsType, LordCulture culture, bool isAi)
        {
            CustomLord = customLord ?? string.Empty;
            AiLord = aiLord ?? string.Empty;
            GraphicsType = graphicsType;
            Culture = culture;
            IsAi = isAi;
        }

        /// <summary>Custom lord name, or empty when the player has none.</summary>
        public string CustomLord { get; }
        /// <summary>Vanilla lord name (e.g. SK_ABBOT), or empty when unknown.</summary>
        public string AiLord { get; }
        /// <summary>Lord graphics type; only meaningful for AI players. Negative means unknown and never matches a graphics-type selector.</summary>
        public int GraphicsType { get; }
        /// <summary>Culture of the lord.</summary>
        public LordCulture Culture { get; }
        /// <summary>True for AI players.</summary>
        public bool IsAi { get; }
    }
}
