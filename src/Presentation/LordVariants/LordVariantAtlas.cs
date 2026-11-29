using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace APIShared.Presentation
{
    /// <summary>Loads a variant atlas PNG and cuts one sprite per manifest frame.</summary>
    internal static class LordVariantAtlas
    {
        /// <summary>Sprite parameters of a frame (Unity Sprite.Create convention, rect origin bottom-left).</summary>
        internal readonly struct SpriteSpec
        {
            public SpriteSpec(Rect rect, Vector2 pivot, float pixelsPerUnit) { Rect = rect; Pivot = pivot; PixelsPerUnit = pixelsPerUnit; }
            public Rect Rect { get; }
            public Vector2 Pivot { get; }
            public float PixelsPerUnit { get; }
        }

        internal static SpriteSpec Describe(LordVariantFrame frame) =>
            new SpriteSpec(new Rect(frame.X, frame.Y, frame.W, frame.H), new Vector2(frame.PivotX, frame.PivotY), frame.PixelsPerUnit);

        internal static bool FitsInto(SpriteSpec spec, int width, int height) =>
            spec.Rect.width > 0f && spec.Rect.height > 0f && spec.PixelsPerUnit > 0f
            && spec.Rect.x >= 0f && spec.Rect.y >= 0f
            && spec.Rect.xMax <= width && spec.Rect.yMax <= height;

        /// <summary>
        /// Loads the PNG and creates sprites keyed by vanilla image number. Unreadable files yield an empty
        /// result; frames outside the texture are skipped. Unity main thread only.
        /// </summary>
        public static IReadOnlyDictionary<int, Sprite> Load(string pngPath, IReadOnlyList<LordVariantFrame> frames)
        {
            var result = new Dictionary<int, Sprite>();
            if (string.IsNullOrEmpty(pngPath) || frames == null || frames.Count == 0) return result;
            byte[] bytes;
            try { bytes = File.ReadAllBytes(pngPath); }
            catch (Exception) { return result; }

            Texture2D texture = NewTexture(Path.GetFileNameWithoutExtension(pngPath));
            if (!ImageConversion.LoadImage(texture, bytes))
            {
                UnityEngine.Object.Destroy(texture);
                return result;
            }
            bool any = false;
            foreach (LordVariantFrame frame in frames)
            {
                SpriteSpec spec = Describe(frame);
                if (result.ContainsKey(frame.VanillaImage) || !FitsInto(spec, texture.width, texture.height)) continue;
                // FullRect like the Script Extender atlases and SkinTest: no outline generation, no clipped pixels.
                Sprite sprite = Sprite.Create(texture, spec.Rect, spec.Pivot, spec.PixelsPerUnit, 0, SpriteMeshType.FullRect);
                sprite.hideFlags = HideFlags.HideAndDontSave;
                result[frame.VanillaImage] = sprite;
                any = true;
            }
            if (!any) UnityEngine.Object.Destroy(texture);
            return result;
        }

        /// <summary>Loads a PNG (e.g. a team-colour mask) as a process-lived texture, or null when unreadable.
        /// Unity main thread only.</summary>
        public static Texture2D LoadTexture(string pngPath)
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(pngPath); }
            catch (Exception) { return null; }
            Texture2D texture = NewTexture(Path.GetFileNameWithoutExtension(pngPath));
            if (ImageConversion.LoadImage(texture, bytes)) return texture;
            UnityEngine.Object.Destroy(texture);
            return null;
        }

        // HideAndDontSave keeps the textures alive across scene changes and Resources.UnloadUnusedAssets.
        private static Texture2D NewTexture(string name) =>
            new Texture2D(2, 2, TextureFormat.RGBA32, false)
            {
                name = "LordVariant_" + name,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
    }
}
