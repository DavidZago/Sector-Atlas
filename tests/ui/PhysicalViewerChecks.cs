using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private const long SectorCount = 5000000003L;
        private const long FinalLba = SectorCount - 1;
        private const long SectorsPerHalfGiB = 1048576L;
        private const long SecondSectorCount = SectorsPerHalfGiB * 3 + 5;
        private const long VolumeFirstLba = 8192;
        private const int VolumeClusters = 4101;
        private const int SectorsPerCluster = 8;
        private const long SecondVolumeLba = 75008;

        private sealed class FixtureKeyboard : KeyboardDevice
        {
            private readonly bool control;
            internal FixtureKeyboard(bool control) : base(InputManager.Current) { this.control = control; }

            protected override KeyStates GetKeyStatesFromSystem(Key key)
            {
                return control && key == Key.LeftCtrl ? KeyStates.Down : KeyStates.None;
            }
        }

        private sealed class PlannedRead
        {
            internal int Disk;
            internal long Lba;
            internal SectorProbe Result;
            internal readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
            internal ManualResetEventSlim Hold;
        }

        private sealed class PlannedRange
        {
            internal int Disk;
            internal long First;
            internal long Count;
            internal SectorCheckMode Mode;
            internal Func<CancellationToken, Action<long, long, SectorProbe>, SectorProbe> Respond;
        }

        private sealed class FixtureFileIndex : IFileOwnerIndex
        {
            private readonly string volume;
            internal FixtureFileIndex(string volumeName) { volume = volumeName; }

            public ClusterOwner[] Read(long first, int count, CancellationToken token)
            {
                var owners = new ClusterOwner[count];
                for (int i = 0; i < count; ++i)
                    owners[i] = first + i <= 4
                        ? new ClusterOwner(ClusterOwnerKind.File, new[] { volume + @"\indexed.bin" })
                        : new ClusterOwner(ClusterOwnerKind.Unknown);
                return owners;
            }
        }

        private sealed class FixtureBackend : ISectorBackend, IRangeSectorBackend, IClusterVolumeBackend, IClusterOwnershipBackend, IClusterAllocationBackend, IFileExtentIndexBackend, ITrackedFileBackend, IWindowsAppCatalog, IInstallFolderBackend
        {
            internal long MediaCount = 7;
            internal bool NoDisks;
            internal Exception DiscoveryError;
            internal PhysicalDisk[] Disks;
            internal int Calls;
            internal int RangeCalls;
            internal bool FailFreeGroups;
            internal TrackedFileMap TrackedSnapshot;
            internal int TrackingCalls;
            internal string LastTrackedPath;
            internal WindowsAppEntry[] WindowsApps = new WindowsAppEntry[0];
            internal int CatalogCalls;
            internal Func<string, CancellationToken, Action<int>, InstallFolderMap> ScanFolder;
            internal volatile bool VolumeCurrent = true;
            internal ManualResetEventSlim HoldOwners;
            internal readonly ManualResetEventSlim OwnerLookupStarted = new ManualResetEventSlim(false);
            internal ManualResetEventSlim HoldIndex;
            internal readonly ManualResetEventSlim IndexStarted = new ManualResetEventSlim(false);
            internal readonly ManualResetEventSlim IndexCancelled = new ManualResetEventSlim(false);
            internal string Unexpected;
            private PlannedRead next;
            private PlannedRange nextRange;

            public PhysicalDisk[] Enumerate()
            {
                if (DiscoveryError != null) throw DiscoveryError;
                if (NoDisks) return Disks = new PhysicalDisk[0];
                Disks = new[] {
                    new PhysicalDisk("fixture-A", "Synthetic NVMe", 70, SectorCount * 4096, 4096, 0, 8) { MediaType = DiskMediaType.Ssd },
                    new PhysicalDisk("fixture-B", "Synthetic HDD", 71, SecondSectorCount * 512, 512, 0, MediaCount) { MediaType = DiskMediaType.Hdd }
                };
                return Disks;
            }

            public ClusterVolume[] EnumerateVolumes(PhysicalDisk disk)
            {
                if (disk.Number != 71) return new ClusterVolume[0];
                return new[] {
                    new ClusterVolume("C:", VolumeFirstLba, VolumeClusters, SectorsPerCluster),
                    new ClusterVolume("D:", SecondVolumeLba, 17, 4),
                    new ClusterVolume("E:", 131072, 2, 4096),
                    new ClusterVolume("F:", 196608, 2200001, 1, null, 0, "FAT32", -1)
                };
            }

            public bool IsVolumeCurrent(PhysicalDisk disk, ClusterVolume volume)
            {
                return VolumeCurrent;
            }

            public TrackedFileMap TrackFile(string path, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                LastTrackedPath = path;
                Interlocked.Increment(ref TrackingCalls);
                return TrackedSnapshot;
            }

            public InstallFolderMap ScanInstallFolder(string path, CancellationToken token, Action<int> progress)
            {
                return ScanFolder(path, token, progress);
            }

            public WindowsAppEntry[] ListApps(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref CatalogCalls);
                return WindowsApps;
            }

            public MftLayout ReadMftLayout(PhysicalDisk disk, ClusterVolume volume, CancellationToken token)
            {
                var runs = volume.Name == "C:" ? new[] { new MftExtent(1, 2), new MftExtent(7, 1) } : new MftExtent[0];
                if (volume.Name == "D:") return new MftLayout(new[] { new MftExtent(2, 1) }, false, "Only the MFT starting cluster is confirmed.");
                return new MftLayout(runs, true, "");
            }

            public ClusterOwner[] ReadOwners(PhysicalDisk disk, ClusterVolume volume, long first, int count, CancellationToken token)
            {
                Check(first >= 0 && count > 0 && count <= 2048 && first + count <= volume.ClusterCount,
                    "File ownership request escaped its volume or page.");
                var hold = HoldOwners;
                if (hold != null && volume.Name == "C:" && first == 2048)
                {
                    OwnerLookupStarted.Set();
                    // Simulate a driver which completes a cancelled operation late.
                    if (!hold.Wait(6000)) throw new TimeoutException("Release the held file-owner query.");
                }
                var results = new ClusterOwner[count];
                for (int i = 0; i < count; i++)
                {
                    if (volume.FileSystem != "NTFS")
                        results[i] = new ClusterOwner(ClusterOwnerKind.Unknown);
                    else if (volume.Name != "C:")
                        results[i] = new ClusterOwner(ClusterOwnerKind.File, new[] { volume.Name + @"\second-volume.bin" });
                    else if (FixtureClusterIsFree(first + i))
                        results[i] = new ClusterOwner(ClusterOwnerKind.Free);
                    else switch (first + i)
                    {
                        case 3: results[i] = new ClusterOwner(ClusterOwnerKind.File, new[] { @"C:\docs\plan.txt", @"C:\docs\data:notes" }); break;
                        case 4: results[i] = new ClusterOwner(ClusterOwnerKind.Restricted); break;
                        case 5: results[i] = new ClusterOwner(ClusterOwnerKind.Allocated); break;
                        case 6: results[i] = new ClusterOwner(ClusterOwnerKind.File, new[] { @"C:\$MFTMirr" }); break;
                        case 8: results[i] = new ClusterOwner(ClusterOwnerKind.File, new[] { @"C:\resident.txt" }, true); break;
                        default: results[i] = new ClusterOwner(ClusterOwnerKind.Unknown); break;
                    }
                }
                return results;
            }

            private static bool FixtureClusterIsFree(long cluster)
            {
                return cluster == 0 || (cluster >= 2048 && cluster < 3072) || cluster >= 4096;
            }

            public long[] CountFreeClusters(PhysicalDisk disk, ClusterVolume volume, long first, long stride,
                int count, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (FailFreeGroups) throw new UnauthorizedAccessException("Bitmap access denied.");
                var tiles = new long[count];
                if (volume.Name != "C:") return tiles;
                for (int i = 0; i < count; ++i)
                {
                    long start = first + i * stride;
                    long end = Math.Min(start + stride, volume.ClusterCount);
                    for (long lcn = start; lcn < end; ++lcn)
                        if (FixtureClusterIsFree(lcn)) ++tiles[i];
                }
                return tiles;
            }

            public IFileOwnerIndex BuildFileIndex(PhysicalDisk disk, ClusterVolume volume, CancellationToken token)
            {
                var hold = HoldIndex;
                if (hold != null)
                {
                    using (token.Register(delegate { IndexCancelled.Set(); }))
                    {
                        IndexStarted.Set();
                        if (!hold.Wait(6000)) throw new TimeoutException("Release the held file index.");
                    }
                }
                return new FixtureFileIndex(volume.Name);
            }

            internal PlannedRead Expect(int number, long lba, int error, bool attempted, bool hold, SectorCheckMode mode = SectorCheckMode.Read)
            {
                var read = new PlannedRead {
                    Disk = number, Lba = lba, Result = SectorProbe.FromNative(error, attempted ? 1 : 0, mode),
                    Hold = hold ? new ManualResetEventSlim(false) : null
                };
                Check(Interlocked.CompareExchange(ref next, read, null) == null, "Two fixture responses were armed at once.");
                return read;
            }

            public SectorProbe Probe(PhysicalDisk disk, long lba, SectorCheckMode mode)
            {
                Interlocked.Increment(ref Calls);
                var read = Interlocked.Exchange(ref next, null);
                if (read == null || read.Disk != disk.Number || read.Lba != lba || read.Result.Mode != mode)
                {
                    Interlocked.CompareExchange(ref Unexpected, "Unexpected " + mode + " of disk " + disk.Number + " at LBA " + lba, null);
                    return SectorProbe.FromNative(87, 0, mode);
                }
                read.Entered.Set();
                if (read.Hold != null && !read.Hold.Wait(10000))
                    throw new TimeoutException("The UI test did not release its simulated read.");
                return read.Result;
            }

            internal void ExpectRange(PhysicalDisk disk, long first, long count, Func<CancellationToken, Action<long,long,SectorProbe>,SectorProbe> respond,
                                      SectorCheckMode mode = SectorCheckMode.Read)
            {
                var range = new PlannedRange { Disk = disk.Number, First = first, Count = count, Respond = respond, Mode = mode };
                Check(Interlocked.CompareExchange(ref nextRange, range, null) == null, "Two ranges were armed at once.");
            }

            public SectorProbe ProbeRange(PhysicalDisk disk, long firstLba, long sectorCount, SectorCheckMode mode,
                                          CancellationToken token, Action<long,long,SectorProbe> record)
            {
                Interlocked.Increment(ref RangeCalls);
                var range = Interlocked.Exchange(ref nextRange, null);
                if (range == null || disk.Number != range.Disk || range.First != firstLba || range.Count != sectorCount ||
                    range.Mode != mode)
                {
                    Interlocked.CompareExchange(ref Unexpected, "Unexpected " + mode + " range of " + sectorCount + " sectors at " + firstLba + " on disk " + disk.Number, null);
                    return SectorProbe.FromNative(87, 0, mode);
                }
                return range.Respond(token, record);
            }
        }

        private readonly FixtureBackend backend = new FixtureBackend();
        private readonly MainWindow window;
        private readonly FrameworkElement layout;
        private readonly SectorGrid grid;
        private readonly HwndSource inputSource;
        private readonly FixtureKeyboard plainKeyboard = new FixtureKeyboard(false);
        private readonly FixtureKeyboard controlKeyboard = new FixtureKeyboard(true);

        private PhysicalViewerChecks(HwndSource inputSource)
        {
            this.inputSource = inputSource;
            window = new MainWindow(backend);
            layout = (FrameworkElement)window.Content;
            grid = (SectorGrid)Find<Border>("SectorGridHost").Child;
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                if (args.Length == 1 && args[0] == "--live-install-folder")
                {
                    CheckLiveInstallFolder();
                    return 0;
                }
                int clusterPreview = Array.IndexOf(args, "--cluster-preview");
                using (var source = new HwndSource(new HwndSourceParameters("Sector Atlas test input") { WindowStyle = 0 }))
                {
                    var verify = new PhysicalViewerChecks(source);
                    try { verify.CheckDefaultSectorVerification(); }
                    finally { verify.window.Close(); }
                    var viewer = new PhysicalViewerChecks(source);
                    try { viewer.Run(args.Length != 0 && clusterPreview != 0 ? args[0] : null,
                        clusterPreview >= 0 ? args[clusterPreview + 1] : null); }
                    finally { viewer.window.Close(); }
                }
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private T Find<T>(string name) where T : FrameworkElement { return (T)layout.FindName(name); }
        private string Text(string name) { return Find<TextBlock>(name).Text; }
        private void Click(string name) { Click(Find<Button>(name)); }

        private static void Click(Button button)
        {
            Check(button.IsEnabled, "Disabled button: " + button.Name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        }

        private void SelectDisk(int index)
        {
            Click(Find<StackPanel>("PhysicalDriveList").Children.OfType<Button>().ElementAt(index));
        }

        private void Jump(string address)
        {
            Find<TextBox>("JumpLba").Text = address;
            Click("JumpButton");
        }

        private void KeyPress(Key key, bool control = false)
        {
            var input = new KeyEventArgs(control ? controlKeyboard : plainKeyboard, inputSource, 0, key) { RoutedEvent = Keyboard.KeyDownEvent };
            grid.RaiseEvent(input);
            Check(input.Handled, "Grid ignored " + key);
        }

        private bool EscapeFrom(UIElement source)
        {
            var input = new KeyEventArgs(plainKeyboard, inputSource, Environment.TickCount, Key.Escape);
            input.RoutedEvent = Keyboard.PreviewKeyDownEvent;
            source.RaiseEvent(input);
            if (!input.Handled)
            {
                input.RoutedEvent = Keyboard.KeyDownEvent;
                source.RaiseEvent(input);
            }
            return input.Handled;
        }

        private void MouseClick(int clicks)
        {
            // A disconnected WPF visual has a local mouse position of (0,0).
            // Route clicks to its top-left tile without moving the system pointer.
            var input = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left);
            Check(input.GetPosition(grid) == new Point(0, 0), "Unexpected fixture pointer position.");
            typeof(MouseButtonEventArgs).GetProperty("ClickCount").GetSetMethod(true).Invoke(input, new object[] { clicks });
            input.RoutedEvent = Mouse.MouseDownEvent;
            grid.RaiseEvent(input);
            Check(input.Handled, "Grid ignored mouse click " + clicks);
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private void CheckCalls(int expected)
        {
            Check(backend.Unexpected == null, backend.Unexpected);
            Check(backend.Calls == expected, "Expected " + expected + " explicit probes, got " + backend.Calls);
        }

        private void WaitFor(Func<bool> ready, string operation)
        {
            var clock = Stopwatch.StartNew();
            while (!ready())
            {
                Check(backend.Unexpected == null, backend.Unexpected);
                if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException(operation);
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
                timer.Tick += delegate { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
        }

        private void Discover()
        {
            Task discovery = window.DiscoverPhysicalDisks();
            WaitFor(delegate { return discovery.IsCompleted; }, "Drive discovery");
            discovery.GetAwaiter().GetResult();
        }

        private void AssertState(string state)
        {
            string name = AutomationProperties.GetName(grid);
            Check(name.EndsWith("· " + state, StringComparison.Ordinal), "Expected " + state + " for " + name);
        }

        private ComboBox Resolution { get { return Find<ComboBox>("ResolutionPicker"); } }

        private void ChooseScale(string scale)
        {
            for (int i = 0; i < Resolution.Items.Count; i++)
            {
                object item = Resolution.Items[i];
                var control = item as ComboBoxItem;
                string label = (control == null ? item : control.Content).ToString();
                if (label.IndexOf(scale, StringComparison.OrdinalIgnoreCase) != 0) continue;
                Resolution.SelectedIndex = i;
                return;
            }
            throw new InvalidOperationException("No resolution labeled " + scale);
        }

        private void CheckTile(long first, long last)
        {
            string name = AutomationProperties.GetName(grid);
            string range = "LBA " + first.ToString("N0");
            if (last != first) range += " – " + last.ToString("N0");
            Check(name.Contains(range + " · "), "Expected selected tile " + range + ", got " + name);
        }

        private void CheckAnchor(long lba)
        {
            Check(Text("ProbeTitle") == "LBA " + lba.ToString("N0"), "Zoom moved the inspected LBA: " + Text("ProbeTitle"));
        }

        private long Address(string name)
        {
            return long.Parse(Text(name).Substring("LBA ".Length), NumberStyles.AllowThousands);
        }

        private void CheckFixedWindows()
        {
            SelectDisk(0);
            Check(Text("PhysicalTitle") == "Physical SSD 70", "Missing SSD label in the map.");
            var buttons = Find<StackPanel>("PhysicalDriveList").Children.OfType<Button>().ToArray();
            Check(AutomationProperties.GetName(buttons[0]).StartsWith("Physical SSD 70 ") &&
                AutomationProperties.GetName(buttons[1]).StartsWith("Physical HDD 71 "), "Drive list labels omit the media kind.");
            var unknown = new PhysicalDisk("fixture", "SSD in model name", 9, 512, 512, 0, -1);
            Check(unknown.DisplayNumber == "Physical disk 9", "An unreported medium must keep a generic disk label.");
            unknown.MediaType = (DiskMediaType)99;
            Check(unknown.DisplayNumber == "Physical disk 9", "An unrecognized type must keep a generic disk label.");
            const long anchor = 268436997;
            Jump(anchor.ToString());
            long start = anchor - anchor % 256;
            CheckTile(anchor, anchor);
            Check(Address("LiveFirst") == start && Address("LiveLast") == start + 255, "4-KiB sectors do not span a 1-MiB page.");
            grid.SelectedIndex = int.MaxValue;
            Check(grid.SelectedIndex == 255, "4-KiB layout selected a nonexistent sector.");
            Jump(FinalLba.ToString());
            CheckTile(FinalLba, FinalLba);
            Check(!Find<Button>("PageForward").IsEnabled, "Out-of-range tail page allowed.");
            Check(Address("LiveLast") == FinalLba, "The final address was not clipped.");
            KeyPress(Key.Right);
            CheckAnchor(FinalLba);
            KeyPress(Key.Left);
            CheckAnchor(FinalLba - 1);
            Jump("0");
            KeyPress(Key.Left);
            CheckAnchor(0);

            SelectDisk(1);
            Check(Text("PhysicalTitle") == "Physical HDD 71", "Missing HDD label in the map.");
            Jump("2097185");
            CheckAnchor(2097185);
            Check(Address("LiveFirst") == 2097152 && Address("LiveLast") == 2099199, "Expected 2,048 contiguous sectors.");
            KeyPress(Key.Home);
            KeyPress(Key.Down);
            Check(grid.SelectedIndex == 64, "Fine grid must advance 64 sectors per row.");
            KeyPress(Key.End);
            Check(grid.SelectedIndex == 32 * 64 - 1, "Fine grid must have 32 rows and 64 columns.");
            KeyPress(Key.Right);
            CheckAnchor(2099200);
            Check(Address("LiveFirst") == 2099200 && grid.SelectedIndex == 0, "Right skipped the first sector of the next page.");
            KeyPress(Key.Left);
            CheckAnchor(2099199);
            Check(Address("LiveLast") == 2099199 && grid.SelectedIndex == 2047, "Left skipped the last sector of the previous page.");
            Click("PageBack");
            Check(Address("LiveFirst") == 2095104, "1-MiB page navigation overlapped or skipped sectors.");

            Jump("2097151");
            ChooseScale("512 MiB");
            KeyPress(Key.Right);
            CheckAnchor(2097152);
            Check(Address("LiveFirst") == 2097152 && grid.SelectedIndex == 0, "Right must step one sector across a 512-MiB page boundary.");
            KeyPress(Key.Left);
            CheckAnchor(2097151);
            Check(Address("LiveLast") == 2097151 && grid.SelectedIndex == 511, "Left must return to the exact preceding sector.");
            ChooseScale("Whole drive");
            KeyPress(Key.Right);
            CheckAnchor(2097152);
            int macroCell = grid.SelectedIndex;
            KeyPress(Key.Right);
            CheckAnchor(2097153);
            Check(grid.SelectedIndex == macroCell, "Right must stay in the same macro block when the next LBA lies inside it.");

            Jump("2097185");
            ChooseScale("512 MiB");
            CheckAnchor(2097185);
            CheckTile(2097152, 2099199);
            Check(Address("LiveFirst") == 2097152 && Address("LiveLast") == SecondSectorCount - 6, "Expected an aligned 512-MiB page.");
            KeyPress(Key.Home);
            KeyPress(Key.Down);
            Check(grid.SelectedIndex == 32, "Middle grid must advance 32 tiles per row.");
            KeyPress(Key.End);
            Check(grid.SelectedIndex == 16 * 32 - 1, "Middle grid must have 16 rows and 32 columns.");
            long selectedFirst = Address("ProbeTitle");
            KeyPress(Key.Enter);
            Check(Address("LiveFirst") == selectedFirst && Address("LiveLast") == selectedFirst + 2047, "Middle tile did not open its own 1-MiB page.");
            CheckAnchor(selectedFirst);
            Click("ZoomCoarser");
            Check(Address("LiveFirst") == 2097152 && Address("LiveLast") == SecondSectorCount - 6, "Zoom out lost the middle page.");
            Click("PageForward");
            Check(Address("LiveFirst") == SecondSectorCount - 5 && Address("LiveLast") == SecondSectorCount - 1, "Middle tail escaped disk geometry.");
            KeyPress(Key.End);
            Check(grid.SelectedIndex == 0, "Blank middle-zoom tiles became selectable.");
            Click("ZoomFiner");
            KeyPress(Key.End);
            Check(grid.SelectedIndex == 4, "Blank fine-zoom sectors became selectable.");
            CheckCalls(0);
            Check(backend.RangeCalls == 0, "Navigation unexpectedly read a range.");
            SelectDisk(0);
            Console.WriteLine("PASS  Left and Right step exactly one logical sector at every scale, cross both page edges, and stop at disk boundaries without reading.");
            Console.WriteLine("PASS  Fixed 32×64 and 16×32 windows preserve row order, aligned page bounds, exact LBAs, 4Kn geometry and clipped tails with zero reads.");
        }

        private void Read(PhysicalDisk disk, long lba, int error, bool attempted, bool useKeyboard, SectorCheckMode mode = SectorCheckMode.Read)
        {
            var planned = backend.Expect(disk.Number, lba, error, attempted, false, mode);
            if (useKeyboard) KeyPress(Key.Enter);
            else Click("ProbeButton");
            WaitFor(delegate { return planned.Entered.IsSet && Find<Button>("ProbeButton").IsEnabled && disk.Map.Get(lba).Status == planned.Result.Status; }, "Waiting for " + lba + " on " + disk.Name);
            AssertState(planned.Result.CellState);
            Check(!String.IsNullOrWhiteSpace(Text("ProbeResult")), "Missing result in inspector.");
            if (error != 0)
                Check(Text("ProbeDetail").Contains("Win32 " + error), "Inspector omitted the Win32 error code " + error);
        }

        private void WaitForRange(int calls)
        {
            WaitFor(delegate { return backend.RangeCalls == calls && Find<Button>("RangeReadButton").IsEnabled; }, "Range completion " + calls);
            Check(backend.Unexpected == null, backend.Unexpected);
        }

        private void CheckDefaultSectorVerification()
        {
            var drives = Find<StackPanel>("PhysicalDriveList");
            var diskView = Find<ScrollViewer>("PhysicalView");
            Check(diskView.Visibility == Visibility.Visible && drives.Children.Count == 0 &&
                layout.FindName("Disk0") == null && layout.FindName("Disk1") == null && layout.FindName("ExampleView") == null,
                "Startup must show the physical drive workspace without example devices.");
            backend.NoDisks = true;
            Discover();
            Check(drives.Children.Count == 0 && Text("NoticeText").Contains("no present disk") &&
                Find<FrameworkElement>("SectorWorkspace").Visibility == Visibility.Collapsed,
                "Empty discovery must present the no-devices notice without a sector map.");
            backend.DiscoveryError = new InvalidOperationException("fixture discovery error");
            Click("RamButton");
            Click("RefreshDisks");
            WaitFor(() => Text("NoticeText").Contains("fixture discovery error"), "Showing the disk discovery error");
            Check(diskView.Visibility == Visibility.Visible && drives.Children.Count == 0,
                "Refresh with no devices must return from RAM and show the disk discovery error.");
            backend.DiscoveryError = null;
            backend.NoDisks = false;
            Discover();
            Check(drives.Children.Count == backend.Disks.Length && Text("PhysicalTitle") == backend.Disks[0].DisplayNumber,
                "Discovery must show only reported physical drives and select the first available one.");
            CheckCalls(0);
            Console.WriteLine("PASS  Startup, empty discovery, errors and refresh show only Windows-reported physical drives.");
            SelectDisk(1);
            PhysicalDisk disk = backend.Disks[1];
            var picker = Find<ComboBox>("SectorCheckModePicker");
            const SectorCheckMode verify = SectorCheckMode.Verify;
            window.ShowProcessAccess(0, false);
            Check(picker.SelectedIndex == 0 && picker.Items.Count == 2, "Device verification must be selected on launch.");
            foreach (int tokenError in new[] { 0, 5 })
            {
                window.ShowProcessAccess(tokenError, tokenError != 0);
                Check(!Find<ComboBoxItem>("RawReadMethod").IsEnabled, "Raw reads should require confirmed administrator access.");
                picker.SelectedIndex = 1;
                Check(picker.SelectedIndex == 0 && backend.Calls == 0 && backend.RangeCalls == 0,
                    "A forced raw selection with standard or unknown access should leave verification selected.");
            }
            window.ShowProcessAccess(0, false);
            ChooseScale("1 MiB");

            Jump("5");
            Read(disk, 5, 0, true, true, verify);
            AssertState("Verified");
            SectorProbe firstResult = disk.Map.Get(5);
            Check(firstResult.Status == SectorProbeStatus.Verified && firstResult.OperationAttempted && !firstResult.ReadAttempted &&
                  Text("ProbeResult").Contains("Verified by device"),
                "A successful device check was presented as a raw read.");
            Jump("6");
            Read(disk, 6, 5, false, false, verify);
            AssertState("Restricted");
            Jump("7");
            Read(disk, 7, 50, true, false, verify);
            AssertState("Unsupported");
            Jump("8");
            Read(disk, 8, 23, true, true, verify);
            AssertState("Verify failed");
            CheckCalls(4);

            long first = SecondSectorCount - 5;
            Jump((SecondSectorCount - 1).ToString());
            var ok = SectorProbe.FromNative(0, 1, verify);
            var failed = SectorProbe.FromNative(23, 1, verify);
            backend.ExpectRange(disk, first, 5, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(first, 4, ok);
                emit(first + 4, 1, failed);
                return ok;
            }, mode: verify);
            KeyPress(Key.Enter, true);
            WaitForRange(1);
            AssertState("Verify failed");
            Check(disk.Map.Get(first).Status == SectorProbeStatus.Verified &&
                  disk.Map.Get(first - 1).Status == SectorProbeStatus.Unknown,
                "Range verification stamped the wrong sectors in a clipped tail.");
            Jump("4096");
            backend.ExpectRange(disk, 4096, 2048, delegate { return SectorProbe.FromNative(50, 1, verify); }, mode: verify);
            KeyPress(Key.Enter, true);
            WaitForRange(2);
            AssertState("Unknown");
            Check(Text("RangeStatus").Contains("50"), "A rejected verification range must report the device error.");

            Jump(VolumeFirstLba.ToString());
            Click("ClusterModeButton");
            WaitFor(() => Find<ComboBox>("ClusterVolumePicker").Items.Count == 4 && Resolution.SelectedIndex == 2,
                "Cluster layout for device checks");
            Check(picker.SelectedIndex == 0, "Opening the cluster map changed the check mode.");
            KeyPress(Key.Enter);
            grid.SelectedIndex = 2;
            Read(disk, VolumeFirstLba + 2, 0, true, true, verify);
            Click("ZoomCoarser");
            AssertState("Mixed results");
            KeyPress(Key.Enter);
            backend.ExpectRange(disk, VolumeFirstLba, SectorsPerCluster, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(VolumeFirstLba, SectorsPerCluster, ok);
                return ok;
            }, mode: verify);
            KeyPress(Key.Enter, true);
            WaitForRange(3);
            Click("ZoomCoarser");
            AssertState("Verified");
            Check(disk.Map.Get(VolumeFirstLba + SectorsPerCluster).Status == SectorProbeStatus.Unknown,
                "Verifying one cluster marked a neighboring cluster.");

            Click("SectorModeButton");
            Jump((VolumeFirstLba + 2).ToString());
            AssertState("Verified");
            window.ShowProcessAccess(0, true);
            Check(Find<ComboBoxItem>("RawReadMethod").IsEnabled, "Administrator access should enable raw read.");
            picker.SelectedIndex = 1;
            CheckCalls(5);
            Check(backend.RangeCalls == 3, "Changing operation triggered I/O.");
            Read(disk, VolumeFirstLba + 2, 0, true, false);
            AssertState("Readable");
            picker.SelectedIndex = 0;
            AssertState("Readable");
            Check(disk.Map.Get(VolumeFirstLba + 2).Mode == SectorCheckMode.Read && backend.Calls == 6,
                "Choosing verification reinterpreted a recorded raw read.");
            var held = backend.Expect(disk.Number, VolumeFirstLba + 2, 0, true, true, verify);
            Click("ProbeButton");
            WaitFor(() => held.Entered.IsSet, "Pending verify operation");
            try { picker.SelectedIndex = 1; }
            finally { held.Hold.Set(); }
            WaitFor(() => Find<Button>("ProbeButton").IsEnabled && disk.Map.Get(VolumeFirstLba + 2).Status == SectorProbeStatus.Verified,
                "Verify result after the mode changed");
            AssertState("Verified");
            Check(Text("ProbeResult").Contains("Verified by device"), "A mode change relabeled an in-flight verify as a raw read.");
            CheckCalls(7);
            window.ShowProcessAccess(0, false);
            Check(picker.SelectedIndex == 0 && !Find<ComboBoxItem>("RawReadMethod").IsEnabled,
                "Losing administrator access should clear an existing raw selection.");
            Console.WriteLine("PASS  Standard and unknown access block raw reads. Single sectors and ranges can still be verified, and administrator access enables the raw method.");
        }

        private void CheckMacroEndpoints(int first, int last)
        {
            var slider = (BlockIntervalSlider)Find<Border>("MacroIntervalHost").Child;
            int firstText = int.Parse(Find<TextBox>("MacroFirst").Text, NumberStyles.AllowThousands);
            int lastText = int.Parse(Find<TextBox>("MacroLast").Text, NumberStyles.AllowThousands);
            Check(firstText == first && lastText == last && slider.First == first && slider.Last == last,
                "Block fields or slider do not show the expected interval " + first + " through " + last);
        }

        private void CheckMacroReads()
        {
            Discover();
            SelectDisk(0);
            PhysicalDisk large = backend.Disks[0], small = backend.Disks[1];
            SectorPage largeOverview = large.Map.FixedPageAt(0, large.SectorBytes, SectorView.WholeDrive);
            SectorPage smallOverview = small.Map.FixedPageAt(0, small.SectorBytes, SectorView.WholeDrive);
            int rangeCalls = backend.RangeCalls, singles = backend.Calls;
            var ok = SectorProbe.FromWin32(0, true);
            Check(Resolution.SelectedIndex == 0, "Selecting a physical drive must open the whole-drive view.");
            Check(layout.FindName("QueueDepthPicker") == null, "The range controls should have no queue-depth picker.");
            CheckMacroEndpoints(1, largeOverview.CellCount);
            backend.ExpectRange(large, 0, SectorCount, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(0, SectorCount, ok);
                return ok;
            });
            KeyPress(Key.Enter, true);
            WaitForRange(++rangeCalls);
            Check(large.Map.CachedCount == SectorCount && large.Map.Get(FinalLba).Status == SectorProbeStatus.Readable,
                "Default 1–end interval omitted the final sector or truncated the count.");

            var firstBox = Find<TextBox>("MacroFirst");
            var lastBox = Find<TextBox>("MacroLast");
            // This disk has more 512-MiB windows than the grid has tiles.
            SectorRange group = largeOverview.GetCell(1);
            Check(group.SectorCount > (512L * 1024 * 1024) / large.SectorBytes,
                "Fixture should group multiple 512-MiB windows at whole-drive scale.");
            firstBox.Text = lastBox.Text = "2";
            CheckMacroEndpoints(2, 2);
            Check(Text("MacroSelectionText").Contains("LBA " + group.FirstLba.ToString("N0") + " – " + group.LastLba.ToString("N0")),
                "The selected grouped block does not display its actual LBA bounds.");
            backend.ExpectRange(large, group.FirstLba, group.SectorCount, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(group.FirstLba, group.SectorCount, ok);
                return ok;
            });
            Click("RangeReadButton");
            WaitForRange(++rangeCalls);

            SelectDisk(1);
            int lastBlock = smallOverview.CellCount;
            CheckMacroEndpoints(1, lastBlock);
            var slider = (BlockIntervalSlider)Find<Border>("MacroIntervalHost").Child;
            var right = new KeyEventArgs(plainKeyboard, inputSource, 0, Key.Right) { RoutedEvent = Keyboard.KeyDownEvent };
            slider.RaiseEvent(right);
            Check(right.Handled, "Block interval slider ignored its arrow key.");
            CheckMacroEndpoints(2, lastBlock);
            foreach (string invalid in new[] { "", "0", (lastBlock + 1).ToString(), "X" })
            {
                firstBox.Text = invalid;
                Check(!Find<Button>("RangeReadButton").IsEnabled, "Invalid first block left the range action enabled: " + invalid);
                KeyPress(Key.Enter, true);
            }
            firstBox.Text = "2";
            lastBox.Text = "1";
            Check(!Find<Button>("RangeReadButton").IsEnabled, "Reversed block interval left the range action enabled.");
            KeyPress(Key.Enter, true);
            lastBox.Text = lastBlock.ToString();
            ChooseScale("1 MiB");
            ChooseScale("Whole drive");
            CheckMacroEndpoints(2, lastBlock);
            SelectDisk(0);
            CheckMacroEndpoints(2, 2);
            SelectDisk(1);
            CheckMacroEndpoints(2, lastBlock);
            Check(backend.RangeCalls == rangeCalls && backend.Calls == singles,
                "Editing a block interval or passing Ctrl+Enter an invalid interval caused I/O.");

            long start = smallOverview.GetCell(1).FirstLba;
            long count = smallOverview.GetCell(lastBlock - 1).LastLba - start + 1;
            Check(count == 2 * SectorsPerHalfGiB + 5, "Fixture should end in a clipped macro block.");
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                backend.ExpectRange(small, start, count, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                    entered.Set();
                    if (!release.Wait(5000)) throw new TimeoutException("Held macro read did not resume.");
                    emit(start, count, ok);
                    return ok;
                });
                KeyPress(Key.Enter, true);
                WaitFor(delegate { return entered.IsSet; }, "Start block 2–end read");
                try
                {
                    Find<ComboBox>("SectorCheckModePicker").SelectedIndex = 0;
                    firstBox.Text = lastBox.Text = "1";
                    CheckMacroEndpoints(1, 1);
                    Check(Text("RangeStatus").Contains("LBA " + start.ToString("N0") + " – " + (start + count - 1).ToString("N0")),
                        "Progress switched to the newly edited interval before the original read finished.");
                    KeyPress(Key.Enter, true);
                }
                finally { release.Set(); }
                WaitForRange(++rangeCalls);
            }
            Check(small.Map.CachedCount == count && small.Map.Get(start - 1).Status == SectorProbeStatus.Unknown &&
                small.Map.Get(SecondSectorCount - 1).Status == SectorProbeStatus.Readable &&
                small.Map.Get(SecondSectorCount - 1).Mode == SectorCheckMode.Read,
                "Editing the interval or operation changed the in-flight range's bounds or results.");
            Find<ComboBox>("SectorCheckModePicker").SelectedIndex = 1;
            Click("MacroFull");
            CheckMacroEndpoints(1, lastBlock);
            firstBox.Text = lastBlock.ToString();
            SectorRange tail = smallOverview.GetCell(lastBlock - 1);
            backend.ExpectRange(small, tail.FirstLba, 5, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(tail.FirstLba, 5, ok);
                return ok;
            });
            Click("RangeReadButton");
            WaitForRange(++rangeCalls);
            Check(backend.Calls == singles, "A macro range read also dispatched a single-sector probe.");
            Console.WriteLine("PASS  Whole-drive reads default to blocks 1–end. Adjusted, single, grouped and clipped block intervals read their exact sectors. Edits preserve in-flight bounds and issue no I/O.");
            Jump("147");
            Read(small, 147, 0, true, true);
            CheckCalls(singles + 1);
            Check(backend.RangeCalls == rangeCalls, "Enter on one sector dispatched a range read.");
        }

        private void CheckBulkReads()
        {
            CheckMacroReads();
            Discover();
            SelectDisk(0);
            PhysicalDisk first = backend.Disks[0];
            PhysicalDisk second = backend.Disks[1];
            var ok = SectorProbe.FromWin32(0, true);
            var crc = SectorProbe.FromWin32(23, true);
            var cancelled = SectorProbe.FromWin32(995, false);
            int singleReads = backend.Calls;
            int rangeCalls = backend.RangeCalls;

            Jump("147");
            backend.ExpectRange(first, 0, 256, delegate { return SectorProbe.FromWin32(5, false); });
            KeyPress(Key.Enter, true);
            WaitForRange(++rangeCalls);
            Check(first.Map.CachedCount == 0 && first.Map.Get(147).Status == SectorProbeStatus.Unknown, "Range denied before I/O colored untested sectors.");
            Check(Text("RangeStatus").Contains("Win32 5"), "Range-level error omitted the Windows access-denied code.");

            SelectDisk(1);
            Jump("2049");
            backend.ExpectRange(second, 2048, 2048, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(2048, 300, ok);
                emit(2348, 1, crc);
                emit(2349, 1747, ok);
                return ok;
            });
            KeyPress(Key.Enter, true);
            WaitForRange(++rangeCalls);
            Check(second.Map.CachedCount == 2048 && second.Map.Get(2348).ErrorCode == 23, "Fine range lost its localized read error.");
            Check(second.Map.Get(2047).Status == SectorProbeStatus.Unknown && second.Map.Get(4096).Status == SectorProbeStatus.Unknown,
                "Fine range colored neighboring unknown sectors.");
            Check(second.Map.Get(2048).Status == SectorProbeStatus.Readable && second.Map.Get(4095).Status == SectorProbeStatus.Readable,
                "Fine range omitted a verified endpoint.");
            CheckAnchor(2049);
            AssertState("Readable");
            Check(Text("RangeStatus").Contains("1 unreadable"), "The completed range summary omitted the isolated unreadable sector.");
            Check(backend.Calls == singleReads, "Ctrl+Enter also triggered a default sector read.");

            Read(second, 2049, 23, true, false);
            singleReads++;
            backend.ExpectRange(second, 2048, 2048, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(2048, 2048, ok);
                return ok;
            });
            Click("RangeReadButton");
            WaitForRange(++rangeCalls);
            AssertState("Readable");
            Check(second.Map.CachedCount == 2048 && Text("ProbeResult").Contains("Readable"), "Overlapping reread retained a stale sector result or counted it twice.");

            Jump("1100000");
            ChooseScale("512 MiB");
            backend.ExpectRange(second, SectorsPerHalfGiB, SectorsPerHalfGiB, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(SectorsPerHalfGiB, SectorsPerHalfGiB, ok);
                return ok;
            });
            KeyPress(Key.Enter, true);
            WaitForRange(++rangeCalls);
            Check(second.Map.CachedCount == SectorsPerHalfGiB + 2048, "Middle range omitted part of its million-sector page.");
            Check(second.Map.Get(SectorsPerHalfGiB - 1).Status == SectorProbeStatus.Unknown &&
                second.Map.Get(2 * SectorsPerHalfGiB).Status == SectorProbeStatus.Unknown, "512-MiB operation crossed a view boundary.");
            Check(Find<Button>("ZoomFiner").IsEnabled, "Ctrl+Enter drilled into the middle view.");
            CheckAnchor(1100000);
            AssertState("Readable");
            Jump((SecondSectorCount - 1).ToString());
            ChooseScale("512 MiB");
            backend.ExpectRange(second, SecondSectorCount - 5, 5, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(SecondSectorCount - 5, 5, ok);
                return ok;
            });
            Click("RangeReadButton");
            WaitForRange(++rangeCalls);
            Check(second.Map.Get(SecondSectorCount - 1).Status == SectorProbeStatus.Readable, "Clipped read omitted the last sector.");
            Console.WriteLine("PASS  Real routed Ctrl+Enter requests exactly the visible 1-MiB or 512-MiB range, including clipped tails. Denial preserves unknown state and localized errors stay local.");

            Jump("4097");
            using (var prefixSent = new ManualResetEventSlim(false))
            {
                backend.ExpectRange(second, 4096, 2048, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                    emit(4096, 32, ok);
                    prefixSent.Set();
                    if (!token.WaitHandle.WaitOne(5000)) throw new TimeoutException("The range cancellation never arrived.");
                    return cancelled;
                });
                Click("RangeReadButton");
                WaitFor(delegate { return prefixSent.IsSet; }, "Held range prefix");
                WaitFor(delegate { return Text("RangeStatus").Contains("32 of 2,048"); }, "Partial range progress");
                KeyPress(Key.Enter, true);
                KeyPress(Key.Enter);
                Check(!Find<Button>("RangeReadButton").IsEnabled && !Find<Button>("ProbeButton").IsEnabled, "Concurrent reads enabled during a range.");
                SelectDisk(0);
                Jump("4097");
                AssertState("Unknown");
                SelectDisk(1);
                Click("CancelRangeButton");
                WaitForRange(++rangeCalls);
            }
            Check(second.Map.Get(4127).Status == SectorProbeStatus.Readable && second.Map.Get(4128).Status == SectorProbeStatus.Unknown,
                "Cancellation did not preserve exactly the confirmed prefix.");
            Check(Text("RangeStatus").Contains("Cancelled"), "The partial operation did not report cancellation.");
            Check(first.Map.Get(4097).Status == SectorProbeStatus.Unknown && backend.Calls == singleReads, "Range contaminated another disk or triggered another read.");
            Console.WriteLine("PASS  Cancellation retains verified sectors, suppresses overlapping single/range requests and isolates results by disk.");

            Jump("8192");
            using (var waiting = new ManualResetEventSlim(false))
            {
                backend.ExpectRange(second, 8192, 2048, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                    waiting.Set();
                    if (!token.WaitHandle.WaitOne(5000)) throw new TimeoutException("Rediscovery failed to cancel the pending range.");
                    emit(8192, 1, ok);
                    return cancelled;
                });
                Click("RangeReadButton");
                WaitFor(delegate { return waiting.IsSet; }, "Start range before rediscovery");
                Discover();
                SelectDisk(1);
                WaitForRange(++rangeCalls);
            }
            second = backend.Disks[1];
            Check(second.Map.CachedCount == 0 && second.Map.Get(8192).Status == SectorProbeStatus.Unknown,
                "Late callback escaped into the rediscovered disk map.");
            Jump("8192");
            backend.ExpectRange(second, 8192, 2048, delegate(CancellationToken token, Action<long,long,SectorProbe> emit) {
                emit(8192, 64, ok);
                return SectorProbe.FromWin32(1110, false);
            });
            Click("RangeReadButton");
            WaitFor(delegate { return second.Map == null; }, "Media change during a range");
            Check(Find<FrameworkElement>("SectorWorkspace").Visibility != Visibility.Visible, "Bulk media-change left a stale map available.");
            Check(backend.RangeCalls == ++rangeCalls && backend.Calls == singleReads, "Unexpected single or range dispatch.");
            Console.WriteLine("PASS  Refresh cancels an in-flight range and ignores late results. A media change invalidates earlier results from that device.");
        }

        private void CheckClusterViews(string previewPath)
        {
            Discover();
            SelectDisk(1);
            PhysicalDisk disk = backend.Disks[1];
            int singles = backend.Calls, ranges = backend.RangeCalls;
            var volumes = Find<ComboBox>("ClusterVolumePicker");
            Jump((VolumeFirstLba + 5).ToString());
            Click("ClusterModeButton");
            WaitFor(delegate { return volumes.Items.Count == 4 && Resolution.SelectedIndex == 2; }, "Cluster volume discovery");

            CheckTile(VolumeFirstLba, VolumeFirstLba + SectorsPerCluster - 1);
            Resolution.SelectedIndex = 1;
            grid.SelectedIndex = 1;
            CheckTile(VolumeFirstLba + 2048L * SectorsPerCluster, VolumeFirstLba + 4096L * SectorsPerCluster - 1);
            KeyPress(Key.Enter);
            Check(Resolution.SelectedIndex == 2, "A cluster group did not open its individual clusters.");
            Jump("0");
            KeyPress(Key.Right);
            long secondCluster = VolumeFirstLba + SectorsPerCluster;
            CheckTile(secondCluster, secondCluster + SectorsPerCluster - 1);
            KeyPress(Key.Enter);
            Check(Resolution.SelectedIndex == 3, "Enter did not open the selected cluster.");
            CheckTile(secondCluster, secondCluster);
            grid.SelectedIndex = int.MaxValue;
            Check(grid.SelectedIndex == SectorsPerCluster - 1, "A cluster exposed the wrong number of sector tiles.");
            CheckTile(secondCluster + SectorsPerCluster - 1, secondCluster + SectorsPerCluster - 1);
            grid.SelectedIndex = 3;
            CheckCalls(singles);
            Check(backend.RangeCalls == ranges, "Drilling into a cluster issued a range read.");
            Read(disk, secondCluster + 3, 0, true, true);
            if (previewPath != null)
            {
                WaitFor(delegate { return Text("SelectedClusterFile").EndsWith("$MFT") && !Text("OwnershipNotice").Contains("Looking up"); },
                    "MFT overlay preview");
                SavePreview(previewPath);
            }
            Click("ZoomCoarser");
            AssertState("Mixed results");

            Jump("0");
            var fixtureSize = new Size(1180, 780);
            layout.Measure(fixtureSize);
            layout.Arrange(new Rect(fixtureSize));
            layout.UpdateLayout();
            MouseClick(1);
            MouseClick(2);
            Check(Resolution.SelectedIndex == 3, "Double-click did not open the cluster.");
            CheckTile(VolumeFirstLba, VolumeFirstLba);
            CheckCalls(singles + 1);
            Check(backend.RangeCalls == ranges, "Opening cluster zero issued a range read.");

            long lastCluster = VolumeFirstLba + (VolumeClusters - 1L) * SectorsPerCluster;
            Jump((VolumeClusters - 1).ToString());
            CheckTile(lastCluster, lastCluster + SectorsPerCluster - 1);
            Check(!Find<Button>("PageForward").IsEnabled, "Cluster overview pages escaped the volume.");
            long tailPage = VolumeFirstLba + 4096L * SectorsPerCluster;
            backend.ExpectRange(disk, tailPage, 5 * SectorsPerCluster, delegate { return SectorProbe.FromWin32(5, false); });
            KeyPress(Key.Enter, true);
            WaitForRange(++ranges);
            Jump(VolumeClusters.ToString());
            Check(Find<TextBlock>("JumpError").Visibility == Visibility.Visible, "Accepted a cluster number past the volume boundary.");
            CheckTile(lastCluster, lastCluster + SectorsPerCluster - 1);
            KeyPress(Key.Enter);
            KeyPress(Key.End);
            KeyPress(Key.Right);
            long lastSector = lastCluster + SectorsPerCluster - 1;
            CheckTile(lastSector, lastSector);
            var ok = SectorProbe.FromWin32(0, true);
            backend.ExpectRange(disk, lastCluster, SectorsPerCluster, delegate(CancellationToken token, Action<long,long,SectorProbe> record) {
                record(lastCluster, SectorsPerCluster, ok);
                return ok;
            });
            KeyPress(Key.Enter, true);
            WaitForRange(++ranges);
            Check(disk.Map.Get(lastCluster - 1).Status == SectorProbeStatus.Unknown &&
                disk.Map.Get(lastSector + 1).Status == SectorProbeStatus.Unknown, "Cluster read crossed a physical boundary.");
            Click("SectorModeButton");
            Check(Resolution.Items.Count == 3 && Resolution.SelectedIndex == 2, "Switching back lost the original sector-map scale.");
            CheckAnchor(VolumeFirstLba + 5);
            Jump(lastSector.ToString());
            AssertState("Readable");
            Jump((secondCluster + 3).ToString());
            AssertState("Readable");
            Console.WriteLine("PASS  Cluster tiles honor the partition offset. Enter and double-click open their sectors, single reads update shared sector results, and the last cluster is read without touching adjacent LBAs.");

            Click("ClusterModeButton");
            WaitFor(delegate { return volumes.Items.Count == 4 && Resolution.Items.Count == 4; }, "Return to cluster view");
            volumes.SelectedIndex = 1;
            Resolution.SelectedIndex = 2;
            Jump("16");
            CheckTile(SecondVolumeLba + 64, SecondVolumeLba + 67);
            Resolution.SelectedIndex = 0;
            backend.ExpectRange(disk, SecondVolumeLba, 68, delegate(CancellationToken token, Action<long,long,SectorProbe> record) {
                record(SecondVolumeLba, 68, ok);
                return ok;
            });
            Click("RangeReadButton");
            WaitForRange(++ranges);
            Check(disk.Map.Get(SecondVolumeLba - 1).Status == SectorProbeStatus.Unknown &&
                disk.Map.Get(SecondVolumeLba + 68).Status == SectorProbeStatus.Unknown, "Whole-volume read crossed the chosen volume's extent.");

            volumes.SelectedIndex = 3;
            Jump("1");
            CheckTile(196609, 196609);
            KeyPress(Key.Enter);
            Check(Resolution.SelectedIndex == 3 && grid.SelectedIndex == 0, "A one-sector cluster could not be opened.");
            Resolution.SelectedIndex = 0;
            Find<TextBox>("MacroFirst").Text = "2";
            Find<TextBox>("MacroLast").Text = "2";
            CheckMacroEndpoints(2, 2);
            backend.ExpectRange(disk, 196608 + 1048576, 1048576, delegate { return SectorProbe.FromWin32(5, false); });
            KeyPress(Key.Enter, true);
            WaitForRange(++ranges);

            volumes.SelectedIndex = 2;
            Jump("0");
            KeyPress(Key.Enter);
            KeyPress(Key.End);
            CheckTile(131072 + 2047, 131072 + 2047);
            Click("PageForward");
            KeyPress(Key.Home);
            CheckTile(131072 + 2048, 131072 + 2048);
            KeyPress(Key.End);
            CheckTile(131072 + 4095, 131072 + 4095);

            backend.VolumeCurrent = false;
            try
            {
                KeyPress(Key.Enter, true);
                WaitFor(delegate { return Text("ClusterNotice").StartsWith("The volume layout", StringComparison.Ordinal); }, "Changed cluster volume layout");
                Check(backend.RangeCalls == ranges, "A changed volume mapping allowed a stale physical read.");
            }
            finally { backend.VolumeCurrent = true; }
            SelectDisk(0);
            if (Find<Button>("ClusterModeButton").IsEnabled) Click("ClusterModeButton");
            WaitFor(delegate { return volumes.Items.Count == 0 && Text("ClusterNotice").StartsWith("No ", StringComparison.Ordinal); }, "No mapped cluster volumes");
            Check(Find<FrameworkElement>("ClusterMapContent").Visibility == Visibility.Collapsed &&
                Find<FrameworkElement>("PhysicalInspector").Visibility == Visibility.Collapsed,
                "A disk without a supported volume still offered cluster data or reads.");
            CheckCalls(singles + 1);
            Check(backend.RangeCalls == ranges, "Changing volumes or modes triggered a read.");
            Click("SectorModeButton");
            Jump("0");
            CheckTile(0, 0);
            Console.WriteLine("PASS  Volume selection switches cluster size and origin. Whole-volume reads use the selected extent, and disks with no mapped volumes retain access to the sector view.");
        }

        private void CheckFileOwnership()
        {
            Discover();
            SelectDisk(1);
            int singles = backend.Calls, ranges = backend.RangeCalls;
            Click("ClusterModeButton");
            WaitFor(delegate { return Text("SelectedClusterFile") == "Free cluster"; }, "Cluster owner metadata");
            var expander = Find<Expander>("ClusterFileExpander");
            var list = Find<ListBox>("ClusterFileList");
            expander.IsExpanded = true;
            Check(list.Items.Count == 2048 && list.Items[3].ToString().Contains(@"C:\docs\plan.txt"),
                "The cluster list did not name each cluster on this page.");
            list.SelectedIndex = 3;
            Check(grid.SelectedIndex == 3 && Text("SelectedClusterFile").Contains(@"C:\docs\plan.txt") &&
                Text("SelectedClusterFile").Contains(@"C:\docs\data:notes"), "List selection lost a path or named stream.");
            AssertState("Unknown");
            for (int i = 0; i <= 8; ++i)
            {
                grid.SelectedIndex = i;
                bool mft = i == 1 || i == 2 || i == 7 || i == 8;
                Check(AutomationProperties.GetName(grid).Contains("$MFT ·") == mft, "Incorrect MFT marking at cluster " + i);
                Check(list.SelectedIndex == i, "Grid selection and ownership list diverged.");
            }
            grid.SelectedIndex = 4;
            Check(Text("SelectedClusterFile") == "Ownership restricted", "A denied owner lookup lost its status.");
            grid.SelectedIndex = 5;
            Check(Text("SelectedClusterFile").StartsWith("Allocated"), "An allocated cluster without a path appeared free.");
            grid.SelectedIndex = 6;
            Check(Text("SelectedClusterFile").EndsWith("$MFTMirr"), "The MFT mirror lost its own name.");
            var indexButton = Find<Button>("AccessibleIndexButton");
            Check(indexButton.Visibility == Visibility.Visible, "A restricted page offered no accessible file index.");
            grid.SelectedIndex = 4;
            Click(indexButton);
            WaitFor(delegate { return Text("SelectedClusterFile") == @"C:\indexed.bin"; }, "Accessible owner at a restricted LCN");
            grid.SelectedIndex = 0;
            Check(Text("SelectedClusterFile") == "Free cluster", "A stale index overrode a free bitmap bit.");
            grid.SelectedIndex = 3;
            Check(Text("SelectedClusterFile").Contains(@"C:\docs\plan.txt"), "A stale index overrode an NTFS stream name.");
            grid.SelectedIndex = 9;
            Check(Text("SelectedClusterFile") == "Owner unavailable", "An absent index entry implied a free cluster.");
            expander.IsExpanded = false;
            Check(list.ItemsSource == null, "The closed list retained its rows.");
            Resolution.SelectedIndex = 1;
            grid.SelectedIndex = 0;
            Check(AutomationProperties.GetName(grid).Contains("Includes $MFT") && Text("SelectedClusterFile").Contains("Includes $MFT"),
                "A group failed to indicate that it contains MFT clusters.");
            grid.SelectedIndex = 1;
            Check(!AutomationProperties.GetName(grid).Contains("$MFT"), "A grouped tile inherited another group's MFT marker.");
            Click("MftJumpButton");
            Check(Resolution.SelectedIndex == 2 && grid.SelectedIndex == 1 && Text("SelectedClusterFile") == @"C:\$MFT",
                "Jump to MFT failed to select its first confirmed cluster.");
            KeyPress(Key.Enter);
            KeyPress(Key.End);
            Check(Resolution.SelectedIndex == 3 && AutomationProperties.GetName(grid).Contains("$MFT ·") &&
                Text("SelectedClusterFile").EndsWith("$MFT"), "Individual sectors lost their parent cluster's association.");

            var volumes = Find<ComboBox>("ClusterVolumePicker");
            using (var hold = new ManualResetEventSlim(false))
            {
                backend.HoldOwners = hold;
                try
                {
                    Jump("2049");
                    WaitFor(delegate { return backend.OwnerLookupStarted.IsSet; }, "Held ownership page started");
                    volumes.SelectedIndex = 1;
                }
                finally { hold.Set(); backend.HoldOwners = null; }
                WaitFor(delegate { return Text("SelectedClusterFile") == @"D:\second-volume.bin"; }, "New volume owners after a stale reply");
                Check(Text("OwnershipNotice").Contains("starting cluster"), "Partial MFT extent coverage was not identified.");
            }
            volumes.SelectedIndex = 3;
            Check(Find<FrameworkElement>("MftLegend").Visibility == Visibility.Collapsed, "FAT32 showed an NTFS MFT legend.");
            Check(indexButton.Visibility == Visibility.Visible, "FAT32 did not offer accessible file names.");
            Click(indexButton);
            WaitFor(delegate { return Text("SelectedClusterFile") == @"F:\indexed.bin"; }, "FAT32 extent index");
            using (var hold = new ManualResetEventSlim(false))
            {
                backend.HoldIndex = hold;
                try
                {
                    Click(indexButton);
                    WaitFor(delegate { return backend.IndexStarted.IsSet; }, "Refreshing the FAT32 index");
                    Click(indexButton);
                    WaitFor(delegate { return backend.IndexCancelled.IsSet; }, "Cancel indexing button");
                    volumes.SelectedIndex = 0;
                }
                finally { hold.Set(); backend.HoldIndex = null; }
                WaitFor(delegate { return Text("SelectedClusterFile") == "Free cluster"; }, "Return to the original volume");
            }
            Click("SectorModeButton");
            Check(Find<FrameworkElement>("ClusterFilePanel").Visibility == Visibility.Collapsed &&
                expander.Visibility == Visibility.Collapsed, "Sector view retained the filesystem ownership overlay.");
            CheckCalls(singles);
            Check(backend.RangeCalls == ranges, "Ownership browsing triggered raw range reads.");
            Console.WriteLine("PASS  Fragmented MFT marks, named streams, free and restricted states, list selection, grouped tiles, sector drill-down and late volume responses all preserve physical read status.");
            Console.WriteLine("PASS  Accessible file indexes fill missing NTFS and FAT32 names, preserve native file and free-space results, and cancel without transferring results between volumes.");
        }

        private void CheckExecutableTracking()
        {
            Discover();
            SelectDisk(0);
            Check(Find<Border>("FileTrackingPanel").Visibility == Visibility.Visible && Find<Button>("TrackPathButton").IsEnabled,
                "The file and folder picker must be available on the physical drive screen.");
            int singles = backend.Calls, ranges = backend.RangeCalls;
            var disk = backend.Disks[1];
            var volume = backend.EnumerateVolumes(disk)[0];
            const int firstCluster = 1301, lastCluster = 4098;
            long first = volume.LbaAt(firstCluster), last = volume.LbaAt(lastCluster);
            var clusters = new[] { new FileMapRun(firstCluster, 1), new FileMapRun(lastCluster, 1) };
            var data = new[] { new FileMapRun(first, 8), new FileMapRun(last, 2) };
            backend.TrackedSnapshot = new TrackedFileMap(volume, disk.Number, disk.Length, disk.SectorBytes, 9 * 512 + 1, clusters, data, 0, 0);
            PickMapTarget(new TrackingSelection(@"C:\fixture\fragmented.exe", false));
            WaitFor(delegate { return Resolution.Items.Count == 4 && Resolution.SelectedIndex == 0 && grid.IsFileMarked(grid.SelectedIndex); },
                "The file's whole-volume overview");
            Check(Text("TrackedFileName") == "fragmented.exe", "The tracker lost the executable name.");
            KeyPress(Key.Enter);
            Check(Resolution.SelectedIndex == 1 && grid.IsFileMarked(0) && !grid.IsFileMarked(1) && grid.IsFileMarked(2),
                "The cluster groups did not distinguish both fragments and the gap between them.");
            grid.SelectedIndex = 2;
            KeyPress(Key.Enter);
            Check(Resolution.SelectedIndex == 2 && grid.SelectedIndex == 2 && grid.IsFileMarked(2) &&
                !grid.IsFileMarked(1) && !grid.IsFileMarked(3), "Opening a marked group did not locate its inner cluster.");
            CheckTile(last, last + 7);
            KeyPress(Key.Enter);
            Check(Resolution.SelectedIndex == 3, "Opening the tracked cluster did not show its sectors.");
            for (int i = 0; i < SectorsPerCluster; i++)
                Check(grid.IsFileMarked(i) == (i < 2), "Final cluster slack or partial final sector was marked incorrectly.");
            Check(AutomationProperties.GetName(grid).Contains("fragmented.exe"), "Tracked sectors need an accessible label.");
            AssertState("Unknown");
            var bounds = new Size(1000, 720);
            layout.Measure(bounds);
            layout.Arrange(new Rect(bounds));
            layout.UpdateLayout();
            var colors = Find<ComboBox>("TrackColorPicker");
            Check(colors.Items.Count == 3 && colors.SelectedIndex == 0 &&
                colors.Items.Cast<ComboBoxItem>().Select(AutomationProperties.GetName)
                    .SequenceEqual(new[] { "Pink", "Orange", "Custom RGB" }),
                "Tracking should offer Pink, Orange and Custom RGB, with Pink initially selected.");
            var before = (Color)ColorConverter.ConvertFromString((string)((ComboBoxItem)colors.SelectedItem).Tag);
            colors.SelectedIndex = 1;
            layout.UpdateLayout();
            var after = (Color)ColorConverter.ConvertFromString((string)((ComboBoxItem)colors.SelectedItem).Tag);
            Check(HasGridColor(after), "The map did not render the newly selected file color.");
            Check(!HasGridColor(before) && backend.TrackingCalls == 1,
                "Changing the marker color retained the old color or re-queried the file.");
            var originalPicker = window.PickTrackingColor;
            Color custom = Color.FromRgb(0, 127, 255);
            Color another = Color.FromRgb(255, 0, 19);
            int dialogs = 0;
            try
            {
                window.PickTrackingColor = delegate { ++dialogs; return null; };
                colors.SelectedIndex = 2;
                Check(dialogs == 1 && colors.SelectedIndex == 1 && HasGridColor(after),
                    "Canceling a custom color should preserve the orange marker.");
                window.PickTrackingColor = delegate { ++dialogs; return custom; };
                colors.SelectedIndex = 2;
                Check(dialogs == 2 && colors.SelectedIndex == 2 && HasGridColor(custom) && !HasGridColor(after),
                    "An accepted RGB value should replace the preset on the actual map.");
                window.PickTrackingColor = delegate(Color current) {
                    Check(current == custom, "Editing should start at the current RGB value.");
                    ++dialogs;
                    return null;
                };
                Click("EditTrackColorButton");
                Check(dialogs == 3 && colors.SelectedIndex == 2 && HasGridColor(custom),
                    "Canceling an edit should retain the current custom marker.");
                window.PickTrackingColor = delegate { ++dialogs; return another; };
                Click("EditTrackColorButton");
                Check(dialogs == 4 && HasGridColor(another) && !HasGridColor(custom) && backend.TrackingCalls == 1,
                    "Editing the active custom color should repaint the existing file map without a new file query.");
            }
            finally { window.PickTrackingColor = originalPicker; }

            Click("TrackedFirstButton");
            Check(Resolution.SelectedIndex == 3 && grid.IsFileMarked(7), "First extent lost the sector zoom.");
            CheckTile(first, first);
            Click("TrackedNextButton");
            Check(Resolution.SelectedIndex == 3 && !grid.IsFileMarked(7), "Next extent lost the sector zoom or inherited stale marks.");
            CheckTile(last, last);
            Click("SectorModeButton");
            ChooseScale("1 MiB");
            Jump(last.ToString());
            int sector = grid.SelectedIndex;
            Check(grid.IsFileMarked(sector) && grid.IsFileMarked(sector + 1) && !grid.IsFileMarked(sector + 2),
                "The sector map did not mark the same valid file data as the cluster detail.");
            SelectDisk(0);
            ChooseScale("1 MiB");
            Jump(last.ToString());
            Check(!grid.IsFileMarked(grid.SelectedIndex), "A different physical disk inherited file marks at the same LBA.");
            SelectDisk(1);
            ChooseScale("1 MiB");
            Jump(last.ToString());
            Check(grid.IsFileMarked(grid.SelectedIndex), "Returning to the tracked disk lost its marks.");

            backend.TrackedSnapshot = new TrackedFileMap(volume, disk.Number, disk.Length, disk.SectorBytes, 9 * 512 + 1,
                clusters, new FileMapRun[0], 5, 0);
            Click("TrackedRefreshButton");
            WaitFor(delegate { return backend.TrackingCalls == 2 && Find<Button>("TrackedRefreshButton").IsEnabled; }, "Refreshing file allocation");
            Check(!grid.IsFileMarked(grid.SelectedIndex), "Unconfirmed sector detail retained a mark from the old snapshot.");
            Click("TrackedFirstButton");
            WaitFor(delegate { return Resolution.Items.Count == 4 && grid.IsFileMarked(grid.SelectedIndex); }, "Refresh retained allocated clusters");
            Click("TrackedClearButton");
            Check(!grid.IsFileMarked(grid.SelectedIndex) && !Find<Button>("TrackedFirstButton").IsEnabled && !Find<Button>("TrackedClearButton").IsEnabled,
                "Clearing tracking retained a mark or navigation action.");
            CheckCalls(singles);
            Check(backend.RangeCalls == ranges, "Tracking a file issued a range probe.");
            Console.WriteLine("PASS  Executable tracking follows fragmented clusters through every zoom, marks only valid sectors, and supports recoloring, refresh, extent navigation and clear without sector probes.");
        }

        private bool HasGridColor(Color color)
        {
            layout.UpdateLayout();
            var image = new RenderTargetBitmap((int)Math.Ceiling(grid.ActualWidth), (int)Math.Ceiling(grid.ActualHeight),
                96, 96, PixelFormats.Pbgra32);
            image.Render(grid);
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            for (int i = 0; i < pixels.Length; i += 4)
                if (pixels[i] == color.B && pixels[i + 1] == color.G && pixels[i + 2] == color.R && pixels[i + 3] == 255) return true;
            return false;
        }

        private void CheckMapBack()
        {
            Discover();
            SelectDisk(1);
            int singles = backend.Calls, ranges = backend.RangeCalls;
            var back = Find<Button>("MapBackButton");
            Check(!back.IsEnabled && Resolution.SelectedIndex == 0, "A fresh drive offered a previous map.");

            grid.SelectedIndex = 1;
            KeyPress(Key.Right);
            long overviewLba = Address("ProbeTitle");
            KeyPress(Key.Enter);
            Check(back.IsEnabled && Resolution.SelectedIndex == 1, "Opening a drive tile did not enable Back.");
            grid.SelectedIndex = 11;
            KeyPress(Key.Right);
            long middleLba = Address("ProbeTitle"), middleStart = Address("LiveFirst");
            Click("ZoomFiner");
            Check(Resolution.SelectedIndex == 2, "The finer-map button did not drill into the sector page.");
            Click("PageForward");
            grid.SelectedIndex = 27;
            long readLba = Address("ProbeTitle");
            Read(backend.Disks[1], readLba, 0, true, true);
            Check(EscapeFrom(Find<Button>("ProbeButton")), "Escape from the sector inspector did not return to the parent map.");
            Check(Resolution.SelectedIndex == 1 && Address("LiveFirst") == middleStart && grid.SelectedIndex == 11,
                "Escape lost the 512-MiB page or selected tile.");
            CheckAnchor(middleLba);
            Click(back);
            Check(Resolution.SelectedIndex == 0 && grid.SelectedIndex == 1 && !back.IsEnabled, "Back did not stop at the original overview.");
            CheckAnchor(overviewLba);
            EscapeFrom(grid);
            CheckAnchor(overviewLba);
            Check(backend.Disks[1].Map.Get(readLba).Status == SectorProbeStatus.Readable, "Back discarded a completed sector read.");

            Jump("4000");
            Click(back);
            Check(Resolution.SelectedIndex == 0 && !back.IsEnabled, "Back after an address jump did not restore the overview.");
            CheckAnchor(overviewLba);
            Click("ClusterModeButton");
            var volumes = Find<ComboBox>("ClusterVolumePicker");
            WaitFor(delegate { return volumes.Items.Count == 4 && Resolution.SelectedIndex == 2; }, "Cluster view for Back navigation");
            volumes.SelectedIndex = 0;
            Jump("2049");
            MouseClick(1);
            MouseClick(2);
            Check(Resolution.SelectedIndex == 3, "Double-click did not open the cluster on the second page.");
            KeyPress(Key.End);
            Click(back);
            Check(Resolution.SelectedIndex == 2 && grid.SelectedIndex == 0 && Text("ProbeTitle") == "Cluster 2,048",
                "Back lost the double-clicked cluster or its cluster page.");
            grid.SelectedIndex = 17;
            KeyPress(Key.Enter);
            KeyPress(Key.Right);
            Check(EscapeFrom(grid) && Resolution.SelectedIndex == 2 && grid.SelectedIndex == 17 && Text("ProbeTitle") == "Cluster 2,065",
                "Escape failed to return to the exact cluster opened by Enter.");
            WaitFor(delegate { return Find<Button>("MftJumpButton").IsEnabled; }, "MFT navigation enabled");
            Click("MftJumpButton");
            Check(Text("ProbeTitle") == "Cluster 1", "Go to MFT did not select the MFT start cluster.");
            Click(back);
            Check(grid.SelectedIndex == 17 && Text("ProbeTitle") == "Cluster 2,065", "Back after Go to MFT lost the original cluster.");

            KeyPress(Key.Enter);
            volumes.SelectedIndex = 1;
            Check(!back.IsEnabled, "Changing volume exposed history from a different filesystem.");
            KeyPress(Key.Enter);
            SelectDisk(0);
            Click("SectorModeButton");
            Check(!back.IsEnabled && Resolution.SelectedIndex == 0, "Changing drive exposed history from another device.");
            CheckCalls(singles + 1);
            Check(backend.RangeCalls == ranges, "Returning from a sector or cluster issued a range read.");
            Console.WriteLine("PASS  Back and Escape restore exact sector and cluster selections through nested zooms, double-clicks and jumps. They preserve read results and discard history across drives or volumes.");
        }

        private void CheckRamNavigation()
        {
            int singles = backend.Calls, ranges = backend.RangeCalls;
            Border host = Find<Border>("RamHost");
            var physicalView = Find<FrameworkElement>("PhysicalView");
            Click("RamButton");
            Check(host.Visibility == Visibility.Visible && host.Child is RamView &&
                  physicalView.Visibility == Visibility.Collapsed,
                  "RAM navigation failed to replace the disk map.");
            SelectDisk(0);
            Check(host.Visibility == Visibility.Collapsed && physicalView.Visibility == Visibility.Visible,
                  "The physical disk did not replace the RAM view.");
            CheckCalls(singles);
            Check(backend.RangeCalls == ranges, "Opening RAM issued a disk range read.");
            Console.WriteLine("PASS  Navigation between RAM and physical disks issues no disk probes.");
        }

        private void CheckRamPages()
        {
            var low = new RamRange(5, 2);
            var first = new RamRange(10, 256);
            var second = new RamRange(132170, 3);
            var fixtureRanges = new[] { low, first, second };
            const int selected = 14;
            const int innerCells = 8 * 32;
            long finalPfn = second.FirstPfn + second.PageCount - 1;
            int finalCells = (int)(finalPfn % innerCells) + 1;
            int calls = 0;
            var scanEntered = new ManualResetEventSlim();
            var releaseScan = new ManualResetEventSlim();
            int holdBatch = 0;
            Func<RamRange, long, int, RamPage[]> fixturePages = (range, pfn, count) =>
            {
                Interlocked.Increment(ref calls);
                Check(pfn >= range.FirstPfn && pfn + count <= range.FirstPfn + range.PageCount && count <= RamPageSource.MaxPages,
                    "RAM map asked for inaccessible frames.");
                if (Interlocked.Exchange(ref holdBatch, 0) == 1)
                {
                    scanEntered.Set();
                    if (!releaseScan.Wait(6000)) throw new TimeoutException("RAM test did not release an in-flight batch.");
                }
                return Enumerable.Range(0, count).Select(i => range == low
                    ? new RamPage(pfn + i, RamPageKind.Kernel, "Kernel stack", "Active", "Windows kernel", null)
                    : new RamPage(pfn + i, RamPageKind.Process, "Process private", "Active", "fixture.exe", 321)).ToArray();
            };
            var pane = new RamView(RamStatistics.CaptureSummary, () => fixtureRanges, fixturePages,
                (cache, ranges, stop, progress) => {
                    long completed = 0;
                    foreach (RamRange range in ranges) {
                        var batch = fixturePages(range, range.FirstPfn, (int)range.PageCount);
                        stop.ThrowIfCancellationRequested();
                        cache.RecordPages(batch);
                        completed += batch.Length;
                        progress(completed);
                    }
                });
            var content = (FrameworkElement)pane.Content;
            var rangeList = (ListView)content.FindName("Ranges");
            var tiles = (ListBox)content.FindName("Tiles");
            var inspector = (TextBlock)content.FindName("Inspector");
            var input = (TextBox)content.FindName("PfnInput");
            var next = (Button)content.FindName("Next");
            var previous = (Button)content.FindName("Previous");
            var find = (Button)content.FindName("Find");
            var zoom = (Button)content.FindName("ZoomIn");
            var back = (Button)content.FindName("Back");
            var tileSize = (TextBlock)content.FindName("RamTileSize");
            pane.SetActive(true);
            try
            {
                WaitFor(() => rangeList.Items.Count == fixtureRanges.Length && tiles.Items.Count == 3, "Default outer RAM rectangle");
                Check(tileSize.Text == (Environment.SystemPageSize / 16) + " MiB" && tileSize.FontSize >= 20,
                    "The outer RAM tile size was missing or incorrect.");
                Check(calls == 0, "Opening the whole map queried physical pages.");
                tiles.SelectedIndex = 1;
                Check(!zoom.IsEnabled && calls == 0, "An empty PFN group offered a query.");
                tiles.SelectedIndex = 0;
                RamKey(tiles, Key.Enter);
                Check(tiles.Items.Count == 8 * 32 && calls == 0, "The middle rectangle was skipped or queried page metadata.");
                Check(tileSize.Text == (Environment.SystemPageSize / 4096) + " MiB", "Zoom retained the outer RAM tile size.");
                tiles.SelectedIndex = 3;
                Check(!zoom.IsEnabled, "A middle-layer tile containing only a gap can be opened.");
                tiles.SelectedIndex = 0;
                RamKey(tiles, Key.Enter);
                Check(tileSize.Text == (Environment.SystemPageSize / 1024) + " KiB", "The single-page tile size was incorrect.");
                WaitFor(() => tiles.Items.Count == innerCells, "First window of physical page positions");
                tiles.SelectedIndex = selected;
                WaitFor(() => inspector.Text.Contains("fixture.exe"), "Leaf metadata");
                Check(inspector.Text.Contains("14") && inspector.Text.Contains("Active") && inspector.Text.Contains("321"),
                    "The physical page lost its PFN, state, or owner.");
                Check(!previous.IsEnabled && next.IsEnabled, "Wrong first PFN window bounds.");
                tiles.SelectedIndex = innerCells - 1;
                RamKey(tiles, Key.Right);
                WaitFor(() => tiles.SelectedIndex == 0 && inspector.Text.Contains("256") && inspector.Text.Contains("fixture.exe"),
                    "Moving to the next PFN window");
                Check(previous.IsEnabled && next.IsEnabled, "PFN 256 has no adjacent windows.");
                int beforeGap = calls;
                input.Text = "900";
                Click(find);
                Check(((TextBlock)content.FindName("FindError")).Visibility == Visibility.Visible && calls == beforeGap,
                    "A jump into a RAM hole queried or silently accepted the address.");
                input.Text = finalPfn.ToString();
                Click(find);
                WaitFor(() => tiles.Items.Count == finalCells && tiles.SelectedIndex == finalCells - 1 && inspector.Text.Contains("fixture.exe"),
                    "Jump to the final PFN in the last physical range");
                Check(previous.IsEnabled && !next.IsEnabled, "The final physical window offered a next page.");
                Check(EscapeFrom(tiles), "Escape ignored PFN jump history.");
                WaitFor(() => tiles.SelectedIndex == 0 && inspector.Text.Contains("256") && inspector.Text.Contains("fixture.exe"),
                    "Restoring selection after a PFN jump");
                Click(back);
                Check(tiles.Items.Count == 8 * 32 && tiles.SelectedIndex == 0 && back.IsEnabled, "Back skipped the middle RAM rectangle.");
                Click(back);
                Check(tiles.Items.Count == 3 && tiles.SelectedIndex == 0 && !pane.GoBack(),
                    "Back did not restore the original selected macro tile.");
                rangeList.SelectedIndex = 2;
                Click((Button)content.FindName("Open"));
                WaitFor(() => tiles.Items.Count == finalCells && tiles.SelectedIndex == finalCells - 3 && inspector.Text.Contains("fixture.exe"),
                    "Physical range shortcut");
                Click(back);
                RamKey(tiles, Key.Enter, true);
                var status = (TextBlock)content.FindName("ScanStatus");
                WaitFor(() => status.Text.IndexOf("complete", StringComparison.OrdinalIgnoreCase) >= 0, "Whole RAM scan");
                Check(status.Text.Contains("261"), "Scan completion omitted the exact installed page count.");
                tiles.SelectedIndex = 0;
                Check(inspector.Text.IndexOf("Kernel", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    inspector.Text.IndexOf("Process", StringComparison.OrdinalIgnoreCase) >= 0,
                    "The inspected overview tile omitted its mixed process and kernel categories.");

                Interlocked.Exchange(ref holdBatch, 1);
                Click((Button)content.FindName("Scan"));
                WaitFor(() => scanEntered.IsSet, "Held whole RAM scan");
                int beforeCancel = calls;
                ((TextBox)content.FindName("OuterColumns")).Text = "31";
                Click((Button)content.FindName("ApplyLayout"));
                Check(((Button)content.FindName("CancelScan")).IsEnabled && !((Button)content.FindName("Scan")).IsEnabled &&
                    calls == beforeCancel && inspector.Text.Contains("Process"),
                    "Applying a grid layout interrupted the ongoing scan, lost observations or started an extra query.");
                Click((Button)content.FindName("CancelScan"));
                releaseScan.Set();
                WaitFor(() => ((Button)content.FindName("Scan")).IsEnabled &&
                    status.Text.IndexOf("cancel", StringComparison.OrdinalIgnoreCase) >= 0, "Cancel whole RAM scan");
                Check(calls == beforeCancel, "The cancelled RAM scan started another physical query.");
                CheckRamLayoutEditor(pane, () => Volatile.Read(ref calls), finalPfn);
            }
            finally { releaseScan.Set(); pane.Close(); }

            var summary = RamStatistics.CaptureSummary();
            string expectedUsage = (100.0 * (summary.TotalBytes - summary.AvailableBytes) / summary.TotalBytes)
                .ToString("0.#", CultureInfo.InvariantCulture) + "%";
            bool failStatistics = false;
            var restricted = new RamView(delegate {
                    if (failStatistics) throw new InvalidOperationException("Statistics fixture error");
                    return summary;
                },
                delegate { throw new UnauthorizedAccessException("Fixture: missing profiling privilege."); },
                delegate { throw new InvalidOperationException("A restricted map queried page frames."); });
            var restrictedContent = (FrameworkElement)restricted.Content;
            restricted.SetActive(true);
            try
            {
                WaitFor(() => ((TextBlock)restrictedContent.FindName("MapStatus")).Text.Contains("profiling privilege") &&
                    ((TextBlock)restrictedContent.FindName("Used")).Text == expectedUsage, "Restricted RAM map with usage percentage");
                Check(summary.Processes.Length == 0 && restrictedContent.FindName("Processes") == null &&
                    restrictedContent.FindName("Available") == null, "The RAM summary retained a removed metric or process list.");
                Check(((FrameworkElement)restrictedContent.FindName("MapControls")).Visibility == Visibility.Collapsed,
                    "The RAM map offered inaccessible frames.");
                Check(((Expander)restrictedContent.FindName("LayoutEditor")).Visibility == Visibility.Visible,
                    "A restricted RAM query hid the layout editor.");
                var refresh = (Button)restrictedContent.FindName("Refresh");
                WaitFor(() => refresh.IsEnabled, "RAM refresh enabled");
                failStatistics = true;
                Click(refresh);
                WaitFor(() => ((TextBlock)restrictedContent.FindName("Used")).Text == "—" &&
                    ((TextBlock)restrictedContent.FindName("StatsNotice")).Text.Contains("Statistics fixture error"),
                    "Unavailable RAM usage clears its last percentage");
            }
            finally { restricted.Close(); }
            Console.WriteLine("PASS  Whole RAM navigation, scan, precise PFN ownership, gaps, final frames, Back/Esc and restricted maps.");
            CheckRamPreferences();
        }

        private static void CheckRamRectangle(RamView pane, ListBox tiles, int rows, int columns, int used)
        {
            Check(tiles.Items.Count == used, "Expected " + used + " populated cells in the RAM rectangle.");
            pane.Measure(new Size(840, 900));
            pane.Arrange(new Rect(0, 0, 840, 900));
            pane.UpdateLayout();
            var tile = tiles.ItemContainerGenerator.ContainerFromIndex(0);
            var grid = tile == null ? null : VisualTreeHelper.GetParent(tile) as UniformGrid;
            Check(grid != null && grid.Rows == rows && grid.Columns == columns,
                "The rendered RAM rectangle did not use " + rows + " rows and " + columns + " columns.");
        }

        private void CheckRamLayoutEditor(RamView pane, Func<int> queryCount, long finalPfn)
        {
            var content = (FrameworkElement)pane.Content;
            var editor = (Expander)content.FindName("LayoutEditor");
            var tiles = (ListBox)content.FindName("Tiles");
            var apply = (Button)content.FindName("ApplyLayout");
            var unit = (ComboBox)content.FindName("InnerTileSize");
            var inspector = (TextBlock)content.FindName("Inspector");
            var bounds = (TextBlock)content.FindName("MapBounds");
            var input = (TextBox)content.FindName("PfnInput");
            var find = (Button)content.FindName("Find");
            var back = (Button)content.FindName("Back");
            Action<string, string> set = (name, value) => ((TextBox)content.FindName(name)).Text = value;
            editor.IsExpanded = true;
            int initialQueries = queryCount();
            foreach (string invalid in new[] { "0", "65", "two" })
            {
                set("OuterRows", invalid);
                if (apply.IsEnabled) Click(apply);
                var warning = (TextBlock)content.FindName("LayoutError");
                Check(warning.Visibility == Visibility.Visible && !String.IsNullOrEmpty(warning.Text) && tiles.Items.Count == 3,
                    "An invalid rectangle dimension changed the live map or gave no validation message.");
            }

            set("OuterRows", "2");
            set("OuterColumns", "3");
            set("MiddleRows", "3");
            set("MiddleColumns", "2");
            set("InnerRows", "2");
            set("InnerColumns", "3");
            unit.SelectedIndex = 1;
            Check(((TextBlock)content.FindName("InnerCapacity")).Text.Contains("6 tiles") &&
                ((TextBlock)content.FindName("OuterCapacity")).Text.Contains("6 tiles") && tiles.Items.Count == 3,
                "The layout editor omitted the draft capacities or applied an unfinished edit.");
            Click(apply);
            CheckRamRectangle(pane, tiles, 2, 3, 6);
            tiles.SelectedIndex = 0;
            Check(inspector.Text.Contains("Kernel 2") && inspector.Text.Contains("Process 62"),
                "Reconfiguring the map lost scanned categories in the first 72-page group.");
            RamKey(tiles, Key.Down);
            Check(tiles.SelectedIndex == 3, "Down ignored the three columns in the outer rectangle.");
            RamKey(tiles, Key.Up);
            Click((Button)content.FindName("Next"));
            Check(bounds.Text.Contains("PFN 432") && ((Button)content.FindName("Previous")).IsEnabled,
                "A small outer rectangle did not page forward by its 432 physical pages.");
            Click((Button)content.FindName("Previous"));
            tiles.SelectedIndex = 0;
            RamKey(tiles, Key.Enter);
            CheckRamRectangle(pane, tiles, 3, 2, 6);
            RamKey(tiles, Key.Home);
            RamKey(tiles, Key.Down);
            Check(tiles.SelectedIndex == 2, "Down ignored the two columns in the middle rectangle.");
            tiles.SelectedIndex = 1;
            RamKey(tiles, Key.Enter);
            CheckRamRectangle(pane, tiles, 2, 3, 6);
            RamKey(tiles, Key.Home);
            RamKey(tiles, Key.Down);
            Check(tiles.SelectedIndex == 3, "Down ignored the three columns in the inner rectangle.");
            RamKey(tiles, Key.Home);
            Check(queryCount() == initialQueries, "Editing or opening a grouped map re-queried installed pages.");

            string innerBounds = bounds.Text;
            RamKey(tiles, Key.Enter);
            WaitFor(() => queryCount() > initialQueries && inspector.Text.Contains("fixture.exe"), "Inspect grouped inner tile");
            Check(bounds.Text == innerBounds && tiles.Items.Count == 6, "Inspecting a group opened a fourth map layer.");
            input.Text = finalPfn.ToString();
            Click(find);
            WaitFor(() => inspector.Text.Contains("PFN " + finalPfn.ToString("N0")) && inspector.Text.Contains("fixture.exe"),
                "Exact PFN in the clipped last group");
            CheckRamRectangle(pane, tiles, 2, 3, (int)(finalPfn % 12 / 2) + 1);
            Check(!((Button)content.FindName("Next")).IsEnabled, "A clipped grouped window offered a page after the last PFN.");
            input.Text = "15";
            Click(find);
            WaitFor(() => tiles.SelectedIndex == 1 && inspector.Text.Contains("PFN 15") && inspector.Text.Contains("fixture.exe"),
                "Find the second PFN in an 8 KiB tile");
            set("InnerColumns", "4");
            unit.SelectedIndex = 0;
            int beforeApply = queryCount();
            Click(apply);
            Check(tiles.SelectedIndex == 7 && inspector.Text.Contains("PFN 15") && inspector.Text.Contains("Process") &&
                queryCount() == beforeApply, "Ungrouping lost the exact PFN or unnecessarily queried its metadata.");
            CheckRamRectangle(pane, tiles, 2, 4, 8);

            foreach (string name in new[] { "OuterRows", "OuterColumns", "MiddleRows", "MiddleColumns", "InnerRows", "InnerColumns" })
                set(name, "1");
            Click(apply);
            CheckRamRectangle(pane, tiles, 1, 1, 1);
            Check(back.IsEnabled && EscapeFrom(tiles) && back.IsEnabled && EscapeFrom(tiles) && !back.IsEnabled,
                "Three identical 1×1 rectangles did not preserve three distinct navigation layers.");
            RamKey(tiles, Key.Enter);
            RamKey(tiles, Key.Enter);
            WaitFor(() => inspector.Text.Contains("PFN 15") && inspector.Text.Contains("fixture.exe"), "Return to the same 1×1 inner tile");
            Check(pane.GoBack() && pane.GoBack() && !pane.GoBack(), "The 1×1 map exposed the wrong number of zoom levels.");
            Console.WriteLine("PASS  Three configurable RAM rectangles preserve row-major navigation, cached scan results, exact PFNs, clipping and grouped inspection.");
        }

        private static void CheckRamPreferences()
        {
            string file = Path.Combine(Path.GetTempPath(), "SectorAtlasLayoutCheck-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                var defaults = RamLayoutPreferences.Load(file);
                Check(defaults.Rows(0) == 16 && defaults.Columns(1) == 32 && defaults.PagesPerInnerTile == 1,
                    "A missing layout preference did not use the default map.");
                var saved = new RamMapLayout(4, 13, 2, 3, 5, 7, 2);
                RamLayoutPreferences.Save(file, saved);
                var loaded = RamLayoutPreferences.Load(file);
                for (int i = 0; i < 3; i++)
                    Check(loaded.Rows(i) == saved.Rows(i) && loaded.Columns(i) == saved.Columns(i),
                        "Saved RAM rectangle dimensions failed to round-trip.");
                Check(loaded.PagesPerInnerTile == 2, "Saved RAM grouping failed to round-trip.");
                File.WriteAllText(file, "broken layout");
                loaded = RamLayoutPreferences.Load(file);
                Check(loaded.Rows(0) == defaults.Rows(0) && loaded.Columns(2) == defaults.Columns(2) && loaded.PagesPerInnerTile == 1,
                    "A damaged layout preference did not recover the default map.");
            }
            finally { if (File.Exists(file)) File.Delete(file); }
            Console.WriteLine("PASS  RAM layout preferences round-trip and recover from missing or damaged settings.");
        }

        private void RamKey(ListBox tiles, Key key, bool control = false)
        {
            var input = new KeyEventArgs(control ? controlKeyboard : plainKeyboard, inputSource, Environment.TickCount, key);
            input.RoutedEvent = Keyboard.PreviewKeyDownEvent;
            tiles.RaiseEvent(input);
            if (!input.Handled)
            {
                input.RoutedEvent = Keyboard.KeyDownEvent;
                tiles.RaiseEvent(input);
            }
            Check(input.Handled, "RAM map ignored " + key);
        }

        private void CheckPhysicalAllocation()
        {
            var disk = backend.Disks[0];
            disk.Allocation = new DiskAllocation { VolumeCount = 2, TotalBytes = 20000, FreeBytes = 6200 };
            SelectDisk(0);
            Check(Text("SideUsed") == "69% used" && Text("SideFree") == "31% free" &&
                Text("AllocationScope") == "2 measured volumes", "Physical volume percentages or coverage are wrong.");
            var bar = Find<Grid>("UsageBar");
            Check(bar.Visibility == Visibility.Visible && Math.Abs(bar.ColumnDefinitions[0].Width.Value - .69) < .00001,
                "The allocation bar should represent measured capacity.");
            SelectDisk(1);
            Check(bar.Visibility == Visibility.Collapsed && Text("SideUsed") == "" &&
                Text("AllocationScope") == "Usage unavailable", "An unmeasured drive retained the last drive’s usage.");
            SelectDisk(0);
            Discover();
            Check(bar.Visibility == Visibility.Collapsed && Text("SideFree") == "",
                "Rediscovery retained allocation data from the previous device snapshot.");
            Console.WriteLine("PASS  The physical sidebar shows per-disk filesystem percentages and clears unmeasured or stale values.");
        }

        private void Run(string previewPath, string clusterPreviewPath)
        {
            bool elevated;
            int elevationError = ProcessAccess.DmGetProcessElevation(out elevated);
            string expected = elevationError != 0 ? "Access unknown" : elevated ? "Administrator" : "Standard access";
            Check(Text("ProcessAccessLabel") == expected, "The sidebar did not show the current process access level.");
            window.ShowProcessAccess(0, true);
            Check(Text("ProcessAccessLabel") == "Administrator", "Missing elevated access indicator.");
            window.ShowProcessAccess(0, false);
            Check(Text("ProcessAccessLabel") == "Standard access", "Missing standard access indicator.");
            window.ShowProcessAccess(5, true);
            Check(Text("ProcessAccessLabel") == "Access unknown" && Find<TextBlock>("ProcessAccessLabel").ToolTip.ToString().Contains("Win32 5"),
                "An unreadable token should show unknown and explain the error.");
            window.ShowProcessAccess(0, true);
            Discover();
            CheckPhysicalAllocation();
            SelectDisk(0);
            Find<ComboBox>("SectorCheckModePicker").SelectedIndex = 1;
            var first = backend.Disks[0];
            var second = backend.Disks[1];
            Check(Resolution.SelectedIndex == 0, "The physical viewer must initially show the whole drive.");
            Check(Find<TextBox>("MacroFirst").Text == "1" && Find<TextBox>("MacroLast").Text ==
                first.Map.FixedPageAt(0, first.SectorBytes, SectorView.WholeDrive).CellCount.ToString(),
                "A new drive must select all macro blocks without reading them.");
            ChooseScale("1 MiB");
            grid.SelectedIndex = Int32.MaxValue;
            int lastCell = grid.SelectedIndex;
            Check(lastCell == 255, "Expected 256 logical sectors on the 4Kn fixture.");
            for (int i = 0; i <= lastCell; i++)
            {
                grid.SelectedIndex = i;
                AssertState("Unknown");
            }
            Resolution.SelectedIndex = 0;
            grid.SelectedIndex = 24;
            Resolution.SelectedIndex = Resolution.Items.Count - 1;
            Jump("0");
            Click("PageForward");
            Click("PageBack");
            CheckFixedWindows();
            Jump(SectorCount.ToString());
            Check(Find<TextBlock>("JumpError").Visibility == Visibility.Visible, "Out-of-range LBA accepted.");
            Jump("0x2A");
            CheckCalls(0);
            Console.WriteLine("PASS  All cells start unknown; discovery, selection, view changes, paging and jumps issue no sector reads.");

            Read(first, 42, 5, false, true);
            Check(Text("LiveAttempted") == "1", "Missing denied-address result.");
            Read(first, 42, 0, true, false);
            Check(Text("LiveAttempted") == "1", "Retry counted the same address twice.");
            Jump("43");
            Read(first, 43, 23, true, false);
            Jump("44");
            Read(first, 44, 1117, true, true);
            Jump("45");
            AssertState("Unknown");
            CheckCalls(4);
            Console.WriteLine("PASS  Button and Enter issue one exact probe. Denial, retry, CRC and generic I/O failures have distinct results.");

            Jump(FinalLba.ToString());
            Check(!Find<Button>("PageForward").IsEnabled, "Forward remains enabled on the final sector page.");
            Check(Text("ProbeTitle").Contains(FinalLba.ToString("N0")), "The displayed 64-bit sector address was truncated.");
            Read(first, FinalLba, 0, true, true);
            Click("RamButton");
            SelectDisk(0);
            Jump(FinalLba.ToString());
            AssertState("Readable");
            CheckCalls(5);
            Console.WriteLine("PASS  The last LBA above 32 bits is selectable, readable and retained when returning from RAM.");

            Resolution.SelectedIndex = 0;
            SectorPage whole = first.Map.FixedPageAt(0, first.SectorBytes, SectorView.WholeDrive);
            int middle = whole.CellCount / 2;
            grid.SelectedIndex = middle;
            SectorRange parent = whole.GetCell(middle);
            long groupStart = Address("ProbeTitle");
            KeyPress(Key.Enter);
            Check(Resolution.SelectedIndex == 1, "Grouped Enter skipped intermediate levels.");
            CheckAnchor(groupStart);
            Check(Address("LiveFirst") >= parent.FirstLba && Address("LiveLast") <= parent.LastLba, "Drilled view escaped its parent tile.");
            CheckCalls(5);
            var groupedProbe = backend.Expect(first.Number, groupStart, 0, true, false);
            Click("ProbeButton");
            WaitFor(delegate { return Object.ReferenceEquals(first.Map.Get(groupStart), groupedProbe.Result); }, "Explicit sector read from grouped map");
            Check(Resolution.SelectedIndex == 1, "Explicit read changed the active scale.");
            Resolution.SelectedIndex = 0;
            AssertState("Mixed results");
            CheckCalls(6);
            Console.WriteLine("PASS  Grouped Enter advances exactly one scale with zero reads. An explicit sector read leaves the group partial.");

            Jump("1234");
            var fixtureSize = new Size(1180, 780);
            layout.Measure(fixtureSize);
            layout.Arrange(new Rect(fixtureSize));
            layout.UpdateLayout();
            ChooseScale("512 MiB");
            MouseClick(1);
            MouseClick(2);
            Check(!Find<Button>("ZoomFiner").IsEnabled && Address("LiveLast") - Address("LiveFirst") + 1 == 256, "Middle-view double-click did not open a 1-MiB page.");
            CheckCalls(6);
            Resolution.SelectedIndex = Resolution.Items.Count - 1;
            Jump("1234");
            MouseClick(1);
            Check(grid.SelectedIndex == 0 && Text("ProbeTitle") == "LBA 1,024", "First mouse click did not select the expected tile.");
            CheckCalls(6);
            var doubleClick = backend.Expect(first.Number, 1024, 0, true, false);
            MouseClick(2);
            WaitFor(delegate { return Object.ReferenceEquals(first.Map.Get(1024), doubleClick.Result); }, "Double-click did not read the selected LBA");
            AssertState("Readable");
            CheckCalls(7);
            Console.WriteLine("PASS  First mouse click selects the tile. Its second click at double-click count reads exactly LBA 1,024 once.");

            Jump("47");
            var pending = backend.Expect(first.Number, 47, 23, true, true);
            Click("ProbeButton");
            WaitFor(delegate { return pending.Entered.IsSet; }, "Start held probe");
            try
            {
                Check(!Find<Button>("ProbeButton").IsEnabled, "Read button allowed a duplicate in-flight request.");
                KeyPress(Key.Enter);
                SelectDisk(1);
                Jump("47");
                AssertState("Unknown");
            }
            finally { pending.Hold.Set(); }
            WaitFor(delegate { return Object.ReferenceEquals(first.Map.Get(47), pending.Result); }, "Original disk result after selection changed");
            AssertState("Unknown");
            Check(Text("LiveAttempted") == "0", "Late completion updated another drive's inspector.");
            Read(second, 47, 0, true, false);
            SelectDisk(0);
            Jump("47");
            AssertState("Unreadable");
            SelectDisk(1);
            Jump("47");
            AssertState("Readable");
            CheckCalls(9);
            Console.WriteLine("PASS  A pending read stays with its original device and each drive retains its own result at the same LBA.");

            if (previewPath != null)
            {
                SelectDisk(0);
                Find<TextBox>("MacroFirst").Text = "50";
                Find<TextBox>("MacroLast").Text = "1200";
                SavePreview(previewPath);
                SelectDisk(1);
            }
            Jump("48");
            backend.Expect(second.Number, 48, 1110, false, false);
            Click("ProbeButton");
            WaitFor(delegate { return second.Map == null; }, "Changed media invalidation");
            Check(Find<FrameworkElement>("SectorWorkspace").Visibility != Visibility.Visible, "Invalidated media still offers a map.");
            backend.MediaCount++;
            Discover();
            SelectDisk(1);
            Jump("47");
            AssertState("Unknown");
            Check(Text("LiveAttempted") == "0", "Changed media inherited cached results.");
            CheckCalls(10);
            Console.WriteLine("PASS  Changed media invalidates its map, and rediscovery starts with unknown sectors.");
            CheckBulkReads();
            window.ShowProcessAccess(0, true);
            try
            {
                CheckClusterViews(clusterPreviewPath);
                CheckFileOwnership();
                CheckMapBack();
            }
            finally { window.ShowProcessAccess(elevationError, elevated); }
            CheckRamNavigation();
            CheckRamPages();
            CheckExecutableTracking();
            CheckWindowsAppPicker();
            InstallFolderModelChecks.Run();
            CheckInstallFolderPicker();
            CheckPickedFilesAndFolders();
            CheckMapTileIndicator();
            CheckClusterOwnershipNotice();
            CheckClusterFileReveal();
            CheckClusterColors();
            CheckMixedTileRendering();
        }

        private void SavePreview(string path)
        {
            var size = new Size(1180, 780);
            layout.Measure(size);
            layout.Arrange(new Rect(size));
            layout.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(layout);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(path)) encoder.Save(file);
        }
    }
}
