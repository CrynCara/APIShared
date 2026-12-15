using System;
using APIShared.Buildings;
using APIShared.Multiplayer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

namespace APISharedTests
{
    [TestClass]
    public sealed class AiBuildingAccessRegistrationTests
    {
        [TestMethod]
        public void ContributionsAreCopiedUnionedAndWithdrawnIndependently()
        {
            var registry = new AiBuildingAccessRegistry();
            Assert.IsTrue(registry.TryRegister("first", "access", out var first, out _));
            Assert.IsTrue(registry.TryRegister("second", "access", out var second, out _));
            Assert.IsFalse(registry.TryRegister("first", "access", out _, out _));
            Assert.IsNull(registry.Requested.Digest);

            var types = new[] { eStructs.STRUCT_STABLES };
            Assert.IsTrue(registry.TrySetTypes(first, types, out _));
            var stables = registry.Requested;
            types[0] = eStructs.STRUCT_WELL;
            Assert.AreSame(stables, registry.Requested);

            Assert.IsTrue(registry.TrySetTypes(second,
                new[] { eStructs.STRUCT_STABLES, eStructs.STRUCT_HOVEL, eStructs.STRUCT_STABLES }, out _));
            Assert.AreSame(stables, registry.Requested);
            Assert.IsTrue(registry.TrySetTypes(first, null, out _));
            Assert.AreSame(stables, registry.Requested);
            Assert.IsTrue(registry.TrySetTypes(second, Array.Empty<eStructs>(), out _));
            Assert.IsNull(registry.Requested.Digest);
            Assert.IsNotNull(stables.Digest);
        }

        [TestMethod]
        public void InvalidContributionKeepsTheLastValidSelection()
        {
            var registry = new AiBuildingAccessRegistry();
            Assert.IsTrue(registry.TryRegister("first", "access", out var handle, out _));
            Assert.IsTrue(registry.TrySetTypes(handle, new[] { eStructs.STRUCT_STABLES }, out _));
            var old = registry.Requested;
            foreach (var invalid in new[] { eStructs.STRUCT_NULL, eStructs.STRUCT_GARDEN_SMALL, eStructs.STRUCT_ARMOURY })
            {
                Assert.IsFalse(registry.TrySetTypes(handle, new[] { eStructs.STRUCT_WELL, invalid }, out var reason));
                Assert.IsFalse(string.IsNullOrEmpty(reason));
                Assert.AreSame(old, registry.Requested);
            }
        }

        [TestMethod]
        public void AgreementDigestDependsOnlyOnTheEffectiveSet()
        {
            Assert.IsTrue(AiBuildingAccessSelection.TryCreate(
                new[] { eStructs.STRUCT_STABLES, eStructs.STRUCT_WELL }, out var first, out _));
            Assert.IsTrue(AiBuildingAccessSelection.TryCreate(
                new[] { eStructs.STRUCT_WELL, eStructs.STRUCT_STABLES, eStructs.STRUCT_GARDEN, eStructs.STRUCT_TRADEPOST },
                out var second, out _));
            Assert.AreEqual(first.Digest, second.Digest);
            Assert.AreEqual(64, first.Digest.Length);
            Assert.IsTrue(AiBuildingAccessSelection.TryCreate(
                new[] { eStructs.STRUCT_WELL }, out var wellOnly, out _));
            Assert.AreNotEqual(first.Digest, wellOnly.Digest);
        }

        private sealed class UnformattableFault : Exception
        {
            public override string ToString() => throw new InvalidOperationException("formatter failed");
        }

        [TestMethod]
        public void RuntimeFaultKeepsDiagnosticWhenConsumerExceptionFormattingThrows()
        {
            Assert.AreEqual(string.Empty, SimulationAgreement.FormatFaultException(null));
            StringAssert.Contains(SimulationAgreement.FormatFaultException(new InvalidOperationException("detail")), "detail");
            StringAssert.Contains(SimulationAgreement.FormatFaultException(new UnformattableFault()), "UnformattableFault");
        }

        [TestMethod]
        public void RuntimeFaultDetailsAreCorrelatedWithoutChangingLegacyStopAuthority()
        {
            var receipt = new SimulationAgreement.Receipt
            {
                Lobby = 10, Round = 21, Roster = "1:201,2:202", Local = 201, Host = 201,
                Peers = new ulong[] { 201, 202 },
                LobbyPlayers = new System.Collections.Generic.Dictionary<int, ulong> { [1] = 201, [2] = 202 }
            };
            var attempt = new SimulationAgreement.Attempt { Session = 31, Epoch = 3, Decision = receipt };
            var packet = new SimulationAgreementPacket
            {
                Lobby = 10, Round = 21, Roster = receipt.Roster, Operation = SimulationAgreementPacket.Fault, Data = "3"
            };
            Assert.IsTrue(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            Assert.IsNull(SimulationAgreement.RecordPeerFaultDetails(attempt, 31, packet, 202));
            StringAssert.Contains(SimulationAgreement.PeerStopDiagnostic(attempt, 202), "faultRef=21/3/2 details=unavailable");

            packet.Data = SimulationAgreementPolicy.EncodeFaultDetails(3, "Pathfinding_Serp", "shift-queue", "tick-unavailable");
            // Legacy receivers and the new stop path both require an exact epoch value.
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            Assert.IsNull(SimulationAgreement.RecordPeerFaultDetails(attempt, 31, packet, 203));
            Assert.IsNull(SimulationAgreement.RecordPeerFaultDetails(attempt, 31, packet, 201));
            Assert.IsNull(SimulationAgreement.RecordPeerFaultDetails(attempt, 32, packet, 202));
            packet.Round++;
            Assert.IsNull(SimulationAgreement.RecordPeerFaultDetails(attempt, 31, packet, 202));
            packet.Round--;
            attempt.Epoch++;
            Assert.IsNull(SimulationAgreement.RecordPeerFaultDetails(attempt, 31, packet, 202));
            attempt.Epoch--;

            string reported = SimulationAgreement.RecordPeerFaultDetails(attempt, 31, packet, 202);
            Assert.AreEqual("SIMULATION_FAULT_PEER_DETAILS faultRef=21/3/2 owner=Pathfinding_Serp " +
                "feature=shift-queue reasonCode=tick-unavailable", reported);
            Assert.AreEqual(0, attempt.Faulted);
            Assert.IsNull(SimulationAgreement.RecordPeerFaultDetails(attempt, 31, packet, 202));
            StringAssert.Contains(SimulationAgreement.PeerStopDiagnostic(attempt, 202), "faultRef=21/3/2 owner=Pathfinding_Serp");
            packet.Data = "3";
            Assert.IsTrue(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));

            // A stop received before its details can still be correlated while the attempt exists.
            var stopping = new SimulationAgreement.Attempt { Session = 31, Epoch = 3, Decision = receipt, Faulted = 1 };
            packet.Data = SimulationAgreementPolicy.EncodeFaultDetails(3, "Pathfinding_Serp", "shift-queue", "tick-unavailable");
            Assert.AreEqual(reported, SimulationAgreement.RecordPeerFaultDetails(stopping, 31, packet, 202));
            Assert.AreEqual(1, stopping.Faulted);
            Assert.IsNull(SimulationAgreement.RecordPeerFaultDetails(null, null, packet, 202));
        }

        [TestMethod]
        public void LateNativeRejectionRequiresTheBoundPeerSessionEpochAndPreparation()
        {
            string failedToken = Guid.NewGuid().ToString("N");
            var receipt = new SimulationAgreement.Receipt
            {
                Lobby = 10, Round = 21, Roster = "1:201,2:202", Local = 201, Peers = new ulong[] { 201, 202 }
            };
            var attempt = new SimulationAgreement.Attempt
            {
                Session = 31, Epoch = 1, Decision = receipt, PreparationToken = failedToken
            };
            var packet = new SimulationAgreementPacket
            {
                Lobby = receipt.Lobby, Round = receipt.Round, Roster = receipt.Roster,
                Operation = SimulationAgreementPacket.NativeAdmissionFault,
                Data = SimulationAgreementPolicy.NativeAdmissionFaultIdentity(1, failedToken)
            };

            Assert.IsTrue(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            Assert.AreEqual(failedToken, SimulationAgreement.PendingFaultToken(receipt, 0, packet, 202));
            Assert.IsNull(SimulationAgreement.PendingFaultToken(receipt, receipt.Round, packet, 202));
            Assert.IsNull(SimulationAgreement.PendingFaultToken(receipt, 0, packet, 201));
            Assert.IsNull(SimulationAgreement.PendingFaultToken(receipt, 0, packet, 203));
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 201));
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 203));
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 32, packet, 202));
            packet.Lobby++;
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            packet.Lobby = receipt.Lobby;
            packet.Round++;
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            packet.Round = receipt.Round;
            packet.Roster = "1:201,2:203";
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            packet.Roster = receipt.Roster;
            attempt.PreparationToken = Guid.NewGuid().ToString("N");
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            attempt.PreparationToken = failedToken;
            attempt.Epoch = 2;
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            packet.Data = SimulationAgreementPolicy.NativeAdmissionFaultIdentity(2, failedToken);
            Assert.IsTrue(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
            Assert.IsNull(SimulationAgreement.PendingFaultToken(receipt, 0, packet, 202));
            attempt.PreparationToken = null;
            Assert.IsFalse(SimulationAgreement.MatchesBoundFault(attempt, 31, packet, 202));
        }
    }
}
