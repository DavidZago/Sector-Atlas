using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private static void PumpLive(Func<bool> ready, string step)
        {
            var elapsed = Stopwatch.StartNew();
            while (!ready())
            {
                if (elapsed.Elapsed.TotalSeconds > 30) throw new TimeoutException(step);
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(delegate { }));
                Thread.Sleep(10);
            }
        }

        private static void LiveDialog<T>(FrameworkElement screen, string button, Action<FrameworkElement> use) where T : Window
        {
            Exception failure = null;
            bool opened = false;
            screen.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(delegate {
                T dialog = Application.Current.Windows.OfType<T>().SingleOrDefault();
                if (dialog == null) return;
                opened = true;
                try
                {
                    dialog.Opacity = 0;
                    use((FrameworkElement)dialog.Content);
                }
                catch (Exception ex) { failure = ex; }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }));
            Click((Button)screen.FindName(button));
            if (failure != null) throw new InvalidOperationException(button, failure);
            Check(opened, "The tracker did not open " + button);
        }

        private static void CheckLiveInstallFolder()
        {
            var root = Path.Combine(Path.GetTempPath(), "AtlasLiveFolder-" + Guid.NewGuid().ToString("N"));
            string libraryDir = Path.Combine(root, "plugins"), exe = Path.Combine(root, "Fixture.exe"),
                dll = Path.Combine(libraryDir, "Helper.dll");
            string dataPath = Path.Combine(libraryDir, "sample data.bin");
            if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var host = new MainWindow();
            var screen = (FrameworkElement)host.Content;
            var folderButton = (Button)screen.FindName("MapInstallFolderButton");
            var files = (ListBox)screen.FindName("InstallFolderFiles");
            var grid = (SectorGrid)((Border)screen.FindName("SectorGridHost")).Child;
            var title = (TextBlock)screen.FindName("TrackedFileName");
            string release = Assembly.GetExecutingAssembly().Location;
            Directory.CreateDirectory(libraryDir);
            try
            {
                File.Copy(release, exe);
                File.Copy(Path.Combine(Path.GetDirectoryName(release), "SectorIO.dll"), dll);
                var discovery = host.DiscoverPhysicalDisks();
                PumpLive(() => discovery.IsCompleted, "Disk discovery");
                discovery.GetAwaiter().GetResult();
                LiveDialog<AboutWindow>(screen, "AboutButton", delegate(FrameworkElement dialog) {
                    string credit = ((TextBlock)dialog.FindName("ProjectNotice")).Text;
                    string license = ((TextBox)dialog.FindName("LicenseTerms")).Text;
                    Check(credit.Contains("Copyright") && credit.Contains("GPL-3.0-only") &&
                        license.Contains("Version 3, 29 June 2007") && license.Contains("END OF TERMS AND CONDITIONS"),
                        "About should display the project credit and the complete embedded GPLv3 license.");
                });
                WindowsAppEntry selected = null;
                LiveDialog<WindowsAppPicker>(screen, "ChooseWindowsAppButton", delegate(FrameworkElement dialog) {
                    var list = (ListBox)dialog.FindName("AppResults");
                    var feedback = (TextBlock)dialog.FindName("AppResultStatus");
                    PumpLive(() => list.Items.Count > 0 || feedback.Text.StartsWith("Could not"), "Windows app discovery");
                    var usable = list.Items.Cast<WindowsAppEntry>().ToArray();
                    Check(usable.All(e => e.CanTrack), "Choose app displayed an unavailable entry from the Windows catalog.");
                    selected = usable.FirstOrDefault(e => e.Name == "Windows Security") ?? usable.FirstOrDefault();
                    Check(selected != null, "The live test needs a signed-in Windows app catalog. " + feedback.Text);
                    list.SelectedItem = selected;
                    Click((Button)dialog.FindName("TrackSelectedApp"));
                });
                PumpLive(() => grid.IsFileMarked(grid.SelectedIndex), "Selected Windows app map");
                LiveDialog<InstallFolderPicker>(screen, "MapInstallFolderButton", delegate(FrameworkElement dialog) {
                    var edit = (TextBox)dialog.FindName("FolderPath");
                    Check(edit.Text == Path.GetDirectoryName(selected.ExecutablePath), "Wrong initial folder suggestion.");
                    edit.Text = root;
                    Click((Button)dialog.FindName("ConfirmInstallFolder"));
                });
                var folderStatus = (TextBlock)screen.FindName("InstallFolderStatus");
                PumpLive(() => files.IsEnabled || folderStatus.Text.StartsWith("Could not map"), "Folder fixture map");
                Check(files.IsEnabled && files.Items.Count == 3, "Unexpected folder results. " + folderStatus.Text);
                var rows = files.Items.OfType<InstallFolderEntry>().ToArray();
                Check(rows.Length == 2 && rows.All(e => e.CanMap), "Expected exactly two mapped ordinary files.");
                var program = rows.Single(e => e.RelativePath == "Fixture.exe");
                var library = rows.Single(e => e.RelativePath == @"plugins\Helper.dll");
                Check(program.Map.FileBytes == new FileInfo(exe).Length && library.Map.FileBytes == new FileInfo(dll).Length,
                    "The folder scan returned unexpected file lengths.");
                var sizeLabel = (TextBlock)screen.FindName("InstallFolderSize");
                long initialBytes = new FileInfo(exe).Length + new FileInfo(dll).Length;
                Check(sizeLabel.Text == ByteSize.Format(initialBytes),
                    "The install-folder size in the header should equal the logical lengths of the EXE and nested DLL.");
                Check(files.SelectedIndex == 0 && grid.IsFileMarked(grid.SelectedIndex), "The group did not open on a marked cell.");
                foreach (InstallFolderEntry row in rows)
                {
                    files.SelectedItem = row;
                    PumpLive(() => grid.IsFileMarked(grid.SelectedIndex), "Selected folder file");
                    for (int i = 0; i < 3; i++) Click((Button)screen.FindName("ZoomFiner"));
                    var description = ((TextBlock)screen.FindName("ProbeTitle")).Text;
                    long lba = long.Parse(description.Substring("LBA ".Length), System.Globalization.NumberStyles.AllowThousands);
                    Check(row.Map.FirstMatch(lba, lba, true) == lba && grid.IsFileMarked(grid.SelectedIndex),
                        "Sector overlay did not follow " + row.RelativePath);
                    Check(((TextBlock)screen.FindName("ProbeAddress")).Text.Contains("File extent 1 of"),
                        "The selected file's first extent bounds were missing.");
                }
                Click((Button)screen.FindName("InstallFolderExe"));
                PumpLive(() => title.Text.Contains(selected.Name) && grid.IsFileMarked(grid.SelectedIndex), "Restoring selected Windows app");
                Console.WriteLine("PASS  Live Choose app → Map install folder: confirmed a replacement for the suggested parent, " +
                    "mapped Fixture.exe and plugins\\Helper.dll, followed both to their sectors, and restored the original app.");

                var data = new byte[32769];
                new Random(37).NextBytes(data);
                File.WriteAllBytes(dataPath, data);
                var choosePath = (Button)screen.FindName("TrackPathButton");
                host.PickTrackingPath = delegate { return new TrackingSelection(dataPath, false); };
                Click(choosePath);
                PumpLive(() => title.Text == Path.GetFileName(dataPath) && grid.IsFileMarked(grid.SelectedIndex),
                    "Tracking an ordinary file on the local volume");
                Check(((TextBlock)screen.FindName("TrackedFileStatus")).Text.StartsWith("32 KiB"),
                    "The tracked 32,769-byte data file should show its size in KiB.");
                for (int i = 0; i < 3; ++i) Click((Button)screen.FindName("ZoomFiner"));
                string sectorTitle = ((TextBlock)screen.FindName("ProbeTitle")).Text;
                long dataLba = long.Parse(sectorTitle.Substring("LBA ".Length), System.Globalization.NumberStyles.AllowThousands);
                Check(grid.IsFileMarked(grid.SelectedIndex), "The direct data-file map lost its marked sector.");

                Click((Button)screen.FindName("SectorModeButton"));
                ((TextBox)screen.FindName("JumpLba")).Text = dataLba.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Click((Button)screen.FindName("JumpButton"));
                var ownerText = (TextBlock)screen.FindName("SelectedClusterFile");
                var copyPath = (Button)screen.FindName("CopySectorPath");
                PumpLive(() => ownerText.Inlines.OfType<Hyperlink>().Any() && copyPath.IsEnabled,
                    "Looking up the tracked file at its LBA in the physical sector map");
                string revealedPath = null, copiedPath = null;
                host.SelectFileInExplorer = path => { revealedPath = path; return 0; };
                host.CopyFilePath = path => copiedPath = path;
                ownerText.Inlines.OfType<Hyperlink>().Single().RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
                Click(copyPath);
                Check(String.Equals(revealedPath, dataPath, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(copiedPath, dataPath, StringComparison.OrdinalIgnoreCase),
                    "The sector inspector must give both Explorer and the clipboard the real fixture's full path.");
                Console.WriteLine("PASS  Selecting a real tracked LBA in the physical sector map offers the exact data-file path to Explorer and Copy path.");

                var allocationScope = (TextBlock)screen.FindName("AllocationScope");
                var usedLabel = (TextBlock)screen.FindName("SideUsed");
                var freeLabel = (TextBlock)screen.FindName("SideFree");
                PumpLive(() => usedLabel.Text.Contains("%") && freeLabel.Text.Contains("%"), "Selected physical disk volume space");
                Console.WriteLine("Live physical disk allocation: " + usedLabel.Text + ", " + freeLabel.Text + " (" + allocationScope.Text + ").");

                Click((Button)screen.FindName("TrackedClearButton"));
                host.PickTrackingPath = delegate { return new TrackingSelection(root, true); };
                Click(choosePath);
                PumpLive(() => files.IsEnabled && files.Items.Count == 4 && grid.IsFileMarked(grid.SelectedIndex),
                    "Mapping a folder directly without choosing an executable first");
                var dataRow = files.Items.OfType<InstallFolderEntry>().Single(e => e.RelativePath == @"plugins\sample data.bin");
                Check(dataRow.CanMap && dataRow.Map.FileBytes == data.Length &&
                    dataRow.Map.FirstMatch(dataLba, dataLba, true) == dataLba,
                    "The direct file and the recursive folder map should agree on the data file's marked sector.");
                Check(sizeLabel.Text == ByteSize.Format(initialBytes + data.Length) && dataRow.SizeText == "32 KiB",
                    "The folder total should include the new data file's logical length and show its size in KiB.");
                Console.WriteLine("PASS  The main path button mapped a local binary data file and a standalone folder, " +
                    "and both maps agreed on the file's marked sector.");
            }
            finally
            {
                host.Close();
                File.Delete(dataPath); File.Delete(dll); File.Delete(exe);
                Directory.Delete(libraryDir); Directory.Delete(root);
            }
        }
    }
}
