using System.Runtime.Serialization;
using APIShared.Presentation;
using UnityEngine;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using GM = SHCDESE.Interop.GM;

namespace APISharedTests
{
    [TestClass]
    public sealed class LordVariantPaintSlotsTests
    {
        [TestMethod]
        [DataRow(PaintSite.TileGraphic, GM.GM_GOODS, 17, 17)]
        [DataRow(PaintSite.TileGraphic, GM.GM_BUILDINGS1, 4, 1)]
        [DataRow(PaintSite.TileGraphic, GM.GM_BUILDINGS1, 8, 5)]
        [DataRow(PaintSite.TileGraphic, GM.GM_NEW_SEA, 247, 1)]
        [DataRow(PaintSite.TileGraphic, GM.GM_NEW_SEA, 2984, 2168)]
        [DataRow(PaintSite.TileGraphic, GM.GM_SEA, 64, 1)]
        [DataRow(PaintSite.TileGraphic, GM.GM_SEA, 104, 13)]
        [DataRow(PaintSite.TileGraphic, GM.GM_SEA, 237, 237)]
        [DataRow(PaintSite.TileGraphic, GM.GM_SEA, 273, 269)]
        [DataRow(PaintSite.TileGraphic, GM.GM_SEA, 668, 661)]
        [DataRow(PaintSite.TileGraphic, GM.GM_SEA, 732, 676)]
        [DataRow(PaintSite.Chevron, GM.GM_WALLS, 17, 17)]
        [DataRow(PaintSite.BodySprite, GM.GM_CASTLE_ANIMS, 46, 46)]
        [DataRow(PaintSite.BodySprite, GM.GM_WINDMILL_ANIMS, 18, 17)]
        [DataRow(PaintSite.BodySprite, GM.GM_BODY_ARCHER, 18, 17)]
        [DataRow(PaintSite.BodySprite, GM.GM_BODY_SEAGULL, 145, 28)]
        [DataRow(PaintSite.BodySprite, GM.GM_BODY_CONDOR, 209, 28)]
        public void ManagedSpriteMappingProducesTheAuditedGmSlot(PaintSite site, GM file, int image, int expected)
        {
            Assert.IsTrue(LordVariantPaintSlots.TryGet(site, (int)file, image, out int slot));
            Assert.AreEqual(expected, slot);
        }

        [TestMethod]
        [DataRow(PaintSite.TileGraphic, GM.GM_DATA, 320)]
        [DataRow(PaintSite.Chevron, GM.GM_SEA_CHEVRONS, 17)]
        [DataRow(PaintSite.BodySprite, GM.GM_ADDITIONAL_GFX, 5)]
        [DataRow(PaintSite.BodySprite, GM.GM_FLOAT_POP_CIRC, 202)]
        public void NamedSpritesAndCrossFileFallbacksHaveNoSlotInTheInputFile(PaintSite site, GM file, int image)
        {
            Assert.IsFalse(LordVariantPaintSlots.TryGet(site, (int)file, image, out _));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void IndexedAliasPreservesOnlyTheCanonicalPaintForEitherConfirmedOrigin(bool extenderOverride)
        {
            int file = (int)GM.GM_WINDMILL_ANIMS;
            var sprite = (Sprite)FormatterServices.GetUninitializedObject(typeof(Sprite));
            var index = new LordVariantSpriteIndex<Sprite>(file + 1, LordVariantReferenceComparer<Sprite>.Instance);
            var main = new Sprite[file + 1][];
            main[file] = new Sprite[901];
            main[file][17] = main[file][900] = sprite;
            var tables = new LordVariantSpriteTables<Sprite>(main, new Sprite[0][]);
            LordVariantGameWorld.AddKnownSprite(index, tables, file, 900, sprite, "anim_windmill-17", extenderOverride, true);
            LordVariantGameWorld.AddKnownSprite(index, tables, file, 17, sprite, "anim_windmill-17", extenderOverride, true);

            Assert.IsFalse(index.TryIdentify(sprite, file, out _, out _));
            Assert.IsFalse(index.TryIdentifyAtSlot(sprite, file, 900, out _));
            Assert.IsTrue(index.TryIdentifyAtSlot(sprite, file, 17, out bool observedOrigin));
            Assert.AreEqual(extenderOverride, observedOrigin);
            Assert.IsTrue(index.TryResolve(file, "anim_windmill 17", out int indexedSlot));
            Assert.AreEqual(17, indexedSlot);
        }

        [TestMethod]
        public void LoaderKeepsNewSeaGroupOffsetsAndFramesOfOtherFilesDistinct()
        {
            Assert.IsTrue(LordVariantGmFiles.TryGetCanonicalSlot((int)GM.GM_NEW_SEA, "tile_sea_new_01", 1, out int sea));
            Assert.IsTrue(LordVariantGmFiles.TryGetCanonicalSlot((int)GM.GM_NEW_SEA, "tile_sea_shore", 1, out int shore));
            Assert.AreEqual(1, sea);
            Assert.AreEqual(2168, shore);
            Assert.IsFalse(LordVariantGmFiles.TryGetCanonicalSlot((int)GM.GM_GOODS, "tile_sea_shore", 1, out _));
        }
    }
}
