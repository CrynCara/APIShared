// Executes the real ration stubs (src/Economy/FoodRations/FoodRationsNativeAssembly.cs) against a
// rebuilt game state: player records 1..8 at the native stride, a data block, and recording
// stand-ins for 0xC60F0 and 0xB7D80. With the path of the audited CrusaderDE.dll as argument it also
// checks the pinned SHA-256 of the five native spans in that file. Exit code 0 = all checks passed.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using APIShared.Economy;
using APIShared;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;
using A = APIShared.Economy.FoodRationsNativeAssembly;
using D = APIShared.Economy.FoodRationsNativeDefinition;

internal static unsafe class Program
{
    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void TypesFn(IntPtr g);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void TotalsFn();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void EatFn(IntPtr rbx, int player);

    private static int failures;
    private static byte* G, Data;
    private static long* SubLog, LoopLog;
    private const ulong FakeManager = 0x1122334455667788, FakeNextManager = 0x2233445566778899;

    private static bool Same(byte[] x, byte[] y) => x.AsSpan().SequenceEqual(y);

    private static IntPtr Alloc(int size, bool executable) =>
        VirtualAlloc(IntPtr.Zero, new UIntPtr((uint)size), 0x3000, executable ? 0x40u : 0x04u);

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "ok    " : "FAIL  ") + what);
        if (!ok) failures++;
    }

    private static byte* Record(int player) => G + D.RecordsFromG + (long)player * D.Stride;
    private static ref int F(int player, int offset) => ref *(int*)(Record(player) + offset);
    private static ref int Food(int table, int slot, int player) => ref *(int*)(Data + table + slot * A.FoodStride + 4 * player);
    private static ref int Player(int table, int player) => ref *(int*)(Data + table + 4 * player);
    private static int Subtractions => *(int*)SubLog;
    private static int SubtractedGood(int index) => (int)SubLog[1 + index * 5 + 2];

    private static int Main(string[] args)
    {
        if (args.Length > 0) CheckImage(args[0]);
        else Console.WriteLine("skip  native span hashes (no CrusaderDE.dll path given)");

        int stateSize = D.RecordsFromG + 10 * D.Stride;
        G = (byte*)Alloc(stateSize, false);
        Data = (byte*)Alloc(0x2000, false);
        SubLog = (long*)Alloc(0x10000, false);
        LoopLog = (long*)Alloc(0x1000, false);
        byte* helpers = (byte*)Alloc(0x1000, true);
        byte* stubs = (byte*)Alloc(0x1000, true);
        byte* cell = (byte*)Alloc(0x1000, false);

        // Stand-ins: the 0xB7D80 one logs RCX, RDX, R8, R9 and the fifth argument [RSP+0x28]; the
        // 0xC60F0 one logs RCX. Both record RSP to prove the stack alignment at entry.
        var h = new Assembler(64);
        Label subtract = h.CreateLabel(), loop = h.CreateLabel(), wrap = h.CreateLabel(), continuation = h.CreateLabel(),
              totalsSite = h.CreateLabel(), totalsBack = h.CreateLabel();
        h.Label(ref subtract);
        h.mov(rax, (ulong)SubLog);
        h.mov(r11d, __dword_ptr[rax]);
        h.lea(r11, __[r11 + r11 * 4]);
        h.lea(r10, __[rax + r11 * 8 + 8]);
        h.mov(__qword_ptr[r10], rcx);
        h.mov(__qword_ptr[r10 + 8], rdx);
        h.mov(__qword_ptr[r10 + 16], r8);
        h.mov(__qword_ptr[r10 + 24], r9);
        h.mov(r11, __qword_ptr[rsp + 0x28]);
        h.mov(__qword_ptr[r10 + 32], r11);
        h.mov(r11, rsp);
        h.mov(__qword_ptr[rax + 0x8000], r11);
        h.inc(__dword_ptr[rax]);
        h.ret();
        h.Label(ref loop);
        h.mov(rax, (ulong)LoopLog);
        h.mov(__qword_ptr[rax + 8], rcx);
        h.mov(r11, rsp);
        h.mov(__qword_ptr[rax + 16], r11);
        h.inc(__dword_ptr[rax]);
        h.mov(eax, 0x1234);
        h.ret();
        // Wrapper for the eat stub: builds the frame of 0xCEBF0 (RBX, EDI, EBP = 0, RSP 16-aligned) and
        // jumps to the patched site; the stub returns to 'continuation' (0xCEECC in the game).
        h.Label(ref wrap);
        h.push(rbx); h.push(rdi); h.push(rbp); h.push(rsi); h.push(r14);
        h.sub(rsp, 0x40);
        h.mov(rbx, rcx);
        h.mov(edi, edx);
        h.xor(ebp, ebp);
        h.mov(rsi, 0x5151515151515151UL);
        h.mov(r14, 0x1414141414141414UL);
        h.mov(rax, (ulong)cell);
        h.jmp(__qword_ptr[rax]);
        h.Label(ref continuation);
        h.mov(rax, (ulong)cell);
        h.mov(__qword_ptr[rax + 8], rsi);
        h.mov(__qword_ptr[rax + 16], r14);
        h.mov(__dword_ptr[rax + 24], edi);
        h.mov(__dword_ptr[rax + 28], ebp);
        h.add(rsp, 0x40);
        h.pop(r14); h.pop(rsi); h.pop(rbp); h.pop(rdi); h.pop(rbx);
        h.ret();
        // Totals site: as inside 0xCDE60 the stack is 16-aligned with free shadow space when the hook's
        // jump is taken; the stub returns to 'totalsBack' (the unchanged CALL at 0xCE1C0 in the game),
        // where RCX must hold the next manager.
        h.Label(ref totalsSite);
        h.sub(rsp, 0x28);
        h.mov(rax, (ulong)cell);
        h.jmp(__qword_ptr[rax + 0x40]);
        h.Label(ref totalsBack);
        h.mov(rax, (ulong)cell);
        h.mov(__qword_ptr[rax + 0x48], rcx);
        h.add(rsp, 0x28);
        h.ret();
        var helperBytes = new List<byte>();
        AssemblerResult helper = h.Assemble(new Writer(helperBytes), (ulong)helpers, BlockEncoderOptions.ReturnNewInstructionOffsets);
        Marshal.Copy(helperBytes.ToArray(), 0, (IntPtr)helpers, helperBytes.Count);

        var targets = new A.Targets
        {
            GameState = (ulong)G,
            BuildingManager = FakeManager,
            BuildingLoop = helper.GetLabelRIP(loop),
            NextManager = FakeNextManager,
            Subtract = helper.GetLabelRIP(subtract),
            Continuation = helper.GetLabelRIP(continuation),
            Data = (ulong)Data
        };
        // The three stubs at separate addresses, as the hook backend places them.
        byte[] typesCode = A.Assemble(a => A.EmitTypes(a, targets), (ulong)stubs);
        byte[] eatCode = A.Assemble(a => A.EmitEat(a, targets), (ulong)stubs + 0x400);
        byte[] totalsCode = A.Assemble(a => A.EmitTotals(a, helper.GetLabelRIP(totalsBack), targets), (ulong)stubs + 0x800);
        Marshal.Copy(typesCode, 0, (IntPtr)stubs, typesCode.Length);
        Marshal.Copy(eatCode, 0, (IntPtr)(stubs + 0x400), eatCode.Length);
        Marshal.Copy(totalsCode, 0, (IntPtr)(stubs + 0x800), totalsCode.Length);
        Console.WriteLine("stubs: types " + typesCode.Length + ", eat " + eatCode.Length + ", totals " + totalsCode.Length + " bytes");
        Check(typesCode.Length <= 0x400 && eatCode.Length <= 0x400 && totalsCode.Length <= 0x400 && A.DataSize <= 0x1000, "stubs and data block fit their pages");
        Check(Same(typesCode, A.Assemble(a => A.EmitTypes(a, targets), 0x7FF000000000)) &&
              Same(eatCode, A.Assemble(a => A.EmitEat(a, targets), 0x7FF000000000)) &&
              Same(totalsCode, A.Assemble(a => A.EmitTotals(a, helper.GetLabelRIP(totalsBack), targets), 0x7FF000000000)),
              "stub bytes do not depend on the stub address");
        *(ulong*)cell = (ulong)(stubs + 0x400);
        *(ulong*)(cell + 0x40) = (ulong)(stubs + 0x800);

        var types = (TypesFn)Marshal.GetDelegateForFunctionPointer((IntPtr)stubs, typeof(TypesFn));
        var totals = (TotalsFn)Marshal.GetDelegateForFunctionPointer((IntPtr)(long)helper.GetLabelRIP(totalsSite), typeof(TotalsFn));
        var eatWrapped = (EatFn)Marshal.GetDelegateForFunctionPointer((IntPtr)(long)helper.GetLabelRIP(wrap), typeof(EatFn));
        void Eat(int player) => eatWrapped((IntPtr)(Record(player) + D.RbxBias), player);
        // What one eat event removed: a native goods ID (10..13), 100 + slot for a registered food, 0 for nothing.
        int Event(int player)
        {
            int before = Subtractions;
            var eaten = new int[A.MaximumFoods];
            for (int slot = 0; slot < A.MaximumFoods; slot++) eaten[slot] = Food(A.Eaten, slot, player);
            Eat(player);
            if (Subtractions > before) return SubtractedGood(before);
            for (int slot = 0; slot < A.MaximumFoods; slot++) if (Food(A.Eaten, slot, player) > eaten[slot]) return 100 + slot;
            return 0;
        }
        string Sequence(int player, int events)
        {
            var parts = new List<string>();
            for (int i = 0; i < events; i++) parts.Add(Event(player).ToString());
            return string.Join(",", parts);
        }

        // Players: 1 bread + food 0; 2 food 0 only; 3 inactive; 4 nothing; 5 all four native + food 0;
        // 6 cheese + apples, no registered food; 7 bread + foods 2 and 7; 8 foods 0 and 1 only.
        for (int p = 1; p <= 8; p++) { F(p, D.ActiveA) = 1; F(p, D.ActiveB) = 50; F(p, D.TypesField) = 77; }
        F(3, D.ActiveA) = 0;
        F(1, D.StockBread) = 20; Food(A.Edible, 0, 1) = 5;
        Food(A.Edible, 0, 2) = 2;
        F(3, D.StockBread) = 9; Food(A.Edible, 0, 3) = 9;
        for (int i = 0; i < 4; i++) F(5, D.StockBread + 4 * i) = 10 + i;
        Food(A.Edible, 0, 5) = 9;
        F(6, D.StockBread + 4) = 3; F(6, D.StockBread + 12) = 4;
        F(7, D.StockBread) = 6; Food(A.Edible, 2, 7) = 3; Food(A.Edible, 7, 7) = 4;
        Food(A.Edible, 0, 8) = 2; Food(A.Edible, 1, 8) = 1;

        // ---- types
        types((IntPtr)G);
        Check(F(1, D.TypesField) == 2, "types: bread + one registered food = 2");
        Check(F(2, D.TypesField) == 1, "types: one registered food alone = 1");
        Check(F(3, D.TypesField) == 77, "types: inactive player untouched");
        Check(F(4, D.TypesField) == 0, "types: nothing = 0");
        Check(F(5, D.TypesField) == 5, "types: four native + one registered = 5");
        Check(F(6, D.TypesField) == 2, "types: cheese + apples without registered food = 2 (as the original)");
        Check(F(7, D.TypesField) == 3, "types: bread + slots 2 and 7 = 3");
        Check(F(8, D.TypesField) == 2, "types: slots 0 and 1 without native food = 2");

        // ---- totals
        for (int p = 1; p <= 8; p++) F(p, D.StockTotal) = 100 * p;
        totals();
        Check(*(int*)LoopLog == 1 && (ulong)LoopLog[1] == FakeManager, "totals: 0xC60F0 called once with RCX = manager");
        Check(LoopLog[2] % 16 == 8, "totals: 0xC60F0 entered with an aligned stack");
        Check(*(ulong*)(cell + 0x48) == FakeNextManager, "totals: returns with RCX = next manager");
        Check(F(1, D.StockTotal) == 105 && F(2, D.StockTotal) == 202 && F(5, D.StockTotal) == 509, "totals: one registered food added");
        Check(F(7, D.StockTotal) == 707 && F(8, D.StockTotal) == 803, "totals: several registered foods added");
        Check(F(3, D.StockTotal) == 300 && F(4, D.StockTotal) == 400 && F(6, D.StockTotal) == 600, "totals: inactive / without registered food unchanged");
        Food(A.Edible, 3, 4) = 5; F(4, D.StockTotal) = A.MaximumCountedStock - 2;
        Food(A.Edible, 3, 6) = 5; F(6, D.StockTotal) = A.MaximumCountedStock + 5;
        Food(A.Edible, 4, 3) = int.MaxValue;
        totals();
        Check(F(4, D.StockTotal) == A.MaximumCountedStock && F(6, D.StockTotal) == A.MaximumCountedStock + 5,
            "totals: capped at MaximumCountedStock, a larger native total is left alone");
        Food(A.Edible, 3, 4) = 0; Food(A.Edible, 3, 6) = 0; Food(A.Edible, 4, 3) = 0;
        Food(A.Edible, 5, 2) = int.MaxValue; Food(A.Edible, 6, 2) = int.MaxValue; F(2, D.StockTotal) = 0;
        totals();
        Check(F(2, D.StockTotal) == A.MaximumCountedStock, "totals: huge edible values cannot overflow");
        Food(A.Edible, 5, 2) = 0; Food(A.Edible, 6, 2) = 0;

        // ---- eat: player 5, five types, cursor at apples -> food, bread, cheese, meat, apples, food
        F(5, D.CursorField) = 3; F(5, D.AccumulatorField) = 15001; F(5, D.VarietyField) = 0;
        Check(Sequence(5, 6) == "100,10,11,12,13,100", "eat: rotation over four native foods and one registered food");
        Check(SubLog[0x1000] % 16 == 8, "eat: 0xB7D80 entered with an aligned stack");
        {
            long* row = SubLog + 1 + (Subtractions - 1) * 5;
            Check((ulong)row[0] == FakeManager && (int)row[1] == 5 && (int)row[3] == 1 && (int)row[4] == 0, "eat: 0xB7D80(manager, player, good, 1, 0)");
        }
        Check(Food(A.Eaten, 0, 5) == 2 && Food(A.Debt, 0, 5) == 2 && Food(A.Edible, 0, 5) == 7, "eat: registered food eaten twice -> debt 2, edible 7");
        Check(Player(A.NativeEaten, 5) == 4, "eat: native units counted");
        Check(F(5, D.VarietyField) == 4 && Player(A.VarietyEaten, 5) == 5, "eat: native variety 4, variety eaten 5");
        Check(F(5, D.AccumulatorField) == 0, "eat: accumulator cleared");
        Check(*(long*)(cell + 8) == 0x5151515151515151 && *(long*)(cell + 16) == 0x1414141414141414 && *(int*)(cell + 24) == 5 && *(int*)(cell + 28) == 0,
            "eat: RSI, R14, EDI and EBP preserved");

        // ---- eat: a registered food alone, then empty: returns without a native call and without looping
        F(2, D.CursorField) = 0;
        Check(Sequence(2, 3) == "100,100,0", "eat: registered food alone is eaten, then nothing");
        Check(Food(A.Debt, 0, 2) == 2 && Food(A.Edible, 0, 2) == 0 && Player(A.NativeEaten, 2) == 0, "eat: debt 2, edible 0, no native unit");
        Check(F(2, D.VarietyField) == 1 && Player(A.VarietyEaten, 2) == 1, "eat: variety 1 with one registered food");

        // ---- eat: bread and one registered food alternate
        F(1, D.CursorField) = 0;
        Check(Sequence(1, 4) == "100,10,100,10", "eat: bread and a registered food take turns");
        Check(F(1, D.VarietyField) == 2 && Player(A.VarietyEaten, 1) == 2, "eat: variety 2");

        // ---- eat: without registered food the picks equal the original rotation
        F(6, D.CursorField) = 3;
        Check(Sequence(6, 4) == "11,13,11,13", "eat: cheese and apples as in the original");
        Check(F(6, D.VarietyField) == 2, "eat: variety 2 without registered food");

        // ---- eat: several registered foods, ordered by slot after the native foods
        F(7, D.CursorField) = 3;
        Check(Sequence(7, 9) == "102,107,10,102,107,10,102,107,10", "eat: slots 2 and 7 follow bread in slot order");
        Check(Sequence(7, 3) == "107,10,10", "eat: an exhausted slot is skipped");
        F(8, D.CursorField) = 0;
        Check(Sequence(8, 4) == "100,101,100,0", "eat: two registered foods without native food");

        // ---- eat: invalid cursor restarts at bread; types > 0 with nothing in store does not hang
        F(4, D.CursorField) = -7; F(4, D.TypesField) = 1;
        Check(Event(4) == 0, "eat: nothing in store returns without eating");
        F(1, D.CursorField) = 99;
        Check(Event(1) == 10, "eat: cursor 99 -> bread");

        // ---- eat: the native cursor stays in its original range 0-3; the registered position is separate
        Check(F(1, D.CursorField) == 0 && Player(A.Position, 1) == 0, "eat: after bread the cursor is 0 and no registered position is set");
        Player(A.Position, 5) = 0; F(5, D.CursorField) = 3;
        Check(Event(5) == 100 && F(5, D.CursorField) == 3 && Player(A.Position, 5) == 1,
            "eat: a registered unit leaves the cursor at apples and records slot + 1");
        Check(Event(5) == 10 && F(5, D.CursorField) == 0 && Player(A.Position, 5) == 0,
            "eat: the turn after the last registered slot is bread and clears the position");
        Player(A.Position, 5) = 99; F(5, D.CursorField) = 0;
        Check(Event(5) == 11, "eat: an out-of-range position is ignored and the cursor decides");
        Player(A.Position, 5) = -3; F(5, D.CursorField) = 2;
        Check(Event(5) == 13, "eat: a negative position is ignored and the cursor decides");
        {
            bool inRange = true;
            for (int p = 1; p <= 8; p++) inRange &= F(p, D.CursorField) >= 0 && F(p, D.CursorField) <= 3 || p == 3 || p == 4;
            Check(inRange, "eat: every cursor the stub wrote is 0-3");
        }

        Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : failures + " FAILED");
        return failures == 0 ? 0 : 1;
    }

    // The pinned hashes belong to the audited file; any other file is reported and skipped.
    private static void CheckImage(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (!string.Equals(Sha256Hex.Of(file), D.NativeHash, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("skip  native span hashes (" + Path.GetFileName(path) + " is not the audited image)");
            return;
        }
        int pe = BitConverter.ToInt32(file, 0x3C);
        int sections = BitConverter.ToUInt16(file, pe + 6);
        int table = pe + 24 + BitConverter.ToUInt16(file, pe + 20);
        byte[] At(int rva, int length)
        {
            for (int i = 0; i < sections; i++)
            {
                int row = table + i * 40;
                int virtualAddress = BitConverter.ToInt32(file, row + 12), rawSize = BitConverter.ToInt32(file, row + 16), raw = BitConverter.ToInt32(file, row + 20);
                if (rva >= virtualAddress && rva + length <= virtualAddress + rawSize)
                {
                    var bytes = new byte[length];
                    Buffer.BlockCopy(file, raw + rva - virtualAddress, bytes, 0, length);
                    return bytes;
                }
            }
            throw new InvalidDataException("RVA 0x" + rva.ToString("X") + " is outside every section.");
        }
        void Span(string name, int rva, int length, string sha) =>
            Check(string.Equals(Sha256Hex.Of(At(rva, length)), sha, StringComparison.OrdinalIgnoreCase), "image: " + name + " 0x" + rva.ToString("X") + "/" + length + " matches its pinned SHA-256");
        Span("totals", D.TotalsRva, D.TotalsLength, D.TotalsSha);
        Span("types", D.TypesRva, D.TypesLength, D.TypesSha);
        Span("eat", D.EatRva, D.EatLength, D.EatSha);
        Span("guard", D.GuardRva, D.GuardLength, D.GuardSha);
        Span("continuation", D.ContinuationRva, D.ContinuationLength, D.ContinuationSha);
        byte[] totalsBytes = At(D.TotalsRva, D.TotalsLength);
        Check(totalsBytes[0] == 0x48 && totalsBytes[1] == 0x8D && totalsBytes[2] == 0x0D && totalsBytes[7] == 0xE8 &&
              D.TotalsRva + 7 + BitConverter.ToInt32(totalsBytes, 3) == D.BuildingManagerRva &&
              D.TotalsRva + 12 + BitConverter.ToInt32(totalsBytes, 8) == D.BuildingLoopRva &&
              totalsBytes[12] == 0x48 && totalsBytes[13] == 0x8D && totalsBytes[14] == 0x0D &&
              D.TotalsRva + 19 + BitConverter.ToInt32(totalsBytes, 15) == D.NextManagerRva,
              "image: totals site is LEA RCX,[manager]; CALL 0xC60F0; LEA RCX,[next manager]");
        Check(D.TotalsRva + D.TotalsLength == D.TotalsNextRva && At(D.TotalsNextRva, 1)[0] == 0xE8, "image: a CALL follows the totals site");
        Span("totals continuation", D.TotalsNextRva, D.TotalsNextLength, D.TotalsNextSha);
        Check(D.GuardRva + D.GuardLength == D.EatRva && D.EatRva + D.EatLength == D.ContinuationRva, "image: guard, eat block and continuation are adjacent");
    }

    private sealed class Writer : CodeWriter
    {
        private readonly List<byte> bytes;
        public Writer(List<byte> bytes) { this.bytes = bytes; }
        public override void WriteByte(byte value) => bytes.Add(value);
    }
}
