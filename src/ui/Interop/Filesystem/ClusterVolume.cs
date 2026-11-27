using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DiskMap
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct FsVolume
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Root;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Format;
        internal long FirstLba, Clusters, Serial, MftStart;
        internal int SectorsPerCluster;
    }

    internal sealed class ClusterVolume
    {
        public readonly string Name;
        internal readonly FsVolume Native;
        internal readonly long LastLba;
        public long FirstLba { get { return Native.FirstLba; } }
        public long ClusterCount { get { return Native.Clusters; } }
        public int SectorsPerCluster { get { return Native.SectorsPerCluster; } }
        internal string VolumeRoot { get { return Native.Root; } }
        internal long Serial { get { return Native.Serial; } }
        internal string FileSystem { get { return Native.Format; } }
        internal bool SupportsAllocationBitmap
        {
            get
            {
                return String.Equals(FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(FileSystem, "FAT", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(FileSystem, "FAT32", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase);
            }
        }
        internal long MftStartLcn { get { return Native.MftStart; } }

        public ClusterVolume(string name, long firstLba, long clusterCount, int sectorsPerCluster)
            : this(name, firstLba, clusterCount, sectorsPerCluster, null, 0, "NTFS", -1) { }

        internal ClusterVolume(string name, long firstLba, long clusterCount, int sectorsPerCluster,
            string volumeRoot, long serial, string fileSystem, long mftStartLcn)
            : this(name, new FsVolume { Root = volumeRoot, Format = fileSystem, FirstLba = firstLba,
                Clusters = clusterCount, Serial = serial, MftStart = mftStartLcn, SectorsPerCluster = sectorsPerCluster }) { }

        internal ClusterVolume(string name, FsVolume volume)
        {
            if (name == null) throw new ArgumentNullException("name");
            LastLba = FsLastLba(volume.FirstLba, volume.Clusters, volume.SectorsPerCluster);
            if (LastLba < 0) throw new ArgumentOutOfRangeException("volume");
            Native = volume;
            Name = name;
        }

        public override string ToString() { return Name; }
        internal long LbaAt(long lcn) { return FsLbaAt(FirstLba, ClusterCount, SectorsPerCluster, lcn); }
        internal long ClusterAt(long lba) { return FsClusterAt(FirstLba, ClusterCount, SectorsPerCluster, lba); }

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern long FsLastLba(long first, long clusters, int sectorsPerCluster);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern long FsLbaAt(long first, long clusters, int sectorsPerCluster, long lcn);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern long FsClusterAt(long first, long clusters, int sectorsPerCluster, long lba);
    }

    internal interface IClusterVolumeBackend
    {
        ClusterVolume[] EnumerateVolumes(PhysicalDisk disk);
        bool IsVolumeCurrent(PhysicalDisk disk, ClusterVolume volume);
    }

    internal static class NativeClusterVolumes
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int VolumeFound(ref FsVolume volume, string name);

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int FsEnumerateVolumes(int disk, long bytes, uint sectorBytes, VolumeFound add);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool FsVolumeCurrent(int disk, long bytes, uint sectorBytes, ref FsVolume expected);

        internal static ClusterVolume[] Enumerate(PhysicalDisk disk)
        {
            var result = new List<ClusterVolume>();
            if (disk.Map != null && disk.Number >= 0)
            {
                Exception callbackError = null;
                int error = FsEnumerateVolumes(disk.Number, disk.Length, disk.SectorBytes, delegate(ref FsVolume volume, string name) {
                    try { result.Add(new ClusterVolume(name, volume)); return 1; }
                    catch (Exception ex) { callbackError = ex; return 0; }
                });
                if (callbackError != null) throw callbackError;
                if (error != 0) throw new Win32Exception(error);
                result.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
            }
            return result.ToArray();
        }

        internal static bool IsCurrent(PhysicalDisk disk, ClusterVolume volume)
        {
            if (volume == null || volume.VolumeRoot == null || disk.Map == null) return false;
            FsVolume descriptor = volume.Native;
            return FsVolumeCurrent(disk.Number, disk.Length, disk.SectorBytes, ref descriptor);
        }
    }
}
