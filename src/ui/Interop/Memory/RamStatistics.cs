using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DiskMap
{
    public sealed class RamProcessUsage
    {
        public int ProcessId { get; private set; }
        public string Name { get; private set; }
        public long WorkingSetBytes { get; private set; }
        internal RamProcessUsage(int pid, string name, long bytes) { ProcessId = pid; Name = name; WorkingSetBytes = bytes; }
    }

    public sealed class RamStatistics
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Snapshot
        {
            internal long Time, PageBytes, TotalBytes, AvailableBytes, PagedPoolBytes, NonpagedPoolBytes;
            internal uint ProcessError;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate void ProcessCallback(int pid, [MarshalAs(UnmanagedType.LPWStr)] string name, long bytes);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern uint DmRamStats(out Snapshot snapshot, ProcessCallback emit);

        public DateTime CapturedAtUtc { get; private set; }
        public int PageSize { get; private set; }
        public long TotalBytes { get; private set; }
        public long AvailableBytes { get; private set; }
        public long UsedBytes { get { return TotalBytes - AvailableBytes; } }
        public long KernelPagedPoolBytes { get; private set; }
        public long KernelNonpagedPoolBytes { get; private set; }
        public RamProcessUsage[] Processes { get; private set; }
        public string ProcessListError { get; private set; }

        public static RamStatistics Capture()
        {
            return Capture(new List<RamProcessUsage>());
        }

        internal static RamStatistics CaptureSummary()
        {
            return Capture(null);
        }

        private static RamStatistics Capture(List<RamProcessUsage> processes)
        {
            Snapshot native;
            ProcessCallback emit = null;
            if (processes != null) emit = (pid, name, bytes) => processes.Add(new RamProcessUsage(pid, name, bytes));
            RamPageSource.CheckWin32(DmRamStats(out native, emit));
            return new RamStatistics {
                CapturedAtUtc = DateTime.FromFileTimeUtc(native.Time), PageSize = (int)native.PageBytes,
                TotalBytes = native.TotalBytes, AvailableBytes = native.AvailableBytes,
                KernelPagedPoolBytes = native.PagedPoolBytes, KernelNonpagedPoolBytes = native.NonpagedPoolBytes,
                Processes = processes == null ? new RamProcessUsage[0] : processes.ToArray(),
                ProcessListError = native.ProcessError == 0 ? null : new Win32Exception((int)native.ProcessError).Message
            };
        }
    }
}
