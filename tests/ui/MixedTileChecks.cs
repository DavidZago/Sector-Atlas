using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private static RenderTargetBitmap RenderMixedTile(SectorGrid tile)
        {
            var size = new Size(480, 80);
            tile.Measure(size);
            tile.Arrange(new Rect(size));
            tile.UpdateLayout();
            var bitmap = new RenderTargetBitmap(480, 80, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(tile);
            return bitmap;
        }

        private static void CheckBand(RenderTargetBitmap bitmap, double x, double y, SolidColorBrush expected)
        {
            int px = (int)(x * bitmap.PixelWidth), py = (int)(y * bitmap.PixelHeight);
            var bytes = new byte[4];
            bitmap.CopyPixels(new Int32Rect(px, py, 1, 1), bytes, 4, 0);
            Color observed = Color.FromArgb(bytes[3], bytes[2], bytes[1], bytes[0]);
            Check(observed == expected.Color, "Mixed tile pixel at " + px + ", " + py +
                " should be " + expected.Color + " but was " + observed + ".");
        }

        private void CheckMixedTileRendering()
        {
            var tile = new SectorGrid { ClusterLabels = new ClusterVolume("Test", 0, 8, 1) };
            var first = new long[] {0};
            var last = new long[] {7};
            var mixed = new[] {"Partial"};
            tile.SetOwnership(null, null, delegate { return 8; });
            tile.SetCells(first, last, mixed, 1, 1, new[] {new CellCheckCounts {Readable = 1, Unknown = 7}});
            var bitmap = RenderMixedTile(tile);
            CheckBand(bitmap, .045, .25, SectorGrid.StateBrush("Readable"));
            CheckBand(bitmap, .08, .25, SectorGrid.FreeCluster);
            CheckBand(bitmap, .95, .75, SectorGrid.FreeCluster);

            tile.SetOwnership(delegate { return true; }, null, delegate { return 3; });
            var checks = new CellCheckCounts {Verified = 1, Readable = 2, VerifyFailed = 1, Unreadable = 2, Restricted = 1, Unknown = 1};
            tile.SetCells(first, last, mixed, 1, 1, new[] {checks});
            bitmap = RenderMixedTile(tile);
            CheckBand(bitmap, .06, .25, SectorGrid.StateBrush("Verified"));
            CheckBand(bitmap, .25, .25, SectorGrid.StateBrush("Readable"));
            CheckBand(bitmap, .45, .25, SectorGrid.StateBrush("Verify failed"));
            CheckBand(bitmap, .60, .25, SectorGrid.StateBrush("Unreadable"));
            CheckBand(bitmap, .85, .25, SectorGrid.StateBrush("Unknown"));
            CheckBand(bitmap, .60, .75, SectorGrid.StateBrush("Unknown"));
            CheckBand(bitmap, .65, .75, SectorGrid.FreeCluster);
            string description = AutomationProperties.GetName(tile);
            Check(description.Contains("3 of 8 clusters free") && description.Contains("Includes $MFT clusters")
                && description.Contains("2 readable") && description.Contains("1 restricted") && description.Contains("Top row"),
                "A mixed tile lost allocation, individual check outcomes, or its two-row explanation.");
            Console.WriteLine("PASS  Check colors retain exact sector proportions on an all-free tile. Mixed check and allocation rows independently match their counts, including MFT-containing tiles.");
        }
    }
}
