using System;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using BepInEx.Logging;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks;
using SHCDESE.API.LowLevel;
using A = APIShared.Economy.FoodRationsNativeAssembly;
using D = APIShared.Economy.FoodRationsNativeDefinition;

namespace APIShared.Economy
{
    // Owner of the three ration spans. LibraryLoaded only validates the audited image and retains the
    // context; the first food registration installs three inline stubs inside NativeInlinePatchWindow,
    // because the rations code runs only in a map's simulation. Without a registered food the game
    // keeps its complete original code. All or nothing; never unpatched once published.
    internal static unsafe class FoodRationsNativeRuntime
    {
        private const string Label = "Ration site";
        private static readonly object Gate = new object();
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly HookHandle<X64InlineHook> TotalsHandle = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> TypesHandle = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> EatHandle = new HookHandle<X64InlineHook>();
        // Data block of the stubs (FoodRationsNativeAssembly); never freed, the published stubs read and write it.
        private static readonly IntPtr block = Marshal.AllocHGlobal(A.DataSize);
        private static ManualLogSource log;
        private static CrusaderLibraryLoadContext context;
        private static ulong image;
        private static byte[] totalsBytes, typesBytes, eatBytes;
        private static A.Targets targets;
        private static bool attempted;
        private static int validated;
        private static string unavailable = "Registered ration foods have not been initialized.";

        internal static bool IsPublished => Publication.IsReady;
        internal static bool IsAvailable
        {
            get { lock (Gate) return Publication.IsReady || Volatile.Read(ref validated) != 0 && !attempted && NativeInlinePatchWindow.IsOpen; }
        }
        internal static string UnavailableReason
        {
            get
            {
                lock (Gate)
                {
                    if (Publication.IsReady) return string.Empty;
                    if (Volatile.Read(ref validated) == 0 || attempted) return unavailable;
                    return NativeInlinePatchWindow.IsOpen ? string.Empty : NativeInlinePatchWindow.ClosedReason;
                }
            }
        }
        /// <summary>Data block; null until published.</summary>
        internal static byte* Data => Publication.IsReady ? (byte*)block : null;
        internal static byte* PlayerRecord(int player) =>
            (byte*)(image + D.GameStateRva + D.RecordsFromG + (ulong)(player * D.Stride));

        internal static void Initialize(CrusaderLibraryLoadContext loaded, string hash, ManualLogSource logger)
        {
            log = logger;
            for (int offset = 0; offset < A.DataSize; offset += 4) Marshal.WriteInt32(block, offset, 0);
            try
            {
                if (!string.Equals(hash, D.NativeHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Ration foods are audited only for native image " + D.NativeHash + ".");
                if (loaded == null || loaded.ModuleHandle == IntPtr.Zero || loaded.Region == null)
                    throw new InvalidOperationException("The native load image is unavailable.");
                RequireHash(Slice(loaded.Memory, D.TotalsRva, D.TotalsLength), D.TotalsRva, D.TotalsSha, "load snapshot");
                RequireHash(Slice(loaded.Memory, D.TotalsNextRva, D.TotalsNextLength), D.TotalsNextRva, D.TotalsNextSha, "load snapshot");
                RequireHash(Slice(loaded.Memory, D.TypesRva, D.TypesLength), D.TypesRva, D.TypesSha, "load snapshot");
                RequireHash(Slice(loaded.Memory, D.EatRva, D.EatLength), D.EatRva, D.EatSha, "load snapshot");
                RequireHash(Slice(loaded.Memory, D.GuardRva, D.GuardLength), D.GuardRva, D.GuardSha, "load snapshot");
                RequireHash(Slice(loaded.Memory, D.ContinuationRva, D.ContinuationLength), D.ContinuationRva, D.ContinuationSha, "load snapshot");
                totalsBytes = Slice(loaded.Memory, D.TotalsRva, D.TotalsLength);
                typesBytes = Slice(loaded.Memory, D.TypesRva, D.TypesHookLength);
                eatBytes = Slice(loaded.Memory, D.EatRva, D.EatHookLength);
                context = loaded;
                image = unchecked((ulong)loaded.ModuleHandle.ToInt64());
                targets = new A.Targets
                {
                    GameState = image + D.GameStateRva,
                    BuildingManager = image + D.BuildingManagerRva,
                    BuildingLoop = image + D.BuildingLoopRva,
                    NextManager = image + D.NextManagerRva,
                    Subtract = image + D.SubtractRva,
                    Continuation = image + D.ContinuationRva,
                    Data = unchecked((ulong)block.ToInt64())
                };
                Volatile.Write(ref validated, 1);
                NativeApiLog.Info(log, "Registered ration foods ready: totals 0x" + D.TotalsRva.ToString("X") + ", types 0x" +
                    D.TypesRva.ToString("X") + ", eat 0x" + D.EatRva.ToString("X") + " install on the first registration.");
            }
            catch (Exception error)
            {
                unavailable = "Registered ration foods are unavailable: " + error.Message;
                NativeApiLog.Error(log, unavailable);
            }
        }

        // Unity thread, from the first registration. One attempt per process (fail closed).
        internal static bool TryEnsureInstalled(out string reason)
        {
            lock (Gate)
            {
                if (Publication.IsReady) { reason = string.Empty; return true; }
                if (Volatile.Read(ref validated) == 0 || attempted) { reason = unavailable; return false; }
                if (!NativeInlinePatchWindow.IsOpen) { reason = NativeInlinePatchWindow.ClosedReason; return false; }
                attempted = true;
                var group = new NativeInlineStubGroup(D.SiteGroup, Publication);
                try
                {
                    // The live spans must still be the audited original: another owner's patch refuses the
                    // service. The dead rest of the types function and of the eat block is covered as well.
                    RequireHash(NativeInlineStub.ReadLive(context.ModuleHandle, D.TotalsRva, D.TotalsLength), D.TotalsRva, D.TotalsSha, "live image");
                    RequireHash(NativeInlineStub.ReadLive(context.ModuleHandle, D.TotalsNextRva, D.TotalsNextLength), D.TotalsNextRva, D.TotalsNextSha, "live image");
                    RequireHash(NativeInlineStub.ReadLive(context.ModuleHandle, D.TypesRva, D.TypesLength), D.TypesRva, D.TypesSha, "live image");
                    RequireHash(NativeInlineStub.ReadLive(context.ModuleHandle, D.EatRva, D.EatLength), D.EatRva, D.EatSha, "live image");
                    RequireHash(NativeInlineStub.ReadLive(context.ModuleHandle, D.GuardRva, D.GuardLength), D.GuardRva, D.GuardSha, "live image");
                    RequireHash(NativeInlineStub.ReadLive(context.ModuleHandle, D.ContinuationRva, D.ContinuationLength), D.ContinuationRva, D.ContinuationSha, "live image");
                    Probe(D.TotalsRva, D.TotalsLength);
                    Probe(D.TypesRva, D.TypesHookLength);
                    Probe(D.EatRva, D.EatHookLength);
                    group.Claim(D.Spans());
                    group.Begin(context.Region);
                    // Eat before types before totals: types counting a registered food while the native
                    // rotation still runs would leave a player with only that food inside the native loop.
                    // No simulation step can run between the writes (patch window).
                    group.Add(EatHandle, image + D.EatRva, GenerateEat, D.EatHookLength);
                    group.Add(TypesHandle, image + D.TypesRva, GenerateTypes, D.TypesHookLength);
                    group.Add(TotalsHandle, image + D.TotalsRva, GenerateTotals, D.TotalsLength);
                    var result = group.Commit("Ration site preparation was incomplete.");
                    Verify(false);
                    group.Publish(result, typeof(FoodRationsNativeRuntime), () => Verify(true));
                    NativeApiLog.Info(log, "Registered ration foods published: totals 0x" + D.TotalsRva.ToString("X") + ", types 0x" +
                        D.TypesRva.ToString("X") + ", eat 0x" + D.EatRva.ToString("X") + ".");
                    reason = string.Empty;
                    return true;
                }
                catch (Exception error)
                {
                    unavailable = "Registered ration foods are unavailable: " + error.Message;
                    group.RollbackUnpublished(null);
                    NativeApiLog.Error(log, unavailable);
                    reason = unavailable;
                    return false;
                }
            }
        }

        private static void GenerateEat(Iced.Intel.Assembler a, ReadOnlySpan<Iced.Intel.Instruction> original, ulong back) => A.EmitEat(a, targets);
        private static void GenerateTypes(Iced.Intel.Assembler a, ReadOnlySpan<Iced.Intel.Instruction> original, ulong back) => A.EmitTypes(a, targets);
        private static void GenerateTotals(Iced.Intel.Assembler a, ReadOnlySpan<Iced.Intel.Instruction> original, ulong back) => A.EmitTotals(a, back, targets);

        private static void Probe(int rva, int length)
        {
            int displaced = NativeInlineStub.ProbeDisplacement(image + (uint)rva, length);
            if (displaced != length)
                throw new InvalidOperationException(Label + " span differs at 0x" + rva.ToString("X") + ": " + displaced + ".");
        }

        private static void Verify(bool installed)
        {
            Verify(EatHandle, D.EatRva, D.EatHookLength, eatBytes, GenerateEat, installed);
            Verify(TypesHandle, D.TypesRva, D.TypesHookLength, typesBytes, GenerateTypes, installed);
            Verify(TotalsHandle, D.TotalsRva, D.TotalsLength, totalsBytes, GenerateTotals, installed);
        }

        private static void Verify(HookHandle<X64InlineHook> handle, int rva, int length, byte[] bytes, NativeInlineStub.Generator generate, bool installed) =>
            NativeInlineStub.Verify(handle, image + (uint)rva, length, installed,
                stub => NativeInlineStub.ExpectedStub(image + (uint)rva, bytes, length, generate, stub, Label + " boundary differs."),
                check => Label + " " + check + " differs at 0x" + rva.ToString("X") + ".");

        private static byte[] Slice(ReadOnlySpan<byte> memory, int rva, int length)
        {
            if (rva < 0 || rva > memory.Length - length)
                throw new InvalidOperationException(Label + " 0x" + rva.ToString("X") + " lies outside the native image.");
            return memory.Slice(rva, length).ToArray();
        }

        private static void RequireHash(byte[] bytes, int rva, string sha, string source)
        {
            if (!string.Equals(Sha256Hex.Of(bytes), sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Label + " 0x" + rva.ToString("X") + "/" + bytes.Length + " differs from the audit in the " +
                    source + " (another patch or another build).");
        }
    }
}
