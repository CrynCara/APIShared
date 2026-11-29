using System;
using UnityEngine;

namespace APIShared.Presentation
{
    // The paint callbacks. Each returns early when the paint is claimed, no package is registered or the drawn
    // sprite is not a vanilla sprite with a variant; only then is the owner resolved. Every callback claims before
    // it writes, changes presentation only and never lets an exception escape into the broker.
    internal sealed partial class LordGraphicVariantService
    {
        private bool Prepare()
        {
            if (packages.Length == 0) return false;
            Sync();
            return true;
        }

        // Building and ground tiles: visible paints only; the construction reference keeps the vanilla sprite.
        internal void OnTile(ref TileGraphicPaint paint)
        {
            if (paint.Pass != TileGraphicPass.VisibleTile || paint.IsClaimed) return;
            GameMapTile tile = paint.Tile;
            if (ReferenceEquals(tile, null)) return;
            try
            {
                if (!Prepare()) return;
                long key = VanillaKey(tile.tileImage, paint.File);
                if (key < 0) return;
                Sprite variant = Pick(OwnerAt(tile.gameMapX, tile.gameMapY), key, false, out _);
                if (ReferenceEquals(variant, null) || !paint.TryClaim()) return;
                tile.tileImage = variant;
            }
            catch (Exception error) { Failed(FailedTile, "tile", error); }
        }

        internal void OnChevron(ref ChevronPaint paint)
        {
            if (paint.IsClaimed) return;
            GameMapTile tile = paint.Tile;
            if (ReferenceEquals(tile, null)) return;
            try
            {
                if (!Prepare()) return;
                long key = VanillaKey(paint.NativeResult, paint.File);
                if (key < 0) return;
                Sprite variant = Pick(OwnerAt(tile.gameMapX, tile.gameMapY), key, false, out _);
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
                        if (paint.IsClaimed) Forget(LayerId(scope.Layer, scope.ObjectId), renderer);
                        else Remember(scope, renderer, paint.File);
                    }
                    return;
                }
                if (paint.IsClaimed) return;
                if (!units.TryGet(renderer, out int unitId)) return;
                long key = VanillaKey(world.GetSprite(renderer), paint.File);
                if (key < 0) return;
                Sprite variant = Pick(world.UnitOwner(unitId), key, true, out LordVariantEntry chosen);
                if (ReferenceEquals(variant, null)) return;
                Material[] materials = MaterialsFor(chosen, paint.File);
                if (materials == null || !paint.TryClaim()) return;
                world.SetSprite(renderer, variant);
                world.SetMaterial(renderer, materials[Math.Min(ChopIndex(paint.ChopFeet), materials.Length - 1)]);
            }
            catch (Exception error) { Failed(FailedBody, "body", error); }
        }

        private void Remember(PaintLayerScope scope, SpriteRenderer renderer, int file)
        {
            long id = LayerId(scope.Layer, scope.ObjectId);
            Sprite current = world.GetSprite(renderer);
            long key = VanillaKey(current, file);
            if (layerByRenderer.TryGetValue(renderer, out long previous) && previous != id) layerRenderers.Remove(previous);
            if (key < 0) { Forget(id, renderer); return; }
            if (layerRenderers.Count >= MaxLayerEntries && !layerRenderers.ContainsKey(id))
            {
                layerRenderers.Clear();
                layerByRenderer.Clear();
            }
            if (layerRenderers.TryGetValue(id, out LayerEntry replaced) && !ReferenceEquals(replaced.Renderer, renderer))
                layerByRenderer.Remove(replaced.Renderer);
            // A (re)paint starts unresolved; the layer callback resolves it once.
            layerRenderers[id] = new LayerEntry { Renderer = renderer, Vanilla = current, Key = key, Image = scope.Image, RetryAt = int.MinValue };
            layerByRenderer[renderer] = id;
        }

        private void Forget(long id, SpriteRenderer renderer)
        {
            if (layerRenderers.TryGetValue(id, out LayerEntry stale) && ReferenceEquals(stale.Renderer, renderer)) layerRenderers.Remove(id);
            layerByRenderer.Remove(renderer);
        }

        // After the update: X/Y are tilemap coordinates of the current view rotation; invert them to the game tile.
        // A resolution without a variant (no owner, foreign lord, incomplete identity) is not repeated for the same
        // position until LordIdentityReader.RetryFrames frames have passed; a repaint (Remember) or a mission
        // boundary or new registration (Sync clears the entries or the version differs) resolves again.
        internal void OnLayer(ref LayerPaint paint)
        {
            if (paint.IsClaimed) return;
            try
            {
                if (!Prepare()) return;
                long id = LayerId(paint.Layer, paint.ObjectId);
                if (!layerRenderers.TryGetValue(id, out LayerEntry entry) || entry.Image != paint.Image) return;
                int frame = now();
                if (entry.Version == seenVersion && entry.X == paint.X && entry.Y == paint.Y && frame < entry.RetryAt) return;
                if (!ReferenceEquals(world.GetSprite(entry.Renderer), entry.Vanilla)) return;
                if (!world.TryGetTilemapView(out int size, out int quarterTurns)) return;
                LordTilemapCoordinates.ToGameTile(paint.X, paint.Y, size, quarterTurns, out int gameX, out int gameY);
                Sprite variant = Pick(OwnerAt(gameX, gameY), entry.Key, false, out _);
                if (ReferenceEquals(variant, null))
                {
                    entry.Version = seenVersion; entry.X = paint.X; entry.Y = paint.Y;
                    entry.RetryAt = frame + LordIdentityReader.RetryFrames;
                    layerRenderers[id] = entry;
                    return;
                }
                if (!paint.TryClaim()) return;
                world.SetSprite(entry.Renderer, variant);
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
            WarnOnce("callback:" + name, "Paint callback " + name + " failed; the vanilla image stays: " + error);
        }
    }
}
