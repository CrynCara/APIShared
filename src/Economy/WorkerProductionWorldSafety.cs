using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.Savegames;
using BepInEx.Logging;
using CrusaderDE;

namespace APIShared.Economy
{
    // Immutable, preallocated metadata for the opted-in protected native epoch. This
    // grants no public authority and invokes no registry callback or native code.
    internal sealed class WorkerProductionAdoptionStamp
    {
        internal readonly VersionedSaveDataRegistry Registry;
        internal readonly long ArchiveGeneration, NativeEpoch;
        internal WorkerProductionAdoptionStamp(VersionedSaveDataRegistry registry, long archiveGeneration, long nativeEpoch)
        { Registry = registry; ArchiveGeneration = archiveGeneration; NativeEpoch = nativeEpoch; }
    }

    // Process-owned terminal-world latch. Native producers only write fixed data;
    // Pure status notification is synchronous; only Unity termination leaves the engine thread.
    internal static unsafe class WorkerProductionWorldSafety
    {
        internal const int FaultCodeOffset = 0, FaultUnitOffset = 4, FaultInputOffset = 8,
            FaultProductivityOffset = 12, GenerationOffset = 16, GuardEnabledOffset = 24, AdmittedOffset = 28;
        private static readonly IntPtr native = Allocate();
        private static ManualLogSource log;
        private static object engineGate;
        private static readonly WorkerProductionRunPublication runPublication =
            new WorkerProductionRunPublication(CreateRunBoundary, MarkedUnitSelectionAPI.ProductionRunOriginal);
        private static long session;
        private static string reason;
        private static int notificationQueued;
        private static bool faultReported;
        private static WorkerProductionAdoptionStamp adoptionAdmission;
        internal static event Action<string> Faulted;
        internal static IntPtr NativeFaultAddress => native;
        internal static object EngineGate => Volatile.Read(ref engineGate);
        internal static WorkerProductionRunGate RunBoundary => runPublication.Current;
        internal static long Generation => Volatile.Read(ref *(long*)((byte*)native + GenerationOffset));
        internal static bool Enabled => Volatile.Read(ref *(int*)((byte*)native + GuardEnabledOffset)) != 0 ||
            Volatile.Read(ref adoptionAdmission) != null;
        internal static bool IsFaulted => Volatile.Read(ref *(int*)native) != 0;
        internal static bool IsAdmitted
        {
            get
            {
                if (Volatile.Read(ref *(int*)((byte*)native + AdmittedOffset)) == 0) return false;
                var stamp = Volatile.Read(ref adoptionAdmission);
                return stamp == null || stamp.NativeEpoch == Generation && stamp.Registry.CurrentGeneration == stamp.ArchiveGeneration;
            }
        }
        internal static bool IsAvailable => EngineGate != null;

        // Called only during owned preallocation with the real engine monitor held.
        // A revoked stamp cannot be replaced by another metadata import in the same
        // native epoch; only actual Admit/Retire clears that protected-world contract.
        internal static bool TryPrepareAdoptionAdmission(VersionedSaveDataRegistry registry, long archiveGeneration,
            out WorkerProductionAdoptionStamp stamp)
        {
            stamp = null;
            if (registry == null || archiveGeneration < 0 || registry.CurrentGeneration != archiveGeneration) return false;
            var current = Volatile.Read(ref adoptionAdmission);
            long epoch = Generation;
            if (current != null)
            {
                if (!ReferenceEquals(current.Registry, registry) || current.ArchiveGeneration != archiveGeneration || current.NativeEpoch != epoch) return false;
                stamp = current; return true;
            }
            stamp = new WorkerProductionAdoptionStamp(registry, archiveGeneration, epoch); return true;
        }
        internal static bool CanPublishAdoptionAdmission(WorkerProductionAdoptionStamp stamp)
        {
            if (stamp == null || stamp.NativeEpoch != Generation || stamp.Registry.CurrentGeneration != stamp.ArchiveGeneration) return false;
            var current = Volatile.Read(ref adoptionAdmission);
            return current == null || ReferenceEquals(current, stamp) ||
                ReferenceEquals(current.Registry, stamp.Registry) && current.ArchiveGeneration == stamp.ArchiveGeneration && current.NativeEpoch == stamp.NativeEpoch;
        }
        // Prevalidated immutable reference assignment only, inside the original import
        // lease. No registry lock/callback, allocation or native memory store occurs.
        internal static void PublishAdoptionAdmission(WorkerProductionAdoptionStamp stamp) =>
            Volatile.Write(ref adoptionAdmission, stamp);

        private static IntPtr Allocate()
        {
            IntPtr value = Marshal.AllocHGlobal(32);
            for (int i = 0; i < 32; i += 4) Marshal.WriteInt32(value, i, 0);
            return value;
        }

        internal static void Initialize(ManualLogSource logger)
        {
            // These are genuine public game members, checked against the loaded assembly.
            MethodInfo stop = typeof(EditorDirector).GetMethod(nameof(EditorDirector.stopGameSim),
                BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(bool) }, null);
            if (stop == null || stop.ReturnType != typeof(void))
                throw new MissingMethodException("Public EditorDirector.stopGameSim(Boolean) changed.");
            foreach (string name in new[] { "beingFilled", "gotData", "locked" })
            {
                FieldInfo field = typeof(MemoryBuffers.MemBuffer).GetField(name, BindingFlags.Instance | BindingFlags.Public);
                if (field == null || field.FieldType != typeof(bool))
                    throw new MissingFieldException("Public MemoryBuffers.MemBuffer Boolean " + name + " changed.");
            }
            object gate = EngineMonitor.Current;
            if (gate == null || !MarkedUnitSelectionAPI.HasRunBoundary)
                throw new InvalidOperationException("Production safety needs the validated shared engine run boundary.");
            // Factory succeeds before logger publication; the existing pointer/engine
            // publication order and independent production flags remain unchanged.
            runPublication.Initialize(gate, () => log = logger);
            Volatile.Write(ref engineGate, gate);
        }

        private static WorkerProductionRunGate CreateRunBoundary(object gate) =>
            new WorkerProductionRunGate(gate, () => Generation, () => Enabled,
                () => IsFaulted, () => IsAdmitted, MarkedUnitSelectionAPI.ProductionRunOriginal,
                ObserveNativeFault, ReadCurrentEngineMonitor, ReadPublishedRunBoundary);

        private static object ReadCurrentEngineMonitor() => EngineMonitor.Current;
        private static WorkerProductionRunGate ReadPublishedRunBoundary() => RunBoundary;

        // Called only by the existing Marked OnRun's null branch. The publication
        // owner counts the COMPLETE cached original chain through finally, with
        // no callbacks under its cold publication lock and no per-run allocation.
        internal static int RunWithoutBoundary(bool mpFrameSkip) => runPublication.RunFallback(mpFrameSkip);

        // Trusted lifecycle integration only. Explicit binding closes/drains old
        // null fallbacks; acquisition never silently binds. This is NativeRun/preDLL
        // exclusion, not a world/native-memory/MP permission or simulation pause.
        internal static bool TryBindNativeRunSuspension(int millisecondsTimeout, out string reason)
        {
            if (!MarkedUnitSelectionAPI.HasRunBoundary)
            { reason = "The shared managed run hook is unavailable."; return false; }
            return runPublication.TryBind(millisecondsTimeout, EngineMonitor.Current, out reason);
        }

        internal static bool TryAcquireNativeRunSuspension(int millisecondsTimeout,
            out WorkerProductionRunGate.NativeRunSuspension suspension, out string reason)
        {
            suspension = null;
            if (!MarkedUnitSelectionAPI.HasRunBoundary)
            { reason = "The shared managed run hook is unavailable."; return false; }
            return runPublication.TryAcquire(millisecondsTimeout, EngineMonitor.Current, out suspension, out reason);
        }

        internal static void Admit(long sessionId, bool enableGuard)
        {
            object gate = EngineGate ?? throw new InvalidOperationException("Production world safety is unavailable.");
            lock (gate)
            {
                Interlocked.Increment(ref *(long*)((byte*)native + GenerationOffset));
                Volatile.Write(ref adoptionAdmission, null);
                session = sessionId;
                reason = null;
                notificationQueued = 0;
                faultReported = false;
                for (int i = 0; i < 16; i += 4) Marshal.WriteInt32(native, i, 0);
                // Loading may run its own native consumers, but a simulation run cannot
                // start until the actual mode has selected its admitted bundle member.
                Volatile.Write(ref *(int*)((byte*)native + AdmittedOffset), 0);
                Volatile.Write(ref *(int*)((byte*)native + GuardEnabledOffset), 1);
            }
        }

        internal static void Fault(string diagnostic, bool showMessage = false)
        {
            object gate = EngineGate;
            if (gate == null) throw new InvalidOperationException("Production world safety is unavailable: " + diagnostic);
            lock (gate)
            {
                if (reason == null) reason = diagnostic ?? "Production world validation failed.";
                Volatile.Write(ref *(int*)((byte*)native + GuardEnabledOffset), 1);
                if (!IsFaulted) Volatile.Write(ref *(int*)native, 100);
                NotifyFault();
                QueueTermination(showMessage);
            }
        }

        internal static void RequireGuard()
        {
            object gate = EngineGate ?? throw new InvalidOperationException("Production world safety is unavailable.");
            lock (gate) Volatile.Write(ref *(int*)((byte*)native + GuardEnabledOffset), 1);
        }

        internal static void ConfirmPrepared(bool enableGuard)
        {
            object gate = EngineGate ?? throw new InvalidOperationException("Production world safety is unavailable.");
            lock (gate)
            {
                if(IsFaulted) throw new InvalidOperationException("A faulted production world cannot be readmitted.");
                Volatile.Write(ref *(int*)((byte*)native + AdmittedOffset), 1);
                Volatile.Write(ref *(int*)((byte*)native + GuardEnabledOffset), enableGuard ? 1 : 0);
            }
        }

        internal static void Retire()
        {
            object gate=EngineGate;if(gate==null)return;
            lock(gate)
            {
                Interlocked.Increment(ref *(long*)((byte*)native+GenerationOffset));
                Volatile.Write(ref adoptionAdmission, null);
                Volatile.Write(ref *(int*)((byte*)native+AdmittedOffset),0);
                Volatile.Write(ref *(int*)((byte*)native+GuardEnabledOffset),1);
            }
        }

        // Called at the existing post-native buffer boundary, before publication/work/readback.
        internal static void ObserveNativeFault()
        {
            if (!IsFaulted) return;
            object gate = EngineGate;
            if (gate == null) return;
            lock (gate)
            {
                if (reason == null)
                    reason = "Production input contract violated: code=" + Marshal.ReadInt32(native) +
                        "; unit=" + Marshal.ReadInt32(native, FaultUnitOffset) +
                        "; amount=" + Marshal.ReadInt32(native, FaultInputOffset) +
                        "; productivity=" + Marshal.ReadInt32(native, FaultProductivityOffset) + ".";
                NotifyFault();
                QueueTermination();
            }
        }

        // Called under the engine monitor, before retirement can invalidate a queued stop.
        // The sole production subscriber publishes immutable status; UI work stays deferred.
        // Latch before callbacks so reentrant fault observations and dispatch retries cannot
        // publish the same fault twice. Admit resets this independently of enqueue success.
        private static void NotifyFault()
        {
            if (faultReported) return;
            faultReported = true;
            var callbacks = Faulted;
            if (callbacks != null)
                foreach (Action<string> callback in callbacks.GetInvocationList())
                    try { callback(reason); } catch (Exception error) { Report(error); }
        }

        private static void QueueTermination(bool showMessage = false)
        {
            if (Interlocked.Exchange(ref notificationQueued, 1) != 0) return;
            long expectedGeneration = Generation;
            long expectedSession = session;
            string message = reason;
            NativeApiLog.Error(log, "WORKER_PRODUCTION_WORLD_BLOCKED: " + message);
            // Dispatch must not depend on SimulationWorkPump: subsequent runs are blocked.
            if (!UnityMainThreadDispatch.TryEnqueue(() => Terminate(expectedGeneration, expectedSession, message, showMessage)))
                Interlocked.Exchange(ref notificationQueued, 0); // Remain blocked; a later observation retries delivery.
        }

        private static void Terminate(long expectedGeneration, long expectedSession, string message, bool showMessage)
        {
            if (Generation != expectedGeneration || !IsFaulted || session != expectedSession) return;
            // A stale callback can never stop a replacement mission.
            if (MissionLifecycleService.ActiveContext?.SessionId != expectedSession) return;
            try
            {
                // A failed repair cannot advance to another game tick. Use the same
                // scene transition as confirmed MP Quit: stopGameSim alone leaves
                // the game HUD and the mission lifecycle active after disconnect.
                if (Multiplayer.MultiplayerResyncEvents.IsInProgress &&
                    FatControler.currentScene == Enums.SceneIDS.ActualMainGame &&
                    MainViewModel.viewModelLoaded && MainViewModel.Instance != null)
                    MainViewModel.Instance.InitNewScene(Enums.SceneIDS.FrontEnd);
                else
                    EditorDirector.instance?.stopGameSim(false);
            }
            catch (Exception error) { Report(error); } // The terminal latch remains closed.
            var current = MissionLifecycleService.ActiveContext;
            if (!showMessage || current != null && current.SessionId != expectedSession) return;
            try { HUD_ConfirmationPopup.ShowConfirmationOKMessage(Localization.UiText.Get("Savegames.LoadTitle"), () => { }, message); }
            catch (Exception error) { Report(error); }
        }

        private static void Report(Exception error)
            => NativeApiLog.Error(log, "WORKER_PRODUCTION_TERMINATION: " + error);
    }
}
