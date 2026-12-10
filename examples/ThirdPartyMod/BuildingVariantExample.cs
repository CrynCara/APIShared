using APIShared.Buildings.Variants;
using APIShared.Presentation;
using Noesis;
using SHCDESE.Interop;
using System;
using System.Linq;

namespace ThirdPartyMod
{
    // A bazaar as a variant of the inn. Opt-in: call Register from initialized Unity startup after APIShared readiness.
    //
    // From a private mapper patch to the registry. Before, the mod used the unused mapper 173 in its AI castle files and
    // patched three native bytes per mapper so that the game would build an inn for it: the mapper-to-building table, and
    // the size tables of the game and of the editor. An OnBuildStructure Pre handler remembered the player, and the next
    // building-spawn event was taken for the bazaar. Now 173 only says in the mod's own castle files which step is meant:
    // the planner names the native mapper, and APIShared marks the one inn which that step creates on the planned tile.
    // The castle files need no change, and no native byte is patched.
    internal static class BuildingVariantExample
    {
        private const int PlanNumber = 173;
        private static BuildingVariant bazaar;

        internal static void Register(Action<string> log)
        {
            if (!BuildingVariants.TryRegister(new BuildingVariantRegistration(ExamplePlugin.Guid, "bazaar", eStructs.STRUCT_INN),
                    out bazaar, out string reason) ||
                !BuildingVariants.TryRegisterObserver(ExamplePlugin.Guid, "bazaar", change => OnChange(change, log), out reason) ||
                !BuildingVariants.TryRegisterPlanner(ExamplePlugin.Guid, "bazaar", Plan, out reason))
            {
                log("Bazaar not available, inns stay Vanilla: " + reason);
                return;
            }
            // The panel reads the exact identity; other inns keep Vanilla's panel.
            BuildingPanelSections.TryRegister(new BuildingPanelSectionOptions(ExamplePlugin.Guid, "bazaar",
                new[] { eStructs.STRUCT_INN }, context => new TextBlock { Text = "Example bazaar" })
            { ShowWhen = context => BuildingVariants.IsMarked(bazaar, context.BuildingId, context.GlobalId) }, out _, out _);
        }

        private static void Plan(BuildingVariantPlan plan)
        {
            for (int step = 1; step <= plan.StepCount; step++)
                if (plan.GetMapper(step) == PlanNumber) plan.TryAssign(step, bazaar, eMappers.MAPPER_INN, out _);
        }

        // Call from the mod's own build button, right before it starts Vanilla's placement of the inn, and from wherever
        // that placement ends.
        internal static void StartPlacing() => BuildingVariants.TrySetLocalPlacement(bazaar, out _);
        internal static void StopPlacing() => BuildingVariants.ClearLocalPlacement(bazaar);

        // Simulation thread during play: start and stop the bazaar's own gameplay here.
        private static void OnChange(BuildingVariantChange change, Action<string> log)
        {
            if (ReferenceEquals(change.Mark.Variant, bazaar)) log("Bazaar " + change.Mark.BuildingId + ": " + change.Kind);
        }

        internal static int Count() => BuildingVariants.Current.Marks.Count(mark => ReferenceEquals(mark.Variant, bazaar));
    }
}
