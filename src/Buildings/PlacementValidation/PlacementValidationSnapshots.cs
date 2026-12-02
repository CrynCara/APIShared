using SHCDESE.EventAPI.Buildings;
using SHCDESE.Interop;

namespace APIShared.Buildings
{
    /// <summary>The effective arguments of a building placement validator after all Pre observers ran.</summary>
    public readonly struct BuildingPlacementSnapshot
    {
        internal BuildingPlacementSnapshot(BuildingPlacementValidationEventArgs args)
        {
            PlayerId = args.PlayerId;
            TileX = args.TileX;
            TileY = args.TileY;
            Mappers = args.Mappers;
            Unknown1 = args.Unknown1;
            Unknown2 = args.Unknown2;
            CustomValidationRules = args.CustomValidationRules;
            ForceBlockPlacementState = args.ForceBlockPlacementState;
        }

        /// <summary>The effective player ID.</summary>
        public int PlayerId { get; }
        /// <summary>The effective horizontal tile coordinate.</summary>
        public int TileX { get; }
        /// <summary>The effective vertical tile coordinate.</summary>
        public int TileY { get; }
        /// <summary>The effective placement mapper.</summary>
        public eMappers Mappers { get; }
        /// <summary>The raw sixth validator argument named Unknown1 by the Extender.</summary>
        public int Unknown1 { get; }
        /// <summary>The raw seventh validator argument named Unknown2 by the Extender.</summary>
        public byte Unknown2 { get; }
        /// <summary>Whether the Extender was instructed to apply a custom placement state.</summary>
        public bool CustomValidationRules { get; }
        /// <summary>The requested blocked state when custom validation is active.</summary>
        public bool ForceBlockPlacementState { get; }
    }

    /// <summary>The effective arguments of a building adjacency query after all Pre observers ran.</summary>
    public readonly struct BuildingAdjacencySnapshot
    {
        internal BuildingAdjacencySnapshot(IsGameBuildingAdjacentToOtherEventArgs args)
        {
            PlayerId = args.PlayerId;
            TileX = args.TileX;
            TileY = args.TileY;
            PotentialRange = args.PotentialRange;
            Building = args.Building;
            SkipOriginalFunction = args.SkipOriginalFunction;
        }

        /// <summary>The effective player ID.</summary>
        public int PlayerId { get; }
        /// <summary>The effective horizontal tile coordinate.</summary>
        public int TileX { get; }
        /// <summary>The effective vertical tile coordinate.</summary>
        public int TileY { get; }
        /// <summary>The effective native adjacency query range.</summary>
        public int PotentialRange { get; }
        /// <summary>The effective building type for the adjacency query.</summary>
        public eStructs Building { get; }
        /// <summary>Whether Pre requested cancellation. The current Extender skips Post on cancellation.</summary>
        public bool SkipOriginalFunction { get; }
    }
}
