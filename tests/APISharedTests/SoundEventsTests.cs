using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Audio;
using APIShared.Events;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class SoundEventsTests
    {
        private static SoundContext Context(float volume = 1f) => new SoundContext(180, volume, .3f, SoundPlaybackKind.Spatial, SoundSituation.ArabianIdleSwordDraw, 21, 42);
        private static Func<int, bool> Valid = id => id >= 0 && id < 500;
        [TestMethod]
        public void OrderedFactorsReplacementPanAndOwnerStateCompose()
        {
            var registry = new InterceptionEvent<SoundPreEventArgs, SoundPostEventArgs>();
            var order = new List<string>(); SoundPostEventArgs result = null;
            registry.TryRegister("z", "last", a => { order.Add("z"); a.MultiplyVolume(2); a.ReplaceSound(179); a.SetPan(-.5f); a.State = "z"; }, p => { result = p; Assert.AreEqual("z", p.State); }, out _, 1);
            registry.TryRegister("b", "first", a => { order.Add("b"); a.MultiplyVolume(.25f); a.ReplaceSound(145); a.State = "b"; }, p => Assert.AreEqual("b", p.State), out _);
            float volume = 0; int sound = -1; float pan = 0;
            SoundEvents.Dispatch(Context(1.6f), true, Valid, (id,v,p) => { sound=id; volume=v; pan=p; }, registry);
            CollectionAssert.AreEqual(new[] { "b", "z" }, order);
            Assert.AreEqual(.8f, volume); Assert.AreEqual(179,sound); Assert.AreEqual(-.5f,pan);
            Assert.IsFalse(result.WasSuppressed); Assert.IsTrue(result.Unstoppable); Assert.AreEqual(180,result.Context.OriginalSoundId);
        }
        [TestMethod]
        public void StickySuppressionAndThrowingMutationsRollback()
        {
            var registry = new InterceptionEvent<SoundPreEventArgs, SoundPostEventArgs>();
            registry.TryRegister("a", "broken", a => { a.MultiplyVolume(.25f); a.ReplaceSound(179); a.SkipOriginalFunction=true; a.State="broken"; throw new Exception(); }, p => Assert.IsNull(p.State), out _);
            registry.TryRegister("b", "good", a => { Assert.AreEqual(1f,a.VolumeFactor); Assert.AreEqual(180,a.SoundId); Assert.IsFalse(a.SkipOriginalFunction); a.SkipOriginalFunction=true; }, null, out _);
            SoundPostEventArgs result=null;
            registry.TryRegister("c", "later", a => a.SkipOriginalFunction=false, p => result=p, out _);
            int calls=0; SoundEvents.Dispatch(Context(),false,Valid,(id,v,p)=>calls++,registry);
            Assert.AreEqual(0,calls); Assert.IsTrue(result.WasSuppressed); Assert.AreEqual(1L,registry.CallbackFailures);
        }
        [TestMethod]
        public void InvalidGainReplacementAndPanDoNotLeakPartialChanges()
        {
            foreach (Action<SoundPreEventArgs> invalid in new Action<SoundPreEventArgs>[] {
                a=>a.MultiplyVolume(float.NaN), a=>a.MultiplyVolume(float.PositiveInfinity), a=>a.MultiplyVolume(-1),
                a=>a.MultiplyVolume(float.MaxValue), a=>a.ReplaceSound(-1), a=>a.ReplaceSound(10001),
                a=>a.SetPan(float.NaN), a=>a.SetPan(1.1f) })
            {
                var registry=new InterceptionEvent<SoundPreEventArgs,SoundPostEventArgs>();
                registry.TryRegister("a","bad",a=> { a.ReplaceSound(179); a.SetPan(-1); invalid(a); },null,out _);
                SoundEvents.Dispatch(Context(2),false,Valid,(id,v,p)=> { Assert.AreEqual(180,id); Assert.AreEqual(2f,v); Assert.AreEqual(.3f,p); },registry);
                Assert.AreEqual(1L,registry.CallbackFailures);
            }
        }
        [TestMethod]
        public void ZeroUnityAndQuarterFactorsAndNoObserversPreserveOriginalCallCount()
        {
            foreach(float factor in new[]{0f,1f,.25f})
            {
                var registry=new InterceptionEvent<SoundPreEventArgs,SoundPostEventArgs>();
                registry.TryRegister("a","gain",a=>a.MultiplyVolume(factor),null,out _);
                int calls=0; SoundEvents.Dispatch(Context(1.6f),false,Valid,(id,v,p)=> { calls++; Assert.AreEqual(1.6f*factor,v); },registry);
                Assert.AreEqual(1,calls);
            }
            SoundEvents.Dispatch(Context(),false,Valid,(id,v,p)=> { Assert.AreEqual(180,id); Assert.AreEqual(1f,v); Assert.AreEqual(.3f,p); },new InterceptionEvent<SoundPreEventArgs,SoundPostEventArgs>());
        }
        [TestMethod]
        public void ActivationSnapshotDuplicatesFrozenArgsAndRecursion()
        {
            var registry=new InterceptionEvent<SoundPreEventArgs,SoundPostEventArgs>();
            var handle=new SoundRegistration(); int pres=0,posts=0,calls=0; SoundPreEventArgs held=null;
            Assert.IsTrue(registry.TryRegister("a","toggle",a=> { pres++; held=a; handle.SetEnabled(false); SoundEvents.Dispatch(Context(),false,Valid,(id,v,p)=>calls++,registry); },p=>posts++,out _,isActive:()=>handle.Enabled));
            Assert.IsFalse(registry.TryRegister("a","toggle",a=>{},null,out _));
            SoundEvents.Dispatch(Context(),false,Valid,(id,v,p)=>calls++,registry);
            Assert.AreEqual(1,pres); Assert.AreEqual(1,posts); Assert.AreEqual(2,calls);
            Assert.ThrowsExactly<InvalidOperationException>(()=>held.MultiplyVolume(2));
            SoundEvents.Dispatch(Context(),false,Valid,(id,v,p)=>calls++,registry); Assert.AreEqual(1,pres);
            handle.SetEnabled(true); SoundEvents.Dispatch(Context(),false,Valid,(id,v,p)=>calls++,registry); Assert.AreEqual(2,pres);
        }
        [TestMethod]
        public void OriginalExceptionPropagatesWithoutPostAndPostFailureIsIsolated()
        {
            var registry=new InterceptionEvent<SoundPreEventArgs,SoundPostEventArgs>(); int posts=0;
            registry.TryRegister("a","observe",null,p=> { posts++; throw new Exception(); },out _);
            registry.TryRegister("b","observe",null,p=>posts++,out _);
            Assert.ThrowsExactly<InvalidOperationException>(()=>SoundEvents.Dispatch(Context(),false,Valid,(id,v,p)=>throw new InvalidOperationException(),registry));
            Assert.AreEqual(0,posts);
            SoundEvents.Dispatch(Context(),false,Valid,(id,v,p)=>{},registry);Assert.AreEqual(2,posts);Assert.AreEqual(1L,registry.CallbackFailures);
        }
        [TestMethod]
        public void ContextNeverInventsAttributionAndExplicitRecordsIgnoreStaleCoordinates()
        {
            var record=new short[21]; record[0]=16;record[3]=180;record[1]=21;record[2]=42;record[11]=100;record[12]=64;
            var context=SoundContextPolicy.Read(record,0,180,1,0);
            Assert.AreEqual(SoundPlaybackKind.Explicit,context.Kind);Assert.IsNull(context.UnitType);Assert.IsNull(context.TileX);
            record[11]=record[12]=-1;record[13]=1;context=SoundContextPolicy.Read(record,0,180,1,0);
            Assert.AreEqual(SoundPlaybackKind.SpatialUnattenuated,context.Kind);Assert.AreEqual(21,context.TileX.Value);Assert.IsNull(context.UnitType);
        }

        [TestMethod]
        [DoNotParallelize]
        public void MeleePainUsesExistingPlaybackDemandAndNeverIdentifiesAUnit()
        {
            Assert.IsTrue(SoundSourceSelection.TryCreate(null, new[] { SoundSituation.MeleePain }, out var selection, out _));
            CollectionAssert.AreEqual(new[] { "MeleePain.Source01", "MeleePain.Source02" }, new List<string>(selection.SourceKeys));
            Assert.IsTrue(selection.HasPlaybackSource());
            Assert.IsFalse(selection.HasNativeSource());
            Assert.IsFalse(SoundSourceEvents.TryRegister("tests", "melee-pain", IgnoreNativeSound, selection, out _, out _));
            var allowed = SoundReturnFilter.ForCatalog(0, true);
            var unavailable = SoundReturnFilter.ForCatalog(0);
            var registration = new SoundRegistration(selection);
            SoundNativeDemand.Playback.Attach(registration);
            bool wasReady = SoundContextPolicy.Active;
            try
            {
                SoundContextPolicy.SetReady(true);
                var registry = new InterceptionEvent<SoundPreEventArgs, SoundPostEventArgs>();
                registry.TryRegister("tests", "melee-pain", a => {
                    if (a.Context.Situation == SoundSituation.MeleePain) a.SkipOriginalFunction = true;
                }, null, out _);
                int ordinaryCalls = 0;
                foreach (var source in SoundSources.All)
                {
                    if (source.PlaybackSituation != SoundSituation.MeleePain) continue;
                    Assert.IsTrue(allowed.Contains((ulong)source.ReturnRva));
                    Assert.IsFalse(unavailable.Contains((ulong)source.ReturnRva));
                    Assert.IsFalse(SoundNativeDemand.SourceWants(source.Index));
                    foreach (int effect in source.Effects)
                    {
                        var record = new short[SoundContextPolicy.RecordWords];
                        record[0] = 16; record[3] = (short)effect; record[11] = record[12] = -1;
                        var ordinary = SoundContextPolicy.Read(record, 0, effect, 1, 0);
                        Assert.AreEqual(SoundSituation.Unknown, ordinary.Situation);
                        SoundEvents.Dispatch(ordinary, false, Valid, (id, volume, pan) => ordinaryCalls++, registry);
                        Assert.IsTrue(SoundContextPolicy.TryMark(record, source));
                        var marked = SoundContextPolicy.Read(record, 0, effect, 1, 0);
                        Assert.AreEqual(SoundSituation.MeleePain, marked.Situation);
                        Assert.AreEqual(SituationEvidence.NativeAudited, marked.SituationEvidence);
                        Assert.IsNull(marked.UnitType);
                        SoundEvents.Dispatch(marked, false, Valid, (id, volume, pan) => Assert.Fail("Marked pain was not suppressed."), registry);
                    }
                }
                Assert.AreEqual(8, ordinaryCalls);
                registration.SetEnabled(false);
                Assert.IsFalse(allowed.Contains(0x196E17));
                Assert.IsFalse(allowed.Contains(0x196F68));
            }
            finally
            {
                registration.SetEnabled(false);
                SoundContextPolicy.SetReady(wasReady);
            }
        }

        private static void IgnoreNativeSound(ref SoundSourceArgs args) { }

        [TestMethod]
        [DoNotParallelize]
        public void ProjectilePainRequiresTheExactCueAndLivingVictim()
        {
            Assert.IsTrue(SoundSourceSelection.TryCreate(null, new[] { SoundSituation.ProjectilePain }, out var selection, out _));
            CollectionAssert.AreEqual(new[] { "ProjectilePain" }, new List<string>(selection.SourceKeys));
            Assert.IsFalse(selection.HasNativeSource());
            Assert.IsTrue(SoundSources.TryGet(0x193851, out var source));
            Assert.IsFalse(SoundSources.TryGet(0x19381B, out _)); // Wood.
            Assert.IsFalse(SoundSources.TryGet(0x1933F0, out _)); // Special reaction.
            var active = SoundReturnFilter.ForCatalog(0, projectilePainReady: true);
            var unavailable = SoundReturnFilter.ForCatalog(0, meleePainReady: true);
            var registration = new SoundRegistration(selection);
            SoundNativeDemand.Playback.Attach(registration);
            bool wasReady = SoundContextPolicy.Active;
            try
            {
                SoundContextPolicy.SetReady(true);
                var origins = source.VariantReturns;
                for (int i = 0; i < origins.Length; i++)
                {
                    int origin = origins[i], effect = source.Effects[i];
                    Assert.IsTrue(SoundSources.TryGet(origin, out var variant));
                    Assert.AreSame(source, variant);
                    Assert.IsTrue(variant.AcceptsAt(origin, effect));
                    Assert.IsFalse(variant.AcceptsAt(origin, source.Effects[(i + 1) % origins.Length]));
                    Assert.IsTrue(active.Contains((ulong)origin));
                    Assert.IsFalse(unavailable.Contains((ulong)origin));
                    var record = new short[SoundContextPolicy.RecordWords];
                    record[0] = 16; record[3] = (short)effect; record[11] = record[12] = -1;
                    Assert.IsTrue(SoundContextPolicy.TryMark(record, variant));
                    var context = SoundContextPolicy.Read(record, 0, effect, 1, 0);
                    Assert.AreEqual(SoundSituation.ProjectilePain, context.Situation);
                    Assert.AreEqual(source.Key, context.SourceKey);
                    Assert.IsNull(context.UnitType);
                }
                Assert.IsTrue(SoundContextPolicy.ProjectileVictimAddressMatches(0x180000000, 1, 0x180000AEC));
                Assert.IsFalse(SoundContextPolicy.ProjectileVictimAddressMatches(0x180000000, 1, 0x180000490));
                Assert.IsFalse(SoundContextPolicy.ProjectileVictimAddressMatches(ulong.MaxValue, 1, 0));
                Assert.IsTrue(SoundContextPolicy.ProjectileVictimCanCry(1, 7, 0, 17, 23, 17, 23));
                Assert.IsFalse(SoundContextPolicy.ProjectileVictimCanCry(0, 7, 1, 17, 23, 17, 23));
                Assert.IsFalse(SoundContextPolicy.ProjectileVictimCanCry(-1, 7, 0, 17, 23, 17, 23));
                Assert.IsFalse(SoundContextPolicy.ProjectileVictimCanCry(1, 7, 1, 17, 23, 17, 23));
                Assert.IsFalse(SoundContextPolicy.ProjectileVictimCanCry(1, 0, 0, 17, 23, 17, 23));
                Assert.IsFalse(SoundContextPolicy.ProjectileVictimCanCry(1, 7, 0, 17, 24, 17, 23));
                registration.SetEnabled(false);
                foreach (int origin in origins) Assert.IsFalse(active.Contains((ulong)origin));
            }
            finally
            {
                registration.SetEnabled(false);
                SoundContextPolicy.SetReady(wasReady);
            }
        }
    }
}
