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
        public string SlotName => LordVariantFrameNames.ForGroup(Group, VanillaImage);
        public float X { get; }
        public float Y { get; }
        public float W { get; }
        public float H { get; }
        public float PivotX { get; }
        public float PivotY { get; }
        public float PixelsPerUnit { get; }
    }

    // Both the atlas and the game's loaded frame name go through this canonical key. In particular, two
    // groups can share a GM file and the same local image number while occupying different table slots.
    internal static class LordVariantFrameNames
    {
        internal static string ForGroup(string group, int image) =>
            group.ToLowerInvariant() + " " + image.ToString(CultureInfo.InvariantCulture);

        internal static string Normalize(string name) => Normalize(name, out _, out _);

        internal static string Normalize(string name, out string group, out int image)
        {
            if (!TrySplit(name, out group, out image)) return null;
            group = group.ToLowerInvariant();
            return group + " " + image.ToString(CultureInfo.InvariantCulture);
        }

        internal static bool TrySplit(string name, out string group, out int image)
        {
            group = null;
            image = 0;
            if (string.IsNullOrEmpty(name)) return false;

            int split = Math.Max(name.LastIndexOf(' '), name.LastIndexOf('-'));
            int end = name.Length;
            if (name[end - 1] == 'x') end--;
            if (split <= 0 || split + 1 >= end) return false;
            if (!int.TryParse(name.Substring(split + 1, end - split - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out image)) return false;

            group = name.Substring(0, split);
            return true;
        }
    }

    /// <summary>Pure parsing of lord variant package manifests (package.json) and atlas.json.</summary>
    internal static class LordVariantManifest
    {
        private const float DefaultPixelsPerUnit = 64f;
        internal const int MaxOwnerRadius = 10;

        // gebaeude.json field names, which package.json does not read, and their replacements.
        private static readonly string[][] LegacyFields =
        {
            new[] { "lord", "aiLords" }, new[] { "lords", "aiLords" }, new[] { "customLord", "customLords" },
            new[] { "lordTypen", "lordGraphicsTypes" }, new[] { "alleSpieler", "includeHumans" },
            new[] { "beschreibung", "description" }
        };

        /// <summary>
        /// Reads a package manifest. Returns false with a message for malformed JSON, wrongly typed
        /// fields, unknown culture names or an owner radius outside 0 to 10. <paramref name="ownerRadius"/> is null
        /// when this legacy field is absent. Painting does not use this metadata.
        /// <paramref name="warn"/> receives at most one message each for legacy gebaeude.json field names (which
        /// stay unread) and for a selector that matches no player; neither refuses the package.
        /// </summary>
        public static bool TryReadPackage(string json, out LordVariantSelector selector, out string description,
            out int? ownerRadius, out int priority, out bool replaceExtenderOverrides, out string error,
            Action<string> warn = null)
        {
            selector = null; description = string.Empty; error = null; ownerRadius = null;
            priority = 0; replaceExtenderOverrides = false;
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
                ReadStrings(root, "aiLords", ai);
                if (ai.RemoveAll(n => n == "*") > 0) allAi = true;
                ReadInts(root, "lordGraphicsTypes", types);
                var cultureNames = new List<string>();
                ReadStrings(root, "cultures", cultureNames);
                foreach (string name in cultureNames)
                {
                    if (string.Equals(name, "European", StringComparison.OrdinalIgnoreCase)) cultures.Add(LordCulture.European);
                    else if (string.Equals(name, "NonEuropean", StringComparison.OrdinalIgnoreCase)) cultures.Add(LordCulture.NonEuropean);
                    else throw new FormatException("Unknown culture \"" + name + "\" (expected European or NonEuropean).");
                }
                if (ReadBool(root, "allAi")) allAi = true;
                includeHumans = ReadBool(root, "includeHumans");
                if (root.TryGetValue("ownerRadius", out object radiusValue) && radiusValue != null)
                {
                    int radius = ReadInt(root, "ownerRadius", 0);
                    if (radius < 0 || radius > MaxOwnerRadius)
                        throw new FormatException("Field \"ownerRadius\" must be an integer from 0 to " + MaxOwnerRadius + ".");
                    ownerRadius = radius;
                }
                priority = ReadInt(root, "priority", 0);
                replaceExtenderOverrides = ReadBool(root, "replaceExtenderOverrides");

                var text = new List<string>();
                ReadStrings(root, "description", text);
                description = text.Count > 0 ? text[0] : string.Empty;

                selector = new LordVariantSelector(custom, ai, types, cultures, allAi, includeHumans);
                if (warn != null)
                {
                    var legacy = new List<string>();
                    foreach (string[] field in LegacyFields)
                        if (root.ContainsKey(field[0])) legacy.Add("\"" + field[0] + "\" (use \"" + field[1] + "\")");
                    if (legacy.Count > 0)
                        warn("legacy gebaeude.json field(s) are not read: " + string.Join(", ", legacy.ToArray()) + ".");
                    if (custom.Count == 0 && ai.Count == 0 && types.Count == 0 && cultures.Count == 0 && !allAi &&
                        !root.ContainsKey("unitVariant"))
                        warn("package.json selects no player; set customLords, aiLords, lordGraphicsTypes, cultures or allAi.");
                }
                return true;
            }
            catch (Exception ex) when (ex is System.IO.InvalidDataException || ex is FormatException)
            {
                selector = null; description = string.Empty; ownerRadius = null;
                priority = 0; replaceExtenderOverrides = false;
                error = ex.Message;
                return false;
            }
        }

        /// <summary>Reads the optional "unitVariant" field: a full unit key "&lt;pluginGuid&gt;:&lt;variantId&gt;" as
        /// <see cref="APIShared.Units.UnitCatalog.KeyOf"/> writes it. True with null parts when the field is absent.</summary>
        public static bool TryReadUnitVariant(string json, out string ownerGuid, out string variantId, out string error)
        {
            ownerGuid = null; variantId = null; error = null;
            try
            {
                if (!(DependencyFreeJson.Parse(json, allowTrailingCommas: true) is Dictionary<string, object> root))
                { error = "Package manifest must be a JSON object."; return false; }
                if (!root.TryGetValue("unitVariant", out object value) || value == null) return true;
                if (!(value is string key)) { error = "Field \"unitVariant\" must be a string."; return false; }
                int colon = key.IndexOf(':');
                if (colon <= 0 || colon == key.Length - 1)
                { error = "Field \"unitVariant\" must be a full unit key \"<pluginGuid>:<variantId>\"."; return false; }
                ownerGuid = Uri.UnescapeDataString(key.Substring(0, colon));
                variantId = Uri.UnescapeDataString(key.Substring(colon + 1));
                return true;
            }
            catch (Exception ex) when (ex is System.IO.InvalidDataException || ex is FormatException || ex is UriFormatException)
            {
                ownerGuid = null; variantId = null; error = ex.Message; return false;
            }
        }

        /// <summary>
        /// Reads a Script-Extender-style atlas.json. Frames whose name has no trailing number (after the last space
        /// or '-', trailing 'x' removed), belonging to a different group or lacking a rect are skipped.
        /// <paramref name="warnOnce"/> is called at most once per call. Malformed JSON yields an empty list.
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
                    Dictionary<string, object> rect = null;
                    if (frame != null && frame.TryGetValue("rect", out object rectValue)) rect = rectValue as Dictionary<string, object>;
                    if (rect == null || !LordVariantFrameNames.TrySplit(name, out string frameGroup, out int vanilla)
                        || !string.Equals(frameGroup, groupName, StringComparison.OrdinalIgnoreCase))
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

        private static int ReadInt(Dictionary<string, object> root, string key, int fallback)
        {
            if (!root.TryGetValue(key, out object value) || value == null) return fallback;
            if (value is int number) return number;
            throw new FormatException("Field \"" + key + "\" must be an integer.");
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
