using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private void CheckInstallFolderPicker()
        {
            int probes = backend.Calls, rangeProbes = backend.RangeCalls;
            var disk = backend.Disks[1];
            var volume = backend.EnumerateVolumes(disk)[0];
            const string root = @"C:\product";
            const string exe = @"C:\product\bin\tool.exe";
            var program = new TrackedFileMap(volume, disk.Number, disk.Length, disk.SectorBytes, 512,
                new[] { new FileMapRun(48, 1) }, new[] { new FileMapRun(volume.LbaAt(48), 1) }, 0, 0);
            var library = new TrackedFileMap(volume, disk.Number, disk.Length, disk.SectorBytes, 513,
                new[] { new FileMapRun(60, 1) }, new[] { new FileMapRun(volume.LbaAt(60), 2) }, 0, 0);
            var files = new[] {
                new InstallFolderEntry(@"bin\tool.exe", program, 0, FileAttributes.Normal),
                new InstallFolderEntry(@"plugins\library.dll", library, 0, FileAttributes.Normal),
                new InstallFolderEntry("junction", null, 50, FileAttributes.Directory | FileAttributes.ReparsePoint)
            };
            int scans = 0;
            backend.ScanFolder = delegate(string path, CancellationToken token, Action<int> progress) {
                Check(path == root, "The scanner received the suggested EXE folder instead of the confirmed folder.");
                Interlocked.Increment(ref scans);
                return new InstallFolderMap(path, program, files, token);
            };
            backend.TrackedSnapshot = program;
            PickMapTarget(new TrackingSelection(exe, false));
            WaitFor(() => backend.LastTrackedPath == exe && grid.IsFileMarked(grid.SelectedIndex), "Selecting the original executable");
            UseTrackingDialog<InstallFolderPicker>("MapInstallFolderButton", delegate(InstallFolderPicker picker, FrameworkElement panel) {
                var path = (TextBox)panel.FindName("FolderPath");
                Check(path.Text == Path.GetDirectoryName(exe), "The confirmation did not suggest the executable’s parent.");
                path.Text = "relative";
                Check(!((Button)panel.FindName("ConfirmInstallFolder")).IsEnabled, "The dialog accepted a relative folder.");
                InvokePickerButton(picker, (Button)panel.FindName("CancelInstallFolder"));
            });
            Check(scans == 0 && grid.IsFileMarked(grid.SelectedIndex), "Canceling the suggestion started work or lost the EXE map.");
            UseTrackingDialog<InstallFolderPicker>("MapInstallFolderButton", delegate(InstallFolderPicker picker, FrameworkElement panel) {
                ((TextBox)panel.FindName("FolderPath")).Text = root;
                InvokePickerButton(picker, (Button)panel.FindName("ConfirmInstallFolder"));
            });
            var choices = Find<ListBox>("InstallFolderFiles");
            WaitFor(() => choices.IsEnabled && choices.Items.Count == 4 && grid.IsFileMarked(grid.SelectedIndex), "Showing folder files");
            Check(scans == 1 && choices.SelectedIndex == 0 && Text("InstallFolderPath") == root, "The confirmed folder or group was lost.");
            ChooseScale("Clusters");
            CheckFileListBesideMap(choices);
            var colors = Find<ComboBox>("TrackColorPicker");
            var pink = Color.FromRgb(0xD5, 0x1E, 0x80);
            var orange = Color.FromRgb(0xEE, 0x51, 0x1B);
            colors.SelectedIndex = 0;
            Jump("60");
            Check(grid.IsFileMarked(grid.SelectedIndex), "The group omitted the nested DLL.");
            Click("ZoomFiner");
            layout.UpdateLayout();
            Check(HasGridColor(pink), "The group did not use the pink stripe when zoomed into the DLL's sectors.");
            Jump("48");
            Check(grid.IsFileMarked(grid.SelectedIndex), "The group omitted the program.");
            choices.SelectedItem = choices.Items.OfType<InstallFolderEntry>().Single(f => f.RelativePath.EndsWith(".dll"));
            WaitFor(() => grid.IsFileMarked(grid.SelectedIndex), "Opening the DLL map");
            ChooseScale("Clusters");
            Jump("48");
            Check(!grid.IsFileMarked(grid.SelectedIndex), "The DLL retained the program's mark.");
            Jump("60");
            Check(grid.IsFileMarked(grid.SelectedIndex), "The DLL lost its own mark.");
            colors.SelectedIndex = 1;
            Click("ZoomFiner");
            layout.UpdateLayout();
            Check(HasGridColor(orange) && !HasGridColor(pink), "The selected DLL's sector stripes did not switch to orange.");
            Check(scans == 1, "Selecting the DLL, zooming and changing its color triggered another folder scan.");
            choices.SelectedItem = choices.Items.OfType<InstallFolderEntry>().Single(f => !f.CanMap);
            Check(!grid.IsFileMarked(grid.SelectedIndex) && Text("InstallFolderStatus").Contains(files[2].Status),
                "An unavailable entry left an old mark or hid the reason.");

            choices.SelectedIndex = 0;
            using (var started = new ManualResetEventSlim())
            {
                backend.ScanFolder = delegate(string path, CancellationToken token, Action<int> progress) {
                    started.Set();
                    if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("Cancel did not reach the scanner.");
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Expected scan cancellation.");
                };
                Click("InstallFolderRescan");
                WaitFor(() => started.IsSet && Find<Button>("InstallFolderCancel").IsEnabled, "Waiting for a cancellable scan");
                Click("InstallFolderCancel");
                WaitFor(() => choices.IsEnabled && Text("InstallFolderStatus").Contains("canceled"), "Canceling the rescan");
                Check(choices.Items.Count == 4 && grid.IsFileMarked(grid.SelectedIndex),
                    "A canceled rescan replaced the last completed map.");
                started.Reset();
                Click("InstallFolderRescan");
                WaitFor(() => started.IsSet, "Starting a second folder scan");
                SelectDisk(0);
                WaitFor(() => VisibleInWorkspace(Find<Button>("InstallFolderFallbackCancel")) &&
                    Find<Button>("InstallFolderFallbackCancel").IsEnabled, "Canceling from a drive without a cluster map");
                Click("InstallFolderFallbackCancel");
                WaitFor(() => choices.IsEnabled && Text("InstallFolderStatus").Contains("canceled"), "Canceling outside the map");
            }
            Click("InstallFolderFallbackExe");
            WaitFor(() => grid.IsFileMarked(grid.SelectedIndex), "Restoring the EXE map");
            Check(Find<FrameworkElement>("InstallFolderPanel").Visibility == Visibility.Collapsed && Text("TrackedFileName") == "tool.exe",
                "Returning to the EXE kept the folder view active.");
            ChooseScale("Clusters");
            Jump("60");
            Check(!grid.IsFileMarked(grid.SelectedIndex), "Returning to the EXE retained the DLL.");
            Click("TrackedClearButton");
            Check(!Find<Button>("MapInstallFolderButton").IsEnabled, "Clearing the EXE left a folder suggestion available.");
            CheckCalls(probes);
            Check(backend.RangeCalls == rangeProbes, "Choosing an install folder issued a raw disk probe.");
            backend.ScanFolder = null;
            Console.WriteLine("PASS  Install-folder confirmation, grouped clusters, DLL-only selection, skipped files, cancellation, and return to the EXE work through the main screen.");
        }
    }
}
