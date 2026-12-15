using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using APIShared;
using APIShared.Pathfinding;
using Iced.Intel;
using RedBird.X64.Hooks;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Internal
{
    internal static class NativeInlineStub
    {
        internal static byte[] Hex(string value) => Convert.FromHexString(value);
    }
}
internal static unsafe class Program
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Query(IntPtr manager, int player, int source, int target, int mode);
    [DllImport("kernel32")] private static extern IntPtr VirtualAlloc(IntPtr p, UIntPtr n, uint type, uint protection);
    [DllImport("kernel32")] private static extern bool VirtualFree(IntPtr p, UIntPtr n, uint type);
    private record Edge(int A, int B, int C, bool Ladder);
    private static int checks;
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        checks++;
    }
    private static int? Phase(Edge[] edges, int source, int target)
    {
        var pending = new List<int> {target};
        var unused = edges.ToList();
        for (int h = 0; h < pending.Count; h++)
        {
            int pivot = pending[h];
            for (int i = 0; i < unused.Count;)
            {
                var e = unused[i];
                (int First, int Second, bool Both)? adjacent =
                    e.A == pivot ? (e.B,e.C,e.C > 0) :
                    e.B == pivot ? (e.A,e.C,e.C > 0) :
                    e.C == pivot ? (e.A,e.B,true) : null;
                if (!adjacent.HasValue) { i++; continue; }
                var a = adjacent.Value;
                if (a.First == source || a.Second == source) return pivot;
                pending.Add(a.First);
                if (a.Both) pending.Add(a.Second);
                unused.RemoveAt(i);
            }
        }
        return null;
    }
    private static (int Result, int State, int Fallback, int Counter) Reference(Edge[] all, int source, int target, int mode, bool main)
    {
        if (source == target) return (source,7,9,11);
        if (main && (source == 0 || target == 0)) return (0,7,9,11);
        var admitted = all.Where(e => main ? e.Ladder ? mode != 0 : mode != 2 : !e.Ladder).ToArray();
        var ordinary = Phase(admitted.Where(e => !e.Ladder).ToArray(),source,target);
        if (ordinary.HasValue) return (ordinary.Value,main ? 0 : 7,9,12);
        if (!main) return (0,7,9,12);
        var alternate = Phase(admitted,source,target);
        return (alternate ?? 0,1,alternate.HasValue ? 1 : 0,12);
    }
    private static void Main(string[] args)
    {
        byte[] file = File.ReadAllBytes(args[0]);
        Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)) ==
            "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2", "audited installed image");
        int pe = BitConverter.ToInt32(file,60);
        byte[] Read(int rva, int length)
        {
            int table = pe+24+BitConverter.ToInt16(file,pe+20);
            for (int i=0;i<BitConverter.ToInt16(file,pe+6);i++)
            {
                int s=table+40*i, va=BitConverter.ToInt32(file,s+12), size=BitConverter.ToInt32(file,s+16);
                if (rva>=va && rva+length<=va+size)
                    return file.Skip(BitConverter.ToInt32(file,s+20)+rva-va).Take(length).ToArray();
            }
            throw new Exception("Invalid RVA");
        }
        IntPtr image=VirtualAlloc(IntPtr.Zero,(UIntPtr)0x7000000,0x3000,0x40);
        Check(image!=IntPtr.Zero,"allocate isolated executable image");
        try
        {
            IntPtr manager=image+0x60AD660;
            byte[] main=Read(0xE2610,0x635),ground=Read(0xE2F60,0x34E);
            Marshal.Copy(main,0,image+0xE2610,main.Length);
            Marshal.Copy(ground,0,image+0xE2F60,ground.Length);
            Marshal.WriteByte(image+0x1A64D0,0xC3); // fixture cookie check, no real game is called
            var random=new Random(781);
            var originalMain=Marshal.GetDelegateForFunctionPointer<Query>(image+0xE2610);
            var originalGround=Marshal.GetDelegateForFunctionPointer<Query>(image+0xE2F60);
            void Exercise(Query call, bool isMain, int limit, int iterations)
            {
                for (int iteration=0;iteration<iterations;iteration++)
                {
                    int count=iteration % (limit+1);
                    var edges=Enumerable.Range(0,count).Select(_ => new Edge(random.Next(0,30),random.Next(0,30),random.Next(-1,30),random.Next(4)==0)).ToArray();
                    // Include the historical all-gates-same-region case with an unreachable source.
                    if (count==199) edges=Enumerable.Repeat(new Edge(13,13,13,false),count).ToArray();
                    int source=count==199 ? 16 : random.Next(-1,30), target=count==199 ? 13 : random.Next(-1,30),mode=random.Next(-1,4);
                    new Span<byte>((void*)manager,0x2024+200*0x204).Clear();
                    Marshal.WriteInt32(manager,count+1);
                    for(int i=0;i<count;i++)
                    {
                        IntPtr e=manager+(i+1)*0x204;
                        Marshal.WriteInt32(e,0x2024,1);
                        Marshal.WriteInt32(e,0x2028,edges[i].Ladder ? 1 : 4);
                        Marshal.WriteInt32(e,0x203C,1);
                        Marshal.WriteInt32(e,0x2058,edges[i].A);
                        Marshal.WriteInt32(e,0x205C,edges[i].B);
                        Marshal.WriteInt32(e,0x220C,edges[i].C);
                    }
                    Marshal.WriteInt32(manager,0x98,9);
                    Marshal.WriteInt32(manager,0xC0,7);
                    Marshal.WriteInt32(manager,isMain ? 0xC4 : 0xC8,11);
                    var expected=Reference(edges,source,target,mode,isMain);
                    int result=call(manager,0,source,target,mode);
                    var actual=(result,Marshal.ReadInt32(manager,0xC0),Marshal.ReadInt32(manager,0x98),Marshal.ReadInt32(manager,isMain ? 0xC4 : 0xC8));
                    Check(actual==expected,$"parity main={isMain} count={count} source={source} target={target} mode={mode} actual={actual} expected={expected}");
                }
            }
            Exercise(originalMain,true,45,3000);
            Exercise(originalGround,false,90,3000);
            for(int i=0;i<2;i++)
            {
                bool isMain=i==0;
                int site=isMain ? RegionSearchCapacityAssembly.MainRva : RegionSearchCapacityAssembly.GroundRva;
                byte[] expected=isMain ? RegionSearchCapacityAssembly.MainBytes : RegionSearchCapacityAssembly.GroundBytes;
                Check(Read(site,14).SequenceEqual(expected),"actual native boundary bytes");
                using(var hook=new X64InlineHook((ulong)image.ToInt64()+(uint)site,14))
                {
                    Check(hook.DisplacedByteCount==14,"installed RedBird displacement");
                    hook.Generate((a,original,back)=>RegionSearchCapacityAssembly.Emit(a,original,back,(ulong)image.ToInt64(),isMain));
                    hook.Enable();
                    Exercise(isMain ? originalMain : originalGround,isMain,199,20000);
                    hook.Disable(); // private copied image, no game or other thread can enter it
                }
            }
            Console.WriteLine($"PASS: {checks} executed native/independent route and state comparisons, including 199 duplicate portals.");
        }
        finally {VirtualFree(image,UIntPtr.Zero,0x8000);}
    }
}
