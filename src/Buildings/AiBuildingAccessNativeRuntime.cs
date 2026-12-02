using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Extensions;
using RedBird.X64.Hooks;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Buildings
{
    internal static unsafe class AiBuildingAccessNativeRuntime
    {
        private const string SiteGroup = "Buildings.AiBuildingAccessExemptions";
        internal const int BuildRva = 0xC3BF0;
        internal const int SweepRva = 0xC8F50;
        internal const int SweepAccessRva = 0xC8FB6;
        internal const int SweepNextRva = 0xC9044;

        private const string BuildFunctionHash = "1AC2D046356187774EE0EF0C7F782C59B3E416BAEDDBD463305304CF709EB0B0";
        private const string SweepFunctionHash = "264626BC7F8DF068554A8BDEC2C54304C079F89D8BD6F7690A707A9A0377A2B8";
        internal static readonly byte[] BuildBytes = NativeInlineStub.Hex("4883EC384963C04C8D1502C4F3FF");
        internal static readonly byte[] SweepBytes = NativeInlineStub.Hex("480FBF430241833C84000F857E000000");
        private static readonly byte[] BuildContinueBytes = NativeInlineStub.Hex("4183BC82E04F2E0000");
        private static readonly byte[] SweepContinueBytes = NativeInlineStub.Hex("4533C0");
        private static readonly byte[] SweepNextBytes = NativeInlineStub.Hex("FFC6");

        // RBX in the sweep points at the current record's alive word (+0xD0 relative to
        // GameBuilding). Type is two bytes after it, group is at GameBuilding+0x2A8.
        private const int GroupFromAlive = 0x1D8;
        private const int GroupFieldOffset = 0x2A8;
        private const int TypeFromAlive = 2;
        internal const int VanillaTableRva = 0x2E4FE0;
        internal const int BitmapOffset = sizeof(long);
        private const int StateSize = BitmapOffset + 2 * sizeof(ulong);

        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly HookHandle<X64InlineHook> Build = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> Sweep = new HookHandle<X64InlineHook>();
        private static IntPtr state;
        private static bool attempted;
        private static string unavailable = "AI building access hooks have not been initialized.";

        internal static bool IsAvailable => Publication.IsReady && Volatile.Read(ref unavailable) == null;
        internal static string UnavailableReason => Volatile.Read(ref unavailable) ?? string.Empty;

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (attempted) return;
            attempted = true;
            var group = new NativeInlineStubGroup(SiteGroup, Publication);
            try
            {
                if (context == null || context.ModuleHandle == IntPtr.Zero ||
                    !string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The AI building access rules require the audited native DLL.");
                if (EngineMonitor.Field == null)
                    throw new InvalidOperationException("The game engine monitor contract is unavailable.");
                ValidatePristine(context.Memory);
                ValidateBuildingLayout();
                ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());

                // Refuse a foreign writer before asking RedBird to decode either live span.
                CheckOwnSpan(BuildRva, BuildBytes);
                CheckOwnSpan(SweepAccessRva, SweepBytes);
                ValidateLiveBoundary(context.ModuleHandle, BuildRva + BuildBytes.Length, BuildContinueBytes);
                ValidateLiveBoundary(context.ModuleHandle, SweepAccessRva + SweepBytes.Length, SweepContinueBytes);
                ValidateLiveBoundary(context.ModuleHandle, SweepNextRva, SweepNextBytes);

                state = Marshal.AllocHGlobal(StateSize);
                new Span<byte>((void*)state, StateSize).Clear();
                ulong stateAddress = unchecked((ulong)state.ToInt64());
                NativeInlineStub.Generator build = (assembler, _, _) => EmitBuild(assembler, image, stateAddress);
                NativeInlineStub.Generator sweep = (assembler, _, _) => EmitSweep(assembler, image, stateAddress);
                CheckBackend(BuildRva, BuildBytes, build);
                CheckBackend(SweepAccessRva, SweepBytes, sweep);

                group.Claim(new[]
                {
                    new NativeSiteSpan(BuildRva, BuildBytes.Length, NativeSiteMode.Exclusive),
                    new NativeSiteSpan(SweepAccessRva, SweepBytes.Length, NativeSiteMode.Exclusive)
                });
                group.Begin(context.Region);
                group.Add(Build, image + BuildRva, build, BuildBytes.Length, "build access");
                group.Add(Sweep, image + SweepAccessRva, sweep, SweepBytes.Length, "demolition sweep access");
                var prepared = group.Commit("The AI building access hook pair could not be prepared.");
                Verify(Build, BuildRva, BuildBytes, build, false);
                Verify(Sweep, SweepAccessRva, SweepBytes, sweep, false);
                group.Publish(prepared, typeof(AiBuildingAccessNativeRuntime), () =>
                {
                    Verify(Build, BuildRva, BuildBytes, build, true);
                    Verify(Sweep, SweepAccessRva, SweepBytes, sweep, true);
                });
                Volatile.Write(ref unavailable, null);
                NativeApiLog.Info(log, "AI_BUILDING_ACCESS: reference-rva build 0xC3BF0–0xC3BFD (4/3/7), continues 0xC3BFE, " +
                    "sweep 0xC8FB6–0xC8FC5 (5/5/6), continues 0xC8FC6 or 0xC9044. Initially inactive.");

                void CheckOwnSpan(int rva, byte[] bytes)
                {
                    NativeForeignPatchGuard.RequireUnpatched(image + (uint)rva, bytes.Length, SiteGroup, SiteGroup);
                    if (!NativeInlineStub.ReadLive(context.ModuleHandle, rva, bytes.Length).AsSpan().SequenceEqual(bytes))
                        throw new InvalidOperationException($"Live AI building access bytes differ at RVA 0x{rva:X}.");
                }

                void CheckBackend(int rva, byte[] bytes, NativeInlineStub.Generator generate)
                {
                    if (NativeInlineStub.ProbeDisplacement(image + (uint)rva, bytes.Length) != bytes.Length)
                        throw new InvalidOperationException($"AI building access displacement differs at RVA 0x{rva:X}.");
                    byte[] preflightBytes = ExpectedStub(image, rva, bytes, generate, image + NativeInlineStub.PreflightStubOffset);
                    if (preflightBytes.Length == 0)
                        throw new InvalidOperationException($"AI building access stub is empty at RVA 0x{rva:X}.");
                }

                void Verify(HookHandle<X64InlineHook> handle, int rva, byte[] bytes,
                    NativeInlineStub.Generator generate, bool installed)
                {
                    if (!NativeInlineStub.IsPrepared(handle, installed, image + (uint)rva, bytes.Length))
                        throw new InvalidOperationException($"AI building access backend validation failed at RVA 0x{rva:X}.");
                    IntPtr stubAddress = handle.Hook.StubAddress;
                    byte[] expected = ExpectedStub(image, rva, bytes, generate, unchecked((ulong)stubAddress.ToInt64()));
                    if (!NativeCodeReader.ReadBounded(stubAddress, expected.Length).AsSpan().SequenceEqual(expected))
                        throw new InvalidOperationException($"AI building access stub validation failed at RVA 0x{rva:X}.");
                    if (installed && !MatchesInstalled(handle, bytes.Length))
                        throw new InvalidOperationException($"AI building access patch validation failed at RVA 0x{rva:X}.");
                }
            }
            catch (Exception error)
            {
                Volatile.Write(ref unavailable, error.Message);
                group.RollbackUnpublished(() =>
                {
                    if (state == IntPtr.Zero) return;
                    Marshal.FreeHGlobal(state);
                    state = IntPtr.Zero;
                });
                NativeApiLog.Error(log, "AI_BUILDING_ACCESS: " + error.Message);
            }
        }

        internal static bool Recheck()
        {
            if (!IsAvailable) return false;
            if (MatchesInstalled(Build, BuildBytes.Length) && MatchesInstalled(Sweep, SweepBytes.Length)) return true;

            // The common guard owns late-patch diagnostics, including expected/live bytes and owner hints.
            Volatile.Write(ref unavailable, "A foreign patch replaced a published AI building access hook.");
            Volatile.Write(ref *(int*)state, 0);
            NativeForeignPatchGuard.Recheck();
            return false;
        }

        // DLL_RunTick and startup construction both run within EngineInterface.threadLock.
        // Hold the same monitor while replacing the two words so native readers see an immutable
        // per-world snapshot. The single process-lifetime buffer never gets reclaimed or resized.
        internal static bool Publish(ulong low, ulong high)
        {
            if ((low | high) == 0)
            {
                if (state != IntPtr.Zero && Publication.IsReady) Volatile.Write(ref *(int*)state, 0);
                return true;
            }

            object engine = EngineMonitor.Current;
            if (engine == null) return false;
            lock (engine)
            {
                if (!Recheck()) return false;
                *(ulong*)(state + BitmapOffset) = low;
                *(ulong*)(state + BitmapOffset + sizeof(ulong)) = high;
                Volatile.Write(ref *(int*)state, 1);
                return true;
            }
        }

        internal static void ValidatePristine(ReadOnlySpan<byte> memory)
        {
            if (!NativeInlineStub.SnapshotMatches(memory, BuildRva, BuildBytes) ||
                !NativeInlineStub.SnapshotMatches(memory, BuildRva + BuildBytes.Length, BuildContinueBytes) ||
                !NativeInlineStub.SnapshotMatches(memory, SweepAccessRva, SweepBytes) ||
                !NativeInlineStub.SnapshotMatches(memory, SweepAccessRva + SweepBytes.Length, SweepContinueBytes) ||
                !NativeInlineStub.SnapshotMatches(memory, SweepNextRva, SweepNextBytes) ||
                ApiSharedRuntime.ComputeSha256(memory.Slice(BuildRva, 133)) != BuildFunctionHash ||
                ApiSharedRuntime.ComputeSha256(memory.Slice(SweepRva, 291)) != SweepFunctionHash)
                throw new InvalidOperationException("The AI building access native control-flow contract changed.");

            var table = memory.Slice(VanillaTableRva, (int)eStructs.STRUCT_MAX * sizeof(int));
            for (int type = 1; type < (int)eStructs.STRUCT_MAX; type++)
            {
                ulong expected = type < 64 ? AiBuildingAccessSelection.VanillaLow : AiBuildingAccessSelection.VanillaHigh;
                bool enabled = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(type * sizeof(int), sizeof(int))) != 0;
                if (enabled != ((expected & (1UL << (type & 63))) != 0))
                    throw new InvalidOperationException($"The AI building access table differs for structure {(eStructs)type}.");
            }
        }

        private static void ValidateBuildingLayout()
        {
            Type record = typeof(SHCDESE.Interop.GameBuilding);
            int alive = Marshal.OffsetOf(record, nameof(SHCDESE.Interop.GameBuilding.r_AliveState)).ToInt32();
            int type = Marshal.OffsetOf(record, nameof(SHCDESE.Interop.GameBuilding.r_BuildingType)).ToInt32();
            int group = Marshal.OffsetOf(record, nameof(SHCDESE.Interop.GameBuilding.N0000178A)).ToInt32();
            if (alive != 0xD0 || type != alive + TypeFromAlive || group != GroupFieldOffset)
                throw new InvalidOperationException("The AI building record fields differ from the audited layout.");
        }

        private static void ValidateLiveBoundary(IntPtr module, int rva, byte[] expected)
        {
            if (!NativeInlineStub.AcceptsLiveBoundary(NativeInlineStub.ReadLive(module, rva, expected.Length), expected))
                throw new InvalidOperationException($"The AI building access continuation at RVA 0x{rva:X} changed.");
        }

        private static bool MatchesInstalled(HookHandle<X64InlineHook> handle, int length) =>
            NativeInlineStub.JumpMatches((IntPtr)handle.Hook.TargetAddress, handle.Hook.StubAddress) &&
            NativeInlineStub.PaddingMatches((IntPtr)handle.Hook.TargetAddress, length);

        private static byte[] ExpectedStub(ulong image, int rva, byte[] bytes, NativeInlineStub.Generator generate, ulong stub) =>
            NativeInlineStub.ExpectedStub(image + (uint)rva, bytes, bytes.Length, generate, stub,
                "The AI building access instruction boundary changed.");

        internal static void EmitBuild(Assembler assembler, ulong image, ulong stateAddress)
        {
            Label vanilla = assembler.CreateLabel();
            // R8D is the signed native building type. Entry flags, RAX and R10 are replaced
            // by the original prologue before use. On success leave all nonvolatile registers alone.
            assembler.mov(rax, stateAddress);
            assembler.cmp(__dword_ptr[rax], 0);
            assembler.je(vanilla);
            assembler.cmp(r8d, 127);
            assembler.ja(vanilla);
            assembler.mov(r10d, r8d);
            assembler.bt(__qword_ptr[rax + BitmapOffset], r10);
            assembler.jnc(vanilla);
            assembler.mov(eax, 1);
            assembler.ret();

            assembler.Label(ref vanilla);
            assembler.sub(rsp, 0x38);
            assembler.movsxd(rax, r8d);
            assembler.mov(r10, image); // Same load base as the original RIP-relative LEA.
        }

        internal static void EmitSweep(Assembler assembler, ulong image, ulong stateAddress)
        {
            Label vanilla = assembler.CreateLabel();
            Label next = assembler.CreateLabel();
            Label proceed = assembler.CreateLabel();
            // R10 is volatile and unused in the sweep. The flags needed by the original JNE
            // are always recomputed by the original table CMP on the non-exempt path.
            assembler.movsx(rax, __word_ptr[rbx + TypeFromAlive]);
            assembler.mov(r10, stateAddress);
            assembler.cmp(__dword_ptr[r10], 0);
            assembler.je(vanilla);
            assembler.cmp(eax, 127);
            assembler.ja(vanilla);
            assembler.bt(__qword_ptr[r10 + BitmapOffset], rax);
            assembler.jnc(vanilla);
            assembler.cmp(__dword_ptr[rbx + GroupFromAlive], 0);
            assembler.je(next);

            assembler.Label(ref vanilla);
            assembler.cmp(__dword_ptr[r12 + rax * 4], 0);
            assembler.je(proceed);
            assembler.Label(ref next);
            assembler.AddUnrestrictedJmp(image + SweepNextRva);
            assembler.Label(ref proceed);
            assembler.nop();
        }
    }
}
