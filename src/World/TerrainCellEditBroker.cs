using System;
using System.Threading;
using APIShared.Events;

namespace APIShared.WorldMutations
{
    /// <summary>The native terrain write that produced a <see cref="TerrainCellEdit"/>.</summary>
    public enum TerrainCellEditKind
    {
        /// <summary>The tile-type brush (0x6FE90) wrote the logic flags of a cell it accepted.</summary>
        Paint = 1,
        /// <summary>The tile-type clear brush (0x7AE50) cleared a cell before its tile refresh.</summary>
        Clear = 2
    }

    /// <summary>One cell the native brush actually edited. Values are the native ones for this invocation.</summary>
    public readonly struct TerrainCellEdit
    {
        internal TerrainCellEdit(TerrainCellEditKind kind, int tileId, int x, int y)
        {
            Kind = kind;
            TileId = tileId;
            X = x;
            Y = y;
        }

        /// <summary>The native write site.</summary>
        public TerrainCellEditKind Kind { get; }
        /// <summary>The native tile ID of the edited cell.</summary>
        public int TileId { get; }
        /// <summary>The tile X coordinate derived from <see cref="TileId"/> and <see cref="Y"/>, or -1 when unavailable.</summary>
        public int X { get; }
        /// <summary>The native tile Y coordinate.</summary>
        public int Y { get; }
    }

    /// <summary>Observes one edited cell. The payload is read-only and borrowed for the synchronous call.</summary>
    public delegate void TerrainCellEditHandler(in TerrainCellEdit edit);

    /// <summary>Process-owned, ordered observers of the native terrain-brush cell writes.</summary>
    public static class TerrainCellEditBroker
    {
        private static readonly TerrainCellEditRegistry Registry = new TerrainCellEditRegistry(
            TerrainCellEditNative.EnsureInstalled, TerrainCellEditNative.SetDemand, TerrainCellEditNative.ReportFailure,
            TerrainCellEditNative.ReadX);

        /// <summary>Total isolated observer exceptions since APIShared loaded.</summary>
        public static long CallbackFailures => Registry.CallbackFailures;

        /// <summary>Registers an initially disabled observer with an exact owner GUID and ID. At least one of
        /// <paramref name="beforeWrite"/> and <paramref name="afterObservedWrite"/> is required.
        /// Register on the Unity thread during LibraryLoaded, before the first mission starts. The first
        /// registration installs the shared native sites for the process. An occupied span, unsupported
        /// image, closed patch window, invalid arguments or duplicate identity returns false with a reason.
        /// Successful registration returns a handle and an empty reason.</summary>
        /// <remarks>Both phases run synchronously on the native caller's thread, outside the registry lock.
        /// <paramref name="beforeWrite"/> runs before the observed native store, <paramref name="afterObservedWrite"/>
        /// after it. For <see cref="TerrainCellEditKind.Paint"/> the observed store is the cell's logic-flag update;
        /// the brush writes the cell's terrain byte afterwards, so that byte is not yet updated in either phase.
        /// For <see cref="TerrainCellEditKind.Clear"/> the observed store is the clear-byte write; both phases run
        /// before the tile refresh. Each phase runs its observers by ascending order, then
        /// ordinal owner and ID, and captures the enabled observers at entry. There is no replay, veto or
        /// mutation. Do not block, call Unity APIs, or edit terrain from an observer. Use deterministic
        /// behavior and equivalent activation on peers if an observation feeds simulation work.</remarks>
        public static bool TryRegister(string ownerGuid, string registrationId, int order,
            TerrainCellEditHandler beforeWrite, TerrainCellEditHandler afterObservedWrite,
            out TerrainCellEditRegistration registration, out string reason)
            => Registry.TryRegister(ownerGuid, registrationId, order, beforeWrite, afterObservedWrite, out registration, out reason);

        internal static void Dispatch(int kind, int phase, int tileId, int y) => Registry.Invoke(kind, phase, tileId, y);
    }

    /// <summary>Owns one terrain cell observer. Dispose it when the owning feature is retired.</summary>
    public sealed class TerrainCellEditRegistration : IDisposable
    {
        private readonly TerrainCellEditRegistry registry;
        internal readonly RegistrationKey Key;
        internal readonly TerrainCellEditHandler Before, After;
        internal int Failures;

        internal TerrainCellEditRegistration(TerrainCellEditRegistry registry, RegistrationKey key,
            TerrainCellEditHandler before, TerrainCellEditHandler after)
        {
            this.registry = registry;
            Key = key;
            Before = before;
            After = after;
        }

        /// <summary>Changes activation for future dispatches from any thread. An already captured
        /// dispatch may still invoke this observer. Calls after disposal have no effect.</summary>
        public void SetEnabled(bool enabled) => registry.SetEnabled(this, enabled);

        /// <summary>Idempotently removes the observer from future snapshots. Already captured
        /// snapshots can still invoke it. The shared native sites remain installed.</summary>
        public void Dispose() => registry.Remove(this);
    }

    internal sealed class TerrainCellEditRegistry
    {
        internal const int BeforeWrite = 0, AfterObservedWrite = 1;
        private static readonly Func<TerrainCellEditRegistration, RegistrationKey> KeyOf = item => item.Key;
        private readonly OrderedActivationSet<TerrainCellEditRegistration> registrations;
        private readonly Action<TerrainCellEditRegistration, Exception> reportFailure;
        private readonly Func<int, int, int> readX;
        private long failures;
        [ThreadStatic] private static bool notifying;

        internal TerrainCellEditRegistry(Action ensureInstalled, Action<bool> setDemand,
            Action<TerrainCellEditRegistration, Exception> reportFailure, Func<int, int, int> readX)
        {
            registrations = new OrderedActivationSet<TerrainCellEditRegistration>(KeyOf, ensureInstalled, setDemand);
            this.reportFailure = reportFailure;
            this.readX = readX;
        }

        internal long CallbackFailures => Interlocked.Read(ref failures);

        internal bool TryRegister(string owner, string id, int order, TerrainCellEditHandler before, TerrainCellEditHandler after,
            out TerrainCellEditRegistration registration, out string reason)
        {
            registration = null;
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) || before == null && after == null)
            {
                reason = "Owner GUID, registration ID and at least one callback are required.";
                return false;
            }
            var candidate = new TerrainCellEditRegistration(this, new RegistrationKey(owner, id, order), before, after);
            if (!registrations.TryAdd(candidate, out reason)) return false;
            registration = candidate;
            return true;
        }

        internal void SetEnabled(TerrainCellEditRegistration registration, bool enabled) => registrations.SetEnabled(registration, enabled);

        internal void Remove(TerrainCellEditRegistration registration) => registrations.Remove(registration);

        // Called by the native stub only while demand is set. An edit made from an observer is not observed again.
        internal void Invoke(int kind, int phase, int tileId, int y)
        {
            TerrainCellEditRegistration[] snapshot = registrations.Active;
            if (snapshot.Length == 0 || notifying) return;
            notifying = true;
            try
            {
                int x;
                try { x = readX(tileId, y); }
                catch { x = -1; }
                var edit = new TerrainCellEdit((TerrainCellEditKind)kind, tileId, x, y);
                foreach (TerrainCellEditRegistration registration in snapshot)
                {
                    TerrainCellEditHandler handler = phase == BeforeWrite ? registration.Before : registration.After;
                    if (handler == null) continue;
                    try { handler(in edit); }
                    catch (Exception error)
                    {
                        Interlocked.Increment(ref failures);
                        if (Interlocked.Increment(ref registration.Failures) != 1) continue;
                        try { reportFailure(registration, error); }
                        catch { /* Diagnostics must not interrupt the brush. */ }
                    }
                }
            }
            finally { notifying = false; }
        }
    }
}
