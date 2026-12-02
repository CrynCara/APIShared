using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using Iced.Intel;
using Mono.Cecil;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks;
using SHCDESE.API.LowLevel;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Units.AiMilitary.Native
{
    internal static unsafe class MeleeAttackPointNative
    {
        private const string SiteName = "Units.MeleeAttackPoint";
        internal const int SiteRva = 0x11FFA7, SpanLength = 17, ContextRva = 0x60AD660;
        internal static readonly byte[] ExpectedBytes = NativeInlineStub.Hex("E8E43000003935F689FA050F84681B0000");
        private static readonly NativeHookPublicationState publication = new NativeHookPublicationState();
        private static readonly HookHandle<X64InlineHook> handle = new HookHandle<X64InlineHook>();
        private static readonly ObserverDelegate observer = Observe;
        private static CrusaderLibraryLoadContext context;
        private static ManualLogSource log;
        private static IntPtr demand;
        private static string initializationFailure;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void ObserverDelegate(int tribeId, int buildingId, IntPtr pathContext);

        internal static void Configure(CrusaderLibraryLoadContext load, string hash, ManualLogSource logger)
        {
            log = logger;
            if (hash == ApiSharedRuntime.SupportedHash) context = load;
        }

        internal static bool TryInstall(out string reason)
        {
            reason = string.Empty;
            if (publication.IsReady) return true;
            if (initializationFailure != null) { reason = initializationFailure; return false; }
            if (context == null || !Orders.AiMilitaryOrderBroker.IsReady)
            { reason = "The audited melee search image or effective native order broker is unavailable."; return false; }

            var group = new NativeInlineStubGroup(SiteName, publication);
            try
            {
                ulong module = unchecked((ulong)context.ModuleHandle.ToInt64());
                if (!NativeInlineStub.SnapshotMatches(context.Memory, SiteRva, ExpectedBytes))
                    throw new InvalidOperationException("The audited melee search span at RVA 0x11FFA7 differs from the load-time bytes.");
                byte[] live = NativeInlineStub.ReadLive(context.ModuleHandle, SiteRva, SpanLength);
                if (!live.AsSpan().SequenceEqual(ExpectedBytes))
                    throw new InvalidOperationException("Melee search RVA 0x11FFA7 is already modified. Expected " +
                        BitConverter.ToString(ExpectedBytes) + ", found " + BitConverter.ToString(live) + ".");
                string legacy = FindLegacyRaidObserver();
                if (legacy != null)
                {
                    // The selected assembly can still be unknown to an earlier consumer.
                    reason = "A BugfixesAndQoL assembly with the legacy raid search hook is present at " + legacy + ".";
                    return false;
                }

                demand = Marshal.AllocHGlobal(sizeof(int));
                Marshal.WriteInt32(demand, 0);
                ulong demandAddress = unchecked((ulong)demand.ToInt64());
                ulong callback = unchecked((ulong)Marshal.GetFunctionPointerForDelegate(observer).ToInt64());
                ulong entry = module + SiteRva;
                void Generate(Assembler asm, ReadOnlySpan<Instruction> original, ulong continuation)
                {
                    ValidateOriginal(original, module, continuation);
                    Emit(asm, original, callback, module + ContextRva, demandAddress);
                }
                byte[] ExpectedStub(ulong stub) => NativeInlineStub.ExpectedStub(entry, ExpectedBytes, SpanLength,
                    Generate, stub, "Invalid melee search instruction span.");
                void Verify(bool installed) => NativeInlineStub.Verify(handle, entry, SpanLength, installed,
                    ExpectedStub, error => "Invalid melee search hook: " + error);

                ExpectedStub(module + NativeInlineStub.PreflightStubOffset);
                group.Claim(new[] { new NativeSiteSpan(SiteRva, SpanLength, NativeSiteMode.Exclusive) });
                group.Begin(context.Region);
                group.Add(handle, entry, Generate, SpanLength);
                var result = group.Commit("Incomplete melee search hook preparation.");
                Verify(false);
                group.Publish(result, typeof(MeleeAttackPointNative), () => Verify(true));
                NativeApiLog.Info(log, "Melee attack point observer reference-rva: 0x11FFA7..0x11FFB8.");
                return true;
            }
            catch (Exception error)
            {
                try { group.RollbackUnpublished(() => {
                    if (demand != IntPtr.Zero) Marshal.FreeHGlobal(demand);
                    demand = IntPtr.Zero;
                }); }
                catch (Exception rollback) { Report("rollback", rollback); }
                initializationFailure = reason = error.Message;
                Report("install", error);
                return false;
            }
        }

        private static string FindLegacyRaidObserver()
        {
            const string guid = "BugfixesAndQoL_Serp";
            // Selection is published before Awake. Older copies skipped by the
            // chainloader cannot own the site once the selected DLL is known.
            if (Chainloader.PluginInfos.TryGetValue(guid, out var selected) &&
                !string.IsNullOrEmpty(selected.Location))
                return HasLegacyRaidObserver(selected.Location, guid) ? selected.Location : null;

            // Earlier plugins can register before BugfixesAndQoL has entered Awake.
            // At that point the on-disk footprint is a conservative ownership check.
            foreach (string path in Directory.EnumerateFiles(Paths.PluginPath, "*.dll", SearchOption.AllDirectories))
                if (HasLegacyRaidObserver(path, guid)) return path;
            return null;
        }

        private static bool HasLegacyRaidObserver(string path, string guid)
        {
            try
            {
                if (!string.Equals(System.Reflection.AssemblyName.GetAssemblyName(path).Name,
                    "BugfixesAndQoL", StringComparison.OrdinalIgnoreCase)) return false;
                using (var assembly = AssemblyDefinition.ReadAssembly(path))
                {
                    var plugin = assembly.MainModule.GetType("BugfixesAndQoL.BugfixesAndQoLPlugin");
                    if (plugin == null || assembly.MainModule.GetType("BugfixesAndQoL.RaidSearchObserver") == null) return false;
                    foreach (var attribute in plugin.CustomAttributes)
                        if (attribute.AttributeType.FullName == typeof(BepInPlugin).FullName &&
                            attribute.ConstructorArguments.Count != 0 &&
                            Equals(attribute.ConstructorArguments[0].Value, guid))
                            return true;
                }
            }
            catch (BadImageFormatException) { }
            return false;
        }

        internal static void Enter() => Interlocked.Increment(ref *(int*)demand);
        internal static void Exit() => Interlocked.Decrement(ref *(int*)demand);

        private static void Observe(int tribeId, int buildingId, IntPtr pathContext)
        {
            try { Orders.MeleeAttackPointCapture.Observe(tribeId, buildingId, pathContext); }
            catch (Exception error) { Report("observe", error); }
        }

        internal static void Report(string stage, Exception error)
        {
            try
            {
                RuntimeHealth.Failure(log, "melee-attack-point/" + stage, true,
                    "Melee attack point observation failed: " + error);
            }
            catch { }
        }

        internal static void ValidateOriginal(ReadOnlySpan<Instruction> original, ulong module, ulong continuation)
        {
            if (continuation != module + SiteRva + SpanLength || original.Length != 3 ||
                original[0].Code != Code.Call_rel32_64 || original[0].NearBranch64 != module + 0x123090 ||
                original[1].Mnemonic != Mnemonic.Cmp || original[1].MemoryDisplacement64 != module + 0x60C89A8 ||
                original[1].Op1Register != Register.ESI || original[2].Mnemonic != Mnemonic.Je ||
                original[2].NearBranch64 != module + 0x121B20)
                throw new InvalidOperationException("Consumer call/first-field gate relocation contract changed.");
        }

        internal static void Emit(Assembler asm, ReadOnlySpan<Instruction> original, ulong callback, ulong context, ulong demand)
        {
            // Native RSP is aligned at the three-argument Win64 consumer call.
            // Execute the live filter (including other mods) once at the original RSP.
            asm.AddInstruction(original[0]);
            var decision = asm.CreateLabel();
            asm.push(rax);
            asm.mov(rax, demand);
            asm.cmp(__dword_ptr[rax], 0);
            asm.pop(rax);
            asm.je(decision);
            // LEA preserves flags. All volatile GPRs and XMM0..5 are saved;
            // Win64 callees preserve nonvolatile GPRs and XMM6..15.
            asm.lea(rsp, __qword_ptr[rsp - 0xD0]);
            asm.mov(__qword_ptr[rsp + 0x20], rax);
            asm.mov(__qword_ptr[rsp + 0x28], rcx); asm.mov(__qword_ptr[rsp + 0x30], rdx);
            asm.mov(__qword_ptr[rsp + 0x38], r8); asm.mov(__qword_ptr[rsp + 0x40], r9);
            asm.mov(__qword_ptr[rsp + 0x48], r10); asm.mov(__qword_ptr[rsp + 0x50], r11);
            asm.movdqu(__xmmword_ptr[rsp + 0x60], xmm0); asm.movdqu(__xmmword_ptr[rsp + 0x70], xmm1);
            asm.movdqu(__xmmword_ptr[rsp + 0x80], xmm2); asm.movdqu(__xmmword_ptr[rsp + 0x90], xmm3);
            asm.movdqu(__xmmword_ptr[rsp + 0xA0], xmm4); asm.movdqu(__xmmword_ptr[rsp + 0xB0], xmm5);
            asm.pushfq(); asm.pop(rax); asm.mov(__qword_ptr[rsp + 0xC0], rax);
            asm.mov(ecx, edi); asm.mov(edx, r14d); asm.mov(r8, context);
            asm.mov(rax, callback); asm.call(rax);
            asm.movdqu(xmm0, __xmmword_ptr[rsp + 0x60]); asm.movdqu(xmm1, __xmmword_ptr[rsp + 0x70]);
            asm.movdqu(xmm2, __xmmword_ptr[rsp + 0x80]); asm.movdqu(xmm3, __xmmword_ptr[rsp + 0x90]);
            asm.movdqu(xmm4, __xmmword_ptr[rsp + 0xA0]); asm.movdqu(xmm5, __xmmword_ptr[rsp + 0xB0]);
            asm.push(__qword_ptr[rsp + 0xC0]); asm.popfq();
            asm.mov(rax, __qword_ptr[rsp + 0x20]); asm.mov(rcx, __qword_ptr[rsp + 0x28]);
            asm.mov(rdx, __qword_ptr[rsp + 0x30]); asm.mov(r8, __qword_ptr[rsp + 0x38]);
            asm.mov(r9, __qword_ptr[rsp + 0x40]); asm.mov(r10, __qword_ptr[rsp + 0x48]);
            asm.mov(r11, __qword_ptr[rsp + 0x50]); asm.lea(rsp, __qword_ptr[rsp + 0xD0]);
            // CMP recomputes flags for JE; no ContextHook flag-wrapper is used.
            asm.Label(ref decision);
            asm.AddInstruction(original[1]); asm.AddInstruction(original[2]);
        }

    }
}
