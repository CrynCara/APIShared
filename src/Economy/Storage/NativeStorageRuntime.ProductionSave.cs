using System;
using System.IO;
using System.Threading;
using APIShared.Savegames;
using SHCDESE.API.Components.Archive;

namespace APIShared.Economy
{
    // One frozen pair accompanies the existing critical production writer. This is a save
    // checkpoint, not a second ledger. Reentrant storage mutations are refused until End.
    internal sealed class NativeStorageProductionSave
    {
        internal const string RecordIdentifier = "APIShared.NativeStorage.v1";
        internal const string CriticalMarkerEntry = "critical-cohort";
        private readonly NativeStorageState state;
        private readonly object world;
        private readonly object publication;
        private readonly object cargoPublication;
        private readonly byte[] goods, stores;
        private readonly int containerVersion;
        private readonly VersionedSaveFactoryFrame fingerprintFrame;
        private readonly VersionedSaveDataRegistry fingerprintRegistry;
        private byte[] fingerprint;
        internal long FingerprintGeneration { get; }
        private readonly long fingerprintWorldEpoch;
        // ReaderVersion describes the unchanged physical stores payload, not the
        // protected versioned container which can also carry a registry-owned marker.
        internal int ReaderVersion { get; }
        internal bool Captured { get; private set; }
        internal NativeStorageProductionSave(NativeStorageState state, object world)
            : this(state, world, false) { }
        internal NativeStorageProductionSave(NativeStorageState state, object world, bool protectedCapture)
            : this(state, world, protectedCapture, null) { }
        internal NativeStorageProductionSave(NativeStorageState state, object world, bool protectedCapture,
            VersionedSaveDataRegistry registry)
        {
            this.state = state ?? throw new ArgumentNullException(nameof(state));
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            publication = state.PublicationIdentity;
            cargoPublication = state.CargoPublicationIdentity;
            ReaderVersion = state.StoresSchema;
            if (ReaderVersion != 1 && ReaderVersion != 2) throw new InvalidDataException("Unsupported storage checkpoint schema.");
            // The protected cohort refuses stockpile registration; never freeze such data into it.
            if (protectedCapture && state.HasStockpileData) throw new InvalidDataException("Protected storage cannot carry stockpile-sector data.");
            containerVersion = protectedCapture ? 3 : state.RecordVersion;
            var frame = protectedCapture ? VersionedSaveFactoryFrame.Current : null;
            if (frame != null && frame.OwnsRegistry(registry))
            {
                fingerprintFrame = frame; fingerprintRegistry = registry;
                FingerprintGeneration = registry.CurrentGeneration;
                fingerprintWorldEpoch = WorkerProductionWorldSafety.Generation;
            }
            state.Capture(out goods, out stores);
        }
        internal bool Matches(NativeStorageState current, object currentWorld) =>
            ReferenceEquals(state, current) && ReferenceEquals(world, currentWorld) && ReferenceEquals(publication, current.PublicationIdentity) &&
            ReferenceEquals(cargoPublication, current.CargoPublicationIdentity);
        internal bool OwnsFingerprintRead(VersionedSaveDataRegistry registry) =>
            ReferenceEquals(registry, fingerprintRegistry) && fingerprintFrame?.OwnsRegistry(registry) == true &&
            fingerprintWorldEpoch == WorkerProductionWorldSafety.Generation;

        internal byte[] CopyFingerprint()
        {
            if (fingerprint == null) fingerprint = NativeStorageCheckpointFingerprint.Compute(goods, stores);
            return (byte[])fingerprint.Clone();
        }

        internal bool IsWritten(VersionedSaveWriteStatus status, bool keepsLoaded) =>
            Captured && status == VersionedSaveWriteStatus.Written && !keepsLoaded;
        internal void Write(VersionedSaveWriter writer)
        {
            // Container and payload versions are frozen independently. Ordinary captures
            // retain their exact 1/2 envelope (4/4 with the stockpile section); only an
            // explicit protected cohort uses 3/3.
            // The registry injects its reserved marker after this capture returns.
            writer.UseVersion(containerVersion, containerVersion);
            writer.Write("ledger", goods); writer.Write("stores", stores); Captured = true;
        }
        internal bool MatchesRecord(byte[] record)
        {
            if (record == null) return false;
            var decoded = VersionedSaveRecordCodec.Decode(record, NativeStorageState.StockpileRecordVersion);
            // This verifies the physical pair and exact container floor. The protected
            // registry sink separately verifies the complete frozen record and marker.
            return decoded.Status == VersionedSaveRecordCodec.DecodeStatus.Valid &&
                decoded.RecordVersion == containerVersion && decoded.MinimumReaderVersion == containerVersion &&
                decoded.Entries.TryGet("ledger", out byte[] savedGoods) && decoded.Entries.TryGet("stores", out byte[] savedStores) &&
                Same(goods, savedGoods) && Same(stores, savedStores);
        }
        internal void VerifyArchive(string path)
        {
            if (string.IsNullOrEmpty(path) || !MapArchive.TryLoad(path, out MapArchive archive))
                throw new InvalidDataException("The completed production save archive cannot be read.");
            using (archive)
            {
                byte[] record = archive.TryReadBinaryFile("_SE_ModData_" + RecordIdentifier + ".msgpack", true);
                if (!MatchesRecord(record)) throw new InvalidDataException("The saved native-storage pair differs from the frozen checkpoint.");
            }
        }
        private static bool Same(byte[] left, byte[] right)
        {
            if (right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }

    internal sealed unsafe partial class NativeStorageRuntime
    {
        private VersionedSaveDataHandle saveHandle;
        private NativeStorageProductionSave productionSave;

        // An ordinary retirement freeze requires an idle registry. The writer calls this
        // before opening an independent participant's critical frame.
        internal bool TryFreezeOrdinaryRetirementBeforeCriticalFrame(WorkerProductionSaveRequirements requirements)
        {
            if (!requirements.Storage || !requirements.CriticalCohort ||
                !retirementOnlyStartup || criticalEnrollmentRequested) return false;
            FreezeProductionSave(protectedCapture: false);
            return true;
        }

        internal void FreezeProductionSave() => FreezeProductionSave(false);
        internal void FreezeProductionSave(bool protectedCapture)
        {
            if (retirementOnlyStartup)
            {
                if (protectedCapture && TryFreezeRetirementCreatedEditor()) return;
                if (!RetirementContext(out object retirementWorld, out NativeStorageState retirementState, out string retirementReason))
                    throw new InvalidOperationException(retirementReason);
                // Freeze the exact selected pair; no activation or foreign-owner loss maintenance.
                var checkpoint = new NativeStorageProductionSave(retirementState, retirementWorld, protectedCapture, criticalPreparedSource?.Registry);
                var source = RetirementSource;
                CriticalImportCommitLease lease;
                // The existing critical writer opens its factory frame before this freeze.
                // Use its established joined-world publication guard, never the retirement
                // mutation gate (which must continue to refuse every factory frame).
                bool acquired = criticalEnrollmentRequested
                    ? source.Registry.TryAcquireCriticalWorldPublication(source, preparedStorageOrigin, null,
                        retirementWorld, stagedSession, out lease, out retirementReason)
                    : source.Registry.TryAcquireStorageRetirementCommit(source, preparedStorageOrigin, retirementWorld,
                        stagedSession, false, out lease, out retirementReason);
                if (!acquired) throw new InvalidOperationException(retirementReason);
                using (lease)
                {
                    state = retirementState; Volatile.Write(ref boundWorld, retirementWorld); staged = null; productionSave = checkpoint;
                }
                preparedLoad.ReleaseState(); return;
            }
            if (engine == null || !Monitor.IsEntered(engine) || !ready)
                throw new InvalidOperationException("Custom production saving needs the active protected storage owner.");
            if (productionSave != null) throw new InvalidOperationException("A production storage checkpoint is already frozen.");
            if (!Context(true, out object world, out string reason)) throw new InvalidDataException(reason);
            if (MissionLifecycleService.NativeClock?.Context.Mode.IsRealMultiplayer != false)
                throw new InvalidOperationException("Custom production saving is not qualified for real multiplayer repair.");
            if (!EnsureWorld(out world, out reason) || !Reconcile(out reason)) throw new InvalidDataException(reason);
            var frozen = new NativeStorageProductionSave(state, world, protectedCapture, criticalPreparedSource?.Registry);
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld) || blocked)
                throw new InvalidDataException("The native world changed during storage save preparation.");
            productionSave = frozen;
        }

        // A blank editor world has no archive callback. Retain the existing joined-source
        // created-world token solely to save and refuse it if metadata later revokes it.
        private bool TryFreezeRetirementCreatedEditor()
        {
            var clock = MissionLifecycleService.NativeClock;
            if (!criticalEnrollmentRequested || clock?.Context.StartKind != MissionStartKind.EditorCreated) return false;
            object world = clock.World;
            long session = clock.Context.SessionId;
            if (!RetirementPersistenceReady || engine == null || !Monitor.IsEntered(engine) ||
                productionSave != null || NativeStorageNativeRuntime.B6100Depth != 0 ||
                clock.Context.Mode.Kind == GameModes.GameModeKind.Unknown || clock.Context.Mode.IsRealMultiplayer ||
                world == null || session <= 0 || clock.World.Mission != session ||
                session != (MissionLifecycleService.ActiveContext?.SessionId ?? 0) ||
                !ReferenceEquals(world, MissionLifecycleService.NativeWorld) || !retirementCheckpointAvailable())
                throw new InvalidOperationException("The exact idle protected editor-created world is required.");

            lock (importSync)
            {
                if (HasPendingImports || !ReferenceEquals(world, MissionLifecycleService.NativeWorld))
                    throw new InvalidOperationException("Storage imports or a replacement world interrupt editor checkpoint preparation.");
                var source = RetirementSource;
                if (CanCreateWithoutArchive(stagedSession, session, clock.Context.StartKind) &&
                    (!blocked || !ReferenceEquals(world, blockedWorld)))
                {
                    var empty = CreateEmpty();
                    var prepared = NativeStoragePreparedLoad.ForBlankWorld(empty, session);
                    if (!source.Registry.TryAuthorizeCriticalCreatedWorld(source, world, session, out var origin, out string authorizationReason))
                        throw new InvalidOperationException(authorizationReason);

                    preparedLoad = prepared; preparedCreatedWorld = true; staged = empty;
                    preparedCreatedOrigin = origin; preparedStorageOrigin = null;
                    blocked = false; blockedWorld = null; failure = null; passiveCargoRecord = false;
                    unreadyArchiveSaveDemand = false; Volatile.Write(ref boundWorld, null);
                }

                var candidate = ReferenceEquals(world, Volatile.Read(ref boundWorld)) ? state : staged;
                if (blocked || stagedSession != session || !preparedCreatedWorld || preparedCreatedOrigin == null ||
                    candidate == null || candidate.HasPreparedPublication)
                    throw new InvalidOperationException("The exact retained editor-created storage state is unavailable.");
                var checkpoint = new NativeStorageProductionSave(candidate, world, protectedCapture: true, registry: source.Registry);
                if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld) ||
                    session != (MissionLifecycleService.ActiveContext?.SessionId ?? 0))
                    throw new InvalidOperationException("The world changed before storage checkpoint publication.");
                if (!source.Registry.TryAcquireCriticalWorldPublication(source, null, preparedCreatedOrigin,
                    world, session, out var lease, out string reason))
                    throw new InvalidOperationException(reason);
                using (lease)
                {
                    state = candidate; Volatile.Write(ref boundWorld, world); staged = null; productionSave = checkpoint;
                }
                preparedLoad.ReleaseState();
                return true;
            }
        }

        internal bool TryReadFrozenNativeStorageFingerprint(CriticalSaveParticipant participant, out byte[] fingerprint, out string reason)
        {
            fingerprint = null;
            if (engine == null || !Monitor.IsEntered(engine) || participant == null || !participant.RequiresNativeStorage)
            { reason = "The held engine and an exact critical participant requesting NativeStorage are required."; return false; }

            var checkpoint = productionSave;
            var world = MissionLifecycleService.NativeWorld;
            if (checkpoint == null || world == null || !CanReadFrozenFingerprint(checkpoint, participant, world))
            { reason = "No protected NativeStorage freeze belongs to the current writer and bound world."; return false; }
            var registry = participant.Registry;
            if (!registry.TryValidateFrozenNativeStorageCompanion(participant, criticalPreparedSource,
                checkpoint.FingerprintGeneration, world, world.Mission, out reason)) return false;
            byte[] copy = checkpoint.CopyFingerprint();
            if (!CanReadFrozenFingerprint(checkpoint, participant, world))
            { reason = "The protected NativeStorage freeze changed during the fingerprint read."; return false; }
            if (!registry.TryValidateFrozenNativeStorageCompanion(participant, criticalPreparedSource,
                checkpoint.FingerprintGeneration, world, world.Mission, out reason)) return false;
            fingerprint = copy; return true;
        }

        private bool CanReadFrozenFingerprint(NativeStorageProductionSave checkpoint, CriticalSaveParticipant participant, object world)
        {
            var clock = MissionLifecycleService.NativeClock;
            return ReferenceEquals(checkpoint, productionSave) && ReferenceEquals(world, MissionLifecycleService.NativeWorld) &&
                ReferenceEquals(world, Volatile.Read(ref boundWorld)) && clock != null && ReferenceEquals(clock.World, world) &&
                clock.Context.Mode.Kind != GameModes.GameModeKind.Unknown && !clock.Context.Mode.IsRealMultiplayer &&
                !blocked && !HasPendingImports && !WorkerProductionWorldSafety.IsFaulted &&
                checkpoint.OwnsFingerprintRead(participant.Registry) && checkpoint.Matches(state, world);
        }

        internal void VerifyProductionSaveWritten(string path)
        {
            NativeStorageProductionSave frozen = productionSave;
            if (frozen == null || !frozen.Matches(state, MissionLifecycleService.NativeWorld) || blocked ||
                saveHandle == null || !frozen.IsWritten(saveHandle.LastWriteStatus, saveHandle.KeepsLoadedRecord))
                throw new InvalidDataException("The current native-storage save checkpoint was not written.");
            frozen.VerifyArchive(path);
        }
        internal void EndProductionSave() { productionSave = null; }
    }
}
