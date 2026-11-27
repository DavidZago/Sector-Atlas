using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private string trackedPath;
        private string trackedAppName;
        private TrackedFileMap trackedFile;
        private PhysicalDisk trackedDisk;
        private CancellationTokenSource fileLoad;
        private FileSystemWatcher fileWatcher;
        private DispatcherTimer fileRefreshTimer;
        private bool pendingFileJump;
        internal Func<Window, TrackingSelection> PickTrackingPath = TrackingPathPicker.Show;

        private void InitializeFileTracking()
        {
            InitializeInstallFolderTracking();
            fileRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            fileRefreshTimer.Tick += async delegate {
                fileRefreshTimer.Stop();
                if (trackedPath != null) await RefreshTrackedFileAsync(false);
            };
            Element<Button>("TrackPathButton").Click += async delegate {
                TrackingSelection item;
                try { item = PickTrackingPath(this); }
                catch (Exception ex) { SetTrackingStatus("Could not open the file or folder picker. " + ex.Message); return; }
                if (item != null) await TrackPathAsync(item.Path, item.IsFolder);
            };
            var appCatalog = backend as IWindowsAppCatalog;
            var chooseApp = Element<Button>("ChooseWindowsAppButton");
            chooseApp.IsEnabled = appCatalog != null;
            chooseApp.Click += async delegate {
                var picker = new WindowsAppPicker(this, appCatalog.ListApps);
                if (picker.ShowDialog() == true) await TrackWindowsAppAsync(picker.SelectedApp);
            };
            InitializeTrackingColors();
            OnClick("TrackedFirstButton", delegate { GoToFileExtent(false); });
            OnClick("TrackedNextButton", delegate { GoToFileExtent(true); });
            Element<Button>("TrackedRefreshButton").Click += async delegate {
                if (trackedPath != null) await RefreshTrackedFileAsync(false);
                else if (installFolderPath != null) await ScanInstallFolderAsync(installFolderPath);
            };
            OnClick("TrackedClearButton", ClearTrackedFile);
            Closed += delegate { ClearTrackedFile(); };
        }

        private void SetTrackingStatus(string message)
        {
            Text("TrackedFileStatus", message);
            Element<TextBlock>("TrackedFileStatus").ToolTip = message;
        }

        private void UpdateTrackingControls()
        {
            TrackedFileMap active = ActiveTrackedMap;
            bool located = ActiveTrackedDisk != null && ActiveTrackedDisk.Map != null && active != null;
            Element<Button>("TrackedFirstButton").IsEnabled = located && active.Allocation.Length > 0;
            Element<Button>("TrackedNextButton").IsEnabled = located && active.Allocation.Length > 1;
            Element<Button>("TrackedRefreshButton").IsEnabled = !discovering &&
                (trackedPath != null ? fileLoad == null : installFolderPath != null && folderScan == null && backend is IInstallFolderBackend);
            Element<Button>("TrackedClearButton").IsEnabled = trackedPath != null || installFolderPath != null;
            UpdateInstallFolderControls();
            if (InspectingSingleSector && (!clusterMode || clusterVolume != null)) ShowSectorFile();
        }

        private void InvalidateFileLayout()
        {
            if (fileLoad != null) fileLoad.Cancel();
            fileLoad = null;
            trackedFile = null;
            trackedDisk = null;
            PaintTrackedFile();
            UpdateTrackingControls();
        }

        private void InvalidateTrackedVolume(string reason)
        {
            InvalidateFileLayout();
            SetTrackingStatus(reason);
        }

        private void ClearTrackedFile()
        {
            ResetInstallFolder();
            StopFileWatch();
            trackedPath = null;
            trackedAppName = null;
            pendingFileJump = false;
            InvalidateFileLayout();
            Text("TrackedFileName", "No selection");
            Element<TextBlock>("TrackedFileName").ToolTip = null;
            SetTrackingStatus("Choose a file, folder, or Windows app to locate its clusters.");
        }

        private void StopFileWatch()
        {
            fileRefreshTimer.Stop();
            if (fileWatcher == null) return;
            fileWatcher.Dispose();
            fileWatcher = null;
        }

        private void StartFileWatch(string path)
        {
            StopFileWatch();
            if (!(backend is NativeSectorBackend)) return;
            try
            {
                fileWatcher = new FileSystemWatcher(Path.GetDirectoryName(path), Path.GetFileName(path));
                fileWatcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite;
                fileWatcher.Changed += FileChanged;
                fileWatcher.Created += FileChanged;
                fileWatcher.Deleted += FileChanged;
                fileWatcher.Renamed += FileChanged;
                fileWatcher.Error += FileChanged;
                fileWatcher.EnableRaisingEvents = true;
            }
            catch (IOException) { StopFileWatch(); }
            catch (UnauthorizedAccessException) { StopFileWatch(); }
            catch (ArgumentException) { StopFileWatch(); }
        }

        private void FileChanged(object sender, EventArgs args)
        {
            Dispatcher.BeginInvoke(new Action(delegate {
                if (sender != fileWatcher) return;
                InvalidateTrackedVolume("The file changed. Updating its layout…");
                fileRefreshTimer.Stop();
                fileRefreshTimer.Start();
            }));
        }

        internal Task TrackWindowsAppAsync(WindowsAppEntry app)
        {
            if (app == null || !app.CanTrack) return Task.FromResult(0);
            ResetInstallFolder();
            return TrackFileLayoutAsync(app.ExecutablePath, true, app.Name);
        }

        internal Task TrackPathAsync(string path, bool isFolder)
        {
            if (String.IsNullOrEmpty(path)) return Task.FromResult(0);
            if (!isFolder)
            {
                ResetInstallFolder();
                return TrackFileLayoutAsync(path, true, null);
            }
            ClearTrackedFile();
            string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            Text("TrackedFileName", String.IsNullOrEmpty(name) ? path : name);
            Element<TextBlock>("TrackedFileName").ToolTip = path;
            SetTrackingStatus(path);
            return ScanInstallFolderAsync(path);
        }

        private Task RefreshTrackedFileAsync(bool navigate)
        {
            return TrackFileLayoutAsync(trackedPath, navigate, trackedAppName);
        }

        private string TrackedFileTitle
        {
            get
            {
                string name = Path.GetFileName(trackedPath);
                return String.IsNullOrEmpty(trackedAppName) || String.Equals(trackedAppName, name, StringComparison.OrdinalIgnoreCase)
                    ? name : trackedAppName + " · " + name;
            }
        }

        private async Task TrackFileLayoutAsync(string path, bool navigate, string appName)
        {
            if (String.IsNullOrEmpty(path)) return;
            bool changed = !String.Equals(path, trackedPath, StringComparison.OrdinalIgnoreCase);
            if (changed) StartFileWatch(path);
            trackedPath = path;
            trackedAppName = appName;
            pendingFileJump = navigate;
            InvalidateFileLayout();
            Text("TrackedFileName", TrackedFileTitle);
            Element<TextBlock>("TrackedFileName").ToolTip = path;
            if (discovering)
            {
                SetTrackingStatus("Finding the disk that contains this file…");
                return;
            }
            ITrackedFileBackend source = backend as ITrackedFileBackend;
            if (source == null) { SetTrackingStatus("File locations are unavailable on this device."); return; }
            var load = new CancellationTokenSource();
            fileLoad = load;
            SetTrackingStatus("Locating allocated clusters and valid file data…");
            UpdateTrackingControls();
            try
            {
                TrackedFileMap snapshot = await Task.Run(() => source.TrackFile(path, load.Token));
                if (fileLoad != load) return;
                PhysicalDisk disk = DiskForSnapshot(snapshot);
                if (disk == null)
                {
                    SetTrackingStatus("The file’s physical disk is unavailable. Refresh the drive list to try again.");
                    return;
                }
                trackedFile = snapshot;
                trackedDisk = disk;
                string message = snapshot.Allocation.Length == 0 ? "Windows reports no separately allocated file clusters." :
                    Number(snapshot.ClusterCount) + " clusters in " + Number(snapshot.Allocation.Length) +
                    (snapshot.Allocation.Length == 1 ? " extent" : " extents") + " on " + disk.DisplayNumber + " · " +
                    (snapshot.SectorStatus == 0 ? Number(snapshot.DataSectorCount) + " sectors contain valid file data." :
                        "Sector detail unavailable" + ((snapshot.Flags & 1) != 0 ? " for this compressed file." :
                        (snapshot.Flags & 4) != 0 ? " for this encrypted file." : ". " + new Win32Exception(snapshot.SectorStatus).Message));
                SetTrackingStatus(Size(snapshot.FileBytes) + " · " + message);
                PaintTrackedFile();
                if (navigate && installFolderPath == null) GoToFileExtent(false, true);
            }
            catch (Exception ex)
            {
                if (fileLoad == load) SetTrackingStatus("Could not locate this file. " + ex.Message);
            }
            finally
            {
                if (fileLoad == load) { fileLoad = null; pendingFileJump = false; UpdateTrackingControls(); }
                load.Dispose();
            }
        }

        private bool TrackingThisPage
        {
            get { return showingPhysical && page != null && ActiveTrackedMap != null && ActiveTrackedDisk == physical &&
                physical.Map != null && (!clusterMode || ActiveTrackedMap.SameVolume(clusterVolume)); }
        }

        private PhysicalDisk DiskForSnapshot(TrackedFileMap snapshot)
        {
            return diskButtons.Keys.FirstOrDefault(d => d.Number == snapshot.DiskNumber &&
                d.Map != null && d.Length == snapshot.DiskBytes && d.SectorBytes == snapshot.SectorBytes);
        }

        private void PaintTrackedFile(long[] first = null, long[] last = null)
        {
            if (!TrackingThisPage) { sectorGrid.SetFileOverlay(null, null, null); return; }
            TrackedFileMap active = ActiveTrackedMap;
            bool detail = view == FinestView;
            var matches = new bool[page.CellCount];
            for (int i = 0; i < matches.Length; i++)
            {
                if (first != null) matches[i] = active.FirstMatch(first[i], last[i], detail) >= 0;
                else
                {
                    SectorRange cell = page.GetCell(i);
                    matches[i] = active.FirstMatch(cell.FirstLba, cell.LastLba, detail) >= 0;
                }
            }
            sectorGrid.SetFileOverlay(matches, trackingMarkerBrush, ActiveTrackedTitle +
                (detail ? " · valid file data" : " · allocated file clusters"));
        }

        private long TrackedZoomAddress(SectorView target)
        {
            if (!TrackingThisPage) return selectedLba;
            SectorRange cell = page.GetCell(page.IndexOf(selectedLba));
            bool detail = target == FinestView;
            TrackedFileMap active = ActiveTrackedMap;
            if (active.FirstMatch(selectedLba, selectedLba, detail) >= 0) return selectedLba;
            long match = active.FirstMatch(cell.FirstLba, cell.LastLba, detail);
            return match < 0 ? selectedLba : match;
        }

        private void GoToFileExtent(bool next, bool overview = false)
        {
            TrackedFileMap active = ActiveTrackedMap;
            PhysicalDisk disk = ActiveTrackedDisk;
            if (active == null || disk == null || disk.Map == null) return;
            if (active.Allocation.Length == 0)
            {
                if (overview)
                {
                    clusterMode = true;
                    SelectPhysicalDisk(disk, active.Volume.FirstLba);
                }
                return;
            }
            FileMapRun[] runs = active.Allocation;
            int index = 0;
            if (next && TrackingThisPage)
            {
                index = TrackedFileMap.RunAtOrAfter(runs, selectedLba);
                if (index < runs.Length && runs[index].First <= selectedLba) index++;
                if (index == runs.Length) index = 0;
            }
            long lba = runs[index].First;
            if (!overview && clusterMode && TrackingThisPage)
            {
                if (view == SectorView.ClusterSectors)
                {
                    long data = active.FirstMatch(lba, runs[index].Last, true);
                    NavigateToMap(data < 0 ? lba : data, data < 0 ? SectorView.OneMiB : view);
                }
                else NavigateToMap(lba, view);
            }
            else
            {
                clusterMode = true;
                SelectPhysicalDisk(disk, lba);
            }
            sectorGrid.Focus();
        }
    }
}
