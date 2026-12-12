using System;
using APIShared.Networking;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class PacketRouteAgreementTests
    {
        private static readonly string Epoch = new string('a', 32);
        private static readonly string Stable = PacketRouteAgreementPolicy.Digest(new[] { "sender/v1", "receiver/v2" });
        private static readonly string Legacy = PacketRouteAgreementPolicy.Digest(new[] { "1120=AutoSend", "1121=Load" });

        private static string Report(string epoch, string stable, string legacy) =>
            PacketRouteAgreementPolicy.CreateReport(epoch, stable, legacy, PacketRouteBackend.Ready);

        private static PacketRouteComparison Compare(string report) =>
            PacketRouteAgreementPolicy.Compare(Epoch, Stable, Legacy, report, out _);

        [TestMethod]
        public void ReversingRegistrationOrderOnlyChangesLegacyNumericMappings()
        {
            string reverseStable = PacketRouteAgreementPolicy.Digest(new[] { "receiver/v2", "sender/v1" });
            string reverseLegacy = PacketRouteAgreementPolicy.Digest(new[] { "1120=Load", "1121=AutoSend" });
            Assert.AreEqual(Stable, reverseStable);
            Assert.AreNotEqual(Legacy, reverseLegacy);
            Assert.AreEqual(PacketRouteComparison.Match, Compare(Report(Epoch, reverseStable, Legacy)));
            Assert.AreEqual(PacketRouteComparison.LegacyMismatch, Compare(Report(Epoch, reverseStable, reverseLegacy)));
        }

        [TestMethod]
        public void RequiresCurrentRoundAndExactProtocolDigest()
        {
            string incompatible = PacketRouteAgreementPolicy.Digest(new[] { "sender/v1", "receiver/v3" });
            Assert.AreEqual(PacketRouteComparison.StableMismatch, Compare(Report(Epoch, incompatible, Legacy)));
            string oldEpoch = new string('b', 32);
            Assert.AreEqual(PacketRouteComparison.Waiting, Compare(Report(oldEpoch, Stable, Legacy)));
            Assert.AreEqual(PacketRouteComparison.Waiting, Compare(Report(Epoch, Stable, new string('g', 64))));
            Assert.AreEqual(PacketRouteComparison.Waiting, Compare(""));

            Assert.IsTrue(PacketRouteAgreementPolicy.TryReadChallenge(Stable, Stable + ":" + Epoch, out string epoch));
            Assert.AreEqual(Epoch, epoch);
            Assert.IsFalse(PacketRouteAgreementPolicy.TryReadChallenge(Stable, Legacy + ":" + Epoch, out _));
            Assert.IsFalse(PacketRouteAgreementPolicy.TryReadChallenge(Stable, Stable + ":" + new string('G', 32), out _));
        }

        [TestMethod]
        public void OptionalRouteDifferenceDoesNotBlockButRequiredDifferenceDoes()
        {
            string peerFull = PacketRouteAgreementPolicy.Digest(new[] { "sender/v1", "receiver/v2", "optional/v3" });
            string peerReport = Report(Epoch, peerFull, Legacy);
            string peerRequired = PacketRouteAgreementPolicy.CreateRequiredReport(Epoch, peerFull, Stable);
            Assert.AreEqual(PacketRouteComparison.Match, ComparePeer(peerReport, peerRequired));
            Assert.AreEqual(PacketRouteComparison.Waiting, ComparePeer(peerReport, null));
            Assert.AreEqual(PacketRouteComparison.Waiting, ComparePeer(peerReport,
                PacketRouteAgreementPolicy.CreateRequiredReport(Epoch, Stable, Stable)));
            Assert.AreEqual(PacketRouteComparison.Waiting, ComparePeer(peerReport,
                PacketRouteAgreementPolicy.CreateRequiredReport(new string('e', 32), peerFull, Stable)));
            Assert.AreEqual(PacketRouteComparison.StableMismatch, ComparePeer(peerReport,
                PacketRouteAgreementPolicy.CreateRequiredReport(Epoch, peerFull, peerFull)));
            Assert.AreEqual(PacketRouteComparison.LegacyMismatch, ComparePeer(Report(Epoch, peerFull, peerFull), peerRequired));
            Assert.AreEqual(PacketRouteComparison.Match, ComparePeer(Report(Epoch, Stable, Legacy), null));

            static PacketRouteComparison ComparePeer(string full, string required) =>
                PacketRouteAgreementPolicy.ComparePeer(Epoch, Stable, Legacy, Stable, full, required, out _);
        }

        [TestMethod]
        public void MatchingRouteDigestsDoNotHideUnavailablePeerBackend()
        {
            foreach (var unavailable in new[] { PacketRouteBackend.CarrierUnavailable, PacketRouteBackend.ChoreUnavailable })
            {
                string report = PacketRouteAgreementPolicy.CreateReport(Epoch, Stable, Legacy, unavailable);
                Assert.AreEqual(PacketRouteComparison.BackendUnavailable,
                    PacketRouteAgreementPolicy.Compare(Epoch, Stable, Legacy, report, out var backend));
                Assert.AreEqual(unavailable, backend);
            }
            Assert.AreEqual(PacketRouteComparison.Waiting, Compare("1:" + Epoch + ":" + Stable + ":" + Legacy));
            Assert.AreEqual(PacketRouteComparison.Waiting, Compare("2:" + Epoch + ":" + Stable + ":" + Legacy + ":3"));
        }

        [TestMethod]
        public void RouteAndRosterDigestsAreUnambiguous()
        {
            Assert.AreNotEqual(PacketRouteAgreementPolicy.Digest(new[] { "ab", "c" }),
                PacketRouteAgreementPolicy.Digest(new[] { "a", "bc" }));
            Assert.AreNotEqual(PacketRouteAgreementPolicy.Digest(new[] { "lobby", "host", "joiner" }, sort: false),
                PacketRouteAgreementPolicy.Digest(new[] { "lobby", "joiner", "host" }, sort: false));
        }
    }
}
