using APIShared.Events;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Core.Tests;

[TestClass]
public class InterceptionEventTests
{
    private sealed class Input : InterceptionPreEventArgs
    {
        internal int Captures;
        private int value;
        public int Value { get => value; set { CheckMutable(); this.value = value; } }
        internal override object Capture() { Captures++; return value; }
        internal override void Restore(object snapshot) => value = (int)snapshot;
    }
    private record Output(int Value, bool Skipped, object State);
    private static Output Post(Input a, object state) => new(a.Value, a.SkipOriginalFunction, state);

    [TestMethod]
    public void StateStorageIsAbsentForPreOnlyButAcceptedAndExplicitFactoryStayPaired()
    {
        var events = new InterceptionEvent<Input, Output>();
        events.TryRegister("a","pre",a=>a.State="not needed",null,out _);
        var invocation=events.Begin(new Input());
        Assert.AreEqual(0,invocation.States.Length);
        var postOnly=new InterceptionEvent<Input,Output>();int nullStates=0;
        postOnly.TryRegister("a","observe",null,p=>{Assert.IsNull(p.State);nullStates++;},out _,accepted:(a,state)=>{Assert.IsNull(state);nullStates++;});
        var postInvocation=postOnly.Begin(new Input());Assert.AreEqual(0,postInvocation.States.Length);
        postInvocation.NotifyAccepted();postInvocation.Complete(postInvocation.Pre,(pre,state)=>Post(pre,state));Assert.AreEqual(2,nullStates);
        int accepted=0,posts=0;
        events.TryRegister("b","accepted",a=>a.State="accepted",null,out _,accepted:(a,state)=>{Assert.AreEqual("accepted",state);accepted++;});
        events.TryRegister("c","post",null,p=>{Assert.IsNull(p.State);posts++;},out _);
        invocation=events.Begin(new Input());Assert.AreEqual(3,invocation.States.Length);invocation.NotifyAccepted();
        invocation.Complete(invocation.Pre,(pre,state)=>Post(pre,state));invocation.Complete(invocation.Pre,(pre,state)=>Post(pre,state));
        Assert.AreEqual(1,accepted);Assert.AreEqual(1,posts);
    }

    [TestMethod]
    public void DormantInternalSubscriptionsDoNotCreateDemandAndKeepPairedSnapshot()
    {
        bool active = false;
        int pre = 0, post = 0;
        var events = new InterceptionEvent<Input, Output>();
        events.TryRegister("internal", "optional", a => { pre++; active = false; }, _ => post++, out _,
            isActive: () => active);
        Assert.IsFalse(events.HasObservers);
        Assert.IsFalse(events.CanNotify);
        active = true;
        var invocation = events.Begin(new Input());
        Assert.IsFalse(events.CanNotify);
        Assert.IsTrue(invocation.HasPostObservers, "Disabling in Pre must not lose matching Post.");
        invocation.Complete(s => Post(invocation.Pre, s));
        Assert.AreEqual(1, pre);
        Assert.AreEqual(1, post);
        events.TryRegister("external", "always", null, _ => post++, out _);
        Assert.IsTrue(events.CanNotify, "Dormant internal callbacks cannot suppress public consumers.");
        var input = new Input();
        invocation = events.Begin(input);
        Assert.AreEqual(0, input.Captures, "Post-only observers need no rollback snapshots.");
        invocation.Complete(s => Post(input, s));
        Assert.AreEqual(2, post);
    }

    [TestMethod]
    public void StableOrderOwnerLocalIdsAndStickyVeto()
    {
        var events = new InterceptionEvent<Input, Output>();
        var calls = new List<string>();
        events.TryRegister("z", "same", a => { calls.Add("z"); a.SkipOriginalFunction = false; a.Value++; }, a => calls.Add("post-z"), out _);
        events.TryRegister("a", "same", a => { calls.Add("a"); a.SkipOriginalFunction = true; a.Value = 5; }, a => { Assert.IsTrue(a.Skipped); calls.Add("post-a"); }, out _);
        Assert.IsFalse(events.TryRegister("a", "same", _ => { }, null, out _));
        var invocation = events.Begin(new Input());
        Assert.AreEqual(6, invocation.Pre.Value);
        Assert.IsTrue(invocation.Pre.SkipOriginalFunction);
        invocation.Complete(s => Post(invocation.Pre, s));
        invocation.Complete(s => Post(invocation.Pre, s));
        CollectionAssert.AreEqual(new[] { "a", "z", "post-a", "post-z" }, calls);
    }

    [TestMethod]
    public void FailedPreRollsBackInputsVetoAndPrivateStateAndContinues()
    {
        var events = new InterceptionEvent<Input, Output>();
        object ownState = new object();
        events.TryRegister("a", "valid", a => { a.Value = 2; a.State = ownState; }, a => Assert.AreSame(ownState, a.State), out _);
        events.TryRegister("b", "throws", a => { Assert.IsNull(a.State); a.Value = 100; a.SkipOriginalFunction = true; a.State = new object(); throw new Exception(); },
            a => { Assert.IsNull(a.State); throw new Exception(); }, out _);
        bool finalPost = false;
        events.TryRegister("c", "last", a => { Assert.AreEqual(2, a.Value); Assert.IsFalse(a.SkipOriginalFunction); }, a => finalPost = true, out _);
        InterceptionDiagnostics.Error = (_, _) => throw new Exception("broken logger");
        try {
            var invocation = events.Begin(new Input());
            invocation.Complete(s => Post(invocation.Pre, s));
            Assert.IsTrue(finalPost);
            Assert.AreEqual(2L, events.CallbackFailures);
        } finally { InterceptionDiagnostics.Error = null; }
    }

    [TestMethod]
    public void RegistrationDuringPreJoinsNextInvocationAndNestedNotificationsAreSuppressed()
    {
        var events = new InterceptionEvent<Input, Output>();
        int pre = 0, post = 0, added = 0;
        events.TryRegister("a", "first", a => {
            pre++;
            var nested = events.Begin(new Input());
            nested.Complete(s => Post(nested.Pre, s));
            events.TryRegister("b", "added", _ => added++, _ => added++, out _);
        }, _ => post++, out _);
        var first = events.Begin(new Input());
        first.Complete(s => Post(first.Pre, s));
        Assert.AreEqual(1, pre); Assert.AreEqual(1, post); Assert.AreEqual(0, added);
        var second = events.Begin(new Input());
        second.Complete(s => Post(second.Pre, s));
        Assert.AreEqual(2, pre); Assert.AreEqual(2, post); Assert.AreEqual(2, added);
    }

    [TestMethod]
    public void FrozenAndCrossThreadSettersAreRejected()
    {
        var events = new InterceptionEvent<Input, Output>();
        events.TryRegister("a", "thread", a => {
            var exception = Task.Run(() => { try { a.Value = 1; return null; } catch (Exception e) { return e; } }).Result;
            Assert.IsInstanceOfType<InvalidOperationException>(exception);
        }, null, out _);
        var invocation = events.Begin(new Input());
        Assert.Throws<InvalidOperationException>(() => invocation.Pre.Value = 8);
        Assert.Throws<InvalidOperationException>(() => invocation.Pre.State = new object());
        Assert.Throws<InvalidOperationException>(() => invocation.Pre.SkipOriginalFunction = true);
    }

    [TestMethod]
    public void AcceptedRunsOnceAfterEveryPreWithFrozenFinalInputsAndDoesNotRunOnVeto()
    {
        var events = new InterceptionEvent<Input, Output>();
        int accepted = 0;
        events.TryRegister("a", "prepare", a => { a.Value = 2; a.State = 7; }, null, out _, accepted: (a, state) => {
            accepted++; Assert.AreEqual(5, a.Value); Assert.AreEqual(7, state);
            Assert.Throws<InvalidOperationException>(() => a.Value = 10);
        });
        events.TryRegister("b", "change", a => a.Value = 5, null, out _);
        var invocation = events.Begin(new Input());
        invocation.NotifyAccepted(); invocation.NotifyAccepted();
        Assert.AreEqual(1, accepted);
        events.TryRegister("c", "veto", a => a.SkipOriginalFunction = true, null, out _);
        invocation = events.Begin(new Input()); invocation.NotifyAccepted();
        Assert.AreEqual(1, accepted);
    }

    [TestMethod]
    public void ReentrantOriginalGetsIndependentInvocationAndCopiesShareCompletion()
    {
        var events = new InterceptionEvent<Input, Output>();
        int calls = 0, accepted = 0;
        var posts = new List<object>();
        events.TryRegister("a", "pair", a => a.State = ++calls, p => posts.Add(p.State), out _, accepted: (_, _) => accepted++);
        Assert.IsFalse(default(InterceptionEvent<Input, Output>.Invocation).IsActive);
        var outer = events.Begin(new Input());
        Assert.IsTrue(outer.IsActive);
        outer.NotifyAccepted();
        // An original that re-enters runs outside notification and is observed with its own State.
        Assert.IsTrue(events.CanNotify);
        var inner = events.Begin(new Input());
        var copy = inner;
        copy.NotifyAccepted(); inner.NotifyAccepted();
        copy.Complete(copy.Pre, Post);
        inner.Complete(inner.Pre, Post);
        outer.Complete(outer.Pre, Post);
        outer.NotifyAccepted();
        Assert.AreEqual(2, accepted);
        CollectionAssert.AreEqual(new object[] { 2, 1 }, posts);
    }

    private static object sink;
    private static readonly Output Cached = new(0, false, null);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static long Allocated(Action call)
    {
        for (int i = 0; i < 2000; i++) call();
        long best = long.MaxValue;
        for (int sample = 0; sample < 5; sample++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) call();
            best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return best;
    }

    [TestMethod]
    public void ObservedInvocationAllocatesNothingBeyondArgsCheckpointAndPairedState()
    {
        foreach (bool pre in new[] { false, true })
        {
            var events = new InterceptionEvent<Input, Output>();
            events.TryRegister("a", "observe", pre ? a => a.State = Cached : null, _ => { }, out _);
            long broker = Allocated(() => {
                var invocation = events.Begin(new Input());
                invocation.NotifyAccepted();
                if (invocation.HasPostObservers) invocation.Complete(invocation.Pre, (input, state) => Cached);
            });
            // The Post factory returns a cached result, so only the per-call args, a Pre
            // rollback checkpoint and paired State storage are expected. .NET 10 may
            // stack-allocate a non-escaping checkpoint, hence an upper bound.
            long payload = Allocated(() => {
                var input = new Input(); sink = input;
                if (pre) { sink = input.Capture(); sink = new object[1]; }
            });
            Console.WriteLine("BROKER_INVOCATION_ALLOC pre={0} broker={1} payload={2} calls=10000", pre, broker, payload);
            Assert.IsTrue(broker <= payload, $"pre={pre}: broker {broker} B exceeds payload {payload} B per 10000 calls.");
        }
    }

    [TestMethod]
    public void InstallationFailureAllowsRetryAndSuccessfulInstallOccursOnce()
    {
        int installs = 0;
        var events = new InterceptionEvent<Input, Output>(() => { if (++installs == 1) throw new Exception("unavailable"); });
        Assert.IsFalse(events.TryRegister("a", "one", _ => { }, null, out string reason));
        StringAssert.Contains(reason, "unavailable");
        Assert.IsTrue(events.TryRegister("a", "one", _ => { }, null, out _));
        Assert.IsTrue(events.TryRegister("b", "two", _ => { }, null, out _));
        Assert.AreEqual(2, installs);
    }

    [TestMethod]
    public void NullAndLatePrivateStatesRemainPairedAcrossFailureAndRetainedResults()
    {
        var events = new InterceptionEvent<Input, Output>();
        object marker = new object();
        bool supplyState = true;
        int accepted = 0, validated = 0;
        var retained = new List<Output>();
        events.TryRegister("a", "null", a => a.Value = 2,
            p => retained.Add(p), out _, accepted: (a, state) => {
                Assert.IsNull(state); accepted++;
                var nested = events.Begin(new Input());
                nested.Complete(nested.Pre, Post);
            }, finalValidation: (a, state) => { Assert.IsNull(state); validated++; return true; });
        events.TryRegister("b", "late", a => a.State = supplyState ? marker : null,
            p => retained.Add(p), out _, accepted: (a, state) => {
                Assert.AreSame(supplyState ? marker : null, state); accepted++;
            }, finalValidation: (a, state) => {
                Assert.AreSame(supplyState ? marker : null, state); validated++; return true;
            });
        events.TryRegister("c", "failed", a => { a.State = marker; a.Value = 99; throw new InvalidOperationException(); },
            p => { Assert.IsNull(p.State); retained.Add(p); }, out _,
            accepted: (a, state) => { Assert.IsNull(state); accepted++; },
            finalValidation: (a, state) => { Assert.IsNull(state); validated++; return true; });
        for (int call = 0; call < 2; call++)
        {
            supplyState = call == 0;
            var invocation = events.Begin(new Input());
            invocation.ValidateFinalInputs();
            invocation.NotifyAccepted(); invocation.NotifyAccepted();
            invocation.Complete(invocation.Pre, Post); invocation.Complete(invocation.Pre, Post);
            Assert.AreEqual(2, invocation.Pre.Value);
            Assert.Throws<InvalidOperationException>(() => invocation.Pre.State = marker);
        }
        Assert.AreEqual(6, accepted); Assert.AreEqual(6, validated);
        Assert.AreEqual(2L, events.CallbackFailures);
        Assert.AreEqual(6, retained.Count);
        Assert.AreSame(marker, retained[1].State, "Later null-state calls must not alter a retained completion.");
        foreach (int index in new[] { 0, 2, 3, 4, 5 }) Assert.IsNull(retained[index].State);
        foreach (Output output in retained) Assert.AreEqual(2, output.Value);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static long AllocatedByRepeatedCalls(Action call)
    {
        for (int index = 0; index < 256; index++) call();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 4096; index++) call();
        long after = GC.GetAllocatedBytesForCurrentThread();
        return after - before;
    }

    [TestMethod]
    public void NullPairedStateDoesNotAllocatePrivateStorage()
    {
        object marker = new object();
        var preOnly = new InterceptionEvent<Input, Output>();
        var pairedNull = new InterceptionEvent<Input, Output>();
        var pairedState = new InterceptionEvent<Input, Output>();
        Action<Input, object> accepted = (args, state) => { };
        preOnly.TryRegister("bench", "one", args => { }, null, out _);
        pairedNull.TryRegister("bench", "one", args => { }, null, out _, accepted: accepted);
        pairedState.TryRegister("bench", "one", args => args.State = marker, null, out _, accepted: accepted);
        void Invoke(InterceptionEvent<Input, Output> registry)
        {
            var invocation = registry.Begin(new Input());
            invocation.NotifyAccepted();
            invocation.Complete(invocation.Pre, Post);
        }
        long preBytes = AllocatedByRepeatedCalls(() => Invoke(preOnly));
        long nullBytes = AllocatedByRepeatedCalls(() => Invoke(pairedNull));
        long stateBytes = AllocatedByRepeatedCalls(() => Invoke(pairedState));
        long arrayBytes = AllocatedByRepeatedCalls(() => GC.KeepAlive(new object[1]));
        Console.WriteLine("BROKER_PRIVATE_STATE_ALLOC iterations=4096 pre={0} null={1} state={2} arrayControl={3}",
            preBytes, nullBytes, stateBytes, arrayBytes);
        Assert.IsTrue(arrayBytes > 0, "The explicit one-owner array allocation control must allocate.");
        Assert.AreEqual(preBytes, nullBytes, "NULL_PRIVATE_STATE_STORAGE_REGRESSION: null paired State needs no private storage allocation.");
        Assert.AreEqual(arrayBytes, stateBytes - nullBytes, "Non-null paired State retains one invocation-private owner array.");
    }
}
