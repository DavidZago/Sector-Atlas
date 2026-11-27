using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    internal sealed class WindowsAppEntry
    {
        public string Name { get; private set; }
        public string ExecutablePath { get; private set; }
        public string UnavailableReason { get; private set; }
        public bool CanTrack { get { return ExecutablePath != null; } }

        internal WindowsAppEntry(string name, string executablePath, string unavailableReason)
        {
            Name = name;
            if (!String.IsNullOrWhiteSpace(executablePath) && executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                ExecutablePath = executablePath;
            else
                UnavailableReason = String.IsNullOrWhiteSpace(unavailableReason)
                    ? "Windows did not provide a local executable." : unavailableReason;
        }
    }

    internal interface IWindowsAppCatalog
    {
        WindowsAppEntry[] ListApps(CancellationToken token);
    }

    internal static class NativeWindowsAppCatalog
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int AppFound(string name, string executable, string reason);

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int AppsEnumerate(SafeWaitHandle cancel, AppFound visit);

        internal static WindowsAppEntry[] ListApps(CancellationToken token)
        {
            var entries = new List<WindowsAppEntry>();
            ExceptionDispatchInfo callbackError = null;
            int hr = AppsEnumerate(token.WaitHandle.SafeWaitHandle, delegate(string name, string executable, string reason) {
                if (token.IsCancellationRequested) return 0;
                try
                {
                    if (!String.IsNullOrWhiteSpace(name)) entries.Add(new WindowsAppEntry(name, executable, reason));
                    return 1;
                }
                catch (Exception ex) { callbackError = ExceptionDispatchInfo.Capture(ex); return 0; }
            });
            if (callbackError != null) callbackError.Throw();
            token.ThrowIfCancellationRequested();
            if (hr < 0) Marshal.ThrowExceptionForHR(hr, new IntPtr(-1));
            return entries.ToArray();
        }
    }
}
