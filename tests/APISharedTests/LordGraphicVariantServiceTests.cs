using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using APIShared;
using APIShared.Presentation;
using APIShared.ScriptExtenderFixes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.EventAPI.Units;
using UnityEngine;

namespace APISharedTests
{
    // The service runs against the production PaintEvents site code bound to stand-in methods (one slot and one
    // stand-in per test, as in PaintEventsTests) and a fake world for owners, lords, vanilla sprites and renderers.
    // Unity renderers cannot be driven in the test host, so renderer sprites and materials go through the world seam.
    [TestClass, DoNotParallelize]
    public sealed class LordGraphicVariantServiceTests
    {
        private const string Service = "APIShared_Serp";
        private static FakeWorld current;

        private static T Fake<T>() where T : class => (T)FormatterServices.GetUninitializedObject(typeof(T));
        private static MethodInfo Target(string name) =>
            typeof(LordGraphicVariantServiceTests).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);

        private struct SelectedSlot { }
        private struct ForeignSlot { }
        private struct ConstructionSlot { }
        private struct BoundarySlot { }
        private struct OrderSlot { }
        private struct WallSlot { }
        private struct WallBodySlot { }
        private struct UnitSlot { }
        private struct IdentitySlot { }
        private struct AnimSlot { }
        private struct AnimBodySlot { }
        private struct CacheWallSlot { }
        private struct CacheBodySlot { }
        private struct ClaimWallSlot { }
        private struct ClaimBodySlot { }
        private struct InactiveWallSlot { }
        private struct InactiveBodySlot { }
        private struct ActiveSlot { }
        private struct PassBodySlot { }
        private struct PassTileSlot { }
        private struct VanillaThrowSlot { }
        private struct KeepIndexSlot { }
        private struct WarmTileSlot { }
        private struct TeamAnimSlot { }
        private struct TeamAnimBodySlot { }
        private struct SpriteAliasSlot { }
        private struct LayerOnlyAnimSlot { }
        private struct LayerOnlyWallSlot { }

        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileActive(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void TilePass(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BodyPass(SpriteRenderer renderer, int file, int image, int colour, bool alt, int chop, int transparency) =>
            current.SetSprite(renderer, current.VanillaOf(file, image));
        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileVanillaThrow(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileKeepIndex(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileWarm(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);

        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileIdentity(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BuildingAnimView(GameMap map, int objectId, int x, int y, int tileX, int tileY, int animLayer, int file, int image,
            int colour, int transparency, int delay, bool hasSubSpecial, int halfPixelX, int halfPixelY) =>
            BodyInAnim(current.RendererOf(objectId), file, image, colour, false, 0, transparency);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BodyInAnim(SpriteRenderer renderer, int file, int image, int colour, bool alt, int chop, int transparency) =>
            current.SetSprite(renderer, current.VanillaOf(file, image));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WallCached(GameMap map, int objectId, int x, int y, float height, int image, int xoffset)
        {
            if (paintBodyInWall) BodyInCachedWall(current.RendererOf(objectId), 54, image, 0, false, 0, 0);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BodyInCachedWall(SpriteRenderer renderer, int file, int image, int colour, bool alt, int chop, int transparency) =>
            current.SetSprite(renderer, current.VanillaOf(file, image));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WallClaimed(GameMap map, int objectId, int x, int y, float height, int image, int xoffset) =>
            BodyInClaimedWall(current.RendererOf(objectId), 54, image, 0, false, 0, 0);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BodyInClaimedWall(SpriteRenderer renderer, int file, int image, int colour, bool alt, int chop, int transparency) =>
            current.SetSprite(renderer, current.VanillaOf(file, image));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WallInactive(GameMap map, int objectId, int x, int y, float height, int image, int xoffset)
        {
            if (paintBodyInWall) BodyInInactiveWall(current.RendererOf(objectId), 54, image, 0, false, 0, 0);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BodyInInactiveWall(SpriteRenderer renderer, int file, int image, int colour, bool alt, int chop, int transparency) =>
            current.SetSprite(renderer, current.VanillaOf(file, image));

        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileSelected(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileForeign(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileConstruction(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void TileBoundary(GameMapTile tile, int file, int image, int light) => tile.tileImage = current.VanillaOf(file, image);
        [MethodImpl(MethodImplOptions.NoInlining)] private static Sprite ChevronOrder(GameMapTile tile, int file, int image) => current.VanillaOf(file, image);
        private static bool paintBodyInWall;
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WallFallback(GameMap map, int objectId, int x, int y, float height, int image, int xoffset)
        {
            // Like GameMap.addUpdateWallFillin: the renderer is painted only on creation or image change.
            if (paintBodyInWall) BodyInWall(current.RendererOf(objectId), 54, image, 0, false, 0, 0);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BodyInWall(SpriteRenderer renderer, int file, int image, int colour, bool alt, int chop, int transparency) =>
            current.SetSprite(renderer, current.VanillaOf(file, image));
        // SetBodySprite draws image - 1 for unit files (SpriteMapping.getBodyImage); the service matches the sprite itself.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BodyUnit(SpriteRenderer renderer, int file, int image, int colour, bool alt, int chop, int transparency) =>
            current.SetSprite(renderer, current.VanillaOf(file, image - 1));

        private static PaintRegistry<TileGraphicPaint> TileSite<TSlot>(string standIn) where TSlot : struct
        {
            TileGraphicSite<TSlot>.Bind(PaintBinding.StandIn(() => Target(standIn), typeof(void), PaintCalls.TileGraphicSignature));
            return TileGraphicSite<TSlot>.Registry;
        }

        private static PaintRegistry<BodySpritePaint> BodySite<TSlot>(string standIn) where TSlot : struct
        {
            BodySpriteSite<TSlot>.Bind(PaintBinding.StandIn(() => Target(standIn), typeof(void), PaintCalls.BodySignature), null);
            return BodySpriteSite<TSlot>.Registry;
        }

        private static Sprite NewSprite() => Fake<Sprite>();

        private static GameMapTile TileAt(int x, int y)
        {
            var tile = Fake<GameMapTile>();
            tile.gameMapX = x;
            tile.gameMapY = y;
            return tile;
        }

        private static void Visible(GameMapTile tile, int file, int image, PaintCalls.TileGraphic standIn) =>
            TileGraphicPassRuntime.Invoke(tile, file, image, 0, TileGraphicPass.VisibleTile, standIn);

        private static LordVariantPackage Package(string name, LordVariantSelector selector, params (int file, int image, Sprite sprite)[] sprites) =>
            new LordVariantPackage(name, selector, sprites.ToDictionary(s => (s.file, s.image), s => s.sprite));

        private static LordVariantPackage Package(string name, LordVariantSelector selector, int ownerRadius, params (int file, int image, Sprite sprite)[] sprites) =>
            new LordVariantPackage(name, selector, sprites.ToDictionary(s => (s.file, s.image), s => s.sprite), null, ownerRadius);

        private static LordVariantSelector Ai(params string[] lords) => new LordVariantSelector(aiLords: lords);

        private static LordGraphicVariantService NewService(FakeWorld world)
        {
            current = world;
            return new LordGraphicVariantService(world, world.Sources(), () => world.Frame);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TileWithAlias(GameMapTile tile, int file, int image, int light) =>
            tile.tileImage = current.VanillaOf(file, image);

        [TestMethod]
        public void PaintRequestDistinguishesCanonicalSpriteFromItsAppendedAlias()
        {
            int file = (int)SHCDESE.Interop.GM.GM_CHURCHS;
            const int original = 5, appended = 1024;
            var world = new FakeWorld { Tile = TileSite<SpriteAliasSlot>(nameof(TileWithAlias)) };
            Sprite vanilla = world.AddVanilla(file, original), variant = NewSprite();
            world.Vanilla[(file, appended)] = vanilla;
            var index = new LordVariantSpriteIndex<Sprite>(file + 1, LordVariantReferenceComparer<Sprite>.Instance);
            index.Add(file, original, vanilla, false, "tile_churches 5",
                LordVariantSpriteIndex<Sprite>.SlotEvidence.Canonical);
            index.Add(file, appended, vanilla, false, "tile_churches 5",
                LordVariantSpriteIndex<Sprite>.SlotEvidence.Alias);
            world.ExactSlotIndex = index;
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("alias", Ai("SK_ABBOT"), (file, original, variant)),
                out string reason), reason);
            var tile = TileAt(100, 100);

            Visible(tile, file, appended, TileWithAlias);
            Assert.AreSame(vanilla, tile.tileImage);
            Visible(tile, file, original, TileWithAlias);
            Assert.AreSame(variant, tile.tileImage);
        }

        [TestMethod]
        public void ReplacesBuildingTileOnlyForSelectedLord()
        {
            var world = new FakeWorld { Tile = TileSite<SelectedSlot>(nameof(TileSelected)) };
            Sprite vanilla = world.AddVanilla(8, 676), other = world.AddVanilla(8, 677), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Lords[3] = new LordIdentity("", "SK_RAT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            world.Buildings[(120, 120)] = 3;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (8, 676, abbotArt)), out string reason), reason);
            Assert.AreEqual("", reason);

            GameMapTile abbotTile = TileAt(100, 100), ratTile = TileAt(120, 120), abbotOther = TileAt(100, 100);
            Visible(abbotTile, 8, 676, TileSelected);
            Visible(ratTile, 8, 676, TileSelected);
            Visible(abbotOther, 8, 677, TileSelected);

            Assert.AreSame(abbotArt, abbotTile.tileImage);
            Assert.AreSame(vanilla, ratTile.tileImage, "Another lord keeps the vanilla tile.");
            Assert.AreSame(other, abbotOther.tileImage, "Images without a variant stay vanilla.");
            Assert.AreEqual(1, world.MissionObservers, "The mission lifecycle is observed once.");
        }

        [TestMethod]
        public void LeavesForeignClaimUntouched()
        {
            var world = new FakeWorld { Tile = TileSite<ForeignSlot>(nameof(TileForeign)) };
            world.AddVanilla(8, 676);
            Sprite keptVanilla = world.AddVanilla(8, 677), foreignArt = NewSprite(), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            var observed = new List<string>();
            Assert.IsTrue(world.Tile.TryRegister("foreign.mod", "towers", (ref TileGraphicPaint p) =>
            {
                // 676: replaced; 677: claimed while keeping the vanilla image (exclusive use).
                if (p.Image == 676 && p.TryClaim()) p.Tile.tileImage = foreignArt;
                if (p.Image == 677) p.TryClaim();
            }, 0, new[] { 8 }, false, out string reason), reason);
            Assert.IsTrue(world.Tile.TryRegister("observer.mod", "late", (ref TileGraphicPaint p) => observed.Add(p.ClaimedBy), 200, null, false, out reason), reason);
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (8, 676, abbotArt), (8, 677, NewSprite())), out reason), reason);

            GameMapTile tile = TileAt(100, 100), claimedVanilla = TileAt(100, 100);
            Visible(tile, 8, 676, TileForeign);
            Visible(claimedVanilla, 8, 677, TileForeign);

            Assert.AreSame(foreignArt, tile.tileImage, "A lower order claims first; the service leaves its result.");
            Assert.AreSame(keptVanilla, claimedVanilla.tileImage, "A claim is respected even when the image is still vanilla.");
            CollectionAssert.AreEqual(new[] { "foreign.mod", "foreign.mod" }, observed);
        }

        [TestMethod]
        public void ConstructionReferencePassUntouched()
        {
            var world = new FakeWorld { Tile = TileSite<ConstructionSlot>(nameof(TileConstruction)) };
            Sprite vanilla = world.AddVanilla(8, 676), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (8, 676, abbotArt)), out string reason), reason);
            Assert.IsTrue(world.TilePassEnabled);

            GameMapTile reference = TileAt(100, 100), unknown = TileAt(100, 100), visible = TileAt(100, 100);
            TileGraphicPassRuntime.Invoke(reference, 8, 676, 0, TileGraphicPass.ConstructionReference, TileConstruction);
            TileConstruction(unknown, 8, 676, 0);
            Visible(visible, 8, 676, TileConstruction);

            Assert.AreSame(vanilla, reference.tileImage, "The construction hit-test sprite stays vanilla.");
            Assert.AreSame(vanilla, unknown.tileImage, "Unqualified paints are left alone.");
            Assert.AreSame(abbotArt, visible.tileImage);
        }

        [TestMethod]
        public void WallCornerUsesItsWallsAndAllowsAnExplicitMixedOwnerRule()
        {
            var world = new FakeWorld
            {
                Body = BodySite<WallBodySlot>(nameof(BodyInWall)),
                TilemapSize = 400,
                QuarterTurns = 0
            };
            WallFillinSite<WallSlot>.Bind(PaintBinding.StandIn(() => Target(nameof(WallFallback)), typeof(void), PaintCalls.WallFillinSignature));
            world.WallFillin = WallFillinSite<WallSlot>.Registry;
            Sprite vanilla = world.AddVanilla(54, 47), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            // An unowned tile can still produce default values through the Extender's player APIs.
            world.Lords[0] = new LordIdentity("", "", -1, LordCulture.Unknown, false);
            world.Buildings[(212, 190)] = 2;
            world.Corners[(210, 190)] = Corner(210, 190, 2, 2);
            world.Corners[(208, 194)] = Corner(208, 194, 2, 3);
            LordGraphicVariantService service = NewService(world);
            var allPlayers = new LordVariantSelector(allAi: true, includeHumans: true);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("all", allPlayers, 3, (54, 47, abbotArt)), out string reason), reason);

            // The layer reports tilemap coordinates of the current rotation; the owner lookup starts on the game tile.
            LordTilemapCoordinates.ToTilemap(210, 190, 400, 0, out int tx, out int ty);
            paintBodyInWall = true;
            WallFallback(null, 7, tx, ty, 0f, 47, 0);
            Assert.AreSame(abbotArt, world.SpriteOf(world.RendererOf(7)), "The two detected walls agree on player 2.");
            Assert.AreEqual((210, 190), world.OwnerQueries[0]);

            paintBodyInWall = false;
            WallFallback(null, 7, tx, ty, 0f, 47, 0);
            Assert.AreSame(abbotArt, world.SpriteOf(world.RendererOf(7)), "An update without repaint keeps the variant.");
            Assert.IsTrue(service.TrySetActive("owner.mod", false, out reason), reason);
            WallFallback(null, 7, tx, ty, 0f, 47, 0);
            Assert.AreSame(vanilla, world.SpriteOf(world.RendererOf(7)), "Disabling restores the retained source frame.");
            Assert.IsTrue(service.TrySetActive("owner.mod", true, out reason), reason);

            LordTilemapCoordinates.ToTilemap(208, 194, 400, 0, out tx, out ty);
            paintBodyInWall = true;
            WallFallback(null, 8, tx, ty, 0f, 47, 0);
            Assert.AreSame(vanilla, world.SpriteOf(world.RendererOf(8)), "Mixed owners keep the original with the default rule.");
            Assert.IsTrue(service.TryRegister("explicit.mod",
                Package("mixed", Ai("SK_ABBOT"), (54, 47, abbotArt)).WithWallCornerOwner(c => c.First.OwnerPlayerId),
                out reason), reason);
            WallFallback(null, 9, tx, ty, 0f, 47, 0);
            Assert.AreSame(abbotArt, world.SpriteOf(world.RendererOf(9)));
        }

        [TestMethod]
        public void SetActiveSwitchesAnOwnersPackagesOffAndOn()
        {
            var world = new FakeWorld { Tile = TileSite<ActiveSlot>(nameof(TileActive)) };
            Sprite vanilla = world.AddVanilla(8, 676), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (8, 676, abbotArt)), out string reason), reason);
            GameMapTile Paint() { GameMapTile tile = TileAt(100, 100); Visible(tile, 8, 676, TileActive); return tile; }
            Assert.AreSame(abbotArt, Paint().tileImage);

            Assert.IsTrue(service.TrySetActive("owner.mod", false, out reason), reason);
            Assert.AreEqual("", reason);
            Assert.AreSame(vanilla, Paint().tileImage, "A switched-off owner's packages no longer replace.");

            Assert.IsTrue(service.TrySetActive("owner.mod", true, out reason), reason);
            Assert.AreSame(abbotArt, Paint().tileImage, "Switched on again, the package replaces again.");

            Assert.IsFalse(service.TrySetActive("unknown.mod", false, out reason));
            StringAssert.Contains(reason, "unknown.mod");
            Assert.IsFalse(service.TrySetActive(" ", false, out reason));
            Assert.AreSame(abbotArt, Paint().tileImage, "A refused call changes nothing.");
        }

        [TestMethod]
        public void TilePassIsEnabledOnlyForTileFiles()
        {
            var world = new FakeWorld { Body = BodySite<PassBodySlot>(nameof(BodyPass)), Tile = TileSite<PassTileSlot>(nameof(TilePass)) };
            world.UnitFiles.Add(30);
            world.AddVanilla(30, 12);
            world.AddVanilla(8, 676);
            LordGraphicVariantService service = NewService(world);
            var unitOnly = new LordVariantPackage("units", Ai("SK_ABBOT"),
                new Dictionary<(int file, int image), Sprite> { [(30, 12)] = NewSprite() },
                new Dictionary<int, Texture2D> { [30] = Fake<Texture2D>() });
            Assert.IsTrue(service.TryRegister("owner.mod", unitOnly, out string reason), reason);
            Assert.IsFalse(world.TilePassEnabled, "A package without tile files leaves the shared tile pass alone.");
            Assert.IsTrue(service.TryRegister("owner.mod", Package("tiles", Ai("SK_ABBOT"), (8, 676, NewSprite()), (1024, 1, NewSprite())), out reason), reason);
            Assert.IsTrue(world.TilePassEnabled);
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("owner.mod/tiles") && w.Contains("outside 0..1023")), "Out-of-range files are ignored with one warning.");
        }

        [TestMethod]
        public void UnreadableSpriteIndexIsNeverRebuiltInPaintCallbacks()
        {
            var world = new FakeWorld { Tile = TileSite<VanillaThrowSlot>(nameof(TileVanillaThrow)), ThrowVanilla = true };
            Sprite vanilla = world.AddVanilla(8, 676), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (8, 676, abbotArt)), out string reason), reason);

            for (int i = 0; i < 100; i++)
            {
                GameMapTile tile = TileAt(100, 100);
                Visible(tile, 8, 676, TileVanillaThrow);
                Assert.AreSame(vanilla, tile.tileImage);
            }
            Assert.AreEqual(1, world.VanillaReads, "A failed read is not repeated within the retry window.");
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("Sprite index unavailable")));
            Assert.AreEqual(0, world.Warnings.Count(w => w.Contains("Paint callback")), "The failure does not escape into the callback.");

            world.ThrowVanilla = false;
            service.RefreshSprites();
            GameMapTile later = TileAt(100, 100);
            Visible(later, 8, 676, TileVanillaThrow);
            Assert.AreEqual(2, world.VanillaReads);
            Assert.AreSame(abbotArt, later.tileImage, "The scheduled refresh makes the frame available.");
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("Sprite index unavailable")));
        }

        [TestMethod]
        public void MissionBoundaryKeepsTheVanillaIndexWhileTheLoaderArraysStay()
        {
            var world = new FakeWorld { Tile = TileSite<KeepIndexSlot>(nameof(TileKeepIndex)) };
            world.AddVanilla(8, 676);
            Sprite abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (8, 676, abbotArt)), out string reason), reason);
            GameMapTile Paint() { GameMapTile tile = TileAt(100, 100); Visible(tile, 8, 676, TileKeepIndex); return tile; }
            Assert.AreSame(abbotArt, Paint().tileImage);
            Assert.AreEqual(1, world.VanillaReads);

            world.Boundary();
            Assert.AreSame(abbotArt, Paint().tileImage);
            Assert.AreEqual(1, world.VanillaReads, "Unchanged loader arrays keep the index across the boundary.");

            world.SourceToken = new object();
            world.Boundary();
            Assert.AreSame(abbotArt, Paint().tileImage);
            Assert.AreEqual(2, world.VanillaReads, "New loader arrays rebuild the index.");
        }

        [TestMethod]
        public void FirstPackageInSelectionOrderWins()
        {
            var world = new FakeWorld();
            ChevronSite<OrderSlot>.Bind(PaintBinding.StandIn(() => Target(nameof(ChevronOrder)), typeof(Sprite), PaintCalls.ChevronSignature));
            world.Chevron = ChevronSite<OrderSlot>.Registry;
            world.AddVanilla(10, 5);
            world.AddVanilla(10, 6);
            Sprite all5 = NewSprite(), all6 = NewSprite(), culture5 = NewSprite(), culture6 = NewSprite(), custom5 = NewSprite(), ai5 = NewSprite();
            world.Lords[2] = new LordIdentity("Kahin", "SK_ABBOT", 7, LordCulture.NonEuropean, true);
            world.Lords[3] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(50, 50)] = 2;
            world.Buildings[(60, 60)] = 3;
            LordGraphicVariantService service = NewService(world);
            // Registered from least to most specific: the stage, not the registration order, decides.
            Assert.IsTrue(service.TryRegister("owner.mod", Package("all", new LordVariantSelector(allAi: true), (10, 5, all5), (10, 6, all6)), out string reason), reason);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("culture", new LordVariantSelector(cultures: new[] { LordCulture.NonEuropean }), (10, 5, culture5), (10, 6, culture6)), out reason), reason);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("ai", Ai("SK_ABBOT"), (10, 5, ai5)), out reason), reason);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("custom", new LordVariantSelector(customLords: new[] { "Kahin" }), (10, 5, custom5)), out reason), reason);
            Assert.IsFalse(service.TryRegister("owner.mod", Package("custom", new LordVariantSelector(allAi: true), (10, 5, NewSprite())), out reason));
            StringAssert.Contains(reason, "already registered");

            GameMapTile kahin = TileAt(50, 50), abbot = TileAt(60, 60);
            Assert.AreSame(custom5, ChevronOrder(kahin, 10, 5), "The custom lord's package comes first.");
            Assert.AreSame(culture6, ChevronOrder(kahin, 10, 6), "An image the first package lacks falls to the next stage.");
            Assert.AreSame(ai5, ChevronOrder(abbot, 10, 5), "Without a custom name the AI lord stage applies.");
            Assert.AreSame(all6, ChevronOrder(abbot, 10, 6));
        }

        [TestMethod]
        public void UnitGroupWithoutMaskIsSkippedWithWarning()
        {
            var world = new FakeWorld { Body = BodySite<UnitSlot>(nameof(BodyUnit)) };
            world.UnitFiles.Add(30);
            world.AddVanilla(30, 12);
            Sprite unclassified = world.AddVanilla(31, 4);
            Sprite masked = NewSprite(), plain = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            LordGraphicVariantService service = NewService(world);

            Assert.IsFalse(service.TryRegister("owner.mod", Package("plain", Ai("SK_ABBOT"), (30, 12, plain)), out string reason));
            StringAssert.Contains(reason, "no usable sprites");
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("file 30") && w.Contains("no team-colour mask")));
            // A unit file the group table does not classify is still skipped at paint time.
            Assert.IsTrue(service.TryRegister("owner.mod", Package("unclassified", Ai("SK_ABBOT"), (31, 4, plain)), out reason), reason);
            var withMask = new LordVariantPackage("masked", Ai("SK_ABBOT"),
                new Dictionary<(int file, int image), Sprite> { [(30, 12)] = masked },
                new Dictionary<int, Texture2D> { [30] = Fake<Texture2D>() });
            Assert.IsTrue(service.TryRegister("owner.mod", withMask, out reason), reason);
            Assert.IsNotNull(world.Bindings, "Packages with masks observe unit visuals.");

            SpriteRenderer soldier = Fake<SpriteRenderer>(), stranger = Fake<SpriteRenderer>(), other = Fake<SpriteRenderer>();
            world.Bindings.Bind(soldier, 501);
            world.Bindings.Bind(other, 502);
            world.UnitOwners[501] = 2;
            world.UnitOwners[502] = 2;
            BodyUnit(soldier, 30, 13, 1, false, 9, 0);
            BodyUnit(stranger, 30, 13, 1, false, 0, 0);
            BodyUnit(other, 31, 5, 1, false, 0, 0);
            BodyUnit(other, 31, 5, 1, false, 0, 0);

            Assert.AreSame(masked, world.SpriteOf(soldier), "Image 13 draws vanilla frame 12; the sprite itself identifies it.");
            Assert.AreSame(world.Materials[LordGraphicVariantService.ChopIndex(9)], world.MaterialOf(soldier));
            Assert.AreSame(world.VanillaOf(30, 12), world.SpriteOf(stranger), "Renderers without a unit binding stay vanilla.");
            Assert.AreSame(unclassified, world.SpriteOf(other));
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("file 31") && w.Contains("no team-colour mask")), "One warning per package and file.");
        }

        [TestMethod]
        public void MissionBoundaryDropsCachedLordsAndBindings()
        {
            var world = new FakeWorld { Tile = TileSite<BoundarySlot>(nameof(TileBoundary)) };
            Sprite vanilla = world.AddVanilla(8, 676), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (8, 676, abbotArt)), out string reason), reason);
            GameMapTile first = TileAt(100, 100);
            Visible(first, 8, 676, TileBoundary);
            Assert.AreSame(abbotArt, first.tileImage);

            world.Lords[2] = new LordIdentity("", "SK_RAT", 0, LordCulture.European, true);
            GameMapTile cached = TileAt(100, 100);
            Visible(cached, 8, 676, TileBoundary);
            Assert.AreSame(abbotArt, cached.tileImage, "Within a mission the lord is cached.");

            SpriteRenderer renderer = Fake<SpriteRenderer>();
            service.Units.Bind(renderer, 9);
            world.Boundary();
            GameMapTile next = TileAt(100, 100);
            Visible(next, 8, 676, TileBoundary);
            Assert.AreSame(vanilla, next.tileImage, "A new mission reads the lord again.");
            service.Units.Bind(Fake<SpriteRenderer>(), 10);
            Assert.AreEqual(1, service.Units.Count, "Bindings of the previous mission are dropped.");
        }

        [TestMethod]
        public void BuildingAnimLayerUsesTheInvertedTileInSouthAndWestViews()
        {
            var world = new FakeWorld { Body = BodySite<AnimBodySlot>(nameof(BodyInAnim)), TilemapSize = 400 };
            BuildingAnimSite<AnimSlot>.Bind(PaintBinding.StandIn(() => Target(nameof(BuildingAnimView)), typeof(void), PaintCalls.BuildingAnimSignature));
            world.BuildingAnim = BuildingAnimSite<AnimSlot>.Registry;
            Sprite vanilla = world.AddVanilla(40, 7), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Lords[3] = new LordIdentity("", "SK_RAT", 0, LordCulture.European, true);
            world.Buildings[(150, 160)] = 2;
            world.Buildings[(170, 171)] = 2;
            world.Buildings[(180, 181)] = 3;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (40, 7, abbotArt)), out string reason), reason);

            // tile_x/tile_y of addUpdateBuildingAnim are sourceMap offsets; garbage there must not matter.
            world.QuarterTurns = 2;
            LordTilemapCoordinates.ToTilemap(150, 160, 400, 2, out int tx, out int ty);
            BuildingAnimView(null, 31, tx, ty, 999, 999, 0, 40, 7, 1, 0, 0, false, 0, 0);
            Assert.AreSame(abbotArt, world.SpriteOf(world.RendererOf(31)));
            Assert.AreEqual((150, 160), world.OwnerQueries[0]);

            world.QuarterTurns = 3;
            LordTilemapCoordinates.ToTilemap(170, 171, 400, 3, out tx, out ty);
            BuildingAnimView(null, 32, tx, ty, 999, 999, 0, 40, 7, 1, 0, 0, false, 0, 0);
            Assert.AreSame(abbotArt, world.SpriteOf(world.RendererOf(32)));
            LordTilemapCoordinates.ToTilemap(180, 181, 400, 3, out tx, out ty);
            BuildingAnimView(null, 33, tx, ty, 999, 999, 0, 40, 7, 1, 0, 0, false, 0, 0);
            Assert.AreSame(vanilla, world.SpriteOf(world.RendererOf(33)), "Another lord's animation stays vanilla.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TeamAnimView(GameMap map, int objectId, int x, int y, int tileX, int tileY, int animLayer, int file, int image,
            int colour, int transparency, int delay, bool hasSubSpecial, int halfPixelX, int halfPixelY) =>
            BodyInTeamAnim(current.RendererOf(objectId), file, image, colour, false, 0, transparency);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BodyInTeamAnim(SpriteRenderer renderer, int file, int image, int colour, bool alt, int chop, int transparency) =>
            current.SetSprite(renderer, current.VanillaOf(file, image));

        // Building animations such as anim_windmill are drawn with team colour: a code-built package without a mask
        // is reported once and stays vanilla, a package with a mask is drawn with the mask's team material.
        [TestMethod]
        public void TeamColourAnimationsUseTheMaskAndWarnWithoutOne()
        {
            const int windmill = 26;
            var world = new FakeWorld { Body = BodySite<TeamAnimBodySlot>(nameof(BodyInTeamAnim)), TilemapSize = 400 };
            BuildingAnimSite<TeamAnimSlot>.Bind(PaintBinding.StandIn(() => Target(nameof(TeamAnimView)), typeof(void), PaintCalls.BuildingAnimSignature));
            world.BuildingAnim = BuildingAnimSite<TeamAnimSlot>.Registry;
            world.TeamColourFiles.Add(windmill);
            Sprite vanilla = world.AddVanilla(windmill, 3), abbotArt = NewSprite(), ratArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Lords[3] = new LordIdentity("", "SK_RAT", 0, LordCulture.European, true);
            world.Buildings[(150, 150)] = 2;
            world.Buildings[(160, 160)] = 3;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (windmill, 3, abbotArt)), out string reason), reason);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot2", Ai("SK_ABBOT"), (windmill, 4, NewSprite())), out reason), reason);
            var masked = new LordVariantPackage("rat", Ai("SK_RAT"),
                new Dictionary<(int file, int image), Sprite> { [(windmill, 3)] = ratArt },
                new Dictionary<int, Texture2D> { [windmill] = Fake<Texture2D>() });
            Assert.IsTrue(service.TryRegister("owner.mod", masked, out reason), reason);
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("owner.mod/abbot]") && w.Contains("file 26 uses team colour")),
                "One warning per package and file.");
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("owner.mod/abbot2]") && w.Contains("file 26 uses team colour")));
            Assert.AreEqual(0, world.Warnings.Count(w => w.Contains("owner.mod/rat]")));

            LordTilemapCoordinates.ToTilemap(150, 150, 400, 0, out int tx, out int ty);
            TeamAnimView(null, 41, tx, ty, 0, 0, 0, windmill, 3, 1, 0, 0, false, 0, 0);
            Assert.AreSame(vanilla, world.SpriteOf(world.RendererOf(41)), "Without a mask the team-colour image is skipped.");
            LordTilemapCoordinates.ToTilemap(160, 160, 400, 0, out tx, out ty);
            TeamAnimView(null, 42, tx, ty, 0, 0, 0, windmill, 3, 1, 0, 0, false, 0, 0);
            Assert.AreSame(ratArt, world.SpriteOf(world.RendererOf(42)));
            Assert.AreSame(world.Materials[0], world.MaterialOf(world.RendererOf(42)), "The mask's team material is applied.");

            Sprite fallbackArt = NewSprite();
            var fallback = new LordVariantPackage("fallback", Ai("SK_ABBOT"),
                new Dictionary<(int file, int image), Sprite> { [(windmill, 3)] = fallbackArt },
                new Dictionary<int, Texture2D> { [windmill] = Fake<Texture2D>() }, priority: 10);
            Assert.IsTrue(service.TryRegister("owner.mod", fallback, out reason), reason);
            LordTilemapCoordinates.ToTilemap(150, 150, 400, 0, out tx, out ty);
            TeamAnimView(null, 43, tx, ty, 0, 0, 0, windmill, 3, 1, 0, 0, false, 0, 0);
            Assert.AreSame(fallbackArt, world.SpriteOf(world.RendererOf(43)), "A skipped image must not hide a lower-priority image with a mask.");
            Assert.AreSame(world.Materials[0], world.MaterialOf(world.RendererOf(43)));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PaintLayerOnlyAnim(GameMap map, int objectId, int x, int y, int tileX, int tileY,
            int animLayer, int file, int image, int colour, int transparency, int delay, bool hasSubSpecial,
            int halfPixelX, int halfPixelY) =>
            current.SetSprite(current.RendererOf(objectId), current.VanillaOf(file, image));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PaintLayerOnlyWall(GameMap map, int objectId, int x, int y, float height, int image,
            int xoffset) =>
            current.SetSprite(current.RendererOf(objectId), current.VanillaOf(54, image));

        [TestMethod]
        [DataRow(PaintLayer.BuildingAnim, 40)]
        [DataRow(PaintLayer.WallFillin, 54)]
        public void RegistersAndPaintsWhenOnlyOneLayerSiteIsAvailable(PaintLayer layer, int file)
        {
            const int objectId = 31, gameX = 150, gameY = 150;
            int image = layer == PaintLayer.WallFillin ? 47 : 3;
            var world = new FakeWorld();
            GameSprite visual;
            if (layer == PaintLayer.BuildingAnim)
            {
                visual = Fake<BuildingAnim>();
                BuildingAnimSite<LayerOnlyAnimSlot>.Bind(
                    PaintBinding.StandIn(() => Target(nameof(PaintLayerOnlyAnim)), typeof(void), PaintCalls.BuildingAnimSignature),
                    (_, _) => visual);
                world.BuildingAnim = BuildingAnimSite<LayerOnlyAnimSlot>.Registry;
            }
            else
            {
                visual = Fake<WallFillin>();
                WallFillinSite<LayerOnlyWallSlot>.Bind(
                    PaintBinding.StandIn(() => Target(nameof(PaintLayerOnlyWall)), typeof(void), PaintCalls.WallFillinSignature),
                    (_, _) => visual);
                world.WallFillin = WallFillinSite<LayerOnlyWallSlot>.Registry;
            }

            visual.sprRenderer = world.RendererOf(objectId);
            world.AddVanilla(file, image);
            Sprite variant = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            if (layer == PaintLayer.WallFillin)
                world.Corners[(gameX, gameY)] = Corner(gameX, gameY, 2, 2);
            else
                world.Buildings[(gameX, gameY)] = 2;
            LordGraphicVariantService service = NewService(world);

            Assert.IsTrue(service.TryRegister("owner.mod", Package("layer-only", Ai("SK_ABBOT"), (file, image, variant)),
                out string reason), reason);
            Assert.AreEqual(string.Empty, reason);
            LordTilemapCoordinates.ToTilemap(gameX, gameY, world.TilemapSize, 0, out int tx, out int ty);
            if (layer == PaintLayer.BuildingAnim)
                PaintLayerOnlyAnim(null, objectId, tx, ty, 0, 0, 0, file, image, 0, 0, 0, false, 0, 0);
            else
                PaintLayerOnlyWall(null, objectId, tx, ty, 0f, image, 0);
            Assert.AreSame(variant, world.SpriteOf(visual.sprRenderer));
        }

        [TestMethod]
        public void LayerResolutionWithoutVariantIsCachedUntilRetry()
        {
            var world = new FakeWorld { Body = BodySite<CacheBodySlot>(nameof(BodyInCachedWall)), TilemapSize = 400 };
            WallFillinSite<CacheWallSlot>.Bind(PaintBinding.StandIn(() => Target(nameof(WallCached)), typeof(void), PaintCalls.WallFillinSignature));
            world.WallFillin = WallFillinSite<CacheWallSlot>.Registry;
            Sprite vanilla = world.AddVanilla(54, 47);
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), 3, (54, 47, NewSprite())), out string reason), reason);
            LordTilemapCoordinates.ToTilemap(300, 300, 400, 0, out int tx, out int ty);

            paintBodyInWall = true;
            WallCached(null, 5, tx, ty, 0f, 47, 0);
            int once = world.OwnerQueries.Count;
            Assert.AreEqual(1, once, "Exactly one wall-corner lookup.");
            paintBodyInWall = false;
            for (int i = 0; i < 20; i++) WallCached(null, 5, tx, ty, 0f, 47, 0);
            Assert.AreEqual(once, world.OwnerQueries.Count, "Unchanged updates do not search again.");

            world.Corners[(300, 300)] = Corner(300, 300, 2, 2);
            world.Frame += LordIdentityReader.RetryFrames;
            WallCached(null, 5, tx, ty, 0f, 47, 0);
            Assert.AreNotSame(vanilla, world.SpriteOf(world.RendererOf(5)), "After the retry interval the renderer uses the newly resolved walls.");
        }

        [TestMethod]
        public void LayerPathLeavesForeignClaims()
        {
            var world = new FakeWorld { Body = BodySite<ClaimBodySlot>(nameof(BodyInClaimedWall)), TilemapSize = 400 };
            WallFillinSite<ClaimWallSlot>.Bind(PaintBinding.StandIn(() => Target(nameof(WallClaimed)), typeof(void), PaintCalls.WallFillinSignature));
            world.WallFillin = WallFillinSite<ClaimWallSlot>.Registry;
            Sprite vanilla = world.AddVanilla(54, 47), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Corners[(200, 200)] = Corner(200, 200, 2, 2);
            // Exclusive claims that keep the vanilla image: on the nested body paint (object 21) and on the layer (22).
            Assert.IsTrue(world.Body.TryRegister("foreign.mod", "body", (ref BodySpritePaint p) => { if (p.Layer.ObjectId == 21) p.TryClaim(); },
                0, null, false, out string reason), reason);
            Assert.IsTrue(world.WallFillin.TryRegister("foreign.mod", "wall", (ref LayerPaint p) => { if (p.ObjectId == 22) p.TryClaim(); },
                0, null, true, out reason), reason);
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (54, 47, abbotArt)), out reason), reason);
            LordTilemapCoordinates.ToTilemap(200, 200, 400, 0, out int tx, out int ty);

            foreach (int objectId in new[] { 21, 22, 23 }) WallClaimed(null, objectId, tx, ty, 0f, 47, 0);

            Assert.AreSame(vanilla, world.SpriteOf(world.RendererOf(21)), "A claimed nested body paint is not replaced by the layer callback.");
            Assert.AreSame(vanilla, world.SpriteOf(world.RendererOf(22)), "A claimed layer update is left alone.");
            Assert.AreSame(abbotArt, world.SpriteOf(world.RendererOf(23)));
        }

        [TestMethod]
        public void InactiveLayerRepaintsSkipSpriteIdentificationAndPreserveClaims()
        {
            const int repainted = 21, claimed = 22, unchanged = 23;
            var world = new FakeWorld { Body = BodySite<InactiveBodySlot>(nameof(BodyInInactiveWall)) };
            var visuals = new Dictionary<int, WallFillin>();
            foreach (int id in new[] { repainted, claimed, unchanged })
            {
                var visual = Fake<WallFillin>();
                visual.sprRenderer = world.RendererOf(id);
                visuals.Add(id, visual);
            }
            WallFillinSite<InactiveWallSlot>.Bind(
                PaintBinding.StandIn(() => Target(nameof(WallInactive)), typeof(void), PaintCalls.WallFillinSignature),
                (_, id) => visuals[id]);
            world.WallFillin = WallFillinSite<InactiveWallSlot>.Registry;
            Sprite vanilla = world.AddVanilla(54, 47), variant = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Corners[(200, 200)] = Corner(200, 200, 2, 2);
            var service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (54, 47, variant)), out string reason), reason);
            bool claim = false;
            Assert.IsTrue(world.Body.TryRegister("foreign.mod", "late-body", (ref BodySpritePaint paint) =>
            {
                if (claim && paint.Layer.ObjectId == claimed) paint.TryClaim();
            }, LordGraphicVariants.PaintOrder + 1, new[] { 54 }, false, out reason), reason);
            LordTilemapCoordinates.ToTilemap(200, 200, world.TilemapSize, 0, out int x, out int y);
            void Draw(int id) => WallInactive(null, id, x, y, 0f, 47, 0);
            Sprite SpriteOf(int id) => world.SpriteOf(world.RendererOf(id));

            paintBodyInWall = true;
            foreach (int id in visuals.Keys)
            {
                Draw(id);
                Assert.AreSame(variant, SpriteOf(id));
            }

            Assert.IsTrue(service.TrySetActive("owner.mod", false, out reason), reason);
            int identifications = world.SpriteIdentifications;
            Draw(repainted);
            Draw(claimed);
            paintBodyInWall = false;
            Draw(unchanged);
            // Only a new foreign claim is pending now: every previously applied variant was repainted or restored.
            claim = true;
            paintBodyInWall = true;
            Draw(claimed);
            Assert.AreEqual(identifications, world.SpriteIdentifications,
                "An inactive package does not identify a new source sprite during repaint or restoration.");
            Assert.AreSame(vanilla, SpriteOf(repainted));
            Assert.AreSame(vanilla, SpriteOf(claimed));
            Assert.AreSame(vanilla, SpriteOf(unchanged), "A layer-only update restores the previous source.");

            Assert.IsTrue(service.TrySetActive("owner.mod", true, out reason), reason);
            paintBodyInWall = false;
            Draw(repainted);
            Draw(claimed);
            Assert.AreSame(variant, SpriteOf(repainted), "A layer-only update can resolve the current unclaimed sprite after reactivation.");
            Assert.AreSame(vanilla, SpriteOf(claimed), "Reactivation respects a late body claim made while disabled.");
            claim = false;
            paintBodyInWall = true;
            Draw(claimed);
            Assert.AreSame(variant, SpriteOf(claimed), "A new unclaimed body repaint can replace the sprite again.");
        }

        [TestMethod]
        public void IdentityFailureKeepsVanillaWithoutRepeatedWarnings()
        {
            var world = new FakeWorld { Tile = TileSite<IdentitySlot>(nameof(TileIdentity)), ThrowIdentity = true };
            Sprite vanilla = world.AddVanilla(8, 676);
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            LordGraphicVariantService service = NewService(world);
            Assert.IsTrue(service.TryRegister("owner.mod", Package("abbot", Ai("SK_ABBOT"), (8, 676, NewSprite())), out string reason), reason);

            for (int i = 0; i < 200; i++)
            {
                GameMapTile tile = TileAt(100, 100);
                Visible(tile, 8, 676, TileIdentity);
                Assert.AreSame(vanilla, tile.tileImage);
            }
            Assert.AreEqual(1, world.IdentityReads, "A failed identity is not probed again within the retry interval.");
            world.Frame += LordIdentityReader.RetryFrames;
            for (int i = 0; i < 50; i++) Visible(TileAt(100, 100), 8, 676, TileIdentity);
            Assert.AreEqual(2, world.IdentityReads);
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("lord table unavailable")));
            Assert.AreEqual(0, world.Warnings.Count(w => w.Contains("Paint callback")), "Identity failures are not callback failures.");
        }

        // AGENTS.md "IL/allocation regressions for fast returns": after warm-up, replaced, fallback-owned and
        // variant-less tile paints run without allocations (the IL of the callbacks is checked in PaintPerformanceTests).
        [TestMethod]
        public void TilePaintsAllocateNothingAfterWarmup()
        {
            var world = new FakeWorld { Tile = TileSite<WarmTileSlot>(nameof(TileWarm)), RecordOwnerQueries = false };
            world.AddVanilla(8, 676);
            world.AddVanilla(8, 677);
            Sprite abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            LordGraphicVariantService service = NewService(world);
            var package = new LordVariantPackage("abbot", Ai("SK_ABBOT"),
                new Dictionary<(int, int), Sprite> { [(8, 676)] = abbotArt },
                resolveOwner: (x, y) => x == 102 && y == 100 ? 2 : 0);
            Assert.IsTrue(service.TryRegister("owner.mod", package, out string reason), reason);
            GameMapTile owned = TileAt(100, 100), fallback = TileAt(102, 100), plain = TileAt(100, 100), far = TileAt(200, 200);
            void Run(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    Visible(owned, 8, 676, TileWarm);
                    Visible(fallback, 8, 676, TileWarm);
                    Visible(plain, 8, 677, TileWarm);
                    Visible(far, 8, 676, TileWarm);
                }
            }
            Run(200);
            Assert.AreSame(abbotArt, owned.tileImage);
            Assert.AreSame(abbotArt, fallback.tileImage);
            long best = long.MaxValue;
            for (int sample = 0; sample < 5; sample++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                Run(2000);
                best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            Assert.AreEqual(0L, best, "Tile paints allocate after warm-up.");
        }

        [TestMethod]
        public void UnitVisualInterpolateHandlerStaysTransient()
        {
            MethodInfo handler = typeof(LordVariantGameWorld).GetMethod("OnVisualInterpolate", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(handler);
            Assert.IsTrue(TransientHandlerAnalysis.IsTransient(handler, typeof(UnitUnityVisualInterpolateEventArgs), InterpolateEventReuseRuntime.IsAllowedGetter),
                "The per-frame handler must keep the pooled interpolate arguments eligible.");
        }

        [TestMethod]
        public void PerPackageOptInAndPriorityPreserveUnknownSpritesAndClaims()
        {
            var world = new FakeWorld { Tile = new PaintRegistry<TileGraphicPaint>("fixture", () => null) };
            Sprite vanilla = world.AddVanilla(8, 676);
            Sprite extender = NewSprite(), foreign = NewSprite(), background = NewSprite(), winner = NewSprite();
            world.ExtenderSlots[extender] = (8, 676);
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            var service = NewService(world);
            var target = TileAt(100, 100);
            Sprite Paint(Sprite source)
            {
                target.tileImage = source;
                var entries = world.Tile.ForFile(8);
                var paint = new TileGraphicPaint(target, 8, 676, 0, entries, TileGraphicPass.VisibleTile);
                world.Tile.Notify(entries, ref paint);
                return target.tileImage;
            }
            LordVariantPackage Pack(string id, Sprite sprite, int priority, bool optIn) =>
                new LordVariantPackage(id, Ai("SK_ABBOT"), new Dictionary<(int, int), Sprite> { [(8, 676)] = sprite },
                    priority: priority, replaceExtenderOverrides: optIn);

            Assert.IsTrue(service.TryRegister("z.mod", Pack("background", background, 2, false), out string reason), reason);
            Assert.AreSame(extender, Paint(extender));
            Assert.AreEqual(0, world.OwnerQueries.Count, "A protected override does not need a world read.");
            Assert.AreSame(background, Paint(vanilla));
            Assert.IsTrue(service.TryRegister("a.mod", Pack("priority", winner, 1, true), out reason), reason);
            Assert.AreSame(winner, Paint(extender));
            Assert.AreSame(winner, Paint(vanilla));
            Assert.AreSame(foreign, Paint(foreign));
            Assert.IsTrue(world.Tile.TryRegister("other.mod", "claim", (ref TileGraphicPaint paint) => paint.TryClaim(),
                0, null, false, out reason), reason);
            Assert.AreSame(extender, Paint(extender));
        }

        [TestMethod]
        public void NearbyBuildingDoesNotAssignGroundOwner()
        {
            var world = new FakeWorld { Tile = new PaintRegistry<TileGraphicPaint>("fixture", () => null) };
            Sprite source = world.AddVanilla(8, 676);
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            var service = NewService(world);
            Assert.IsTrue(service.TryRegister("a.mod", Package("short", Ai("SK_ABBOT"), 1, (8, 676, NewSprite())), out string reason), reason);
            var tile = TileAt(103, 100);
            tile.tileImage = source;
            var entries = world.Tile.ForFile(8);
            var paint = new TileGraphicPaint(tile, 8, 676, 0, entries, TileGraphicPass.VisibleTile);
            world.Tile.Notify(entries, ref paint);
            Assert.AreSame(source, tile.tileImage);
        }

        private static GroundOwnerMap ScannedMap(int radius, params (int x, int y, int owner)[] buildings)
        {
            var grid = new GroundOwnerGrid(120, 120, radius);
            for (int y = 0; y < grid.Height; y++)
                for (int x = 0; x < grid.Width; x++) grid.SetPlayableTile(x, y, 0);
            foreach (var b in buildings) grid.SetPlayableTile(b.x, b.y, b.owner);
            while (!grid.Step(1024)) { }
            var map = new GroundOwnerMap(radius, request => request.Publish(null));
            map.Publish(grid.Complete());
            return map;
        }

        private static Sprite PaintGround(FakeWorld world, int x, int y, Sprite source)
        {
            var tile = TileAt(x, y);
            tile.tileImage = source;
            var entries = world.Tile.ForFile(8);
            var paint = new TileGraphicPaint(tile, 8, 676, 0, entries, TileGraphicPass.VisibleTile);
            world.Tile.Notify(entries, ref paint);
            return tile.tileImage;
        }

        [TestMethod]
        public void OwnerRadiusUsesThePreparedGroundMap()
        {
            var world = new FakeWorld { Tile = new PaintRegistry<TileGraphicPaint>("fixture", () => null) };
            Sprite source = world.AddVanilla(8, 676), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            GroundOwnerMap map = ScannedMap(2, (100, 100, 2));
            var requested = new List<int>();
            current = world;
            var service = new LordGraphicVariantService(world, world.Sources(), () => world.Frame,
                (int radius, out GroundOwnerMap result, out string why) => { requested.Add(radius); result = map; why = ""; return true; });
            Assert.IsTrue(service.TryRegister("a.mod", Package("ground", Ai("SK_ABBOT"), 2, (8, 676, abbotArt)), out string reason), reason);
            CollectionAssert.AreEqual(new[] { 2 }, requested, "The package radius selects the shared map.");
            Assert.AreSame(abbotArt, PaintGround(world, 102, 100, source), "Ground within the radius uses the owner's variant.");
            Assert.AreSame(source, PaintGround(world, 103, 100, source), "Ground outside the radius stays vanilla.");
            Assert.AreEqual(0, world.Warnings.Count(w => w.Contains("ownerRadius")));
            Assert.IsTrue(service.TrySetActive("a.mod", false, out reason), reason);
            Assert.IsFalse(map.IsReady, "Disabling the owner releases the package's request.");
            Assert.AreSame(source, PaintGround(world, 102, 100, source));
            map = ScannedMap(2, (100, 100, 2));
            Assert.IsTrue(service.TrySetActive("a.mod", true, out reason), reason);
            CollectionAssert.AreEqual(new[] { 2, 2 }, requested);
            Assert.AreSame(abbotArt, PaintGround(world, 102, 100, source));
        }

        [TestMethod]
        public void GroundMapTieKeepsVanilla()
        {
            var world = new FakeWorld { Tile = new PaintRegistry<TileGraphicPaint>("fixture", () => null) };
            Sprite source = world.AddVanilla(8, 676);
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Lords[3] = new LordIdentity("", "SK_RAT", 0, LordCulture.European, true);
            GroundOwnerMap map = ScannedMap(3, (100, 100, 2), (104, 100, 3));
            current = world;
            var service = new LordGraphicVariantService(world, world.Sources(), () => world.Frame,
                (int radius, out GroundOwnerMap result, out string why) => { result = map; why = ""; return true; });
            var both = new LordVariantSelector(aiLords: new[] { "SK_ABBOT", "SK_RAT" });
            Assert.IsTrue(service.TryRegister("a.mod", Package("ground", both, 3, (8, 676, NewSprite())), out string reason), reason);
            Assert.AreSame(source, PaintGround(world, 102, 100, source), "Equal distance to two lords leaves the ground vanilla.");
            Assert.AreNotSame(source, PaintGround(world, 101, 100, source));
        }

        [TestMethod]
        public void ResolveOwnerTakesPrecedenceOverOwnerRadius()
        {
            var world = new FakeWorld { Tile = new PaintRegistry<TileGraphicPaint>("fixture", () => null) };
            Sprite source = world.AddVanilla(8, 676), abbotArt = NewSprite();
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            int requests = 0;
            current = world;
            var service = new LordGraphicVariantService(world, world.Sources(), () => world.Frame,
                (int radius, out GroundOwnerMap result, out string why) => { requests++; result = null; why = "unused"; return false; });
            var package = new LordVariantPackage("custom", Ai("SK_ABBOT"),
                new Dictionary<(int, int), Sprite> { [(8, 676)] = abbotArt }, ownerRadius: 4,
                resolveOwner: (x, y) => x == 150 ? 2 : 0);
            Assert.IsTrue(service.TryRegister("a.mod", package, out string reason), reason);
            Assert.AreEqual(0, requests, "A consumer lookup is used as supplied.");
            Assert.AreSame(abbotArt, PaintGround(world, 150, 100, source));
        }

        [TestMethod]
        public void UnavailableGroundMapWarnsAndKeepsGroundVanilla()
        {
            var world = new FakeWorld { Tile = new PaintRegistry<TileGraphicPaint>("fixture", () => null) };
            Sprite source = world.AddVanilla(8, 676);
            world.Lords[2] = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            world.Buildings[(100, 100)] = 2;
            var service = NewService(world);
            Assert.IsTrue(service.TryRegister("a.mod", Package("ground", Ai("SK_ABBOT"), 2, (8, 676, NewSprite())), out string reason), reason);
            Assert.AreEqual(1, world.Warnings.Count(w => w.Contains("a.mod/ground") && w.Contains("ownerRadius 2 unavailable")));
            Assert.AreSame(source, PaintGround(world, 101, 100, source));
        }

        [TestMethod]
        public void OwnerRadiusWithoutTileFilesStartsNoScan()
        {
            var world = new FakeWorld { Tile = new PaintRegistry<TileGraphicPaint>("fixture", () => null) };
            world.AddVanilla(54, 47);
            int requests = 0;
            current = world;
            var service = new LordGraphicVariantService(world, world.Sources(), () => world.Frame,
                (int radius, out GroundOwnerMap result, out string why) => { requests++; result = null; why = ""; return false; });
            service.TryRegister("a.mod", Package("walls", Ai("SK_ABBOT"), 3, (54, 47, NewSprite())), out _);
            Assert.AreEqual(0, requests, "Only ground tiles read the map.");
        }

        [TestMethod]
        public void TilePackageCanMatchStockpileWithoutLordIdentity()
        {
            var world = new FakeWorld { Tile = new PaintRegistry<TileGraphicPaint>("fixture", () => null) };
            Sprite source = world.AddVanilla(8, 676), replacement = NewSprite();
            world.StockpileCells.Add((103, 100));
            var service = NewService(world);
            var variants = new Dictionary<(int, int), Sprite> { [(8, 676)] = replacement };
            var package = LordVariantPackage.CreateForTiles("stockpile",
                t => t.BuildingType == SHCDESE.Interop.eStructs.STRUCT_GOODS_YARD, variants);
            Assert.IsTrue(service.TryRegister("stockpile.mod", package, out string reason), reason);
            var tile = TileAt(103, 100);
            tile.tileImage = source;
            var entries = world.Tile.ForFile(8);
            var paint = new TileGraphicPaint(tile, 8, 676, 0, entries, TileGraphicPass.VisibleTile);
            world.Tile.Notify(entries, ref paint);
            Assert.AreSame(replacement, tile.tileImage);
        }

        private static WorldWallCorner Corner(int x, int y, int firstOwner, int secondOwner) =>
            new WorldWallCorner(new WorldWallCornerTile(x + 1, y, firstOwner),
                new WorldWallCornerTile(x, y + 1, secondOwner), 1, 47);

        private sealed class FakeWorld : ILordVariantWorld
        {
            internal PaintRegistry<TileGraphicPaint> Tile;
            internal PaintRegistry<ChevronPaint> Chevron;
            internal PaintRegistry<BodySpritePaint> Body;
            internal PaintRegistry<LayerPaint> WallFillin, BuildingAnim;
            internal bool ThrowIdentity, ThrowVanilla, RecordOwnerQueries = true;
            internal int IdentityReads, VanillaReads, SpriteIdentifications;
            internal object SourceToken = new object();
            internal readonly Dictionary<int, LordIdentity> Lords = new Dictionary<int, LordIdentity>();
            internal readonly Dictionary<(int x, int y), int> Buildings = new Dictionary<(int x, int y), int>();
            internal readonly List<(int x, int y)> OwnerQueries = new List<(int x, int y)>();
            internal readonly Dictionary<(int file, int image), Sprite> Vanilla = new Dictionary<(int file, int image), Sprite>();
            internal readonly HashSet<int> UnitFiles = new HashSet<int>();
            internal readonly HashSet<int> TeamColourFiles = new HashSet<int>();
            internal readonly Material PlainMaterial = Fake<Material>();
            internal readonly Dictionary<int, int> UnitOwners = new Dictionary<int, int>();
            internal readonly List<string> Warnings = new List<string>();
            internal readonly Material[] Materials = Enumerable.Range(0, 7).Select(_ => Fake<Material>()).ToArray();
            private readonly Dictionary<SpriteRenderer, Sprite> sprites = new Dictionary<SpriteRenderer, Sprite>(LordVariantReferenceComparer<SpriteRenderer>.Instance);
            private readonly Dictionary<SpriteRenderer, Material> materials = new Dictionary<SpriteRenderer, Material>(LordVariantReferenceComparer<SpriteRenderer>.Instance);
            private readonly Dictionary<int, SpriteRenderer> renderers = new Dictionary<int, SpriteRenderer>();
            internal int TilemapSize = 400, QuarterTurns, Frame, MissionObservers;
            internal bool TilePassEnabled;
            internal Action Boundary;
            internal LordVariantUnitBindings Bindings;

            internal Sprite AddVanilla(int file, int image) => Vanilla[(file, image)] = NewSprite();
            internal Sprite VanillaOf(int file, int image) => Vanilla.TryGetValue((file, image), out Sprite s) ? s : null;
            internal SpriteRenderer RendererOf(int objectId) =>
                renderers.TryGetValue(objectId, out SpriteRenderer r) ? r : renderers[objectId] = Fake<SpriteRenderer>();
            internal Sprite SpriteOf(SpriteRenderer renderer) => sprites.TryGetValue(renderer, out Sprite s) ? s : null;
            internal Material MaterialOf(SpriteRenderer renderer) => materials.TryGetValue(renderer, out Material m) ? m : null;

            internal LordIdentitySources Sources() => new LordIdentitySources
            {
                CustomLord = p => Lords[p].CustomLord,
                AiLord = p => Lords[p].AiLord,
                GraphicsType = p => Lords[p].GraphicsType,
                IsAi = p => { IdentityReads++; if (ThrowIdentity) throw new InvalidOperationException("lord table unavailable"); return Lords[p].IsAi; },
                Culture = p => Lords[p].Culture
            };

            public string PaintOwner => Service;
            private static bool Unbound(out string reason) { reason = "not bound in this test"; return false; }
            public bool RegisterTileGraphic(string id, PaintHandler<TileGraphicPaint> handler, int order, int[] files, out string reason) =>
                Tile == null ? Unbound(out reason) : Tile.TryRegister(PaintOwner, id, handler, order, files, false, out reason);
            public bool EnableTileGraphicPass(out string reason) { TilePassEnabled = true; reason = ""; return true; }
            public bool RegisterChevron(string id, PaintHandler<ChevronPaint> handler, int order, int[] files, out string reason) =>
                Chevron == null ? Unbound(out reason) : Chevron.TryRegister(PaintOwner, id, handler, order, files, false, out reason);
            public bool RegisterBodySprite(string id, PaintHandler<BodySpritePaint> handler, int order, int[] files, out string reason) =>
                Body == null ? Unbound(out reason) : Body.TryRegister(PaintOwner, id, handler, order, files, false, out reason);
            public bool RegisterLayer(PaintLayer layer, string id, PaintHandler<LayerPaint> handler, int order, int[] files, out string reason)
            {
                PaintRegistry<LayerPaint> site = layer == PaintLayer.WallFillin ? WallFillin : layer == PaintLayer.BuildingAnim ? BuildingAnim : null;
                return site == null ? Unbound(out reason) : site.TryRegister(PaintOwner, id, handler, order, files, true, out reason);
            }
            public string ObserveMissions(Action boundary) { MissionObservers++; Boundary = boundary; return null; }
            public string ObserveUnitVisuals(LordVariantUnitBindings bindings) { Bindings = bindings; return null; }
            internal readonly Dictionary<(int, int), WorldWallCorner> Corners = new Dictionary<(int, int), WorldWallCorner>();
            internal readonly HashSet<(int, int)> StockpileCells = new HashSet<(int, int)>();

            public bool TryReadTile(int gameX, int gameY, out WorldTileInfo tile)
            {
                if (RecordOwnerQueries) OwnerQueries.Add((gameX, gameY));
                bool isStockpile = StockpileCells.Contains((gameX, gameY));
                Buildings.TryGetValue((gameX, gameY), out int owner);
                tile = isStockpile
                    ? new WorldTileInfo(1, SHCDESE.Interop.Enums.TilePropertyFlag.GoodsyardConnection, 0, 1,
                        SHCDESE.Interop.eStructs.STRUCT_GOODS_YARD, owner)
                    : new WorldTileInfo(1, 0, owner > 0 ? 1 : 0, owner > 0 ? 1 : 0, default, owner);
                return true;
            }

            public bool TryReadWallCorner(int gameX, int gameY, out WorldWallCorner corner)
            {
                if (RecordOwnerQueries) OwnerQueries.Add((gameX, gameY));
                return Corners.TryGetValue((gameX, gameY), out corner);
            }


            public bool TryGetTilemapView(out int tilemapSize, out int quarterTurns) { tilemapSize = TilemapSize; quarterTurns = QuarterTurns; return true; }
            public int UnitOwner(int unitId) => UnitOwners.TryGetValue(unitId, out int owner) ? owner : -1;
            public uint UnitGlobalId(int unitId) => 0;
            private object indexedSource;
            public bool RefreshSpriteIndex()
            {
                if (ReferenceEquals(indexedSource, SourceToken)) return true;
                VanillaReads++;
                if (ThrowVanilla) throw new MissingFieldException("spriteLoader", "gmSprites");
                indexedSource = SourceToken;
                return true;
            }
            internal LordVariantSpriteIndex<Sprite> ExactSlotIndex;

            public bool TryIdentifyPaintSprite(Sprite sprite, PaintSite site, int file, int image,
                out int realSlot, out bool extenderOverride)
            {
                SpriteIdentifications++;
                if (ExactSlotIndex != null)
                {
                    extenderOverride = false;
                    return LordVariantPaintSlots.TryGet(site, file, image, out realSlot) &&
                        ExactSlotIndex.TryIdentifyAtSlot(sprite, file, realSlot, out extenderOverride);
                }

                extenderOverride = ExtenderSlots.TryGetValue(sprite, out var slot) && slot.file == file;
                if (extenderOverride)
                {
                    realSlot = slot.image;
                    return site != PaintSite.Chevron || realSlot == image;
                }
                foreach (var entry in Vanilla)
                    if (entry.Key.file == file && ReferenceEquals(entry.Value, sprite))
                    {
                        realSlot = entry.Key.image;
                        return site != PaintSite.Chevron || realSlot == image;
                    }
                realSlot = -1;
                return false;
            }
            internal readonly Dictionary<Sprite, (int file, int image)> ExtenderSlots =
                new Dictionary<Sprite, (int file, int image)>(LordVariantReferenceComparer<Sprite>.Instance);
            public bool TryResolveSpriteSlot(int file, string frame, out int realSlot) { realSlot = -1; return false; }
            public Material GetMaterial(SpriteRenderer renderer) => MaterialOf(renderer);
            public Color GetColour(SpriteRenderer renderer) => default;
            public void SetColour(SpriteRenderer renderer, Color colour) {}
            public bool TryGetVariantColour(int file, int colour, int transparency, bool teamColour, out Color result)
            { result = default; return true; }
            // As in the game: only files drawn with the plain material have a plain layer material.
            public bool TryGetLayerMaterial(int file, out Material material)
            {
                // Reference test: Unity's == treats the uninitialized test material as null.
                material = TeamColourFiles.Contains(file) ? null : PlainMaterial;
                return !ReferenceEquals(material, null);
            }
            public bool IsUnitFile(int file) => UnitFiles.Contains(file);
            public bool UsesTeamColour(int file) => TeamColourFiles.Contains(file);
            public bool IsTileFile(int file) => !UnitFiles.Contains(file) && file != 54 && file != 40;
            public IReadOnlyDictionary<string, int> GroupFiles() => new Dictionary<string, int>();
            public Sprite GetSprite(SpriteRenderer renderer) => SpriteOf(renderer);
            public void SetSprite(SpriteRenderer renderer, Sprite sprite) => sprites[renderer] = sprite;
            public void SetMaterial(SpriteRenderer renderer, Material material) => materials[renderer] = material;
            public Material[] BuildTeamMaterials(Texture2D mask, out string reason) { reason = ""; return Materials; }
            public void Warn(string message) => Warnings.Add(message);
        }
    }
}
