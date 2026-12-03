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
        DispatcherBoolean
    }

    /// <summary>One completed native path-component query. The manager address is borrowed for the synchronous call.</summary>
    public readonly struct PclReachabilityResult
    {
        internal PclReachabilityResult(IntPtr manager, int player, int firstComponent, int secondComponent,
            int mode, int returnRva, bool dispatcherBoolean, int originalResult, int currentResult)
        {
            Manager = manager;
            Player = player;
            FirstComponent = firstComponent;
            SecondComponent = secondComponent;
            Mode = mode;
            NativeReturnRva = returnRva;
            IsDispatcherBoolean = dispatcherBoolean;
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
        /// <summary>The original query's result, independent of transformations.</summary>
        public int OriginalResult { get; }
        /// <summary>The result as transformed by the preceding registrations.</summary>
        public int CurrentResult { get; }
    }

    /// <summary>Returns a replacement for the effective result, or null to preserve it.</summary>
    public delegate int? PclReachabilityTransform(in PclReachabilityResult query);

    /// <summary>Process-owned ordered transformations of the native path-component reachability result.</summary>
    public static class PclReachabilityBroker
    {
        private static readonly PclReachabilityRegistry Registry = new PclReachabilityRegistry(
            PclReachabilityNative.EnsureInstalled, PclReachabilityNative.SetDemand, PclReachabilityNative.ReportFailure,
            PclReachabilityNative.VerifyLiveGateContinuation);

        /// <summary>Total rejected results and isolated transform exceptions since APIShared loaded.</summary>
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

        /// <summary>Runs Vanilla through the owned trampoline, including native query effects.
        /// Use on the same game thread and with the same live manager and path-component prerequisites
        /// as a native caller. Throws InvalidOperationException until the broker owns a validated trampoline.</summary>
        public static int CallOriginal(IntPtr manager, int player, int firstComponent, int secondComponent, int mode)
            => PclReachabilityNative.CallOriginal(manager, player, firstComponent, secondComponent, mode);

        internal static int Dispatch(IntPtr manager, int player, int first, int second, int mode, int returnRva,
            PclReachabilityNative.NativeCall original, bool publishedGateCursor = false)
            => Registry.Invoke(manager, player, first, second, mode, returnRva, original, publishedGateCursor);
    }

    /// <summary>Process-scoped registration for one reachability transform.</summary>
    public sealed class PclReachabilityRegistration : IDisposable
    {
        private readonly PclReachabilityRegistry registry;
        internal readonly RegistrationKey Key;
        internal readonly PclReachabilityScope Scope;
        internal readonly PclReachabilityTransform Transform;
        internal int Failures;

        internal PclReachabilityRegistration(PclReachabilityRegistry registry, RegistrationKey key,
            PclReachabilityScope scope, PclReachabilityTransform transform)
        {
            this.registry = registry;
            Key = key;
            Scope = scope;
            Transform = transform;
        }

        /// <summary>Changes future dispatch snapshots from any thread. A captured dispatch can still invoke
        /// this callback. Calls after disposal have no effect.</summary>
        public void SetEnabled(bool enabled) => registry.SetEnabled(this, enabled);

        /// <summary>Idempotently removes the transform from future dispatches. Captured dispatches may
        /// still invoke it. The native hook remains owned by APIShared.</summary>
        public void Dispose() => registry.Remove(this);
    }

    internal sealed class PclReachabilityRegistry
    {
        private readonly OrderedActivationSet<PclReachabilityRegistration> registrations;
        private readonly Action<PclReachabilityRegistration, Exception> reportFailure;
        private readonly Func<bool> verifyGateContinuation;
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

        internal bool TryRegister(string owner, string id, int order, PclReachabilityScope scope,
            PclReachabilityTransform transform, out PclReachabilityRegistration registration, out string reason)
        {
            registration = null;
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) || transform == null ||
                (scope != PclReachabilityScope.AllQueries && scope != PclReachabilityScope.DispatcherBoolean))
            {
                reason = "Owner GUID, registration ID, transform and a recognized scope are required.";
                return false;
            }
            var candidate = new PclReachabilityRegistration(this, new RegistrationKey(owner, id, order), scope, transform);
            if (!registrations.TryAdd(candidate, out reason)) return false;
            registration = candidate;
            return true;
        }

        internal void SetEnabled(PclReachabilityRegistration registration, bool enabled) => registrations.SetEnabled(registration, enabled);
        internal void Remove(PclReachabilityRegistration registration) => registrations.Remove(registration);

        internal int Invoke(IntPtr manager, int player, int first, int second, int mode, int returnRva,
            PclReachabilityNative.NativeCall original, bool publishedGateCursor = false)
        {
            PclReachabilityRegistration[] snapshot = registrations.Active;
            int originalResult = original(manager, player, first, second, mode);
            if (snapshot.Length == 0 || notifying) return originalResult;
            return Apply(snapshot, manager, player, first, second, mode, returnRva, originalResult, publishedGateCursor);
        }

        private int Apply(PclReachabilityRegistration[] snapshot, IntPtr manager, int player, int first, int second,
            int mode, int returnRva, int originalResult, bool publishedGateCursor)
        {
            bool dispatcherBoolean = publishedGateCursor
                ? verifyGateContinuation?.Invoke() == true
                : PclReachabilityNative.IsDispatcherBoolean(returnRva);
            int result = originalResult;
            notifying = true;
            try
            {
                foreach (PclReachabilityRegistration registration in snapshot)
                {
                    bool restricted = registration.Scope == PclReachabilityScope.DispatcherBoolean;
                    if (restricted && !dispatcherBoolean) continue;
                    int? next;
                    try
                    {
                        var query = new PclReachabilityResult(manager, player, first, second, mode, returnRva,
                            dispatcherBoolean, originalResult, result);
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
                        result = next.Value;
                }
            }
            finally { notifying = false; }
            return result;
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
