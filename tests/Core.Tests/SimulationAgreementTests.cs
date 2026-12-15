using APIShared.Multiplayer;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Tests;

[TestClass]
public sealed class SimulationAgreementTests
{
    [TestMethod]
    public void RuntimeFaultDetailsCarryOnlyBoundedIdentifiersForTheExactEpoch()
    {
        string owner = new string('a', 96);
        string payload = SimulationAgreementPolicy.EncodeFaultDetails(long.MaxValue, owner, "feature-id", "cause_1");
        Assert.AreEqual($"owner={owner} feature=feature-id reasonCode=cause_1",
            SimulationAgreementPolicy.ReadFaultDetails(long.MaxValue, payload));
        Assert.IsNull(SimulationAgreementPolicy.ReadFaultDetails(1, payload));
        Assert.IsNull(SimulationAgreementPolicy.ReadFaultDetails(1, "1"));
        Assert.IsNull(SimulationAgreementPolicy.ReadFaultDetails(1, "d1|1|owner|feature|cause|extra"));
        Assert.IsNull(SimulationAgreementPolicy.ReadFaultDetails(1, "d1|01|owner|feature|cause"));
        Assert.IsNull(SimulationAgreementPolicy.ReadFaultDetails(1, "d1|1|owner|feature|cause\n"));
        Assert.IsNull(SimulationAgreementPolicy.EncodeFaultDetails(1, "owner", "feature", "raw exception message"));
        Assert.IsNull(SimulationAgreementPolicy.EncodeFaultDetails(1, "owner", "feature", owner + "a"));
        payload = SimulationAgreementPolicy.EncodeFaultDetails(1, "BugfixesAndQoL_Serp", "auto-send/repair-rules", "participant-start");
        Assert.AreEqual("owner=BugfixesAndQoL_Serp feature=auto-send/repair-rules reasonCode=participant-start",
            SimulationAgreementPolicy.ReadFaultDetails(1, payload));
        payload = SimulationAgreementPolicy.EncodeFaultDetails(1, "owner", "unsupported arbitrary text", "participant-start");
        Assert.AreEqual("owner=owner feature=unknown reasonCode=participant-start",
            SimulationAgreementPolicy.ReadFaultDetails(1, payload));
    }

    [TestMethod]
    public void MissingRequiredReportWaitsButAnAlreadyKnownConflictRejects()
    {
        const string local = "required=r1";
        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(local, new[] { local, null },
            out _, out _, out bool waiting));
        Assert.IsTrue(waiting);
        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(local, new[] { local, "required=r0", null },
            out _, out _, out waiting));
        Assert.IsFalse(waiting);
        Assert.IsTrue(SimulationAgreementPolicy.TryDecide(local, new[] { local, local },
            out string enabled, out _, out waiting));
        Assert.AreEqual("required", enabled);
        Assert.IsFalse(waiting);
    }

    [DataTestMethod]
    [DataRow("world=r1;shift=o1", "shift;world")]
    [DataRow("world=r1;shift=o0", "world")]
    [DataRow("world=r1", "world")]
    [DataRow("world=r1;other=o1", "world")]
    public void ReadinessDecidesOneResultForBothPlayers(string remote, string expected)
    {
        const string local = "world=r1;shift=o1";
        Assert.IsTrue(SimulationAgreementPolicy.TryDecide(local, new[] { local, remote }, out var decision, out _));
        Assert.AreEqual(expected, decision);
        Assert.IsTrue(SimulationAgreementPolicy.Accepts(local, decision));
        Assert.IsTrue(SimulationAgreementPolicy.Accepts(remote, decision));
        Assert.IsTrue(SimulationAgreementPolicy.TryDecide(remote, new[] { remote, local }, out var reverse, out _));
        Assert.AreEqual(decision, reverse);
    }

    [TestMethod]
    public void MissingOptionalReportDisablesShiftAndAllowsEitherLocalReadiness()
    {
        Assert.IsTrue(SimulationAgreementPolicy.TryDecide("shift=o1", new[] { "shift=o1", null }, out var decision, out _));
        Assert.AreEqual("", decision);
        Assert.IsTrue(SimulationAgreementPolicy.Accepts("shift=o1", decision));
        Assert.IsTrue(SimulationAgreementPolicy.Accepts("shift=o0", decision));
    }

    [DataTestMethod]
    [DataRow("world=r0;shift=o1")]
    [DataRow("world=o1;shift=o1")]
    [DataRow("world=r1;world=r1")]
    [DataRow("shift=o1")]
    [DataRow("world=r1;shift=r1")]
    [DataRow(null)]
    public void RequiredFeatureRejectsMissingOrInconsistentReports(string remote)
    {
        const string local = "world=r1;shift=o1";
        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(local, new[] { local, remote }, out _, out _));
    }

    [TestMethod]
    public void UnsupportedWorldFixOnBothPeersRemainsDisabled()
    {
        Assert.IsTrue(SimulationAgreementPolicy.TryDecide("world=r0",
            new[] { "world=r0", "world=r0" }, out var decision, out _));
        Assert.AreEqual("", decision);
        Assert.IsTrue(SimulationAgreementPolicy.Accepts("world=r0", decision));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts("world=r1", decision));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts("world=r0", "world"));
    }

    [TestMethod]
    public void ResyncCohortRequiresTheSameReadyManifestOnEveryPeer()
    {
        const string legacy = "world=r1";
        string cohortKey = SimulationAgreementPolicy.ResyncCohortKeyPrefix + new string('a', 64);
        string ready = legacy + ";" + cohortKey + "=r1";
        string unavailable = legacy + ";" + cohortKey + "=r0";
        string different = legacy + ";" + SimulationAgreementPolicy.ResyncCohortKeyPrefix + new string('b', 64) + "=r1";

        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(ready, new[] { ready, null },
            out _, out _, out bool waiting));
        Assert.IsTrue(waiting);
        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(ready, new[] { ready, legacy }, out _, out _));
        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(ready, new[] { ready, different }, out _, out _));
        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(unavailable, new[] { unavailable, unavailable }, out _, out _));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(unavailable, "world"));

        Assert.IsTrue(SimulationAgreementPolicy.TryDecide(ready, new[] { ready, ready }, out string enabled, out _));
        Assert.AreEqual(cohortKey + ";world", enabled);
        Assert.IsTrue(SimulationAgreementPolicy.Accepts(ready, enabled));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(legacy, enabled));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(ready, "world"));
    }

    [TestMethod]
    public void AiBuildingAccessUsesOneAgreedListEvenWhenOnePeerCannotInstallIt()
    {
        const string baseline = "world=r1";
        string key = SimulationAgreementPolicy.AiBuildingAccessKey(new string('a', 64));
        string ready = baseline + ";" + key + "=o1";
        string unavailable = baseline + ";" + key + "=o0";
        string changed = baseline + ";" + SimulationAgreementPolicy.AiBuildingAccessKey(new string('b', 64)) + "=o1";

        Assert.IsTrue(SimulationAgreementPolicy.TryDecide(ready, new[] { ready, ready }, out string enabled, out _));
        Assert.IsTrue(SimulationAgreementPolicy.Accepts(ready, enabled));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(unavailable, enabled));
        Assert.IsTrue(SimulationAgreementPolicy.TryDecide(ready, new[] { ready, unavailable }, out string fallback, out _));
        var fallbackEntries = fallback.Split(';');
        Assert.IsTrue(System.Array.Exists(fallbackEntries, SimulationAgreementPolicy.IsVanillaAiBuildingAccessDecision));
        CollectionAssert.DoesNotContain(fallbackEntries, key);
        Assert.IsTrue(SimulationAgreementPolicy.Accepts(ready, fallback));
        Assert.IsTrue(SimulationAgreementPolicy.Accepts(unavailable, fallback));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(changed, fallback));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(baseline, fallback));
        Assert.IsTrue(SimulationAgreementPolicy.MatchesAiBuildingAccessDecision(unavailable, enabled));
        Assert.IsTrue(SimulationAgreementPolicy.MatchesAiBuildingAccessDecision(unavailable, fallback));
        Assert.IsFalse(SimulationAgreementPolicy.MatchesAiBuildingAccessDecision(changed, fallback));
        Assert.IsFalse(SimulationAgreementPolicy.MatchesAiBuildingAccessDecision(baseline, fallback));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(ready, "world"));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(ready, fallback + ";" + key));
    }

    [TestMethod]
    public void AiBuildingAccessRequiresReportsAndRejectsUnequalOrMalformedLists()
    {
        const string baseline = "world=o1";
        string key = SimulationAgreementPolicy.AiBuildingAccessKey(new string('a', 64));
        string ready = baseline + ";" + key + "=o1";
        string changedKey = SimulationAgreementPolicy.AiBuildingAccessKey(new string('b', 64));
        string changed = baseline + ";" + changedKey + "=o1";

        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(ready, new[] { ready, null }, out _, out _, out bool waiting));
        Assert.IsTrue(waiting);
        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(ready, new[] { ready, changed }, out _, out string reason, out waiting));
        Assert.AreEqual(SimulationAgreementPolicy.AiBuildingAccessMismatch, reason);
        Assert.IsFalse(waiting);
        Assert.IsFalse(SimulationAgreementPolicy.TryDecide(baseline, new[] { baseline, ready }, out _, out reason));
        Assert.AreEqual(SimulationAgreementPolicy.AiBuildingAccessMismatch, reason);
        Assert.IsTrue(SimulationAgreementPolicy.HaveDifferentAiBuildingAccessReports(baseline, ready));
        Assert.IsFalse(SimulationAgreementPolicy.HaveDifferentAiBuildingAccessReports(ready, baseline + ";" + key + "=o0"));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(ready + ";" + changedKey + "=o1", key));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(baseline + ";" + key + "=r1", key));
        Assert.IsFalse(SimulationAgreementPolicy.Accepts(baseline + ";" + key + "x=o1", key));
    }

}
