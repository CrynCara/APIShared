using System;
using System.Threading;
using APIShared.Goods;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        // One exact editor-created acknowledgment, distinct from a load-derived
        // restore token. A consumer-retained token does not root its old native world.
        internal sealed class PrivateArmoryEditorCreated<TState> : IArmoryWorldBackend<TState> where TState : class
        {
            internal readonly PrivateArmoryCapacityOwner Owner;
            internal readonly TState State;
            internal readonly WeakReference<VersionedSaveCriticalCreatedWorldOrigin> Origin;

            internal PrivateArmoryEditorCreated(PrivateArmoryCapacityOwner owner, TState state,
                VersionedSaveCriticalCreatedWorldOrigin origin)
            { Owner = owner; State = state; Origin = new WeakReference<VersionedSaveCriticalCreatedWorldOrigin>(origin); }

            public bool TryPublish(out GoodsTransactionStatus status, out string reason) =>
                Owner.Retirement.Runtime.TryPublishPrivateArmoryEditorCreated(this, out status, out reason);

            public bool TryReadCurrent(out TState state, out string reason) =>
                Owner.Retirement.Runtime.TryReadPrivateArmoryEditorCreated(this, out state, out reason);

            // Use a detached replacement and its exact changed rack totals while
            // holding the engine monitor. This token retains its created provenance
            // through publication and may subsequently supply the first checkpoint.
            public bool TryReplaceCurrent(TState expectedState, TState replacementState,
                ReadOnlySpan<NativeStorageArmoryClaim> changes, out string reason) =>
                Owner.Retirement.Runtime.TryReplacePrivateArmoryEditorCreated(this, expectedState, replacementState,
                    changes, out reason);
        }

        private bool TryPreparePrivateArmoryEditorCreated<TState>(PrivateArmoryCapacityOwner owner, MissionContext context,
            TState emptyState, out PrivateArmoryEditorCreated<TState> token, out string reason) where TState : class
        {
            token = null;
            if (!ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) ||
                !OwnsRetirement(owner.Retirement) || !ready || emptyState == null || context == null ||
                !ReferenceEquals(context, MissionLifecycleService.ActiveContext))
            { reason = "The exact elected Armory owner, current context, and detached empty state are required."; return false; }
            if (!CriticalSaveRuntime.TryConfirmCreatedWorld(owner.Retirement.OwnerGuid, owner.Participant, context,
                out var origin, out reason)) return false;
            token = new PrivateArmoryEditorCreated<TState>(owner, emptyState, origin);
            return true;
        }

        private bool TryPublishPrivateArmoryEditorCreated<TState>(PrivateArmoryEditorCreated<TState> token,
            out GoodsTransactionStatus status, out string reason) where TState : class
        {
            status = GoodsTransactionStatus.InvalidRequest;
            var owner = token.Owner;
            if (!ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) || !OwnsRetirement(owner.Retirement) ||
                !token.Origin.TryGetTarget(out var consumer) || !consumer.IsCurrent)
            { reason = "The exact elected Armory owner, engine and created-world acknowledgment are required."; return false; }

            lock (importSync)
            {
                var native = preparedCreatedOrigin;
                if (!CanReplacePrivateArmoryState() || !preparedCreatedWorld || native == null ||
                    !TryGetPrivateRestoreClock(consumer.Session, out var clock) || clock.Context.StartKind != MissionStartKind.EditorCreated ||
                    !ReferenceEquals(clock.World, Volatile.Read(ref boundWorld)) || stagedSession != consumer.Session)
                { reason = "Publish only in the matching managed-ready and bound editor-created world."; return false; }
                if (!state.TryValidateRetiredTarget(owner.Retirement.Good, StoragePool.Armory, out reason)) return false;

                var world = clock.World;
                long epoch = WorkerProductionWorldSafety.Generation;
                var selected = Volatile.Read(ref privateRestoreSet);
                PrivateRestoreSelection prior = null;
                bool repeat = selected?.Generation == consumer.Generation &&
                    selected.Selections.TryGetValue(owner.Retirement, out prior);
                if (repeat && (!ReferenceEquals(prior.Token, token) || !ReferenceEquals(prior.NativeCreatedOrigin, native) ||
                    !ReferenceEquals(prior.ConsumerCreatedOrigin, consumer) || !MatchesPrivateRestoreWorld(prior, world, epoch)))
                { reason = "Another exact Armory selection already owns this generation."; return false; }

                var candidate = repeat ? null : new PrivateRestoreSet(consumer.Generation, selected, owner.Retirement,
                    new PrivateRestoreSelection(token, token.State, native, consumer, world, epoch));
                var registry = owner.NativeSource.Registry;
                if (!registry.TryAcquireCriticalWorldPublication(owner.NativeSource, null, native,
                    world, consumer.Session, out var lease, out reason)) return false;
                using (lease)
                {
                    if (!registry.ValidatePrivateArmoryConsumerInLease(owner.Participant.PreparedSource, null, consumer,
                        world, consumer.Session, out reason)) return false;
                    if (!ReferenceEquals(clock, MissionLifecycleService.NativeClock) ||
                        !ReferenceEquals(native, preparedCreatedOrigin) || WorkerProductionWorldSafety.Generation != epoch)
                    { reason = "World replacement interrupted the editor-created Armory selection."; return false; }
                    if (!repeat) Volatile.Write(ref privateRestoreSet, candidate);
                }
                status = repeat ? GoodsTransactionStatus.AlreadyApplied : GoodsTransactionStatus.Applied;
            }
            reason = string.Empty;
            return true;
        }

        private bool TryReadPrivateArmoryEditorCreated<TState>(PrivateArmoryEditorCreated<TState> token,
            out TState current, out string reason) where TState : class
        {
            current = null;
            if (!TryReadPrivateArmoryEditorCreatedSelection(token, out _, out var selection, out reason)) return false;
            current = (TState)selection.State;
            return true;
        }

        private bool TryReplacePrivateArmoryEditorCreated<TState>(PrivateArmoryEditorCreated<TState> token,
            TState expectedState, TState replacementState, ReadOnlySpan<NativeStorageArmoryClaim> changes,
            out string reason) where TState : class
        {
            if (!TryReadPrivateArmoryEditorCreatedSelection(token, out var selected, out var current, out reason) ||
                !CanPreparePrivateArmoryReplacement(expectedState, replacementState, changes.Length, out reason)) return false;
            return TryReplaceSelectedPrivateArmoryState(token.Owner, selected, current, expectedState, replacementState,
                changes, out reason);
        }

        private bool TryReadPrivateArmoryEditorCreatedSelection<TState>(PrivateArmoryEditorCreated<TState> token,
            out PrivateRestoreSet selected, out PrivateRestoreSelection selection, out string reason) where TState : class
        {
            selected = null; selection = null;
            var owner = token.Owner;
            if (!ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) || !OwnsRetirement(owner.Retirement) ||
                !token.Origin.TryGetTarget(out var origin) || !origin.IsCurrent)
            { reason = "The exact elected Armory owner, engine and created-world acknowledgment are required."; return false; }

            selected = Volatile.Read(ref privateRestoreSet);
            if (selected == null || selected.Generation != origin.Generation ||
                !selected.Selections.TryGetValue(owner.Retirement, out var entry) || !ReferenceEquals(entry.Token, token) ||
                !ReferenceEquals(entry.ConsumerCreatedOrigin, origin) ||
                !IsCurrentPrivateRestoreSelection(selected, entry, owner.NativeSource, origin.Session, null))
            { reason = "This editor-created Armory state is no longer selected."; return false; }
            selection = entry; reason = string.Empty; return true;
        }
    }
}
