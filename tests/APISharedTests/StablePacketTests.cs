using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using APIShared.Networking;
using MessagePack;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.API;
using SHCDESE.API.Components.Network;
using SHCDESE.EventAPI;
using Steamworks;

namespace APISharedTests
{
    [TestClass]
    public sealed class StablePacketTests
    {
        private static StablePacketKey Key(string owner, string id = "update", StablePacketTransport transport = StablePacketTransport.Message,
            ushort version = 1) => new StablePacketKey(owner, id, transport, version);

        private static StablePacketEnvelope Decode(StablePacketKey key, byte[] body) =>
            MessagePackSerializer.Deserialize<StablePacketEnvelope>(StablePacketRuntime.Encode(key, body));

        [TestMethod]
        public void LobbyBroadcastAttemptsLaterPeersAndStillReportsPartialFailure()
        {
            var submitted = new List<ulong>();
            var rejected = new InvalidOperationException("Steam rejected first recipient.");
            var peers = new[] { new CSteamID(11), new CSteamID(22), new CSteamID(33) };
            var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
                StableMessageChannel<object>.SendToPeers(peers, peer =>
                {
                    if (peer.m_SteamID == 11) throw rejected;
                    submitted.Add(peer.m_SteamID);
                }));
            CollectionAssert.AreEqual(new ulong[] { 22, 33 }, submitted);
            Assert.AreSame(rejected, failure.InnerException);
        }

        [TestMethod]
        public void SteamSendBudgetIncludesTheEnvelopeAndGameFrame()
        {
            var key = Key("owner");
            int steamLimit = Constants.k_cbMaxSteamNetworkingSocketsMessageSizeSend;
            int envelopeOverhead = StablePacketRuntime.Encode(key, new byte[steamLimit]).Length - steamLimit;
            int largestBody = steamLimit - sizeof(short) - sizeof(int) - envelopeOverhead;
            Assert.IsTrue(StablePacketRuntime.FitsOutboundSteamFrame(StablePacketRuntime.Encode(key, new byte[largestBody]).Length));
            Assert.IsFalse(StablePacketRuntime.FitsOutboundSteamFrame(StablePacketRuntime.Encode(key, new byte[largestBody + 1]).Length));
        }

        [TestMethod]
        public void LoadedExtenderBindsTheFixedCarrierWithoutReplacingACompetingHandler()
        {
            // The real managed allocator is exercised against its own isolated tables. Avoid the
            // singleton constructor, which resolves the native ChoreManager from a running game.
            var api = (GameNetworkAPI)FormatterServices.GetUninitializedObject(typeof(GameNetworkAPI));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var nextId = typeof(GameNetworkAPI).GetField("_nextAvailablePacketId", flags);
            var handlerTable = typeof(GameNetworkAPI).GetField("_packetHandlers", flags);
            var incumbent = new R3PacketEventHook<string>(StablePacketRuntime.CarrierPacketId);
            var handlers = new Dictionary<short, IPacketR3Handler> { { StablePacketRuntime.CarrierPacketId, incumbent } };
            const short firstDynamicId = (short)((int)CustomNetworkPacketType.CustomPacketStart + 100);
            nextId.SetValue(api, firstDynamicId);
            handlerTable.SetValue(api, handlers);

            Assert.ThrowsExactly<InvalidOperationException>(() => StablePacketRuntime.BindCarrier(api));
            Assert.AreSame(incumbent, handlers[StablePacketRuntime.CarrierPacketId]);
            handlers.Clear();

            var bound = StablePacketRuntime.BindCarrier(api);
            Assert.AreSame(bound, handlers[StablePacketRuntime.CarrierPacketId]);
            Assert.AreEqual(firstDynamicId, (short)nextId.GetValue(api));
        }

        [TestMethod]
        public void ReversedModAndFeatureOrderChoosesTheSameExactRoute()
        {
            var a = Key("Example_a");
            var b = Key("Example_b");
            var nextVersion = Key("Example_b", version: 2);
            var left = new StablePacketRoutes();
            var right = new StablePacketRoutes();
            int delivered = 0;

            foreach (var side in new[] { left, right })
            {
                foreach (var key in ReferenceEquals(side, left) ? new[] { a, b, nextVersion } : new[] { nextVersion, b, a })
                    side.Register(key, (body, sender) =>
                    {
                        Assert.AreEqual(nextVersion, key);
                        CollectionAssert.AreEqual(new byte[] { 41, 42 }, body);
                        Assert.AreEqual((ulong?)73, sender);
                        delivered++;
                    });
            }

            CollectionAssert.AreEqual(left.CaptureAgreementKeys().All, right.CaptureAgreementKeys().All);
            foreach (var side in new[] { left, right })
            {
                Assert.IsTrue(side.TryDispatch(Decode(nextVersion, new byte[] { 41, 42 }), 73,
                    () => throw new AssertFailedException("Steam must not query native Chore state")));
                Assert.IsFalse(side.TryDispatch(Decode(Key("Example_b", version: 3), new byte[] { 80 }), 73,
                    () => throw new AssertFailedException("Unknown route must be ignored")));
                Assert.ThrowsExactly<InvalidOperationException>(() => side.Register(nextVersion, (_, _) => Assert.Fail("duplicate")));
            }
            Assert.AreEqual(2, delivered);
        }

        [TestMethod]
        public void OptionalSteamRoutesStayDispatchableWithoutEnteringTheRequiredDigest()
        {
            var message = Key("OptionalMessage");
            var chore = Key("Chore", transport: StablePacketTransport.Chore);
            var routes = new StablePacketRoutes();
            bool delivered = false;
            routes.Register(message, (_, _) => delivered = true, required: false);
            routes.Register(chore, (_, _) => Assert.Fail("Unexpected Chore"), required: false);

            var keys = routes.CaptureAgreementKeys();
            CollectionAssert.Contains(keys.All, message.AgreementKey);
            CollectionAssert.AreEqual(new[] { chore.AgreementKey }, keys.Required);
            Assert.IsTrue(routes.TryDispatch(Decode(message, new byte[] { 1 }), 42, () => false));
            Assert.IsTrue(delivered);
        }

        [TestMethod]
        public void RoutingDoesNotConfuseSteamChoreOrAnUnverifiedNativeDispatch()
        {
            var message = Key("Example");
            var chore = Key("Example", transport: StablePacketTransport.Chore);
            var authenticated = Key("Example", transport: StablePacketTransport.AuthenticatedChore);
            var routes = new StablePacketRoutes();
            int delivered = 0;
            routes.Register(message, (_, _) => Assert.Fail("senderless Steam"));
            routes.Register(chore, (_, _) => Assert.Fail("unverified Chore"));
            routes.Register(authenticated, (_, sender) => { Assert.IsNull(sender); delivered++; });

            Assert.IsFalse(routes.TryDispatch(Decode(message, new byte[] { 1 }), null, () => true));
            Assert.IsFalse(routes.TryDispatch(Decode(message, new byte[] { 1 }), 0, () => true));
            Assert.IsFalse(routes.TryDispatch(Decode(chore, new byte[] { 1 }), 42, () => true));
            Assert.IsFalse(routes.TryDispatch(Decode(chore, new byte[] { 1 }), null, () => false));
            Assert.IsFalse(routes.TryDispatch(Decode(authenticated, new byte[] { 1 }), null, () => false));
            Assert.IsTrue(routes.TryDispatch(Decode(authenticated, new byte[] { 1 }), null, () => true));
            Assert.AreEqual(1, delivered);
        }

        [TestMethod]
        public void BudgetMatchesRealSerializationAtEveryMessagePackHeaderBoundary()
        {
            var key = Key(new string('ü', 48), new string('x', 96), StablePacketTransport.AuthenticatedChore);
            // Route has a 198-byte key, bin8 header, fixarray and two bytes of carrier.
            // A 255-byte body fits in 460 bytes total; 256 bytes needs bin16 and 462 bytes.
            foreach (int limit in new[] { 459, 460, 461, 462, 1200 })
            {
                int max = StablePacketRuntime.GetMaximumChoreBodyBytes(key, limit);
                var envelope = StablePacketRuntime.Encode(key, new byte[max]);
                Assert.IsTrue(envelope.Length + sizeof(short) <= limit);
                if (limit < 1200)
                    Assert.IsTrue(StablePacketRuntime.Encode(key, new byte[max + 1]).Length + sizeof(short) > limit);
                else
                    Assert.ThrowsExactly<MessagePackSerializationException>(() =>
                        StablePacketRuntime.Encode(key, new byte[max + 1]));
            }
            Assert.ThrowsExactly<ArgumentException>(() => Key(new string('ü', 49)));
        }

        [TestMethod]
        public void ParkedSteamFrameUsesExactExtenderPacketHeaderAndLength()
        {
            byte[] encoded = StablePacketRuntime.Encode(Key("Example"), new byte[] { 11, 12, 13 });
            byte[] frame = new Platform_Multiplayer.MPData {
                packetType = StablePacketRuntime.CarrierPacketId, dataLength = encoded.Length, dataOffset = 0, data = encoded
            }.ToBytes();

            Assert.IsTrue(StablePacketRuntime.TryExtractSteamEnvelope(frame, out var entry));
            CollectionAssert.AreEqual(encoded, entry);
            Assert.IsFalse(StablePacketRuntime.TryExtractSteamEnvelope(frame.Concat(new byte[] { 0 }).ToArray(), out _));
            Assert.IsFalse(StablePacketRuntime.TryExtractSteamEnvelope(frame.Take(frame.Length - 1).ToArray(), out _));
            frame[0] ^= 1;
            Assert.IsFalse(StablePacketRuntime.TryExtractSteamEnvelope(frame, out _));
        }

        [TestMethod]
        public void TrailingEnvelopeBytesAndDifferentVersionsCannotDispatch()
        {
            byte[] frame = StablePacketRuntime.Encode(Key("Example"), new byte[] { 19 });
            Assert.IsNull(MessagePackSerializer.Deserialize<StablePacketEnvelope>(
                frame.Concat(new byte[] { 0xc0 }).ToArray()));
            Assert.AreNotEqual(Key("Example", version: 1).AgreementKey, Key("Example", version: 2).AgreementKey);
            Assert.AreNotEqual(Key("A/B", "C").AgreementKey, Key("A", "B/C").AgreementKey);
        }
    }
}
