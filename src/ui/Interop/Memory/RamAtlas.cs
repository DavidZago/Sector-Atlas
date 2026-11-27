using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskMap
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct RamAtlasTile
    {
        internal long FirstPfn, PageCount, InstalledPages;
        internal long LastPfn { get { return FirstPfn + (PageCount - 1); } }
    }

    internal sealed class RamAtlasView
    {
        internal readonly int Layer;
        internal readonly long FirstPfn, EndPfn, PagesPerTile;
        internal readonly RamAtlasTile[] Tiles;

        internal RamAtlasView(int layer, long width, RamAtlasTile[] tiles)
        {
            FirstPfn = tiles[0].FirstPfn;
            EndPfn = tiles[tiles.Length-1].LastPfn + 1;
            Layer = layer;
            PagesPerTile = width;
            Tiles = tiles;
        }

        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int DmRamTileIndex(long first, long end, long width, long pfn);
        internal int IndexOf(long pfn) { return DmRamTileIndex(FirstPfn, EndPfn, PagesPerTile, pfn); }
    }

    internal sealed class RamAtlasSlice
    {
        internal readonly RamRange Range;
        internal readonly long FirstPfn, PageCount;
        internal RamAtlasSlice(RamRange range, long first, long count) { Range = range; FirstPfn = first; PageCount = count; }
    }

    internal sealed class RamAtlas : IDisposable
    {
        internal readonly long PageCount, EndPfn;
        private readonly RamRange[] ranges;
        private readonly AtlasHandle handle;

        private sealed class AtlasHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private AtlasHandle() : base(true) { }
            protected override bool ReleaseHandle() { DmRamAtlasFree(handle); return true; }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SliceCallback(int index, long first, long count);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern uint DmRamAtlasCreate(NativeRamRange[] ranges, int count, out AtlasHandle handle,
            out long installed, out long end, out long rootWidth);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void DmRamAtlasFree(IntPtr handle);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern uint DmRamAtlasGrid(
            AtlasHandle atlas, long pfn, long tilePages, int capacity, [Out] RamAtlasTile[] tiles, out int count);
        [DllImport("SectorIO.dll", CallingConvention = CallingConvention.Cdecl)] private static extern uint DmRamAtlasSlices(
            AtlasHandle atlas, long first, long count, SliceCallback emit);

        internal RamAtlas(RamRange[] physicalRanges)
        {
            if (physicalRanges == null) throw new ArgumentNullException("physicalRanges");
            ranges = (RamRange[])physicalRanges.Clone();
            long width;
            var native = Array.ConvertAll(ranges, r => new NativeRamRange(r));
            RamPageSource.CheckWin32(DmRamAtlasCreate(native, native.Length, out handle, out PageCount, out EndPfn, out width));
        }
        public void Dispose() { handle.Dispose(); }

        internal RamAtlasView ViewAt(long pfn, int layer, RamMapLayout layout)
        {
            if (layer < 0 || layer >= RamMapLayout.LayerCount) throw new ArgumentOutOfRangeException("layer");
            long width = layout.PagesPerTile(layer);
            var tiles = new RamAtlasTile[layout.Rows(layer) * layout.Columns(layer)];
            int count;
            RamPageSource.CheckWin32(DmRamAtlasGrid(handle, pfn, width, tiles.Length, tiles, out count));
            Array.Resize(ref tiles, count);
            return new RamAtlasView(layer, width, tiles);
        }

        internal IEnumerable<RamAtlasSlice> Slices(long firstPfn, long pageCount)
        {
            var slices = new List<RamAtlasSlice>();
            RamPageSource.CheckWin32(DmRamAtlasSlices(handle, firstPfn, pageCount,
                (i, first, count) => slices.Add(new RamAtlasSlice(ranges[i], first, count))));
            return slices;
        }
    }
}
