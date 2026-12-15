using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared;
using APIShared.Audio;
using APIShared.NativeSites;
using APIShared.Pathfinding;
using Iced.Intel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mono.Cecil;
using Mono.Cecil.Cil;
using RedBird.X64.Assembly;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass, DoNotParallelize]
    public sealed class PclReachabilityBrokerTests
    {
        private const int CursorReturn = 0x8F1C4;
        private const int ComponentReturn = 0x196528;
        private const int MoveStagerReturn = 0x195F4B;
        private static readonly PclReachabilityNative.NativeCall Original = (_, player, first, second, mode) =>
            player + first + second + mode;
        private static readonly PclReachabilityTransform Observe = (in PclReachabilityResult _) => null;
        private static readonly List<object> NativeRoots = new List<object>();

        public TestContext TestContext { get; set; }

        [TestMethod]
        public void OriginalRunsOnceAndTransformsComposeWithoutLosingNativeResult()
        {
            int calls = 0, reports = 0;
            var seen = new List<(int Original, int Current, string Callback)>();
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) =>
            {
                reports++;
                throw new InvalidOperationException("unavailable diagnostics");
            });
            PclReachabilityRegistration Register(string owner, int order, PclReachabilityScope scope, PclReachabilityTransform transform)
            {
                Assert.IsTrue(registry.TryRegister(owner, "id", order, scope, transform, out var result, out _));
                result.SetEnabled(true);
                return result;
            }
            Register("z", 1, PclReachabilityScope.AllQueries, (in PclReachabilityResult q) =>
            {
                seen.Add((q.OriginalResult, q.CurrentResult, "last"));
                return q.CurrentResult + 12;
            });
            Register("b", 0, PclReachabilityScope.DispatcherBoolean, (in PclReachabilityResult q) =>
            {
                seen.Add((q.OriginalResult, q.CurrentResult, "invalid"));
                return 17;
            });
            Register("a", 0, PclReachabilityScope.AllQueries, (in PclReachabilityResult q) =>
            {
                seen.Add((q.OriginalResult, q.CurrentResult, "throw"));
                throw new ArgumentException("observer");
            });
            var first = Register("first", -1, PclReachabilityScope.DispatcherBoolean, (in PclReachabilityResult q) =>
            {
                seen.Add((q.OriginalResult, q.CurrentResult, "first"));
                return 1;
            });
            Assert.IsFalse(registry.TryRegister("z", "id", 5, PclReachabilityScope.AllQueries, Observe, out _, out _));
            int RunOriginal(IntPtr _, int player, int source, int target, int mode)
            {
                calls++;
                return player + source + target + mode;
            }
            Assert.AreEqual(13, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, CursorReturn, RunOriginal));
            Assert.AreEqual(1, calls);
            Assert.AreEqual(2L, registry.CallbackFailures);
            Assert.AreEqual(2, reports);
            CollectionAssert.AreEqual(new[] {
                (42, 42, "first"), (42, 1, "throw"), (42, 1, "invalid"), (42, 1, "last")
            }, seen);
            first.Dispose();
            first.SetEnabled(true);
            seen.Clear();
            Assert.AreEqual(54, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, CursorReturn, RunOriginal));
            Assert.AreEqual(3, seen.Count);
            Assert.AreEqual(2, reports);
        }

        [TestMethod]
        public void ObserversSeeTheFinalResultEvenWhenTheirOrderPrecedesTransforms()
        {
            var seen = new List<(int Original, int Final)>();
            int nested = -1;
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { });
            Assert.IsTrue(registry.TryObserve("proof", "read", -1, PclReachabilityScope.DispatcherBoolean,
                (in PclReachabilityResult q) =>
                {
                    seen.Add((q.OriginalResult, q.CurrentResult));
                    nested = registry.Invoke(q.Manager, q.Player, q.FirstComponent, q.SecondComponent,
                        q.Mode, CursorReturn, Original);
                }, out var proof, out _));
            Assert.IsTrue(registry.TryObserve("diagnostics", "read", -2, PclReachabilityScope.AllQueries,
                (in PclReachabilityResult _) => throw new InvalidOperationException(), out var diagnostics, out _));
            Assert.IsTrue(registry.TryRegister("first", "modify", 0, PclReachabilityScope.AllQueries,
                (in PclReachabilityResult _) => 0, out var first, out _));
            Assert.IsTrue(registry.TryRegister("last", "modify", int.MaxValue, PclReachabilityScope.AllQueries,
                (in PclReachabilityResult _) => 7, out var last, out _));
            proof.SetEnabled(true);
            diagnostics.SetEnabled(true);
            first.SetEnabled(true);
            last.SetEnabled(true);

            Assert.AreEqual(7, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, CursorReturn, Original));
            CollectionAssert.AreEqual(new[] { (42, 7) }, seen);
            Assert.AreEqual(42, nested);
            Assert.AreEqual(7, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, ComponentReturn, Original));
            Assert.AreEqual(1, seen.Count);
            Assert.AreEqual(2L, registry.CallbackFailures);
        }

        [TestMethod]
        public void ForeignTransformGuardIsConservativeAcrossActivationAndDisposal()
        {
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { });
            Assert.IsTrue(registry.TryRegister("ours", "path", 0, PclReachabilityScope.AllQueries,
                Observe, out _, out _));
            Assert.IsTrue(registry.TryRegister("dispatcher", "input", 0, PclReachabilityScope.DispatcherBoolean,
                Observe, out _, out _));
            Assert.IsTrue(registry.TryObserve("diagnostics", "log", 0, PclReachabilityScope.AllQueries,
                (in PclReachabilityResult _) => { }, out _, out _));
            Assert.IsFalse(registry.HasRegisteredForeignUnrestrictedTransform("ours"));
            Assert.IsTrue(registry.HasRegisteredForeignUnrestrictedTransform("other"));

            Assert.IsTrue(registry.TryRegister("other", "path", 0, PclReachabilityScope.AllQueries,
                Observe, out var other, out _));
            Assert.IsTrue(registry.HasRegisteredForeignUnrestrictedTransform("ours"));
            other.SetEnabled(true);
            other.Dispose();
            Assert.IsTrue(registry.HasRegisteredForeignUnrestrictedTransform("ours"));
            Assert.IsTrue(registry.HasRegisteredForeignUnrestrictedTransform("other"));
        }

        [TestMethod]
        public void BooleanScopePreservesOtherCallersAndNestedCalls()
        {
            int originalCalls = 0, observedCalls = 0, nested = 0;
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { });
            int RunOriginal(IntPtr _, int player, int first, int second, int mode)
            {
                originalCalls++;
                return player + first + second + mode;
            }
            Assert.IsTrue(registry.TryRegister("naval-like", "id", 0, PclReachabilityScope.DispatcherBoolean,
                (in PclReachabilityResult q) =>
                {
                    observedCalls++;
                    nested = registry.Invoke(q.Manager, q.Player, q.FirstComponent, q.SecondComponent,
                        q.Mode, CursorReturn, RunOriginal);
                    return 0;
                }, out var handle, out _));
            Assert.AreEqual(42, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, CursorReturn, RunOriginal));
            handle.SetEnabled(true);

            // A dispatcher-callee site is outside DispatcherBoolean even though the dispatcher is on the stack.
            foreach (int site in new[] { -1, ComponentReturn, 0x18E3BE, 0x8F1CD, MoveStagerReturn })
                Assert.AreEqual(42, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, site, RunOriginal));
            foreach (int site in new[] { 0x8D632, 0x8D71D, 0x8DA4D, 0x8E460, 0x8E549, 0x8E872, 0x8E8EF, CursorReturn })
                Assert.AreEqual(0, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, site, RunOriginal));
            Assert.AreEqual(8, observedCalls);
            Assert.AreEqual(22, originalCalls);
            Assert.AreEqual(42, nested);
            var nativeFailure = new InvalidOperationException("original");
            Assert.AreSame(nativeFailure, Assert.Throws<InvalidOperationException>(() =>
                registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, CursorReturn, (_, __, ___, ____, _____) => throw nativeFailure)));
            Assert.AreEqual(8, observedCalls);
        }

        // The callee scope is opt-in: it admits only audited callee sites, never the dispatcher's own
        // calls, other callers or the published gate cursor, and keeps the zero-or-one contract.
        [TestMethod]
        public void DispatcherCalleeScopeIsDisjointFromDispatcherBoolean()
        {
            int verifyCalls = 0;
            var seen = new List<(int Site, bool Dispatcher, bool Callee, string Callback)>();
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { }, () =>
            {
                verifyCalls++;
                return true;
            });
            PclReachabilityRegistration Add(string owner, int order, PclReachabilityScope scope, int? value)
            {
                Assert.IsTrue(registry.TryRegister(owner, "id", order, scope, (in PclReachabilityResult q) =>
                {
                    seen.Add((q.NativeReturnRva, q.IsDispatcherBoolean, q.IsDispatcherCalleeBoolean, owner));
                    return value;
                }, out var handle, out _));
                handle.SetEnabled(true);
                return handle;
            }
            Add("dispatcher", 0, PclReachabilityScope.DispatcherBoolean, 0);
            var callee = Add("callee", 0, PclReachabilityScope.DispatcherCalleeBoolean, 1);
            Add("invalid", 1, PclReachabilityScope.DispatcherCalleeBoolean, 2);
            Assert.IsTrue(registry.TryObserve("observer", "id", 0, PclReachabilityScope.DispatcherCalleeBoolean,
                (in PclReachabilityResult q) => seen.Add((q.CurrentResult, q.IsDispatcherBoolean, q.IsDispatcherCalleeBoolean, "observer")),
                out var observer, out _));
            observer.SetEnabled(true);
            Assert.IsFalse(registry.TryRegister("unknown", "id", 0, (PclReachabilityScope)3, Observe, out _, out _));
            Assert.IsFalse(registry.HasRegisteredForeignUnrestrictedTransform("other"));

            Assert.AreEqual(1, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, MoveStagerReturn, Original));
            CollectionAssert.AreEqual(new[] {
                (MoveStagerReturn, false, true, "callee"), (MoveStagerReturn, false, true, "invalid"), (1, false, true, "observer")
            }, seen);
            Assert.AreEqual(1L, registry.CallbackFailures);
            seen.Clear();
            Assert.AreEqual(0, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, CursorReturn, Original));
            CollectionAssert.AreEqual(new[] { (CursorReturn, true, false, "dispatcher") }, seen);
            seen.Clear();
            foreach (int site in new[] { -1, ComponentReturn, 0x195F46, 0x8F7BF })
                Assert.AreEqual(42, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, site, Original));
            Assert.AreEqual(0, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, -1, Original, publishedGateCursor: true));
            Assert.AreEqual(1, verifyCalls);
            CollectionAssert.AreEqual(new[] { (-1, true, false, "dispatcher") }, seen);
            seen.Clear();
            callee.Dispose();
            Assert.AreEqual(42, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, MoveStagerReturn, Original));
            Assert.AreEqual(2, seen.Count);
            Assert.AreEqual(2L, registry.CallbackFailures);
        }

        [TestMethod]
        public unsafe void ChangedCalleeBytesLoseBooleanProvenance()
        {
            byte[] witness = PclReachabilityNative.DispatcherCalleeWitness(MoveStagerReturn).ToArray();
            Assert.IsTrue(witness.Length > 6);
            Assert.IsTrue(PclReachabilityNative.DispatcherWitness(MoveStagerReturn).IsEmpty);
            fixed (byte* start = witness)
            {
                ulong image = (ulong)start - (MoveStagerReturn - 5);
                ulong address = image + MoveStagerReturn;
                uint length = (uint)(MoveStagerReturn + witness.Length - 5);
                Assert.AreEqual(MoveStagerReturn, PclReachabilityNative.ClassifyReturnAddress(image, length, address));
                Assert.AreEqual(-1, PclReachabilityNative.ClassifyReturnAddress(image, length - 1, address));
                witness[witness.Length - 1] ^= 1; // The CMOVNE that turns EAX into the feedback flag.
                Assert.AreEqual(-1, PclReachabilityNative.ClassifyReturnAddress(image, length, address));
                witness[witness.Length - 1] ^= 1;
                witness[1] ^= 1; // A replaced CALL no longer proves the query came from this site.
                Assert.AreEqual(-1, PclReachabilityNative.ClassifyReturnAddress(image, length, address));
            }
        }

        [TestMethod]
        public unsafe void ChangedCallerBytesLoseBooleanProvenance()
        {
            byte[] witness = PclReachabilityNative.DispatcherWitness(CursorReturn).ToArray();
            Assert.IsTrue(witness.Length > 6);
            fixed (byte* start = witness)
            {
                ulong image = (ulong)start - (CursorReturn - 5);
                ulong address = image + CursorReturn;
                uint length = (uint)(CursorReturn + witness.Length - 5);
                Assert.AreEqual(CursorReturn, PclReachabilityNative.ClassifyReturnAddress(image, length, address));
                Assert.IsTrue(PclReachabilityNative.VerifyGateContinuation(image, length));
                Assert.AreEqual(-1, PclReachabilityNative.ClassifyReturnAddress(image, length - 1, address));
                witness[5] ^= 1; // Changes the result consumer but leaves the native return address unchanged.
                Assert.AreEqual(-1, PclReachabilityNative.ClassifyReturnAddress(image, length, address));
                witness[5] ^= 1;
                witness[1] ^= 1; // An enclosing foreign adapter can also change the original CALL.
                Assert.AreEqual(-1, PclReachabilityNative.ClassifyReturnAddress(image, length, address));
                Assert.IsTrue(PclReachabilityNative.VerifyGateContinuation(image, length));
                witness[witness.Length - 1] ^= 1;
                Assert.IsFalse(PclReachabilityNative.VerifyGateContinuation(image, length));
            }
        }

        [TestMethod]
        public void PublishedGateCursorGetsIndependentProvenanceOnlyForItsOwnQuery()
        {
            bool match = true;
            int verifyCalls = 0, transforms = 0, nested = 0;
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { }, () =>
            {
                verifyCalls++;
                return match;
            });
            Assert.IsTrue(registry.TryRegister("naval-like", "policy", 0, PclReachabilityScope.DispatcherBoolean,
                (in PclReachabilityResult query) =>
                {
                    transforms++;
                    nested = registry.Invoke(query.Manager, query.Player, query.FirstComponent,
                        query.SecondComponent, query.Mode, -1, Original);
                    return 1;
                }, out var handle, out _));
            Assert.AreEqual(42, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, -1, Original, publishedGateCursor: true));
            Assert.AreEqual(0, verifyCalls);
            handle.SetEnabled(true);
            Assert.AreEqual(42, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, -1, Original));
            Assert.AreEqual(0, verifyCalls);
            Assert.AreEqual(1, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, -1, Original, publishedGateCursor: true));
            Assert.AreEqual(42, nested);
            match = false;
            Assert.AreEqual(42, registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, -1, Original, publishedGateCursor: true));
            Assert.AreEqual(2, verifyCalls);
            Assert.AreEqual(1, transforms);
        }

        [TestMethod]
        public void GroundPortalRescueRestoresOrdinaryStateBeforeObservers()
        {
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { });
            IntPtr manager = Marshal.AllocHGlobal(0xCC);
            try
            {
                const int oldFallback = 29;
                int originalCalls = 0, resolverCalls = 0, observations = 0;
                Marshal.WriteInt32(manager, 0x98, oldFallback);
                Marshal.WriteInt32(manager, 0xC4, 17);
                PclReachabilityNative.NativeCall reject = (m, _, __, ___, ____) =>
                {
                    originalCalls++;
                    Marshal.WriteInt32(m, 0x98, 0);
                    Marshal.WriteInt32(m, 0xC0, 1);
                    Marshal.WriteInt32(m, 0xC4, Marshal.ReadInt32(m, 0xC4) + 1);
                    return 0;
                };
                GroundPortalNative.ResolveRoute resolve = (IntPtr m, int player, int first, int second, out int next) =>
                {
                    resolverCalls++;
                    Assert.AreEqual((manager, 4, 10, 20), (m, player, first, second));
                    Assert.AreEqual(1, Marshal.ReadInt32(m, 0xC0));
                    next = 11;
                    return true;
                };
                Assert.IsTrue(registry.TryObserve("fixture", "after-query", 0, PclReachabilityScope.AllQueries,
                    (in PclReachabilityResult q) =>
                    {
                        observations++;
                        Assert.AreEqual((0, 11), (q.OriginalResult, q.CurrentResult));
                        Assert.AreEqual(0, Marshal.ReadInt32(q.Manager, 0xC0));
                        Assert.AreEqual(oldFallback, Marshal.ReadInt32(q.Manager, 0x98));
                    }, out var observer, out _));

                observer.SetEnabled(true);
                Assert.AreEqual(11, registry.Invoke(manager, 4, 10, 20, 1, ComponentReturn, reject, groundPortal: resolve));
                Assert.AreEqual(1, observations);
                Assert.AreEqual(0L, registry.CallbackFailures);

                observer.Dispose();
                Assert.AreEqual(0, registry.Invoke(manager, 4, 10, 20, 2, ComponentReturn, reject, groundPortal: resolve));
                Assert.AreEqual(1, Marshal.ReadInt32(manager, 0xC0));
                Assert.AreEqual(0, Marshal.ReadInt32(manager, 0x98));
                Assert.AreEqual(2, originalCalls);
                Assert.AreEqual(1, resolverCalls);
                Assert.AreEqual(19, Marshal.ReadInt32(manager, 0xC4));
            }
            finally { Marshal.FreeHGlobal(manager); }
        }

        [TestMethod]
        public void GroundPortalRespectsNativeAcceptanceAndExplicitTransformResult()
        {
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { });
            IntPtr manager = Marshal.AllocHGlobal(0xCC);
            try
            {
                Marshal.WriteInt32(manager, 0x98, 31);
                GroundPortalNative.ResolveRoute ground = (IntPtr _, int __, int ___, int ____, out int next) =>
                {
                    next = 11;
                    return true;
                };
                PclReachabilityNative.NativeCall reject = (m, _, __, ___, ____) =>
                {
                    Marshal.WriteInt32(m, 0x98, 0);
                    Marshal.WriteInt32(m, 0xC0, 1);
                    return 0;
                };
                Assert.AreEqual(34, registry.Invoke(manager, 4, 10, 20, 0, ComponentReturn, Original, groundPortal: ground));

                Assert.IsTrue(registry.TryRegister("fixture", "deny", 0, PclReachabilityScope.AllQueries,
                    (in PclReachabilityResult _) => 0, out var veto, out _));
                veto.SetEnabled(true);
                Assert.AreEqual(0, registry.Invoke(manager, 4, 10, 20, 0, ComponentReturn, reject, groundPortal: ground));
                Assert.AreEqual(1, Marshal.ReadInt32(manager, 0xC0));

                veto.Dispose();
                Assert.AreEqual(11, registry.Invoke(manager, 4, 10, 20, 0, ComponentReturn, reject, groundPortal: ground));
                Assert.AreEqual(0, Marshal.ReadInt32(manager, 0xC0));
            }
            finally { Marshal.FreeHGlobal(manager); }
        }


        [TestMethod]
        public void CompiledFastReturnAllocatesNothing()
        {
            using (var module = ModuleDefinition.ReadModule(typeof(PclReachabilityBroker).Assembly.Location))
            {
                foreach (Type type in new[] { typeof(PclReachabilityRegistry), typeof(TileRefreshRegistry) })
                {
                    var dispatch = module.GetType(type.FullName).Methods.Single(method => method.Name == "Invoke");
                    Assert.IsFalse(dispatch.Body.Instructions.Any(i => i.OpCode == OpCodes.Newobj || i.OpCode == OpCodes.Box),
                        "The dispatcher must not allocate before returning to the existing original path.");
                }
            }
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { });
            Assert.IsTrue(registry.TryRegister("fixture", "id", 0, PclReachabilityScope.AllQueries, Observe, out var handle, out _));
            int Run() => registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, CursorReturn, Original);
            for (int state = 0; state < 2; state++)
            {
                handle.SetEnabled(state != 0);
                for (int i = 0; i < 2000; i++) Run();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20000; i++) Run();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.AreEqual(0L, allocated, "State " + state);
            }
        }

        [TestMethod]
        public void WarmedManagedTimingUsesEquivalentCompiledPaths()
        {
            var registry = new PclReachabilityRegistry(() => { }, _ => { }, (_, __) => { });
            Assert.IsTrue(registry.TryRegister("fixture", "id", 0, PclReachabilityScope.AllQueries, Observe, out var handle, out _));
            Func<int> direct = () => Original(IntPtr.Zero, 1, 10, 20, 11);
            Func<int> dispatch = () => registry.Invoke(IntPtr.Zero, 1, 10, 20, 11, CursorReturn, Original);
            const int repetitions = 250000;
            double Sample(Func<int> method)
            {
                for (int i = 0; i < 4000; i++) method();
                var timings = new double[5];
                for (int trial = 0; trial < timings.Length; trial++)
                {
                    int sum = 0;
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < repetitions; i++) sum += method();
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    Assert.AreEqual(42 * repetitions, sum);
                    timings[trial] = elapsed * (1e9 / Stopwatch.Frequency / repetitions);
                }
                Array.Sort(timings);
                return timings[timings.Length / 2];
            }
            double directTime = Sample(direct);
            double empty = Sample(dispatch);
            handle.SetEnabled(true);
            double one = Sample(dispatch);
            TestContext.WriteLine("PCL_TIMING median ns/call direct={0:F2}, managed-empty={1:F2}, one-pass-transform={2:F2}", directTime, empty, one);
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocation, uint protection);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ExecuteCaller();

        [TestMethod]
        public void GroundPrecheckBridgePreservesWin64ArgumentsAndDormantBypass()
        {
            var received = new List<(IntPtr Manager, int Player, int First, int Second)>();
            GroundPortalNative.NativeCall nativeTail = (manager, player, first, second) =>
            {
                received.Add((manager, player, first, second));
                return 87;
            };
            using (var template = ExecutableFunction.Create(asm =>
            {
                asm.db(GroundPortalNative.Entry);
                asm.add(rsp, 0x980);
                asm.pop(r15); asm.pop(rdi); asm.pop(rbp);
                asm.mov(rax, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(nativeTail).ToInt64()));
                asm.jmp(rax);
            }))
            {
                // The exact prologue reads a RIP-relative cookie. The synthetic tail restores
                // the stack and does not check the cookie, but its source page must be mapped.
                const int cookieOffset = 0x255448;
                IntPtr target = VirtualAlloc(IntPtr.Zero, new UIntPtr(cookieOffset + 8), 0x3000, 0x40);
                Assert.AreNotEqual(IntPtr.Zero, target);
                byte[] body = new byte[48];
                Marshal.Copy(template.EntryPoint, body, 0, body.Length);
                Marshal.Copy(body, 0, target, body.Length);
                IntPtr demand = Marshal.AllocHGlobal(1);
                Marshal.WriteByte(demand, 0);
                GroundPortalNative.NativeCall original = null;
                int dispatches = 0;
                GroundPortalNative.NativeCall callback = (m, p, a, b) =>
                {
                    dispatches++;
                    return original(m, p, a, b) + 1;
                };
                var bridge = new NativeDemandBridge(callback, demand);
                var hook = GroundPortalNative.PrepareHook(target, callback, bridge);
                NativeRoots.AddRange(new object[] { nativeTail, callback, demand, bridge, hook });
                NativeIndirectEntry.Validate(hook, target, GroundPortalNative.Entry, GroundPortalNative.DisplacedLength, installed: false);
                original = hook.Original;
                hook.Enable();
                NativeIndirectEntry.Validate(hook, target, GroundPortalNative.Entry, GroundPortalNative.DisplacedLength, installed: true);
                bridge.Validate(hook);

                var invoke = Marshal.GetDelegateForFunctionPointer<GroundPortalNative.NativeCall>(target);
                var manager = new IntPtr(0x1234);
                Assert.AreEqual(87, invoke(manager, -8, 92, 301));
                Marshal.WriteByte(demand, 1);
                Assert.AreEqual(88, invoke(manager, -8, 92, 301));
                Marshal.WriteByte(demand, 0);
                Assert.AreEqual(87, invoke(manager, -8, 92, 301));
                Assert.AreEqual(1, dispatches);
                CollectionAssert.AreEqual(Enumerable.Repeat((manager, -8, 92, 301), 3).ToArray(), received);
            }
        }


        [TestMethod]
        public void MixedDemandAttributesActorsWithoutChangingNativeArguments()
        {
            var actors = new List<uint>();
            var calls = new List<(int Target, int Mode)>();
            PclReachabilityNative.NativeCall targetTail = (_, __, ___, destination, mode) =>
            {
                calls.Add((destination, mode));
                return 71;
            };
            using (var template = ExecutableFunction.Create(asm =>
            {
                asm.db(PclReachabilityNative.Entry);
                asm.add(rsp, 0x988);
                asm.pop(r14); asm.pop(r13); asm.pop(r12); asm.pop(rbp);
                asm.mov(rax, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(targetTail).ToInt64()));
                asm.jmp(rax);
            }))
            {
                IntPtr target = VirtualAlloc(IntPtr.Zero, new UIntPtr(16384), 0x3000, 0x40);
                Assert.AreNotEqual(IntPtr.Zero, target);
                byte[] bytes = new byte[64];
                Marshal.Copy(template.EntryPoint, bytes, 0, bytes.Length);
                Marshal.Copy(bytes, 0, target, bytes.Length);
                using (var unitCaller = CreateMixedCaller(target))
                using (var groupCaller = CreateMixedCaller(target))
                {
                    var decoder = SoundBridgeCode.Open(unitCaller.EntryPoint);
                    Iced.Intel.Instruction instruction;
                    do { instruction = decoder.Decode(); } while (instruction.Mnemonic != Mnemonic.Call && !instruction.IsInvalid);
                    Assert.AreEqual(Mnemonic.Call, instruction.Mnemonic);
                    IntPtr demand = Marshal.AllocHGlobal(1);
                    Marshal.WriteByte(demand, 0);
                    PclReachabilityNative.NativeCall raw = null;
                    PclReachabilityNative.NativeCall fallback = (_, __, ___, ____, _____) => 0;
                    PclReachabilityNative.AttributedCall attributed = (manager, player, source, targetAndActor, mode) =>
                    {
                        actors.Add(unchecked((uint)(targetAndActor >> 32)));
                        return raw(manager, unchecked((int)player), unchecked((int)source), unchecked((int)targetAndActor), mode);
                    };
                    var bridge = new PclQueryBridge(attributed, demand, instruction.NextIP);
                    var hook = PclReachabilityNative.PrepareHook(target, fallback, bridge);
                    NativeRoots.AddRange(new object[] { targetTail, fallback, attributed, demand, bridge, hook });
                    raw = hook.Original;
                    hook.Enable();
                    NativeIndirectEntry.Validate(hook, target, PclReachabilityNative.Entry, PclReachabilityNative.DisplacedLength, installed: true);
                    bridge.Validate(hook);

                    var callUnit = Marshal.GetDelegateForFunctionPointer<ExecuteCaller>(unitCaller.EntryPoint);
                    var callGroup = Marshal.GetDelegateForFunctionPointer<ExecuteCaller>(groupCaller.EntryPoint);
                    Assert.AreEqual(71, callUnit());
                    Marshal.WriteByte(demand, 1);
                    Assert.AreEqual(71, callUnit());
                    Marshal.WriteByte(demand, 2);
                    Assert.AreEqual(71, callUnit());
                    Assert.AreEqual(71, callGroup());
                    CollectionAssert.AreEqual(new uint[] { 0, 201, 202 }, actors);
                    CollectionAssert.AreEqual(Enumerable.Repeat((-815, 1), 4).ToArray(), calls);
                }
            }
        }

        private static ExecutableFunction CreateMixedCaller(IntPtr target) => ExecutableFunction.Create(asm =>
        {
            asm.push(rsi);
            asm.push(r15);
            asm.sub(rsp, 0x38);
            asm.mov(esi, 201);
            asm.mov(r15d, 202);
            asm.mov(rcx, 0x23100333);
            asm.mov(edx, 4);
            asm.mov(r8d, 124);
            asm.mov(r9d, -815);
            asm.mov(__dword_ptr[rsp + 0x20], 1);
            asm.mov(rax, unchecked((ulong)target.ToInt64()));
            asm.call(rax);
            asm.add(rsp, 0x38);
            asm.pop(r15);
            asm.pop(rsi);
            asm.ret();
        });

        [TestMethod]
        public void ProductionBridgePreservesFifthArgumentReturnAddressAndNativeEax()
        {
            var received = new List<(IntPtr Manager, int Player, int First, int Second, int Mode)>();
            var attributed = new List<ulong>();
            PclReachabilityNative.NativeCall nativeTail = (m, p, first, second, mode) =>
            {
                received.Add((m, p, first, second, mode));
                return -138719;
            };
            using (var template = ExecutableFunction.Create(asm =>
            {
                asm.db(PclReachabilityNative.Entry);
                asm.add(rsp, 0x988);
                asm.pop(r14); asm.pop(r13); asm.pop(r12); asm.pop(rbp);
                asm.mov(rax, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(nativeTail).ToInt64()));
                asm.jmp(rax);
            }))
            {
                // Retain synthetic plugin-like code and the published detour for the test process.
                IntPtr target = VirtualAlloc(IntPtr.Zero, new UIntPtr(16384), 0x3000, 0x40);
                Assert.AreNotEqual(IntPtr.Zero, target);
                var bytes = new byte[64];
                Marshal.Copy(template.EntryPoint, bytes, 0, bytes.Length);
                Marshal.Copy(bytes, 0, target, bytes.Length);
                IntPtr demand = Marshal.AllocHGlobal(1);
                Marshal.WriteByte(demand, 0);
                PclReachabilityNative.NativeCall raw = null;
                PclReachabilityNative.NativeCall fallback = (m, p, x, y, mode) =>
                    throw new InvalidOperationException("The bridge lost its attributed frame.");
                PclReachabilityNative.AttributedCall observer = (m, packedPlayer, packedFirst, y, mode) =>
                {
                    attributed.Add(PclReachabilityNative.UnpackReturnAddress(packedPlayer, packedFirst));
                    return raw(m, unchecked((int)packedPlayer), unchecked((int)packedFirst), unchecked((int)y), mode) + 3;
                };
                var bridge = new PclQueryBridge(observer, demand);
                var hook = PclReachabilityNative.PrepareHook(target, fallback, bridge);
                NativeRoots.AddRange(new object[] { nativeTail, fallback, observer, demand, bridge, hook });
                NativeIndirectEntry.Validate(hook, target, PclReachabilityNative.Entry, PclReachabilityNative.DisplacedLength, installed: false);
                raw = hook.Original;
                bridge.Validate(hook);
                hook.Enable();
                NativeIndirectEntry.Validate(hook, target, PclReachabilityNative.Entry, PclReachabilityNative.DisplacedLength, installed: true);

                using (var caller = ExecutableFunction.Create(asm =>
                {
                    asm.sub(rsp, 0x38);
                    asm.mov(rcx, 0x23100333);
                    asm.mov(edx, -9);
                    asm.mov(r8d, 732);
                    asm.mov(r9d, -221);
                    asm.mov(__dword_ptr[rsp + 0x20], -2738291);
                    asm.mov(rax, unchecked((ulong)target.ToInt64()));
                    asm.call(rax);
                    asm.add(rsp, 0x38);
                    asm.ret();
                }))
                {
                    var decoder = SoundBridgeCode.Open(caller.EntryPoint);
                    Iced.Intel.Instruction instruction;
                    do { instruction = decoder.Decode(); } while (instruction.Mnemonic != Mnemonic.Call && !instruction.IsInvalid);
                    Assert.AreEqual(Mnemonic.Call, instruction.Mnemonic);
                    var execute = Marshal.GetDelegateForFunctionPointer<ExecuteCaller>(caller.EntryPoint);
                    Assert.AreEqual(-138719, execute());
                    Marshal.WriteByte(demand, 1);
                    Assert.AreEqual(-138716, execute());
                    Marshal.WriteByte(demand, 0);
                    Assert.AreEqual(-138719, execute());
                    CollectionAssert.AreEqual(new[] { instruction.NextIP }, attributed);
                    Assert.AreEqual(3, received.Count);
                    foreach (var tuple in received)
                        Assert.AreEqual((new IntPtr(0x23100333), -9, 732, -221, -2738291), tuple);
                }
            }
        }
    }
}
