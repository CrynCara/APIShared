using APIShared.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Core.Tests;

[TestClass]
public class DrawnSpriteQueryTests
{
    private sealed class FakeSprite(string name, string texture)
    {
        public string Name { get; } = name;
        public string Texture { get; } = texture;
    }

    // Stands in for the game: a Vanilla GM table plus whatever the tilemap or unit renderer currently shows.
    private sealed class FakeScene : IDrawnSpriteScene<FakeSprite>
    {
        public string Ready;
        public FakeSprite[][] Primary = new FakeSprite[3][];
        public FakeSprite[][] Alternate = new FakeSprite[3][];
        public readonly Dictionary<(int x, int y, DrawnSpriteLayer layer), FakeSprite> Tiles = new();
        public readonly Dictionary<int, FakeSprite> Units = new();
        // The sprite objects the game itself loaded; mod art is never among them.
        public readonly HashSet<FakeSprite> GameSprites = new();
        public bool TablesMissing, Throw;
        public int TileLookups, UnitLookups;

        public string CheckReady() => Ready;

        public bool TryGetTileSprite(int gameX, int gameY, DrawnSpriteLayer layer, out FakeSprite sprite, out string reason)
        {
            TileLookups++;
            if (Throw) throw new InvalidOperationException("tilemap destroyed");
            if (gameX > 500) { sprite = null; reason = "outside the current map"; return false; }
            Tiles.TryGetValue((gameX, gameY, layer), out sprite);
            reason = sprite == null ? "nothing drawn" : string.Empty;
            return sprite != null;
        }

        public bool TryGetUnitSprite(int unitId, out FakeSprite sprite, out string reason)
        {
            UnitLookups++;
            if (Throw) throw new InvalidOperationException("renderer destroyed");
            Units.TryGetValue(unitId, out sprite);
            reason = sprite == null ? "not drawn" : string.Empty;
            return sprite != null;
        }

        public bool TryGetVanillaSprites(out FakeSprite[][] primary, out FakeSprite[][] alternate,
            out ICollection<FakeSprite> gameSprites, out string reason)
        {
            gameSprites = TablesMissing ? null : GameSprites;
            primary = TablesMissing ? null : Primary;
            alternate = TablesMissing ? null : Alternate;
            reason = TablesMissing ? "loader missing" : string.Empty;
            return !TablesMissing;
        }

        public string SpriteName(FakeSprite sprite) => sprite.Name;
        public string TextureName(FakeSprite sprite) => sprite.Texture;
    }

    private static readonly FakeSprite Fountain = new("tile_churches 012", "churches_atlas");
    private static readonly FakeSprite Walk = new("body_lord-7", "lord_atlas");
    private static readonly FakeSprite WalkAlternate = new("body_lord-7x", "lord_atlas");

    private static FakeScene Scene()
    {
        var scene = new FakeScene();
        scene.Primary[2] = [null, null, null, null, null, null, null, null, null, null, null, null, Fountain];
        scene.Primary[1] = [null, null, null, null, null, null, null, Walk];
        scene.Alternate[1] = [null, null, null, null, null, null, null, WalkAlternate];
        scene.GameSprites.UnionWith([Fountain, Walk, WalkAlternate]);
        return scene;
    }

    [TestMethod]
    public void VanillaTileSpriteReportsItsFileImageNamesAndLayer()
    {
        var scene = Scene();
        scene.Tiles[(100, 200, DrawnSpriteLayer.Tile)] = Fountain;
        Assert.IsTrue(DrawnSpriteQuery.TryTile(scene, 100, 200, DrawnSpriteLayer.Tile, out var info, out string reason));
        Assert.AreEqual(string.Empty, reason);
        Assert.IsTrue(info.IsVanilla);
        Assert.AreEqual(2, info.File);
        Assert.AreEqual(12, info.Image);
        Assert.AreEqual("tile_churches 012", info.SpriteName);
        Assert.AreEqual("churches_atlas", info.TextureName);
        Assert.AreEqual(DrawnSpriteLayer.Tile, info.Layer);
    }

    [TestMethod]
    public void ForeignVariantWithTheVanillaNameIsNotVanilla()
    {
        var scene = Scene();
        scene.Tiles[(100, 200, DrawnSpriteLayer.Tile)] = new FakeSprite("tile_churches 012", "package_atlas");
        Assert.IsTrue(DrawnSpriteQuery.TryTile(scene, 100, 200, DrawnSpriteLayer.Tile, out var info, out _));
        Assert.IsFalse(info.IsVanilla, "Identity decides, not the sprite name.");
        Assert.AreEqual(-1, info.File);
        Assert.AreEqual(-1, info.Image);
        Assert.AreEqual("tile_churches 012", info.SpriteName);
        Assert.AreEqual("package_atlas", info.TextureName);
    }

    [TestMethod]
    public void ChevronLayerIsQueriedSeparatelyFromTheTileImage()
    {
        var scene = Scene();
        scene.Tiles[(10, 10, DrawnSpriteLayer.Tile)] = Fountain;
        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 10, 10, DrawnSpriteLayer.Chevron, out var info, out string reason));
        Assert.IsNull(info);
        Assert.AreEqual("nothing drawn", reason);
        scene.Tiles[(10, 10, DrawnSpriteLayer.Chevron)] = Walk;
        Assert.IsTrue(DrawnSpriteQuery.TryTile(scene, 10, 10, DrawnSpriteLayer.Chevron, out info, out _));
        Assert.AreEqual(DrawnSpriteLayer.Chevron, info.Layer);
    }

    [TestMethod]
    public void TilesOutsideTheMapAreUnavailableWithoutAnException()
    {
        var scene = Scene();
        foreach (var (x, y) in new[] { (-1, 0), (0, -1), (800, 0), (0, 800), (int.MinValue, int.MaxValue) })
        {
            Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, x, y, DrawnSpriteLayer.Tile, out var info, out string reason));
            Assert.IsNull(info);
            StringAssert.Contains(reason, "outside");
        }
        Assert.AreEqual(0, scene.TileLookups, "The raw map bounds are checked before the game is asked.");

        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 650, 10, DrawnSpriteLayer.Tile, out _, out string smaller));
        Assert.AreEqual("outside the current map", smaller, "A smaller map's own refusal is passed through.");
    }

    [TestMethod]
    public void TileWithoutDrawnSpriteIsUnavailable()
    {
        var scene = Scene();
        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 300, 300, DrawnSpriteLayer.Tile, out var info, out string reason));
        Assert.IsNull(info);
        Assert.IsFalse(string.IsNullOrEmpty(reason));
    }

    [TestMethod]
    public void UnitLayerIsNotATileLayer()
    {
        var scene = Scene();
        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 1, 1, DrawnSpriteLayer.UnitBody, out _, out string reason));
        StringAssert.Contains(reason, "UnitBody");
        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 1, 1, (DrawnSpriteLayer)99, out _, out _));
        Assert.AreEqual(0, scene.TileLookups);
    }

    [TestMethod]
    public void NotReadySceneRefusesBeforeAnyLookup()
    {
        var scene = Scene();
        scene.Ready = "No current mission.";
        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 1, 1, DrawnSpriteLayer.Tile, out var info, out string reason));
        Assert.IsNull(info);
        Assert.AreEqual("No current mission.", reason);
        Assert.IsFalse(DrawnSpriteQuery.TryUnit(scene, 5, out info, out reason));
        Assert.AreEqual("No current mission.", reason);
        Assert.AreEqual(0, scene.TileLookups + scene.UnitLookups);
        Assert.IsFalse(DrawnSpriteQuery.TryTile<FakeSprite>(null, 1, 1, DrawnSpriteLayer.Tile, out _, out reason));
        Assert.IsFalse(string.IsNullOrEmpty(reason));
    }

    [TestMethod]
    public void GameFailuresBecomeRefusals()
    {
        var scene = Scene();
        scene.Throw = true;
        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 1, 1, DrawnSpriteLayer.Tile, out var info, out string reason));
        Assert.IsNull(info);
        StringAssert.Contains(reason, "tilemap destroyed");
        Assert.IsFalse(DrawnSpriteQuery.TryUnit(scene, 4, out info, out reason));
        StringAssert.Contains(reason, "renderer destroyed");
    }

    [TestMethod]
    public void MissingVanillaTablesRefuseInsteadOfReportingForeign()
    {
        var scene = Scene();
        scene.TablesMissing = true;
        scene.Tiles[(1, 1, DrawnSpriteLayer.Tile)] = Fountain;
        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 1, 1, DrawnSpriteLayer.Tile, out var info, out string reason));
        Assert.IsNull(info);
        StringAssert.Contains(reason, "loader missing");
    }

    [TestMethod]
    public void UnitBodyReportsPrimaryAndAlternateFramesAsVanilla()
    {
        var scene = Scene();
        scene.Units[42] = WalkAlternate;
        Assert.IsTrue(DrawnSpriteQuery.TryUnit(scene, 42, out var info, out string reason));
        Assert.AreEqual(string.Empty, reason);
        Assert.IsTrue(info.IsVanilla);
        Assert.AreEqual(1, info.File);
        Assert.AreEqual(7, info.Image);
        Assert.AreEqual(DrawnSpriteLayer.UnitBody, info.Layer);
        Assert.AreEqual("body_lord-7x", info.SpriteName);
    }

    [TestMethod]
    public void UndrawnOrInvalidUnitsAreUnavailable()
    {
        var scene = Scene();
        Assert.IsFalse(DrawnSpriteQuery.TryUnit(scene, 7, out var info, out string reason));
        Assert.IsNull(info);
        Assert.AreEqual("not drawn", reason);
        foreach (int id in new[] { 0, -3 })
        {
            Assert.IsFalse(DrawnSpriteQuery.TryUnit(scene, id, out info, out reason));
            StringAssert.Contains(reason, "not a valid unit ID");
        }
        Assert.AreEqual(1, scene.UnitLookups);
    }

    [TestMethod]
    public void VanillaSearchUsesIdentityAndToleratesSparseTables()
    {
        var scene = Scene();
        Assert.IsTrue(DrawnSpriteQuery.TryFindVanilla(Fountain, scene.Primary, scene.Alternate, scene.GameSprites, out int file, out int image));
        Assert.AreEqual((2, 12), (file, image));
        Assert.IsFalse(DrawnSpriteQuery.TryFindVanilla(new FakeSprite("tile_churches 012", "churches_atlas"),
            scene.Primary, scene.Alternate, scene.GameSprites, out file, out image));
        Assert.AreEqual((-1, -1), (file, image));
        Assert.IsFalse(DrawnSpriteQuery.TryFindVanilla<FakeSprite>(null, scene.Primary, scene.Alternate, scene.GameSprites, out file, out image));
        Assert.IsFalse(DrawnSpriteQuery.TryFindVanilla(Fountain, null, null, scene.GameSprites, out file, out image));
        Assert.AreEqual((-1, -1), (file, image));
    }

    [TestMethod]
    public void ArtAppendedToAGameTableIsNotVanilla()
    {
        // A mod extends GM 2 (tile_churches here) past the game's own images and draws one of them.
        var scene = Scene();
        var appended = new FakeSprite("tile_churches 2369", "mod_atlas");
        var grown = new FakeSprite[2370];
        Array.Copy(scene.Primary[2], grown, scene.Primary[2].Length);
        grown[2369] = appended;
        scene.Primary[2] = grown;
        scene.Tiles[(5, 5, DrawnSpriteLayer.Tile)] = appended;
        Assert.IsTrue(DrawnSpriteQuery.TryTile(scene, 5, 5, DrawnSpriteLayer.Tile, out var info, out _));
        Assert.IsFalse(info.IsVanilla, "Being in a GM table slot does not make mod art Vanilla.");
        Assert.AreEqual((-1, -1), (info.File, info.Image));
        Assert.AreEqual("mod_atlas", info.TextureName);
    }

    [TestMethod]
    public void ArtSwappedIntoAGameSlotIsNotVanillaWhileTheOriginalStaysVanilla()
    {
        var scene = Scene();
        var swapped = new FakeSprite("tile_churches 012", "override_atlas");
        scene.Primary[2][12] = swapped;
        scene.Tiles[(7, 7, DrawnSpriteLayer.Tile)] = swapped;
        Assert.IsTrue(DrawnSpriteQuery.TryTile(scene, 7, 7, DrawnSpriteLayer.Tile, out var info, out _));
        Assert.IsFalse(info.IsVanilla, "A replacement in an existing slot is not Vanilla.");

        scene.Tiles[(8, 8, DrawnSpriteLayer.Tile)] = Walk;
        Assert.IsTrue(DrawnSpriteQuery.TryTile(scene, 8, 8, DrawnSpriteLayer.Tile, out info, out _));
        Assert.IsTrue(info.IsVanilla, "An untouched original stays Vanilla.");
        Assert.AreEqual((1, 7), (info.File, info.Image));
    }

    [TestMethod]
    public void GameSpriteOutsideTheTablesIsNotVanilla()
    {
        // For example the open-tile fallback: the game's own art, but no GM slot.
        var scene = Scene();
        var fallback = new FakeSprite("XXXSH1 Big Tile", "AllTileSprites");
        scene.GameSprites.Add(fallback);
        scene.Tiles[(9, 9, DrawnSpriteLayer.Tile)] = fallback;
        Assert.IsTrue(DrawnSpriteQuery.TryTile(scene, 9, 9, DrawnSpriteLayer.Tile, out var info, out _));
        Assert.IsFalse(info.IsVanilla);
    }

    [TestMethod]
    public void UnknownGameSpritesRefuseInsteadOfGuessing()
    {
        var scene = Scene();
        scene.GameSprites.Clear();
        scene.Tiles[(1, 1, DrawnSpriteLayer.Tile)] = Fountain;
        Assert.IsFalse(DrawnSpriteQuery.TryTile(scene, 1, 1, DrawnSpriteLayer.Tile, out var info, out string reason));
        Assert.IsNull(info);
        StringAssert.Contains(reason, "sprite tables are unavailable");
    }
}
