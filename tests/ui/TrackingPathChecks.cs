using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private void PickMapTarget(TrackingSelection selection)
        {
            var pick = window.PickTrackingPath;
            bool opened = false;
            try
            {
                window.PickTrackingPath = delegate(Window owner) {
                    Check(owner == window, "The browser should belong to the main window.");
                    opened = true;
                    return selection;
                };
                Click("TrackPathButton");
                Check(opened, "Choose file or folder did not open its browser.");
            }
            finally { window.PickTrackingPath = pick; }
        }

        private void CheckPickedFilesAndFolders()
        {
            int probes = backend.Calls, ranges = backend.RangeCalls, fileQueries = backend.TrackingCalls, scans = 0;
            var disk = backend.Disks[1];
            var volume = backend.EnumerateVolumes(disk)[0];
            const string root = @"C:\fixture\photos", dataFile = @"C:\fixture\notes.dat";
            var data = new TrackedFileMap(volume, disk.Number, disk.Length, disk.SectorBytes, 513,
                new[] { new FileMapRun(27, 1) }, new[] { new FileMapRun(volume.LbaAt(27), 2) }, 0, 0);
            var image = new TrackedFileMap(volume, disk.Number, disk.Length, disk.SectorBytes, 512,
                new[] { new FileMapRun(35, 1) }, new[] { new FileMapRun(volume.LbaAt(35), 1) }, 0, 0);
            var nested = new InstallFolderEntry(@"nested\image.png", image, 0, FileAttributes.Normal);
            InstallFolderEntry[] snapshotEntries = { nested };
            backend.TrackedSnapshot = data;
            backend.ScanFolder = delegate(string path, CancellationToken token, Action<int> progress) {
                Check(path == root, "Folder selection should scan the directory chosen in the browser.");
                Interlocked.Increment(ref scans);
                return new InstallFolderMap(path, data, snapshotEntries, token);
            };
            var entries = Find<ListBox>("InstallFolderFiles");
            try
            {
                PickMapTarget(new TrackingSelection(root, true));
                WaitFor(() => scans == 1 && entries.IsEnabled && entries.Items.Contains(nested) &&
                    grid.IsFileMarked(grid.SelectedIndex), "Mapping a standalone folder as the first selection");
                Check(backend.TrackingCalls == fileQueries && Text("InstallFolderPath") == root && Text("TrackedFileName") == "photos" &&
                    Find<Button>("TrackedClearButton").IsEnabled && Find<Button>("InstallFolderExe").Visibility != Visibility.Visible,
                    "A standalone folder should track its files and offer Clear without an executable.");
                Check(Text("InstallFolderSize") == "512 B", "The folder header should show logical file size beside its path.");
                entries.SelectedItem = nested;
                entries.ScrollIntoView(nested);
                var windowSize = new Size(1210, 780);
                layout.Measure(windowSize);
                layout.Arrange(new Rect(windowSize));
                layout.UpdateLayout();
                var fileRow = (ListBoxItem)entries.ItemContainerGenerator.ContainerFromItem(nested);
                Check(fileRow != null && FindFileCaption(fileRow, "512 B") != null, "The file list should display each file's own size.");
                Check(Text("InstallFolderStatus").Contains("512 B"), "Selecting a mapped file should show its byte size.");
                ChooseScale("Clusters");
                Jump("35");
                Click("ZoomFiner");
                Check(grid.IsFileMarked(0) && !grid.IsFileMarked(1), "The nested file lost its valid sector bounds.");
                PickMapTarget(null);
                Check(scans == 1 && entries.SelectedItem == nested && grid.IsFileMarked(0),
                    "Canceling the browser replaced the selected folder file.");
                var inaccessible = new InstallFolderEntry("private", null, 5, FileAttributes.Directory);
                var large = new InstallFolderEntry("archive.bin", null, 5, FileAttributes.Normal, 1544L * 1024 * 1024);
                snapshotEntries = new[] { nested, large, inaccessible };
                Click("InstallFolderRescan");
                WaitFor(() => scans == 2 && entries.IsEnabled && entries.SelectedItem == nested,
                    "Rescanning a standalone folder and retaining its selected file");
                Check(Text("InstallFolderSize") == "At least 1.5 GiB" && Text("InstallFolderStatus").Contains("512 B"),
                    "The header should refresh to a partial folder total and preserve the selected file's own size.");
                entries.SelectedItem = large;
                Check(Text("InstallFolderStatus").Contains("1.51 GiB") && Text("InstallFolderStatus").Contains(large.Status),
                    "A known file size should remain visible alongside an extent lookup error.");

                using (var started = new ManualResetEventSlim())
                using (var canceled = new ManualResetEventSlim())
                {
                    var scan = backend.ScanFolder;
                    backend.ScanFolder = delegate(string path, CancellationToken token, Action<int> progress) {
                        started.Set();
                        if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("The old folder scan was not canceled.");
                        canceled.Set();
                        throw new OperationCanceledException(token);
                    };
                    Click("InstallFolderRescan");
                    WaitFor(() => started.IsSet, "Starting a rescan before changing targets");
                    PickMapTarget(new TrackingSelection(dataFile, false));
                    WaitFor(() => canceled.IsSet, "Canceling the previous folder scan when selecting a file");
                    backend.ScanFolder = scan;
                }
                WaitFor(() => backend.LastTrackedPath == dataFile && Text("TrackedFileName") == "notes.dat" &&
                    grid.IsFileMarked(grid.SelectedIndex), "Opening a non-executable file from the browser");
                Check(backend.TrackingCalls == fileQueries + 1 && Find<FrameworkElement>("InstallFolderPanel").Visibility == Visibility.Collapsed,
                    "Choosing a regular file should replace the folder group.");
                ChooseScale("Clusters");
                Jump("27");
                Click("ZoomFiner");
                Check(grid.IsFileMarked(0) && grid.IsFileMarked(1) && !grid.IsFileMarked(2),
                    "The chosen data file did not retain its two valid sectors.");
                PickMapTarget(new TrackingSelection(root, true));
                WaitFor(() => scans == 3 && entries.IsEnabled && entries.SelectedIndex == 0 && grid.IsFileMarked(grid.SelectedIndex),
                    "Replacing a data file with a folder");
                snapshotEntries = new[] { inaccessible };
                Click("InstallFolderRescan");
                WaitFor(() => scans == 4 && entries.IsEnabled, "Opening a folder snapshot without any known file sizes");
                Check(Text("InstallFolderSize") == "Size unavailable", "Unknown file sizes were displayed as zero.");
                snapshotEntries = new InstallFolderEntry[0];
                Click("InstallFolderRescan");
                WaitFor(() => scans == 5 && entries.IsEnabled, "Refreshing an empty folder snapshot");
                Check(Text("InstallFolderSize") == "0 B", "An empty folder should replace its previous size with zero bytes.");
                Click("TrackedClearButton");
                Check(!Find<Button>("TrackedClearButton").IsEnabled && !grid.IsFileMarked(grid.SelectedIndex) &&
                    Find<FrameworkElement>("InstallFolderPanel").Visibility == Visibility.Collapsed,
                    "Clearing a standalone folder retained file stripes or an active folder list.");
                CheckCalls(probes);
                Check(backend.RangeCalls == ranges, "File and folder selection should not request sector reads.");
            }
            finally { backend.ScanFolder = null; }
            Console.WriteLine("PASS  Choose file or folder maps regular files and standalone folder contents, preserves selection on Cancel and rescan, and follows nested files to their valid sectors.");
        }
    }
}
