using System;
using System.Collections.Generic;

namespace APIShared.Units.AiMilitary
{
    internal static unsafe class MeleeAttackPointEvaluation
    {
        internal const int Capacity = 500;
        internal const int RecordSize = 12;
        internal const int UnreachableScore = 10000000;

        internal static AttackCandidateSnapshot Read(IntPtr context, int listOffset)
        {
            if (context == IntPtr.Zero) return null;
            var first = (int*)((byte*)context.ToPointer() + listOffset);
            int firstBuildingTile = first[1];
            if (first[0] == 0)
                return new AttackCandidateSnapshot(0, firstBuildingTile, Array.Empty<CandidateRecord>());

            var records = new List<CandidateRecord>();
            for (int index = 0; index < Capacity; index++)
            {
                int* record = first + index * (RecordSize / sizeof(int));
                // Native clears only the approach field at the terminator. Its other fields are stale,
                // except that the consumer still reads the first building field even with no records.
                if (record[0] == 0)
                    return new AttackCandidateSnapshot(index, firstBuildingTile, records.ToArray());
                records.Add(new CandidateRecord(record[0], record[1], record[2]));
            }
            return new AttackCandidateSnapshot(-1, firstBuildingTile, records.ToArray());
        }

        internal static MeleeAttackPointResult Evaluate(AttackCandidateSnapshot snapshot,
            bool matchingSearch, long commandReturn, bool targetIdentityValid, int buildingId,
            int tileCapacity, Func<int, int> getBuildingAtTile, Func<int, int, bool> isCardinalPair)
        {
            if (snapshot == null || snapshot.TerminatorAt < 0 || !matchingSearch ||
                commandReturn != 1 || !targetIdentityValid)
                return MeleeAttackPointResult.Unknown;
            if (snapshot.Records.Length == 0)
                return snapshot.FirstBuildingTile == 0
                    ? MeleeAttackPointResult.NoAttackPoint : MeleeAttackPointResult.Unknown;

            CandidateRecord first = snapshot.Records[0];
            if (first.ApproachTile <= 0 || first.ApproachTile >= tileCapacity)
                return MeleeAttackPointResult.Unknown;
            if (snapshot.FirstBuildingTile == 0) return MeleeAttackPointResult.NoAttackPoint;
            if (first.BuildingTile < 0 || first.BuildingTile >= tileCapacity ||
                first.Score >= UnreachableScore || getBuildingAtTile(first.BuildingTile) != buildingId ||
                !isCardinalPair(first.ApproachTile, first.BuildingTile))
                return MeleeAttackPointResult.Unknown;
            return MeleeAttackPointResult.AttackPoint;
        }

        internal sealed class AttackCandidateSnapshot
        {
            internal readonly int TerminatorAt, FirstBuildingTile;
            internal readonly CandidateRecord[] Records;

            internal AttackCandidateSnapshot(int terminatorAt, int firstBuildingTile, CandidateRecord[] records)
            { TerminatorAt = terminatorAt; FirstBuildingTile = firstBuildingTile; Records = records; }

            internal bool SameRecords(AttackCandidateSnapshot other)
            {
                if (other == null || TerminatorAt != other.TerminatorAt ||
                    FirstBuildingTile != other.FirstBuildingTile || Records.Length != other.Records.Length)
                    return false;
                for (int i = 0; i < Records.Length; i++)
                    if (!Records[i].Equals(other.Records[i])) return false;
                return true;
            }
        }

        internal readonly struct CandidateRecord : IEquatable<CandidateRecord>
        {
            internal readonly int ApproachTile, BuildingTile, Score;

            internal CandidateRecord(int approachTile, int buildingTile, int score)
            { ApproachTile = approachTile; BuildingTile = buildingTile; Score = score; }

            public bool Equals(CandidateRecord other) =>
                ApproachTile == other.ApproachTile && BuildingTile == other.BuildingTile && Score == other.Score;
        }
    }
}
