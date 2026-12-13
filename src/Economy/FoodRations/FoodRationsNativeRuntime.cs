using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using BepInEx.Logging;
using SHCDESE.API.LowLevel;
using D = APIShared.Economy.FoodRationsNativeDefinition;

namespace APIShared.Economy
{
    // Owner of the three ration spans. LibraryLoaded only validates the audited image and retains the
    // context; the first food registration writes the spans inside NativeInlinePatchWindow, because the
    // rations code runs only in a map's simulation. Without a registered food the game keeps its
    // complete original code. All or nothing; never unpatched once published.
    internal static unsafe class FoodRationsNativeRuntime
    {
        private const int BlockSize = 0x3000;   // one code page, two data pages (DataSize 0x700 fits the first)
        private static readonly object Gate = new object();
        private static ManualLogSource log;
        private static CrusaderLibraryLoadContext context;
        private static long image;
        private static byte* data;
        private static bool attempted;
        private static int validated, published;
        private static string unavailable = "Registered ration foods have not been initialized.";

        internal static bool IsPublished => Volatile.Read(ref published) != 0;
        internal static bool IsAvailable
        {
            get { lock (Gate) return IsPublished || Volatile.Read(ref validated) != 0 && !attempted && NativeInlinePatchWindow.IsOpen; }
        }
        internal static string UnavailableReason
        {
            get
            {
                lock (Gate)
                {
                    if (IsPublished) return string.Empty;
                    if (Volatile.Read(ref validated) == 0 || attempted) return unavailable;
                    return NativeInlinePatchWindow.IsOpen ? string.Empty : NativeInlinePatchWindow.ClosedReason;
                }
            }
        }
        /// <summary>Data block; null until published.</summary>
        internal static byte* Data => IsPublished ? data : null;
        internal static byte* PlayerRecord(int player) =>
            (byte*)(image + D.GameStateRva + D.RecordsFromG + (long)player * D.Stride);

        internal static void Initialize(CrusaderLibraryLoadContext loaded, string hash, ManualLogSource logger)
        {
            log = logger;
            try
            {
                if (!string.Equals(hash, D.NativeHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Ration foods are audited only for native image " + D.NativeHash + ".");
                if (loaded == null || loaded.ModuleHandle == IntPtr.Zero)
                    throw new InvalidOperationException("The native load image is unavailable.");
                foreach (var span in Hashed())
                    RequireHash(Slice(loaded.Memory, span.Rva, span.Length), span.Rva, span.Sha, "load snapshot");
                context = loaded;
                image = loaded.ModuleHandle.ToInt64();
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
                if (IsPublished) { reason = string.Empty; return true; }
                if (Volatile.Read(ref validated) == 0 || attempted) { reason = unavailable; return false; }
                if (!NativeInlinePatchWindow.IsOpen) { reason = NativeInlinePatchWindow.ClosedReason; return false; }
                attempted = true;
                try
                {
                    Install();
                    reason = string.Empty;
                    return true;
                }
                catch (Exception error)
                {
                    unavailable = "Registered ration foods are unavailable: " + error.Message;
                    NativeApiLog.Error(log, unavailable);
                    reason = unavailable;
                    return false;
                }
            }
        }

        private static void Install()
        {
            // Live bytes must still be the audited original: another owner's patch refuses the service.
            foreach (var span in Hashed())
                RequireHash(NativeInlineStub.ReadLive(context.ModuleHandle, span.Rva, span.Length), span.Rva, span.Sha, "live image");
            string feature = D.SiteGroup;
            NativeForeignPatchGuard.RequireUnpatched((ulong)(image + D.TotalsRva), D.TotalsLength, "totals", feature);
            NativeForeignPatchGuard.RequireUnpatched((ulong)(image + D.TypesRva), D.TypesLength, "types", feature);
            NativeForeignPatchGuard.RequireUnpatched((ulong)(image + D.EatRva), D.EatLength, "eat", feature);

            IntPtr block = VirtualAlloc(IntPtr.Zero, (UIntPtr)BlockSize, 0x3000, 0x04);
            if (block == IntPtr.Zero) throw new InvalidOperationException("Ration stub allocation failed (error " + Marshal.GetLastWin32Error() + ").");
            IntPtr table = IntPtr.Zero;
            bool claimed = false, done = false;
            var originals = new List<KeyValuePair<int, byte[]>>();
            try
            {
                ulong codeBase = unchecked((ulong)block.ToInt64());
                byte* candidate = (byte*)block + 0x1000;   // zeroed by the system
                FoodRationsNativeAssembly.Code code = FoodRationsNativeAssembly.Build(codeBase, new FoodRationsNativeAssembly.Targets
                {
                    GameState = (ulong)(image + D.GameStateRva),
                    BuildingManager = (ulong)(image + D.BuildingManagerRva),
                    BuildingLoop = (ulong)(image + D.BuildingLoopRva),
                    Subtract = (ulong)(image + D.SubtractRva),
                    Continuation = (ulong)(image + D.ContinuationRva),
                    Data = (ulong)candidate
                });
                if (code.Bytes.Length > 0x1000) throw new InvalidOperationException("Ration stubs exceed their page (" + code.Bytes.Length + " bytes).");
                Marshal.Copy(code.Bytes, 0, block, code.Bytes.Length);
                if (!VirtualProtect(block, (UIntPtr)0x1000, 0x20, out _) ||
                    !FlushInstructionCache(GetCurrentProcess(), block, (UIntPtr)0x1000))
                    throw new InvalidOperationException("Ration stub preparation failed (error " + Marshal.GetLastWin32Error() + ").");
                table = block + code.UnwindTableOffset;
                if (!RtlAddFunctionTable(table, (uint)code.UnwindEntryCount, codeBase))
                { table = IntPtr.Zero; throw new InvalidOperationException("Ration stub unwind registration failed."); }

                ApiSharedNativeSites.Claim(ApiSharedRuntime.ProcessInstance.NativeOwnership, D.SiteGroup, D.Spans(),
                    message => new InvalidOperationException(message));
                claimed = true;

                // Eat before types before totals: types counting a registered food while the native
                // rotation still runs would leave a player with only that food inside the native loop.
                // No simulation step can run between these writes (patch window).
                var writes = new[]
                {
                    new KeyValuePair<int, byte[]>(D.EatRva, FoodRationsNativeAssembly.EatSitePatch(code.EatEntry, D.EatLength)),
                    new KeyValuePair<int, byte[]>(D.TypesRva, FoodRationsNativeAssembly.AbsoluteBranch(code.TypesEntry, true)),
                    new KeyValuePair<int, byte[]>(D.TotalsRva, FoodRationsNativeAssembly.AbsoluteBranch(code.TotalsEntry, false))
                };
                foreach (var write in writes)
                {
                    originals.Add(new KeyValuePair<int, byte[]>(write.Key, NativeInlineStub.ReadLive(context.ModuleHandle, write.Key, write.Value.Length)));
                    Write(image + write.Key, write.Value);
                    if (!NativeInlineStub.ReadLive(context.ModuleHandle, write.Key, write.Value.Length).AsSpan().SequenceEqual(write.Value))
                        throw new InvalidOperationException("Ration site 0x" + write.Key.ToString("X") + " did not read back.");
                }
                data = candidate;
                done = true;
                Volatile.Write(ref published, 1);
                foreach (var write in writes)
                    NativeForeignPatchGuard.Watch((ulong)(image + write.Key), write.Value.Length, "0x" + write.Key.ToString("X"), feature);
                NativeApiLog.Info(log, "Registered ration foods published: totals 0x" + D.TotalsRva.ToString("X") + ", types 0x" +
                    D.TypesRva.ToString("X") + ", eat 0x" + D.EatRva.ToString("X") + "; stubs " + code.CodeLength + " bytes.");
            }
            finally
            {
                if (!done)
                {
                    foreach (var original in originals)
                    {
                        try { Write(image + original.Key, original.Value); } catch { }
                    }
                    if (claimed) ApiSharedNativeSites.Release(ApiSharedRuntime.ProcessInstance.NativeOwnership, D.SiteGroup);
                    if (table != IntPtr.Zero) RtlDeleteFunctionTable(table);
                    VirtualFree(block, UIntPtr.Zero, 0x8000);
                }
            }
        }

        private struct HashedSpan { public int Rva, Length; public string Sha; }
        private static HashedSpan[] Hashed() => new[]
        {
            new HashedSpan { Rva = D.TotalsRva, Length = D.TotalsLength, Sha = D.TotalsSha },
            new HashedSpan { Rva = D.TypesRva, Length = D.TypesLength, Sha = D.TypesSha },
            new HashedSpan { Rva = D.EatRva, Length = D.EatLength, Sha = D.EatSha },
            new HashedSpan { Rva = D.GuardRva, Length = D.GuardLength, Sha = D.GuardSha },
            new HashedSpan { Rva = D.ContinuationRva, Length = D.ContinuationLength, Sha = D.ContinuationSha }
        };

        private static byte[] Slice(ReadOnlySpan<byte> memory, int rva, int length)
        {
            if (rva < 0 || rva > memory.Length - length)
                throw new InvalidOperationException("Ration site 0x" + rva.ToString("X") + " lies outside the native image.");
            return memory.Slice(rva, length).ToArray();
        }

        private static void RequireHash(byte[] bytes, int rva, string sha, string source)
        {
            if (!string.Equals(Sha256Hex.Of(bytes), sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Ration site 0x" + rva.ToString("X") + "/" + bytes.Length + " differs from the audit in the " +
                    source + " (another patch or another build).");
        }

        private static void Write(long address, byte[] bytes)
        {
            var target = new IntPtr(address);
            if (!VirtualProtect(target, (UIntPtr)bytes.Length, 0x40, out uint previous))
                throw new InvalidOperationException("Ration site protection change failed (error " + Marshal.GetLastWin32Error() + ").");
            try { Marshal.Copy(bytes, 0, target, bytes.Length); }
            finally
            {
                VirtualProtect(target, (UIntPtr)bytes.Length, previous, out _);
                FlushInstructionCache(GetCurrentProcess(), target, (UIntPtr)bytes.Length);
            }
        }

        [DllImport("kernel32", SetLastError = true)] private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocation, uint protection);
        [DllImport("kernel32", SetLastError = true)] private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protection, out uint previous);
        [DllImport("kernel32", SetLastError = true)] private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint freeType);
        [DllImport("kernel32")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32", SetLastError = true)] private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);
        [DllImport("kernel32")] private static extern bool RtlAddFunctionTable(IntPtr functionTable, uint entryCount, ulong baseAddress);
        [DllImport("kernel32")] private static extern bool RtlDeleteFunctionTable(IntPtr functionTable);
    }
}
