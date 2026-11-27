using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    internal static class NativeClusterOwners
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct OwnerRow
        {
            internal ClusterOwnerKind Kind;
            internal int IsMft, Count;
            internal IntPtr Names;
        }

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int FsReadOwners(int disk, long bytes, uint sector, ref FsVolume volume, string display,
            long first, int count, SafeWaitHandle cancel, out IntPtr table);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void FsFreeOwners(IntPtr table);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr FsOwnerAt(IntPtr table, int index);

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int FsCountFreeClusters(int disk, long bytes, uint sector, ref FsVolume volume,
            long first, long clustersPerGroup, int count, [Out] long[] freeCounts, SafeWaitHandle cancel);

        internal static long[] CountFreeClusters(PhysicalDisk disk, ClusterVolume volume, long first, long stride,
            int count, CancellationToken token)
        {
            FsVolume descriptor = volume.Native;
            var result = new long[count];
            int error = FsCountFreeClusters(disk.Number, disk.Length, disk.SectorBytes, ref descriptor,
                first, stride, count, result, token.WaitHandle.SafeWaitHandle);
            token.ThrowIfCancellationRequested();
            if (error == 1110) throw new InvalidOperationException("The volume layout changed. Refresh the drive list.");
            if (error != 0) throw new Win32Exception(error);
            return result;
        }

        internal static ClusterOwner[] Take(IntPtr table, int count)
        {
            try
            {
                var rows = new ClusterOwner[count];
                for (int i = 0; i < count; ++i)
                {
                    OwnerRow row = (OwnerRow)Marshal.PtrToStructure(FsOwnerAt(table, i), typeof(OwnerRow));
                    string[] paths = null;
                    if (row.Kind == ClusterOwnerKind.File)
                    {
                        paths = new string[row.Count];
                        for (int n = 0; n < row.Count; n++)
                            paths[n] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(row.Names, n * IntPtr.Size));
                    }
                    rows[i] = new ClusterOwner(row.Kind, paths, row.IsMft != 0);
                }
                return rows;
            }
            finally { FsFreeOwners(table); }
        }

        internal static ClusterOwner[] Read(PhysicalDisk disk, ClusterVolume volume, long first, int count, CancellationToken token)
        {
            if (volume == null) throw new ArgumentNullException("volume");
            FsVolume descriptor = volume.Native;
            IntPtr table;
            int error = FsReadOwners(disk.Number, disk.Length, disk.SectorBytes, ref descriptor, volume.Name, first,
                count, token.WaitHandle.SafeWaitHandle, out table);
            if (error == 87) throw new ArgumentOutOfRangeException("count");
            if (error == 1223) throw new OperationCanceledException(token);
            if (error == 1110) throw new InvalidOperationException("The volume layout changed. Refresh the drive list.");
            if (error != 0) throw new Win32Exception(error);
            return Take(table, count);
        }

    }
}
