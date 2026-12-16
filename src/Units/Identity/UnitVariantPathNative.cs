using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using APIShared.Simulation;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Units
{
    // Pathfinding rules of another native type for troop variants (UnitVariantValues.PathfindingAs). The game keys every
    // pathfinding rule by the unit's type word (raw+0x6E6); the stubs below substitute the variant's pathfinding type at
    // each reader, never the type word itself, so animations, combat and orders stay the carrier's:
    // - Connection-class permissions (Int32 table RVA 0x32BC48, (class*0x5A+type)*4): the only reader is the leaf
    //   0x181E00 (manager, unitId, class). Its callers are the connection pick 0xDF720 (per path request, a loop over the
    //   map's component connections, called from the move order 0x196280, the target search 0x18E1E0 and 0x11B790) and the
    //   ladder scan 0x182750 (every unit of a player, from the command check 0x8E848). Warm in large battles, so the stub
    //   at the entry (0x181E00/19: movsxd, imul, movsx type) is native: it reads the per-slot table with the still intact
    //   unit id (edx), runs the original three instructions and then replaces rax (the type) before the table read.
    // - Pathfinding profiles (Int32 per type, RVA 0x322540, 0 = large, 1 = default): three readers, each a stub over the
    //   type load and the table read: move order 0x1962B4/15 (rsi = slot, rdi = unit), target search 0x18E220/16
    //   (r15 = slot, rbx = unit) and 0x198F2B/16 in 0x198ED0 (r10 = slot, rcx+rbx = unit; the type was loaded earlier,
    //   rax is restored after the compare and the flags of the original cmp reach the following jne unchanged).
    // - Ladder mode of the path-component search (per unit raw+0x9B8 = GameUnit.r_PathConnectionMode, copied from the
    //   per-type table RVA 0x32B0C0 at type initialisation 0x19A3F7 and on version migration 0x19C1BB; the component
    //   search 0xE2610 receives it as PathConnectionQueryMode): written by the simulation tick below for marked units.
    // - Per-tile surface check 0xDCD60 (Script Extender detour at its entry; single call site 0x18599A in the step
    //   function 0x1855A0): a hard-wired type switch, large types 28, 29, 39, 40, 58, 59, 60, 74, 77, 78, 83 may not enter
    //   building or wall tiles. The call-site stub (0x18599A/16: call, test, je, test bpl) calls the original entry unless
    //   the variant's type and its carrier differ in that class; then an unrestricted type passes (eax = 1) and a
    //   restricted one runs the native restricted branch 0xDCD9E directly (r10 = unit id*0x490, r11 = image base, the
    //   caller's arguments and stack unchanged, so [rsp+0x28] is still argument five). The leaf 0xDCD60 has no frame.
    // The path-component graph (PCL, 0xE2610) is per player and mode, not per type: a route it proposes through a
    // connection the variant may not use is refused at 0xDF720 exactly as for native types.
    // Lookups use a per-slot table (UnitVariantSlotTable; value = Encode) rebuilt after every simulation tick from the
    // identity marks (deterministic on every peer) and cleared on mission start and end.
    internal static unsafe class UnitVariantPathNative
    {
        internal const string SiteGroup = "Units.VariantPathfinding";
        internal const int PermissionRva = 0x181E00, PermissionLength = 19;
        internal const int MoveProfileRva = 0x1962B4, MoveProfileLength = 15;
        internal const int SearchProfileRva = 0x18E220, SearchProfileLength = 16;
        internal const int EndAttackProfileRva = 0x198F2B, EndAttackProfileLength = 16;
        internal const int SurfaceCallRva = 0x18599A, SurfaceCallLength = 16;
        internal const int SurfaceRva = 0xDCD60, SurfaceRestrictedRva = 0xDCD9E, SurfaceSwitchRva = 0xDCE20;
        internal const int SurfaceSwitchFirst = 0x1C, SurfaceSwitchCount = 0x38;
        internal const int LadderModeRva = 0x32B0C0, ProfileRva = 0x322540, PermissionTableRva = 0x32BC48;
        internal const int Types = 90, Slots = UnitVariantRangeNative.Slots, UnitStride = UnitVariantRangeNative.UnitStride;
        internal const int RawGlobalId = UnitVariantRangeNative.UnitSentinel + UnitVariantRangeNative.GlobalIdOffset;
        internal const int PathConnectionModeOffset = 0x35C;
        // Encode: low byte = pathfinding type + 1; SurfaceDiffers = the surface class differs from the carrier's;
        // SurfaceRestricted = the pathfinding type is a restricted (large) surface type.
        internal const int TypeMask = 0xFF, SurfaceDiffers = 0x100, SurfaceRestricted = 0x200;

        internal static readonly byte[] PermissionBytes = NativeInlineStub.Hex("4863C24869D090040000480FBF840AE6060000");
        internal static readonly byte[] PermissionTail = NativeInlineStub.Hex("4963C8486BD15A488D0D8F9F1A004803C28B848198FEFFFFC3");
        internal static readonly byte[] MoveProfileBytes = NativeInlineStub.Hex("480FBF87E60600008B848240253200");
        internal static readonly byte[] MoveProfileContext = NativeInlineStub.Hex("4863F24533D24869FE900400004D63F0488D15559DE6FF4803F94963E94C8BF9");
        internal static readonly byte[] SearchProfileBytes = NativeInlineStub.Hex("480FBF83E6060000458BA48640253200");
        internal static readonly byte[] SearchProfileContext = NativeInlineStub.Hex("4C63FA4C8D35F01DE7FF4969DF900400004963E84803D94963F1");
        internal static readonly byte[] EndAttackProfileBytes = NativeInlineStub.Hex("83BC874025320000C68419A70A000000");
        internal static readonly byte[] EndAttackProfileContext = NativeInlineStub.Hex(
            "4C63D2488D1D20F564064969CA90040000");
        internal static readonly byte[] EndAttackTypeLoad = NativeInlineStub.Hex(
            "480FBF8419E606000048897C2440488D3DE870E6FFC78419C006000000000000C684195A0A000000");
        internal static readonly byte[] SurfaceCallBytes = NativeInlineStub.Hex("E8C173F5FF85C00F84520400004084ED");
        internal static readonly byte[] SurfaceEntry = NativeInlineStub.Hex(
            "4863C24C8D1D9632F2FF4C69D090040000430FBF841AE68A7E0683C0E483F8370F8794000000" +
            "4898410FB6840328CE0D00418B8C8320CE0D004903CBFFE1");
        internal static readonly byte[] SurfaceBody = NativeInlineStub.Hex(
            "8B442428428D04C84898418B8483B0ED05044103C04863C8418B948BB0718F048BC22502010000" +
            "3D02010000750C664183BC4B50AAB604007442F7C200010010743A490FBF844B50AAB604" +
            "6685C0741B4869C82C0300004A0FBF8419DECC4C064183BC83D0682E00007511" +
            "B805000000664389841A4C8E7E0633C0C3B801000000C3");

        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly HookHandle<X64InlineHook> permission = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> moveProfile = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> searchProfile = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> endAttackProfile = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> surfaceCall = new HookHandle<X64InlineHook>();
        private static readonly object Gate = new object();
        private static (UnitVariantDefinition Definition, int Type)[] rows = Array.Empty<(UnitVariantDefinition, int)>();
        private static UnitVariantSlotTable table;
        private static IntPtr memory, counters;
        private static long module;
        private static bool[] restricted = new bool[Types];
        // Units whose ladder mode this owner changed: slot -> GlobalId.
        private static readonly Dictionary<int, (uint GlobalId, ushort Previous, ushort Applied)> laddered =
            new Dictionary<int, (uint, ushort, ushort)>();
        private static readonly List<int> stale = new List<int>();
        private static readonly Dictionary<uint, int> activeIdentities = new Dictionary<uint, int>();
        private static ManualLogSource log;
        private static string unavailable = "Variant pathfinding is not initialised.";

        // Diagnostics for test plugins (read by reflection). The native counters are mirrored after every rebuild.
        internal static long Rebuilds, LadderModeWrites, PermissionOverrides, ProfileOverrides, SurfaceOverrides;
        internal const int PermissionCounter = 0, ProfileCounter = 1, SurfaceCounter = 2, CounterCount = 3;

        internal static bool IsReady => Publication.IsReady && unavailable == null;
        internal static string Diagnostic => unavailable ?? string.Empty;

        internal static NativeSiteSpan[] Spans() => new[]
        {
            new NativeSiteSpan(PermissionRva, PermissionLength, NativeSiteMode.Exclusive),
            new NativeSiteSpan(MoveProfileRva, MoveProfileLength, NativeSiteMode.Exclusive),
            new NativeSiteSpan(SearchProfileRva, SearchProfileLength, NativeSiteMode.Exclusive),
            new NativeSiteSpan(EndAttackProfileRva, EndAttackProfileLength, NativeSiteMode.Exclusive),
            new NativeSiteSpan(SurfaceCallRva, SurfaceCallLength, NativeSiteMode.Exclusive),
            // Entered directly by the surface stub; must stay unpatched.
            new NativeSiteSpan(SurfaceRestrictedRva, SurfaceBody.Length, NativeSiteMode.Observe)
        };

        internal static int Encode(int type, int carrier, bool[] restrictedTypes)
        {
            if (type <= 0 || type >= Types - 1) return 0;
            bool to = restrictedTypes[type], from = carrier >= 0 && carrier < Types && restrictedTypes[carrier];
            return (type + 1) | (to != from ? SurfaceDiffers : 0) | (to ? SurfaceRestricted : 0);
        }

        // The surface switch of the load image: types 0x1C..0x53 index a byte map whose entry selects the restricted
        // branch 0xDCD9E or the pass 0xDCE1A; every other type passes.
        internal static bool[] RestrictedSurfaceTypes(ReadOnlySpan<byte> image)
        {
            if (image.Length < SurfaceSwitchRva + 8 + SurfaceSwitchCount) throw new InvalidOperationException("Surface switch outside image.");
            int first = MemoryMarshal.Read<int>(image.Slice(SurfaceSwitchRva)), second = MemoryMarshal.Read<int>(image.Slice(SurfaceSwitchRva + 4));
            if (first != SurfaceRestrictedRva || second != SurfaceRestrictedRva + 0x7C)
                throw new InvalidOperationException("Surface switch targets differ.");
            var result = new bool[Types];
            for (int i = 0; i < SurfaceSwitchCount; i++)
            {
                byte index = image[SurfaceSwitchRva + 8 + i];
                if (index > 1) throw new InvalidOperationException("Surface switch map differs.");
                result[SurfaceSwitchFirst + i] = index == 0;
            }
            return result;
        }

        // Startup step after mission lifecycle and simulation ticks are available.
        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            Publication.ThrowIfUnavailable(); if (Publication.IsReady) return;
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
            { unavailable = "Variant pathfinding needs the audited native image."; throw new InvalidOperationException(unavailable); }
            var group = new NativeInlineStubGroup(SiteGroup, Publication);
            try
            {
                var image = context.Memory;
                if (image.Length < UnitVariantRangeNative.ManagerRva + UnitVariantRangeNative.UnitSentinel + Slots * UnitStride ||
                    image.Length < PermissionTableRva + 7 * Types * sizeof(int) || image.Length < LadderModeRva + Types * sizeof(int) ||
                    Marshal.SizeOf(typeof(GameUnit)) != UnitStride ||
                    Marshal.OffsetOf(typeof(GameUnit), nameof(GameUnit.r_GlobalId)).ToInt32() != UnitVariantRangeNative.GlobalIdOffset ||
                    Marshal.OffsetOf(typeof(GameUnit), nameof(GameUnit.r_PathConnectionMode)).ToInt32() != PathConnectionModeOffset ||
                    typeof(GameUnit).GetField(nameof(GameUnit.r_PathConnectionMode))?.FieldType != typeof(ushort))
                    throw new InvalidOperationException("Variant pathfinding: unit layout or image size differs.");
                var sites = Sites();
                foreach (var site in sites)
                    if (!NativeInlineStub.SnapshotMatches(image, site.Rva, site.Bytes))
                        throw new InvalidOperationException("Variant pathfinding reference bytes differ at RVA 0x" + site.Rva.ToString("X") + ".");
                if (!NativeInlineStub.SnapshotMatches(image, PermissionRva + PermissionLength, PermissionTail) ||
                    !NativeInlineStub.SnapshotMatches(image, MoveProfileRva - MoveProfileContext.Length, MoveProfileContext) ||
                    !NativeInlineStub.SnapshotMatches(image, SearchProfileRva - SearchProfileContext.Length, SearchProfileContext) ||
                    !NativeInlineStub.SnapshotMatches(image, 0x198ED6, EndAttackProfileContext) ||
                    !NativeInlineStub.SnapshotMatches(image, EndAttackProfileRva - EndAttackTypeLoad.Length, EndAttackTypeLoad) ||
                    !NativeInlineStub.SnapshotMatches(image, SurfaceRva, SurfaceEntry) ||
                    !NativeInlineStub.SnapshotMatches(image, SurfaceRestrictedRva, SurfaceBody))
                    throw new InvalidOperationException("Variant pathfinding context bytes differ in the load image.");
                bool[] restrictedTypes = RestrictedSurfaceTypes(image);
                foreach (var site in sites)
                {
                    byte[] live = NativeInlineStub.ReadLive(context.ModuleHandle, site.Rva, site.Bytes.Length);
                    if (!live.AsSpan().SequenceEqual(site.Bytes))
                        throw new InvalidOperationException("Variant pathfinding RVA 0x" + site.Rva.ToString("X") + " is already modified: " +
                            BitConverter.ToString(live) + ".");
                }
                if (!NativeInlineStub.ReadLive(context.ModuleHandle, SurfaceRestrictedRva, SurfaceBody.Length).AsSpan().SequenceEqual(SurfaceBody))
                    throw new InvalidOperationException("Variant pathfinding: the native surface branch 0xDCD9E is already modified.");
                ulong image64 = unchecked((ulong)context.ModuleHandle.ToInt64());
                foreach (var site in sites)
                    if (NativeInlineStub.ProbeDisplacement(image64 + (uint)site.Rva, site.Length) != site.Length)
                        throw new InvalidOperationException("Variant pathfinding backend span differs at RVA 0x" + site.Rva.ToString("X") + ".");

                memory = Marshal.AllocHGlobal(Slots * UnitVariantSlotTable.EntrySize);
                for (int i = 0; i < Slots; i++) Marshal.WriteInt64(memory, i * UnitVariantSlotTable.EntrySize, 0L);
                counters = Marshal.AllocHGlobal(CounterCount * sizeof(long));
                for (int i = 0; i < CounterCount; i++) Marshal.WriteInt64(counters, i * sizeof(long), 0L);
                var candidate = new UnitVariantSlotTable(memory, Slots);
                var addresses = new Addresses(image64, unchecked((ulong)memory.ToInt64()), unchecked((ulong)counters.ToInt64()));
                var handles = new[] { permission, moveProfile, searchProfile, endAttackProfile, surfaceCall };
                for (int i = 0; i < sites.Length; i++)
                    NativeInlineStub.ExpectedStub(image64 + (uint)sites[i].Rva, sites[i].Bytes, sites[i].Length, Generator(sites[i].Rva, addresses),
                        image64 + NativeInlineStub.PreflightStubOffset, "Invalid variant pathfinding instruction span.");
                void Verify(bool installed)
                {
                    for (int i = 0; i < sites.Length; i++)
                    {
                        var site = sites[i]; ulong at = image64 + (uint)site.Rva;
                        NativeInlineStub.Verify(handles[i], at, site.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(at, site.Bytes, site.Length, Generator(site.Rva, addresses), stub,
                                "Invalid variant pathfinding instruction span."),
                            check => "Invalid variant pathfinding hook at RVA 0x" + site.Rva.ToString("X") + ": " + check);
                    }
                }

                group.Claim(Spans());
                group.Begin(context.Region);
                for (int i = 0; i < sites.Length; i++)
                    group.Add(handles[i], image64 + (uint)sites[i].Rva, Generator(sites[i].Rva, addresses), sites[i].Length);
                var result = group.Commit("Incomplete variant pathfinding hook preparation.");
                Verify(false);
                module = context.ModuleHandle.ToInt64();
                restricted = restrictedTypes;
                Volatile.Write(ref table, candidate);
                group.Publish(result, typeof(UnitVariantPathNative), () => Verify(true));
                NativeApiLog.Info(log, "Variant pathfinding hooks installed: rva=0x181E00/19, 0x1962B4/15, 0x18E220/16, 0x198F2B/16, " +
                    "0x18599A/16; table " + Slots + " slots; process lifetime.");
            }
            catch (Exception error)
            {
                group.RollbackUnpublished(() =>
                {
                    Volatile.Write(ref table, null);
                    if (memory != IntPtr.Zero) Marshal.FreeHGlobal(memory);
                    if (counters != IntPtr.Zero) Marshal.FreeHGlobal(counters);
                    memory = IntPtr.Zero; counters = IntPtr.Zero; module = 0;
                });
                unavailable = "Variant pathfinding is unavailable: " + error.Message;
                throw;
            }

            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out var lifecycle, out var diagnostic) ||
                !lifecycle.TryRegisterObserver("unit-variant-path", null, _ => Clear(), null, out diagnostic))
            {
                unavailable = "Variant pathfinding needs mission lifecycle: " + diagnostic?.Reason;
                throw new InvalidOperationException(unavailable);
            }
            // After the identity reconcile (order -1000) and the range table (-990).
            if (!SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, "unit-variant-path/table", Tick, out string reason, -989))
            {
                unavailable = "Variant pathfinding needs simulation ticks: " + reason;
                throw new InvalidOperationException(unavailable);
            }
            unavailable = null;
        }

        internal readonly struct Site
        {
            internal Site(int rva, int length, byte[] bytes) { Rva = rva; Length = length; Bytes = bytes; }
            internal int Rva { get; }
            internal int Length { get; }
            internal byte[] Bytes { get; }
        }

        internal static Site[] Sites() => new[]
        {
            new Site(PermissionRva, PermissionLength, PermissionBytes),
            new Site(MoveProfileRva, MoveProfileLength, MoveProfileBytes),
            new Site(SearchProfileRva, SearchProfileLength, SearchProfileBytes),
            new Site(EndAttackProfileRva, EndAttackProfileLength, EndAttackProfileBytes),
            new Site(SurfaceCallRva, SurfaceCallLength, SurfaceCallBytes)
        };

        internal readonly struct Addresses
        {
            internal Addresses(ulong module, ulong table, ulong counters) { Module = module; Table = table; Counters = counters; }
            internal ulong Module { get; }
            internal ulong Table { get; }
            internal ulong Counters { get; }
            internal ulong Counter(int index) => Counters + (ulong)(index * sizeof(long));
            internal ulong UnitGlobalIds => Module + UnitVariantRangeNative.ManagerRva + RawGlobalId;
        }

        internal static NativeInlineStub.Generator Generator(int rva, Addresses at)
        {
            switch (rva)
            {
                case PermissionRva: return (a, o, b) => GeneratePermission(a, o, b, at);
                case MoveProfileRva: return (a, o, b) => GenerateMoveProfile(a, o, b, at);
                case SearchProfileRva: return (a, o, b) => GenerateSearchProfile(a, o, b, at);
                case EndAttackProfileRva: return (a, o, b) => GenerateEndAttackProfile(a, o, b, at);
                case SurfaceCallRva: return (a, o, b) => GenerateSurfaceCall(a, o, b, at);
                default: throw new ArgumentOutOfRangeException(nameof(rva));
            }
        }

        // Every variant with its own pathfinding type; replaced whole by UnitVariantValuesRuntime.Set.
        internal static void Publish((UnitVariantDefinition Definition, int Type)[] next) =>
            Volatile.Write(ref rows, next ?? Array.Empty<(UnitVariantDefinition, int)>());

        private static void Clear()
        {
            var current = Volatile.Read(ref table);
            if (current == null) return;
            lock (Gate) { current.Clear(); laddered.Clear(); activeIdentities.Clear(); }
        }

        // Also used by the identity publisher while the engine is still held.
        internal static void Refresh() => Tick(0);

        internal static void UpdateMember(int slot, uint globalId, UnitIdentitySnapshot identity, UnitVariantValues values)
        {
            var current = Volatile.Read(ref table);
            if (current == null || !IsReady) return;
            lock (Gate)
            {
                if (values?.PathfindingAs is int type && !identity.IsPendingRecruitment &&
                    current.Set(slot, globalId, Encode(type, identity.NativeType, restricted)))
                {
                    activeIdentities[globalId] = slot;
                    ApplyLadderMode(slot, globalId, LadderMode(type));
                    return;
                }
                current.Remove(slot, globalId);
                activeIdentities.Remove(globalId);
                if (laddered.TryGetValue(slot, out var previous) && previous.GlobalId == globalId) RestoreLadderMode(slot);
            }
        }

        internal static bool TryGetEffectiveType(uint globalId, out eChimps type, out bool surfaceDiffers)
        {
            type = default;
            surfaceDiffers = false;
            var current = Volatile.Read(ref table);
            if (globalId == 0 || current == null || !IsReady || Volatile.Read(ref rows).Length == 0) return false;
            lock (Gate)
            {
                if (!activeIdentities.TryGetValue(globalId, out int slot) ||
                    !current.TryRead(slot, globalId, out int encoded) ||
                    !UnitAccess.TryGetById(slot, out GameUnit* unit, out _) || unit->r_GlobalId != globalId ||
                    !UnitAccess.IsReallyAlive(unit)) return false;
                type = (eChimps)((encoded & TypeMask) - 1);
                surfaceDiffers = (encoded & SurfaceDiffers) != 0;
                return true;
            }
        }

        private static void Tick(int ignored)
        {
            var current = Volatile.Read(ref table);
            if (current == null || !Publication.IsReady) return;
            try
            {
                var wanted = Volatile.Read(ref rows);
                lock (Gate)
                {
                    if (wanted.Length == 0 && current.ActiveCount == 0 && laddered.Count == 0) return;
                    current.Begin();
                    activeIdentities.Clear();
                    foreach (var row in wanted)
                    {
                        var members = UnitIdentityRuntime.Instance.Members(row.Definition);
                        for (int i = 0; i < members.Count; i++)
                        {
                            UnitIdentitySnapshot member = members[i];
                            if (member.IsPendingRecruitment) continue; // still a peasant walking to the barracks
                            int value = Encode(row.Type, member.NativeType, restricted);
                            if (value == 0 || !current.Set(member.UnitId, member.GlobalId, value)) continue;
                            activeIdentities[member.GlobalId] = member.UnitId;
                            ApplyLadderMode(member.UnitId, member.GlobalId, LadderMode(row.Type));
                        }
                    }
                    current.End();
                    RestoreLadderModes(current);
                }
                Interlocked.Increment(ref Rebuilds);
                Mirror();
            }
            catch (Exception error)
            {
                RuntimeHealth.Failure(log, "unit-variant-values/path", false, "Variant pathfinding table failed: " + error.Message);
            }
        }

        private static ushort LadderMode(int type) =>
            module == 0 || type < 0 || type >= Types ? (ushort)0 : (ushort)(*(int*)(module + LadderModeRva + type * sizeof(int)) & 0xFFFF);

        private static void ApplyLadderMode(int slot, uint globalId, ushort mode)
        {
            if (!UnitAccess.TryGetById(slot, out GameUnit* unit, out _) || unit->r_GlobalId != globalId) return;
            ushort live = unit->r_PathConnectionMode;
            bool retained = laddered.TryGetValue(slot, out var previous) && previous.GlobalId == globalId && previous.Applied == live;
            if (!retained && live == mode) { laddered.Remove(slot); return; }
            laddered[slot] = (globalId, retained ? previous.Previous : live, mode);
            if (live == mode) return;
            unit->r_PathConnectionMode = mode;
            Interlocked.Increment(ref LadderModeWrites);
        }

        // A unit that left the set gets its carrier's ladder mode back if it is still the same unit.
        private static void RestoreLadderModes(UnitVariantSlotTable current)
        {
            stale.Clear();
            foreach (var entry in laddered)
                if (!current.TryRead(entry.Key, entry.Value.GlobalId, out _)) stale.Add(entry.Key);
            foreach (int slot in stale) RestoreLadderMode(slot);
        }

        private static void RestoreLadderMode(int slot)
        {
            var previous = laddered[slot];
            laddered.Remove(slot);
            if (!UnitAccess.TryGetById(slot, out GameUnit* unit, out _) || unit->r_GlobalId != previous.GlobalId ||
                unit->r_PathConnectionMode != previous.Applied || previous.Previous == previous.Applied) return;
            unit->r_PathConnectionMode = previous.Previous;
            Interlocked.Increment(ref LadderModeWrites);
        }

        private static void Mirror()
        {
            if (counters == IntPtr.Zero) return;
            Volatile.Write(ref PermissionOverrides, Marshal.ReadInt64(counters, PermissionCounter * sizeof(long)));
            Volatile.Write(ref ProfileOverrides, Marshal.ReadInt64(counters, ProfileCounter * sizeof(long)));
            Volatile.Write(ref SurfaceOverrides, Marshal.ReadInt64(counters, SurfaceCounter * sizeof(long)));
        }

        // rax = the variant's pathfinding type when slot/unit carry a matching table entry; s1 and s2 are saved and restored.
        // Flags are clobbered.
        internal static void GenerateTypeOverride(Assembler asm, AssemblerRegister64 slot, AssemblerMemoryOperand unitGlobalId,
            AssemblerRegister64 s1, AssemblerRegister64 s2, AssemblerRegister32 s2d, ulong tableAddress, ulong counter)
        {
            var keep = asm.CreateLabel();
            asm.push(s1); asm.push(s2);
            asm.cmp(slot, Slots); asm.jae(keep);
            asm.mov(s1, tableAddress);
            asm.mov(s2d, unitGlobalId);
            asm.cmp(s2d, __dword_ptr[s1 + slot * 8 + 4]); asm.jne(keep);
            asm.mov(s2d, __dword_ptr[s1 + slot * 8]);
            asm.and(s2d, TypeMask); asm.je(keep);
            asm.dec(s2d);
            asm.mov(eax, s2d);
            asm.mov(s1, counter);
            asm.@lock.inc(__qword_ptr[s1]);
            asm.Label(ref keep);
            asm.pop(s2); asm.pop(s1);
        }

        internal static void GeneratePermission(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, Addresses at)
        {
            if (back != at.Module + PermissionRva + PermissionLength || original.Length != 3 || original[0].Code != Code.Movsxd_r64_rm32 ||
                original[1].Code != Code.Imul_r64_rm64_imm32 || original[2].Code != Code.Movsx_r64_rm16)
                throw new InvalidOperationException("Variant pathfinding permission span changed.");
            // Leaf (manager rcx, unit id edx, class r8d); r9/r10 are saved, rax is rewritten by the original.
            var none = asm.CreateLabel(); var lookup = asm.CreateLabel(); var done = asm.CreateLabel();
            asm.push(r9); asm.push(r10);
            asm.xor(r10d, r10d);
            asm.movsxd(r9, edx);
            asm.cmp(r9, Slots); asm.jae(lookup);
            asm.imul(rax, r9, UnitStride);
            asm.mov(eax, __dword_ptr[rax + rcx + RawGlobalId]);
            asm.mov(r10, at.Table);
            asm.cmp(eax, __dword_ptr[r10 + r9 * 8 + 4]); asm.jne(none);
            asm.mov(r10d, __dword_ptr[r10 + r9 * 8]);
            asm.and(r10d, TypeMask);
            asm.jmp(lookup);
            asm.Label(ref none);
            asm.xor(r10d, r10d);
            asm.Label(ref lookup);
            foreach (Instruction instruction in original) asm.AddInstruction(instruction);
            asm.test(r10d, r10d); asm.je(done);
            asm.lea(eax, __dword_ptr[r10 - 1]);
            asm.mov(r9, at.Counter(PermissionCounter));
            asm.@lock.inc(__qword_ptr[r9]);
            asm.Label(ref done);
            asm.pop(r10); asm.pop(r9);
        }

        internal static void GenerateMoveProfile(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, Addresses at)
        {
            if (back != at.Module + MoveProfileRva + MoveProfileLength || original.Length != 2 || original[0].Code != Code.Movsx_r64_rm16 ||
                original[1].Code != Code.Mov_r32_rm32)
                throw new InvalidOperationException("Variant pathfinding move-order span changed.");
            // rsi = slot, rdi = unit, rdx = image base (read by the original table load).
            asm.AddInstruction(original[0]);
            GenerateTypeOverride(asm, rsi, __dword_ptr[rdi + RawGlobalId], rcx, r11, r11d, at.Table, at.Counter(ProfileCounter));
            asm.AddInstruction(original[1]);
        }

        internal static void GenerateSearchProfile(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, Addresses at)
        {
            if (back != at.Module + SearchProfileRva + SearchProfileLength || original.Length != 2 || original[0].Code != Code.Movsx_r64_rm16 ||
                original[1].Code != Code.Mov_r32_rm32)
                throw new InvalidOperationException("Variant pathfinding target-search span changed.");
            // r15 = slot, rbx = unit, r14 = image base; rax (the carrier type) is restored after the table read.
            asm.AddInstruction(original[0]);
            asm.push(rax);
            GenerateTypeOverride(asm, r15, __dword_ptr[rbx + RawGlobalId], rcx, rdx, edx, at.Table, at.Counter(ProfileCounter));
            asm.AddInstruction(original[1]);
            asm.pop(rax);
        }

        internal static void GenerateEndAttackProfile(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, Addresses at)
        {
            if (back != at.Module + EndAttackProfileRva + EndAttackProfileLength || original.Length != 2 || original[0].Code != Code.Cmp_rm32_imm8 ||
                original[1].Code != Code.Mov_rm8_imm8)
                throw new InvalidOperationException("Variant pathfinding end-attack span changed.");
            // r10 = slot, rcx + rbx = unit, rax = carrier type, rdi = image base. The original cmp sets the flags for the
            // following jne; pop and mov leave them unchanged.
            asm.push(rax);
            GenerateTypeOverride(asm, r10, __dword_ptr[rcx + rbx + RawGlobalId], rdx, r11, r11d, at.Table, at.Counter(ProfileCounter));
            asm.AddInstruction(original[0]);
            asm.pop(rax);
            asm.AddInstruction(original[1]);
        }

        internal static void GenerateSurfaceCall(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, Addresses at)
        {
            if (back != at.Module + SurfaceCallRva + SurfaceCallLength || original.Length != 4 || original[0].Code != Code.Call_rel32_64 ||
                original[0].NearBranchTarget != at.Module + SurfaceRva || original[1].Code != Code.Test_rm32_r32 ||
                original[2].Code != Code.Je_rel32_64 || original[3].Code != Code.Test_rm8_r8)
                throw new InvalidOperationException("Variant pathfinding surface call span changed.");
            // Before the call: rcx = path context, edx = unit id, r8d/r9d = tile, [rsp+0x20] = direction. rax, r10 and r11
            // are free (volatile across the call). Nothing is pushed before the direct call so argument five keeps its slot.
            var native = asm.CreateLabel(); var restrictedBranch = asm.CreateLabel(); var done = asm.CreateLabel();
            asm.cmp(edx, Slots); asm.jae(native);
            asm.mov(eax, edx);
            asm.imul(rax, rax, UnitStride);
            asm.mov(r10, at.UnitGlobalIds);
            asm.mov(r10d, __dword_ptr[r10 + rax]);
            asm.mov(r11, at.Table);
            asm.mov(eax, edx);
            asm.cmp(r10d, __dword_ptr[r11 + rax * 8 + 4]); asm.jne(native);
            asm.mov(eax, __dword_ptr[r11 + rax * 8]);
            asm.test(eax, SurfaceDiffers); asm.je(native);
            asm.mov(r11, at.Counter(SurfaceCounter));
            asm.@lock.inc(__qword_ptr[r11]);
            asm.test(eax, SurfaceRestricted); asm.jne(restrictedBranch);
            asm.mov(eax, 1);
            asm.jmp(done);
            asm.Label(ref restrictedBranch);
            asm.mov(eax, edx);
            asm.imul(r10, rax, UnitStride);
            asm.mov(r11, at.Module);
            asm.mov(rax, at.Module + SurfaceRestrictedRva);
            asm.call(rax);
            asm.jmp(done);
            asm.Label(ref native);
            asm.AddInstruction(original[0]);
            asm.Label(ref done);
            for (int i = 1; i < original.Length; i++) asm.AddInstruction(original[i]);
        }
    }
}
