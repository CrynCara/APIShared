using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared;
using APIShared.Internal;
using APIShared.Units;
using Iced.Intel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Assembly;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass]
    public sealed class UnitVariantPathTests
    {
        private const ulong Module = 0x7FF600000000;
        private static readonly int[] LargeSurfaceTypes = { 28, 29, 39, 40, 58, 59, 60, 74, 77, 78, 83 };

        [TestMethod]
        public void PathfindingTypeIsValidatedAndCountsAsAValue()
        {
            Assert.IsFalse(new UnitVariantValues { PathfindingAs = 0 }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { PathfindingAs = UnitVariantValues.PathfindingTypeCount }.Validate(out _));
            var row = new UnitVariantValues { PathfindingAs = 24 };
            Assert.IsTrue(row.Validate(out _));
            Assert.IsFalse(row.IsEmpty);
            Assert.AreEqual(24, row.Copy().PathfindingAs);
        }

        [TestMethod]
        public void EncodingMarksSurfaceClassChanges()
        {
            var restricted = new bool[UnitVariantPathNative.Types];
            foreach (int type in LargeSurfaceTypes) restricted[type] = true;
            // Spearman rules for a heavy camel: may enter walls (surface class changes to unrestricted).
            Assert.AreEqual(25 | UnitVariantPathNative.SurfaceDiffers, UnitVariantPathNative.Encode(24, 83, restricted));
            // Heavy-camel rules for a spearman: restricted surface.
            Assert.AreEqual(84 | UnitVariantPathNative.SurfaceDiffers | UnitVariantPathNative.SurfaceRestricted,
                UnitVariantPathNative.Encode(83, 24, restricted));
            // Archer rules for a pikeman: same surface class, the native check (and the Extender's bypass) stays.
            Assert.AreEqual(23, UnitVariantPathNative.Encode(22, 25, restricted));
            Assert.AreEqual(84 | UnitVariantPathNative.SurfaceRestricted, UnitVariantPathNative.Encode(83, 39, restricted));
            Assert.AreEqual(0, UnitVariantPathNative.Encode(0, 24, restricted));
            Assert.AreEqual(0, UnitVariantPathNative.Encode(89, 24, restricted));
        }

        // The audited load image: every span, its context, the surface switch and the flight init match the installed
        // CrusaderDE.dll (hash-checked); production repeats these checks at startup and refuses to install otherwise.
        [TestMethod]
        public void InstalledImageMatchesTheAuditedSpans()
        {
            string path = Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll");
            byte[] file = File.ReadAllBytes(path);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                Assert.AreEqual(ApiSharedRuntime.SupportedHash, BitConverter.ToString(sha.ComputeHash(file)).Replace("-", ""));
            byte[] image = MapImage(file);
            foreach (var site in UnitVariantPathNative.Sites())
                Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, site.Rva, site.Bytes), "RVA 0x" + site.Rva.ToString("X"));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, UnitVariantPathNative.PermissionRva + UnitVariantPathNative.PermissionLength,
                UnitVariantPathNative.PermissionTail));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, UnitVariantPathNative.MoveProfileRva - UnitVariantPathNative.MoveProfileContext.Length,
                UnitVariantPathNative.MoveProfileContext));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, UnitVariantPathNative.SearchProfileRva - UnitVariantPathNative.SearchProfileContext.Length,
                UnitVariantPathNative.SearchProfileContext));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, 0x198ED6, UnitVariantPathNative.EndAttackProfileContext));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, UnitVariantPathNative.EndAttackProfileRva - UnitVariantPathNative.EndAttackTypeLoad.Length,
                UnitVariantPathNative.EndAttackTypeLoad));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, UnitVariantPathNative.SurfaceRva, UnitVariantPathNative.SurfaceEntry));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, UnitVariantPathNative.SurfaceRestrictedRva, UnitVariantPathNative.SurfaceBody));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, UnitVariantRangeNative.FlightInitRva, UnitVariantRangeNative.FlightInit));
            Assert.IsTrue(NativeInlineStub.SnapshotMatches(image, UnitVariantRangeNative.FlightRva, UnitVariantRangeNative.FlightBytes));
            bool[] restricted = UnitVariantPathNative.RestrictedSurfaceTypes(image);
            CollectionAssert.AreEqual(LargeSurfaceTypes, Enumerable.Range(0, restricted.Length).Where(t => restricted[t]).ToArray());
            // Ladder modes (copied to r_PathConnectionMode at type initialisation): archer, spearman, maceman and type 82.
            var ladder = Enumerable.Range(0, UnitVariantPathNative.Types)
                .Where(t => BitConverter.ToInt32(image, UnitVariantPathNative.LadderModeRva + t * 4) != 0).ToArray();
            CollectionAssert.AreEqual(new[] { 22, 24, 26, 82 }, ladder);
        }

        [TestMethod]
        public void SurfaceSwitchChangesAreRefused()
        {
            var image = new byte[UnitVariantPathNative.SurfaceSwitchRva + 8 + UnitVariantPathNative.SurfaceSwitchCount];
            BitConverter.GetBytes(UnitVariantPathNative.SurfaceRestrictedRva).CopyTo(image, UnitVariantPathNative.SurfaceSwitchRva);
            BitConverter.GetBytes(UnitVariantPathNative.SurfaceRestrictedRva + 0x7C).CopyTo(image, UnitVariantPathNative.SurfaceSwitchRva + 4);
            for (int i = 0; i < UnitVariantPathNative.SurfaceSwitchCount; i++) image[UnitVariantPathNative.SurfaceSwitchRva + 8 + i] = 1;
            image[UnitVariantPathNative.SurfaceSwitchRva + 8 + (83 - UnitVariantPathNative.SurfaceSwitchFirst)] = 0;
            bool[] restricted = UnitVariantPathNative.RestrictedSurfaceTypes(image);
            Assert.IsTrue(restricted[83]); Assert.IsFalse(restricted[24]); Assert.IsFalse(restricted[1]);
            image[UnitVariantPathNative.SurfaceSwitchRva + 8] = 2;
            Assert.ThrowsExactly<InvalidOperationException>(() => UnitVariantPathNative.RestrictedSurfaceTypes(image));
            image[UnitVariantPathNative.SurfaceSwitchRva + 8] = 1;
            image[UnitVariantPathNative.SurfaceSwitchRva] ^= 1;
            Assert.ThrowsExactly<InvalidOperationException>(() => UnitVariantPathNative.RestrictedSurfaceTypes(image));
        }

        [TestMethod]
        public void StubsAssembleOverTheAuditedSpans()
        {
            var at = new UnitVariantPathNative.Addresses(Module, 0x2A0000000, 0x2B0000000);
            ulong stub = Module + NativeInlineStub.PreflightStubOffset;
            foreach (var site in UnitVariantPathNative.Sites())
            {
                byte[] code = NativeInlineStub.ExpectedStub(Module + (uint)site.Rva, site.Bytes, site.Length,
                    UnitVariantPathNative.Generator(site.Rva, at), stub, "span");
                Assert.IsTrue(code.Length > site.Length, "RVA 0x" + site.Rva.ToString("X"));
            }
            // The surface stub still calls the original entry (Extender detour) and enters the restricted branch directly.
            var surface = UnitVariantPathNative.Sites().Single(s => s.Rva == UnitVariantPathNative.SurfaceCallRva);
            var instructions = Decode(NativeInlineStub.ExpectedStub(Module + (uint)surface.Rva, surface.Bytes, surface.Length,
                UnitVariantPathNative.Generator(surface.Rva, at), stub, "span"), stub);
            Assert.IsTrue(instructions.Any(i => i.Mnemonic == Mnemonic.Call && i.IsCallNear && i.NearBranchTarget == Module + UnitVariantPathNative.SurfaceRva));
            Assert.IsTrue(instructions.Any(i => i.Mnemonic == Mnemonic.Mov && i.Op0Register == Register.RAX && i.Immediate64 == Module + UnitVariantPathNative.SurfaceRestrictedRva));
            int firstPush = Array.FindIndex(instructions, i => i.Mnemonic == Mnemonic.Push);
            Assert.AreEqual(-1, firstPush, "nothing may be pushed: argument five must keep its stack slot for the direct call");
            // End attack: the original cmp is followed only by flag-neutral instructions up to the original byte store.
            var end = UnitVariantPathNative.Sites().Single(s => s.Rva == UnitVariantPathNative.EndAttackProfileRva);
            var endCode = Decode(NativeInlineStub.ExpectedStub(Module + (uint)end.Rva, end.Bytes, end.Length,
                UnitVariantPathNative.Generator(end.Rva, at), stub, "span"), stub);
            int compare = Array.FindIndex(endCode, i => i.Mnemonic == Mnemonic.Cmp && i.MemoryDisplacement64 == (ulong)UnitVariantPathNative.ProfileRva);
            Assert.AreEqual(Mnemonic.Pop, endCode[compare + 1].Mnemonic);
            Assert.AreEqual(Mnemonic.Mov, endCode[compare + 2].Mnemonic);
            Assert.AreEqual(Mnemonic.Jmp, endCode[compare + 3].Mnemonic);
        }

        [TestMethod]
        public void ChangedSpansAreRefused()
        {
            var at = new UnitVariantPathNative.Addresses(Module, 0x2A0000000, 0x2B0000000);
            foreach (var site in UnitVariantPathNative.Sites())
            {
                byte[] changed = (byte[])site.Bytes.Clone();
                changed[0] = 0x90; changed[1] = 0x90; changed[2] = 0x90;
                Assert.ThrowsExactly<InvalidOperationException>(() => NativeInlineStub.ExpectedStub(Module + (uint)site.Rva, changed, site.Length,
                    UnitVariantPathNative.Generator(site.Rva, at), Module + NativeInlineStub.PreflightStubOffset, "span"), "RVA 0x" + site.Rva.ToString("X"));
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long TypeRead(IntPtr manager, int unitId, int connectionClass);

        // Runs the permission stub's own code (its three original instructions are register-relative) and the shared
        // profile override over fake units: only a slot with matching GlobalId and a table entry reads another type.
        [TestMethod]
        public unsafe void StubsSubstituteTheTypeOnlyForMatchingUnits()
        {
            const int slots = 16, variant = 5, other = 6;
            IntPtr units = Marshal.AllocHGlobal(slots * UnitVariantPathNative.UnitStride + 0x800);
            IntPtr memory = Marshal.AllocHGlobal(slots * UnitVariantSlotTable.EntrySize), counters = Marshal.AllocHGlobal(3 * 8);
            try
            {
                for (int i = 0; i < slots; i++) Marshal.WriteInt64(memory, i * 8, 0);
                for (int i = 0; i < 3; i++) Marshal.WriteInt64(counters, i * 8, 0);
                foreach (int unit in new[] { variant, other })
                {
                    Marshal.WriteInt16(units, unit * UnitVariantPathNative.UnitStride + 0x6E6, 83);
                    Marshal.WriteInt32(units, unit * UnitVariantPathNative.UnitStride + UnitVariantPathNative.RawGlobalId, 900 + unit);
                }
                var table = new UnitVariantSlotTable(memory, slots);
                table.Begin(); table.Set(variant, 905, UnitVariantPathNative.Encode(24, 83, new bool[UnitVariantPathNative.Types])); table.End();
                var at = new UnitVariantPathNative.Addresses(0, (ulong)memory.ToInt64(), (ulong)counters.ToInt64());
                var permission = NativeInlineStub.Decode(UnitVariantPathNative.PermissionBytes, UnitVariantPathNative.PermissionRva, "span");
                using (var code = ExecutableFunction.Create(a =>
                {
                    UnitVariantPathNative.GeneratePermission(a, permission, UnitVariantPathNative.PermissionRva + UnitVariantPathNative.PermissionLength, at);
                    a.ret();
                }))
                using (var profile = ExecutableFunction.Create(a =>
                {
                    // Move-order register shape: rsi = slot, rdi = unit; returns rax.
                    a.push(rsi); a.push(rdi);
                    a.movsxd(rsi, edx);
                    a.imul(rdi, rsi, UnitVariantPathNative.UnitStride); a.add(rdi, rcx);
                    a.movsx(rax, __word_ptr[rdi + 0x6E6]);
                    UnitVariantPathNative.GenerateTypeOverride(a, rsi, __dword_ptr[rdi + UnitVariantPathNative.RawGlobalId], rcx, r11, r11d,
                        at.Table, at.Counter(UnitVariantPathNative.ProfileCounter));
                    a.pop(rdi); a.pop(rsi); a.ret();
                }))
                {
                    var read = Marshal.GetDelegateForFunctionPointer<TypeRead>(code.EntryPoint);
                    var readProfile = Marshal.GetDelegateForFunctionPointer<TypeRead>(profile.EntryPoint);
                    foreach (var run in new[] { read, readProfile })
                    {
                        Assert.AreEqual(24L, run(units, variant, 1), "variant reads its pathfinding type");
                        Assert.AreEqual(83L, run(units, other, 1), "other units read their own type");
                    }
                    Assert.AreEqual(1L, Marshal.ReadInt64(counters, UnitVariantPathNative.PermissionCounter * 8));
                    Assert.AreEqual(1L, Marshal.ReadInt64(counters, UnitVariantPathNative.ProfileCounter * 8));
                    Marshal.WriteInt32(units, variant * UnitVariantPathNative.UnitStride + UnitVariantPathNative.RawGlobalId, 1234);
                    Assert.AreEqual(83L, read(units, variant, 1), "a reused slot keeps its native type");
                    Assert.AreEqual(83L, readProfile(units, variant, 1), "a reused slot keeps its native type");
                }
            }
            finally { Marshal.FreeHGlobal(units); Marshal.FreeHGlobal(memory); Marshal.FreeHGlobal(counters); }
        }

        private static Instruction[] Decode(byte[] code, ulong address)
        {
            var decoder = Decoder.Create(64, new ByteArrayCodeReader(code)); decoder.IP = address;
            var list = new System.Collections.Generic.List<Instruction>();
            while (decoder.IP < address + (ulong)code.Length) { decoder.Decode(out var instruction); list.Add(instruction); }
            return list.ToArray();
        }

        private static byte[] MapImage(byte[] file)
        {
            int pe = BitConverter.ToInt32(file, 0x3c), count = BitConverter.ToUInt16(file, pe + 6);
            int optional = pe + 24, table = optional + BitConverter.ToUInt16(file, pe + 20);
            var image = new byte[BitConverter.ToInt32(file, optional + 56)];
            Buffer.BlockCopy(file, 0, image, 0, Math.Min(BitConverter.ToInt32(file, optional + 60), file.Length));
            for (int i = 0; i < count; i++)
            {
                int h = table + i * 40, size = BitConverter.ToInt32(file, h + 16), raw = BitConverter.ToInt32(file, h + 20);
                if (size > 0) Buffer.BlockCopy(file, raw, image, BitConverter.ToInt32(file, h + 12), Math.Min(size, file.Length - raw));
            }
            return image;
        }
    }
}
