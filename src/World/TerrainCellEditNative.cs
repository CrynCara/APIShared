using System;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.X64.Hooks;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.WorldMutations
{
    // Native side of TerrainCellEditBroker (static audit, hash FBCB9319, 2026-12-03; see UpdateToNewDLL.md
    // "Terrain cell edits"). Two inline stubs observe the cell writes that follow the brushes' own rejection
    // tests. Each stub calls the managed dispatcher before and after the displaced instructions while demand
    // is set, and otherwise runs only the displaced instructions. Validated at LibraryLoaded, installed on the
    // first registration inside NativeInlinePatchWindow, never unpatched.
    internal static class TerrainCellEditNative
    {
        internal const string SiteGroup = "World.TerrainCellEdit";
        internal const string AuditedHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        private const string FeatureLabel = "Terrain cell edits";

        internal sealed class Site
        {
            internal readonly TerrainCellEditKind Kind;
            internal readonly int FunctionRva, Rva;
            internal readonly byte[] Bytes, Continuation;
            internal readonly AssemblerRegister32 Tile, Y;
            internal Site(TerrainCellEditKind kind, int functionRva, int rva, string bytes, string continuation, AssemblerRegister32 tile, AssemblerRegister32 y)
            {
                Kind = kind; FunctionRva = functionRva; Rva = rva;
                Bytes = NativeInlineStub.Hex(bytes); Continuation = NativeInlineStub.Hex(continuation);
                Tile = tile; Y = y;
            }
            internal int Length => Bytes.Length;
            internal int ContinuationRva => Rva + Bytes.Length;
        }

        // Tile-type brush 0x6FE90: and dword ptr [r14],1FC5FF3Eh; cmp r15d,2; je 0x7083F; and dword ptr [r14],-9.
        // EBX and EBP both hold the tile ID (mov ebp,[rsp+0A0h]; movsxd rbx,ebp at 0x700FE), R12D holds Y.
        // The continuation writes the tile's terrain byte: mov byte ptr [rbx+rdi+9D2500h],r15b.
        internal static readonly Site Paint = new Site(TerrainCellEditKind.Paint, 0x6FE90, 0x7082E,
            "4181263EFFC51F4183FF027404418326F7", "4488BC3B00259D00", ebx, r12d);
        // Clear brush 0x7AE50: lea rcx,[rip+6032669h]; mov r8d,ebp; mov byte ptr [rbp+rdi+0E1AFE0h],0.
        // EBP holds the tile ID and EDX holds Y (mov edx,[rsp+90h] at 0x7AFE9); the continuation is the
        // tile-refresh call (call 0xD90D0) whose arguments the stub preserves.
        internal static readonly Site Clear = new Site(TerrainCellEditKind.Clear, 0x7AE50, 0x7AFF0,
            "488D0D69260306448BC5C6843DE0AFE10000", "E8C9E00500", ebp, edx);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void NativeCell(int kind, int phase, int tileId, int y);

        private static readonly NativeCell Callback = Invoke;
        private static readonly object Gate = new object();
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly HookHandle<X64InlineHook> PaintHandle = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> ClearHandle = new HookHandle<X64InlineHook>();
        // Never freed: published stubs read it until the process ends.
        private static readonly IntPtr demand = AllocateDemand();
        private static readonly ulong callback = unchecked((ulong)Marshal.GetFunctionPointerForDelegate(Callback).ToInt64());
        private static ManualLogSource log;
        private static CrusaderLibraryLoadContext loadContext;
        private static ulong image;
        private static int available;
        private static string unavailable = "Terrain cell edits require APIShared native initialization.";
        private static string installFailure;

        internal static bool IsAvailable => Volatile.Read(ref available) != 0;
        internal static bool IsInstalled => Publication.IsReady;
        internal static IntPtr DemandAddress => demand;
        internal static ulong CallbackAddress => callback;

        internal static NativeSiteSpan[] Spans() => new[]
        {
            new NativeSiteSpan(Paint.Rva, Paint.Length, NativeSiteMode.Exclusive),
            new NativeSiteSpan(Paint.ContinuationRva, Paint.Continuation.Length, NativeSiteMode.Observe),
            new NativeSiteSpan(Clear.Rva, Clear.Length, NativeSiteMode.Exclusive),
            new NativeSiteSpan(Clear.ContinuationRva, Clear.Continuation.Length, NativeSiteMode.Observe)
        };

        private static IntPtr AllocateDemand()
        {
            IntPtr value = Marshal.AllocHGlobal(sizeof(int));
            Marshal.WriteInt32(value, 0);
            return value;
        }

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            if (IsAvailable) return;
            log = logger;
            try
            {
                if (!string.Equals(hash, AuditedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(FeatureLabel + " are audited only for native image " + AuditedHash + ".");
                if (context == null || context.ModuleHandle == IntPtr.Zero)
                    throw new InvalidOperationException("The native load image is unavailable.");
                foreach (Site site in new[] { Paint, Clear })
                {
                    Require(context.Memory, site.Rva, site.Bytes, site.Kind + " write");
                    Require(context.Memory, site.ContinuationRva, site.Continuation, site.Kind + " continuation");
                }
                loadContext = context;
                image = unchecked((ulong)context.ModuleHandle.ToInt64());
                Volatile.Write(ref available, 1);
                NativeApiLog.Info(log, FeatureLabel + " ready: paint 0x" + Paint.Rva.ToString("X") + "/" + Paint.Length +
                    ", clear 0x" + Clear.Rva.ToString("X") + "/" + Clear.Length + "; install on the first registration.");
            }
            catch (Exception error)
            {
                Volatile.Write(ref unavailable, FeatureLabel + " are unavailable: " + error.Message);
                NativeApiLog.Error(log, FeatureLabel + " unavailable; Vanilla brushes are unchanged: " + error.Message);
            }
        }

        private static void Require(ReadOnlySpan<byte> memory, int rva, byte[] bytes, string name)
        {
            if (!NativeInlineStub.SnapshotMatches(memory, rva, bytes))
                throw new InvalidOperationException(FeatureLabel + " " + name + " at RVA 0x" + rva.ToString("X") + " differs from the audit.");
        }

        // Registration callback of TerrainCellEditBroker; the registry holds its own lock around this call.
        // One installation attempt per process (fail closed).
        internal static void EnsureInstalled()
        {
            if (!UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Register terrain cell observers on the initialized Unity thread.");
            lock (Gate)
            {
                if (Publication.IsReady) return;
                if (installFailure != null) throw new InvalidOperationException(installFailure);
                if (!IsAvailable) throw new InvalidOperationException(Volatile.Read(ref unavailable));
                if (!NativeInlinePatchWindow.IsOpen) throw new InvalidOperationException(NativeInlinePatchWindow.ClosedReason);
                var group = new NativeInlineStubGroup(SiteGroup, Publication);
                try
                {
                    foreach (Site site in new[] { Paint, Clear })
                    {
                        CheckLive(site);
                        Expected(site, image + NativeInlineStub.PreflightStubOffset);
                        int displaced = NativeInlineStub.ProbeDisplacement(image + (uint)site.Rva, site.Length);
                        if (displaced != site.Length)
                            throw new InvalidOperationException(FeatureLabel + " " + site.Kind + " span differs: " + displaced + " bytes.");
                    }
                    group.Claim(Spans());
                    group.Begin(loadContext.Region);
                    group.Add(PaintHandle, image + (uint)Paint.Rva, (a, original, back) => Generate(a, original, back, Paint), Paint.Length);
                    group.Add(ClearHandle, image + (uint)Clear.Rva, (a, original, back) => Generate(a, original, back, Clear), Clear.Length);
                    var result = group.Commit(FeatureLabel + " preparation was incomplete.");
                    Verify(false);
                    group.Publish(result, typeof(TerrainCellEditNative), () => Verify(true));
                    NativeApiLog.Info(log, FeatureLabel + " published: paint 0x" + Paint.Rva.ToString("X") + ", clear 0x" +
                        Clear.Rva.ToString("X") + "; dormant until an observer is enabled.");
                }
                catch (Exception error)
                {
                    installFailure = FeatureLabel + " are unavailable: " + error.Message;
                    group.RollbackUnpublished(null);
                    NativeApiLog.Error(log, installFailure);
                    throw new InvalidOperationException(installFailure, error);
                }
            }
        }

        // Live: our span unchanged; another owner's hook may already begin at the following boundary.
        private static unsafe void CheckLive(Site site)
        {
            var live = new ReadOnlySpan<byte>((void*)(image + (uint)site.Rva), site.Length);
            if (!live.SequenceEqual(new ReadOnlySpan<byte>(site.Bytes)))
                throw new InvalidOperationException(FeatureLabel + " " + site.Kind + " write is already patched at 0x" + site.Rva.ToString("X") + ".");
            var next = new ReadOnlySpan<byte>((void*)(image + (uint)site.ContinuationRva), site.Continuation.Length);
            if (!NativeInlineStub.AcceptsLiveBoundary(next, site.Continuation))
                throw new InvalidOperationException(FeatureLabel + " " + site.Kind + " continuation changed at 0x" + site.ContinuationRva.ToString("X") + ".");
        }

        private static byte[] Expected(Site site, ulong stub) => NativeInlineStub.ExpectedStub(image + (uint)site.Rva, site.Bytes,
            site.Length, (a, original, back) => Generate(a, original, back, site), stub, FeatureLabel + " " + site.Kind + " boundary differs.");

        private static void Verify(bool installed)
        {
            foreach (var (site, handle) in new[] { (Paint, PaintHandle), (Clear, ClearHandle) })
                NativeInlineStub.Verify(handle, image + (uint)site.Rva, site.Length, installed, stub => Expected(site, stub),
                    check => FeatureLabel + " " + site.Kind + " " + check + " differs at 0x" + site.Rva.ToString("X") + ".");
        }

        internal static void Generate(Assembler a, ReadOnlySpan<Instruction> original, ulong back, Site site) =>
            TerrainCellEditAssembly.Generate(a, original, back, site, unchecked((ulong)demand.ToInt64()), callback);

        internal static void SetDemand(bool enabled) => Marshal.WriteInt32(demand, enabled ? 1 : 0);

        internal static int ReadX(int tileId, int y) => GameTileManagerAPI.Instance.GetTileXFromTileIdAndY(tileId, y);

        internal static void ReportFailure(TerrainCellEditRegistration registration, Exception error)
            => NativeApiLog.Error(log, $"Terrain cell observer {registration.Key.Owner}/{registration.Key.Id} failed: {error.GetType().FullName}.");

        private static void Invoke(int kind, int phase, int tileId, int y)
        {
            try { TerrainCellEditBroker.Dispatch(kind, phase, tileId, y); }
            catch { /* The native brush continues; observer failures are counted by the registry. */ }
        }
    }

    // Stub body for one site: [before] displaced instructions [after], then the backend's continuation jump.
    // Each phase tests the demand DWORD first and otherwise preserves every register and the flags; the
    // managed call runs on a 16-byte aligned stack with shadow space, saving volatile GPRs, XMM0-5 and RFLAGS.
    internal static class TerrainCellEditAssembly
    {
        internal static void Generate(Assembler a, ReadOnlySpan<Instruction> original, ulong back,
            TerrainCellEditNative.Site site, ulong demand, ulong callback)
        {
            var after = a.CreateLabel();
            EmitPhase(a, site, TerrainCellEditRegistry.BeforeWrite, demand, callback);
            foreach (var item in original)
            {
                var instruction = item;
                if (instruction.FlowControl == FlowControl.ConditionalBranch || instruction.FlowControl == FlowControl.UnconditionalBranch)
                {
                    // The only audited branch in a span is the paint write's je to the span end.
                    if (instruction.Mnemonic != Mnemonic.Je || instruction.NearBranchTarget != back)
                        throw new InvalidOperationException("Terrain cell edit span has an unaudited branch.");
                    a.je(after);
                    continue;
                }
                instruction.IP = 0;
                a.AddInstruction(instruction);
            }
            a.Label(ref after);
            EmitPhase(a, site, TerrainCellEditRegistry.AfterObservedWrite, demand, callback);
        }

        private static void EmitPhase(Assembler a, TerrainCellEditNative.Site site, int phase, ulong demand, ulong callback)
        {
            var skip = a.CreateLabel();
            a.pushfq(); a.push(rax); a.push(rcx); a.push(rdx); a.push(r8); a.push(r9); a.push(r10); a.push(r11);
            a.mov(rax, demand); a.cmp(__dword_ptr[rax], 0); a.je(skip);
            a.mov(r11, rsp); a.and(rsp, -16); a.sub(rsp, 144); a.mov(__qword_ptr[rsp + 128], r11);
            a.movdqu(__xmmword_ptr[rsp + 32], xmm0); a.movdqu(__xmmword_ptr[rsp + 48], xmm1);
            a.movdqu(__xmmword_ptr[rsp + 64], xmm2); a.movdqu(__xmmword_ptr[rsp + 80], xmm3);
            a.movdqu(__xmmword_ptr[rsp + 96], xmm4); a.movdqu(__xmmword_ptr[rsp + 112], xmm5);
            // Read the native values before replacing the argument registers (EDX can be the Y source).
            a.mov(r9d, site.Y); a.mov(r8d, site.Tile);
            a.mov(ecx, (int)site.Kind); a.mov(edx, phase);
            a.mov(rax, callback); a.call(rax);
            a.movdqu(xmm0, __xmmword_ptr[rsp + 32]); a.movdqu(xmm1, __xmmword_ptr[rsp + 48]);
            a.movdqu(xmm2, __xmmword_ptr[rsp + 64]); a.movdqu(xmm3, __xmmword_ptr[rsp + 80]);
            a.movdqu(xmm4, __xmmword_ptr[rsp + 96]); a.movdqu(xmm5, __xmmword_ptr[rsp + 112]);
            a.mov(rsp, __qword_ptr[rsp + 128]);
            a.Label(ref skip);
            a.pop(r11); a.pop(r10); a.pop(r9); a.pop(r8); a.pop(rdx); a.pop(rcx); a.pop(rax); a.popfq();
        }
    }
}
