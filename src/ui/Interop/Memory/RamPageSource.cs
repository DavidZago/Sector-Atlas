using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DiskMap
{
    // Managed presentation records. Native declarations correspond to memory/memory.h.
    internal sealed class RamRange
    {
        internal readonly long FirstPfn, PageCount;
        internal RamRange(long first, long count)
        {
            if (first < 0 || count < 1 || first > long.MaxValue - count) throw new ArgumentOutOfRangeException("count");
            FirstPfn = first; PageCount = count;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRamRange
    {
        internal long First, Count;
        internal NativeRamRange(RamRange range) { First = range.FirstPfn; Count = range.PageCount; }
    }

    internal enum RamPageKind { Process, Kernel, File, Available, Other, Unknown }

    internal sealed class RamPage
    {
        internal readonly long Pfn;
        internal readonly RamPageKind Kind;
        internal readonly string Use, State, Owner;
        internal readonly int? ProcessId;

        internal RamPage(long pfn, RamPageKind kind, string use, string state, string owner, int? processId)
        {
            Pfn = pfn; Kind = kind; Use = use; State = state; Owner = owner; ProcessId = processId;
        }
    }

    internal static class RamPageSource
    {
        internal const int MaxPages = 4096;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void RangeCallback(long first, long count);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PageInfo
        {
            internal RamPageKind Kind;
            internal int Use, State, Pid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] internal string Image;
        }

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern uint DmRamRanges(RangeCallback emit);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern uint DmRamPages(
            NativeRamRange range, long first, int count, [Out] PageInfo[] pages, IntPtr kinds);

        internal static RamRange[] GetRanges()
        {
            var ranges = new List<RamRange>();
            CheckStatus(DmRamRanges((first, count) => ranges.Add(new RamRange(first, count))), "physical RAM ranges");
            return ranges.ToArray();
        }

        private static void CheckCount(int count)
        {
            if (count < 1 || count > MaxPages) throw new ArgumentOutOfRangeException("count");
        }

        internal static RamPage[] ReadPages(RamRange range, long first, int count)
        {
            CheckCount(count);
            var rows = new PageInfo[count];
            CheckStatus(DmRamPages(new NativeRamRange(range), first, count, rows, IntPtr.Zero), "physical RAM pages");
            return Present(rows, first);
        }

        private static readonly string[] States = { "Zeroed", "Free", "Standby", "Modified",
            "Modified (no write)", "Bad", "Active", "Transition" };
        private static readonly string[] Uses = { "Process private", "Mapped file", "Pagefile-backed section",
            "Page table", "Paged pool", "Nonpaged pool", "System PTE", "Session private",
            "File system metadata", "AWE", "Driver locked", "Kernel stack" };

        private static RamPage[] Present(PageInfo[] rows, long first)
        {
            var pages = new RamPage[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                string use = row.Use < Uses.Length ? Uses[row.Use] : "Unknown use (" + row.Use + ")";
                string owner = "Owner unavailable";
                if (row.Kind == RamPageKind.Available) { use = "Unallocated"; owner = "No owner"; }
                else if (row.State == 5) { use = "Bad page"; owner = "No owner"; }
                else if (row.Kind == RamPageKind.Process)
                    owner = row.Pid == 0 ? "Process owner unavailable" :
                        String.IsNullOrEmpty(row.Image) ? "Process name unavailable" : row.Image;
                else if (row.Kind == RamPageKind.Kernel) owner = "Windows kernel";
                else if (row.Kind == RamPageKind.File) owner = "File-backed memory";
                else if (row.Use == 2) owner = "Section-backed memory";
                else if (row.Use == 7) owner = "Windows session";
                pages[i] = new RamPage(first+i, row.Kind, use, States[row.State], owner, row.Pid == 0 ? (int?)null : row.Pid);
            }
            return pages;
        }

        internal static void CheckStatus(uint status, string operation)
        {
            if (status == 0) return;
            if (status == 0xc00000ef) throw new ArgumentOutOfRangeException("count");
            string detail = " (" + operation + ", NTSTATUS 0x" + status.ToString("X8") + ").";
            if (status == 0xc0000022 || status == 0xc0000061 || status == 0x00000106)
                throw new UnauthorizedAccessException("Windows denied the RAM page map" + detail +
                    " Use Sector Atlas (Admin) with an account granted the Profile single process privilege.");
            if (status == 0xc0000002 || status == 0xc0000003 || status == 0xc00000bb ||
                status == 0xc000000d || status == 0xc0000059)
                throw new NotSupportedException("This Windows build does not support this physical memory query" + detail);
            throw new InvalidOperationException("Windows could not complete the physical memory query" + detail);
        }

        internal static void CheckWin32(uint status)
        {
            if (status == 87) throw new ArgumentOutOfRangeException("range");
            if (status != 0) throw new Win32Exception((int)status);
        }
    }
}
