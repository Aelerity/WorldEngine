using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// How much memory the game and the PC have, for the log lines around the hand-over of a whole
    /// road network (public issue 12: a 57 km map stopped there and its log could not say why).
    /// </summary>
    internal static class MemoryStatus
    {
        /// <summary>For example "memory: game 9.8 GB; PC 12.1 of 31.9 GB free, 20.4 GB left with the page file". Never throws.</summary>
        public static string Text()
        {
            try
            {
                var pc = new MemoryStatusEx { Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx)) };
                if (!GlobalMemoryStatusEx(ref pc)) return "memory: not known";
                var game = new ProcessMemoryCounters { Size = (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters)) };
                bool known = GetProcessMemoryInfo(GetCurrentProcess(), ref game, game.Size);
                return "memory: game " + (known ? GB((ulong)game.PagefileUsage) : "?") + " GB; PC " + GB(pc.AvailablePhysical) + " of " + GB(pc.TotalPhysical)
                    + " GB free, " + GB(pc.AvailablePageFile) + " GB left with the page file";
            }
            catch (Exception ex) { return "memory: not known (" + ex.GetType().Name + ")"; }
        }

        private static string GB(ulong bytes) => (bytes / 1073741824d).ToString("0.0", CultureInfo.InvariantCulture);

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint Size, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);
    }
}
