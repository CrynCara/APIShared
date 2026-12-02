using System;
using System.Threading;
using APIShared.Goods;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        internal sealed class PrivateArmoryLoadedMap<TState> where TState : class
        {
            internal readonly PrivateArmoryCapacityOwner Owner;
            internal readonly TState State;
            internal readonly VersionedSavePreparedOrigin Origin;
            internal readonly long Session;

            internal PrivateArmoryLoadedMap(PrivateArmoryCapacityOwner owner, TState state,
                VersionedSavePreparedOrigin origin, long session)
            { Owner = owner; State = state; Origin = origin; Session = session; }

            // Permit the empty capacity needed by foreign imports in this map.
            // The detached state becomes readable only after typed publication.
            internal bool TryPublishCapacityOnly(out string reason) =>
                Owner.Retirement.Runtime.TryPublishEmptyPrivateArmoryCapacity(Owner, Origin, Session, out reason);

            internal bool TryPublish(out GoodsTransactionStatus status, out string reason) =>
                Owner.Retirement.Runtime.TryPublishPrivateArmoryLoadedMap(this, out status, out reason);

            internal bool TryReadCurrent(out TState state, out string reason) =>
                Owner.Retirement.Runtime.TryReadPrivateArmoryLoadedMap(this, out state, out reason);

            internal bool TryReplaceCurrent(TState expectedState, TState replacementState,
                ReadOnlySpan<NativeStoragePrivateArmoryOccupancy.Claim> changes, out string reason) =>
                Owner.Retirement.Runtime.TryReplacePrivateArmoryLoadedMap(this, expectedState, replacementState,
                    changes, out reason);
        }

        private bool TryPreparePrivateArmoryLoadedMap<TState>(PrivateArmoryCapacityOwner owner, VersionedSaveLoad load,
            TState emptyState, out PrivateArmoryLoadedMap<TState> token, out string reason) where TState : class
        {
            token = null;
            if (!ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) || !ready || emptyState == null ||
                load?.Status != VersionedSaveLoadStatus.NoRecord ||
                (load.Source != VersionedSaveLoadSource.MapToPlay && load.Source != VersionedSaveLoadSource.EditorMap) ||
                load.MissionSessionId <= 0 || load.MissionSessionId != MissionLifecycleService.ExecutingSessionId)
            { reason = "An elected source, detached empty state and exact mapped-world NoRecord delivery are required."; return false; }
            if (!owner.Participant.TryGetPreparedOrigin(owner.Retirement.OwnerGuid, load, out var origin, out reason)) return false;
            if (origin.HasRecord || origin.Status != VersionedSaveLoadStatus.NoRecord || origin.LoadSource != load.Source)
            { reason = "Only an actual absence in the original map archive can prepare this selection."; return false; }
            token = new PrivateArmoryLoadedMap<TState>(owner, emptyState, origin, load.MissionSessionId);
            return true;
        }

        private static bool MatchesPrivateArmoryLoadedMap(VersionedSaveLoadSource source, MissionStartKind kind) =>
            source == VersionedSaveLoadSource.MapToPlay && kind == MissionStartKind.NewGame ||
            source == VersionedSaveLoadSource.EditorMap && kind == MissionStartKind.EditorLoaded;

        private bool TryPublishPrivateArmoryLoadedMap<TState>(PrivateArmoryLoadedMap<TState> token,
            out GoodsTransactionStatus status, out string reason) where TState : class
        {
            status = GoodsTransactionStatus.InvalidRequest;
            var owner = token.Owner;
            var absent = token.Origin;
            var native = preparedStorageOrigin;
            if (!ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) || !OwnsRetirement(owner.Retirement) ||
                !CanReplacePrivateArmoryState() || preparedCreatedWorld || stagedSession != token.Session ||
                !absent.Completed || native?.Completed != true || native.LoadSource != absent.LoadSource ||
                native.Generation != absent.Generation || !TryGetPrivateRestoreClock(token.Session, out var clock) ||
                !MatchesPrivateArmoryLoadedMap(absent.LoadSource, clock.Context.StartKind))
            { reason = "Publish only in the exact bound loaded-map world after its archive and imports finish."; return false; }

            object world = clock.World;
            long epoch = WorkerProductionWorldSafety.Generation;
            var before = state;
            object physical = before.PublicationIdentity, cargo = before.CargoPublicationIdentity;
            var selected = Volatile.Read(ref privateRestoreSet);
            PrivateRestoreSelection prior = null;
            if (selected?.Generation == absent.Generation)
                selected.Selections.TryGetValue(owner.Retirement, out prior);
            bool repeat = ReferenceEquals(prior?.Token, token);
            if (prior != null && (!ReferenceEquals(prior.NativeOrigin, native) || !ReferenceEquals(prior.ConsumerOrigin, absent) ||
                !MatchesPrivateRestoreWorld(prior, world, epoch) ||
                (!repeat && (prior.Token != null || prior.State != null || prior.ArmoryClaims == null || prior.ArmoryClaims.Index != null))))
            { reason = "Another exact Armory selection already owns this world."; return false; }

            NativeStorageState next = null;
            PrivateRestoreSet candidate = null;
            if (repeat)
            {
                if (!before.TryValidateRetiredTarget(owner.Retirement.Good, StoragePool.Armory, out reason)) return false;
            }
            else
            {
                if (!before.TryPrepareNewDormantArmory(owner.Retirement.Good, out next, out reason)) return false;
                var entry = new PrivateRestoreSelection(token, native, absent, world, epoch,
                    prior?.ArmoryClaims ?? new PrivateArmoryRestoreClaims(null), token.State);
                candidate = new PrivateRestoreSet(absent.Generation, selected, owner.Retirement, entry, replace: prior != null);
            }

            lock (importSync)
            {
                var registry = owner.NativeSource.Registry;
                if (!registry.TryAcquireCriticalWorldPublication(owner.NativeSource, native, null,
                    world, token.Session, out var lease, out reason)) return false;
                using (lease)
                {
                    if (!registry.ValidatePrivateArmoryArchiveAbsenceInLease(owner.Participant.PreparedSource, absent,
                        world, token.Session, out reason)) return false;
                    if (!CanReplacePrivateArmoryState() || !ReferenceEquals(clock, MissionLifecycleService.NativeClock) ||
                        WorkerProductionWorldSafety.Generation != epoch || !ReferenceEquals(native, preparedStorageOrigin) ||
                        !ReferenceEquals(selected, Volatile.Read(ref privateRestoreSet)) || !ReferenceEquals(before, state) ||
                        !ReferenceEquals(physical, before.PublicationIdentity) || !ReferenceEquals(cargo, before.CargoPublicationIdentity))
                    { reason = "Loaded-map Armory source or stock changed before publication."; return false; }

                    // Both assignments are preallocated and observed under the real
                    // engine monitor. Keep the existing import receipts and bound world.
                    if (!repeat)
                    {
                        state = next;
                        Volatile.Write(ref privateRestoreSet, candidate);
                    }
                }
                status = repeat ? GoodsTransactionStatus.AlreadyApplied : GoodsTransactionStatus.Applied;
            }
            reason = string.Empty;
            return true;
        }

        private bool TryReadPrivateArmoryLoadedMap<TState>(PrivateArmoryLoadedMap<TState> token,
            out TState current, out string reason) where TState : class
        {
            current = null;
            if (!TryReadPrivateArmoryLoadedMapSelection(token, out _, out var selection, out reason)) return false;
            current = (TState)selection.State;
            return true;
        }

        private bool TryReplacePrivateArmoryLoadedMap<TState>(PrivateArmoryLoadedMap<TState> token,
            TState expectedState, TState replacementState, ReadOnlySpan<NativeStoragePrivateArmoryOccupancy.Claim> changes,
            out string reason) where TState : class
        {
            if (!TryReadPrivateArmoryLoadedMapSelection(token, out var selected, out var current, out reason) ||
                !CanPreparePrivateArmoryReplacement(expectedState, replacementState, changes.Length, out reason)) return false;
            return TryReplaceSelectedPrivateArmoryState(token.Owner, selected, current, expectedState, replacementState,
                changes, out reason);
        }

        private bool TryReadPrivateArmoryLoadedMapSelection<TState>(PrivateArmoryLoadedMap<TState> token,
            out PrivateRestoreSet selected, out PrivateRestoreSelection selection, out string reason) where TState : class
        {
            selection = null;
            var owner = token.Owner;
            selected = Volatile.Read(ref privateRestoreSet);
            if (!ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) || !OwnsRetirement(owner.Retirement) ||
                selected == null || selected.Generation != token.Origin.Generation ||
                !selected.Selections.TryGetValue(owner.Retirement, out var entry) || !ReferenceEquals(entry.Token, token) ||
                !ReferenceEquals(entry.ConsumerOrigin, token.Origin) ||
                !IsCurrentPrivateRestoreSelection(selected, entry, owner.NativeSource, token.Session, null))
            { reason = "This loaded-map Armory state is not currently selected."; return false; }
            selection = entry;
            reason = string.Empty;
            return true;
        }
    }
}
