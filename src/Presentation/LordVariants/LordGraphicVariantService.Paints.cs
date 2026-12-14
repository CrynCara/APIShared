using System;
using UnityEngine;

namespace APIShared.Presentation
{
    // The paint callbacks. Each returns early when the paint is claimed, no package is registered or the drawn
    // sprite has no eligible source frame; only then is the owner resolved. Every callback claims before
    // it writes, changes presentation only and never lets an exception escape into the broker.
    internal sealed partial class LordGraphicVariantService
    {
        private bool Prepare(bool retainClaim = false)
        {
            if (!spriteIndexReady || (!activePackages && !retainClaim && layerRenderers.Count == 0)) return false;
            Sync();
            return true;
        }

        // Building and ground tiles: visible paints only; the construction reference keeps the vanilla sprite.
        internal void OnTile(ref TileGraphicPaint paint)
        {
            if (!activePackages || paint.Pass != TileGraphicPass.VisibleTile || paint.IsClaimed) return;
            GameMapTile tile = paint.Tile;
            if (ReferenceEquals(tile, null)) return;
            try
            {
                if (!Prepare()) return;
                if (!TryGetFrame(tile.tileImage, PaintSite.TileGraphic, paint.File, paint.Image, out long key, out bool extenderOverride)) return;
                Sprite variant = PickAt(tile.gameMapX, tile.gameMapY, key, extenderOverride, true, out _);
                if (ReferenceEquals(variant, null) || !paint.TryClaim()) return;
                tile.tileImage = variant;
            }
            catch (Exception error) { Failed(FailedTile, "tile", error); }
        }

        internal void OnChevron(ref ChevronPaint paint)
        {
            if (!activePackages || paint.IsClaimed) return;
            GameMapTile tile = paint.Tile;
            if (ReferenceEquals(tile, null)) return;
            try
            {
                if (!Prepare()) return;
                if (!TryGetFrame(paint.NativeResult, PaintSite.Chevron, paint.File, paint.Image, out long key, out bool extenderOverride)) return;
                Sprite variant = PickAt(tile.gameMapX, tile.gameMapY, key, extenderOverride, false, out _);
                if (!ReferenceEquals(variant, null)) paint.TryReplace(variant);
            }
            catch (Exception error) { Failed(FailedChevron, "chevron", error); }
        }

        // Inside a building-animation or wall fill-in update: remember the renderer for the layer callback, which
        // knows the position. Outside layers: units bound through the Script Extender's visual events.
        internal void OnBody(ref BodySpritePaint paint)
        {
            SpriteRenderer renderer = paint.Renderer;
            if (ReferenceEquals(renderer, null)) return;
            try
            {
                if (!Prepare()) return;
                PaintLayerScope scope = paint.Layer;
                if (scope.IsActive)
                {
                    if (scope.Layer == PaintLayer.BuildingAnim || scope.Layer == PaintLayer.WallFillin)
                    {
                        // Another registration owns this repaint: forget the renderer so the layer callback
                        // cannot replace over that claim later.
                        if (paint.IsClaimed) RememberClaim(scope.Layer, scope.ObjectId, scope.Image, renderer);
                        else if (activePackages) Remember(scope.Layer, scope.ObjectId, scope.Image, renderer, paint.File, paint.Image);
                        else if (layerByRenderer.TryGetValue(renderer, out long previous))
                            Forget(previous, renderer); // The body call already repainted the renderer.
                    }
                    return;
                }
                if (!activePackages || paint.IsClaimed || !units.TryGet(renderer, out int unitId)) return;
                if (!TryGetFrame(world.GetSprite(renderer), PaintSite.BodySprite, paint.File, paint.Image, out long key, out bool extenderOverride)) return;
                LordVariantEntry chosen = null;
                Sprite variant = unitVariantPackages ? PickUnitVariant(unitId, key, extenderOverride, out chosen) : null;
                if (ReferenceEquals(variant, null))
                    variant = Pick(world.UnitOwner(unitId), key, true, extenderOverride, out chosen, warnIfUnmasked: true);
                if (ReferenceEquals(variant, null)) return;
                Material[] materials = MaterialsFor(chosen, paint.File);
                if (materials == null) return;
                Color colour = default;
                if (extenderOverride && !world.TryGetVariantColour(paint.File, paint.Colour, paint.Transparency, true, out colour)) return;
                if (!paint.TryClaim()) return;
                world.SetSprite(renderer, variant);
                world.SetMaterial(renderer, materials[Math.Min(ChopIndex(paint.ChopFeet), materials.Length - 1)]);
                if (extenderOverride) world.SetColour(renderer, colour);
            }
            catch (Exception error) { Failed(FailedBody, "body", error); }
        }

        private void Remember(PaintLayer layer, int objectId, int image, SpriteRenderer renderer, int file, int bodyImage)
        {
            long id = LayerId(layer, objectId);
            Sprite current = world.GetSprite(renderer);
            bool valid = TryGetFrame(current, PaintSite.BodySprite, file, bodyImage, out long key, out bool extenderOverride);
            if (layerByRenderer.TryGetValue(renderer, out long previous) && previous != id) layerRenderers.Remove(previous);
            if (!valid) { Forget(id, renderer); return; }
            if (layerRenderers.TryGetValue(id, out LayerEntry replaced) && !ReferenceEquals(replaced.Renderer, renderer))
                layerByRenderer.Remove(replaced.Renderer);
            StoreLayer(id, new LayerEntry
            {
                Renderer = renderer, Source = current, Key = key, ExtenderOverride = extenderOverride,
                Image = image, RetryAt = int.MinValue
            });
        }

        private void RememberClaim(PaintLayer layer, int objectId, int image, SpriteRenderer renderer)
        {
            long id = LayerId(layer, objectId);
            if (ReferenceEquals(renderer, null) && layerRenderers.TryGetValue(id, out LayerEntry existing))
                renderer = existing.Renderer;
            if (ReferenceEquals(renderer, null)) return;
            if (layerByRenderer.TryGetValue(renderer, out long previous) && previous != id) layerRenderers.Remove(previous);
            if (layerRenderers.TryGetValue(id, out LayerEntry replaced)) layerByRenderer.Remove(replaced.Renderer);
            StoreLayer(id, new LayerEntry { Renderer = renderer, Image = image, Blocked = true });
        }

        private void StoreLayer(long id, LayerEntry entry)
        {
            if (layerRenderers.Count >= MaxLayerEntries && !layerRenderers.ContainsKey(id))
            {
                layerRenderers.Clear();
                layerByRenderer.Clear();
            }
            layerRenderers[id] = entry;
            layerByRenderer[entry.Renderer] = id;
        }

        private void Forget(long id, SpriteRenderer renderer)
        {
            if (layerRenderers.TryGetValue(id, out LayerEntry stale) && ReferenceEquals(stale.Renderer, renderer)) layerRenderers.Remove(id);
            layerByRenderer.Remove(renderer);
        }

        // Vanilla can update position without resetting the SpriteRenderer when the GM slot stays unchanged.
        // Preserve the source pair while this service owns the replacement, including across activation changes.
        internal void OnLayer(ref LayerPaint paint)
        {
            try
            {
                // A late body claim still matters if every previous variant was restored while disabled.
                bool claimed = paint.IsClaimed || paint.HasBodyClaim;
                if (!Prepare(claimed)) return;
                if (claimed)
                {
                    RememberClaim(paint.Layer, paint.ObjectId, paint.Image, paint.Renderer);
                    return;
                }
                long id = LayerId(paint.Layer, paint.ObjectId);
                SpriteRenderer renderer = paint.Renderer;
                if (!layerRenderers.TryGetValue(id, out LayerEntry entry) || entry.Image != paint.Image ||
                    (!ReferenceEquals(renderer, null) && !ReferenceEquals(renderer, entry.Renderer)))
                {
                    if (!activePackages)
                    {
                        if (!ReferenceEquals(entry.Renderer, null)) Forget(id, entry.Renderer);
                        return;
                    }
                    if (ReferenceEquals(renderer, null)) return;
                    Remember(paint.Layer, paint.ObjectId, paint.Image, renderer, paint.File, paint.Image);
                    if (!layerRenderers.TryGetValue(id, out entry)) return;
                }

                if (entry.Blocked) return;
                Sprite current = world.GetSprite(entry.Renderer);
                bool applied = !ReferenceEquals(entry.Applied, null) && ReferenceEquals(current, entry.Applied);
                if (!applied)
                {
                    if (!activePackages)
                    {
                        Forget(id, entry.Renderer);
                        return;
                    }
                    if (!ReferenceEquals(current, entry.Source)) return;
                }
                int frame = now();
                if (applied && (!ReferenceEquals(world.GetMaterial(entry.Renderer), entry.AppliedMaterial) ||
                    (entry.HasAppliedColour && !world.GetColour(entry.Renderer).Equals(entry.AppliedColour)))) return;
                if (entry.Version == seenVersion && entry.X == paint.X && entry.Y == paint.Y && frame < entry.RetryAt)
                {
                    if (applied) paint.TryClaim();
                    return;
                }

                Sprite variant = null;
                Material material = null;
                Color colour = default;
                bool setColour = false;
                if (activePackages && world.TryGetTilemapView(out int size, out int quarterTurns))
                {
                    LordTilemapCoordinates.ToGameTile(paint.X, paint.Y, size, quarterTurns, out int gameX, out int gameY);
                    LordVariantEntry chosen = null;
                    Material plainMaterial = null;
                    bool isBuildingAnimation = paint.Layer == PaintLayer.BuildingAnim;
                    if (isBuildingAnimation)
                    {
                        // An unmasked frame cannot win if this animation has no plain material.
                        bool requireMask = !world.TryGetLayerMaterial(paint.File, out plainMaterial);
                        variant = PickAt(gameX, gameY, entry.Key, entry.ExtenderOverride, false, out chosen, requireMask);
                    }
                    else if (paint.Layer == PaintLayer.WallFillin)
                        variant = PickWallCorner(gameX, gameY, paint.Image, quarterTurns, entry.Key,
                            entry.ExtenderOverride, out chosen);
                    if (!ReferenceEquals(variant, null))
                    {
                        material = applied ? entry.SourceMaterial : world.GetMaterial(entry.Renderer);
                        bool teamColour = chosen.Package.TeamMasks.ContainsKey(paint.File);
                        if (teamColour)
                        {
                            Material[] materials = MaterialsFor(chosen, paint.File);
                            if (materials == null) variant = null;
                            else material = materials[0];
                        }
                        else if (isBuildingAnimation)
                            material = plainMaterial;
                        else if (!world.TryGetLayerMaterial(paint.File, out material))
                            variant = null;
                        if (!ReferenceEquals(variant, null) && entry.ExtenderOverride)
                        {
                            setColour = world.TryGetVariantColour(paint.File, paint.Colour, paint.Transparency, teamColour, out colour);
                            if (!setColour) variant = null;
                        }
                    }
                }
                if (!ReferenceEquals(variant, null) || applied)
                {
                    if (!paint.TryClaim()) return;
                    if (ReferenceEquals(variant, null))
                    {
                        world.SetSprite(entry.Renderer, entry.Source);
                        world.SetMaterial(entry.Renderer, entry.SourceMaterial);
                        if (entry.HasAppliedColour) world.SetColour(entry.Renderer, entry.SourceColour);
                        if (!activePackages)
                        {
                            Forget(id, entry.Renderer);
                            return;
                        }
                        entry.Applied = null;
                    }
                    else
                    {
                        if (!applied)
                        {
                            entry.SourceMaterial = world.GetMaterial(entry.Renderer);
                            entry.SourceColour = world.GetColour(entry.Renderer);
                        }
                        world.SetSprite(entry.Renderer, variant);
                        if (!ReferenceEquals(material, entry.SourceMaterial) || applied) world.SetMaterial(entry.Renderer, material);
                        if (setColour) world.SetColour(entry.Renderer, colour);
                        entry.Applied = variant;
                        entry.AppliedMaterial = material;
                        entry.AppliedColour = colour;
                        entry.HasAppliedColour = setColour;
                    }
                }
                entry.Version = seenVersion;
                entry.X = paint.X;
                entry.Y = paint.Y;
                entry.RetryAt = frame + LordIdentityReader.RetryFrames;
                layerRenderers[id] = entry;
            }
            catch (Exception error) { Failed(FailedLayer, "layer", error); }
        }

        private const int FailedTile = 1, FailedChevron = 2, FailedBody = 4, FailedLayer = 8;
        private int failedSites;

        // Formats only the first failure per site; later failures cost one bit test.
        private void Failed(int site, string name, Exception error)
        {
            if ((failedSites & site) != 0) return;
            failedSites |= site;
            WarnOnce("callback:" + name, "Paint callback " + name + " failed: " + error);
        }
    }
}
