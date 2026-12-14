using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace APIShared
{
    /// <summary>Reads system-wide memory headroom without game or plugin initialization.</summary>
    public static class SystemMemory
    {
        /// <summary>
        /// Samples available physical memory and, when known, remaining system commit in bytes.
        /// On Linux the physical value is MemAvailable and commit is reported only under strict
        /// overcommit accounting. Windows processes (including Wine) use the Windows API view.
        /// A null commit value means no reliable limit was obtained, and zero means no headroom.
        /// A snapshot neither reserves memory nor describes per-process/container or GPU limits.
        /// Safe to call on any thread. Returns false if the OS could not supply physical headroom.
        /// </summary>
        public static bool TryGetAvailableBytes(out ulong physicalBytes, out ulong? commitBytes)
        {
            physicalBytes = 0;
            commitBytes = null;
            try
            {
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    if (!GetPerformanceInfo(out PerformanceInformation data, (uint)Marshal.SizeOf<PerformanceInformation>()))
                        return false;
                    ulong pageSize = data.PageSize.ToUInt64();
                    if (pageSize == 0) return false;
                    if (data.CommitLimit != UIntPtr.Zero)
                        commitBytes = checked(Remaining(data.CommitLimit.ToUInt64(), data.CommitTotal.ToUInt64()) * pageSize);
                    physicalBytes = checked(data.PhysicalAvailable.ToUInt64() * pageSize);
                    return true;
                }
                if (Environment.OSVersion.Platform == PlatformID.Unix)
                {
                    using (var memory = File.OpenText("/proc/meminfo"))
                        return TryReadLinux(memory, HasStrictLinuxCommit(), out physicalBytes, out commitBytes);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is OverflowException)
            {
                physicalBytes = 0;
                commitBytes = null;
            }
            return false;
        }

        private static bool HasStrictLinuxCommit()
        {
            try { return File.ReadAllText("/proc/sys/vm/overcommit_memory").Trim() == "2"; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static bool TryReadLinux(TextReader memory, bool strictCommit, out ulong physicalBytes, out ulong? commitBytes)
        {
            physicalBytes = 0;
            commitBytes = null;
            ulong? available = null, limit = null, used = null;
            string line;
            while ((line = memory.ReadLine()) != null)
            {
                if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) available = ParseKiB(line);
                else if (strictCommit && line.StartsWith("CommitLimit:", StringComparison.Ordinal)) limit = ParseKiB(line);
                else if (strictCommit && line.StartsWith("Committed_AS:", StringComparison.Ordinal)) used = ParseKiB(line);
            }
            if (!available.HasValue) return false;
            physicalBytes = available.Value;
            if (limit.HasValue && used.HasValue) commitBytes = Remaining(limit.Value, used.Value);
            return true;
        }

        private static ulong? ParseKiB(string line)
        {
            string[] fields = line.Substring(line.IndexOf(':') + 1).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 2 || fields[1] != "kB" ||
                !ulong.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) ||
                value > ulong.MaxValue / 1024) return null;
            return value * 1024;
        }

        private static ulong Remaining(ulong limit, ulong used) => limit > used ? limit - used : 0;

        [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPerformanceInfo(out PerformanceInformation info, uint size);

        [StructLayout(LayoutKind.Sequential)]
        private struct PerformanceInformation
        {
            internal uint Size;
            internal UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable;
            internal UIntPtr SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
            internal uint HandleCount, ProcessCount, ThreadCount;
        }
    }
}
