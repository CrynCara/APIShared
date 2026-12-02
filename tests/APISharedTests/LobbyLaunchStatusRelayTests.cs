using System;
using System.Linq;
using System.Text;
using APIShared.Lobby;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class LobbyLaunchStatusRelayTests
    {
        private const string ActiveEpoch = "aae2b050c468409dbfa148efcc4dae03";
        private const string PriorEpoch = "bb5c206af72c491caf072a71e214aed5";

        [TestMethod]
        public void SharedReasonsKeepTheirKindAndTheirTechnicalDetailStaysLocal()
        {
            string wire = LobbyLaunchStatusReport.Encode(ActiveEpoch, new[]
            {
                new LobbyLaunchStatusItem("Applying settings", LobbyLaunchStatusKind.Loading, "secret file path", LobbyLaunchStatusScope.Lobby),
                new LobbyLaunchStatusItem("Local guidance"),
                new LobbyLaunchStatusItem("Missing map", LobbyLaunchStatusKind.Blocking, "secret path", LobbyLaunchStatusScope.Lobby),
                new LobbyLaunchStatusItem("Missing map", LobbyLaunchStatusKind.Loading, null, LobbyLaunchStatusScope.Lobby)
            });
            LobbyLaunchStatusItem[] items = LobbyLaunchStatusReport.Decode(ActiveEpoch, wire);
            CollectionAssert.AreEqual(new[] { "Missing map", "Applying settings" }, items.Select(item => item.Text).ToArray());
            CollectionAssert.AreEqual(new[] { LobbyLaunchStatusKind.Blocking, LobbyLaunchStatusKind.Loading },
                items.Select(item => item.Kind).ToArray());
            Assert.IsTrue(items.All(item => item.Detail.Length == 0));
        }

        [TestMethod]
        public void StaleReportsAndMalformedMetadataAreRejectedAndEmptyReportsClearPriorReasons()
        {
            var item = new LobbyLaunchStatusItem("Missing map", LobbyLaunchStatusKind.Blocking, null, LobbyLaunchStatusScope.Lobby);
            string wire = LobbyLaunchStatusReport.Encode(ActiveEpoch, new[] { item });
            Assert.AreEqual(0, LobbyLaunchStatusReport.Decode(PriorEpoch, wire).Length);
            Assert.AreEqual(0, LobbyLaunchStatusReport.Decode(ActiveEpoch, wire + "|0%").Length);
            Assert.AreEqual(0, LobbyLaunchStatusReport.Decode(ActiveEpoch, wire + "|0/w==").Length);
            Assert.AreEqual(0, LobbyLaunchStatusReport.Decode(ActiveEpoch, wire + "|9dGVzdA==").Length);
            Assert.AreEqual(0, LobbyLaunchStatusReport.Decode(ActiveEpoch,
                new string('a', LobbyLaunchStatusReport.MaximumWireLength + 1)).Length);
            Assert.AreEqual(0, LobbyLaunchStatusReport.Decode(ActiveEpoch,
                LobbyLaunchStatusReport.Encode(ActiveEpoch, Array.Empty<LobbyLaunchStatusItem>())).Length);
        }

        [TestMethod]
        public void RelayBoundsReportAndSanitizesUtf8FromRemotePeers()
        {
            var items = Enumerable.Range(0, 8).Select(index => new LobbyLaunchStatusItem(
                index + new string('界', 180), LobbyLaunchStatusKind.Loading, null, LobbyLaunchStatusScope.Lobby));
            string wire = LobbyLaunchStatusReport.Encode(ActiveEpoch, items);
            Assert.IsTrue(wire.Length <= LobbyLaunchStatusReport.MaximumWireLength);
            var bounded = LobbyLaunchStatusReport.Decode(ActiveEpoch, wire);
            Assert.IsTrue(bounded.Length > 0 && bounded.Length < 8);
            Assert.IsTrue(bounded.All(item => item.Text.Length == 120));

            string injection = "Straße 🚀\r\nText\u202e\u2028\u0007" + char.ConvertFromUtf32(0xe0020) + " test";
            string foreignWire = "1|" + ActiveEpoch + "|0" + Convert.ToBase64String(Encoding.UTF8.GetBytes(injection));
            Assert.AreEqual("Straße 🚀  Text  test", LobbyLaunchStatusReport.Decode(ActiveEpoch, foreignWire).Single().Text);
        }
    }
}
