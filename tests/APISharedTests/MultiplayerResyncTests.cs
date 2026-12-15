using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using APIShared.Multiplayer;
using MessagePack;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.Abstractions.Hooks;
using RedBird.Backends.NativeX64;

namespace APISharedTests
{
    [TestClass, DoNotParallelize]
    public sealed class MultiplayerResyncTests
    {
        [TestMethod]
        public void FailedAdmissionDoesNotLeakCallbacksOrReserveIds()
        {
            var order = new List<string>();
            var registry = new MultiplayerResyncRegistry(null);
            bool Deny(out string reason) { reason = "capacity"; return false; }
            Assert.IsFalse(registry.TryBundle("m", "id", () => order.Add("wrong"), () => order.Add("wrong"),
                out _, 100, () => order.Add("wrong"), Deny));
            Assert.IsTrue(registry.TryBundle("m", "id", () => order.Add("suspend"), () => order.Add("resume"),
                out _, 100, () => order.Add("freeze"), null));
            Assert.IsTrue(registry.TryRegister("api", "world", () => order.Add("invalidate"), () => order.Add("bind"), out _, 0));
            registry.BeginWorld(1);
            registry.Start(0);
            registry.Complete(0);
            CollectionAssert.AreEqual(new[] { "freeze", "invalidate", "suspend", "bind", "resume" }, order);
        }

        private sealed class BrokenMessage : Exception
        {
            public override string Message => throw new InvalidOperationException();
        }

        [TestMethod]
        public void ErrorDetailsCannotEscapeTheFailurePath()
        {
            Assert.IsFalse(string.IsNullOrEmpty(MultiplayerResync.Describe(new BrokenMessage())));
        }

        [TestMethod]
        public void ManagedContainersRoundTripAndDoNotAliasCapturedBytes()
        {
            var map = ResyncState.Map(2);
            map.Value = new Dictionary<long, long> { [4] = 9, [-3] = 1 };
            byte[] data = map.Capture();
            Assert.AreEqual(-3L, BitConverter.ToInt64(data, 0));
            data[0] = 0;
            Assert.AreEqual(-3L, BitConverter.ToInt64(map.Capture(), 0));
            map.Commit(map.Prepare(map.Capture()));
            Assert.AreEqual(9L, map.Value[4]);
            Assert.ThrowsExactly<System.IO.InvalidDataException>(() => map.Prepare(new byte[32]));
            Assert.ThrowsExactly<System.IO.InvalidDataException>(() => map.Prepare(new byte[48]));
            var list = ResyncState.List(2);
            list.Value = new long[] { 10, 4 };
            list.Commit(list.Prepare(list.Capture()));
            Assert.AreEqual(4L, list.Value[1]);
            var clock = ResyncState.Counter(long.MaxValue);
            Assert.AreEqual(long.MaxValue, clock.Prepare(clock.Capture()));
        }

        [TestMethod]
        public void OnlyTheSamePeerAndRecordAcrossTwoCompleteAdjacentReportsCanRequestRepair()
        {
            var history = new MultiplayerResyncDataRuntime.CheckpointHistory();
            var records = new MultiplayerResyncDataRuntime.Record[MultiplayerResyncDataPacket.MaxRecords];
            for (int i = 0; i < records.Length; i++)
                records[i] = new MultiplayerResyncDataRuntime.Record("m", i.ToString(), 1, 1, null, null, null, false)
                    { Automatic = i != 0 };
            var equal = new byte[records.Length * 32];
            byte[] Different(int index) { var bytes = (byte[])equal.Clone(); bytes[32 * index] = 1; return bytes; }
            void Check(MultiplayerResyncDataRuntime.CheckpointHistory.Result expected)
                => Assert.AreEqual(expected, history.CompareLatest(2, records, out _));
            history.Capture(200, equal, out _);
            history.Observe(200, 1, Different(records.Length - 1));
            history.Observe(200, 2, Different(0));
            history.Observe(400, 1, Different(records.Length - 1));
            history.Capture(400, equal, out _);
            Check(MultiplayerResyncDataRuntime.CheckpointHistory.Result.Incomplete);
            history.Observe(400, 2, Different(0));
            Check(MultiplayerResyncDataRuntime.CheckpointHistory.Result.Drift);
            history.Observe(400, 1, equal);
            Check(MultiplayerResyncDataRuntime.CheckpointHistory.Result.Incomplete);
            history.Clear();
            history.Capture(800, equal, out _);
            history.Observe(800, 1, Different(1));
            history.Observe(800, 2, Different(records.Length - 1));
            history.Capture(1000, equal, out _);
            history.Observe(1000, 1, Different(records.Length - 1));
            history.Observe(1000, 2, Different(1));
            Check(MultiplayerResyncDataRuntime.CheckpointHistory.Result.Unconfirmed);
            foreach (int tick in new[] { 1200, 1400 })
            {
                history.Capture(tick, equal, out _);
                history.Observe(tick, 1, Different(0));
                history.Observe(tick, 2, equal);
            }
            Check(MultiplayerResyncDataRuntime.CheckpointHistory.Result.Clean);
        }

        [TestMethod]
        public unsafe void NativeDecisionRespectsOriginalReturnAndValidatesEachReport()
        {
            Assert.IsTrue(MultiplayerResyncDataNativeRuntime.TriggerEnabled);
            Assert.IsTrue(Array.Exists(MultiplayerResyncDataNativeRuntime.Spans(),
                span => span.Rva == 0x27D54 && span.Length == 5));
            var code = MultiplayerResyncDataNativeRuntime.BuildDecisionCode(0x1000, 0x2000, 0x3000);
            Assert.AreEqual(0x2005, 0x1000 + 29 + BitConverter.ToInt32(code, 25));
            Assert.AreEqual(0x200B, 0x1000 + 34 + BitConverter.ToInt32(code, 30));
            var buffer = new byte[0x280000];
            fixed (byte* bytes = buffer)
            {
                var address = new IntPtr(bytes);
                foreach (int slot in new[] { 1, 8 })
                {
                    Marshal.WriteInt32(address, 0x14D0C0 + slot * 4, 17);
                    Marshal.WriteInt32(address, 0x14D0E4 + slot * 4, 400);
                }
                bool Ready() => MultiplayerResyncDataNativeRuntime.ReportsAgree(address, 258, 400);
                Assert.IsTrue(Ready());
                foreach (int offset in new[] { 0xE04, 0xDA8, 0x279FA4, 0x2786A4 + 28, 0x14D0C0 + 32, 0x14D0E4 + 4 })
                {
                    int old = Marshal.ReadInt32(address, offset);
                    Marshal.WriteInt32(address, offset, 1);
                    Assert.IsFalse(Ready());
                    Marshal.WriteInt32(address, offset, old);
                }
            }
        }

        [TestMethod]
        public void ResetManifestCannotHaveTheWireIdentityOfAnExtraLegacyProvider()
        {
            var extended = new List<MultiplayerResyncDataRuntime.Record>();
            var legacy = new List<MultiplayerResyncDataRuntime.Record>();
            const uint early = 0x41014101;
            for (int i = 0; i < 31; i++)
            {
                string owner = i.ToString("D2");
                extended.Add(new MultiplayerResyncDataRuntime.Record(owner, "id", 1, 1, null, null, null,
                    (early & (1u << i)) != 0, i == 0 ? (Func<byte[]>)(() => Array.Empty<byte>()) : null, i == 0));
                legacy.Add(new MultiplayerResyncDataRuntime.Record(owner, "id", 1, 1, null, null, null, false));
            }
            legacy.Add(new MultiplayerResyncDataRuntime.Record("A", "A", 1, 1, null, null, null, false));

            byte[] Encode(List<MultiplayerResyncDataRuntime.Record> providers)
            {
                using var stream = new System.IO.MemoryStream();
                using var writer = new System.IO.BinaryWriter(stream);
                MultiplayerResyncDataRuntime.WriteManifest(writer, providers);
                return stream.ToArray();
            }
            byte[] legacyBytes = Encode(legacy);
            byte[] extendedBytes = Encode(extended);
            Assert.AreEqual(extended.Count, BitConverter.ToInt32(extendedBytes, sizeof(int)));
            Assert.AreEqual(legacy.Count, BitConverter.ToInt32(legacyBytes, sizeof(int)));
            CollectionAssert.AreNotEqual(legacyBytes, extendedBytes);
        }

        [TestMethod]
        public void ExplicitResetHasDifferentWireMeaningFromEmptyStateAndFailure()
        {
            byte[] snapshot = Array.Empty<byte>();
            Func<byte[]> capture = () => snapshot;
            string published = null;
            var options = new MultiplayerResyncRecordOptions<string>
            {
                RepairPolicy = MultiplayerResyncRepairPolicy.ResetOrRebuild,
                PrepareReset = () => "reset",
                CaptureCheckpoint = () => new byte[] { 9 }
            };
            Assert.IsTrue(MultiplayerResyncData.TryCreateRecord("mod", "state", 1, 3, capture,
                state => "length=" + state.Length, replacement => published = replacement, options,
                out var record, out var reason), reason);
            options.PrepareReset = null;
            options.CaptureCheckpoint = null;
            CollectionAssert.AreEqual(new byte[] { 9 }, record.CaptureCheckpoint());
            Assert.AreEqual(MultiplayerResyncDataPacket.DigestBytes,
                MultiplayerResyncDataRuntime.CaptureCheckpointDigest(record).Length);

            var empty = record.Capture();
            snapshot = null;
            var reset = record.Capture();
            CollectionAssert.AreEqual(new byte[] { 1 }, empty);
            CollectionAssert.AreEqual(new byte[] { 0 }, reset);
            Assert.AreEqual("length=0", record.Prepare(empty));
            Assert.IsNull(published);
            record.Commit(record.Prepare(reset));
            Assert.AreEqual("reset", published);
            Assert.ThrowsExactly<System.IO.InvalidDataException>(() => record.Prepare(Array.Empty<byte>()));
            Assert.ThrowsExactly<System.IO.InvalidDataException>(() => record.Prepare(new byte[] { 0, 1 }));
            snapshot = new byte[3];
            Assert.ThrowsExactly<InvalidOperationException>(() => record.Capture());

            Assert.IsFalse(MultiplayerResyncData.TryCreateRecord("mod", "state", 1, 3, capture,
                state => state.Length.ToString(), _ => { }, options, out _, out _));
            Assert.IsTrue(MultiplayerResyncData.TryCreateRecord("mod", "state", 1, 3, capture,
                state => state.Length.ToString(), _ => { }, new MultiplayerResyncRecordOptions<string>(), out var required, out reason), reason);
            Assert.AreSame(snapshot, required.Capture());
            snapshot = null;
            using var missing = new ResyncSnapshot(1);
            var failure = Assert.Throws<Exception>(() => MultiplayerResyncDataSession.CaptureRecords(new[] { required }, missing, false));
            Assert.IsInstanceOfType<System.IO.InvalidDataException>(failure.InnerException);
        }

        [TestMethod]
        public void HunterHistoryUsesTheRepairedHuntersTargetEvenAfterTheCorpseIsGone()
        {
            byte[] bytes;
            using (var stream = new System.IO.MemoryStream())
            {
                using var writer = new System.IO.BinaryWriter(stream, System.Text.Encoding.UTF8, true);
                writer.Write(2);
                writer.Write((ushort)7);
                writer.Write(101u);
                writer.Write(121u);
                writer.Write(51);
                writer.Write((ushort)8);
                writer.Write(102u);
                writer.Write(122u);
                writer.Write(51);
                writer.Flush();
                bytes = stream.ToArray();
            }
            var rows = APIShared.Wildlife.HuntablePreyRuntime.PrepareButcheredForRepair(bytes,
                (id, hunter, corpse) => id == 7 && hunter == 101 && corpse == 121);
            Assert.AreEqual(1, rows.Length);
            Assert.AreEqual(51, rows[0].PreyType);
            bytes[18] = 7; // duplicate Hunter slot
            Assert.ThrowsExactly<System.IO.InvalidDataException>(() =>
                APIShared.Wildlife.HuntablePreyRuntime.PrepareButcheredForRepair(bytes, (_, _, _) => true));
        }

        [TestMethod]
        public void ResyncWireKeepsIdentityAndRejectsOversizedAndUnalignedChunks()
        {
            var hello = new MultiplayerResyncDataPacket(MultiplayerResyncDataPacket.Kind.Hello,
                10, 11, 12, 13, 14, -1, 0, Array.Empty<byte>());
            var copy = MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(MessagePackSerializer.Serialize(hello));
            Assert.AreEqual(hello.Operation, copy.Operation);
            Assert.AreEqual(hello.Lobby, copy.Lobby);
            Assert.AreEqual(hello.Round, copy.Round);
            Assert.AreEqual(hello.Epoch, copy.Epoch);
            Assert.AreEqual(hello.Repair, copy.Repair);
            Assert.AreEqual(hello.Nonce, copy.Nonce);
            Assert.AreEqual(0, copy.Body.Length);
            var advance = new MultiplayerResyncDataPacket(MultiplayerResyncDataPacket.Kind.Advance,
                10, 11, 12, 13, 14, -1, 41, Array.Empty<byte>());
            var advanceCopy = MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(MessagePackSerializer.Serialize(advance));
            Assert.AreEqual(41, advanceCopy.Offset);
            byte[] oldProtocol = MessagePackSerializer.Serialize(new object[] {
                MultiplayerResyncDataPacket.Protocol - 1, (int)hello.Operation,
                10UL, 11L, 12L, 13L, 14UL, -1, 0, Array.Empty<byte>()
            });
            Assert.ThrowsExactly<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(oldProtocol));

            byte[] RawChunk(int offset, int size) => MessagePackSerializer.Serialize(new object[] {
                MultiplayerResyncDataPacket.Protocol, (int)MultiplayerResyncDataPacket.Kind.Chunk, 10UL, 11L, 12L, 13L, 14UL, 0, offset, new byte[size]
            });
            int bound = MultiplayerResyncDataPacket.ChunkBytes;
            Assert.ThrowsExactly<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(RawChunk(0, bound + 1)));
            Assert.ThrowsExactly<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(RawChunk(1, bound)));
            Assert.AreEqual(bound, MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(RawChunk(bound, bound)).Body.Length);
            Assert.AreEqual(bound, MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(RawChunk(1024 * 1024, bound)).Body.Length,
                "A declared large record uses the same bounded chunks beyond the old record ceiling.");
            Assert.ThrowsExactly<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(RawChunk(MultiplayerResyncDataPacket.MaxRecordBytes + bound, bound)));
        }

        [TestMethod]
        public void EarlyAndEvictedPeerCheckpointsCannotDisplaceHostHistory()
        {
            var history = new MultiplayerResyncDataRuntime.CheckpointHistory();
            byte[] host = { 1 }, peer = { 2 };
            Assert.IsNull(history.Observe(200, 17, peer));
            Assert.AreSame(peer, history.Capture(200, host, out _).Peers[17]);
            for (int tick = 400; tick <= 1600; tick += 200) history.Capture(tick, host, out _);
            history.Capture(1800, host, out var expired);
            Assert.AreEqual(200, expired.Value.Key);
            Assert.IsNull(history.Observe(200, 17, peer));
            for (int tick = 4000; tick < 6000; tick += 200)
                Assert.IsNull(history.Observe(tick, 17, peer));
            Assert.IsNull(history.Observe(2000, 17, peer));
            Assert.AreSame(host, history.Observe(400, 18, peer));
            Assert.IsNull(history.Observe(400, 18, peer));
            Assert.AreSame(peer, history.Capture(2000, host, out _).Peers[17]);
        }

        [TestMethod]
        public void DiagnosticCheckpointKeepsTheSignedMapTickAndRequiresWholeDigests()
        {
            var packet = new MultiplayerResyncDataPacket(MultiplayerResyncDataPacket.Kind.Checkpoint,
                10, 11, 12, 2, 1, -200, 0, new byte[32]);
            var copy = MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(MessagePackSerializer.Serialize(packet));
            Assert.AreEqual(-200, copy.Index);
            Assert.AreEqual(2L, copy.Repair);
            byte[] RawCheckpoint(int tick, int size) => MessagePackSerializer.Serialize(new object[] {
                MultiplayerResyncDataPacket.Protocol, (int)packet.Operation, 10UL, 11L, 12L, 2L, 1UL, tick, 0, new byte[size]
            });
            Assert.ThrowsExactly<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(RawCheckpoint(201, 32)));
            Assert.ThrowsExactly<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<MultiplayerResyncDataPacket>(RawCheckpoint(200, 33)));
        }

        [TestMethod]
        public void CumulativeProgressCannotAdvanceAcrossAnUnsentOrPartialWindow()
        {
            int window = MultiplayerResyncDataPacket.ChunkBytes * MultiplayerResyncDataPacket.Window;
            Assert.IsFalse(MultiplayerResyncDataRuntime.IsExpectedProgress(2 * window, window, 0, 2 * window));
            Assert.IsFalse(MultiplayerResyncDataRuntime.IsExpectedProgress(2 * window, window, 0, window / 2));
            Assert.IsTrue(MultiplayerResyncDataRuntime.IsExpectedProgress(2 * window, window, 0, window));
            Assert.IsFalse(MultiplayerResyncDataRuntime.IsExpectedProgress(2 * window, 2 * window, window, window));
            Assert.IsTrue(MultiplayerResyncDataRuntime.IsExpectedProgress(window + 7, window + 7, window, window + 7));
        }

        [TestMethod]
        public void HostSnapshotsOnlyOptedInRecordsAtStartAndNeverRecapturesThemAtRelease()
        {
            byte[] history = { 17 };
            int earlyCaptures = 0, lateCaptures = 0;
            var providers = new[]
            {
                new MultiplayerResyncDataRuntime.Record("mod", "early", 1, 1,
                    () => { earlyCaptures++; return history; }, _ => null, _ => { }, true),
                new MultiplayerResyncDataRuntime.Record("mod", "late", 1, 1,
                    () => { lateCaptures++; return new[] { history[0] }; }, _ => null, _ => { }, false)
            };
            using var records = new ResyncSnapshot(2);
            MultiplayerResyncDataSession.CaptureRecords(providers, records, earlyOnly: true);
            Assert.AreEqual(1, earlyCaptures);
            Assert.AreEqual(0, lateCaptures);
            Assert.IsFalse(records.Has(1));

            history[0] = 42;
            MultiplayerResyncDataSession.CaptureRecords(providers, records, earlyOnly: false);
            Assert.AreEqual(1, earlyCaptures);
            Assert.AreEqual(1, lateCaptures);
            CollectionAssert.AreEqual(new byte[] { 17 }, records.Read(0));
            CollectionAssert.AreEqual(new byte[] { 42 }, records.Read(1));
        }

        [TestMethod]
        public void EarlyRequestCannotSendPayloadBeforeHostPreparesAtTheNativeGate()
        {
            int window = MultiplayerResyncDataPacket.ChunkBytes * MultiplayerResyncDataPacket.Window;
            int recordLength = window + 1;
            Assert.AreEqual(0, MultiplayerResyncDataRuntime.GetHostWindowEnd(false, recordLength, 0));
            Assert.AreEqual(window, MultiplayerResyncDataRuntime.GetHostWindowEnd(true, recordLength, 0));
            Assert.AreEqual(recordLength, MultiplayerResyncDataRuntime.GetHostWindowEnd(true, recordLength, window));
        }

        [TestMethod]
        public void OnlyExecutedEntryPhaseStartsAndCompletesAndCompletionCanRearmConsumers()
        {
            var events = new List<string>();
            var registry = new MultiplayerResyncRegistry((owner, id, phase, repair, error) => Assert.Fail(error.ToString()));
            Assert.IsTrue(registry.TryRegister("z", "later", () => events.Add("z-start"), () => {
                Assert.IsFalse(registry.IsInProgress); events.Add("z-end");
            }, out _, 1));
            Assert.IsTrue(registry.TryRegister("a", "first", () => {
                Assert.IsTrue(registry.IsInProgress); events.Add("a-start");
            }, () => events.Add("a-end"), out _, 0));
            registry.BeginWorld(10);
            registry.Start(1); registry.Start(2); registry.Complete(0);
            Assert.AreEqual(0, events.Count);
            registry.Start(0); registry.Start(0);
            Assert.IsTrue(registry.IsInProgress);
            registry.Complete(1); // Original67 PACK changes its global phase to0: ENTRY phase still forbids completion.
            registry.Complete(2);
            Assert.IsTrue(registry.IsInProgress);
            registry.Complete(0); registry.Complete(0);
            CollectionAssert.AreEqual(new[] { "a-start", "z-start", "a-end", "z-end" }, events);
            Assert.IsFalse(registry.IsInProgress);
            Assert.IsFalse(registry.TryRegister("late", "x", () => { }, () => { }, out _, 0));
        }

        [TestMethod]
        public void CriticalFailureFencesUntilWorldRetirementAndNeverManufacturesAnAbortCompletion()
        {
            int faults = 0, completed = 0; bool fail = true;
            (string Owner, string Id, string Phase, long Repair, Exception Error) observed = default;
            var registry = new MultiplayerResyncRegistry((owner, id, phase, repair, error) =>
            {
                faults++;
                observed = (owner, id, phase, repair, error);
            });
            Assert.IsTrue(registry.TryRegister("a", "critical", () => { }, () => {
                completed++; if (fail) throw new InvalidOperationException("critical completion");
            }, out _, 0));
            registry.BeginWorld(1); registry.Start(0); registry.Complete(0);
            Assert.IsTrue(registry.IsInProgress); Assert.AreEqual(1, faults);
            Assert.AreEqual(("a", "critical", "completion", 1L), (observed.Owner, observed.Id, observed.Phase, observed.Repair));
            Assert.AreEqual("critical completion", observed.Error?.Message);
            registry.Complete(0); registry.ValidateNativeState(0);
            Assert.AreEqual(1, completed); Assert.AreEqual(1, faults);
            registry.EndWorld(2); Assert.IsTrue(registry.IsInProgress, "An old mission cannot retire this world.");
            registry.EndWorld(1); Assert.IsFalse(registry.IsInProgress);
            fail = false; registry.BeginWorld(3); registry.Start(0); registry.Complete(0);
            Assert.IsFalse(registry.IsInProgress); Assert.AreEqual(2, completed);
        }

        [TestMethod]
        public void LocalNativeEscapeIsTerminalRatherThanAOneSidedResume()
        {
            int failures = 0, ends = 0;
            var registry = new MultiplayerResyncRegistry((owner, id, phase, repair, error) => failures++);
            Assert.IsTrue(registry.TryRegister("owner", "id", () => { }, () => ends++, out _, 0));
            registry.BeginWorld(1); registry.Start(0);
            Assert.IsTrue(registry.ValidateNativeState(10));
            Assert.IsFalse(registry.ValidateNativeState(0));
            registry.Complete(0);
            Assert.IsTrue(registry.IsInProgress); Assert.AreEqual(0, ends); Assert.AreEqual(1, failures);
            registry.EndWorld(1); Assert.IsFalse(registry.IsInProgress); Assert.AreEqual(0, ends);
        }

        [TestMethod]
        public void BothPeersForgetOnlyTheirLedgerAtTheCommonBoundaries()
        {
            int hostLedger = 4, clientLedger = 3, hostPending = 4, clientPending = 4;
            var host = new MultiplayerResyncRegistry((owner, id, phase, repair, error) => Assert.Fail(error.Message));
            var client = new MultiplayerResyncRegistry((owner, id, phase, repair, error) => Assert.Fail(error.Message));
            Assert.IsTrue(host.TryRegister("fix", "ledger", () => hostLedger = 0, () => hostLedger = 0, out _, 0));
            Assert.IsTrue(client.TryRegister("fix", "ledger", () => clientLedger = 0, () => clientLedger = 0, out _, 0));
            host.BeginWorld(1); client.BeginWorld(99); // Process-local mission IDs need not match.
            host.Start(0); client.Start(0);
            Assert.AreEqual(hostLedger, clientLedger); Assert.AreEqual(4, hostPending); Assert.AreEqual(4, clientPending);
            hostLedger = 7; clientLedger = 2; // Repair-time scratch must never leak into the resumed ledger.
            host.Complete(0); client.Complete(0);
            Assert.AreEqual(0, hostLedger); Assert.AreEqual(0, clientLedger);
            Assert.AreEqual(hostPending, clientPending);
        }

        [TestMethod]
        public void InvalidRegistrationAndDormantRepairDoNotAllocateAHistory()
        {
            var registry = new MultiplayerResyncRegistry((owner, id, phase, repair, error) => { });
            Assert.IsFalse(registry.TryRegister("", "id", () => { }, () => { }, out _, 0));
            Assert.IsFalse(registry.TryRegister("a", "id", null, () => { }, out _, 0));
            registry.Start(0); Assert.IsFalse(registry.IsInProgress);
            Assert.IsTrue(registry.TryRegister("a", "id", () => { }, () => { }, out _, 0));
            Assert.IsFalse(registry.TryRegister("a", "id", () => { }, () => { }, out _, 0));
        }

        [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocation, uint protection);
        [DllImport("kernel32.dll")] private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint kind);
        [DllImport("kernel32.dll")] private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint old);

        [TestMethod]
        public void ActualBackendPreservesTheRipRelativePhaseReadAndBothEntryContinuations()
        {
            for (int kind = 0; kind < 2; kind++)
            {
                var options = new NativeDetourOptions { AllowedSchemes = DetourScheme.Indirect, FollowJumps = false,
                    SuspendThreadsDuringPatch = false };
                int window = options.FunctionScanLimit + 16;
                int pages = (window + 512 + 4095) / 4096;
                IntPtr allocation = VirtualAlloc(IntPtr.Zero, (UIntPtr)((pages + 1) * 4096), 0x3000, 0x40);
                Assert.AreNotEqual(IntPtr.Zero, allocation);
                IntPtr guard = allocation + pages * 4096, target = guard - window;
                NativeDetour<MultiplayerResyncNativeRuntime.ChoreCall> hook = null;
                int calls = 0;
                MultiplayerResyncNativeRuntime.ChoreCall callback = () => { calls++; hook.Original(); };
                try
                {
                    Assert.IsTrue(VirtualProtect(guard, (UIntPtr)4096, 1, out _));
                    byte[] entry = (byte[])(kind == 0 ? MultiplayerResyncNativeRuntime.StartEntry : MultiplayerResyncNativeRuntime.CompleteEntry).Clone();
                    if (kind == 0)
                    {
                        // Relocate this PRIVATE function's RIP operand to a known readable cell.
                        Buffer.BlockCopy(BitConverter.GetBytes(-32 - entry.Length), 0, entry, 6, 4);
                        Marshal.WriteInt32(target - 32, 0x12345678);
                        byte[] body = { 0x89, 0x05, 0, 0, 0, 0, 0x48, 0x83, 0xC4, 0x28, 0xC3 };
                        Buffer.BlockCopy(BitConverter.GetBytes(-28 - entry.Length - 6), 0, body, 2, 4);
                        Marshal.Copy(body, 0, target + entry.Length, body.Length);
                    }
                    else
                    {
                        byte[] body = { 0xC7, 0x05, 0, 0, 0, 0, 0x77, 0, 0, 0, 0x5D, 0xC3 };
                        Buffer.BlockCopy(BitConverter.GetBytes(-28 - entry.Length - 10), 0, body, 2, 4);
                        Marshal.Copy(body, 0, target + entry.Length, body.Length);
                    }
                    Marshal.Copy(entry, 0, target, entry.Length);
                    var request = new DetourRequest<MultiplayerResyncNativeRuntime.ChoreCall> {
                        Name = "private resync boundary fixture", TargetAddress = unchecked((ulong)target.ToInt64()), Callback = callback
                    };
                    hook = (NativeDetour<MultiplayerResyncNativeRuntime.ChoreCall>)new NativeDetourBackend(options).CreateDetour(in request);
                    MultiplayerResyncNativeRuntime.ValidateEntry(hook, target, entry, false);
                    hook.Enable(); MultiplayerResyncNativeRuntime.ValidateEntry(hook, target, entry, true);
                    Marshal.GetDelegateForFunctionPointer<MultiplayerResyncNativeRuntime.ChoreCall>(target)();
                    Assert.AreEqual(1, calls); Assert.AreEqual(kind == 0 ? 0x12345678 : 0x77, Marshal.ReadInt32(target - 28));
                    Marshal.WriteByte(target, 0x90);
                    Assert.ThrowsExactly<InvalidOperationException>(() => MultiplayerResyncNativeRuntime.ValidateEntry(hook, target, entry, true));
                    Marshal.WriteByte(target, 0xFF);
                }
                finally { hook?.Dispose(); GC.KeepAlive(callback); Assert.IsTrue(VirtualFree(allocation, UIntPtr.Zero, 0x8000)); }
            }
        }
    }
}
