using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileMapRun
    {
        internal readonly long First, Count;
        internal FileMapRun(long first, long count) { First = first; Count = count; }
        internal long Last { get { return checked(First + (Count - 1)); } }
    }

    // Both arrays use physical disk LBAs here. Cluster runs cover full allocation units.
    internal sealed class TrackedFileMap
    {
        internal readonly ClusterVolume Volume;
        internal readonly int DiskNumber, SectorStatus;
        internal readonly long DiskBytes, FileBytes, ClusterCount, DataSectorCount;
        internal readonly uint SectorBytes, Flags;
        internal readonly FileMapRun[] Allocation, Data;

        internal TrackedFileMap(ClusterVolume volume, int disk, long diskBytes, uint sectorBytes,
            long fileBytes, FileMapRun[] clusters, FileMapRun[] sectors, int sectorStatus, uint flags)
        {
            Volume = volume;
            DiskNumber = disk;
            DiskBytes = diskBytes;
            SectorBytes = sectorBytes;
            FileBytes = fileBytes;
            SectorStatus = sectorStatus;
            Flags = flags;
            Allocation = new FileMapRun[clusters.Length];
            Data = sectors;
            for (int i = 0; i < clusters.Length; i++)
            {
                FileMapRun run = clusters[i];
                if (run.Count <= 0 || run.First < 0 || run.Last >= volume.ClusterCount)
                    throw new InvalidDataException("The file allocation is outside its volume.");
                Allocation[i] = new FileMapRun(volume.LbaAt(run.First), checked(run.Count * volume.SectorsPerCluster));
                ClusterCount = checked(ClusterCount + run.Count);
            }
            foreach (FileMapRun run in Data) DataSectorCount = checked(DataSectorCount + run.Count);
        }

        internal bool SameVolume(ClusterVolume other)
        {
            return other != null && String.Equals(Volume.VolumeRoot, other.VolumeRoot, StringComparison.OrdinalIgnoreCase) &&
                Volume.Serial == other.Serial && Volume.FirstLba == other.FirstLba &&
                Volume.ClusterCount == other.ClusterCount && Volume.SectorsPerCluster == other.SectorsPerCluster;
        }

        // Find the first run ending at or beyond the requested address in physical order.
        internal static int RunAtOrAfter(FileMapRun[] runs, long address)
        {
            int lo = 0, hi = runs.Length;
            while (lo < hi)
            {
                int middle = lo + (hi - lo) / 2;
                if (runs[middle].Last < address) lo = middle + 1;
                else hi = middle;
            }
            return lo;
        }

        internal long FirstMatch(long first, long last, bool dataOnly)
        {
            FileMapRun[] runs = dataOnly ? Data : Allocation;
            int i = RunAtOrAfter(runs, first);
            return i < runs.Length && runs[i].First <= last ? Math.Max(first, runs[i].First) : -1;
        }
    }

    internal interface ITrackedFileBackend
    {
        TrackedFileMap TrackFile(string path, CancellationToken token);
    }

    internal static class NativeTrackedFile
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Runs { internal IntPtr Items; internal int Count, Capacity; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct Snapshot
        {
            internal FsVolume Volume;
            internal int Disk;
            internal uint SectorBytes;
            internal long DiskBytes, FileBytes;
            internal Runs Clusters, Sectors;
            internal int SectorStatus;
            internal uint Flags;
        }

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int FsTrackFile(string path, SafeWaitHandle cancel, out Snapshot result);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void FsFreeTrackedFile(ref Snapshot result);

        private static FileMapRun[] Copy(Runs runs)
        {
            var result = new FileMapRun[runs.Count];
            for (int i = 0; i < result.Length; i++)
                result[i] = (FileMapRun)Marshal.PtrToStructure(IntPtr.Add(runs.Items, checked(i * 16)), typeof(FileMapRun));
            return result;
        }

        // Folder callbacks lend their native arrays only until the visitor returns.
        internal static TrackedFileMap CopySnapshot(Snapshot result, ClusterVolume knownVolume = null)
        {
            FsVolume volume = result.Volume;
            if (knownVolume != null && (volume.Serial != knownVolume.Serial || volume.FirstLba != knownVolume.FirstLba ||
                volume.Clusters != knownVolume.ClusterCount || volume.SectorsPerCluster != knownVolume.SectorsPerCluster ||
                !String.Equals(volume.Format, knownVolume.FileSystem, StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(volume.Root, knownVolume.VolumeRoot, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The volume changed while Windows was locating these files.");
            return new TrackedFileMap(knownVolume ?? new ClusterVolume(volume.Root, volume), result.Disk,
                result.DiskBytes, result.SectorBytes, result.FileBytes, Copy(result.Clusters),
                Copy(result.Sectors), result.SectorStatus, result.Flags);
        }

        internal static TrackedFileMap Read(string path, CancellationToken token)
        {
            Snapshot result;
            int error = FsTrackFile(path, token.WaitHandle.SafeWaitHandle, out result);
            try
            {
                token.ThrowIfCancellationRequested();
                if (error != 0) throw new Win32Exception(error);
                return CopySnapshot(result);
            }
            finally { FsFreeTrackedFile(ref result); }
        }
    }
}
