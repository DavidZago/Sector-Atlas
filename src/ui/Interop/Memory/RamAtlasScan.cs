using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    internal sealed class RamUseSummary
    {
        private readonly long[] counts;
        internal readonly long ObservedPages;
        internal RamUseSummary(long[] values)
        {
            counts = values;
            foreach (long value in values) ObservedPages += value;
        }
        internal long Count(RamPageKind kind) { return counts[(int)kind]; }
    }

    internal sealed class RamAtlasScan : IDisposable
    {
        private readonly CacheHandle cache;
        private sealed class CacheHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private CacheHandle() : base(true) { }
            protected override bool ReleaseHandle() { DmRamCacheFree(handle); return true; }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CancelCallback();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ProgressCallback(long count);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern CacheHandle DmRamCacheCreate();
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void DmRamCacheFree(IntPtr cache);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern uint DmRamRecord(
            CacheHandle cache, long first, int count, RamPageKind[] kinds);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern uint DmRamSummary(
            CacheHandle cache, long first, long count, [Out] long[] counts);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern uint DmRamScan(
            CacheHandle cache, NativeRamRange[] ranges, int count, CancelCallback cancelled,
            ProgressCallback progress, out uint queryStatus);

        internal RamAtlasScan()
        {
            cache = DmRamCacheCreate();
            if (cache.IsInvalid) throw new OutOfMemoryException();
        }
        public void Dispose() { cache.Dispose(); }

        internal RamUseSummary GetSummary(long firstPfn, long pageCount)
        {
            var counts = new long[(int)RamPageKind.Unknown+1];
            RamPageSource.CheckWin32(DmRamSummary(cache, firstPfn, pageCount, counts));
            return new RamUseSummary(counts);
        }

        internal void RecordPages(RamPage[] pages)
        {
            if (pages.Length == 0) return;
            if (pages[0] == null) throw new InvalidDataException("Missing RAM page.");
            long first = pages[0].Pfn;
            var kinds = new RamPageKind[pages.Length];
            for (int i = 0; i < kinds.Length; ++i) {
                if (pages[i] == null || pages[i].Pfn != checked(first + i)) throw new InvalidDataException("Unexpected page number.");
                kinds[i] = pages[i].Kind;
            }
            RamPageSource.CheckWin32(DmRamRecord(cache, first, kinds.Length, kinds));
        }

        internal void Run(RamRange[] ranges, CancellationToken stop, Action<long> report)
        {
            var native = Array.ConvertAll(ranges, r => new NativeRamRange(r));
            ExceptionDispatchInfo failure = null;
            ProgressCallback progress = null;
            if (report != null) progress = delegate(long count) {
                try { report(count); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            };
            uint status;
            uint error = DmRamScan(cache, native, native.Length,
                () => stop.IsCancellationRequested || failure != null ? 1 : 0, progress, out status);
            if (failure != null) failure.Throw();
            if (error == 1223) throw new OperationCanceledException(stop);
            RamPageSource.CheckStatus(status, "physical RAM pages");
            RamPageSource.CheckWin32(error);
        }
    }
}
