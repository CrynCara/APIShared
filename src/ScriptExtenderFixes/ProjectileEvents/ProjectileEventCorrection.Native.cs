using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using APIShared.DependencyBootstrap;

namespace APIShared.ScriptExtenderFixes
{
    internal static partial class ProjectileEventCorrection
    {
        private const string NativeHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        private const int ProjectileStride = 0xE8;

        private static readonly Site[] sites =
        {
            new Site("killed", "OnUnitKilledByProjectile", "42 8B 84 0E ? ? ? ? 46 89 94 0E", 0x193363,
                new byte[] { 0x42, 0x8B, 0x84, 0x0E, 0x98, 0x06, 0, 0, 0x46, 0x89, 0x94, 0x0E, 0x08, 0x09, 0, 0 }),
            new Site("damaged", "OnUnitTakeProjectileDamageEx", "42 0F B7 8C 0E ? ? ? ? 66 85 C9", 0x19307E,
                new byte[] { 0x42, 0x0F, 0xB7, 0x8C, 0x0E, 0xB6, 0x0A, 0, 0, 0x66, 0x85, 0xC9, 0x0F, 0x84, 0x8B, 0, 0, 0 })
        };

        private static IntPtr checkedImage;
        private static bool nativeHashMatches;

        private static bool CheckNativeSite(Site site, Assembly extender)
        {
            var library = extender.GetType("SHCDESE.API.LowLevel.CrusaderLibrary", throwOnError: true);
            var instance = library.GetProperty("Instance").GetValue(null);
            var image = (IntPtr)library.GetField("LibraryModuleHandle", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(instance);
            if (image == IntPtr.Zero)
                return false;
            // Both registrations are prepared on the Extender's single native setup path.
            if (image != checkedImage)
            {
                nativeHashMatches = CheckNativeHash(image);
                checkedImage = image;
            }
            if (!nativeHashMatches)
                return false;

            var snapshot = (byte[])library.GetField("LibrarySnapshot", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(instance);
            if (snapshot == null || snapshot.Length < site.Rva + site.Bytes.Length ||
                !snapshot.Skip(site.Rva).Take(site.Bytes.Length).SequenceEqual(site.Bytes))
            {
                ProbeTrace.Error(site.Event + ": Extender load snapshot differs at RVA 0x" + site.Rva.ToString("X"));
                return false;
            }
            var live = new byte[site.Bytes.Length];
            Marshal.Copy(IntPtr.Add(image, site.Rva), live, 0, live.Length);
            if (live.SequenceEqual(site.Bytes))
                return true;
            ProbeTrace.Error(site.Event + ": foreign native patch at RVA 0x" + site.Rva.ToString("X"));
            return false;
        }

        private static bool CheckNativeHash(IntPtr module)
        {
            var path = new StringBuilder(32768);
            uint length = GetModuleFileName(module, path, path.Capacity);
            if (length != 0 && length < path.Capacity && File.Exists(path.ToString()) &&
                string.Equals(ProbeIdentity.Hash(path.ToString()), NativeHash, StringComparison.OrdinalIgnoreCase))
                return true;
            ProbeTrace.Error("Projectile event correction: the loaded CrusaderDE.dll does not match the audited image.");
            return false;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern uint GetModuleFileName(IntPtr module, StringBuilder path, int capacity);

        private sealed class Site
        {
            internal readonly string Kind;
            internal readonly string Event;
            internal readonly string Pattern;
            internal readonly int Rva;
            internal readonly byte[] Bytes;

            internal Site(string kind, string eventName, string pattern, int rva, byte[] bytes)
            {
                Kind = kind;
                Event = eventName;
                Pattern = pattern;
                Rva = rva;
                Bytes = bytes;
            }
        }
    }
}
