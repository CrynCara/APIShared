using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace APIShared.Presentation
{
    /// <summary>Loads a variant atlas (PNG or block-compressed DDS) and cuts one sprite per normalized frame name.</summary>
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
        /// Loads the PNG and creates sprites keyed by the normalized group and frame name. Unreadable files
        /// yield an empty result; frames outside the texture are skipped. Unity main thread only.
        /// </summary>
        public static IReadOnlyDictionary<string, Sprite> Load(string pngPath, IReadOnlyList<LordVariantFrame> frames,
            out Texture2D texture)
        {
            texture = null;
            var result = new Dictionary<string, Sprite>(StringComparer.Ordinal);
            if (frames == null || frames.Count == 0) return result;
            Texture2D candidate = LoadTexture(pngPath);
            if (candidate == null) return result;
            try
            {
                foreach (LordVariantFrame frame in frames)
                {
                    string slotName = frame.SlotName;
                    SpriteSpec spec = Describe(frame);
                    if (result.ContainsKey(slotName) || !FitsInto(spec, candidate.width, candidate.height)) continue;
                    Sprite sprite = Sprite.Create(candidate, spec.Rect, spec.Pivot, spec.PixelsPerUnit, 0, SpriteMeshType.FullRect);
                    result.Add(slotName, sprite);
                    sprite.hideFlags = HideFlags.HideAndDontSave;
                }
                if (result.Count > 0) texture = candidate;
                return result;
            }
            finally
            {
                if (texture == null)
                {
                    foreach (Sprite sprite in result.Values) UnityEngine.Object.Destroy(sprite);
                    UnityEngine.Object.Destroy(candidate);
                }
            }
        }

        /// <summary>Loads a PNG or a block-compressed DDS (e.g. a team-colour mask) as a process-lived texture, or null
        /// when unreadable. Unity main thread only.</summary>
        /// <remarks>DDS files (BC1, BC3 or BC7, rows stored bottom-up, straight alpha like the PNG) go through the
        /// Script Extender's <c>TextureExtensions.LoadDds</c>: the blocks are uploaded as they are and no CPU copy is
        /// kept, so a BC7 atlas needs a quarter of the memory of the same PNG decoded to RGBA32.</remarks>
        public static Texture2D LoadTexture(string pngPath)
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(pngPath); }
            catch (Exception) { return null; }
            if (SHCDESE.Extensions.TextureExtensions.IsDds(bytes))
            {
                Texture2D dds = SHCDESE.Extensions.TextureExtensions.LoadDds(bytes);
                if (dds == null) return null;
                dds.name = "LordVariant_" + Path.GetFileNameWithoutExtension(pngPath);
                dds.wrapMode = TextureWrapMode.Clamp;
                dds.hideFlags = HideFlags.HideAndDontSave;
                return dds;
            }
            Texture2D texture = NewTexture(Path.GetFileNameWithoutExtension(pngPath));
            bool loaded = false;
            try
            {
                // Package atlases and masks are only drawn: keeping no CPU copy saves their full RGBA size in RAM.
                loaded = ImageConversion.LoadImage(texture, bytes, markNonReadable: true);
                return loaded ? texture : null;
            }
            finally
            {
                if (!loaded) UnityEngine.Object.Destroy(texture);
            }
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
