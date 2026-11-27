using System.Runtime.InteropServices;

namespace DiskMap
{
    internal static class ProcessAccess
    {
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int DmGetProcessElevation([MarshalAs(UnmanagedType.Bool)] out bool elevated);
    }
}
