using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private Rect BoundsOnScreen(FrameworkElement element)
        {
            return element.TransformToAncestor(layout).TransformBounds(new Rect(element.RenderSize));
        }

        private void CheckFileListBesideMap(ListBox files)
        {
            bool elevated;
            int error = ProcessAccess.DmGetProcessElevation(out elevated);
            try
            {
                foreach (bool asAdministrator in new[] { false, true })
                {
                    window.ShowProcessAccess(0, asAdministrator);
                    ChooseScale("Cluster groups");
                    ChooseScale("Clusters");
                    CheckFileListLayout(files, asAdministrator);
                }
            }
            finally { window.ShowProcessAccess(error, elevated); }
            Console.WriteLine("PASS  The install-folder list stays beside the disk map in both access modes at narrow and wide window sizes.");
        }

        private void CheckFileListLayout(ListBox files, bool asAdministrator)
        {
            var owners = Find<Expander>("ClusterFileExpander");
            owners.IsExpanded = true;
            Check(owners.Visibility == (asAdministrator ? Visibility.Visible : Visibility.Collapsed),
                "The page ownership list did not match the process access level.");
            foreach (int width in new[] { 880, 1210 })
            {
                var size = new Size(width, 780);
                layout.Measure(size);
                layout.Arrange(new Rect(size));
                layout.UpdateLayout();
                Rect mapBounds = BoundsOnScreen(grid);
                Rect fileBounds = BoundsOnScreen(files);
                var workspace = Find<FrameworkElement>("PhysicalView");
                double overlap = Math.Min(mapBounds.Bottom, fileBounds.Bottom) - Math.Max(mapBounds.Top, fileBounds.Top);
                Check(mapBounds.Width > workspace.ActualWidth / 2 && mapBounds.Width > fileBounds.Width,
                    "The map should occupy most of the disk workspace at width " + width + ".");
                Check(fileBounds.Width > 0 && fileBounds.Height > 0 && fileBounds.Left >= mapBounds.Right - 1 &&
                    fileBounds.Right <= width + 1 && overlap > 0,
                    "The install-folder file list should be visible beside the map at width " + width + ".");
                if (asAdministrator)
                {
                    Rect ownerBounds = BoundsOnScreen(Find<ListBox>("ClusterFileList"));
                    Check(ownerBounds.Left >= mapBounds.Right - 1 && ownerBounds.Top >= fileBounds.Bottom - 1 &&
                        ownerBounds.Top < mapBounds.Bottom && ownerBounds.Height > 0,
                        "The expanded page file list should share the column beside the map at width " + width + ".");
                }
            }
        }

        private bool VisibleInWorkspace(FrameworkElement element)
        {
            for (DependencyObject node = element; node != null; node = VisualTreeHelper.GetParent(node))
            {
                var visual = node as UIElement;
                if (visual != null && visual.Visibility != Visibility.Visible) break;
                if (node == layout) return true;
            }
            return false;
        }

        private void CheckClusterOwnershipNotice()
        {
            bool elevated;
            int error = ProcessAccess.DmGetProcessElevation(out elevated);
            var notice = Find<TextBlock>("ClusterOwnershipAccessNotice");
            var owners = Find<Expander>("ClusterFileExpander");
            try
            {
                window.ShowProcessAccess(0, false);
                SelectDisk(1);
                Click("SectorModeButton");
                Check(!VisibleInWorkspace(notice), "The sector map displayed a cluster ownership notice.");
                Click("ClusterModeButton");
                WaitFor(() => Resolution.Items.Count == 4, "Opening the cluster map under standard access");
                foreach (string scale in new[] { "Whole volume", "Cluster groups", "Clusters", "Sectors in cluster" })
                {
                    ChooseScale(scale);
                    Check(VisibleInWorkspace(notice) && !VisibleInWorkspace(owners) && Find<ListBox>("ClusterFileList").Items.Count == 0,
                        "Standard access should show the notice and clear the ownership list at " + scale + ".");
                }
                var size = new Size(880, 780);
                layout.Measure(size);
                layout.Arrange(new Rect(size));
                layout.UpdateLayout();
                var color = ((SolidColorBrush)notice.Foreground).Color;
                Check(color.R > color.G && color.B > color.G && notice.Text.Contains("cluster ownership by file") &&
                    notice.Text.Contains("privileged mode"), "The cluster notice should explain privileged mode in purple.");
                Check(BoundsOnScreen(notice).Height > 0 && BoundsOnScreen(notice).Bottom <= BoundsOnScreen(grid).Top + 1,
                    "The notice should appear above the cluster map.");
                Click("RamButton");
                Check(!VisibleInWorkspace(notice), "RAM displayed the cluster ownership notice.");
                window.ShowProcessAccess(5, true);
                SelectDisk(1);
                Click("ClusterModeButton");
                WaitFor(() => Resolution.Items.Count == 4, "Opening the cluster map with unknown access");
                ChooseScale("Clusters");
                Check(VisibleInWorkspace(notice) && !VisibleInWorkspace(owners), "Unknown access exposed the ownership list.");
                window.ShowProcessAccess(0, true);
                ChooseScale("Cluster groups");
                ChooseScale("Clusters");
                Check(!VisibleInWorkspace(notice) && VisibleInWorkspace(owners), "Administrator access lost the ownership list.");
            }
            finally { window.ShowProcessAccess(error, elevated); }
            Console.WriteLine("PASS  Cluster ownership guidance is purple, sits above every cluster-map scale, and gives way to the ownership list for administrator access.");
        }

        private void CheckScaleIndicator(string expected)
        {
            string display = Text("MapTileSize");
            Check(display == expected, "Expected " + expected + " per tile; the size indicator showed " + display + ".");
        }

        private void CheckMapTileIndicator()
        {
            int probes = backend.Calls, rangeProbes = backend.RangeCalls;
            Click("SectorModeButton");
            SelectDisk(0);
            CheckScaleIndicator("9.5 GiB");
            Click("ZoomFiner");
            CheckScaleIndicator("1 MiB");
            KeyPress(Key.Enter);
            CheckScaleIndicator("4 KiB");

            SelectDisk(1);
            CheckScaleIndicator("512 MiB");
            Jump((3 * SectorsPerHalfGiB - 1).ToString());
            CheckScaleIndicator("512 B");
            Check(Text("MapTileSizeCaption").Contains("MiB"), "A sector-sized tile should include its MiB equivalent.");
            ChooseScale("Whole drive");
            KeyPress(Key.Right);
            CheckScaleIndicator("2.5 KiB");
            Check(Text("MapTileSizeCaption").IndexOf("selected", StringComparison.OrdinalIgnoreCase) >= 0,
                "A clipped final tile should be identified as the selected tile.");
            KeyPress(Key.Left);
            CheckScaleIndicator("512 MiB");
            grid.SelectedIndex = 3;
            CheckScaleIndicator("2.5 KiB");

            Jump(VolumeFirstLba.ToString());
            Click("ClusterModeButton");
            WaitFor(() => Resolution.Items.Count == 4 && Resolution.SelectedIndex == 2, "Opening the cluster map for the size indicator");
            CheckScaleIndicator("4 KiB");
            ChooseScale("Cluster groups");
            CheckScaleIndicator("8 MiB");
            ChooseScale("Sectors in cluster");
            CheckScaleIndicator("512 B");
            var volumes = Find<ComboBox>("ClusterVolumePicker");
            volumes.SelectedIndex = 2;
            CheckScaleIndicator("2 MiB");

            CheckCalls(probes);
            Check(backend.RangeCalls == rangeProbes, "Viewing tile sizes issued a disk probe.");
            Console.WriteLine("PASS  Tile sizes reflect drive, cluster, and sector zooms and the clipped final tile after keyboard or grid selection.");
        }
    }
}
