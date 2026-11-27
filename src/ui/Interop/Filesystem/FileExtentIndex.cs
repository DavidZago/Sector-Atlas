using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    internal sealed class FileExtentIndex : SafeHandleZeroOrMinusOneIsInvalid, IFileOwnerIndex
    {
        private FileExtentIndex() : base(true) { }

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int FsIndexBuild(int disk, long bytes, uint sectorBytes, ref FsVolume volume,
            string displayRoot, SafeWaitHandle cancel, out FileExtentIndex index);

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int FsIndexRead(FileExtentIndex index, long first, int count, SafeWaitHandle cancel, out IntPtr owners);

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void FsIndexFree(IntPtr index);

        protected override bool ReleaseHandle() { FsIndexFree(handle); return true; }

        internal static FileExtentIndex Build(PhysicalDisk disk, ClusterVolume volume, CancellationToken token)
        {
            var descriptor = volume.Native;
            FileExtentIndex index;
            int error = FsIndexBuild(disk.Number, disk.Length, disk.SectorBytes, ref descriptor,
                volume.Name, token.WaitHandle.SafeWaitHandle, out index);
            if (error != 0)
            {
                if (index != null) index.Dispose();
                Check(error, token);
            }
            return index;
        }

        public ClusterOwner[] Read(long first, int count, CancellationToken token)
        {
            IntPtr owners;
            Check(FsIndexRead(this, first, count, token.WaitHandle.SafeWaitHandle, out owners), token);
            return NativeClusterOwners.Take(owners, count);
        }

        private static void Check(int error, CancellationToken token)
        {
            if (error == 0) return;
            if (error == 1223) throw new OperationCanceledException(token);
            if (error == 1110) throw new InvalidOperationException("The volume layout changed. Refresh the drive list.");
            if (error == 87) throw new ArgumentOutOfRangeException("count");
            throw new Win32Exception(error);
        }
    }
}
