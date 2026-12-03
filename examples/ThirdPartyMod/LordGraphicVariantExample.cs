using System;
using System.IO;
using System.Collections.Generic;
using SHCDESE.Interop;
using UnityEngine;
using APIShared.Presentation;

namespace ThirdPartyMod
{
    // Optional presentation: draws generated placeholder blocks (tile_buildings2 images 1001..1009) for the custom
    // lord "Bischof" and the vanilla AI lord SK_ABBOT from LordVariantPackages/ExamplePlaceholder. Unity main thread
    // only (call from Awake).
    // A refused registration leaves the vanilla graphics alone and returns a diagnostic.
    internal static class LordGraphicVariantExample
    {
        // A consumer can register both packages with its own atlas sprites and the same broker.
        internal static bool TryRegisterWallAndStockpile(string ownerGuid,
            IReadOnlyDictionary<(int file, int image), Sprite> wallSprites,
            IReadOnlyDictionary<(int file, int image), Sprite> stockpileSprites, out string reason)
        {
            var abbotWalls = new LordVariantPackage("abbot-walls",
                new LordVariantSelector(aiLords: new[] { "SK_ABBOT" }), wallSprites);
            var allStockpiles = LordVariantPackage.CreateForTiles("stockpiles",
                tile => tile.BuildingType == eStructs.STRUCT_GOODS_YARD, stockpileSprites);
            return LordGraphicVariants.TryRegister(ownerGuid, abbotWalls, out reason) &&
                LordGraphicVariants.TryRegister(ownerGuid, allStockpiles, out reason);
        }

        internal static void Register(string ownerGuid, string pluginFolder, Action<string> logger)
        {
            // Each subfolder of this folder that holds a package.json is one package.
            string packages = Path.Combine(pluginFolder, "LordVariantPackages");

            if (LordGraphicVariants.TryRegisterPackageFolder(ownerGuid, packages, out string reason))
            {
                // Success may still list skipped groups or packages.
                if (reason.Length > 0) logger("Lord graphic variants registered with notes: " + reason);
            }
            else logger("Lord graphic variants unavailable: " + reason);
        }
    }
}
