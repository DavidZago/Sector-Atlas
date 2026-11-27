using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private Color TilePixel(int columns, int rows, int cell, double across = .5, double down = .5)
        {
            var size = new Size(1210, 780);
            layout.Measure(size);
            layout.Arrange(new Rect(size));
            layout.UpdateLayout();
            var image = new RenderTargetBitmap((int)Math.Ceiling(grid.ActualWidth), (int)Math.Ceiling(grid.ActualHeight),
                96, 96, PixelFormats.Pbgra32);
            image.Render(grid);
            int x = (int)((cell % columns + across) * grid.ActualWidth / columns);
            int y = (int)((cell / columns + down) * grid.ActualHeight / rows);
            byte[] bgra = new byte[4];
            image.CopyPixels(new Int32Rect(x, y, 1, 1), bgra, 4, 0);
            return Color.FromArgb(bgra[3], bgra[2], bgra[1], bgra[0]);
        }

        private Brush LegendSwatch(string caption)
        {
            return Find<WrapPanel>("SectorLegend").Children.OfType<StackPanel>()
                .Single(row => row.Children.OfType<TextBlock>().Any(label => label.Text == caption))
                .Children.OfType<Border>().Single().Background;
        }

        private void CheckClusterColors()
        {
            bool elevated;
            int error = ProcessAccess.DmGetProcessElevation(out elevated);
            Color free = ((SolidColorBrush)LegendSwatch("Free cluster")).Color;
            Color verified = ((SolidColorBrush)LegendSwatch("Verified by device")).Color;
            Color readable = ((SolidColorBrush)LegendSwatch("Readable")).Color;
            Color verifyFailed = ((SolidColorBrush)LegendSwatch("Verify failed")).Color;
            Color unreadable = ((SolidColorBrush)LegendSwatch("Unreadable")).Color;
            Color unknown = ((SolidColorBrush)LegendSwatch("Unknown")).Color;
            Check(free.G > free.R && free.G > free.B && free.R >= 160 && free.B >= 160 &&
                verified.B > verified.G && verified.G > verified.R && verified.R >= 150,
                "The free and verified swatches should be light green and light blue.");
            Check(readable.B > readable.R && readable.G < verified.G &&
                verifyFailed.R > verifyFailed.G && unreadable.R > unreadable.G && unreadable.G < verifyFailed.G,
                "Read and verification swatches should use different blues and corresponding dark and light reds.");
            var shown = Find<WrapPanel>("SectorLegend").Children.OfType<StackPanel>()
                .SelectMany(row => row.Children.OfType<TextBlock>()).Select(label => label.Text).ToArray();
            Check(!shown.Intersect(new[] { "Restricted", "Partial", "Error", "Unsupported" }).Any(),
                "The legend includes a retired outcome swatch.");
            try
            {
                window.ShowProcessAccess(0, true);
                Discover();
                SelectDisk(1);
                Click("SectorModeButton");
                Click("ClusterModeButton");
                WaitFor(() => Resolution.Items.Count == 4, "Opening cluster map for color checks");
                Jump("0");
                WaitFor(() => Text("SelectedClusterFile") == "Free cluster", "Free bit for the first cluster");
                grid.SelectedIndex = 9;
                Check(TilePixel(64, 32, 0) == free, "An unchecked free cluster did not render in light green.");
                foreach (int i in new[] { 3, 4, 5, 9, 10 })
                    Check(TilePixel(64, 32, i) == unknown, "A file, unavailable, or allocated cluster received a free fill.");
                window.ShowProcessAccess(0, false);
                Check(TilePixel(64, 32, 0) == unknown && !VisibleInWorkspace(Find<FrameworkElement>("FreeClusterLegend")),
                    "Standard access kept the cached free-space color or its legend.");
                window.ShowProcessAccess(0, true);

                ChooseScale("Cluster groups");
                grid.SelectedIndex = 2;
                WaitFor(() => Text("SelectedClusterFile") == "All clusters in this tile are free.",
                    "First visit to a completely free group without opening any of its clusters");
                Check(TilePixel(32, 16, 0) == unknown && TilePixel(32, 16, 2) == free,
                    "The first grouped view did not distinguish mixed and completely free tiles.");
                window.ShowProcessAccess(0, false);
                Check(TilePixel(32, 16, 2) == unknown, "Losing administrator access retained a grouped free fill.");
                backend.FailFreeGroups = true;
                window.ShowProcessAccess(0, true);
                WaitFor(() => Text("OwnershipNotice").Contains("Bitmap access denied"), "Failed allocation query");
                Check(TilePixel(32, 16, 2) == unknown, "A failed bitmap query kept a stale free group.");
                backend.FailFreeGroups = false;
                Jump("4096");
                WaitFor(() => Text("SelectedClusterFile") == "Free cluster", "Free bits for the clipped final group");
                ChooseScale("Cluster groups");
                Check(TilePixel(32, 16, 2) == free && AutomationProperties.GetName(grid).Contains("All clusters free"),
                    "A group of confirmed free clusters lost its fill or accessible label.");

                Jump("4096");
                KeyPress(Key.Enter);
                Check(TilePixel(4, 2, 1, .25, .25) == free, "The sectors in a free cluster lost their allocation fill.");
                var picker = Find<ComboBox>("SectorCheckModePicker");
                long lba = VolumeFirstLba + 4096L * SectorsPerCluster;
                picker.SelectedIndex = 0;
                Read(backend.Disks[1], lba, 0, true, true, SectorCheckMode.Verify);
                Check(TilePixel(4, 2, 0, .25, .25) == verified && TilePixel(4, 2, 0, .75, .25) == free,
                    "A verified sector in a free cluster should show light blue and green.");
                picker.SelectedIndex = 1;
                Read(backend.Disks[1], lba, 0, true, true);
                Check(TilePixel(4, 2, 0, .48, .25) == readable && TilePixel(4, 2, 0, .52, .25) == free &&
                    Text("SelectedClusterFile") == "Free cluster" && AutomationProperties.GetName(grid).Contains("Free cluster"),
                    "The read result lost its two equal color halves or the independent allocation detail.");
                Read(backend.Disks[1], lba, 23, true, true);
                Check(TilePixel(4, 2, 0, .25, .25) == unreadable && TilePixel(4, 2, 0, .75, .25) == free,
                    "A raw media failure on a free cluster should be dark red and green.");
                picker.SelectedIndex = 0;
                Read(backend.Disks[1], lba, 23, true, true, SectorCheckMode.Verify);
                Check(TilePixel(4, 2, 0, .25, .25) == verifyFailed && TilePixel(4, 2, 0, .75, .25) == free,
                    "A device verification failure on a free cluster should be light red and green.");

                Jump("5");
                WaitFor(() => Text("SelectedClusterFile").StartsWith("Allocated"), "Allocated cluster for solid color checks");
                KeyPress(Key.Enter);
                lba = VolumeFirstLba + 5 * SectorsPerCluster;
                Read(backend.Disks[1], lba, 0, true, true, SectorCheckMode.Verify);
                Check(TilePixel(4, 2, 0, .25, .25) == verified && TilePixel(4, 2, 0, .75, .25) == verified,
                    "A verified allocated sector should be solid light blue.");
                picker.SelectedIndex = 1;
                Read(backend.Disks[1], lba, 0, true, true);
                Check(TilePixel(4, 2, 0, .25, .25) == readable && TilePixel(4, 2, 0, .75, .25) == readable,
                    "A readable allocated sector should be solid dark blue.");
                grid.SelectedIndex = 1;
                Read(backend.Disks[1], lba + 1, 5, false, true);
                Check(TilePixel(4, 2, 1, .25, .25) == unknown && Text("ProbeResult").Contains("Restricted"),
                    "A denied request should keep a neutral fill and explain the access issue in the inspector.");
            }
            finally { backend.FailFreeGroups = false; window.ShowProcessAccess(error, elevated); }
            Console.WriteLine("PASS  Sector colors distinguish raw reads, verification, their failures and independently confirmed free allocation. Inconclusive requests stay neutral.");
        }
    }
}
