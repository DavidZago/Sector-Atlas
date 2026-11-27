using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private string installFolderPath;
        private InstallFolderMap installFolderMap;
        private InstallFolderEntry installFolderEntry;
        private PhysicalDisk installFolderDisk;
        private DateTime folderScanFinished;
        private CancellationTokenSource folderScan;
        private bool settingFolderSelection;
        private string FolderFilesLabel { get { return trackedPath == null ? "Folder files" : "Install-folder files"; } }

        private TrackedFileMap ActiveTrackedMap
        {
            get
            {
                if (installFolderPath == null) return trackedFile;
                if (installFolderEntry != null) return installFolderEntry.Map;
                return installFolderMap == null ? null : installFolderMap.Group;
            }
        }

        private PhysicalDisk ActiveTrackedDisk { get { return installFolderPath == null ? trackedDisk : installFolderDisk; } }
        private string ActiveTrackedTitle
        {
            get
            {
                if (installFolderPath == null) return TrackedFileTitle;
                return installFolderEntry == null ? FolderFilesLabel : installFolderEntry.RelativePath;
            }
        }

        private void InitializeInstallFolderTracking()
        {
            Element<Button>("MapInstallFolderButton").Click += async delegate {
                if (trackedPath == null) return;
                var picker = new InstallFolderPicker(this, installFolderPath ?? Path.GetDirectoryName(trackedPath));
                if (picker.ShowDialog() == true) await ScanInstallFolderAsync(picker.SelectedFolder);
            };
            RoutedEventHandler rescan = async delegate {
                if (installFolderPath != null) await ScanInstallFolderAsync(installFolderPath);
            };
            Element<Button>("InstallFolderRescan").Click += rescan;
            Element<Button>("InstallFolderFallbackRescan").Click += rescan;
            Action cancel = delegate {
                if (folderScan == null) return;
                folderScan.Cancel();
                FolderStatus("Canceling the folder scan…");
                UpdateInstallFolderControls();
            };
            OnClick("InstallFolderCancel", cancel);
            OnClick("InstallFolderFallbackCancel", cancel);
            Action showExe = delegate {
                ResetInstallFolder();
                PaintTrackedFile();
                UpdateTrackingControls();
                GoToFileExtent(false, true);
            };
            OnClick("InstallFolderExe", showExe);
            OnClick("InstallFolderFallbackExe", showExe);
            var files = Element<ListBox>("InstallFolderFiles");
            files.SelectionChanged += delegate {
                if (settingFolderSelection || installFolderMap == null) return;
                installFolderEntry = files.SelectedItem as InstallFolderEntry;
                ApplyFolderSelection(true);
            };
            UpdateInstallFolderControls();
        }

        private void UpdateInstallFolderControls()
        {
            bool active = installFolderPath != null;
            bool executable = String.Equals(Path.GetExtension(trackedPath), ".exe", StringComparison.OrdinalIgnoreCase);
            Element<Button>("MapInstallFolderButton").IsEnabled = executable && !discovering && backend is IInstallFolderBackend;
            Element<FrameworkElement>("InstallFolderPanel").Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            Element<Button>("InstallFolderRescan").IsEnabled = active && !discovering && folderScan == null && backend is IInstallFolderBackend;
            Element<Button>("InstallFolderCancel").IsEnabled = folderScan != null && !folderScan.IsCancellationRequested;
            var files = Element<ListBox>("InstallFolderFiles");
            files.IsEnabled = installFolderMap != null && folderScan == null;
            Element<Label>("FolderFilesHeading").Content = FolderFilesLabel;
            UpdateFolderSize();
            AutomationProperties.SetName(files, FolderFilesLabel);
            Element<Button>("InstallFolderExe").Visibility = trackedPath != null ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateFolderSize()
        {
            var label = Element<TextBlock>("InstallFolderSize");
            if (installFolderMap == null)
            {
                label.Text = folderScan == null ? String.Empty : "Calculating…";
                label.ToolTip = null;
                return;
            }
            decimal bytes = installFolderMap.KnownFileBytes;
            string exact = bytes.ToString("N0", NumberCulture) + " bytes";
            if (installFolderMap.SizeIsComplete)
            {
                label.Text = ByteSize.Format(bytes);
                label.ToolTip = exact + " across files in this folder and its subfolders. Links are skipped.";
            }
            else
            {
                label.Text = bytes > 0 ? "At least " + ByteSize.Format(bytes, true) : "Size unavailable";
                label.ToolTip = exact + " counted. The size of some files or subfolders could not be determined.";
            }
        }

        private void FolderStatus(string text)
        {
            Text("InstallFolderStatus", text);
            Element<TextBlock>("InstallFolderStatus").ToolTip = text;
        }

        private void DropFolderSnapshot()
        {
            if (folderScan != null) folderScan.Cancel();
            folderScan = null;
            installFolderMap = null;
            installFolderEntry = null;
            installFolderDisk = null;
            Element<ListBox>("InstallFolderFiles").ItemsSource = null;
        }

        private void ResetInstallFolder()
        {
            installFolderPath = null;
            DropFolderSnapshot();
            UpdateInstallFolderControls();
        }

        private void InvalidateInstallFolder(string reason)
        {
            DropFolderSnapshot();
            FolderStatus(reason);
            PaintTrackedFile();
            UpdateTrackingControls();
        }

        private void ApplyFolderSelection(bool navigate)
        {
            string details;
            if (installFolderEntry == null)
            {
                details = Number(installFolderMap.MappedCount) + " files mapped · " +
                    Number(installFolderMap.SkippedCount) + " entries skipped · " +
                    Number(installFolderMap.Group.ClusterCount) + " distinct clusters";
                if (installFolderMap.PartialCount > 0)
                    details += " · sector detail unavailable for " + Number(installFolderMap.PartialCount) + " files";
            }
            else
            {
                details = installFolderEntry.Status;
                if (installFolderEntry.FileBytes.HasValue) details += " · " + installFolderEntry.SizeText;
                if (installFolderEntry.Map != null)
                    details += " · " + Number(installFolderEntry.Map.ClusterCount) + " clusters · " +
                        Number(installFolderEntry.Map.Allocation.Length) + " extents";
            }
            FolderStatus("Snapshot " + folderScanFinished.ToString("T") + " · " + details);
            PaintTrackedFile();
            UpdateTrackingControls();
            if (showingPhysical && page != null) UpdateProbeInspector();
            if (navigate && ActiveTrackedMap != null)
            {
                if (clusterMode && TrackingThisPage && ActiveTrackedMap.Allocation.Length > 0)
                {
                    // A new list selection stays in the same volume. Keep keyboard focus in the file list.
                    ClearMapHistory();
                    ShowFixedView(ActiveTrackedMap.Allocation[0].First, SectorView.WholeDrive);
                }
                else GoToFileExtent(false, true);
            }
        }

        private void DescribeSelectedFileExtent()
        {
            if (installFolderEntry == null || !TrackingThisPage) return;
            TrackedFileMap file = installFolderEntry.Map;
            int index = TrackedFileMap.RunAtOrAfter(file.Allocation, selectedLba);
            if (index == file.Allocation.Length || file.Allocation[index].First > selectedLba) return;
            FileMapRun run = file.Allocation[index];
            Element<TextBlock>("ProbeAddress").Text += Environment.NewLine + "File extent " + Number(index + 1) +
                " of " + Number(file.Allocation.Length) + " · clusters " + Number(file.Volume.ClusterAt(run.First)) +
                " – " + Number(file.Volume.ClusterAt(run.Last)) + " · LBA " + Number(run.First) + " – " + Number(run.Last);
        }

        private async Task ScanInstallFolderAsync(string root)
        {
            var source = backend as IInstallFolderBackend;
            if (String.IsNullOrEmpty(root)) return;
            bool same = String.Equals(installFolderPath, root, StringComparison.Ordinal);
            if (!same) DropFolderSnapshot();
            else if (folderScan != null) folderScan.Cancel();
            string previous = installFolderEntry == null ? null : installFolderEntry.RelativePath;
            installFolderPath = root;
            Text("InstallFolderPath", root);
            Element<TextBlock>("InstallFolderPath").ToolTip = root;
            if (discovering || source == null)
            {
                FolderStatus(discovering ? "Finding the folder’s disk…" : "Folder mapping is unavailable on this device.");
                UpdateTrackingControls();
                return;
            }
            var scan = new CancellationTokenSource();
            folderScan = scan;
            FolderStatus("Scanning folder files…");
            PaintTrackedFile();
            UpdateTrackingControls();
            var progress = new Progress<int>(count => {
                if (folderScan == scan && !scan.IsCancellationRequested)
                    FolderStatus("Scanning folder files… " + Number(count) + " entries checked.");
            });
            try
            {
                var snapshot = await Task.Run(() => source.ScanInstallFolder(root, scan.Token, ((IProgress<int>)progress).Report));
                if (folderScan != scan) return;
                scan.Token.ThrowIfCancellationRequested();
                var disk = DiskForSnapshot(snapshot.Group);
                if (disk == null)
                {
                    InvalidateInstallFolder("The folder’s disk is unavailable. Refresh the drive list and rescan.");
                    return;
                }
                installFolderMap = snapshot;
                installFolderDisk = disk;
                folderScanFinished = DateTime.Now;
                var files = Element<ListBox>("InstallFolderFiles");
                settingFolderSelection = true;
                try
                {
                    var options = new List<object>(snapshot.Entries.Length + 1) { "All mapped files" };
                    options.AddRange(snapshot.Entries);
                    files.ItemsSource = options;
                    installFolderEntry = previous == null ? null : snapshot.Entries.FirstOrDefault(e => e.RelativePath == previous);
                    files.SelectedItem = (object)installFolderEntry ?? options[0];
                }
                finally { settingFolderSelection = false; }
                ApplyFolderSelection(true);
            }
            catch (OperationCanceledException)
            {
                if (folderScan == scan) FolderStatus(installFolderMap == null ? "Scan canceled." :
                    "Scan canceled. Showing the snapshot from " + folderScanFinished.ToString("T") + ".");
            }
            catch (Exception ex)
            {
                if (folderScan == scan) InvalidateInstallFolder("Could not map this folder. " + ex.Message);
            }
            finally
            {
                if (folderScan == scan) { folderScan = null; UpdateTrackingControls(); }
                scan.Dispose();
            }
        }
    }
}
