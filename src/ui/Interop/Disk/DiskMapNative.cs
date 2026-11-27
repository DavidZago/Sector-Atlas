using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct DiskPageData
    {
        internal long First, Count, Span, Stride;
        internal int Cells, Rows, Columns;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DiskProbeData { internal int Status, Error, Flags; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CellCheckCounts
    {
        internal long Unknown, Readable, Unreadable, Restricted, Error;
        private long partial; // The native state index is reserved for the tile summary.
        internal long Verified, VerifyFailed, Unsupported;
    }

    internal sealed class ResultMapHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private ResultMapHandle() : base(true) { }
        protected override bool ReleaseHandle() { DiskMapNative.DmFreeResultMap(handle); return true; }
    }

    internal static class DiskMapNative
    {
        private const string Library = "SectorIO.dll";
        private const CallingConvention C = CallingConvention.Cdecl;
        [DllImport(Library, CallingConvention = C)] internal static extern long DmDiskSectorCount(long bytes, uint sectorBytes);
        [DllImport(Library, CallingConvention = C)] internal static extern void DmDescribeCheck(int error, int attempted, SectorCheckMode mode, out DiskProbeData result);
        [DllImport(Library, CallingConvention = C)] internal static extern ResultMapHandle DmCreateResultMap(long sectors);
        [DllImport(Library, CallingConvention = C)] internal static extern void DmFreeResultMap(IntPtr map);
        [DllImport(Library, CallingConvention = C)] internal static extern long DmCachedCount(ResultMapHandle map);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmGetResult(ResultMapHandle map, long lba, out DiskProbeData result);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmRecordResult(ResultMapHandle map, long first, long count, DiskProbeData result);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmCellStates(ResultMapHandle map, ref DiskPageData page, [Out] byte[] states, int capacity);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmSummarizeCells(ResultMapHandle map,
            ref DiskPageData page, [Out] byte[] states, [Out] CellCheckCounts[] counts, int capacity);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmPageMake(long first, long count, long span, long stride, int rows, int columns, out DiskPageData page);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmFixedPage(long total, long lba, uint bytes, SectorView view, out DiskPageData page);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmClusterPage(long total, long origin, long clusters, long sectors, long lba, SectorView view, out DiskPageData page);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmScaledPage(long total, long lba, long stride, long span, out DiskPageData page);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmNeighborPage(long total, ref DiskPageData source, int direction, out DiskPageData destination);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmPageCell(ref DiskPageData page, int index, out long first, out long count);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmPageIndex(ref DiskPageData page, long lba);
        [DllImport(Library, CallingConvention = C)] internal static extern int DmZoomLevels(long total, uint bytes, [Out] long[] levels, int capacity);
        [DllImport(Library, CallingConvention = C, CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int DmParseLba(string text, long total, out long value);

        internal static void CheckResult(int error, string parameter)
        {
            if (error == 87) throw new ArgumentOutOfRangeException(parameter);
            if (error == 8) throw new OutOfMemoryException();
            if (error != 0) throw new Win32Exception(error);
        }
    }
}
