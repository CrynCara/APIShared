using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.NativeSites;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Extensions;
using RedBird.X64.Hooks;
using SHCDESE.API.LowLevel;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Units
{
    /// <summary>A process-lifetime request to allow rally flag placement when only the placement
    /// reachability check fails. Other placement checks and the recruit's actual movement rules apply.</summary>
    public sealed class RallyPlacementRegistration
    {
        internal bool Enabled;

        internal RallyPlacementRegistration() { }

        /// <summary>Changes this owner's demand. The relaxation is active while at least one request
        /// is enabled. Gameplay mods must synchronize this choice across multiplayer peers.</summary>
        public void SetEnabled(bool enabled) => RallyPointPlacement.SetEnabled(this, enabled);
    }

    /// <summary>Shared native ownership of the rally flag placement reachability decision.</summary>
    public static class RallyPointPlacement
    {
        private const string Site = "Units.RallyPointPlacement";
        private static readonly object Gate = new object();
        private static readonly Dictionary<(string Owner, string Id), RallyPlacementRegistration> Registrations =
            new Dictionary<(string, string), RallyPlacementRegistration>();
        private static CrusaderLibraryLoadContext supportedContext;
        private static PlacementPatch patch;
        private static string unavailable;

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash)
        {
            if (string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                supportedContext = context;
        }

        /// <summary>Registers a disabled participant during native LibraryLoaded on Unity. The audited
        /// patch group stays installed for the life of the process and is enabled logically.</summary>
        public static bool TryRegister(string ownerGuid, string registrationId,
            out RallyPlacementRegistration registration, out string reason)
        {
            registration = null;
            if (string.IsNullOrWhiteSpace(ownerGuid) || string.IsNullOrWhiteSpace(registrationId))
            { reason = "An owner and registration ID are required."; return false; }
            if (!UnityMainThreadDispatch.IsMainThread || !NativeStartupPatchWindow.IsOpen)
            { reason = "Register during native LibraryLoaded on Unity."; return false; }
            lock (Gate)
            {
                if (supportedContext == null)
                { reason = "The native rally placement layout is unaudited."; return false; }
                if (Registrations.ContainsKey((ownerGuid, registrationId)))
                { reason = "A rally placement participant already uses this owner and ID."; return false; }
                if (patch == null && unavailable == null)
                {
                    var candidate = new PlacementPatch(supportedContext.ModuleHandle);
                    try { candidate.Publish(supportedContext); patch = candidate; }
                    catch (Exception error) { unavailable = error.Message; }
                }
                if (patch == null) { reason = unavailable; return false; }
                registration = new RallyPlacementRegistration();
                Registrations.Add((ownerGuid, registrationId), registration);
                reason = null;
                return true;
            }
        }

        internal static void SetEnabled(RallyPlacementRegistration registration, bool enabled)
        {
            lock (Gate)
            {
                if (registration.Enabled == enabled) return;
                registration.Enabled = enabled;
                bool wanted = false;
                foreach (var item in Registrations.Values) wanted |= item.Enabled;
                patch.SetEnabled(wanted);
            }
        }

        private sealed class PlacementPatch
        {
            private readonly struct Span
            {
                internal Span(int rva, string bytes, int skip = 0)
                { Rva = rva; Bytes = NativeInlineStub.Hex(bytes); Skip = skip; }
                internal readonly int Rva, Skip;
                internal readonly byte[] Bytes;
            }

            // Preview keeps its normal output status. Each placement path omits only its
            // unreachable-target branch to 0x91FEB. All other displaced instructions replay.
            private static readonly Span[] Spans = {
                new Span(0x912AF, "BB0D0000000F44D8895C2430448D42B5", 1),
                new Span(0x929D5, "0F8410F6FFFF8B057BAA010605B4FEFFFF"),
                new Span(0x928E2, "0F8403F7FFFF8B056EAB010605A2FEFFFF"),
                new Span(0x926FC, "0F84E9F8FFFF8B0554AD010605A5FEFFFF"),
                new Span(0x912E2, "0F84030D0000C7053A0063081E000000"),
                new Span(0x913D1, "0F84140C00008B05C3C0010689054DFF6208"),
                new Span(0x927EF, "0F84F6F7FFFF8B0561AC010605ABFEFFFF")
            };

            private readonly ulong image;
            private readonly NativeHookPublicationState publication = new NativeHookPublicationState();
            private readonly NativeInlineStubGroup group;
            private readonly HookHandle<X64InlineHook>[] handles = new HookHandle<X64InlineHook>[Spans.Length];
            private IntPtr demand;

            internal PlacementPatch(IntPtr module)
            {
                image = unchecked((ulong)module.ToInt64());
                group = new NativeInlineStubGroup(Site, publication);
            }

            internal void Publish(CrusaderLibraryLoadContext context)
            {
                try
                {
                    var sites = new NativeSiteSpan[Spans.Length];
                    for (int i = 0; i < Spans.Length; i++)
                    {
                        Span span = Spans[i];
                        if (!NativeInlineStub.SnapshotMatches(context.Memory, span.Rva, span.Bytes))
                            throw new InvalidOperationException("The rally placement snapshot differs at RVA " + span.Rva.ToString("X"));
                        var target = IntPtr.Add(context.ModuleHandle, span.Rva);
                        NativeForeignPatchGuard.RequireUnpatched(image + (uint)span.Rva, span.Bytes.Length, Site, Site);
                        NativeIndirectEntry.VerifyBytes(target, span.Bytes);
                        sites[i] = new NativeSiteSpan(span.Rva, span.Bytes.Length, NativeSiteMode.Exclusive);
                    }
                    group.Claim(sites);
                    demand = Marshal.AllocHGlobal(sizeof(int));
                    Marshal.WriteInt32(demand, 0);
                    group.Begin(context.Region);
                    for (int i = 0; i < Spans.Length; i++)
                    {
                        int index = i;
                        Span span = Spans[i];
                        Expected(index, image + NativeInlineStub.PreflightStubOffset);
                        handles[i] = new HookHandle<X64InlineHook>();
                        group.Add(handles[i], image + (uint)span.Rva,
                            (asm, original, back) => Generate(index, asm, original), span.Bytes.Length);
                    }
                    var result = group.Commit("The rally placement patches were not prepared.");
                    Verify(false);
                    group.Publish(result, this, () => Verify(true));
                    foreach (Span span in Spans)
                        NativeForeignPatchGuard.Watch(image + (uint)span.Rva, span.Bytes.Length, Site, Site);
                }
                catch
                {
                    group.RollbackUnpublished(() =>
                    {
                        if (demand != IntPtr.Zero) Marshal.FreeHGlobal(demand);
                        demand = IntPtr.Zero;
                    });
                    throw;
                }
            }

            internal void SetEnabled(bool enabled) => Marshal.WriteInt32(demand, enabled ? 1 : 0);

            private void Generate(int index, Assembler asm, ReadOnlySpan<Instruction> original) =>
                EmitConditionalSkip(asm, original, unchecked((ulong)demand.ToInt64()), Spans[index].Skip, 1, "RallyPlacement" + index);

            private byte[] Expected(int index, ulong address)
            {
                Span span = Spans[index];
                return NativeInlineStub.ExpectedStub(image + (uint)span.Rva, span.Bytes, span.Bytes.Length,
                    (asm, original, back) => Generate(index, asm, original), address,
                    "Rally placement instruction boundary differs.");
            }

            private void Verify(bool installed)
            {
                for (int i = 0; i < Spans.Length; i++)
                {
                    int index = i;
                    Span span = Spans[i];
                    NativeInlineStub.Verify(handles[i], image + (uint)span.Rva, span.Bytes.Length, installed,
                        address => Expected(index, address), check => "Rally placement hook differs: " + check);
                }
            }
        }

        private static void EmitConditionalSkip(
            Assembler assembler,
            ReadOnlySpan<Instruction> overwrittenInstructions,
            ulong enabledFlagAddress,
            int skippedInstructionIndex,
            int skippedInstructionCount,
            string label)
        {
            if (skippedInstructionIndex < 0 || skippedInstructionCount <= 0 ||
                skippedInstructionIndex > overwrittenInstructions.Length - skippedInstructionCount ||
                overwrittenInstructions.Length == skippedInstructionCount)
            {
                throw new InvalidOperationException(
                    $"Permanent native skip hook '{label}' has an invalid instruction skip range.");
            }

            Instruction[] enabledReplay = overwrittenInstructions.CloneInstructionsWithoutIP();
            Label vanilla = assembler.CreateLabel(label + "Vanilla");
            Label done = assembler.CreateLabel(label + "Done");

            assembler.pushfq();
            assembler.push(rax);
            assembler.mov(rax, enabledFlagAddress);
            assembler.cmp(__dword_ptr[rax], 0);
            assembler.je(vanilla);
            assembler.pop(rax);
            assembler.popfq();
            int skippedInstructionEnd = skippedInstructionIndex + skippedInstructionCount;
            for (int index = 0; index < enabledReplay.Length; index++)
                if (index < skippedInstructionIndex || index >= skippedInstructionEnd)
                    assembler.AddInstruction(enabledReplay[index]);
            assembler.jmp(done);

            assembler.Label(ref vanilla);
            assembler.pop(rax);
            assembler.popfq();
            foreach (Instruction instruction in overwrittenInstructions)
                assembler.AddInstruction(instruction);

            assembler.Label(ref done);
            assembler.nop();
        }

    }
}
