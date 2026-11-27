using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    internal sealed class InstallFolderEntry
    {
        public string RelativePath { get; private set; }
        public string Status { get; private set; }
        public string SizeText { get { return FileBytes.HasValue ? ByteSize.Format(FileBytes.Value) : String.Empty; } }
        public bool CanMap { get { return Map != null; } }
        internal readonly TrackedFileMap Map;
        internal readonly int ErrorCode;
        internal readonly FileAttributes Attributes;
        internal readonly long? FileBytes;

        internal InstallFolderEntry(string relativePath, TrackedFileMap map, int error, FileAttributes attributes, long? fileBytes = null)
        {
            RelativePath = relativePath;
            Map = map;
            ErrorCode = error;
            Attributes = attributes;
            if ((attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0)
            {
                if (map != null) FileBytes = map.FileBytes;
                else if (fileBytes >= 0) FileBytes = fileBytes;
            }
            if (map != null)
            {
                if (map.Allocation.Length == 0) Status = "No separately allocated clusters";
                else if (map.SectorStatus == 0) Status = "Mapped";
                else if ((map.Flags & 1) != 0) Status = "Cluster allocation only (compressed file).";
                else if ((map.Flags & 4) != 0) Status = "Cluster allocation only (encrypted file).";
                else Status = "Cluster allocation only. " + new Win32Exception(map.SectorStatus).Message;
            }
            else if ((attributes & FileAttributes.ReparsePoint) != 0)
                Status = "Skipped reparse point (link, junction, or managed file).";
            else
                Status = ((attributes & FileAttributes.Directory) != 0 ? "Could not scan directory. " : "Could not map file. ") +
                    new Win32Exception(error).Message + " (Win32 " + error + ")";
        }

        public override string ToString() { return RelativePath; }
    }

    internal sealed class InstallFolderMap
    {
        public string RootPath { get; private set; }
        public InstallFolderEntry[] Entries { get; private set; }
        public int MappedCount { get; private set; }
        public int SkippedCount { get { return Entries.Length - MappedCount; } }
        public int PartialCount { get; private set; }
        internal decimal KnownFileBytes { get; private set; }
        internal bool SizeIsComplete { get; private set; }
        internal readonly TrackedFileMap Group;

        internal InstallFolderMap(string root, TrackedFileMap folderInfo, InstallFolderEntry[] entries, CancellationToken token)
        {
            RootPath = root;
            Entries = entries;
            SizeIsComplete = true;
            int allocationRuns = 0, dataRuns = 0, partialStatus = 0;
            foreach (InstallFolderEntry entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.FileBytes.HasValue) KnownFileBytes += entry.FileBytes.Value;
                else if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0)
                    SizeIsComplete = false;
                TrackedFileMap file = entry.Map;
                if (file == null) continue;
                if (!folderInfo.SameVolume(file.Volume) || file.DiskNumber != folderInfo.DiskNumber ||
                    file.SectorBytes != folderInfo.SectorBytes || file.DiskBytes != folderInfo.DiskBytes)
                    throw new InvalidDataException("A file location no longer matches the selected folder’s volume.");
                MappedCount++;
                if (file.SectorStatus != 0) { PartialCount++; partialStatus = file.SectorStatus; }
                allocationRuns = checked(allocationRuns + file.Allocation.Length);
                dataRuns = checked(dataRuns + file.Data.Length);
            }
            FileMapRun[] allocation = Union(allocationRuns, false, token);
            FileMapRun[] data = Union(dataRuns, true, token);
            // The tracker accepts allocation extents in volume clusters and data extents in disk sectors.
            ClusterVolume volume = folderInfo.Volume;
            for (int i = 0; i < allocation.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                FileMapRun run = allocation[i];
                long offset = run.First - volume.FirstLba;
                if (offset < 0 || offset % volume.SectorsPerCluster != 0 || run.Count % volume.SectorsPerCluster != 0)
                    throw new InvalidDataException("A file allocation is misaligned on this volume.");
                allocation[i] = new FileMapRun(offset / volume.SectorsPerCluster, run.Count / volume.SectorsPerCluster);
            }
            Group = new TrackedFileMap(volume, folderInfo.DiskNumber, folderInfo.DiskBytes, folderInfo.SectorBytes,
                0, allocation, data, partialStatus, 0);
        }

        private FileMapRun[] Union(int count, bool data, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (count == 0) return new FileMapRun[0];
            var runs = new FileMapRun[count];
            int next = 0;
            foreach (InstallFolderEntry entry in Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Map == null) continue;
                FileMapRun[] part = data ? entry.Map.Data : entry.Map.Allocation;
                Array.Copy(part, 0, runs, next, part.Length);
                next += part.Length;
            }
            int merged;
            int error = FsUnionRuns(runs, runs.Length, token.WaitHandle.SafeWaitHandle, out merged);
            token.ThrowIfCancellationRequested();
            if (error != 0) throw new Win32Exception(error);
            if (merged != runs.Length) Array.Resize(ref runs, merged);
            return runs;
        }

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int FsUnionRuns([In, Out] FileMapRun[] runs, int count, SafeWaitHandle cancel, out int merged);
    }

    internal interface IInstallFolderBackend
    {
        InstallFolderMap ScanInstallFolder(string path, CancellationToken token, Action<int> progress);
    }

    internal static class NativeInstallFolder
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int FileFound(string relativePath, IntPtr borrowedSnapshot, int error, FileAttributes attributes, long fileBytes);

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int FsScanInstallFolderWithSizes(string absoluteFolder, SafeWaitHandle cancel, FileFound visit,
            out NativeTrackedFile.Snapshot folderInfo);

        internal static InstallFolderMap Scan(string path, CancellationToken token, Action<int> progress)
        {
            token.ThrowIfCancellationRequested();
            var entries = new List<InstallFolderEntry>();
            var sinceReport = Stopwatch.StartNew();
            int reported = 0;
            ClusterVolume knownVolume = null;
            ExceptionDispatchInfo failure = null;
            NativeTrackedFile.Snapshot folder;
            int status = FsScanInstallFolderWithSizes(path, token.WaitHandle.SafeWaitHandle,
                delegate(string relative, IntPtr snapshot, int error, FileAttributes attrs, long fileBytes) {
                    if (token.IsCancellationRequested) return 0;
                    try
                    {
                        TrackedFileMap map = null;
                        if (snapshot != IntPtr.Zero)
                        {
                            var borrowed = (NativeTrackedFile.Snapshot)Marshal.PtrToStructure(snapshot, typeof(NativeTrackedFile.Snapshot));
                            map = NativeTrackedFile.CopySnapshot(borrowed, knownVolume);
                            knownVolume = map.Volume;
                        }
                        entries.Add(new InstallFolderEntry(relative, map, error, attrs, fileBytes));
                        if (progress != null && (entries.Count == 1 || sinceReport.ElapsedMilliseconds >= 200))
                        {
                            reported = entries.Count;
                            progress(reported);
                            sinceReport.Restart();
                        }
                        return 1;
                    }
                    catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); return 0; }
                }, out folder);
            if (failure != null) failure.Throw();
            token.ThrowIfCancellationRequested();
            if (status != 0) throw new Win32Exception(status);
            if (reported != entries.Count && progress != null) progress(entries.Count);
            var folderMap = NativeTrackedFile.CopySnapshot(folder, knownVolume);
            return new InstallFolderMap(path, folderMap, entries.ToArray(), token);
        }
    }
}
