using System;
using System.Collections.Generic;

namespace DiskMap
{
    public enum SectorProbeStatus
    {
        Unknown, Readable, ReadError, AccessDenied, DeviceChanged, Unavailable, InvalidRequest, Cancelled, Failed,
        Verified, VerifyError, VerifyUnsupported
    }

    public enum SectorCheckMode { Verify, Read }

    public sealed class SectorProbe
    {
        private const int AttemptedFlag = 1, VerifyFlag = 2;
        private static readonly Dictionary<long, SectorProbe> projections = new Dictionary<long, SectorProbe>();
        internal static readonly SectorProbe Unknown = new SectorProbe(new DiskProbeData());
        internal readonly DiskProbeData Data;
        public SectorProbeStatus Status { get { return (SectorProbeStatus)Data.Status; } }
        public int ErrorCode { get { return Data.Error; } }
        public SectorCheckMode Mode { get { return (Data.Flags & VerifyFlag) != 0 ? SectorCheckMode.Verify : SectorCheckMode.Read; } }
        public bool OperationAttempted { get { return (Data.Flags & AttemptedFlag) != 0; } }
        public bool ReadAttempted { get { return Mode == SectorCheckMode.Read && OperationAttempted; } }

        private SectorProbe(DiskProbeData data) { Data = data; }
        internal static SectorProbe Project(DiskProbeData data)
        {
            if (data.Status == (int)SectorProbeStatus.Unknown) return Unknown;
            // Project equal native outcomes to the same immutable UI object, including cached reads.
            long key = ((long)data.Error << 32) | ((uint)data.Status << 2) | (uint)data.Flags;
            lock (projections)
            {
                SectorProbe probe;
                if (!projections.TryGetValue(key, out probe)) projections.Add(key, probe = new SectorProbe(data));
                return probe;
            }
        }
        public string CellState
        {
            get {
                switch (Status) {
                    case SectorProbeStatus.Unknown: return "Unknown";
                    case SectorProbeStatus.Readable: return "Readable";
                    case SectorProbeStatus.ReadError: return "Unreadable";
                    case SectorProbeStatus.AccessDenied: return "Restricted";
                    case SectorProbeStatus.Verified: return "Verified";
                    case SectorProbeStatus.VerifyError: return "Verify failed";
                    case SectorProbeStatus.VerifyUnsupported: return "Unsupported";
                    default: return "Error";
                }
            }
        }
        internal static SectorProbe FromNative(int error, int attempted, SectorCheckMode mode)
        {
            DiskProbeData data;
            DiskMapNative.DmDescribeCheck(error, attempted, mode, out data);
            return Project(data);
        }
        internal static SectorProbe UnverifiedMedia(int errorCode) { return FromNative(errorCode, 2, SectorCheckMode.Read); }
        public static SectorProbe FromWin32(int errorCode, bool readAttempted) { return FromNative(errorCode, readAttempted ? 1 : 0, SectorCheckMode.Read); }
    }

    public struct SectorRange
    {
        public long FirstLba { get; private set; }
        public long SectorCount { get; private set; }
        public long LastLba { get { return FirstLba + (SectorCount - 1); } }
        public SectorRange(long firstLba, long sectorCount) : this()
        {
            if (firstLba < 0) throw new ArgumentOutOfRangeException("firstLba");
            if (sectorCount <= 0 || sectorCount > long.MaxValue - firstLba) throw new ArgumentOutOfRangeException("sectorCount");
            FirstLba = firstLba; SectorCount = sectorCount;
        }
    }

    public enum SectorView { WholeDrive, HalfGiB, OneMiB, ClusterSectors }

    public sealed class SectorPage
    {
        public const int MaxCells = 1024;
        internal DiskPageData Data;
        internal long PageSpan { get { return Data.Span; } }
        public SectorRange Range { get { return new SectorRange(Data.First, Data.Count); } }
        public long FirstLba { get { return Data.First; } }
        public long LastLba { get { return Range.LastLba; } }
        public long SectorsPerCell { get { return Data.Stride; } }
        public int CellCount { get { return Data.Cells; } }
        public int Rows { get { return Data.Rows; } }
        public int Columns { get { return Data.Columns; } }
        internal SectorPage(DiskPageData data) { Data = data; }
        internal SectorPage(SectorRange range, long pageSpan) : this(range, pageSpan, 0) { }
        internal SectorPage(SectorRange range, long pageSpan, long sectorsPerCell, int rows = 0, int columns = 0)
        {
            if (DiskMapNative.DmPageMake(range.FirstLba, range.SectorCount, pageSpan, sectorsPerCell, rows, columns, out Data) == 0)
                throw new ArgumentOutOfRangeException("range");
        }
        public SectorRange GetCell(int index)
        {
            long first, count;
            if (DiskMapNative.DmPageCell(ref Data, index, out first, out count) == 0) throw new ArgumentOutOfRangeException("index");
            return new SectorRange(first, count);
        }
        public int IndexOf(long lba) { return DiskMapNative.DmPageIndex(ref Data, lba); }
    }

    public sealed class SectorMap
    {
        private static readonly string[] States = { "Unknown", "Readable", "Unreadable", "Restricted", "Error", "Partial",
                                                   "Verified", "Verify failed", "Unsupported" };
        private readonly ResultMapHandle handle;
        public long SectorCount { get; private set; }
        public long CachedCount { get { return DiskMapNative.DmCachedCount(handle); } }

        public SectorMap(long sectorCount)
        {
            if (sectorCount < 1) throw new ArgumentOutOfRangeException("sectorCount");
            SectorCount = sectorCount;
            handle = DiskMapNative.DmCreateResultMap(sectorCount);
            if (handle.IsInvalid) throw new OutOfMemoryException();
        }
        public SectorPage Overview() { return Zoom(new SectorRange(0, SectorCount)); }
        public SectorPage Zoom(SectorRange range)
        {
            if (range.SectorCount < 1 || range.LastLba >= SectorCount) throw new ArgumentOutOfRangeException("range");
            return new SectorPage(range, range.SectorCount);
        }
        public SectorPage PageAt(long lba) { return PageAt(lba, 1); }
        public SectorPage FixedPageAt(long lba, uint sectorBytes, SectorView view)
        {
            DiskPageData data;
            if (DiskMapNative.DmFixedPage(SectorCount, lba, sectorBytes, view, out data) == 0)
                throw new ArgumentOutOfRangeException("lba");
            return new SectorPage(data);
        }
        internal SectorPage ClusterPageAt(ClusterVolume volume, long lba, SectorView view)
        {
            DiskPageData data;
            if (DiskMapNative.DmClusterPage(SectorCount, volume.FirstLba, volume.ClusterCount, volume.SectorsPerCluster, lba, view, out data) == 0)
                throw new ArgumentOutOfRangeException("lba");
            return new SectorPage(data);
        }
        public long[] ZoomLevels(uint sectorBytes)
        {
            var levels = new long[20];
            int n = DiskMapNative.DmZoomLevels(SectorCount, sectorBytes, levels, levels.Length);
            if (n == 0) throw new ArgumentOutOfRangeException("sectorBytes");
            Array.Resize(ref levels, n);
            return levels;
        }
        public SectorPage PageAt(long lba, long sectorsPerCell) { return ScaledPage(lba, sectorsPerCell, 0); }
        public SectorPage PageAt(long lba, long sectorsPerCell, long pageSpan)
        {
            if (sectorsPerCell < 1 || pageSpan < 1) throw new ArgumentOutOfRangeException("pageSpan");
            return ScaledPage(lba, sectorsPerCell, pageSpan);
        }
        private SectorPage ScaledPage(long lba, long stride, long span)
        {
            DiskPageData data;
            if (DiskMapNative.DmScaledPage(SectorCount, lba, stride, span, out data) == 0) throw new ArgumentOutOfRangeException("lba");
            return new SectorPage(data);
        }
        public SectorPage Previous(SectorPage page) { return Neighbor(page, -1); }
        public SectorPage Next(SectorPage page) { return Neighbor(page, 1); }
        private SectorPage Neighbor(SectorPage page, int direction)
        {
            DiskPageData data;
            if (DiskMapNative.DmNeighborPage(SectorCount, ref page.Data, direction, out data) == 0) throw new ArgumentOutOfRangeException("page");
            return data.First == page.FirstLba ? page : new SectorPage(data);
        }
        public bool TryParseLba(string text, out long lba)
        {
            if (text != null && text.IndexOf('\0') >= 0) { lba = -1; return false; }
            return DiskMapNative.DmParseLba(text == null ? null : text.Trim(), SectorCount, out lba) != 0;
        }
        public SectorProbe Get(long lba)
        {
            DiskProbeData result;
            DiskMapNative.CheckResult(DiskMapNative.DmGetResult(handle, lba, out result), "lba");
            return SectorProbe.Project(result);
        }
        public void Record(long lba, SectorProbe result) { RecordRange(lba, 1, result); }
        public void RecordRange(long firstLba, long sectorCount, SectorProbe result)
        {
            if (result == null) throw new ArgumentNullException("result");
            DiskMapNative.CheckResult(DiskMapNative.DmRecordResult(handle, firstLba, sectorCount, result.Data), "sectorCount");
        }
        public string[] CellStates(SectorPage page)
        {
            var states = new byte[page.CellCount];
            DiskMapNative.CheckResult(DiskMapNative.DmCellStates(handle, ref page.Data, states, states.Length), "page");
            return Array.ConvertAll(states, value => States[value]);
        }

        internal CellCheckCounts[] CellCheckCounts(SectorPage page, out string[] states)
        {
            var indexes = new byte[page.CellCount];
            var totals = new CellCheckCounts[page.CellCount];
            DiskMapNative.CheckResult(DiskMapNative.DmSummarizeCells(handle, ref page.Data, indexes, totals, totals.Length), "page");
            states = Array.ConvertAll(indexes, value => States[value]);
            return totals;
        }
    }
}
