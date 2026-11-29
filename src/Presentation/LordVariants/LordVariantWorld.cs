using System;
using System.Collections.Generic;
using UnityEngine;

namespace APIShared.Presentation
{
    /// <summary>
    /// Everything <see cref="LordGraphicVariantService"/> needs from the game, PaintEvents and the Script Extender
    /// (test seam). Paint-time members run on the Unity main thread and must not throw for missing or destroyed
    /// objects; they return "nothing" instead.
    /// </summary>
    internal interface ILordVariantWorld
    {
        /// <summary>Claim identity of the service's paint registrations.</summary>
        string PaintOwner { get; }
        bool RegisterTileGraphic(string id, PaintHandler<TileGraphicPaint> handler, int order, int[] files, out string reason);
        bool EnableTileGraphicPass(out string reason);
        bool RegisterChevron(string id, PaintHandler<ChevronPaint> handler, int order, int[] files, out string reason);
        bool RegisterBodySprite(string id, PaintHandler<BodySpritePaint> handler, int order, int[] files, out string reason);
        bool RegisterLayer(PaintLayer layer, string id, PaintHandler<LayerPaint> handler, int order, int[] files, out string reason);

        /// <summary>Calls <paramref name="boundary"/> at every mission start and end; null on success, otherwise the reason.</summary>
        string ObserveMissions(Action boundary);
        /// <summary>Feeds renderer-to-unit bindings from the Script Extender's unit visual events; null on success.</summary>
        string ObserveUnitVisuals(LordVariantUnitBindings bindings);

        /// <summary>Owner (&gt; 0) of the building on a game tile, or a value &lt;= 0 without one or outside the map.</summary>
        int BuildingOwnerAt(int gameX, int gameY);
        /// <summary>The live tilemap size and view rotation in quarter turns (0 North .. 3 West); false without a map.</summary>
        bool TryGetTilemapView(out int tilemapSize, out int quarterTurns);
        /// <summary>Controlling player of a unit, or a value &lt;= 0.</summary>
        int UnitOwner(int unitId);
        /// <summary>Visits each loaded vanilla sprite (normal and alternate frames) of a sprite file with the image
        /// number of its name. False while the sprite loader is not ready.</summary>
        bool VisitVanillaSprites(int file, Action<Sprite, int> visit);
        /// <summary>The sprite loader's current normal and alternate sprite arrays of a file (or null), compared by
        /// reference to tell whether an index built from them is still valid.</summary>
        void GetVanillaSources(int file, out object main, out object alternate);
        /// <summary>True for files of unit bodies (Script Extender group names starting with body_).</summary>
        bool IsUnitFile(int file);
        /// <summary>True for files of building and ground tiles (group names starting with tile_), and for every
        /// file while the group names are unavailable.</summary>
        bool IsTileFile(int file);
        /// <summary>Script Extender graphics group names (case-insensitive) to sprite files, or null when unavailable.</summary>
        IReadOnlyDictionary<string, int> GroupFiles();

        Sprite GetSprite(SpriteRenderer renderer);
        void SetSprite(SpriteRenderer renderer, Sprite sprite);
        void SetMaterial(SpriteRenderer renderer, Material material);
        /// <summary>The seven chop-feet team-colour materials for a mask, or null with a reason.</summary>
        Material[] BuildTeamMaterials(Texture2D mask, out string reason);

        void Warn(string message);
    }

    /// <summary>Reference equality for Unity objects: their == treats destroyed and uninitialized objects as equal.</summary>
    internal sealed class LordVariantReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        internal static readonly LordVariantReferenceComparer<T> Instance = new LordVariantReferenceComparer<T>();
        public bool Equals(T x, T y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>
    /// Renderer-to-unit bindings fed by the Script Extender's unit visual events, as SkinTest keeps them. Unity main
    /// thread only; <see cref="Clear"/> runs on the next access after a mission boundary.
    /// </summary>
    internal sealed class LordVariantUnitBindings
    {
        private readonly Dictionary<SpriteRenderer, int> units = new Dictionary<SpriteRenderer, int>(LordVariantReferenceComparer<SpriteRenderer>.Instance);
        private readonly Action sync;

        internal LordVariantUnitBindings(Action sync) { this.sync = sync; }

        internal int Count => units.Count;

        internal void Bind(SpriteRenderer renderer, int unitId)
        {
            if (ReferenceEquals(renderer, null) || unitId <= 0) return;
            sync?.Invoke();
            if (!units.TryGetValue(renderer, out int bound) || bound != unitId) units[renderer] = unitId;
        }

        internal void Unbind(SpriteRenderer renderer)
        {
            if (ReferenceEquals(renderer, null)) return;
            sync?.Invoke();
            units.Remove(renderer);
        }

        internal bool TryGet(SpriteRenderer renderer, out int unitId)
        {
            unitId = 0;
            return !ReferenceEquals(renderer, null) && units.TryGetValue(renderer, out unitId);
        }

        internal void Clear() => units.Clear();
    }
}
