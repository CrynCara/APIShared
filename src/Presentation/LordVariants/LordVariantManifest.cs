using System;
using System.Collections.Generic;
using System.Globalization;
using APIShared.Internal;

namespace APIShared.Presentation
{
    /// <summary>One atlas frame of a lord variant package; rect origin is bottom-left (Unity convention).</summary>
    internal readonly struct LordVariantFrame
    {
        public LordVariantFrame(string group, int vanillaImage, float x, float y, float w, float h,
            float pivotX, float pivotY, float pixelsPerUnit)
        {
            Group = group; VanillaImage = vanillaImage; X = x; Y = y; W = w; H = h;
            PivotX = pivotX; PivotY = pivotY; PixelsPerUnit = pixelsPerUnit;
        }

        /// <summary>Graphics group (atlas folder name), e.g. tile_buildings2.</summary>
        public string Group { get; }
        /// <summary>Vanilla image number the frame replaces.</summary>
        public int VanillaImage { get; }
        public float X { get; }
        public float Y { get; }
        public float W { get; }
        public float H { get; }
        public float PivotX { get; }
        public float PivotY { get; }
        public float PixelsPerUnit { get; }
    }

    /// <summary>Pure parsing of lord variant package manifests (package.json, legacy gebaeude.json) and atlas.json.</summary>
    internal static class LordVariantManifest
    {
        private const float DefaultPixelsPerUnit = 64f;
        /// <summary>Owner radius of a package without an <c>ownerRadius</c> field (and of every legacy gebaeude.json).</summary>
        internal const int DefaultOwnerRadius = 3;
        internal const int MaxOwnerRadius = 10;

        /// <summary>As <see cref="TryReadPackage(string, out LordVariantSelector, out string, out int, out string)"/>
        /// without the owner radius.</summary>
        public static bool TryReadPackage(string json, out LordVariantSelector selector, out string description, out string error) =>
            TryReadPackage(json, out selector, out description, out _, out error);

        /// <summary>
        /// Reads a package manifest. Accepts the new field names and the legacy gebaeude.json names.
        /// Returns false with a message for malformed JSON, wrongly typed fields, unknown culture names or an
        /// <c>ownerRadius</c> that is not an integer from 0 to 10 (default 3 when absent).
        /// </summary>
        public static bool TryReadPackage(string json, out LordVariantSelector selector, out string description, out int ownerRadius, out string error)
        {
            selector = null; description = string.Empty; error = null; ownerRadius = DefaultOwnerRadius;
            try
            {
                if (!(DependencyFreeJson.Parse(json, allowTrailingCommas: true) is Dictionary<string, object> root))
                {
                    error = "Package manifest must be a JSON object.";
                    return false;
                }

                var custom = new List<string>();
                var ai = new List<string>();
                var types = new List<int>();
                var cultures = new List<LordCulture>();
                bool allAi = false, includeHumans = false;

                ReadStrings(root, "customLords", custom);
                ReadStrings(root, "customLord", custom);
                ReadStrings(root, "aiLords", ai);
                ReadStrings(root, "lords", ai);
                ReadStrings(root, "lord", ai);
                if (ai.RemoveAll(n => n == "*") > 0) allAi = true;
                ReadInts(root, "lordGraphicsTypes", types);
                ReadInts(root, "lordTypen", types);
                var cultureNames = new List<string>();
                ReadStrings(root, "cultures", cultureNames);
                foreach (string name in cultureNames)
                {
                    if (string.Equals(name, "European", StringComparison.OrdinalIgnoreCase)) cultures.Add(LordCulture.European);
                    else if (string.Equals(name, "NonEuropean", StringComparison.OrdinalIgnoreCase)) cultures.Add(LordCulture.NonEuropean);
                    else throw new FormatException("Unknown culture \"" + name + "\" (expected European or NonEuropean).");
                }
                if (ReadBool(root, "allAi")) allAi = true;
                // Non-short-circuit | on purpose: both spellings are read so a wrongly typed one is always reported.
                if (ReadBool(root, "includeHumans") | ReadBool(root, "alleSpieler")) includeHumans = true;
                if (root.TryGetValue("ownerRadius", out object radius) && radius != null)
                {
                    if (!(radius is int r) || r < 0 || r > MaxOwnerRadius)
                        throw new FormatException("Field \"ownerRadius\" must be an integer from 0 to " + MaxOwnerRadius + ".");
                    ownerRadius = r;
                }

                var text = new List<string>();
                ReadStrings(root, "description", text);
                ReadStrings(root, "beschreibung", text);
                description = text.Count > 0 ? text[0] : string.Empty;

                selector = new LordVariantSelector(custom, ai, types, cultures, allAi, includeHumans);
                return true;
            }
            catch (Exception ex) when (ex is System.IO.InvalidDataException || ex is FormatException)
            {
                selector = null; description = string.Empty; ownerRadius = DefaultOwnerRadius;
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Reads a Script-Extender-style atlas.json. Frames whose name has no trailing number (after the last space
        /// or '-', trailing 'x' removed) or that lack a rect are skipped; <paramref name="warnOnce"/> is called at most
        /// once per call. Malformed JSON yields an empty list and one warning.
        /// </summary>
        public static IReadOnlyList<LordVariantFrame> ReadAtlas(string json, string groupName, Action<string> warnOnce)
        {
            var result = new List<LordVariantFrame>();
            bool warned = false;
            void Warn(string message)
            {
                if (warned) return;
                warned = true;
                warnOnce?.Invoke(message);
            }

            try
            {
                var root = DependencyFreeJson.Parse(json, allowTrailingCommas: true) as Dictionary<string, object>;
                if (root == null) { Warn("[" + groupName + "] atlas.json must be a JSON object."); return result; }
                float ppu = root.TryGetValue("pixelsPerUnit", out object ppuValue) && TryNumber(ppuValue, out float p) && p > 0f ? p : DefaultPixelsPerUnit;
                if (!(root.TryGetValue("frames", out object framesValue) && framesValue is List<object> frames)) return result;
                foreach (object entry in frames)
                {
                    var frame = entry as Dictionary<string, object>;
                    string name = frame != null && frame.TryGetValue("name", out object n) ? n as string : null;
                    int split = name == null ? -1 : name.LastIndexOfAny(new[] { ' ', '-' });
                    Dictionary<string, object> rect = null;
                    if (frame != null && frame.TryGetValue("rect", out object rectValue)) rect = rectValue as Dictionary<string, object>;
                    int vanilla = 0;
                    if (split < 0 || rect == null
                        || !int.TryParse(name.Substring(split + 1).TrimEnd('x'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out vanilla))
                    {
                        Warn("[" + groupName + "] skipped atlas frame(s) with unusable name or rect, first: " + (name ?? "<no name>"));
                        continue;
                    }
                    Dictionary<string, object> pivot = frame.TryGetValue("pivot", out object pivotValue) ? pivotValue as Dictionary<string, object> : null;
                    result.Add(new LordVariantFrame(groupName, vanilla,
                        Number(rect, "x", 0f), Number(rect, "y", 0f), Number(rect, "w", 0f), Number(rect, "h", 0f),
                        Number(pivot, "x", 0.5f), Number(pivot, "y", 0.5f), ppu));
                }
            }
            catch (System.IO.InvalidDataException ex)
            {
                result.Clear();
                Warn("[" + groupName + "] atlas.json unreadable: " + ex.Message);
            }
            return result;
        }

        private static float Number(Dictionary<string, object> obj, string key, float fallback) =>
            obj != null && obj.TryGetValue(key, out object v) && TryNumber(v, out float f) ? f : fallback;

        private static bool TryNumber(object value, out float number)
        {
            switch (value)
            {
                case int i: number = i; return true;
                case long l: number = l; return true;
                case ulong u: number = u; return true;
                case double d: number = (float)d; return true;
                default: number = 0f; return false;
            }
        }

        private static bool ReadBool(Dictionary<string, object> root, string key)
        {
            if (!root.TryGetValue(key, out object value) || value == null) return false;
            if (value is bool b) return b;
            throw new FormatException("Field \"" + key + "\" must be true or false.");
        }

        private static void ReadStrings(Dictionary<string, object> root, string key, List<string> into)
        {
            if (!root.TryGetValue(key, out object value) || value == null) return;
            if (value is string single) { if (single.Length > 0) into.Add(single); return; }
            if (!(value is List<object> list)) throw new FormatException("Field \"" + key + "\" must be a string or an array of strings.");
            foreach (object item in list)
            {
                if (!(item is string s)) throw new FormatException("Field \"" + key + "\" must contain only strings.");
                if (s.Length > 0) into.Add(s);
            }
        }

        private static void ReadInts(Dictionary<string, object> root, string key, List<int> into)
        {
            if (!root.TryGetValue(key, out object value) || value == null) return;
            var list = value as List<object>;
            if (list == null) throw new FormatException("Field \"" + key + "\" must be an array of integers.");
            foreach (object item in list)
            {
                if (item is int i) into.Add(i);
                else throw new FormatException("Field \"" + key + "\" must contain only integers.");
            }
        }
    }
}
