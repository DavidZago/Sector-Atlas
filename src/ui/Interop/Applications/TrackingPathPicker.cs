using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DiskMap
{
    internal sealed class TrackingSelection
    {
        public readonly string Path;
        public readonly bool IsFolder;

        public TrackingSelection(string path, bool isFolder)
        {
            Path = path;
            IsFolder = isFolder;
        }
    }

    internal static class TrackingPathPicker
    {
        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern int DmChooseTrackingPath(IntPtr owner, out IntPtr path, [MarshalAs(UnmanagedType.Bool)] out bool isFolder);

        internal static TrackingSelection Show(Window owner)
        {
            IntPtr path;
            bool isFolder;
            int hr = DmChooseTrackingPath(new WindowInteropHelper(owner).Handle, out path, out isFolder);
            try
            {
                if (hr == unchecked((int)0x800704C7)) return null;
                if (hr < 0) Marshal.ThrowExceptionForHR(hr, new IntPtr(-1));
                return new TrackingSelection(Marshal.PtrToStringUni(path), isFolder);
            }
            finally { Marshal.FreeCoTaskMem(path); }
        }
    }
}
