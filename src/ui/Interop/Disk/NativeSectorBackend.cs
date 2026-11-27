using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace DiskMap
{
    internal enum DiskMediaType : uint
    {
        Unknown = 0,
        Hdd = 3,
        Ssd = 4,
        StorageClassMemory = 5
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DiskAllocation
    {
        internal int DiskNumber, VolumeCount;
        internal long DiskBytes, TotalBytes, FreeBytes;
    }

    internal sealed class PhysicalDisk
    {
        public readonly string Path;
        public readonly string Name;
        public readonly int Number;
        public readonly long Length;
        public readonly uint SectorBytes;
        public readonly uint GeometryError;
        public readonly long MediaCount;
        public DiskMediaType MediaType { get; internal set; }
        internal DiskAllocation Allocation { get; set; }
        public SectorMap Map { get; private set; }
        public string UnavailableReason { get; private set; }
        public long LastLba = -1;
        public SectorProbe LastResult;

        public PhysicalDisk(string devicePath, string name, int number, long length, uint sectorBytes, uint geometryError, long mediaCount)
        {
            Path = devicePath;
            Number = number;
            Name = string.IsNullOrWhiteSpace(name) ? "Disk device" : name;
            Length = length;
            SectorBytes = sectorBytes;
            GeometryError = geometryError;
            MediaCount = mediaCount;
            if (geometryError != 0)
                UnavailableReason = "Windows could not report the disk geometry. " + NativeSectorBackend.ErrorText((int)geometryError);
            else
            {
                long sectors = DiskMapNative.DmDiskSectorCount(length, sectorBytes);
                if (sectors == 0) UnavailableReason = "Windows did not return a usable disk length and logical sector size.";
                else Map = new SectorMap(sectors);
            }
        }

        public string DisplayNumber
        {
            get
            {
                string name;
                switch (MediaType)
                {
                    case DiskMediaType.Hdd: name = "Physical HDD"; break;
                    case DiskMediaType.Ssd: name = "Physical SSD"; break;
                    case DiskMediaType.StorageClassMemory: name = "Physical SCM"; break;
                    default: name = "Physical disk"; break;
                }
                return Number >= 0 ? name + " " + Number : name;
            }
        }

        public void MediaChanged(SectorProbe result)
        {
            Map = null;
            Allocation = new DiskAllocation();
            LastResult = null;
            UnavailableReason = "Windows could no longer verify the same device and media. Refresh the drive list to start a new map. " +
                NativeSectorBackend.ErrorText(result.ErrorCode);
        }
    }

    internal interface ISectorBackend
    {
        PhysicalDisk[] Enumerate();
        SectorProbe Probe(PhysicalDisk disk, long lba, SectorCheckMode mode);
    }

    internal interface IRangeSectorBackend
    {
        SectorProbe ProbeRange(PhysicalDisk disk, long firstLba, long sectorCount, SectorCheckMode mode, CancellationToken cancellationToken,
            Action<long, long, SectorProbe> record);
    }

    internal sealed class NativeSectorBackend : ISectorBackend, IRangeSectorBackend, IClusterVolumeBackend, IClusterOwnershipBackend, IClusterAllocationBackend, IFileExtentIndexBackend, ITrackedFileBackend, IWindowsAppCatalog, IInstallFolderBackend
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DiskFound([MarshalAs(UnmanagedType.LPWStr)] string path, [MarshalAs(UnmanagedType.LPWStr)] string name,
            int number, long length, uint sectorBytes, uint geometryError, long mediaCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int CancelRequested();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReportSectors(long firstLba, long sectorCount, uint error);

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern uint DmEnumerateDisks(DiskFound callback);

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint FsQueryDiskSpace([In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] DiskAllocation[] disks, int count);

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern void DmQueryDiskMediaTypes(int count,
            [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 0)] string[] paths,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] DiskMediaType[] types);

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern uint DmProbeSector([MarshalAs(UnmanagedType.LPWStr)] string path, int number, long length,
            uint sectorBytes, long lba, long expectedMediaCount, out int readAttempted);

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern uint DmProbeRange([MarshalAs(UnmanagedType.LPWStr)] string path, int number, long length,
            uint sectorBytes, long firstLba, long sectorCount, long expectedMediaCount,
            CancelRequested cancelled, ReportSectors report, out int readAttempted);

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint DmVerifySector([MarshalAs(UnmanagedType.LPWStr)] string path, int number, long length,
            uint sectorBytes, long lba, long expectedMediaCount, out int attempted);

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint DmVerifyRange([MarshalAs(UnmanagedType.LPWStr)] string path, int number, long length,
            uint sectorBytes, long firstLba, long sectorCount, long expectedMediaCount,
            CancelRequested cancelled, ReportSectors report, out int attempted);

        public PhysicalDisk[] Enumerate()
        {
            var list = new List<PhysicalDisk>();
            ExceptionDispatchInfo callbackError = null;
            uint error = DmEnumerateDisks(delegate(string path, string name, int number, long length, uint sectorBytes, uint geometryError, long mediaCount) {
                if (callbackError != null) return;
                try { list.Add(new PhysicalDisk(path, name, number, length, sectorBytes, geometryError, mediaCount)); }
                catch (Exception ex) { callbackError = ExceptionDispatchInfo.Capture(ex); }
            });
            if (callbackError != null) callbackError.Throw();
            if (error != 0)
                throw new Win32Exception((int)error, ErrorText((int)error));
            var mediaTypes = new DiskMediaType[list.Count];
            DmQueryDiskMediaTypes(list.Count, list.Select(d => d.Path).ToArray(), mediaTypes);
            for (int i = 0; i < list.Count; ++i) list[i].MediaType = mediaTypes[i];
            var space = list.Select(d => new DiskAllocation { DiskNumber = d.Number, DiskBytes = d.Length }).ToArray();
            if (space.Length != 0 && FsQueryDiskSpace(space, space.Length) == 0)
                for (int i = 0; i < space.Length; ++i) list[i].Allocation = space[i];
            return list.OrderBy(d => d.Number < 0 ? int.MaxValue : d.Number).ThenBy(d => d.Name).ToArray();
        }

        public SectorProbe Probe(PhysicalDisk disk, long lba, SectorCheckMode mode)
        {
            int attempted;
            uint error = mode == SectorCheckMode.Read
                ? DmProbeSector(disk.Path, disk.Number, disk.Length, disk.SectorBytes, lba, disk.MediaCount, out attempted)
                : DmVerifySector(disk.Path, disk.Number, disk.Length, disk.SectorBytes, lba, disk.MediaCount, out attempted);
            return SectorProbe.FromNative((int)error, attempted, mode);
        }

        public ClusterVolume[] EnumerateVolumes(PhysicalDisk disk)
        {
            return NativeClusterVolumes.Enumerate(disk);
        }

        public WindowsAppEntry[] ListApps(CancellationToken token)
        {
            return NativeWindowsAppCatalog.ListApps(token);
        }

        public InstallFolderMap ScanInstallFolder(string path, CancellationToken token, Action<int> progress)
        {
            return NativeInstallFolder.Scan(path, token, progress);
        }

        public TrackedFileMap TrackFile(string path, CancellationToken token)
        {
            return NativeTrackedFile.Read(path, token);
        }

        public bool IsVolumeCurrent(PhysicalDisk disk, ClusterVolume volume)
        {
            return NativeClusterVolumes.IsCurrent(disk, volume);
        }

        public MftLayout ReadMftLayout(PhysicalDisk disk, ClusterVolume volume, CancellationToken token)
        {
            return NativeMftExtents.Read(disk, volume, token);
        }

        public ClusterOwner[] ReadOwners(PhysicalDisk disk, ClusterVolume volume, long firstCluster, int count, CancellationToken token)
        {
            return NativeClusterOwners.Read(disk, volume, firstCluster, count, token);
        }

        public long[] CountFreeClusters(PhysicalDisk disk, ClusterVolume volume, long firstCluster,
            long clustersPerGroup, int count, CancellationToken token)
        {
            return NativeClusterOwners.CountFreeClusters(disk, volume, firstCluster, clustersPerGroup, count, token);
        }

        public IFileOwnerIndex BuildFileIndex(PhysicalDisk disk, ClusterVolume volume, CancellationToken token)
        {
            return FileExtentIndex.Build(disk, volume, token);
        }

        public SectorProbe ProbeRange(PhysicalDisk disk, long firstLba, long sectorCount, SectorCheckMode mode, CancellationToken cancellationToken,
            Action<long, long, SectorProbe> record)
        {
            if (record == null) throw new ArgumentNullException("record");
            ExceptionDispatchInfo callbackError = null;
            ReportSectors report = delegate(long start, long count, uint errorCode) {
                try
                {
                    record(start, count, SectorProbe.FromNative((int)errorCode, 1, mode));
                    return 1;
                }
                catch (Exception ex)
                {
                    // Managed exceptions must not escape the reverse P/Invoke callback.
                    callbackError = ExceptionDispatchInfo.Capture(ex);
                    return 0;
                }
            };
            int attempted;
            CancelRequested cancelled = delegate { return cancellationToken.IsCancellationRequested ? 1 : 0; };
            uint error = mode == SectorCheckMode.Read
                ? DmProbeRange(disk.Path, disk.Number, disk.Length, disk.SectorBytes, firstLba, sectorCount,
                    disk.MediaCount, cancelled, report, out attempted)
                : DmVerifyRange(disk.Path, disk.Number, disk.Length, disk.SectorBytes, firstLba, sectorCount,
                    disk.MediaCount, cancelled, report, out attempted);
            if (callbackError != null) callbackError.Throw();
            return SectorProbe.FromNative((int)error, attempted, mode);
        }

        internal static string ErrorText(int error)
        {
            return "Win32 " + error + " · " + new Win32Exception(error).Message;
        }
    }
}
