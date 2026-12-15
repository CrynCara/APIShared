using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using APIShared.Economy;
using APIShared.Modifiers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass,DoNotParallelize]
public sealed class PopularityModifierTests
{
    [TestMethod]
    public void ExtendedVarietyInheritsFourTypePolicyAndReportsTheSameEffectiveContribution()
    {
        const PopularitySource four = PopularitySource.FoodVarietyPopModifierFourTypes;
        const PopularitySource five = PopularitySource.FoodVarietyPopModifierFiveOrMoreTypes;
        string owner = Guid.NewGuid().ToString();
        Assert.IsTrue(PopularityOverrides.TryRegister(owner, "four", out var baseline, out _));
        Assert.IsTrue(PopularityOverrides.TryRegister(owner, "five", out var extended, out _, 10));

        void Check(int role, int count, int expected)
        {
            var selection = PopularitySelection.ForKind(role);
            Assert.AreEqual(expected, PopularitySelection.ResolveFoodVariety(75, selection, count));
            var parameters = new APIShared.ScriptExtenderFixes.PopularityParameters(new SHCDESE.GameGlobals.GameGlobalsManager());
            var report = new APIShared.ScriptExtenderFixes.PopularityReport
                { FoodTypes = 4, Population = 10, FoodAvailable = 4, Variety = 75, Rations = 25, Food = 100, Total = 125 };
            var corrected = report.Correct(parameters.Refresh(selection, count), selection);
            Assert.AreEqual(expected, corrected.Variety);
            Assert.AreEqual(25 + expected, corrected.Food);
            Assert.AreEqual(50 + expected, corrected.Total);
        }

        try
        {
            Check(1, 4, 75);
            Check(1, 5, 100);
            Check(1, 6, 125);
            Check(1, 12, 275);
            Assert.AreEqual(75, PopularitySelection.ResolveFoodVariety(50, PopularitySelection.ForKind(1), 5));
            baseline.SetContributions(null, 0.1m, 1.7m);
            Check(1, 5, 78);
            Check(1, 6, 80);
            Check(1, 12, 95);
            Check(2, 5, 118);
            Check(2, 6, 160);
            Assert.AreEqual(3.1m.ToString("0.#"),
                APIShared.ScriptExtenderFixes.PopularityPresentation.FoodPoints(78));

            baseline.SetContributions(null, 0.5m, 0);
            Check(1, 4, 75);
            Check(1, 5, 88);
            Check(1, 6, 100);
            Check(1, 12, 175);
            Check(2, 4, 75);
            Check(2, 5, 75);
            Check(2, 6, 75);
            Check(2, 12, 75);
            Assert.AreEqual(3.5m.ToString("0.#"),
                APIShared.ScriptExtenderFixes.PopularityPresentation.FoodPoints(88));

            baseline.SetContributions(new Dictionary<PopularitySource, PopularityOverrideValues> { [four] = new(0, -2) }, 0.5m, 0);
            Check(1, 5, 13);
            Check(2, 5, -50);
            Check(1, 4, 0);
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => baseline.SetContributions(null, 0.25m, null));
            Check(1, 5, 13);
            extended.SetModifiers(new Dictionary<PopularitySource, PopularityModifierValues>
                { [five] = new(ValueModifierContribution.FixedValue(2), ValueModifierContribution.Factor(2)) }, null, 0);
            Check(1, 5, 50);
            Check(2, 5, -100);
            Check(2, 4, -50);
            extended.SetModifiers(null, 1, null);
            Check(1, 5, 25);
            Check(2, 6, -50);
        }
        finally
        {
            baseline.SetContributions(null);
            extended.SetContributions(null);
        }
    }

    [TestMethod]
    public void OrdinaryFixedAndFactorPoliciesComposeByStageAndPreserveRoleAndLegacyOutputs()
    {
        string owner=Guid.NewGuid().ToString();var source=PopularitySource.RationsPopModifierNone;
        PopularityOverrides.TryRegister(owner,"before",out var before,out _,0);
        PopularityOverrides.TryRegister(owner,"fixed",out var fixedValue,out _,10);
        PopularityOverrides.TryRegister(owner,"after",out var after,out _,20);
        try {
            before.SetModifiers(new Dictionary<PopularitySource,PopularityModifierValues>{{source,new PopularityModifierValues(ValueModifierContribution.Factor(2),ValueModifierContribution.None)}});
            fixedValue.SetContributions(new Dictionary<PopularitySource,PopularityOverrideValues>{{source,new PopularityOverrideValues(-3,4)}});
            after.SetModifiers(new Dictionary<PopularitySource,PopularityModifierValues>{{source,new PopularityModifierValues(ValueModifierContribution.Factor(1.5m,ValueModifierStage.AfterFixedValue),ValueModifierContribution.None)}});
            Assert.AreEqual(-125,PopularitySelection.Resolve(-200,PopularitySelection.ForKind(1),(int)source));
            Assert.AreEqual(100,PopularitySelection.Resolve(-200,PopularitySelection.ForKind(2),(int)source));
            Assert.AreEqual(-200,PopularitySelection.Resolve(-200,PopularitySelection.ForKind(0),(int)source));
            fixedValue.SetContributions(null);
            Assert.AreEqual(-600,PopularitySelection.Resolve(-200,PopularitySelection.ForKind(1),(int)source));
            before.SetContributions(null);after.SetContributions(null);
            Assert.AreEqual(-200,PopularitySelection.Resolve(-200,PopularitySelection.ForKind(1),(int)source));
        }finally{before.SetContributions(null);fixedValue.SetContributions(null);after.SetContributions(null);}
    }
    [TestMethod]
    public void FearAbsoluteLegacyCoefficientAndOptInFactorsRemainDistinct()
    {
        string owner=Guid.NewGuid().ToString();
        FearPopularity.TryRegister(owner,"before",out var before,out _,0);
        FearPopularity.TryRegister(owner,"legacy",out var legacy,out _,10);
        FearPopularity.TryRegister(owner,"after",out var after,out _,20);
        try {
            before.SetFactor(2);legacy.SetMultiplier(1.1m);after.SetFactor(1.5m,ValueModifierStage.AfterFixedValue);
            Assert.AreEqual(225,FearPopularity.Multiply(25,5)); // legacy six whole points, then *1.5
            Assert.AreEqual(-225,FearPopularity.Multiply(25,-5));
            Assert.AreEqual(0,FearPopularity.Multiply(25,0));
            // Warm the full sampling routine: first-use tiered JIT/harness allocations are not
            // per-read allocations. The neighboring targeted-policy test uses the same warm-up contract.
            for(int i=0;i<4;i++)MeasureCommonFearReads(out _);
            long allocated=MeasureCommonFearReads(out int checksum);
            Assert.AreEqual(225*10000,checksum,"Every sampled read must execute the configured plan.");
            Assert.AreEqual(0L,allocated,"Compiled common-level fear plans allocate nothing per read.");
            legacy.SetMultiplier(null);
            Assert.AreEqual(375,FearPopularity.Multiply(25,5));
            after.SetMultiplier(null);before.SetMultiplier(null);
            Assert.AreEqual(85,FearPopularity.Multiply(17,5));
            before.SetLevelModifiers(new Dictionary<int,PopularityModifierValues>{{3,new PopularityModifierValues(ValueModifierContribution.FixedValue(-2),ValueModifierContribution.Factor(2))}});
            Assert.AreEqual(-50,FearPopularity.MultiplyTargeted(25,3,PopularitySelection.ForKind(1)));
            Assert.AreEqual(150,FearPopularity.MultiplyTargeted(25,3,PopularitySelection.ForKind(2)));
            Assert.AreEqual(75,FearPopularity.Multiply(25,3));
            Assert.ThrowsExactly<ArgumentException>(()=>before.SetLevelModifiers(new Dictionary<int,PopularityModifierValues>{{0,default}}));
            Assert.AreEqual(-50,FearPopularity.MultiplyTargeted(25,3,PopularitySelection.ForKind(1)));
        }finally{before.SetMultiplier(null);legacy.SetMultiplier(null);after.SetMultiplier(null);}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureCommonFearReads(out int checksum)
    {
        long before=GC.GetAllocatedBytesForCurrentThread();
        checksum=0;
        for(int i=0;i<10000;i++)checksum+=FearPopularity.Multiply(25,5);
        return GC.GetAllocatedBytesForCurrentThread()-before;
    }
    [TestMethod]
    public void SupersededLegacyOverflowDoesNotDiscardLaterFixedOrStagedFactors()
    {
        string owner=Guid.NewGuid().ToString();
        FearPopularity.TryRegister(owner,"overflow",out var overflow,out _,0);
        FearPopularity.TryRegister(owner,"winner",out var winner,out _,10);
        FearPopularity.TryRegister(owner,"after",out var after,out _,20);
        try {
            overflow.SetMultiplier(decimal.MaxValue);
            winner.SetLevelContributions(new Dictionary<int,int>{{5,3}});
            after.SetFactor(2,ValueModifierStage.AfterFixedValue);
            Assert.AreEqual(150,FearPopularity.Multiply(25,5));
            Assert.AreEqual(-125,FearPopularity.Multiply(25,-5),"A winning overflowing legacy coefficient retains its original fallback.");
            winner.SetLevelModifiers(new Dictionary<int,PopularityModifierValues>{{-5,new PopularityModifierValues(ValueModifierContribution.FixedValue(decimal.MinValue),ValueModifierContribution.None)}});
            Assert.AreEqual(PopularityModifierMath.MinimumPoints*25,FearPopularity.MultiplyTargeted(25,-5,PopularitySelection.ForKind(1)));
        }finally{overflow.SetMultiplier(null);winner.SetMultiplier(null);after.SetMultiplier(null);}
    }
}
