using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private readonly ISectorBackend backend;
        private readonly SectorGrid sectorGrid = new SectorGrid();
        private readonly Dictionary<PhysicalDisk, Button> diskButtons = new Dictionary<PhysicalDisk, Button>();
        private PhysicalDisk physical;
        private PhysicalDisk reading;
        private long readingLba;
        private SectorCheckMode readingMode;
        private ComboBox checkModePicker;
        private SectorCheckMode SelectedCheckMode
        {
            get { return hasAdministratorAccess && checkModePicker.SelectedIndex == 1 ? SectorCheckMode.Read : SectorCheckMode.Verify; }
        }
        private static string CheckVerb(SectorCheckMode mode)
        {
            return mode == SectorCheckMode.Verify ? "Verify" : "Read";
        }
        private long selectedLba;
        private SectorPage page;
        private SectorView view;
        private bool settingResolution;
        private bool discovering;
        private bool settingCells;
        private struct MapLocation
        {
            public SectorView View;
            public long Lba;
            public double ScrollOffset;
        }
        private readonly Stack<MapLocation> mapHistory = new Stack<MapLocation>();
        private string discoveryMessage;
        private string operationError;

        private void InitializePhysicalView()
        {
            Element<Border>("SectorGridHost").Child = sectorGrid;
            sectorGrid.SelectionChanged += delegate {
                if (settingCells || page == null || sectorGrid.SelectedIndex < 0) return;
                selectedLba = page.GetCell(sectorGrid.SelectedIndex).FirstLba;
                operationError = null;
                UpdateProbeInspector();
            };
            sectorGrid.ActivateCell += async delegate {
                if (page == null) return;
                if (view != FinestView) ZoomIntoTile();
                else await CheckSelectedSector();
            };
            Element<Button>("ProbeButton").Click += async delegate {
                if (clusterMode && view != FinestView) ZoomIntoTile();
                else await CheckSelectedSector();
            };
            Element<Button>("RefreshDisks").Click += async delegate {
                if (!showingPhysical && diskButtons.Count == 0) ShowWorkspace(WorkspaceView.Disk);
                await DiscoverPhysicalDisks();
            };
            ComboBox picker = Element<ComboBox>("ResolutionPicker");
            picker.ItemsSource = SectorResolutions;
            picker.SelectionChanged += delegate {
                if (!settingResolution && page != null && picker.SelectedIndex >= 0)
                {
                    SectorView target = (SectorView)picker.SelectedIndex;
                    NavigateToMap(target > view ? TrackedZoomAddress(target) : selectedLba, target);
                }
            };
            InitializeMacroSelection();
            InitializeRangeReads();
            checkModePicker = Element<ComboBox>("SectorCheckModePicker");
            checkModePicker.SelectionChanged += delegate {
                if (!hasAdministratorAccess && checkModePicker.SelectedIndex == 1)
                {
                    checkModePicker.SelectedIndex = 0;
                    return;
                }
                if (page == null || !showingPhysical) return;
                SetAddressControls();
                UpdateRangeControls();
            };
            InitializeClusterMode();
            InitializeFileOwnership();
            InitializeFileTracking();
            OnClick("MapBackButton", GoBackInMap);
            PreviewKeyDown += delegate(object sender, KeyEventArgs args) {
                if (args.Key != Key.Escape || args.KeyboardDevice.Modifiers != ModifierKeys.None ||
                    !showingPhysical || page == null || mapHistory.Count == 0) return;
                if (picker.IsDropDownOpen || checkModePicker.IsDropDownOpen ||
                    Element<ComboBox>("ClusterVolumePicker").IsDropDownOpen ||
                    Element<ComboBox>("TrackColorPicker").IsDropDownOpen) return;
                args.Handled = true;
                if (!args.IsRepeat) GoBackInMap();
            };
            sectorGrid.HorizontalSectorRequested += MoveOneSector;
            OnClick("SectorPrevious", delegate { MoveOneSector(-1); });
            OnClick("SectorNext", delegate { MoveOneSector(1); });
            Element<ScrollViewer>("PhysicalView").PreviewKeyDown += delegate(object sender, KeyEventArgs args) {
                if (args.KeyboardDevice.Modifiers != ModifierKeys.None || (args.Key != Key.Left && args.Key != Key.Right)) return;
                if (args.OriginalSource == sectorGrid || sectorGrid.IsKeyboardFocusWithin ||
                    macroSlider.IsKeyboardFocusWithin || picker.IsKeyboardFocusWithin || picker.IsDropDownOpen ||
                    checkModePicker.IsKeyboardFocusWithin || checkModePicker.IsDropDownOpen ||
                    Element<ListBox>("InstallFolderFiles").IsKeyboardFocusWithin || Element<ListBox>("ClusterFileList").IsKeyboardFocusWithin ||
                    Element<ComboBox>("ClusterVolumePicker").IsKeyboardFocusWithin || Element<ComboBox>("ClusterVolumePicker").IsDropDownOpen ||
                    Element<TextBox>("JumpLba").IsKeyboardFocusWithin || Element<TextBox>("MacroFirst").IsKeyboardFocusWithin ||
                    Element<TextBox>("MacroLast").IsKeyboardFocusWithin) return;
                if (!showingPhysical || page == null) return;
                MoveOneSector(args.Key == Key.Left ? -1 : 1);
                args.Handled = true;
            };
            OnClick("ZoomFiner", ZoomIntoTile);
            OnClick("ZoomCoarser", ZoomOutOfTile);
            OnClick("PageBack", delegate { MoveToPage(-1); });
            OnClick("PageForward", delegate { MoveToPage(1); });
            OnClick("JumpButton", JumpToSector);
            Element<TextBox>("JumpLba").KeyDown += delegate(object sender, KeyEventArgs args) {
                if (args.Key != Key.Enter) return;
                args.Handled = true;
                JumpToSector();
            };
            string[] names = { "Unknown", "Verified", "Readable", "Verify failed", "Unreadable" };
            foreach (string name in names)
            {
                var label = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 13, 3) };
                label.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2),
                    Background = SectorGrid.StateBrush(name), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
                label.Children.Add(new TextBlock { Text = name == "Verified" ? "Verified by device" : name, FontSize = 12 });
                if (name == "Unknown") label.ToolTip = "Unchecked sectors and requests for which Windows could not establish readability.";
                if (name == "Verified") label.ToolTip = "The device verified these sectors.";
                if (name == "Readable") label.ToolTip = "Windows returned the requested sector bytes.";
                if (name == "Verify failed") label.ToolTip = "The device reported a verification failure on these sectors.";
                if (name == "Unreadable") label.ToolTip = "A raw read failed on these sectors.";
                Element<WrapPanel>("SectorLegend").Children.Add(label);
            }
            ShowWorkspace(WorkspaceView.Disk);
            Loaded += async delegate { await DiscoverPhysicalDisks(); };
        }

        private void ShowWorkspace(WorkspaceView next)
        {
            if (showingPhysical && next != WorkspaceView.Disk)
            {
                ++mapGeneration;
                ResetOwnership();
            }
            workspace = next;
            if (!showingPhysical) UpdatePageOwnershipList();
            bool memory = next == WorkspaceView.Ram;
            var host = Element<Border>("RamHost");
            if (memory && ramView == null) host.Child = ramView = new RamView();
            host.Visibility = memory ? Visibility.Visible : Visibility.Collapsed;
            if (ramView != null) ramView.SetActive(memory);
            Button ramButton = Element<Button>("RamButton");
            ramButton.Background = memory ? Ink("#2C514A") : Brushes.Transparent;
            ramButton.BorderBrush = memory ? Ink("#446A5F") : Brushes.Transparent;
            AutomationProperties.SetItemStatus(ramButton, memory ? "Selected" : "");
            Visibility live = showingPhysical ? Visibility.Visible : Visibility.Collapsed;
            Element<ScrollViewer>("PhysicalView").Visibility = live;
            Element<FrameworkElement>("PhysicalFooter").Visibility = live;
            foreach (var pair in diskButtons)
            {
                bool chosen = showingPhysical && pair.Key == physical;
                pair.Value.Background = chosen ? Ink("#2C514A") : Brushes.Transparent;
                pair.Value.BorderBrush = chosen ? Ink("#446A5F") : Brushes.Transparent;
                AutomationProperties.SetItemStatus(pair.Value, chosen ? "Selected" : "");
            }
        }

        internal async Task DiscoverPhysicalDisks()
        {
            if (discovering) return;
            discovering = true;
            if (installFolderPath != null) InvalidateInstallFolder("Finding the folder’s disk…");
            InvalidateFileLayout();
            CancelRangeRead();
            rangeSummaries.Clear();
            savedIntervals.Clear();
            savedClusterIntervals.Clear();
            volumeLoads.Clear();
            ResetOwnership();
            ++mapGeneration;
            string previous = physical == null ? null : physical.Path;
            physical = null;
            UpdateDiskAllocation();
            page = null;
            diskButtons.Clear();
            Element<StackPanel>("PhysicalDriveList").Children.Clear();
            Element<Button>("RefreshDisks").IsEnabled = false;
            Text("DiscoveryStatus", "Finding disks…");
            Element<TextBlock>("DiscoveryStatus").Visibility = Visibility.Visible;
            Text("PhysicalTitle", "Physical drives");
            Text("PhysicalSubtitle", "Discovering disk devices…");
            Element<StackPanel>("SectorWorkspace").Visibility = Visibility.Collapsed;
            Element<Border>("PhysicalNotice").Visibility = Visibility.Collapsed;
            PhysicalDisk[] disks;
            try
            {
                disks = await Task.Run(() => backend.Enumerate());
                discoveryMessage = disks.Length == 0 ? "Windows returned no present disk devices." : "";
            }
            catch (Exception ex)
            {
                disks = new PhysicalDisk[0];
                discoveryMessage = "Drive discovery failed. " + ex.Message;
            }
            discovering = false;
            Element<Button>("RefreshDisks").IsEnabled = true;
            foreach (PhysicalDisk disk in disks)
            {
                var caption = new StackPanel();
                caption.Children.Add(new TextBlock { Text = disk.DisplayNumber, FontWeight = FontWeights.SemiBold, FontSize = 14 });
                caption.Children.Add(new TextBlock { Text = disk.Name, Foreground = Ink("#B3CDC4"), FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) });
                var button = new Button { Style = (Style)layout.FindResource("NavButton"), Content = caption, ToolTip = disk.Name };
                AutomationProperties.SetName(button, disk.DisplayNumber + " " + disk.Name);
                PhysicalDisk item = disk;
                button.Click += delegate { SelectPhysicalDisk(item); };
                diskButtons.Add(disk, button);
                Element<StackPanel>("PhysicalDriveList").Children.Add(button);
            }
            Text("DiscoveryStatus", discoveryMessage);
            Element<TextBlock>("DiscoveryStatus").Visibility = disks.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (disks.Length == 0)
            {
                Text("PhysicalSubtitle", "Windows disk devices");
                ShowNotice(discoveryMessage + " Use Refresh to try again.");
            }
            else if (showingPhysical)
            {
                SelectPhysicalDisk(disks.FirstOrDefault(d => d.Path == previous) ?? disks.FirstOrDefault(d => d.Map != null) ?? disks[0]);
            }
            string folderToRescan = installFolderPath;
            if (trackedPath != null) await RefreshTrackedFileAsync(pendingFileJump);
            else UpdateTrackingControls();
            if (folderToRescan != null && folderToRescan == installFolderPath && installFolderMap == null && folderScan == null)
                await ScanInstallFolderAsync(folderToRescan);
        }

        private void ShowNotice(string message)
        {
            Element<StackPanel>("SectorWorkspace").Visibility = Visibility.Collapsed;
            Element<Border>("PhysicalNotice").Visibility = Visibility.Visible;
            Text("NoticeText", message);
        }

        private void SelectPhysicalDisk(PhysicalDisk disk, long? trackedFocus = null)
        {
            ++mapGeneration;
            physical = disk;
            savedSectorAddress = 0;
            savedSectorView = SectorView.WholeDrive;
            operationError = null;
            ShowWorkspace(WorkspaceView.Disk);
            UpdateDiskAllocation();
            Text("PhysicalTitle", disk.DisplayNumber);
            Text("PhysicalSubtitle", disk.Name + (disk.Map == null ? "" : "   ·   " + Number(disk.SectorBytes) + " bytes per logical sector"));
            if (disk.Map == null)
            {
                if (installFolderDisk == disk) InvalidateInstallFolder("The folder’s disk changed. Refresh the drive list and rescan.");
                if (trackedDisk == disk) InvalidateTrackedVolume("The file’s disk changed. Refresh the drive list to locate it again.");
                ResetOwnership();
                page = null;
                string advice = disk.GeometryError == 5 ? " For raw disk access, reopen Sector Atlas using Run as administrator." : "";
                ShowNotice(disk.UnavailableReason + advice);
                return;
            }
            Element<Border>("PhysicalNotice").Visibility = Visibility.Collapsed;
            Element<StackPanel>("SectorWorkspace").Visibility = Visibility.Visible;
            Text("LiveCapacity", Size(disk.Length));
            Text("LiveSectors", Number(disk.Map.SectorCount));
            Element<TextBox>("JumpLba").Clear();
            OpenMapMode(trackedFocus);
        }

        private void UpdateDiskAllocation()
        {
            var panel = Element<StackPanel>("DiskAllocationPanel");
            panel.Visibility = physical == null ? Visibility.Collapsed : Visibility.Visible;
            if (physical == null) return;
            var space = physical.Allocation;
            var bar = Element<Grid>("UsageBar");
            bool known = physical.Map != null && space.VolumeCount > 0 && space.TotalBytes > 0;
            bar.Visibility = Element<Grid>("AllocationLabels").Visibility = known ? Visibility.Visible : Visibility.Collapsed;
            if (!known)
            {
                Text("SideUsed", "");
                Text("SideFree", "");
                Text("AllocationScope", "Usage unavailable");
                panel.ToolTip = "Windows did not report filesystem space for a local volume that could be mapped to this drive.";
                return;
            }
            long used = space.TotalBytes - space.FreeBytes;
            decimal usedPercent = Math.Round(100m * used / space.TotalBytes, 1, MidpointRounding.AwayFromZero);
            Text("SideUsed", usedPercent.ToString("0.#", NumberCulture) + "% used");
            Text("SideFree", (100m - usedPercent).ToString("0.#", NumberCulture) + "% free");
            bar.ColumnDefinitions[0].Width = new GridLength((double)used / space.TotalBytes, GridUnitType.Star);
            bar.ColumnDefinitions[1].Width = new GridLength((double)space.FreeBytes / space.TotalBytes, GridUnitType.Star);
            Text("AllocationScope", Number(space.VolumeCount) + (space.VolumeCount == 1 ? " measured volume" : " measured volumes"));
            panel.ToolTip = Size(used) + " used · " + Size(space.FreeBytes) + " free across " + Size(space.TotalBytes) +
                " of filesystem space on this " + Size(physical.Length) + " drive. Used space includes filesystem reserves. " +
                "Unpartitioned space and volumes Windows could not measure on this drive are excluded.";
        }

        private void JumpToSector()
        {
            long target;
            if (physical == null || physical.Map == null || page == null) return;
            if (!physical.Map.TryParseLba(Element<TextBox>("JumpLba").Text, out target) ||
                (clusterMode && target >= clusterVolume.ClusterCount))
            {
                Text("JumpError", (clusterMode ? "Enter a cluster number from 0 through " + Number(clusterVolume.ClusterCount - 1) :
                    "Enter an LBA from 0 through " + Number(physical.Map.SectorCount - 1)) + " in decimal or 0x hexadecimal.");
                Element<TextBlock>("JumpError").Visibility = Visibility.Visible;
                return;
            }
            NavigateToMap(clusterMode ? ClusterStart(target) : target, SectorView.OneMiB);
            sectorGrid.Focus();
        }

        private void ClearMapHistory()
        {
            mapHistory.Clear();
            Element<Button>("MapBackButton").IsEnabled = false;
        }

        private void NavigateToMap(long lba, SectorView target)
        {
            if (page == null) return;
            if (view != target || lba != selectedLba)
            {
                mapHistory.Push(new MapLocation { View = view, Lba = selectedLba,
                    ScrollOffset = Element<ScrollViewer>("PhysicalView").VerticalOffset });
                Element<Button>("MapBackButton").IsEnabled = true;
            }
            ShowFixedView(lba, target);
        }

        private void GoBackInMap()
        {
            if (!showingPhysical || page == null || mapHistory.Count == 0) return;
            MapLocation previous = mapHistory.Pop();
            Element<Button>("MapBackButton").IsEnabled = mapHistory.Count != 0;
            ShowFixedView(previous.Lba, previous.View);
            sectorGrid.Focus();
            Element<ScrollViewer>("PhysicalView").ScrollToVerticalOffset(previous.ScrollOffset);
        }

        private void ShowFixedView(long lba, SectorView target)
        {
            view = target;
            if (clusterMode && target != SectorView.ClusterSectors) lba = ClusterStart(ClusterAt(lba));
            SectorPage destination = clusterMode ? physical.Map.ClusterPageAt(clusterVolume, lba, target)
                : physical.Map.FixedPageAt(lba, physical.SectorBytes, target);
            ShowPage(destination, lba);
        }

        private void ZoomIntoTile()
        {
            if (page == null || view == FinestView) return;
            SectorView target = (SectorView)((int)view + 1);
            NavigateToMap(TrackedZoomAddress(target), target);
        }

        private void ZoomOutOfTile()
        {
            if (page == null || view == SectorView.WholeDrive) return;
            NavigateToMap(selectedLba, (SectorView)((int)view - 1));
        }

        private void MoveToPage(int direction)
        {
            if (page == null || (direction < 0 ? page.FirstLba <= FirstMapLba : page.LastLba >= LastMapLba)) return;
            long anchor = direction < 0 ? page.FirstLba - 1 : page.LastLba + 1;
            SectorPage destination = clusterMode ? physical.Map.ClusterPageAt(clusterVolume, anchor, view)
                : physical.Map.FixedPageAt(anchor, physical.SectorBytes, view);
            ShowPage(destination, destination.FirstLba);
        }

        private void MoveOneSector(int direction)
        {
            if (!showingPhysical || page == null || physical == null || physical.Map == null) return;
            long step = clusterMode && view != SectorView.ClusterSectors ? clusterVolume.SectorsPerCluster : 1;
            if (direction < 0 ? selectedLba - FirstMapLba < step : LastMapLba - selectedLba < step) return;
            long next = selectedLba + direction * step;
            int tile = page.IndexOf(next);
            if (tile < 0)
            {
                ShowFixedView(next, view);
                return;
            }
            selectedLba = next;
            operationError = null;
            settingCells = true;
            try { sectorGrid.SelectedIndex = tile; }
            finally { settingCells = false; }
            UpdateProbeInspector();
        }

        private void ShowPage(SectorPage destination, long lba)
        {
            page = destination;
            selectedLba = lba;
            settingResolution = true;
            try
            {
                ComboBox resolution = Element<ComboBox>("ResolutionPicker");
                resolution.ItemsSource = clusterMode ? ClusterResolutions : SectorResolutions;
                resolution.SelectedIndex = (int)view;
            }
            finally { settingResolution = false; }
            operationError = null;
            bool finest = view == FinestView;
            string tileSize = Size(page.SectorsPerCell * physical.SectorBytes);
            if (clusterMode) DescribeClusterPage();
            else
            {
                string visibleSize = Size(page.Range.SectorCount * physical.SectorBytes);
                string shape = view == SectorView.WholeDrive ? "" : page.Rows + " × " + page.Columns + "   ·   ";
                Text("ResolutionSummary", shape + visibleSize + " in view");
                Text("MapInstruction", finest ? "Double-click or press Enter to check one sector. Ctrl+Enter checks this view."
                    : view == SectorView.HalfGiB ? "Double-click a tile to open its 1 MiB view. Ctrl+Enter checks this view."
                    : "Drag the handles to set the blocks, or drag the band to move the range. Ctrl+Enter checks the selection.");
                Text("LiveFirst", "LBA " + Number(page.FirstLba));
                Text("LiveLast", "LBA " + Number(page.LastLba));
            }
            SetAddressControls();
            Element<Button>("ZoomCoarser").IsEnabled = view != SectorView.WholeDrive;
            Element<Button>("ZoomFiner").IsEnabled = !finest;
            Element<TextBlock>("JumpError").Visibility = Visibility.Collapsed;
            Element<Button>("PageBack").IsEnabled = page.FirstLba > FirstMapLba;
            Element<Button>("PageForward").IsEnabled = page.LastLba < LastMapLba;
            Element<Button>("PageBack").ToolTip = "Previous page at " + tileSize + " per tile";
            Element<Button>("PageForward").ToolTip = "Next page at " + tileSize + " per tile";
            ConfigureMacroSelection();
            UpdateSectorGrid();
            UpdateOwnershipForPage();
            UpdateProbeInspector();
            UpdateRangeControls();
        }

        private void UpdateSectorGrid()
        {
            if (page == null) return;
            int count = page.CellCount;
            long[] first = new long[count], last = new long[count];
            for (int i = 0; i < count; i++)
            {
                SectorRange range = page.GetCell(i);
                first[i] = range.FirstLba;
                last[i] = range.LastLba;
            }
            settingCells = true;
            try
            {
                sectorGrid.ShowMacroBlockNumbers = view == SectorView.WholeDrive;
                sectorGrid.ClusterLabels = clusterMode ? clusterVolume : null;
                sectorGrid.ClusterDetail = clusterMode && view == SectorView.ClusterSectors;
                string[] states;
                var checks = physical.Map.CellCheckCounts(page, out states);
                sectorGrid.SetCells(first, last, states, page.Rows, page.Columns, checks);
                PaintTrackedFile(first, last);
                if (view == SectorView.WholeDrive)
                    sectorGrid.SetIncludedCells(macroInterval.First - 1, macroInterval.Last - 1);
                sectorGrid.SelectedIndex = page.IndexOf(selectedLba);
            }
            finally { settingCells = false; }
            Text("LiveAttempted", Number(physical.Map.CachedCount));
        }

        private async Task CheckSelectedSector()
        {
            if (!showingPhysical || physical == null || physical.Map == null || page == null || reading != null || rangeRead != null ||
                (clusterMode && view != SectorView.ClusterSectors)) return;
            PhysicalDisk disk = physical;
            long address = selectedLba;
            SectorCheckMode mode = SelectedCheckMode;
            ClusterVolume sourceVolume = clusterMode ? clusterVolume : null;
            reading = disk;
            readingLba = address;
            readingMode = mode;
            operationError = null;
            UpdateProbeInspector();
            UpdateRangeControls();
            try
            {
                SectorProbe result = await Task.Run(() => IsCurrentVolume(disk, sourceVolume) ? backend.Probe(disk, address, mode) : null);
                if (!diskButtons.ContainsKey(disk)) return;
                if (result == null)
                {
                    VolumeChanged(disk, sourceVolume);
                    return;
                }
                if (result.Status == SectorProbeStatus.DeviceChanged)
                {
                    disk.MediaChanged(result);
                    if (showingPhysical && physical == disk) SelectPhysicalDisk(disk);
                    return;
                }
                disk.Map.Record(address, result);
                disk.LastLba = address;
                // A cancelled single-sector request leaves the cached outcome intact.
                disk.LastResult = result.Status == SectorProbeStatus.Cancelled ? result : null;
                if (showingPhysical && physical == disk) UpdateSectorGrid();
            }
            catch (Exception ex)
            {
                if (showingPhysical && physical == disk && selectedLba == address)
                    operationError = "The sector check could not complete. " + ex.Message;
            }
            finally
            {
                reading = null;
                if (showingPhysical && physical != null && physical.Map != null && page != null)
                {
                    UpdateProbeInspector();
                    UpdateRangeControls();
                }
            }
        }

        private void UpdateProbeInspector()
        {
            if (page == null) return;
            long tileSectors = page.GetCell(page.IndexOf(selectedLba)).SectorCount;
            ShowTileSize("MapTileSize", "MapTileSizeCaption", tileSectors, physical.SectorBytes, tileSectors != page.SectorsPerCell);
            bool stepClusters = clusterMode && view != SectorView.ClusterSectors;
            long step = stepClusters ? clusterVolume.SectorsPerCluster : 1;
            Element<Button>("SectorPrevious").IsEnabled = selectedLba - FirstMapLba >= step;
            Element<Button>("SectorNext").IsEnabled = LastMapLba - selectedLba >= step;
            Element<Button>("ProbeButton").IsEnabled = stepClusters || (reading == null && rangeRead == null);
            if (clusterMode)
            {
                DescribeClusterSelection();
            }
            else
            {
                if (InspectingSingleSector)
                {
                    UpdateOwnershipForPage(true);
                    ShowSectorFile();
                }
                Text("ProbeTitle", "LBA " + Number(selectedLba));
                Text("LiveSelected", (view == SectorView.WholeDrive ? "Block " + Number(page.IndexOf(selectedLba) + 1) + " · " : "") +
                    "Selected LBA " + Number(selectedLba));
                string offset = "Byte offset " + Number(checked(selectedLba * (long)physical.SectorBytes));
                if (page.SectorsPerCell > 1)
                {
                    SectorRange range = page.GetCell(page.IndexOf(selectedLba));
                    offset += "   ·   Tile spans LBA " + Number(range.FirstLba) + " – " + Number(range.LastLba) +
                        " (" + Size(range.SectorCount * physical.SectorBytes) + ")";
                }
                Text("ProbeAddress", offset);
            }
            DescribeSelectedFileExtent();
            if (stepClusters) return;
            if (reading == physical && readingLba == selectedLba)
            {
                Text("ProbeResult", readingMode == SectorCheckMode.Verify ? "Device verification in progress…" : "Read in progress…");
                Text("ProbeDetail", "Waiting for Windows to complete the request.");
                return;
            }
            bool transient = physical.LastLba == selectedLba && physical.LastResult != null;
            if (transient && rangeRead != null && rangeRead.Disk == physical && selectedLba >= rangeRead.Range.FirstLba &&
                selectedLba - rangeRead.Range.FirstLba < rangeRead.Completed) transient = false;
            SectorProbe result = transient ? physical.LastResult : physical.Map.Get(selectedLba);
            if (operationError != null)
            {
                Text("ProbeResult", "Request failed");
                Text("ProbeDetail", operationError);
                return;
            }
            if (result.Status == SectorProbeStatus.Unknown)
            {
                Text("ProbeResult", "Unknown");
                Text("ProbeDetail", "This sector has no recorded result.");
                return;
            }
            string title;
            switch (result.Status)
            {
                case SectorProbeStatus.Readable: title = "Readable · " + Number(physical.SectorBytes) + " bytes returned"; break;
                case SectorProbeStatus.ReadError: title = "Unreadable on this attempt"; break;
                case SectorProbeStatus.Verified: title = "Verified by device"; break;
                case SectorProbeStatus.VerifyError: title = "Device verification failed"; break;
                case SectorProbeStatus.VerifyUnsupported: title = "Device verification unsupported"; break;
                case SectorProbeStatus.AccessDenied: title = "Restricted"; break;
                case SectorProbeStatus.Unavailable: title = "Device unavailable"; break;
                case SectorProbeStatus.InvalidRequest: title = "Invalid or incomplete request"; break;
                case SectorProbeStatus.Cancelled: title = "Request cancelled"; break;
                default: title = "I/O error"; break;
            }
            Text("ProbeResult", title);
            string detail = NativeSectorBackend.ErrorText(result.ErrorCode);
            if (result.Mode == SectorCheckMode.Verify)
            {
                if (result.Status == SectorProbeStatus.Verified)
                    detail = "The device verified this sector. Only the verification status was returned. " + detail;
                else if (result.Status == SectorProbeStatus.AccessDenied)
                    detail = "Windows restricted the verification request. " + detail;
                else if (!result.OperationAttempted)
                    detail = "Windows stopped the request before verifying the sector. " + detail;
                else detail = "Device verification. " + detail;
            }
            else
            {
                if (!result.OperationAttempted) detail += " Windows stopped the request before the sector read.";
            }
            Text("ProbeDetail", detail);
        }
    }
}
