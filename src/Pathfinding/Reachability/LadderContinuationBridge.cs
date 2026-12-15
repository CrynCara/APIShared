using System;
using System.Runtime.InteropServices;
using APIShared.Audio;
using RedBird.Abstractions.Hooks;
using RedBird.Backends.NativeX64;
using RedBird.X64.Assembly;

namespace APIShared.Pathfinding
{
    // DF720 has four register arguments. The ordinary and attributed paths both
    // tail-jump with the native caller's stack intact.
    internal sealed class LadderContinuationBridge : INativeDemandBridge
    {
        private readonly ulong callback, demand;

        internal LadderContinuationBridge(GroundPortalMixedNative.AttributedCall value, IntPtr demand)
        {
            if (demand == IntPtr.Zero) throw new ArgumentException("A native demand byte is required.", nameof(demand));
            callback = unchecked((ulong)Marshal.GetFunctionPointerForDelegate(value).ToInt64());
            this.demand = unchecked((ulong)demand.ToInt64());
        }

        public DetourIntermediaryStubs Create(in DetourIntermediaryContext context)
        {
            if (context.Architecture != DetourArchitecture.X64 || context.TrampolineAddress == IntPtr.Zero)
                throw new InvalidOperationException("The ladder continuation requires a Win64 trampoline.");
            ulong trampoline = unchecked((ulong)context.TrampolineAddress.ToInt64());
            var entry = ExecutableFunction.Create(asm =>
            {
                var active = SoundBridgeCode.EmitGuard(asm, demand, trampoline);
                asm.Label(ref active);
                PclQueryBridge.EmitReturnPack(asm, callback);
            });
            return new DetourIntermediaryStubs(entry.EntryPoint, context.TrampolineAddress, entry);
        }

        public void Validate<T>(NativeDetour<T> hook) where T : Delegate
        {
            if (hook.OriginalEntryPointAddress != hook.TrampolineAddress ||
                hook.HookEntryPointAddress == new IntPtr(unchecked((long)callback)))
                throw new InvalidOperationException("Ladder continuation intermediary/trampoline identity changed.");
            var decoder = SoundBridgeCode.Open(hook.HookEntryPointAddress);
            SoundBridgeCode.ValidateGuard(decoder, demand, unchecked((ulong)hook.TrampolineAddress.ToInt64()));
            PclQueryBridge.ValidateReturnPack(decoder, callback);
        }
    }
}
