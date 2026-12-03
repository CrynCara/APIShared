using System;
using System.Runtime.InteropServices;
using Iced.Intel;
using RedBird.Abstractions.Hooks;
using RedBird.Backends.NativeX64;
using RedBird.X64.Assembly;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared
{
    internal interface INativeDemandBridge : IDetourIntermediaryFactory
    {
        void Validate<T>(NativeDetour<T> hook) where T : Delegate;
    }

    // For Win64 entries that accept their caller's frame unchanged. RAX and flags are scratch.
    // The active path tails into the rooted managed thunk; the dormant path tails into the trampoline.
    internal sealed class NativeDemandBridge : INativeDemandBridge
    {
        private readonly ulong callback, demand;
        internal NativeDemandBridge(Delegate value, IntPtr demand)
        {
            callback = unchecked((ulong)Marshal.GetFunctionPointerForDelegate(value).ToInt64());
            this.demand = unchecked((ulong)demand.ToInt64());
            if (demand == IntPtr.Zero) throw new ArgumentException("A native demand byte is required.", nameof(demand));
        }
        public DetourIntermediaryStubs Create(in DetourIntermediaryContext context)
        {
            if (context.Architecture != DetourArchitecture.X64 || context.TrampolineAddress == IntPtr.Zero)
                throw new InvalidOperationException("The demand bridge requires a Win64 trampoline.");
            ulong trampoline = unchecked((ulong)context.TrampolineAddress.ToInt64());
            var entry = ExecutableFunction.Create(asm => {
                var active = Audio.SoundBridgeCode.EmitGuard(asm, demand, trampoline);
                asm.Label(ref active);
                asm.mov(rax, callback);
                asm.jmp(rax);
            });
            return new DetourIntermediaryStubs(entry.EntryPoint, context.TrampolineAddress, entry);
        }
        public void Validate<T>(NativeDetour<T> hook) where T : Delegate
        {
            if (hook.OriginalEntryPointAddress != hook.TrampolineAddress || hook.HookEntryPointAddress == new IntPtr(unchecked((long)callback)))
                throw new InvalidOperationException("Demand intermediary/trampoline identity changed.");
            var decoder = Audio.SoundBridgeCode.Open(hook.HookEntryPointAddress);
            Audio.SoundBridgeCode.ValidateGuard(decoder, demand, unchecked((ulong)hook.TrampolineAddress.ToInt64()));
            var a = decoder.Decode(); var b = decoder.Decode();
            if (a.Mnemonic != Mnemonic.Mov || a.Op0Register != Register.RAX || a.Immediate64 != callback ||
                b.Mnemonic != Mnemonic.Jmp || b.Op0Register != Register.RAX)
                throw new InvalidOperationException("Demand bridge ABI changed.");
        }
    }
}
