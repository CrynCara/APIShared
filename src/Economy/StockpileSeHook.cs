using System;
using System.Reflection;
using System.Threading;
using APIShared.Patching;
using BepInEx.Logging;
using MonoMod.Cil;
using RedBird.Core.Memory;
using SHCDESE.Interop;

namespace APIShared.Economy
{
    // SE owns the native entry. This process owner edits its managed wrapper once and
    // composes admission and observation at the single post-Pre Original invocation.
    internal sealed class StockpileSeHook
    {
        internal delegate bool Admission(IntPtr manager, int building, int global, int good, int amount, ref int capacity);

        private static readonly object Startup = new object();
        private static StockpileSeHook installed;
        [ThreadStatic] private static int depth;

        private readonly Admission admit;
        private readonly IntPtr target;
        private ProductionGoodsForward receive;
        private SafeIlHook hook;
        private int storageCompatible;
        private readonly StockpileCapacityPublication capacityPublication = new StockpileCapacityPublication();

        internal StockpileSeHook(ProductionGoodsEntry entry, ProductionGoodsForward original, Admission admit, IntPtr target = default)
        { Entry = entry; Original = original; this.admit = admit; this.target = target; }

        internal ProductionGoodsEntry Entry { get; }
        internal ProductionGoodsForward Original { get; }
        internal static int Depth => depth;
        internal static void Enter() => depth++;
        internal static void Leave() => depth--;
        internal bool IsApplied => hook?.IsApplied == true;
        internal bool SupportsStorage => capacityPublication.IsAvailable;
        internal bool TryReserveStoragePublication(out StockpileCapacityPublication.Lease lease) =>
            capacityPublication.TryReserve(out lease);
        internal string Diagnostic => hook?.Diagnostic ?? "The shared SE stockpile adapter is unavailable.";

        internal static StockpileSeHook EnsureInstalled(IntPtr target, ManualLogSource log)
        {
            lock (Startup)
            {
                if (installed != null)
                {
                    if (installed.target != target || !installed.IsApplied)
                        throw new InvalidOperationException("The shared SE stockpile adapter cannot bind this entry: " + installed.Diagnostic);
                    return installed;
                }

                MethodInfo method = ProductionGoodsReceivedSeContract.Resolve();
                ProductionGoodsReceivedSeContract.ValidateNativeOwner(method, target);
                var entry = (ProductionGoodsEntry)Delegate.CreateDelegate(typeof(ProductionGoodsEntry), method);
                var original = ProductionGoodsReceivedSeContract.CreateForwarder(ProductionGoodsReceivedSeContract.OriginalDelegateType(method));
                var candidate = new StockpileSeHook(entry, original, NativeStorageNativeRuntime.TryAdmitAdd, target);
                // Preserve the published IL ordering ID. NativeStorage attaches no second edit.
                if (!SafeIlHook.TryInstall(APISharedPlugin.PluginGuid, "APIShared.ProductionGoodsReceived.SEOriginal", method,
                    candidate.Apply, log, out candidate.hook, out string reason)) throw new InvalidOperationException(reason);
                candidate.hook.Rebuilt += candidate.OnRebuilt;
                candidate.OpenStorageIfCompatible(candidate.hook);
                return installed = candidate;
            }
        }

        private void OnRebuilt(SafeIlHook current)
        {
            // A rebuild can remove protection while a ledger is already live. Reapplying
            // the edit does not revalidate the stock changes made in that interval.
            if (!current.IsApplied || Volatile.Read(ref storageCompatible) == 0)
                capacityPublication.Revoke();
            else
                OpenStorageIfCompatible(current);
        }

        private void OpenStorageIfCompatible(SafeIlHook current)
        {
            if (current.IsApplied && Volatile.Read(ref storageCompatible) != 0)
                capacityPublication.Open();
        }

        internal void ValidateStorage()
        {
            if (!SupportsStorage || !IsApplied || Volatile.Read(ref storageCompatible) == 0)
                throw new InvalidOperationException("The shared SE stockpile adapter lacks the audited native-storage wrapper contract.");
            ProductionGoodsReceivedSeContract.ValidateNativeOwner((MethodInfo)hook.Target, target);
        }

        internal void BindReceipts(ProductionGoodsForward observer)
        {
            if (observer == null) throw new ArgumentNullException(nameof(observer));
            if (Interlocked.CompareExchange(ref receive, observer, null) != null)
                throw new InvalidOperationException("The shared SE stockpile adapter already has a production observer.");
        }

        internal void Apply(ILContext il)
        {
            // Receipts also support wrappers whose compatible Pre/Original/Post flow is
            // less restrictive. Storage needs the complete audited, straight-line shape.
            try
            {
                bool exact;
                try { NativeStorageSeContract.Find(il); exact = true; }
                catch (InvalidOperationException) { exact = false; }
                // SafeIlHook also runs this on a validation copy before assigning hook.
                // After installation, withdraw logical capacity before an incompatible edit.
                if (!exact && hook != null) capacityPublication.Revoke();
                ProductionGoodsForward adapter = exact ? Invoke : InvokeReceipts;
                ProductionGoodsReceivedSeContract.Apply(il, adapter, Enter, Leave);
                Volatile.Write(ref storageCompatible, exact ? 1 : 0);
            }
            catch
            {
                if (hook != null) capacityPublication.Revoke();
                throw;
            }
        }

        internal unsafe long Invoke(Delegate original, NativePointer<GameBuildingManager> manager, int building, int global,
            eGoods good, int amount, int capacity, int add)
        {
            if (!admit((IntPtr)manager.Pointer, building, global, (int)good, amount, ref capacity)) return 0L;
            return InvokeReceipts(original, manager, building, global, good, amount, capacity, add);
        }

        private long InvokeReceipts(Delegate original, NativePointer<GameBuildingManager> manager, int building, int global,
            eGoods good, int amount, int capacity, int add) =>
            (Volatile.Read(ref receive) ?? Original)(original, manager, building, global, good, amount, capacity, add);
    }

    // Serializes the logical capacity signal with the final assignment-only storage aperture.
    // The hook rebuild handler takes no engine, import or registry lock.
    internal sealed class StockpileCapacityPublication
    {
        internal delegate bool Reserve(out Lease lease);

        private const int Unopened = 0, Opened = 1, Publishing = 2, Revoked = 3;
        private int state;

        internal bool IsAvailable
        {
            get
            {
                int current = Volatile.Read(ref state);
                return current == Opened || current == Publishing;
            }
        }

        internal void Open() => Interlocked.CompareExchange(ref state, Opened, Unopened);

        internal bool TryReserve(out Lease lease)
        {
            lease = default;
            if (Interlocked.CompareExchange(ref state, Publishing, Opened) != Opened) return false;
            lease = new Lease(this);
            return true;
        }

        // An already-returned lease still owns its assignment. Its release cannot clear Revoked.
        internal void Revoke() => Interlocked.Exchange(ref state, Revoked);

        private void EndPublication() => Interlocked.CompareExchange(ref state, Opened, Publishing);

        // Single-use and consumed by the synchronous writer under the engine monitor.
        internal readonly struct Lease : IDisposable
        {
            private readonly StockpileCapacityPublication owner;
            internal Lease(StockpileCapacityPublication owner) { this.owner = owner; }
            public void Dispose() => owner?.EndPublication();
        }
    }
}
