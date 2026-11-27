using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private static readonly string[] SectorResolutions = { "Whole drive", "512 MiB", "1 MiB" };
        private static readonly string[] ClusterResolutions = { "Whole volume", "Cluster groups", "Clusters", "Sectors in cluster" };

        private SectorView FinestView
        {
            get { return clusterMode ? SectorView.ClusterSectors : SectorView.OneMiB; }
        }

        private long FirstMapLba { get { return clusterMode ? clusterVolume.FirstLba : 0; } }
        private long LastMapLba
        {
            get { return clusterMode ? clusterVolume.LastLba : physical.Map.SectorCount - 1; }
        }

        private long ClusterAt(long lba)
        {
            return clusterVolume.ClusterAt(lba);
        }

        private long ClusterStart(long number)
        {
            return clusterVolume.LbaAt(number);
        }

        private void ShowSectorView(long lba, SectorView level)
        {
            ShowFixedView(Math.Max(0, Math.Min(physical.Map.SectorCount - 1, lba)), level);
        }

        private void ShowClusterVolume(long anchorLba)
        {
            ShowFixedView(Math.Max(FirstMapLba, Math.Min(LastMapLba, anchorLba)), SectorView.OneMiB);
        }

        private void DescribeClusterPage()
        {
            string clusterSize = Size((long)clusterVolume.SectorsPerCluster * physical.SectorBytes);
            string description, instruction;
            bool detail = view == SectorView.ClusterSectors;
            if (detail)
            {
                description = "Cluster " + Number(ClusterAt(page.FirstLba)) + "   ·   " + clusterSize +
                    "   ·   " + Number(clusterVolume.SectorsPerCluster) + " sectors";
                instruction = "Each tile is one sector. Double-click or press Enter to check it. Ctrl+Enter checks this page.";
            }
            else if (view == SectorView.OneMiB)
            {
                description = "1 cluster per tile   ·   " +
                    Number(clusterVolume.SectorsPerCluster) + " sectors per cluster";
                instruction = "Double-click a cluster or press Enter to see its sectors. Ctrl+Enter checks this page.";
            }
            else
            {
                description = Number(page.SectorsPerCell / clusterVolume.SectorsPerCluster) +
                    " clusters per tile   ·   " + Size(page.Range.SectorCount * physical.SectorBytes) + " in view";
                instruction = view == SectorView.WholeDrive ?
                    "Double-click a tile to open its cluster groups. Ctrl+Enter checks the selected blocks." :
                    "Double-click a tile to see its individual clusters. Ctrl+Enter checks this page.";
            }
            Text("ResolutionSummary", description + "   ·   " + Number(clusterVolume.ClusterCount) + " clusters on volume");
            Text("MapInstruction", instruction);
            Text("LiveFirst", detail ? "LBA " + Number(page.FirstLba) : "Cluster " + Number(ClusterAt(page.FirstLba)));
            Text("LiveLast", detail ? "LBA " + Number(page.LastLba) : "Cluster " + Number(ClusterAt(page.LastLba)));
        }

        // Sector check outcomes are cached by disk LBA, including while showing a cluster.
        // A grouped tile describes its full range. A sector tile uses the ordinary inspector.
        private void DescribeClusterSelection()
        {
            long cluster = ClusterAt(selectedLba);
            bool detail = view == SectorView.ClusterSectors;
            UpdateSelectedOwner();
            if (detail)
            {
                long inCluster = selectedLba - ClusterStart(cluster);
                Text("LiveSelected", "Cluster " + Number(cluster) + " · sector " + Number(inCluster));
                Text("ProbeTitle", "LBA " + Number(selectedLba));
                Text("ProbeAddress", "Cluster " + Number(cluster) + "   ·   Sector offset " + Number(inCluster) +
                    "   ·   Disk byte offset " + Number(selectedLba * physical.SectorBytes));
                return;
            }
            SectorRange range = page.GetCell(page.IndexOf(selectedLba));
            long first = ClusterAt(range.FirstLba), last = ClusterAt(range.LastLba);
            Text("LiveSelected", "Selected cluster " + Number(cluster));
            Text("ProbeTitle", "Cluster " + Number(cluster));
            string group = first == last ? "" : "   ·   Tile spans clusters " + Number(first) + " – " + Number(last);
            Text("ProbeAddress", clusterVolume.Name + group + "   ·   Disk LBA " + Number(range.FirstLba) + " – " +
                Number(range.LastLba) + "   ·   " + Size(range.SectorCount * physical.SectorBytes));
            string state = sectorGrid.SelectedCellState;
            string status = state == "Verified" ? "Verified by device" : state == "Partial" ? "Mixed results" : state;
            Text("ProbeResult", first == last ? status : "Tile status · " + status);
            Text("ProbeDetail", state == "Partial" ?
                sectorGrid.SelectedCheckSummary :
                (view == SectorView.OneMiB ? "Open the cluster to inspect its sectors." : "Open the tile to inspect its clusters."));
        }

        private void SetAddressControls()
        {
            Element<Label>("JumpLabel").Content = clusterMode ? "_Go to cluster" : "_Go to LBA";
            AutomationProperties.SetName(Element<TextBox>("JumpLba"), clusterMode ? "Logical cluster number" : "Logical sector address");
            Element<Button>("JumpButton").ToolTip = clusterMode ? "Show this logical cluster" : "Show this logical sector";
            bool stepClusters = clusterMode && view != SectorView.ClusterSectors;
            string unit = stepClusters ? "cluster" : "sector";
            Element<Button>("SectorPrevious").ToolTip = "Previous " + unit + " (Left arrow)";
            Element<Button>("SectorNext").ToolTip = "Next " + unit + " (Right arrow)";
            AutomationProperties.SetName(Element<Button>("SectorPrevious"), "Previous " + unit);
            AutomationProperties.SetName(Element<Button>("SectorNext"), "Next " + unit);
            AutomationProperties.SetHelpText(sectorGrid, "Left and Right move one " + unit +
                ". Up and Down move by a row of tiles. Home and End select the first and last visible tiles. " +
                "Enter or double-click opens a tile. Ctrl+Enter checks the selected range.");
            Element<Button>("ProbeButton").Content = stepClusters ? (view == SectorView.OneMiB ? "Open cluster" : "Open tile") :
                CheckVerb(SelectedCheckMode) + " one sector";
            Text("MapHeading", clusterMode ? "Cluster map" : "Sector map");
        }

        private sealed class ClusterFileRow
        {
            public string Address { get; private set; }
            public string File { get; private set; }
            public string[] Entries { get; private set; }
            internal readonly string[] OwnerPaths;
            internal readonly bool LookupPending;
            public string Hint
            {
                get { return OwnerPaths == null ? File : File + "\nDouble-click a filename to select it in File Explorer."; }
            }

            public ClusterFileRow(long cluster, string file, string[] ownerPaths, bool lookupPending)
            {
                Address = Number(cluster);
                File = file;
                OwnerPaths = ownerPaths;
                LookupPending = lookupPending;
                Entries = ownerPaths == null || ownerPaths.Length == 0 ? new[] { file } : ownerPaths;
            }

            public override string ToString() { return "Cluster " + Address + " · " + File; }
        }

        private bool updatingFileList;

        private void InitializeOwnershipPresentation()
        {
            Element<Border>("FreeClusterSwatch").Background = SectorGrid.FreeCluster;
            var expander = Element<Expander>("ClusterFileExpander");
            var list = Element<ListBox>("ClusterFileList");
            InitializeClusterFileReveal(list);
            OnClick("CopySectorPath", CopySelectedSectorPath);
            expander.Expanded += delegate { RefreshClusterFileList(); };
            expander.Collapsed += delegate { list.ItemsSource = null; };
            list.SelectionChanged += delegate {
                var row = list.SelectedItem as ClusterFileRow;
                SetFileRevealMessage(row != null && row.LookupPending ? FileLookupWaitMessage : "");
                if (!updatingFileList && clusterMode && page != null && view == SectorView.OneMiB && list.SelectedIndex >= 0)
                    sectorGrid.SelectedIndex = list.SelectedIndex;
            };
        }

        private void RefreshOwnershipPresentation()
        {
            bool clusterPage = showingPhysical && clusterMode && clusterVolume != null && page != null;
            bool individual = clusterPage && (view == SectorView.OneMiB || view == SectorView.ClusterSectors);
            string format = clusterPage ? clusterVolume.FileSystem : null;
            bool ntfs = String.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase);
            bool showFree = hasAdministratorAccess && clusterPage && clusterVolume.SupportsAllocationBitmap;
            sectorGrid.SetOwnership(clusterPage ? (Func<long, long, bool>)MftIntersects : null,
                individual ? (Func<long, string>)OwnerText : null, showFree ? (Func<long, long, long>)CountFreeClusters : null);
            Visibility visibility = clusterPage || InspectingSingleSector ? Visibility.Visible : Visibility.Collapsed;
            Element<FrameworkElement>("FreeClusterLegend").Visibility = showFree ? Visibility.Visible : Visibility.Collapsed;
            Element<FrameworkElement>("MftLegend").Visibility = ntfs ? Visibility.Visible : Visibility.Collapsed;
            Element<Border>("ClusterFilePanel").Visibility = visibility;
            UpdatePageOwnershipList();
            if (clusterPage || InspectingSingleSector) UpdateSelectedOwner();
            else ClearSelectedFileActions();
        }

        private void UpdatePageOwnershipList()
        {
            bool clusterPage = showingPhysical && clusterMode && clusterVolume != null && page != null;
            Element<TextBlock>("ClusterOwnershipAccessNotice").Visibility =
                clusterPage && !hasAdministratorAccess ? Visibility.Visible : Visibility.Collapsed;
            Element<Expander>("ClusterFileExpander").Visibility =
                clusterPage && hasAdministratorAccess && view == SectorView.OneMiB ? Visibility.Visible : Visibility.Collapsed;
            RefreshClusterFileList();
        }

        private void RefreshClusterFileList()
        {
            var list = Element<ListBox>("ClusterFileList");
            var expander = Element<Expander>("ClusterFileExpander");
            updatingFileList = true;
            try
            {
                if (!expander.IsExpanded || expander.Visibility != Visibility.Visible || page == null)
                {
                    list.ItemsSource = null;
                    return;
                }
                var rows = new ClusterFileRow[page.CellCount];
                for (int i = 0; i < rows.Length; i++)
                {
                    long number = ClusterAt(page.GetCell(i).FirstLba);
                    string[] names;
                    bool lookupPending;
                    string file = OwnerText(number, out names, out lookupPending);
                    rows[i] = new ClusterFileRow(number, file, names, lookupPending);
                }
                list.ItemsSource = rows;
                list.SelectedIndex = page.IndexOf(selectedLba);
            }
            finally { updatingFileList = false; }
        }

        private void UpdateSelectedOwner()
        {
            if (InspectingSingleSector)
            {
                ShowSectorFile();
                return;
            }
            if (view == SectorView.WholeDrive || view == SectorView.HalfGiB)
            {
                ClearSelectedFileActions();
                SectorRange range = page.GetCell(page.IndexOf(selectedLba));
                long first = ClusterAt(range.FirstLba), last = ClusterAt(range.LastLba);
                bool hasMft = MftIntersects(first, last);
                long total = last - first + 1;
                long free = hasAdministratorAccess ? CountFreeClusters(first, last) : -1;
                Text("ClusterFileLabel", "Files in tile");
                if (!hasMft && free == total)
                    Text("SelectedClusterFile", "All clusters in this tile are free.");
                else
                    Text("SelectedClusterFile", (hasMft ? "Includes $MFT clusters. " : "") +
                        (free >= 0 && free < total ? Number(free) + " of " + Number(total) + " clusters free. " : "") +
                        "Open individual clusters to see their files.");
                return;
            }
            ShowSectorFile();
            var list = Element<ListBox>("ClusterFileList");
            int index = page.IndexOf(selectedLba);
            if (list.ItemsSource != null && !updatingFileList && list.SelectedIndex != index && index < list.Items.Count)
            {
                updatingFileList = true;
                try
                {
                    list.SelectedIndex = index;
                    list.ScrollIntoView(list.SelectedItem);
                }
                finally { updatingFileList = false; }
            }
        }
    }
}
