using System;
using System.Collections.Generic;
using SHCDESE.Interop;

namespace APIShared.Buildings.Variants
{
    /// <summary>What caused a variant mark.</summary>
    public enum BuildingVariantOrigin
    {
        /// <summary>The building owner's own placement or authenticated request.</summary>
        Player,
        /// <summary>An AI castle plan assignment resolved inside its own native build step.</summary>
        AivPlan,
        /// <summary>A consumer's deterministic simulation code.</summary>
        Simulation,
        /// <summary>A saved mark applied after a load, or a mark received by a multiplayer repair.</summary>
        Restored
    }

    /// <summary>Facts about one live building which is about to be marked.</summary>
    public readonly struct BuildingVariantCandidate
    {
        internal BuildingVariantCandidate(int id, uint globalId, eStructs type, int owner, int x, int y, BuildingVariantOrigin origin)
        { BuildingId = id; GlobalId = globalId; BuildingType = type; OwnerPlayerId = owner; TileX = x; TileY = y; Origin = origin; }
        /// <summary>One-based building ID.</summary>
        public int BuildingId { get; }
        /// <summary>The building's identity on that ID.</summary>
        public uint GlobalId { get; }
        /// <summary>Live native type; always the variant's type.</summary>
        public eStructs BuildingType { get; }
        /// <summary>Live owner, zero when neutral.</summary>
        public int OwnerPlayerId { get; }
        /// <summary>X of the building's first tile.</summary>
        public int TileX { get; }
        /// <summary>Y of the building's first tile.</summary>
        public int TileY { get; }
        /// <summary>Cause of the mark.</summary>
        public BuildingVariantOrigin Origin { get; }
    }

    /// <summary>Decides in the simulation whether a building may become the variant.</summary>
    /// <remarks>Must give the same result on every peer and must not change marks. False leaves the building unmarked;
    /// reason is for diagnostics only.</remarks>
    public delegate bool BuildingVariantAcceptance(BuildingVariantCandidate candidate, out string reason);

    /// <summary>Describes a building variant for <see cref="BuildingVariants.TryRegister"/>.</summary>
    /// <remarks>The variant is known by owner GUID and variant ID only. Native mapper numbers and registration order
    /// have no part in its identity, and any number of variants may share one native type.</remarks>
    public sealed class BuildingVariantRegistration
    {
        /// <summary>Creates a registration.</summary>
        /// <param name="ownerGuid">The registering plugin's GUID; at most 128 characters.</param>
        /// <param name="variantId">Stable owner-local ID, saved with every mark; at most 128 characters.</param>
        /// <param name="buildingType">Native template type. A variant has exactly one.</param>
        public BuildingVariantRegistration(string ownerGuid, string variantId, eStructs buildingType)
        { OwnerGuid = ownerGuid; VariantId = variantId; BuildingType = buildingType; }
        /// <summary>The registering plugin's GUID.</summary>
        public string OwnerGuid { get; }
        /// <summary>Stable owner-local ID.</summary>
        public string VariantId { get; }
        /// <summary>Native template type.</summary>
        public eStructs BuildingType { get; }
        /// <summary>Optional logical activation for new marks; null means always. It must be equal on every peer, cheap and
        /// free of side effects. Existing marks are kept while it is false. An exception counts as false. Called without
        /// any lock of the registry.</summary>
        /// <remarks>It does not stop a <see cref="BuildingVariantPlanner"/>: a planner that translates its castle
        /// placeholder into a native mapper still does so, and the AI then builds an ordinary building. A mod that wants the
        /// whole feature off checks the same condition inside its planner as well.</remarks>
        public Func<bool> IsEnabled { get; set; }
        /// <summary>Optional check of each building before a new mark. Saved marks are restored without it.</summary>
        /// <remarks>Called without any lock of the registry, so it may wait for the mod's own locks. The registry checks
        /// the building and existing marks again before it commits the mark.</remarks>
        public BuildingVariantAcceptance Accepts { get; set; }
    }

    /// <summary>A registered variant. Process lifetime; compare by reference, or by owner GUID and ID.</summary>
    public sealed class BuildingVariant
    {
        private readonly Func<bool> enabled;
        private readonly BuildingVariantAcceptance accepts;
        internal BuildingVariant(BuildingVariantRegistration registration)
        {
            Identity = new BuildingVariantKey(registration.OwnerGuid, registration.VariantId);
            BuildingType = registration.BuildingType;
            enabled = registration.IsEnabled;
            accepts = registration.Accepts;
        }
        internal BuildingVariantKey Identity { get; }
        /// <summary>The registering plugin's GUID.</summary>
        public string OwnerGuid => Identity.Owner;
        /// <summary>Stable owner-local ID.</summary>
        public string VariantId => Identity.Id;
        /// <summary>Native template type.</summary>
        public eStructs BuildingType { get; }
        /// <summary>Owner GUID and variant ID as one diagnostic text.</summary>
        public override string ToString() => Identity.ToString();

        internal bool IsEnabled()
        {
            try { return enabled == null || enabled(); }
            catch (Exception error) { BuildingVariants.Report(Identity + " activation predicate failed", error); return false; }
        }
        internal bool Accepts(BuildingVariantCandidate candidate, out string reason)
        {
            reason = "";
            try { return accepts == null || accepts(candidate, out reason); }
            catch (Exception error)
            {
                BuildingVariants.Report(Identity + " acceptance check failed", error);
                reason = "The acceptance check failed.";
                return false;
            }
        }
    }

    /// <summary>One marked building.</summary>
    public readonly struct BuildingVariantMark
    {
        internal BuildingVariantMark(BuildingVariant variant, int id, uint globalId, uint value)
        { Variant = variant; BuildingId = id; GlobalId = globalId; Value = value; }
        /// <summary>The building's only variant.</summary>
        public BuildingVariant Variant { get; }
        /// <summary>One-based building ID.</summary>
        public int BuildingId { get; }
        /// <summary>The building's identity on that ID.</summary>
        public uint GlobalId { get; }
        /// <summary>The owner mod's optional saved value, zero until it is set. Only that mod gives it a meaning.</summary>
        public uint Value { get; }
    }

    /// <summary>Outcome of a mark attempt.</summary>
    public enum BuildingVariantMarkStatus
    {
        /// <summary>The building is now marked.</summary>
        Marked,
        /// <summary>The building already carried this variant; nothing changed.</summary>
        AlreadyMarked,
        /// <summary>Another variant holds this building. Its mark was kept and the conflict was reported.</summary>
        Conflict,
        /// <summary>The caller does not run in the synchronized simulation.</summary>
        NotSimulation,
        /// <summary>No living building has this ID and GlobalId.</summary>
        NotFound,
        /// <summary>The building is not of the variant's native type.</summary>
        WrongType,
        /// <summary>The variant's IsEnabled is false.</summary>
        Disabled,
        /// <summary>The variant's acceptance check refused the building.</summary>
        Refused
    }

    /// <summary>Result of <see cref="BuildingVariants.TryMark"/>.</summary>
    public readonly struct BuildingVariantMarkResult
    {
        private readonly string detail;
        internal BuildingVariantMarkResult(BuildingVariantMarkStatus status, string detail = "") { Status = status; this.detail = detail; }
        /// <summary>Outcome.</summary>
        public BuildingVariantMarkStatus Status { get; }
        /// <summary>The holding variant for a conflict, or the refusal reason; otherwise empty.</summary>
        public string Detail => detail ?? "";
        /// <summary>Whether the building carries the requested variant now.</summary>
        public bool IsMarked => Status == BuildingVariantMarkStatus.Marked || Status == BuildingVariantMarkStatus.AlreadyMarked;
        /// <summary>Diagnostic text.</summary>
        public override string ToString() => Detail.Length == 0 ? Status.ToString() : Status + ": " + Detail;
    }

    /// <summary>Kind of a <see cref="BuildingVariantChange"/>.</summary>
    public enum BuildingVariantChangeKind
    {
        /// <summary>A building was marked during play.</summary>
        Marked,
        /// <summary>A saved or repaired mark was applied.</summary>
        Restored,
        /// <summary>The mark's value changed.</summary>
        ValueChanged,
        /// <summary>The mark ended: building removed or replaced, or unmarked by its owner.</summary>
        Ended,
        /// <summary>All marks were dropped, at a mission boundary or before restored marks; Mark is default.</summary>
        Cleared
    }

    /// <summary>One change of the marked buildings.</summary>
    public sealed class BuildingVariantChange
    {
        internal BuildingVariantChange(BuildingVariantChangeKind kind, BuildingVariantMark mark = default,
            BuildingVariantOrigin origin = BuildingVariantOrigin.Simulation)
        { Kind = kind; Mark = mark; Origin = origin; }
        /// <summary>What happened.</summary>
        public BuildingVariantChangeKind Kind { get; }
        /// <summary>The mark concerned; default for Cleared.</summary>
        public BuildingVariantMark Mark { get; }
        /// <summary>Cause of a Marked or Restored change.</summary>
        public BuildingVariantOrigin Origin { get; }
    }

    /// <summary>Immutable view of all marked buildings. Any thread; a newer view replaces it after each change.</summary>
    public sealed class BuildingVariantView
    {
        internal static readonly BuildingVariantView Empty = new BuildingVariantView(new List<BuildingVariantMark>());
        private readonly int[] slots;               // one-based index into marks by building ID; zero: unmarked
        private readonly BuildingVariantMark[] marks;

        internal BuildingVariantView(List<BuildingVariantMark> ascending)
        {
            marks = ascending.ToArray();
            slots = new int[marks.Length == 0 ? 0 : marks[marks.Length - 1].BuildingId + 1];
            for (int i = 0; i < marks.Length; i++) slots[marks[i].BuildingId] = i + 1;
            Marks = Array.AsReadOnly(marks);
        }

        /// <summary>All marks, ascending by building ID.</summary>
        public IReadOnlyList<BuildingVariantMark> Marks { get; }

        /// <summary>Reads the mark of one building identity: two array reads, no lock and no allocation.</summary>
        /// <remarks>Pass the building's live GlobalId, so a reused building ID is never reported.</remarks>
        public bool TryGet(int buildingId, uint globalId, out BuildingVariantMark mark)
        {
            int[] index = slots;
            int at = (uint)buildingId < (uint)index.Length ? index[buildingId] : 0;
            if (at != 0 && marks[at - 1].GlobalId == globalId) { mark = marks[at - 1]; return true; }
            mark = default;
            return false;
        }
    }

    /// <summary>Where a building of an AI castle step starts, relative to the step's tile.</summary>
    /// <remarks>A step's tile is the first tile of its main building. Most steps create one building there. Some create
    /// further buildings: a stockpile step four goods yards at fixed offsets, a barracks or guild step its parade grounds
    /// on a side that depends on the castle's rotation. An anchor selects one of them. Equal anchors are equal values.</remarks>
    public readonly struct BuildingVariantPlanAnchor : IEquatable<BuildingVariantPlanAnchor>, IComparable<BuildingVariantPlanAnchor>
    {
        /// <summary>Largest offset in either direction.</summary>
        public const int MaximumOffset = 64;
        private BuildingVariantPlanAnchor(bool anywhere, int x, int y) { IsAnywhere = anywhere; OffsetX = x; OffsetY = y; }
        /// <summary>The building starts on the step's tile. The default.</summary>
        public static BuildingVariantPlanAnchor StepTile => default;
        /// <summary>The step's only building of the variant's type, wherever the game puts it. Several such buildings
        /// leave the assignment unmarked, so it cannot be combined with another assignment of the same type in the step.</summary>
        public static BuildingVariantPlanAnchor Anywhere => new BuildingVariantPlanAnchor(true, 0, 0);
        /// <summary>The building starts this many tiles from the step's tile, as the game places it on the map.</summary>
        /// <exception cref="ArgumentOutOfRangeException">An offset exceeds <see cref="MaximumOffset"/>.</exception>
        public static BuildingVariantPlanAnchor Offset(int x, int y)
        {
            if (!TryCreate(false, x, y, out BuildingVariantPlanAnchor anchor)) throw new ArgumentOutOfRangeException(x < -MaximumOffset || x > MaximumOffset ? nameof(x) : nameof(y));
            return anchor;
        }
        internal static bool TryCreate(bool anywhere, int x, int y, out BuildingVariantPlanAnchor anchor)
        {
            anchor = new BuildingVariantPlanAnchor(anywhere, x, y);
            return anywhere ? x == 0 && y == 0 : x >= -MaximumOffset && x <= MaximumOffset && y >= -MaximumOffset && y <= MaximumOffset;
        }
        /// <summary>Whether any building of the type counts.</summary>
        public bool IsAnywhere { get; }
        /// <summary>Tiles in X from the step's tile; zero for Anywhere.</summary>
        public int OffsetX { get; }
        /// <summary>Tiles in Y from the step's tile; zero for Anywhere.</summary>
        public int OffsetY { get; }
        /// <summary>Whether a building starting on tile x, y of a step on tile stepX, stepY is meant.</summary>
        internal bool Selects(int stepX, int stepY, int x, int y) => IsAnywhere || x == stepX + OffsetX && y == stepY + OffsetY;
        /// <inheritdoc/>
        public bool Equals(BuildingVariantPlanAnchor other) => IsAnywhere == other.IsAnywhere && OffsetX == other.OffsetX && OffsetY == other.OffsetY;
        /// <inheritdoc/>
        public override bool Equals(object value) => value is BuildingVariantPlanAnchor other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => IsAnywhere ? -1 : (OffsetX * 397) ^ OffsetY;
        /// <inheritdoc/>
        public int CompareTo(BuildingVariantPlanAnchor other)
        {
            int order = IsAnywhere.CompareTo(other.IsAnywhere);
            if (order == 0) order = OffsetX.CompareTo(other.OffsetX);
            return order != 0 ? order : OffsetY.CompareTo(other.OffsetY);
        }
        /// <summary>Diagnostic text.</summary>
        public override string ToString() => IsAnywhere ? "anywhere" : OffsetX == 0 && OffsetY == 0 ? "step tile" : "offset " + OffsetX + "," + OffsetY;
    }

    /// <summary>Assigns variants to the steps of one imported AI castle plan.</summary>
    /// <remarks>Runs before every native mission start, once per imported plan of every installed castle set, on the
    /// loading thread. The result must depend only on the plan and on settings which are equal on every peer. A placeholder
    /// mapper is not proof that a plan is the mod's own: select plans by <see cref="BuildingVariantPlan.Fingerprint"/>.
    /// A mod whose feature is switched off assigns nothing. If the planner throws, its assignments to this plan are
    /// discarded and the other planners' are kept.</remarks>
    public delegate void BuildingVariantPlanner(BuildingVariantPlan plan);

    /// <summary>One imported castle plan offered to a <see cref="BuildingVariantPlanner"/>. Valid only during the callback.</summary>
    public sealed class BuildingVariantPlan
    {
        private readonly BuildingVariantPlanData data;
        private readonly BuildingVariantPlanAssignments assignments;
        private bool open = true;
        internal BuildingVariantPlan(int player, int layout, BuildingVariantPlanData data, BuildingVariantPlanAssignments assignments)
        { PlayerId = player; LayoutIndex = layout; this.data = data; this.assignments = assignments; }
        internal void Close() => open = false;
        /// <summary>One-based AI player whose plan this is.</summary>
        public int PlayerId { get; }
        /// <summary>Zero-based index of the plan among the player's castles.</summary>
        public int LayoutIndex { get; }
        /// <summary>Lowercase hexadecimal SHA-256 of the plan exactly as the game imported it, before any assignment.</summary>
        /// <remarks>Equal on every peer and in every session for the same castle file, and different for castles that
        /// differ in any step, tile or pause. A mod lists the fingerprints of its own castle files and assigns only to those
        /// plans; see the guide for how to read them. Empty after the callback if it was not read during it.</remarks>
        public string Fingerprint => open ? data.Fingerprint : data.CachedFingerprint;
        /// <summary>Number of build steps. Valid steps are 1 through StepCount and equal the native AIV frame index.</summary>
        public int StepCount => data.StepCount;
        /// <summary>The mapper number in the plan for a step. It may be a number the game does not build. Zero for an
        /// invalid step or after the callback.</summary>
        public int GetMapper(int step) => open ? data.GetMapper(step) : 0;

        /// <summary>Intends a variant for the building which this step creates on its own tile.</summary>
        /// <remarks>See <see cref="TryAssign(int, BuildingVariant, eMappers, BuildingVariantPlanAnchor, out string)"/>.</remarks>
        public bool TryAssign(int step, BuildingVariant variant, eMappers nativeMapper, out string reason) =>
            TryAssign(step, variant, nativeMapper, BuildingVariantPlanAnchor.StepTile, out reason);

        /// <summary>Intends a variant for one building which this step creates.</summary>
        /// <param name="step">One-based step.</param>
        /// <param name="variant">The registered variant.</param>
        /// <param name="nativeMapper">The mapper the game builds for this step. If the plan holds another number, the game
        /// works with this mapper instead for the whole mission, including cost, size and rebuilding.</param>
        /// <param name="anchor">Which of the step's buildings of the variant's type is meant.</param>
        /// <param name="reason">Why the assignment was refused.</param>
        /// <remarks>All assignments of a step must name the same native mapper. Assignments of one native type in a step
        /// need different exact anchors; <see cref="BuildingVariantPlanAnchor.Anywhere"/> stands alone for its type.
        /// Planners run in ordinal owner GUID and ID order; the earlier assignment is kept.</remarks>
        public bool TryAssign(int step, BuildingVariant variant, eMappers nativeMapper, BuildingVariantPlanAnchor anchor, out string reason)
        {
            if (!open) { reason = "The plan is only valid during its callback."; return false; }
            return assignments.TryAdd(data, step, variant, (int)nativeMapper, anchor, out reason);
        }
    }
}
