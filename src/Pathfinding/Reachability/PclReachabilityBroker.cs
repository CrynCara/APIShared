using System;
using System.Threading;
using APIShared.Events;

namespace APIShared.Pathfinding
{
    /// <summary>The result domain a transform may participate in.</summary>
    public enum PclReachabilityScope
    {
        /// <summary>All queries. Replacements must obey the engine's native result semantics for the caller.</summary>
        AllQueries,
        /// <summary>Verified boolean branches in the native input dispatcher. Only 0 or 1 may be returned.</summary>
        DispatcherBoolean,
        /// <summary>Opt-in: verified boolean branches in functions that only the native input dispatcher calls.
        /// Disjoint from <see cref="DispatcherBoolean"/>; register once per scope to cover both.
        /// Only 0 or 1 may be returned.</summary>
        /// <remarks>Each admitted call site has a CALL and result-consumer witness that is rechecked on
        /// attributed queries, and an audited invocation context: in the reference image the enclosing
        /// function has no caller other than the dispatcher. The broker does not inspect the stack, so a
        /// hook on that function which runs its original inside those invocations keeps the provenance.
        /// A managed call of the enclosing function from elsewhere would also reach the site.
        /// The consumer must still establish its own conditions, as for DispatcherBoolean.</remarks>
        DispatcherCalleeBoolean
    }

    /// <summary>One completed native path-component query. The manager address is borrowed for the synchronous call.</summary>
    public readonly struct PclReachabilityResult
    {
        internal PclReachabilityResult(IntPtr manager, int player, int firstComponent, int secondComponent,
            int mode, int returnRva, bool dispatcherBoolean, bool dispatcherCalleeBoolean, int originalResult,
            int currentResult)
        {
            Manager = manager;
            Player = player;
            FirstComponent = firstComponent;
            SecondComponent = secondComponent;
            Mode = mode;
            NativeReturnRva = returnRva;
            IsDispatcherBoolean = dispatcherBoolean;
            IsDispatcherCalleeBoolean = dispatcherCalleeBoolean;
            OriginalResult = originalResult;
            CurrentResult = currentResult;
        }

        /// <summary>The native manager address. Use only inside this callback and never retain it.</summary>
        public IntPtr Manager { get; }
        /// <summary>The native player argument.</summary>
        public int Player { get; }
        /// <summary>The first native path-component argument, in register order.</summary>
        public int FirstComponent { get; }
        /// <summary>The second native path-component argument, in register order.</summary>
        public int SecondComponent { get; }
        /// <summary>The native mode argument.</summary>
        public int Mode { get; }
        /// <summary>The caller return address relative to CrusaderDE.dll, or -1 for managed forwarding or an unattributed caller.</summary>
        public int NativeReturnRva { get; }
        /// <summary>The query belongs to an audited boolean input-dispatcher call, directly or through the published effective gate cursor adapter.</summary>
        public bool IsDispatcherBoolean { get; }
        /// <summary>The query belongs to an audited boolean call in a function only the input dispatcher calls.
        /// Never true together with <see cref="IsDispatcherBoolean"/>.</summary>
        public bool IsDispatcherCalleeBoolean { get; }
        /// <summary>The original query's result, independent of transformations.</summary>
        public int OriginalResult { get; }
        /// <summary>The result after preceding transforms, or the final broker result in an observer.</summary>
        public int CurrentResult { get; }
    }

    /// <summary>Returns a replacement for the effective result, or null to preserve it.</summary>
    public delegate int? PclReachabilityTransform(in PclReachabilityResult query);

    /// <summary>Observes the final broker result after all enabled transforms have run.</summary>
    public delegate void PclReachabilityObserver(in PclReachabilityResult query);

    /// <summary>Process-owned ordered transformations of the native path-component reachability result.</summary>
    public static class PclReachabilityBroker
    {
        private static readonly PclReachabilityRegistry Registry = new PclReachabilityRegistry(
            PclReachabilityNative.EnsureInstalled, PclReachabilityNative.SetDemand, PclReachabilityNative.ReportFailure,
            PclReachabilityNative.VerifyLiveGateContinuation);

        /// <summary>Total rejected results and isolated callback exceptions since APIShared loaded.</summary>
        public static long CallbackFailures => Registry.CallbackFailures;

        /// <summary>Registers one initially disabled transform on the Unity thread during LibraryLoaded,
        /// after APIShared. The first registration acquires the audited native entry for the process.
        /// Returns false for invalid arguments, duplicate owner/ID, unsupported binding or foreign ownership.</summary>
        /// <remarks>
        /// The original runs exactly once before transforms. An exception from the original propagates.
        /// Transforms execute on the native caller thread, outside registration locks in ascending
        /// order, then ordinal owner and ID order, using the active snapshot taken at entry. Earlier
        /// successful transforms stay in effect when a later transform throws or supplies an invalid
        /// boolean result. Query calls reentered from transforms run their original without dispatch.
        /// There is no replay, thread dispatch or mutation of the native query inputs. Callbacks
        /// should only consult live inputs valid on that thread, avoid blocking and Unity APIs,
        /// and keep multiplayer result policy and activation deterministic.
        /// </remarks>
        public static bool TryRegister(string ownerGuid, string registrationId, int order, PclReachabilityScope scope,
            PclReachabilityTransform transform, out PclReachabilityRegistration registration, out string reason)
            => Registry.TryRegister(ownerGuid, registrationId, order, scope, transform, out registration, out reason);

        /// <summary>Registers an initially disabled observer during LibraryLoaded on the Unity thread.
        /// Observers run on the native caller thread after all transforms from the captured dispatch snapshot,
        /// in ascending order and then ordinal owner and ID order. They cannot modify the broker's result.
        /// Registration and reentrancy rules match <see cref="TryRegister"/>.</summary>
        public static bool TryObserve(string ownerGuid, string registrationId, int order, PclReachabilityScope scope,
            PclReachabilityObserver observer, out PclReachabilityRegistration registration, out string reason)
            => Registry.TryObserve(ownerGuid, registrationId, order, scope, observer, out registration, out reason);

        /// <summary>Whether a different owner has ever registered an all-queries transform. Includes disabled or
        /// disposed transforms so callers can conservatively retire proofs that depend on exclusive control.
        /// It also detects a foreign publisher of active additional ground connections. Observers,
        /// dormant ground publishers and the two boolean scopes do not count.</summary>
        public static bool HasRegisteredForeignUnrestrictedTransform(string ownerGuid) =>
            Registry.HasRegisteredForeignUnrestrictedTransform(ownerGuid) || GroundPortalRuntime.HasForeignPublisher(ownerGuid);

        /// <summary>Runs Vanilla through the owned trampoline, including native query effects.
        /// Use on the same game thread and with the same live manager and path-component prerequisites
        /// as a native caller. Throws InvalidOperationException until the broker owns a validated trampoline.</summary>
        public static int CallOriginal(IntPtr manager, int player, int firstComponent, int secondComponent, int mode)
            => PclReachabilityNative.CallOriginal(manager, player, firstComponent, secondComponent, mode);

        private static readonly GroundPortalNative.ResolveRoute ResolveGroundPortal = GroundPortalRuntime.TryResolve;

        internal static int Dispatch(IntPtr manager, int player, int first, int second, int mode, int returnRva,
            PclReachabilityNative.NativeCall original, bool publishedGateCursor = false, int actor = 0)
        {
            GroundPortalNative.ResolveRoute groundPortal = GroundPortalRuntime.HasDemand && GroundPortalNative.IsCanonicalManager(manager)
                ? ResolveGroundPortal : null;
            bool mixed = actor > 0 && GroundPortalMixedNative.IsDryQuery(returnRva);
            return Registry.Invoke(manager, player, first, second, mode, returnRva, original, publishedGateCursor,
                groundPortal, mixed ? actor : 0);
        }
    }

    /// <summary>Process-scoped registration for one reachability callback.</summary>
    public sealed class PclReachabilityRegistration : IDisposable
    {
        private readonly PclReachabilityRegistry registry;
        internal readonly RegistrationKey Key;
        internal readonly PclReachabilityScope Scope;
        internal readonly PclReachabilityTransform Transform;
        internal readonly PclReachabilityObserver Observer;
        internal int Failures;

        internal PclReachabilityRegistration(PclReachabilityRegistry registry, RegistrationKey key,
            PclReachabilityScope scope, PclReachabilityTransform transform, PclReachabilityObserver observer)
        {
            this.registry = registry;
            Key = key;
            Scope = scope;
            Transform = transform;
            Observer = observer;
        }

        /// <summary>Changes future dispatch snapshots from any thread. A captured dispatch can still invoke
        /// this callback. Calls after disposal have no effect.</summary>
        public void SetEnabled(bool enabled) => registry.SetEnabled(this, enabled);

        /// <summary>Idempotently removes the callback from future dispatches. Captured dispatches may
        /// still invoke it. The native hook remains owned by APIShared.</summary>
        public void Dispose() => registry.Remove(this);
    }

    internal sealed class PclReachabilityRegistry
    {
        private readonly OrderedActivationSet<PclReachabilityRegistration> registrations;
        private readonly Action<PclReachabilityRegistration, Exception> reportFailure;
        private readonly Func<bool> verifyGateContinuation;
        private string unrestrictedOwner;
        private bool multipleUnrestrictedOwners;
        private long failures;
        [ThreadStatic] private static bool notifying;

        internal PclReachabilityRegistry(Action ensureInstalled, Action<bool> demand,
            Action<PclReachabilityRegistration, Exception> reportFailure, Func<bool> verifyGateContinuation = null)
        {
            registrations = new OrderedActivationSet<PclReachabilityRegistration>(item => item.Key, ensureInstalled, demand);
            this.reportFailure = reportFailure;
            this.verifyGateContinuation = verifyGateContinuation;
        }

        internal long CallbackFailures => Interlocked.Read(ref failures);

        internal bool HasRegisteredForeignUnrestrictedTransform(string owner)
        {
            string first = Volatile.Read(ref unrestrictedOwner);
            return first != null && (!string.Equals(first, owner, StringComparison.Ordinal) ||
                Volatile.Read(ref multipleUnrestrictedOwners));
        }

        internal bool TryRegister(string owner, string id, int order, PclReachabilityScope scope,
            PclReachabilityTransform transform, out PclReachabilityRegistration registration, out string reason)
            => TryAdd(owner, id, order, scope, transform, null, out registration, out reason);

        internal bool TryObserve(string owner, string id, int order, PclReachabilityScope scope,
            PclReachabilityObserver observer, out PclReachabilityRegistration registration, out string reason)
            => TryAdd(owner, id, order, scope, null, observer, out registration, out reason);

        private bool TryAdd(string owner, string id, int order, PclReachabilityScope scope,
            PclReachabilityTransform transform, PclReachabilityObserver observer,
            out PclReachabilityRegistration registration, out string reason)
        {
            registration = null;
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) || (transform == null && observer == null) ||
                (scope != PclReachabilityScope.AllQueries && scope != PclReachabilityScope.DispatcherBoolean &&
                 scope != PclReachabilityScope.DispatcherCalleeBoolean))
            {
                reason = "Owner GUID, registration ID, callback and a recognized scope are required.";
                return false;
            }
            var candidate = new PclReachabilityRegistration(this, new RegistrationKey(owner, id, order), scope, transform, observer);
            if (!registrations.TryAdd(candidate, out reason)) return false;
            if (transform != null && scope == PclReachabilityScope.AllQueries)
            {
                string first = Interlocked.CompareExchange(ref unrestrictedOwner, owner, null);
                if (first != null && !string.Equals(first, owner, StringComparison.Ordinal))
                    Volatile.Write(ref multipleUnrestrictedOwners, true);
            }
            registration = candidate;
            return true;
        }

        internal void SetEnabled(PclReachabilityRegistration registration, bool enabled) => registrations.SetEnabled(registration, enabled);
        internal void Remove(PclReachabilityRegistration registration) => registrations.Remove(registration);

        internal int Invoke(IntPtr manager, int player, int first, int second, int mode, int returnRva,
            PclReachabilityNative.NativeCall original, bool publishedGateCursor = false,
            GroundPortalNative.ResolveRoute groundPortal = null, int mixedActor = 0)
        {
            PclReachabilityRegistration[] snapshot = registrations.Active;
            if (mixedActor != 0 && !notifying)
                GroundPortalMixedNative.BeginQuery();
            bool tryGround = groundPortal != null && !notifying && (mode == 0 || mode == 1) &&
                first > 0 && second > 0 && first != second;
            int previousFallback = tryGround ? GroundPortalNative.ReadFallback(manager) : 0;
            int originalResult = original(manager, player, first, second, mode);
            if (notifying || (snapshot.Length == 0 && !tryGround)) return originalResult;
            return Apply(snapshot, manager, player, first, second, mode, returnRva, originalResult, publishedGateCursor,
                tryGround ? groundPortal : null, previousFallback, mixedActor);
        }

        private int Apply(PclReachabilityRegistration[] snapshot, IntPtr manager, int player, int first, int second,
            int mode, int returnRva, int originalResult, bool publishedGateCursor,
            GroundPortalNative.ResolveRoute groundPortal, int previousFallback, int mixedActor)
        {
            bool dispatcherBoolean = publishedGateCursor
                ? verifyGateContinuation?.Invoke() == true
                : PclReachabilityNative.IsDispatcherBoolean(returnRva);
            // The published gate cursor forwards only its own dispatcher query, never a callee query.
            bool calleeBoolean = !publishedGateCursor && PclReachabilityNative.IsDispatcherCalleeBoolean(returnRva);
            int result = originalResult;
            notifying = true;
            try
            {
                int firstObserver = -1;
                bool replaced = false;
                for (int i = 0; i < snapshot.Length; i++)
                {
                    PclReachabilityRegistration registration = snapshot[i];
                    if (!Admits(registration.Scope, dispatcherBoolean, calleeBoolean)) continue;
                    if (registration.Observer != null)
                    {
                        if (firstObserver < 0) firstObserver = i;
                        continue;
                    }
                    bool restricted = registration.Scope != PclReachabilityScope.AllQueries;
                    int? next;
                    try
                    {
                        var query = new PclReachabilityResult(manager, player, first, second, mode, returnRva,
                            dispatcherBoolean, calleeBoolean, originalResult, result);
                        next = registration.Transform(in query);
                    }
                    catch (Exception error)
                    {
                        RecordFailure(registration, error);
                        continue;
                    }
                    if (!next.HasValue) continue;
                    if (restricted && next.Value != 0 && next.Value != 1)
                        RecordFailure(registration, null);
                    else
                    {
                        replaced = true;
                        result = next.Value;
                    }
                }
                if (!replaced && originalResult == 0 && groundPortal != null &&
                    groundPortal(manager, player, first, second, out int nextComponent))
                {
                    GroundPortalNative.PublishGroundResult(manager, previousFallback);
                    result = nextComponent;
                }
                GroundPortalMixedNative.Pending mixedPlan = default;
                if (!replaced && originalResult == 0 && result == 0 && groundPortal != null && mode == 1 && mixedActor != 0 &&
                    GroundPortalMixedNative.TryStage(manager, player, first, second, mixedActor, returnRva, out mixedPlan))
                {
                    GroundPortalMixedNative.PublishPhase(manager);
                    result = mixedPlan.Route.NextComponent;
                }
                if (firstObserver >= 0)
                {
                    var query = new PclReachabilityResult(manager, player, first, second, mode, returnRva,
                        dispatcherBoolean, calleeBoolean, originalResult, result);
                    NotifyObservers(snapshot, firstObserver, in query);
                }
                // A reentrant observer must never consume the movement call's pending ladder.
                if (mixedPlan.Actor != 0)
                {
                    if (firstObserver >= 0)
                        GroundPortalMixedNative.PublishPhase(manager);
                    GroundPortalMixedNative.PublishPending(in mixedPlan);
                }
            }
            finally { notifying = false; }
            return result;
        }

        // The boolean scopes are disjoint: a dispatcher return site is never also a callee site.
        private static bool Admits(PclReachabilityScope scope, bool dispatcherBoolean, bool calleeBoolean)
        {
            switch (scope)
            {
                case PclReachabilityScope.DispatcherBoolean:
                    return dispatcherBoolean;
                case PclReachabilityScope.DispatcherCalleeBoolean:
                    return calleeBoolean;
                default:
                    return true;
            }
        }

        private void NotifyObservers(PclReachabilityRegistration[] snapshot, int start, in PclReachabilityResult query)
        {
            for (int i = start; i < snapshot.Length; i++)
            {
                PclReachabilityRegistration registration = snapshot[i];
                if (registration.Observer == null ||
                    !Admits(registration.Scope, query.IsDispatcherBoolean, query.IsDispatcherCalleeBoolean)) continue;
                try { registration.Observer(in query); }
                catch (Exception error) { RecordFailure(registration, error); }
            }
        }

        private void RecordFailure(PclReachabilityRegistration registration, Exception error)
        {
            Interlocked.Increment(ref failures);
            if (Interlocked.Increment(ref registration.Failures) != 1) return;
            try { reportFailure(registration, error); }
            catch { /* Diagnostics must not interrupt a native query. */ }
        }
    }
}
