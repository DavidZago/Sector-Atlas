using System;

namespace DiskMap
{
    // Each tile in a parent opens one complete rectangle in the next layer.
    internal sealed class RamMapLayout
    {
        internal const int LayerCount = 3;
        internal const int MaxDimension = 64;
        internal static readonly int[] InnerPageCounts = { 1, 2, 4, 8, 16, 32, 64, 128, 256 };
        internal static readonly RamMapLayout Default = new RamMapLayout(16, 32, 8, 32, 8, 32, 1);

        private readonly int[] rows, columns;
        private readonly long[] tilePages = new long[LayerCount];
        private readonly long[] windowPages = new long[LayerCount];
        internal int PagesPerInnerTile { get; private set; }

        internal RamMapLayout(int outerRows, int outerColumns, int middleRows, int middleColumns,
                              int innerRows, int innerColumns, int pagesPerInnerTile)
        {
            if (pagesPerInnerTile < 1) throw new ArgumentOutOfRangeException("pagesPerInnerTile");
            rows = new[] { outerRows, middleRows, innerRows };
            columns = new[] { outerColumns, middleColumns, innerColumns };
            PagesPerInnerTile = pagesPerInnerTile;
            long width = pagesPerInnerTile;
            for (int layer = LayerCount - 1; layer >= 0; --layer)
            {
                if (rows[layer] < 1 || rows[layer] > MaxDimension)
                    throw new ArgumentOutOfRangeException("rows");
                if (columns[layer] < 1 || columns[layer] > MaxDimension)
                    throw new ArgumentOutOfRangeException("columns");
                tilePages[layer] = width;
                width = checked(width * rows[layer] * columns[layer]);
                windowPages[layer] = width;
            }
        }

        internal int Rows(int layer) { return rows[layer]; }
        internal int Columns(int layer) { return columns[layer]; }
        internal long PagesPerTile(int layer) { return tilePages[layer]; }
        internal long Span(int layer) { return windowPages[layer]; }
    }
}
