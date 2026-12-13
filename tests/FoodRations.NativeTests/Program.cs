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
    [DllImport("kernel32")]
    private static extern bool RtlAddFunctionTable(IntPtr functionTable, uint entryCount, ulong baseAddress);
    [DllImport("kernel32")]
    private static extern IntPtr RtlLookupFunctionEntry(ulong controlPc, out ulong imageBase, IntPtr historyTable);
    [DllImport("kernel32")]
    private static extern IntPtr RtlVirtualUnwind(uint handlerType, ulong imageBase, ulong controlPc, IntPtr functionEntry,
        IntPtr context, out IntPtr handlerData, out ulong establisherFrame, IntPtr contextPointers);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void TypesFn(IntPtr g);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void TotalsFn();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void EatFn(IntPtr rbx, int player);

    private static int failures;
    private static byte* G, Data;
    private static long* SubLog, LoopLog;
    private const ulong FakeManager = 0x1122334455667788;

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
        Label subtract = h.CreateLabel(), loop = h.CreateLabel(), wrap = h.CreateLabel(), continuation = h.CreateLabel();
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
        var helperBytes = new List<byte>();
        AssemblerResult helper = h.Assemble(new Writer(helperBytes), (ulong)helpers, BlockEncoderOptions.ReturnNewInstructionOffsets);
        Marshal.Copy(helperBytes.ToArray(), 0, (IntPtr)helpers, helperBytes.Count);

        A.Code code = A.Build((ulong)stubs, new A.Targets
        {
            GameState = (ulong)G,
            BuildingManager = FakeManager,
            BuildingLoop = helper.GetLabelRIP(loop),
            Subtract = helper.GetLabelRIP(subtract),
            Continuation = helper.GetLabelRIP(continuation),
            Data = (ulong)Data
        });
        Marshal.Copy(code.Bytes, 0, (IntPtr)stubs, code.Bytes.Length);
        Console.WriteLine("stubs: " + code.CodeLength + " bytes of code, " + code.Bytes.Length + " with unwind data");
        Check(code.Bytes.Length <= 0x1000 && A.DataSize <= 0x1000, "stubs and data block fit one page each");

        // The real patch bytes, rebuilt in executable memory: the types entry (a CALL lands on MOV RAX/JMP
        // RAX), the totals site (SUB RSP,8 as inside 0xCDE60, MOV RAX/CALL RAX, ADD RSP,8, RET) and the
        // eat site (MOV RAX/JMP RAX + INT3), entered from the wrapper.
        byte* sites = (byte*)Alloc(0x1000, true);
        byte[] typesSite = A.AbsoluteBranch(code.TypesEntry, true);
        var totalsSite = new List<byte> { 0x48, 0x83, 0xEC, 0x08 };
        totalsSite.AddRange(A.AbsoluteBranch(code.TotalsEntry, false));
        totalsSite.AddRange(new byte[] { 0x48, 0x83, 0xC4, 0x08, 0xC3 });
        byte[] eatSite = A.EatSitePatch(code.EatEntry, D.EatLength);
        Marshal.Copy(typesSite, 0, (IntPtr)sites, typesSite.Length);
        Marshal.Copy(totalsSite.ToArray(), 0, (IntPtr)(sites + 0x100), totalsSite.Count);
        Marshal.Copy(eatSite, 0, (IntPtr)(sites + 0x200), eatSite.Length);
        Check(typesSite.Length == D.TotalsLength && typesSite[0] == 0x48 && typesSite[1] == 0xB8 && typesSite[10] == 0xFF && typesSite[11] == 0xE0,
            "site patch: twelve bytes MOV RAX,imm64; JMP RAX");
        Check(eatSite.Length == D.EatLength && eatSite[12] == 0xCC && eatSite[D.EatLength - 1] == 0xCC, "eat site: rest is INT3");
        *(ulong*)cell = (ulong)(sites + 0x200);

        var types = (TypesFn)Marshal.GetDelegateForFunctionPointer((IntPtr)sites, typeof(TypesFn));
        var totals = (TotalsFn)Marshal.GetDelegateForFunctionPointer((IntPtr)(sites + 0x100), typeof(TotalsFn));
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

        // ---- unwind data (RtlAddFunctionTable / RtlVirtualUnwind) of all three stubs
        Check(RtlAddFunctionTable((IntPtr)(stubs + code.UnwindTableOffset), (uint)code.UnwindEntryCount, (ulong)stubs), "unwind: RtlAddFunctionTable");
        int AfterCallRax(ulong from, ulong to)
        {
            for (ulong at = from; at + 1 < to; at++)
                if (stubs[at - (ulong)stubs] == 0xFF && stubs[at + 1 - (ulong)stubs] == 0xD0) return (int)(at + 2 - (ulong)stubs);
            return -1;
        }
        long* stack = (long*)Alloc(0x1000, false) + 64;
        byte* context = (byte*)Alloc(0x1000, false);
        // Returns Rsp, Rip, Rbx, Rbp, Rsi, Rdi, R8, R9, R14 after one unwind step.
        bool Unwind(ulong pc, long rsp, out long[] registers)
        {
            for (int i = 0; i < 0x4D0; i++) context[i] = 0;
            *(uint*)(context + 0x30) = 0x10000B;
            *(long*)(context + 0x98) = rsp;
            *(ulong*)(context + 0xF8) = pc;
            IntPtr function = RtlLookupFunctionEntry(pc, out ulong imageBase, IntPtr.Zero);
            registers = null;
            if (function == IntPtr.Zero || imageBase != (ulong)stubs) return false;
            RtlVirtualUnwind(0, imageBase, pc, function, (IntPtr)context, out _, out _, IntPtr.Zero);
            registers = new[] { *(long*)(context + 0x98), *(long*)(context + 0xF8), *(long*)(context + 0x90), *(long*)(context + 0xA0),
                                *(long*)(context + 0xA8), *(long*)(context + 0xB0), *(long*)(context + 0xB8), *(long*)(context + 0xC0), *(long*)(context + 0xE8) };
            return true;
        }
        ulong end = (ulong)stubs + (ulong)code.CodeLength;
        long sp = (long)stack;
        // Eat after CALL 0xB7D80: the frame of 0xCEBF0. [+0x30] R14, [+0x38] RDI, [+0x40] RBX, [+0x48] return, [+0x50] RBP, [+0x60] RSI.
        stack[0x30 / 8] = 0x1414; stack[0x38 / 8] = 0x7D7D; stack[0x40 / 8] = 0xB0B0; stack[0x48 / 8] = 0x5EED; stack[0x50 / 8] = 0xB9B9; stack[0x60 / 8] = 0x5151;
        int eatPc = AfterCallRax(code.EatEntry, code.TotalsEntry);
        Check(eatPc > 0 && Unwind((ulong)stubs + (ulong)eatPc, sp, out long[] e) &&
              e[0] == sp + 0x50 && e[1] == 0x5EED && e[2] == 0xB0B0 && e[3] == 0xB9B9 && e[4] == 0x5151 && e[5] == 0x7D7D && e[8] == 0x1414,
              "unwind eat: as 0xCEBF0 (RBX, RBP, RSI, RDI, R14, return, RSP + 0x50)");
        stack[0x28 / 8] = 0x1A1A;
        int totalsPc = AfterCallRax(code.TotalsEntry, end);
        Check(totalsPc > 0 && Unwind((ulong)stubs + (ulong)totalsPc, sp, out long[] t) && t[0] == sp + 0x30 && t[1] == 0x1A1A,
              "unwind totals: ALLOC_SMALL 0x28");
        stack[0] = 0x9999; stack[1] = 0x8888; stack[2] = 0x2B2B;
        Check(Unwind(code.TypesEntry + 4, sp, out long[] y) && y[0] == sp + 24 && y[1] == 0x2B2B && y[6] == 0x8888 && y[7] == 0x9999,
              "unwind types: PUSH R8, PUSH R9");
        Check(stubs[code.TypesEntry - (ulong)stubs] == 0x41 && stubs[code.TypesEntry + 2 - (ulong)stubs] == 0x41 &&
              stubs[code.TotalsEntry - (ulong)stubs] == 0x48 && stubs[code.TotalsEntry + 3 - (ulong)stubs] == 0x28,
              "prologs match the unwind data (PUSH R8, PUSH R9; SUB RSP,0x28)");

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
              D.TotalsRva + 12 + BitConverter.ToInt32(totalsBytes, 8) == D.BuildingLoopRva,
              "image: totals site is LEA RCX,[manager]; CALL 0xC60F0");
        Check(D.GuardRva + D.GuardLength == D.EatRva && D.EatRva + D.EatLength == D.ContinuationRva, "image: guard, eat block and continuation are adjacent");
    }

    private sealed class Writer : CodeWriter
    {
        private readonly List<byte> bytes;
        public Writer(List<byte> bytes) { this.bytes = bytes; }
        public override void WriteByte(byte value) => bytes.Add(value);
    }
}
