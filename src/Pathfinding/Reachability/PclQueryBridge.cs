using System;
using System.Runtime.InteropServices;
using APIShared.Audio;
using Iced.Intel;
using RedBird.Abstractions.Hooks;
using RedBird.Backends.NativeX64;
using RedBird.X64.Assembly;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Pathfinding
{
    // Both paths tail-jump with the entry stack intact. The active path uses the unused
    // high halves of the native EDX and R8D arguments to carry the caller's return address.
    // This creates no extra call frame that would require a Win64 unwind table entry.
    internal sealed class PclQueryBridge : INativeDemandBridge
    {
        private readonly ulong callback, demand, unitQueryReturn;

        internal PclQueryBridge(PclReachabilityNative.AttributedCall value, IntPtr demand, ulong unitQueryReturn = 0)
        {
            if (demand == IntPtr.Zero) throw new ArgumentException("A native demand byte is required.", nameof(demand));
            callback = unchecked((ulong)Marshal.GetFunctionPointerForDelegate(value).ToInt64());
            this.demand = unchecked((ulong)demand.ToInt64());
            this.unitQueryReturn = unitQueryReturn;
        }

        public DetourIntermediaryStubs Create(in DetourIntermediaryContext context)
        {
            if (context.Architecture != DetourArchitecture.X64 || context.TrampolineAddress == IntPtr.Zero)
                throw new InvalidOperationException("PCL reachability requires Win64.");
            ulong trampoline = unchecked((ulong)context.TrampolineAddress.ToInt64());
            var entry = ExecutableFunction.Create(asm =>
            {
                var active = SoundBridgeCode.EmitGuard(asm, demand, trampoline);
                asm.Label(ref active);
                // Demand 2 admits actor provenance for the separately audited native callers.
                // All other callers send actor zero or are rejected by the managed return witness.
                var groupActor = asm.CreateLabel();
                var packActor = asm.CreateLabel();
                var packReturn = asm.CreateLabel();
                asm.mov(r9d, r9d);
                asm.cmp(__byte_ptr[rax], 2);
                asm.jne(packReturn);
                asm.mov(r10, unitQueryReturn);
                asm.cmp(__qword_ptr[rsp], r10);
                asm.jne(groupActor);
                asm.mov(r11d, esi);
                asm.jmp(packActor);
                asm.Label(ref groupActor);
                asm.mov(r11d, r15d);
                asm.Label(ref packActor);
                asm.shl(r11, 32);
                asm.or(r9, r11);
                asm.Label(ref packReturn);
                EmitReturnPack(asm, callback);
            });
            return new DetourIntermediaryStubs(entry.EntryPoint, context.TrampolineAddress, entry);
        }

        public void Validate<T>(NativeDetour<T> hook) where T : Delegate
        {
            if (hook.OriginalEntryPointAddress != hook.TrampolineAddress ||
                hook.HookEntryPointAddress == new IntPtr(unchecked((long)callback)))
                throw new InvalidOperationException("PCL intermediary/trampoline identity changed.");
            var decoder = SoundBridgeCode.Open(hook.HookEntryPointAddress);
            SoundBridgeCode.ValidateGuard(decoder, demand, unchecked((ulong)hook.TrampolineAddress.ToInt64()));
            ValidateActorPack(decoder);
            ValidateReturnPack(decoder, callback);
        }

        internal static void EmitReturnPack(Assembler asm, ulong callback)
        {
            asm.mov(edx, edx);
            asm.mov(r8d, r8d);
            asm.mov(eax, __dword_ptr[rsp]);
            asm.shl(rax, 32);
            asm.or(rdx, rax);
            asm.mov(eax, __dword_ptr[rsp + 4]);
            asm.shl(rax, 32);
            asm.or(r8, rax);
            asm.mov(rax, callback);
            asm.jmp(rax);
        }

        internal static void ValidateReturnPack(Decoder decoder, ulong callback)
        {
            var clearPlayer = decoder.Decode();
            var clearFirst = decoder.Decode();
            var loadLow = decoder.Decode();
            var shiftLow = decoder.Decode();
            var packPlayer = decoder.Decode();
            var loadHigh = decoder.Decode();
            var shiftHigh = decoder.Decode();
            var packFirst = decoder.Decode();
            var loadCallback = decoder.Decode();
            var jump = decoder.Decode();
            if (!Registers(clearPlayer, Mnemonic.Mov, Register.EDX, Register.EDX) ||
                !Registers(clearFirst, Mnemonic.Mov, Register.R8D, Register.R8D) ||
                !StackLoad(loadLow, 0) || !StackLoad(loadHigh, 4) ||
                !Shift(shiftLow) || !Shift(shiftHigh) ||
                !Registers(packPlayer, Mnemonic.Or, Register.RDX, Register.RAX) ||
                !Registers(packFirst, Mnemonic.Or, Register.R8, Register.RAX) ||
                loadCallback.Mnemonic != Mnemonic.Mov || loadCallback.Op0Register != Register.RAX ||
                loadCallback.Immediate64 != callback || jump.Mnemonic != Mnemonic.Jmp || jump.Op0Register != Register.RAX)
                throw new InvalidOperationException("PCL reachability bridge ABI changed.");
        }

        private void ValidateActorPack(Decoder decoder)
        {
            var clear = decoder.Decode();
            var demandTest = decoder.Decode();
            var noActor = decoder.Decode();
            var loadReturn = decoder.Decode();
            var compareReturn = decoder.Decode();
            var differentCaller = decoder.Decode();
            var unit = decoder.Decode();
            var unitDone = decoder.Decode();
            var group = decoder.Decode();
            var shift = decoder.Decode();
            var merge = decoder.Decode();
            if (!Registers(clear, Mnemonic.Mov, Register.R9D, Register.R9D) ||
                demandTest.Mnemonic != Mnemonic.Cmp || demandTest.MemoryBase != Register.RAX ||
                demandTest.MemoryIndex != Register.None || demandTest.MemoryDisplacement64 != 0 ||
                demandTest.MemorySize != MemorySize.UInt8 || demandTest.Immediate8 != 2 ||
                noActor.Mnemonic != Mnemonic.Jne || noActor.NearBranchTarget != merge.NextIP ||
                loadReturn.Mnemonic != Mnemonic.Mov || loadReturn.Op0Register != Register.R10 ||
                loadReturn.Immediate64 != unitQueryReturn ||
                compareReturn.Mnemonic != Mnemonic.Cmp || compareReturn.MemoryBase != Register.RSP ||
                compareReturn.MemoryIndex != Register.None || compareReturn.MemoryDisplacement64 != 0 ||
                compareReturn.MemorySize != MemorySize.UInt64 || compareReturn.Op1Register != Register.R10 ||
                differentCaller.Mnemonic != Mnemonic.Jne || differentCaller.NearBranchTarget != group.IP ||
                !Registers(unit, Mnemonic.Mov, Register.R11D, Register.ESI) ||
                unitDone.Mnemonic != Mnemonic.Jmp || unitDone.NearBranchTarget != shift.IP ||
                !Registers(group, Mnemonic.Mov, Register.R11D, Register.R15D) ||
                shift.Mnemonic != Mnemonic.Shl || shift.Op0Register != Register.R11 || shift.Immediate8 != 32 ||
                !Registers(merge, Mnemonic.Or, Register.R9, Register.R11))
                throw new InvalidOperationException("PCL reachability actor provenance ABI changed.");
        }

        private static bool StackLoad(Instruction instruction, ulong offset)
            => instruction.Mnemonic == Mnemonic.Mov && instruction.MemoryBase == Register.RSP &&
               instruction.MemoryIndex == Register.None && instruction.MemoryDisplacement64 == offset &&
               instruction.MemorySize == MemorySize.UInt32 && instruction.Op0Register == Register.EAX &&
               instruction.Op1Kind == OpKind.Memory;

        private static bool Shift(Instruction instruction)
            => instruction.Mnemonic == Mnemonic.Shl && instruction.Op0Register == Register.RAX &&
               instruction.Op1Kind == OpKind.Immediate8 && instruction.Immediate8 == 32;

        private static bool Registers(Instruction instruction, Mnemonic opcode, Register target, Register source)
            => instruction.Mnemonic == opcode && instruction.Op0Kind == OpKind.Register && instruction.Op0Register == target &&
               instruction.Op1Kind == OpKind.Register && instruction.Op1Register == source;
    }
}
