using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct MftExtent
    {
        internal readonly long FirstCluster, ClusterCount;
        internal MftExtent(long first, long count)
        {
            if (first < 0 || count <= 0 || first > long.MaxValue - count) throw new ArgumentOutOfRangeException("count");
            FirstCluster = first; ClusterCount = count;
        }
    }

    internal sealed class MftLayout
    {
        internal readonly MftExtent[] Extents;
        internal readonly bool Complete;
        internal readonly string Detail;
        internal MftLayout(MftExtent[] extents, bool complete, string detail)
        {
            Extents = (MftExtent[])extents.Clone();
            if (NativeMftExtents.FsSortMftRuns(Extents, Extents.Length) != 0)
                throw new InvalidDataException("The MFT extent list contains invalid allocations.");
            Complete = complete;
            Detail = detail;
        }
        internal bool Intersects(long first, long last) { return NativeMftExtents.FsMftIntersects(Extents, Extents.Length, first, last); }
    }

    internal static class NativeMftExtents
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RunList { internal IntPtr Data; internal int Count, Capacity; }

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern bool FsMftIntersects([In] MftExtent[] runs, int count, long first, long last);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int FsSortMftRuns([In, Out] MftExtent[] runs, int count);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int FsReadMft(int disk, long diskBytes, uint sectorBytes, ref FsVolume volume,
            SafeWaitHandle cancel, out RunList runs, out int partialError);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void FsFreeRuns(ref RunList runs);

        private static MftLayout Take(ref RunList runs, int reason, bool ntfs)
        {
            try
            {
                var extents = new MftExtent[runs.Count];
                for (int i = 0; i < extents.Length; i++)
                    extents[i] = (MftExtent)Marshal.PtrToStructure(IntPtr.Add(runs.Data, checked(i * 16)), typeof(MftExtent));
                string detail = reason == 0 ? "" : !ntfs ? "This filesystem has no NTFS MFT." :
                    (extents.Length == 0 ? "MFT extents unavailable." : "Only the MFT starting cluster is confirmed.") +
                    " " + new Win32Exception(reason).Message + " (Win32 " + reason + ")." +
                    (reason == 5 ? " Run as administrator to request the full layout." : "");
                return new MftLayout(extents, reason == 0, detail);
            }
            finally { FsFreeRuns(ref runs); }
        }

        internal static MftLayout Read(PhysicalDisk disk, ClusterVolume volume, CancellationToken token)
        {
            FsVolume descriptor = volume.Native;
            int partial;
            RunList runs;
            int error = FsReadMft(disk.Number, disk.Length, disk.SectorBytes, ref descriptor,
                token.WaitHandle.SafeWaitHandle, out runs, out partial);
            if (error == 1223) throw new OperationCanceledException(token);
            if (error == 1110) throw new InvalidOperationException("The volume layout changed. Refresh the drive list.");
            if (error != 0) throw new Win32Exception(error);
            return Take(ref runs, partial, String.Equals(volume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase));
        }

    }
}
