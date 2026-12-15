using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using APIShared;
using APIShared.Internal;
using APIShared.Pathfinding;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
[DoNotParallelize]
public sealed class NativeCallEntryTests
{
    [TestMethod]
    public void OrderedParticipantsOwnIndependentNestedContinuations()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var thread = typeof(UnityMainThreadDispatch).GetField("unityThreadId", flags);
        var context = typeof(UnityMainThreadDispatch).GetField("unityContext", flags);
        object oldThread = thread.GetValue(null), oldContext = context.GetValue(null);
        var dispatch = new DeferredContext();
        thread.SetValue(null, Thread.CurrentThread.ManagedThreadId);
        context.SetValue(null, dispatch);
        NativeStartupPatchWindow.ResetForTest();
        try
        {
            NativeStartupPatchWindow.OpenForStartupRun();
            var trace = new List<string>();
            bool demanded = false;
            var entry = new NativeCallEntry<int, int>("test", () => { }, value => demanded = value,
                value => { trace.Add("original:" + value); return value * 10; }, () => true);
            Assert.IsTrue(entry.TryRegister("z", "later", (value, next) => {
                trace.Add("later:" + value);
                if (value == 4) throw new InvalidOperationException();
                int result = next.Continue(value);
                if (value == 3) throw new InvalidOperationException();
                return result;
            }, out var later, out _));
            Assert.IsTrue(entry.TryRegister("a", "first", (value, next) => {
                trace.Add("first:" + value);
                if (value == 9) return 7;
                if (value == 2) entry.Dispatch(9);
                int result = next.Continue(value);
                return next.Continue(88) + result;
            }, out var first, out _));
            Assert.IsFalse(demanded);
            Assert.AreEqual(10, entry.Dispatch(1));
            trace.Clear();
            later.SetEnabled(true);
            first.SetEnabled(true);
            Assert.IsTrue(demanded);
            Assert.AreEqual(40, entry.Dispatch(2));
            CollectionAssert.AreEqual(new[] { "first:2", "first:9", "later:2", "original:2" }, trace);
            trace.Clear();
            Assert.AreEqual(60, entry.Dispatch(3));
            Assert.AreEqual(80, entry.Dispatch(4));
            CollectionAssert.AreEqual(new[] { "first:3", "later:3", "original:3",
                "first:4", "later:4", "original:4" }, trace);
            Assert.ThrowsExactly<InvalidOperationException>(() => first.Continue(5));
            Assert.AreEqual(50, first.ReplayOriginal(5));
            later.SetEnabled(false);
            first.SetEnabled(false);
            Assert.IsFalse(demanded);
        }
        finally
        {
            dispatch.Drain();
            NativeStartupPatchWindow.ResetForTest();
            context.SetValue(null, oldContext);
            thread.SetValue(null, oldThread);
        }
    }

    [TestMethod]
    public unsafe void RoutePublicationReplacesOnlyTheVerifiedSpanAndRestoresAChangedPointer()
    {
        byte[] manager = new byte[NativeRouteOutput.LengthOffset + sizeof(int)];
        byte[] buffer = { 10, 11, 12, 13, 14 };
        fixed (byte* m = manager)
        fixed (byte* b = buffer)
        {
            *(IntPtr*)(m + NativeRouteOutput.BufferOffset) = (IntPtr)b;
            NativeRouteOutput.WriteVerified((IntPtr)m, (IntPtr)b, new byte[] { 0x31, 0x02 }, 3, 4);
            CollectionAssert.AreEqual(new byte[] { 0x31, 0x02, 0, 0, 14 }, buffer);
            Assert.AreEqual(3, *(int*)(m + NativeRouteOutput.LengthOffset));
            *(IntPtr*)(m + NativeRouteOutput.BufferOffset) = IntPtr.Zero;
            var callManager = (IntPtr)m;
            var callBuffer = (IntPtr)b;
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                NativeRouteOutput.WriteVerified(callManager, callBuffer, new byte[] { 0x31 }, 2, 4));
            CollectionAssert.AreEqual(new byte[] { 0x31, 0x02, 0, 0, 14 }, buffer);
            NativeRouteOutput.RestoreVerified((IntPtr)m, (IntPtr)b, new byte[] { 10, 11, 12, 13 }, 6);
            CollectionAssert.AreEqual(new byte[] { 10, 11, 12, 13, 14 }, buffer);
            Assert.AreEqual((IntPtr)b, *(IntPtr*)(m + NativeRouteOutput.BufferOffset));
            Assert.AreEqual(6, *(int*)(m + NativeRouteOutput.LengthOffset));
        }
    }

    private sealed class DeferredContext : SynchronizationContext
    {
        private SendOrPostCallback pending;
        private object state;
        public override void Post(SendOrPostCallback callback, object value)
        { pending = callback; state = value; }
        internal void Drain() => pending?.Invoke(state);
    }
}
