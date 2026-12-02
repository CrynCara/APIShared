using APIShared.Buildings;
using HarmonyLib;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Buildings;
using SHCDESE.Interop;

namespace APISharedTests
{
    [TestClass]
    public sealed class PlacementValidationTests
    {
        [TestMethod]
        public void InstalledWrappersExposeTheAuditedDispatchAndOriginalCalls()
        {
            PlacementValidationRuntime.ValidatePlacement(PatchProcessor.GetOriginalInstructions(
                PlacementValidationRuntime.FindPlacement()));
            PlacementValidationRuntime.ValidateAdjacency(PatchProcessor.GetOriginalInstructions(
                PlacementValidationRuntime.FindAdjacency()));
        }

        [TestMethod]
        public void PlacementSnapshotSurvivesPoolingAndIsBoundToOnePostDispatch()
        {
            var pre = new BuildingPlacementValidationEventArgs(EventHookPhase.Pre,
                2, 20, 30, eMappers.MAPPER_STORES, 5, 0);
            var post = new BuildingPlacementValidationEventArgs(EventHookPhase.Post,
                2, 20, 30, eMappers.MAPPER_STORES, 5, 0);

            PlacementValidationRuntime.BeginPlacement(out var previous);
            try
            {
                Assert.IsFalse(PlacementValidation.TryGetActivePlacement(out _));
                pre.TileX = 21;
                pre.CustomValidationRules = true;
                PlacementValidationRuntime.CapturePlacement(pre);
                pre.TileX = 20;
                pre.CustomValidationRules = false;

                Assert.IsTrue(PlacementValidation.TryGetActivePlacement(out var duringOriginal));
                Assert.AreEqual(21, duringOriginal.TileX);
                Assert.IsTrue(duringOriginal.CustomValidationRules);
                Assert.IsFalse(PlacementValidation.TryGetPlacement(post, out _));

                PlacementValidationRuntime.BeginPlacement(out var outer);
                try
                {
                    Assert.IsFalse(PlacementValidation.TryGetActivePlacement(out _));
                    PlacementValidationRuntime.CapturePlacement(pre);
                    Assert.IsTrue(PlacementValidation.TryGetActivePlacement(out var nested));
                    Assert.AreEqual(20, nested.TileX);
                }
                finally { PlacementValidationRuntime.EndPlacement(outer); }

                PlacementValidationRuntime.BindPlacementPost(post);
                Assert.IsFalse(PlacementValidation.TryGetActivePlacement(out _));
                Assert.IsFalse(PlacementValidation.TryGetPlacement(pre, out _));
                Assert.IsTrue(PlacementValidation.TryGetPlacement(post, out var effective));
                Assert.AreEqual(21, effective.TileX);
                Assert.IsTrue(effective.CustomValidationRules);
                PlacementValidationRuntime.ClearPlacement();
                Assert.IsFalse(PlacementValidation.TryGetPlacement(post, out _));
            }
            finally { PlacementValidationRuntime.EndPlacement(previous); }
            Assert.IsFalse(PlacementValidation.TryGetActivePlacement(out _));
        }

        [TestMethod]
        public void AdjacencyCancellationAndCoordinatesAreCopiedBeforePost()
        {
            var pre = new IsGameBuildingAdjacentToOtherEventArgs(EventHookPhase.Pre,
                3, 10, 11, 5, eStructs.STRUCT_GOODS_YARD);
            var post = new IsGameBuildingAdjacentToOtherEventArgs(EventHookPhase.Post,
                3, 10, 11, 5, eStructs.STRUCT_GOODS_YARD);

            PlacementValidationRuntime.BeginAdjacency(out var previous);
            try
            {
                pre.PotentialRange = 7;
                PlacementValidationRuntime.CaptureAdjacency(pre);
                pre.PotentialRange = 5;
                Assert.IsFalse(PlacementValidation.TryGetAdjacency(post, out _));
                PlacementValidationRuntime.BindAdjacencyPost(post);
                Assert.IsTrue(PlacementValidation.TryGetAdjacency(post, out var effective));
                Assert.AreEqual(7, effective.PotentialRange);
                Assert.IsFalse(effective.SkipOriginalFunction);
            }
            finally { PlacementValidationRuntime.EndAdjacency(previous); }
            Assert.IsFalse(PlacementValidation.TryGetAdjacency(post, out _));
        }
    }
}
