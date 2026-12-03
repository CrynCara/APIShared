using System;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using RedBird.Abstractions.Hooks;
using RedBird.Backends.NativeX64;
using SHCDESE.API.LowLevel;

namespace APIShared
{
    // Owns one validated Indirect native entry. Its site is claimed and its callback and
    // trampoline are rooted before Enable. A potentially published entry stays rooted
    // with zero demand after failure. Install facts change on the startup thread only.
    internal sealed class StartupDemandEntry<T> where T : Delegate
    {
        private readonly string site, auditedHash;
        private readonly int rva, displaced;
        private readonly byte[] bytes;
        private readonly T callback;
        private readonly Func<IntPtr, INativeDemandBridge> makeBridge;
        private IntPtr target, demand;
        private int ready;
        private NativeDetour<T> native;
        private string unavailable = "The entry requires APIShared native initialization.";
        private Exception failure;

        internal StartupDemandEntry(string site, string auditedHash, int rva, int displaced, byte[] bytes,
            T callback, Func<IntPtr, INativeDemandBridge> makeBridge)
        {
            this.site = site;
            this.auditedHash = auditedHash;
            this.rva = rva;
            this.displaced = displaced;
            this.bytes = bytes;
            this.callback = callback;
            this.makeBridge = makeBridge;
        }

        internal T Original { get; private set; }
        internal bool IsReady => Volatile.Read(ref ready) != 0;

        internal NativeSiteSpan[] Spans() => new[] {
            new NativeSiteSpan(rva, displaced, NativeSiteMode.Exclusive,
                ApiSharedRuntime.ComputeSha256(bytes.AsSpan(0, displaced))),
            new NativeSiteSpan(rva + displaced, bytes.Length - displaced, NativeSiteMode.Observe,
                ApiSharedRuntime.ComputeSha256(bytes.AsSpan(displaced)))
        };

        internal bool Initialize(CrusaderLibraryLoadContext context, string hash)
        {
            if (!string.Equals(hash, auditedHash, StringComparison.OrdinalIgnoreCase))
            {
                unavailable = "Unsupported native image.";
                return false;
            }
            if (context == null || context.ModuleHandle == IntPtr.Zero ||
                !NativeInlineStub.SnapshotMatches(context.Memory, rva, bytes))
            {
                unavailable = "The entry or continuation differs from the audited image.";
                return false;
            }
            target = IntPtr.Add(context.ModuleHandle, rva);
            return true;
        }

        internal void EnsureInstalled()
        {
            if (!UnityMainThreadDispatch.IsMainThread || !NativeStartupPatchWindow.IsOpen)
                throw new InvalidOperationException("Register " + site + " on the Unity thread during LibraryLoaded.");
            if (IsReady) return;
            if (target == IntPtr.Zero) throw new InvalidOperationException(site + ": " + unavailable);
            if (failure != null) throw new InvalidOperationException(site + ": " + failure.Message, failure);

            NativeOwnershipRegistry sites = ApiSharedRuntime.ProcessInstance.NativeOwnership;
            bool claimed = false, publicationStarted = false;
            try
            {
                ApiSharedNativeSites.Claim(sites, site, Spans(),
                    reason => new InvalidOperationException(site + " site refused: " + reason));
                claimed = true;
                NativeIndirectEntry.VerifyBytes(target, bytes);
                NativeForeignPatchGuard.RequireUnpatched(unchecked((ulong)target.ToInt64()), bytes.Length, site, site);
                demand = Marshal.AllocHGlobal(1);
                Marshal.WriteByte(demand, 0);
                INativeDemandBridge bridge = makeBridge(demand);
                native = PrepareHook(site, target, callback, bridge);
                NativeIndirectEntry.Validate(native, target, bytes, displaced, installed: false);
                bridge.Validate(native);
                Original = native.Original;
                publicationStarted = true;
                native.Enable();
                NativeIndirectEntry.Validate(native, target, bytes, displaced, installed: true);
                bridge.Validate(native);
                NativeForeignPatchGuard.Watch(unchecked((ulong)target.ToInt64()), bytes.Length, site, site);
                Volatile.Write(ref ready, 1);
            }
            catch (Exception error)
            {
                failure = error;
                if (!publicationStarted)
                {
                    try { native?.Dispose(); }
                    catch (Exception cleanup)
                    {
                        // Keep ownership when even preparation cleanup cannot be verified.
                        failure = new AggregateException(error, cleanup);
                        throw new InvalidOperationException(site + " preparation could not be disposed.", failure);
                    }
                    native = null;
                    Original = null;
                    if (demand != IntPtr.Zero) Marshal.FreeHGlobal(demand);
                    demand = IntPtr.Zero;
                    if (claimed) ApiSharedNativeSites.Release(sites, site);
                }
                throw new InvalidOperationException(site + ": " + error.Message, error);
            }
        }

        internal static NativeDetour<T> PrepareHook(string site, IntPtr address, T callback, INativeDemandBridge bridge)
        {
            var request = new DetourRequest<T> {
                Name = site, TargetAddress = unchecked((ulong)address.ToInt64()),
                Callback = callback, IntermediaryFactory = bridge
            };
            var backend = new NativeDetourBackend(new NativeDetourOptions {
                AllowedSchemes = DetourScheme.Indirect,
                FollowJumps = false, FollowCalls = false,
                SuspendThreadsDuringPatch = NativeStartupPatchWindow.SuspendThreads
            });
            return (NativeDetour<T>)backend.CreateDetour(in request);
        }

        internal void SetDemand(bool enabled) => Marshal.WriteByte(demand, enabled ? (byte)1 : (byte)0);
    }
}
