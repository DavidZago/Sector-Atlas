using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace DiskMap
{
    internal sealed partial class RamView : UserControl
    {
        private const int OuterLayer = 0, InnerLayer = 2;
        private static readonly string[] LayerNames = { "Outer", "Middle", "Inner" };
        private RamMapLayout mapLayout = RamMapLayout.Default;
        private readonly string preferencesPath;
        private readonly FrameworkElement layout;
        private readonly Func<RamStatistics> captureStatistics;
        private readonly Func<RamRange[]> getRanges;
        private readonly Func<RamRange, long, int, RamPage[]> readPages;
        private readonly Action<RamAtlasScan, RamRange[], CancellationToken, Action<long>> scanMemory;
        private readonly SemaphoreSlim querySlot = new SemaphoreSlim(1, 1);
        private RamRange[] ranges = new RamRange[0];
        private RamAtlas atlas;
        private RamAtlasView view;
        private RamAtlasScan observations;
        private RamAtlasScan scanning;
        private CancellationTokenSource scanStop;
        private readonly Stack<MapLocation> history = new Stack<MapLocation>();
        private MapLocation savedLocation;
        private TileCell[] cells = new TileCell[0];
        private RamPage[] details;
        private long selectedPfn;
        private static readonly RamPageKind[] Kinds = (RamPageKind[])Enum.GetValues(typeof(RamPageKind));
        private static readonly SolidColorBrush Gap = Brushes.DimGray, Unscanned = Brushes.Gainsboro;
        private bool active;
        private int refreshGeneration, pageGeneration;

        private sealed class MapLocation
        {
            internal long Pfn;
            internal int Layer;
        }

        private sealed class TileCell : INotifyPropertyChanged
        {
            public Brush Fill { get; private set; }
            public string Description { get; private set; }
            public event PropertyChangedEventHandler PropertyChanged;
            internal void Paint(Brush fill, string description)
            {
                if (Description == description) return;
                Fill = fill;
                Description = description;
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(""));
            }
        }

        public RamView() : this(RamStatistics.CaptureSummary, RamPageSource.GetRanges, RamPageSource.ReadPages,
                                preferencesPath: RamLayoutPreferences.UserPath) { }

        internal RamView(Func<RamStatistics> captureStatistics, Func<RamRange[]> getRanges,
                         Func<RamRange, long, int, RamPage[]> readPages,
                         Action<RamAtlasScan, RamRange[], CancellationToken, Action<long>> scanMemory = null,
                         string preferencesPath = null)
        {
            this.captureStatistics = captureStatistics;
            this.getRanges = getRanges;
            this.readPages = readPages;
            this.scanMemory = scanMemory ?? ((cache, ranges, token, progress) => cache.Run(ranges, token, progress));
            this.preferencesPath = preferencesPath;
            if (preferencesPath != null) mapLayout = RamLayoutPreferences.Load(preferencesPath);
            using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("DiskMap.RamView.xaml"))
                layout = (FrameworkElement)XamlReader.Load(source);
            Content = layout;
            InitializeLayoutEditor();
            ButtonClick("Refresh", Refresh);
            ButtonClick("Open", OpenSelectedRange);
            ButtonClick("Find", FindPfn);
            ButtonClick("Previous", delegate { MoveSlice(-1); });
            ButtonClick("Next", delegate { MoveSlice(1); });
            ButtonClick("Back", delegate { GoBack(); });
            ButtonClick("ZoomIn", OpenSelection);
            ButtonClick("Scan", ScanAll);
            ButtonClick("CancelScan", CancelScan);
            var rangeList = Element<ListView>("Ranges");
            rangeList.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e) {
                if (e.ChangedButton == MouseButton.Left && ItemsControl.ContainerFromElement(rangeList, e.OriginalSource as DependencyObject) != null)
                    OpenSelectedRange();
            };
            rangeList.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Enter) { e.Handled = true; OpenSelectedRange(); }
            };
            Element<TextBox>("PfnInput").KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Enter) { e.Handled = true; FindPfn(); }
            };
            var tiles = Element<ListBox>("Tiles");
            tiles.SelectionChanged += delegate {
                int index = tiles.SelectedIndex;
                if (view != null && index >= 0 && index < view.Tiles.Length)
                    selectedPfn = view.Tiles[index].FirstPfn;
                UpdateInspector();
            };
            tiles.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e) {
                if (e.ChangedButton == MouseButton.Left && ItemsControl.ContainerFromElement(tiles, e.OriginalSource as DependencyObject) != null)
                { e.Handled = true; OpenSelection(); }
            };
            tiles.PreviewKeyDown += MoveSelection;
            PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape && e.KeyboardDevice.Modifiers == ModifierKeys.None) e.Handled = GoBack();
                if (e.Key == Key.Enter && !Element<Expander>("LayoutEditor").IsKeyboardFocusWithin &&
                    e.KeyboardDevice.Modifiers == ModifierKeys.Control)
                { e.Handled = true; if (!e.IsRepeat) ScanAll(); }
            };
            AddLegend("Unscanned", Unscanned);
            AddLegend("Address gap", Gap);
            foreach (RamPageKind kind in Kinds) AddLegend(KindLabel(kind), Fill(kind));
        }

        internal void SetActive(bool value)
        {
            if (active == value) return;
            active = value;
            if (active) Reload(true);
            else
            {
                savedLocation = Location() ?? savedLocation;
                ++refreshGeneration;
                ++pageGeneration;
                if (scanStop != null) Notice("ScanStatus", "Scan stopped when leaving RAM. Completed blocks are retained.");
                CancelScan();
            }
        }

        private void Refresh() { Reload(false); }

        private void ApplyMapLayout(RamMapLayout value)
        {
            if (view != null)
            {
                var anchor = Location() ?? new MapLocation { Pfn = view.FirstPfn, Layer = view.Layer };
                RamPage previousDetail = details[view.IndexOf(anchor.Pfn)];
                var destination = atlas.ViewAt(anchor.Pfn, anchor.Layer, value);
                mapLayout = value;
                history.Clear();
                OpenWindow(destination, anchor.Pfn, false, false,
                           previousDetail != null && previousDetail.Pfn == anchor.Pfn ? previousDetail : null);
            }
            else mapLayout = value;
            if (preferencesPath == null) return;
            try { RamLayoutPreferences.Save(preferencesPath, value); }
            catch (IOException ex) { Notice("LayoutError", "Applied for this session. Could not save the layout. " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Notice("LayoutError", "Applied for this session. Could not save the layout. " + ex.Message); }
        }

        internal void Close()
        {
            SetActive(false);
            ReleaseGeometry();
            ReleaseObservations();
        }

        private void ReleaseGeometry()
        {
            view = null;
            if (atlas != null) atlas.Dispose();
            atlas = null;
        }

        private void ReleaseObservations()
        {
            // A cancelled worker keeps its native cache until it returns from the DLL.
            if (observations != null && observations != scanning) observations.Dispose();
            observations = null;
        }

        private async void Reload(bool resume)
        {
            if (!active) return;
            int generation = ++refreshGeneration;
            ++pageGeneration;
            MapLocation restore = Location() ?? savedLocation;
            savedLocation = restore;
            CancelScan();
            ReleaseGeometry();
            Element<Button>("Refresh").IsEnabled = false;
            Show("MapControls", false);
            Element<Button>("Back").IsEnabled = false;
            if (!resume) { ReleaseObservations(); Notice("ScanStatus", null); }
            Show("ScanProgress", false);
            Notice("FindError", null);
            Notice("StatsNotice", null);
            SetText("Updated", "Refreshing system statistics…");
            SetText("MapStatus", "Finding physical memory ranges…");
            await Task.WhenAll(RefreshStatistics(generation), RefreshRanges(generation, restore));
            if (generation == refreshGeneration) Element<Button>("Refresh").IsEnabled = true;
        }

        private async Task RefreshStatistics(int generation)
        {
            try
            {
                var stats = await Task.Run(captureStatistics);
                if (generation != refreshGeneration) return;
                SetText("Updated", "System snapshot at " + stats.CapturedAtUtc.ToLocalTime().ToLongTimeString());
                SetText("Total", Size(stats.TotalBytes));
                SetText("Used", (100.0 * stats.UsedBytes / stats.TotalBytes).ToString("0.#", CultureInfo.InvariantCulture) + "%");
                SetText("PageSize", Size(stats.PageSize));
                SetText("PoolSizes", "Kernel pool allocations   ·   Paged " + Size(stats.KernelPagedPoolBytes) +
                        "   ·   Nonpaged " + Size(stats.KernelNonpagedPoolBytes));
            }
            catch (Exception ex)
            {
                if (generation != refreshGeneration) return;
                foreach (string name in new[] { "Total", "Used", "PageSize" }) SetText(name, "—");
                SetText("Updated", "System statistics unavailable");
                SetText("PoolSizes", "");
                Notice("StatsNotice", ex.Message);
            }
        }

        private async Task RefreshRanges(int generation, MapLocation restore)
        {
            try
            {
                var discovered = await Task.Run(getRanges);
                if (generation != refreshGeneration) return;
                bool same = ranges.Length == discovered.Length &&
                    ranges.Select((r, i) => r.FirstPfn == discovered[i].FirstPfn && r.PageCount == discovered[i].PageCount).All(v => v);
                ranges = discovered;
                atlas = new RamAtlas(ranges);
                if (!same) ReleaseObservations();
                if (observations == null) observations = new RamAtlasScan();
                if (!same)
                {
                    history.Clear();
                    savedLocation = restore = null;
                    Notice("ScanStatus", null);
                }
                var list = Element<ListView>("Ranges");
                list.ItemsSource = ranges.Select(r => new {
                    First = Number(r.FirstPfn), Last = Number(r.FirstPfn + (r.PageCount - 1)), Count = Number(r.PageCount)
                }).ToArray();
                list.SelectedIndex = ranges.Length == 0 ? -1 : 0;
                if (atlas.EndPfn == 0)
                {
                    SetText("MapStatus", "Windows returned no physical memory ranges.");
                    return;
                }
                Show("MapControls", true);
                long pfn = restore == null ? ranges.Min(r => r.FirstPfn) : restore.Pfn;
                int layer = restore == null ? OuterLayer : restore.Layer;
                OpenWindow(atlas.ViewAt(pfn, layer, mapLayout), pfn, layer == InnerLayer, false);
                UpdateScanButtons();
            }
            catch (Exception ex)
            {
                if (generation != refreshGeneration) return;
                ranges = new RamRange[0];
                ReleaseObservations();
                savedLocation = null;
                ReleaseGeometry();
                history.Clear();
                Show("MapControls", false);
                SetText("MapStatus", ex.Message);
            }
        }

        private MapLocation Location()
        {
            int index = Element<ListBox>("Tiles").SelectedIndex;
            return view == null || index < 0 || index >= view.Tiles.Length ? null :
                new MapLocation { Pfn = selectedPfn, Layer = view.Layer };
        }

        private void Navigate(RamAtlasView destination, long pfn, bool inspectExact = false)
        {
            MapLocation previous = Location();
            if (previous != null && (previous.Pfn != pfn || previous.Layer != destination.Layer))
                history.Push(previous);
            OpenWindow(destination, pfn, true, true);
            if (inspectExact && destination.PagesPerTile > 1) LoadDetails(pfn, 1, pfn);
        }

        internal bool GoBack()
        {
            if (!active || view == null || (history.Count == 0 && view.Layer == OuterLayer)) return false;
            MapLocation previous = history.Count != 0 ? history.Pop() :
                new MapLocation { Pfn = selectedPfn, Layer = view.Layer - 1 };
            OpenWindow(atlas.ViewAt(previous.Pfn, previous.Layer, mapLayout), previous.Pfn, true, true);
            return true;
        }

        private void OpenSelectedRange()
        {
            int index = Element<ListView>("Ranges").SelectedIndex;
            if (view == null || index < 0 || index >= ranges.Length) return;
            long first = ranges[index].FirstPfn;
            Navigate(atlas.ViewAt(first, InnerLayer, mapLayout), first, true);
        }

        private void FindPfn()
        {
            if (view == null) return;
            long pfn;
            if (!Int64.TryParse(Element<TextBox>("PfnInput").Text, NumberStyles.Integer | NumberStyles.AllowThousands,
                                CultureInfo.InvariantCulture, out pfn) || pfn < 0)
            {
                Notice("FindError", "Enter a nonnegative decimal page frame number.");
                return;
            }
            if (pfn >= atlas.EndPfn || !atlas.Slices(pfn, 1).Any())
            {
                Notice("FindError", "PFN " + Number(pfn) + " is outside the physical ranges reported by Windows.");
                return;
            }
            Navigate(atlas.ViewAt(pfn, InnerLayer, mapLayout), pfn, true);
        }

        private void OpenSelection()
        {
            int index = Element<ListBox>("Tiles").SelectedIndex;
            if (view == null || index < 0 || index >= view.Tiles.Length) return;
            var tile = view.Tiles[index];
            if (tile.InstalledPages == 0) return;
            long anchor = selectedPfn;
            if (!atlas.Slices(anchor, 1).Any())
                anchor = atlas.Slices(tile.FirstPfn, tile.PageCount).First().FirstPfn;
            if (view.Layer == InnerLayer)
            {
                selectedPfn = anchor;
                LoadDetails(tile.FirstPfn, checked((int)tile.PageCount), anchor);
                return;
            }
            Navigate(atlas.ViewAt(anchor, view.Layer + 1, mapLayout), anchor);
        }

        private void MoveSlice(int direction)
        {
            if (view == null || (direction < 0 ? view.FirstPfn == 0 : view.EndPfn == atlas.EndPfn)) return;
            long anchor = direction < 0 ? view.FirstPfn - 1 : view.EndPfn;
            var destination = atlas.ViewAt(anchor, view.Layer, mapLayout);
            OpenWindow(destination, destination.FirstPfn, true, true);
        }

        private void OpenWindow(RamAtlasView destination, long pfn, bool queryLeaf, bool focus, RamPage retainedDetail = null)
        {
            ++pageGeneration;
            view = destination;
            details = new RamPage[view.Tiles.Length];
            if (retainedDetail != null) details[view.IndexOf(pfn)] = retainedDetail;
            cells = view.Tiles.Select(t => new TileCell()).ToArray();
            var tiles = Element<ListBox>("Tiles");
            SetGridShape(view.Layer);
            tiles.ItemsSource = cells;
            tiles.SelectedIndex = view.IndexOf(pfn);
            selectedPfn = pfn;
            Notice("FindError", null);
            long span = mapLayout.Span(view.Layer);
            SetText("RamTileSize", Size((double)view.PagesPerTile * Environment.SystemPageSize));
            SetText("MapBounds", LayerNames[view.Layer] + " layer   ·   Window " + Number(1 + view.FirstPfn / span) +
                " of " + Number(1 + (atlas.EndPfn - 1) / span) + "   ·   PFN " + Number(view.FirstPfn) +
                " – " + Number(view.EndPfn - 1) + "   ·   " + Number(view.PagesPerTile) +
                (view.PagesPerTile == 1 ? " page per tile" : " pages per full tile"));
            SetText("MapStatus", view.Layer == OuterLayer ? Number(atlas.PageCount) + " installed pages across " +
                    Number(ranges.Length) + (ranges.Length == 1 ? " physical range." : " physical ranges.") :
                view.Layer == InnerLayer ? "Select a tile and press Enter to inspect its pages." :
                "Open a tile to see its inner grid.");
            Element<Button>("Back").IsEnabled = history.Count != 0 || view.Layer > OuterLayer;
            Element<Button>("Previous").IsEnabled = view.FirstPfn > 0;
            Element<Button>("Next").IsEnabled = view.EndPfn < atlas.EndPfn;
            Element<Button>("ZoomIn").Content = view.Layer < InnerLayer ? "Zoom in" :
                view.PagesPerTile == 1 ? "Inspect page" : "Inspect pages";
            Repaint();
            if (focus) FocusSelection();
            if (queryLeaf && view.Layer == InnerLayer && view.PagesPerTile == 1)
                LoadDetails(view.FirstPfn, checked((int)(view.EndPfn - view.FirstPfn)), pfn);
        }

        private async void LoadDetails(long start, int count, long preferredPfn)
        {
            int generation = ++pageGeneration;
            var batches = atlas.Slices(start, count).ToArray();
            if (batches.Length == 0) { SetText("MapStatus", "This block is an address gap."); return; }
            SetText("MapStatus", "Querying page metadata…");
            await querySlot.WaitAsync();
            try
            {
                if (generation != pageGeneration) return;
                var results = await Task.Run(() => batches.Select(part =>
                {
                    var pages = readPages(part.Range, part.FirstPfn, (int)part.PageCount);
                    if (pages == null || pages.Length != part.PageCount ||
                        pages.Where((p, i) => p == null || p.Pfn != part.FirstPfn + i).Any())
                        throw new InvalidDataException("Windows returned an incomplete group of page frames.");
                    return pages;
                }).ToArray());
                if (generation != pageGeneration) return;
                foreach (var result in results)
                {
                    observations.RecordPages(result);
                    foreach (RamPage page in result)
                    {
                        int tile = view.IndexOf(page.Pfn);
                        if (details[tile] == null || view.PagesPerTile == 1 || page.Pfn == preferredPfn)
                            details[tile] = page;
                    }
                }
                Repaint();
                int inspected = results.Sum(batch => batch.Length);
                SetText("MapStatus", Number(inspected) + (inspected == 1 ? " physical page" : " physical pages") +
                    " inspected at " + DateTime.Now.ToLongTimeString());
            }
            catch (Exception ex)
            {
                if (generation == pageGeneration) SetText("MapStatus", ex.Message);
            }
            finally { querySlot.Release(); }
        }

        private void CancelScan()
        {
            if (scanStop == null || scanStop.IsCancellationRequested) return;
            scanStop.Cancel();
            Element<Button>("CancelScan").IsEnabled = false;
        }

        private void UpdateScanButtons()
        {
            Element<Button>("Scan").IsEnabled = active && view != null && scanStop == null;
            Show("CancelScan", scanStop != null);
            Element<Button>("CancelScan").IsEnabled = scanStop != null && !scanStop.IsCancellationRequested;
        }

        private async void ScanAll()
        {
            if (!active || view == null || scanStop != null) return;
            var stop = new CancellationTokenSource();
            scanStop = stop;
            var target = scanning = observations;
            var scanRanges = ranges;
            long total = atlas.PageCount, completed = 0;
            int generation = refreshGeneration;
            var progress = Element<ProgressBar>("ScanProgress");
            progress.Value = 0;
            Show("ScanProgress", true);
            Notice("ScanStatus", "Scanning 0 of " + Number(total) + " installed pages…");
            UpdateScanButtons();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            timer.Tick += delegate {
                if (generation != refreshGeneration) return;
                long n = Interlocked.Read(ref completed);
                progress.Value = (double)n / total;
                SetText("ScanStatus", (stop.IsCancellationRequested ? "Stopping" : "Scanning") +
                        " · " + Number(n) + " of " + Number(total) + " installed pages");
                Repaint();
            };
            timer.Start();
            string status;
            try
            {
                await Task.Run(() => scanMemory(target, scanRanges, stop.Token, n => Interlocked.Exchange(ref completed, n)));
                status = "Scan complete";
            }
            catch (OperationCanceledException) { status = "Scan cancelled"; }
            catch (Exception ex) { status = "Scan stopped · " + ex.Message; }
            finally
            {
                timer.Stop();
                scanning = null;
                if (target != observations) target.Dispose();
                scanStop = null;
                stop.Dispose();
                UpdateScanButtons();
            }
            if (generation != refreshGeneration) return;
            Show("ScanProgress", false);
            SetText("ScanStatus", status + " · " + Number(Interlocked.Read(ref completed)) + " of " + Number(total) +
                    " installed pages · " + DateTime.Now.ToLongTimeString());
            Repaint();
        }

        private void Repaint()
        {
            if (view == null) return;
            for (int i = 0; i < cells.Length; i++)
            {
                var tile = view.Tiles[i];
                RamPage detail = details[i];
                if (detail != null && tile.PageCount == 1) { cells[i].Paint(Fill(detail.Kind), Describe(detail)); continue; }
                long gap = tile.PageCount - tile.InstalledPages;
                string address = "PFN " + Number(tile.FirstPfn) + (tile.PageCount == 1 ? "" : " – " + Number(tile.LastPfn));
                if (tile.InstalledPages == 0) { cells[i].Paint(Gap, address + " · Address gap"); continue; }
                var summary = observations.GetSummary(tile.FirstPfn, tile.PageCount);
                var labels = new List<string>();
                var bands = new List<KeyValuePair<SolidColorBrush, long>>();
                if (view.PagesPerTile > 1) labels.Add(Number(tile.InstalledPages) + " installed pages");
                foreach (RamPageKind kind in Kinds)
                {
                    long n = summary.Count(kind);
                    if (n == 0) continue;
                    bands.Add(new KeyValuePair<SolidColorBrush, long>(Fill(kind), n));
                    labels.Add(KindLabel(kind) + (tile.PageCount == 1 ? "" : " " + Number(n)));
                }
                long unseen = tile.InstalledPages - summary.ObservedPages;
                if (unseen > 0)
                {
                    bands.Add(new KeyValuePair<SolidColorBrush, long>(Unscanned, unseen));
                    labels.Add(tile.PageCount == 1 ? "Unscanned" : Number(unseen) + " unscanned");
                }
                if (gap > 0)
                {
                    bands.Add(new KeyValuePair<SolidColorBrush, long>(Gap, gap));
                    labels.Add(Number(gap) + " in address gaps");
                }
                cells[i].Paint(BandBrush(bands, tile.PageCount), address + " · " + String.Join(" · ", labels));
            }
            UpdateInspector();
        }

        private static Brush BandBrush(List<KeyValuePair<SolidColorBrush, long>> bands, long span)
        {
            if (bands.Count == 1) return bands[0].Key;
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            long used = 0;
            foreach (var band in bands)
            {
                brush.GradientStops.Add(new GradientStop(band.Key.Color, (double)used / span));
                used += band.Value;
                brush.GradientStops.Add(new GradientStop(band.Key.Color, (double)used / span));
            }
            brush.Freeze();
            return brush;
        }

        private void UpdateInspector()
        {
            int i = Element<ListBox>("Tiles").SelectedIndex;
            bool selected = view != null && i >= 0 && i < view.Tiles.Length && i < cells.Length;
            Element<Button>("ZoomIn").IsEnabled = selected && view.Tiles[i].InstalledPages > 0;
            string caption = selected ? cells[i].Description : "";
            if (selected && view.PagesPerTile > 1 && view.Tiles[i].PageCount > 1 && details[i] != null)
                caption += Environment.NewLine + Describe(details[i]);
            SetText("Inspector", caption);
        }

        private void MoveSelection(object sender, KeyEventArgs e)
        {
            if (view == null || e.KeyboardDevice.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Enter) { e.Handled = true; if (!e.IsRepeat) OpenSelection(); return; }
            var tiles = Element<ListBox>("Tiles");
            int index = tiles.SelectedIndex;
            if (e.Key == Key.Left && index == 0 && view.FirstPfn > 0)
            {
                long pfn = view.FirstPfn - 1;
                OpenWindow(atlas.ViewAt(pfn, view.Layer, mapLayout), pfn, true, true);
            }
            else if (e.Key == Key.Right && index == cells.Length - 1 && view.EndPfn < atlas.EndPfn)
                OpenWindow(atlas.ViewAt(view.EndPfn, view.Layer, mapLayout), view.EndPfn, true, true);
            else
            {
                switch (e.Key)
                {
                    case Key.Left: --index; break;
                    case Key.Right: ++index; break;
                    case Key.Up: index -= mapLayout.Columns(view.Layer); break;
                    case Key.Down: index += mapLayout.Columns(view.Layer); break;
                    case Key.Home: index = 0; break;
                    case Key.End: index = cells.Length - 1; break;
                    default: return;
                }
                tiles.SelectedIndex = Math.Max(0, Math.Min(index, cells.Length - 1));
                FocusSelection();
            }
            e.Handled = true;
        }

        private void FocusSelection()
        {
            var tiles = Element<ListBox>("Tiles");
            tiles.UpdateLayout();
            var item = tiles.ItemContainerGenerator.ContainerFromIndex(tiles.SelectedIndex) as ListBoxItem;
            if (item != null) item.Focus();
        }

        private static string KindLabel(RamPageKind kind)
        {
            return kind == RamPageKind.Available ? "Free / zeroed" : kind == RamPageKind.File ? "File-backed" :
                kind == RamPageKind.Unknown ? "Unknown use" : kind.ToString();
        }

        private void AddLegend(string label, Brush brush)
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 2) };
            group.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = brush });
            group.Children.Add(new TextBlock { Text = label, FontSize = 11, Margin = new Thickness(4, 0, 0, 0) });
            Element<WrapPanel>("Legend").Children.Add(group);
        }

        private static string Describe(RamPage page)
        {
            return "PFN " + Number(page.Pfn) + "   ·   " + page.Use + "   ·   " + page.State +
                   "   ·   " + page.Owner + (page.ProcessId.HasValue ? " (PID " + page.ProcessId.Value + ")" : "");
        }

        private static SolidColorBrush Fill(RamPageKind kind)
        {
            switch (kind)
            {
                case RamPageKind.Process: return Brushes.Teal;
                case RamPageKind.Kernel: return Brushes.SlateBlue;
                case RamPageKind.File: return Brushes.SteelBlue;
                case RamPageKind.Available: return Brushes.DarkSeaGreen;
                case RamPageKind.Other: return Brushes.Peru;
                default: return Brushes.MediumVioletRed;
            }
        }

        private static string Number(long value) { return value.ToString("N0", CultureInfo.InvariantCulture); }

        private static string Size(double bytes)
        {
            double value = bytes;
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB", "ZiB" };
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1) { value /= 1024; ++unit; }
            return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit];
        }

        private T Element<T>(string name) where T : FrameworkElement { return (T)layout.FindName(name); }
        private void ButtonClick(string name, Action action) { Element<Button>(name).Click += delegate { action(); }; }
        private void SetText(string name, string value) { Element<TextBlock>(name).Text = value; }
        private void Show(string name, bool visible) { Element<FrameworkElement>(name).Visibility = visible ? Visibility.Visible : Visibility.Collapsed; }
        private void Notice(string name, string value) { SetText(name, value); Show(name, !String.IsNullOrEmpty(value)); }
    }
}
