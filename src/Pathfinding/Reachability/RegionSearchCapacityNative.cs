using System;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks;
using SHCDESE.API.LowLevel;

namespace APIShared.Pathfinding
{
    internal sealed class RegionSearchCapacityNative
    {
        private const string Site = "Pathfinding.RegionSearchCapacity";
        private const string Hash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        private static RegionSearchCapacityNative instance;
        private readonly ulong image;
        private readonly HookHandle<X64InlineHook>[] handles = {
            new HookHandle<X64InlineHook>(), new HookHandle<X64InlineHook>()
        };
        private readonly NativeHookPublicationState publication = new NativeHookPublicationState();
        private readonly NativeInlineStubGroup group;

        private RegionSearchCapacityNative(IntPtr module)
        {
            image = unchecked((ulong)module.ToInt64());
            group = new NativeInlineStubGroup(Site, publication);
        }

        // LibraryLoaded owns the patch window, before the simulation starts. Static instance
        // and NativeHookPublication retain both stubs through startup cleanup and mission changes.
        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (instance != null) return;
            var candidate = new RegionSearchCapacityNative(context.ModuleHandle);
            instance = candidate;
            try
            {
                if (!string.Equals(hash, Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The native region-search layout is unaudited.");
                for (int i = 0; i < 2; i++)
                {
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, Rva(i), Bytes(i)))
                        throw new InvalidOperationException("Region-search admission boundary differs.");
                    candidate.Expected(i, candidate.image + NativeInlineStub.PreflightStubOffset);
                }
                candidate.group.Claim(new[] {
                    new NativeSiteSpan(Rva(0), RegionSearchCapacityAssembly.Length, NativeSiteMode.Exclusive),
                    new NativeSiteSpan(Rva(1), RegionSearchCapacityAssembly.Length, NativeSiteMode.Exclusive)
                });
                candidate.group.Begin(context.Region);
                for (int i = 0; i < 2; i++)
                {
                    int index = i;
                    candidate.group.Add(candidate.handles[i], candidate.image + (uint)Rva(i),
                        (a, original, back) => candidate.Generate(index, a, original, back), RegionSearchCapacityAssembly.Length);
                }
                var result = candidate.group.Commit("Region-search capacity hooks were not prepared.");
                candidate.Verify(false);
                candidate.group.Publish(result, candidate, () => candidate.Verify(true));
                NativeApiLog.Info(log, "Region-search capacity protection published: reference-rva=E2741/E3066; native admission and small queries retained.");
            }
            catch (Exception error)
            {
                candidate.group.RollbackUnpublished(null);
                NativeApiLog.Error(log, "Region-search capacity protection unavailable: " + error);
            }
        }

        private static int Rva(int index) => index == 0 ? RegionSearchCapacityAssembly.MainRva : RegionSearchCapacityAssembly.GroundRva;
        private static byte[] Bytes(int index) => index == 0 ? RegionSearchCapacityAssembly.MainBytes : RegionSearchCapacityAssembly.GroundBytes;
        private void Generate(int index, Assembler a, ReadOnlySpan<Instruction> original, ulong back) =>
            RegionSearchCapacityAssembly.Emit(a, original, back, image, index == 0);
        private byte[] Expected(int index, ulong address) => NativeInlineStub.ExpectedStub(image + (uint)Rva(index),
            Bytes(index), RegionSearchCapacityAssembly.Length, (a, original, back) => Generate(index, a, original, back),
            address, "Region-search instruction boundary differs.");
        private void Verify(bool installed)
        {
            for (int i = 0; i < 2; i++)
            {
                int index = i;
                NativeInlineStub.Verify(handles[i], image + (uint)Rva(i), RegionSearchCapacityAssembly.Length,
                    installed, address => Expected(index, address), check => "Region-search capacity hook differs: " + check);
            }
        }
    }
}
