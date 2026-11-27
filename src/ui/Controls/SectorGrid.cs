using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskMap
{
    public sealed class SectorGrid : FrameworkElement
    {
        private struct Cell
        {
            public long FirstLba;
            public long LastLba;
            public string State;
            public CellCheckCounts Checks;
            public Brush Fill;
            public bool ContainsMft;
            public long FreeClusters;
            public bool SeparateRows;
        }

        private static readonly SolidColorBrush Unknown = CreateBrush(220, 230, 227);
        private static readonly SolidColorBrush Verified = CreateBrush(162, 212, 245);
        internal static readonly SolidColorBrush FreeCluster = CreateBrush(177, 228, 184);
        private static readonly SolidColorBrush Readable = CreateBrush(30, 76, 138);
        private static readonly SolidColorBrush VerifyFailed = CreateBrush(247, 167, 166);
        private static readonly SolidColorBrush Unreadable = CreateBrush(151, 39, 51);
        private static readonly Brush VerifiedOnFree = Split(Verified, FreeCluster, .5);
        private static readonly Brush ReadableOnFree = Split(Readable, FreeCluster, .5);
        private static readonly Brush VerifyFailedOnFree = Split(VerifyFailed, FreeCluster, .5);
        private static readonly Brush UnreadableOnFree = Split(Unreadable, FreeCluster, .5);
        private static readonly Brush OutsideRange = CreateBrush(244, 246, 244);
        private static readonly Brush ExcludedOverlay = CreateBrush(251, 253, 252, 175);
        private static readonly Pen Selection = CreatePen(CreateBrush(20, 46, 46), 1.75);
        private static readonly Pen Hover = CreatePen(CreateBrush(73, 94, 91), 1);
        private static readonly Pen InnerRing = CreatePen(Brushes.White, 1);
        private static readonly Typeface TileTypeface = new Typeface("Segoe UI");
        private static readonly Brush TileText = CreateBrush(28, 53, 50);
        private static readonly Brush MftColor = CreateBrush(255, 181, 48);
        private static readonly Pen MftEdge = CreatePen(CreateBrush(120, 81, 20), .7);

        private Cell[] cells = new Cell[0];
        private int fixedRows;
        private int fixedColumns;
        private int firstIncluded;
        private int lastIncluded = -1;
        private int selectedIndex = -1;
        private int hoverIndex = -1;
        private long lastClickedFirst = -1;
        private long lastClickedLast = -1;
        private readonly TextBlock tipText = new TextBlock { MaxWidth = 540, TextWrapping = TextWrapping.Wrap };
        private readonly ToolTip cellTip = new ToolTip();
        private Func<long, long, bool> mftIntersects;
        private Func<long, long, long> countFreeClusters;
        private Func<long, string> ownerText;
        private bool[] fileMatches;
        private Brush fileColor;
        private string fileLabel;

        public SectorGrid()
        {
            Focusable = true;
            ClipToBounds = true;
            Cursor = Cursors.Hand;
            ToolTipService.SetInitialShowDelay(this, 350);
            cellTip.Content = tipText;
            AutomationProperties.SetHelpText(this, "Left and Right move one logical sector. Up and Down move by a row of tiles. Home and End select the first and last visible tiles. Enter or double-click opens a tile. Ctrl+Enter checks the selected range.");
            UpdateSelectionName();
        }

        public event EventHandler SelectionChanged;
        public event EventHandler ActivateCell;
        public event EventHandler ReadPageRequested;
        public event Action<int> HorizontalSectorRequested;

        public int SelectedIndex
        {
            get { return selectedIndex; }
            set
            {
                int index = ClampSelection(value);
                if (selectedIndex == index) return;
                selectedIndex = index;
                UpdateSelectionName();
                InvalidateVisual();
                EventHandler changed = SelectionChanged;
                if (changed != null) changed(this, EventArgs.Empty);
            }
        }

        // Each pair specifies an inclusive logical sector range. Snapshot all three
        // arrays before publishing so an in-progress refresh cannot mix two pages.
        public void SetCells(long[] firstLbas, long[] lastLbas, string[] states)
        {
            SetCells(firstLbas, lastLbas, states, 0, 0);
        }

        public void SetCells(long[] firstLbas, long[] lastLbas, string[] states, int rows, int columns)
        {
            SetCells(firstLbas, lastLbas, states, rows, columns, null);
        }

        internal void SetCells(long[] firstLbas, long[] lastLbas, string[] states, int rows, int columns, CellCheckCounts[] counts)
        {
            VerifyAccess();
            if (firstLbas == null) throw new ArgumentNullException("firstLbas");
            if (lastLbas == null) throw new ArgumentNullException("lastLbas");
            if (states == null) throw new ArgumentNullException("states");
            if (firstLbas.Length != lastLbas.Length || firstLbas.Length != states.Length)
                throw new ArgumentException("Each cell needs an initial LBA, a final LBA, and a state.");
            if (counts != null && counts.Length != states.Length)
                throw new ArgumentException("Each visible cell needs its own sector counts.", "counts");
            if (states.Length > 2048) throw new ArgumentOutOfRangeException("states", "A page can contain up to 2,048 cells.");
            if (rows != 0 || columns != 0)
            {
                long slots = (long)rows * columns;
                if (rows < 1 || columns < 1 || slots < states.Length || slots > 2048)
                    throw new ArgumentOutOfRangeException("rows", "The grid must hold all cells in 1 to 2,048 positions.");
            }

            Cell[] next = new Cell[states.Length];
            for (int i = 0; i < next.Length; ++i)
            {
                if (firstLbas[i] < 0 || lastLbas[i] < firstLbas[i])
                    throw new ArgumentException("Logical addresses must be nonnegative and the last LBA must equal or exceed the first.");
                StateBrush(states[i]);
                next[i] = new Cell {
                    FirstLba = firstLbas[i], LastLba = lastLbas[i],
                    State = states[i], Checks = counts == null ? new CellCheckCounts() : counts[i]
                };
            }

            cells = next;
            fileMatches = null;
            UpdateAllocationFlags();
            firstIncluded = 0;
            lastIncluded = next.Length - 1;
            fixedRows = rows;
            fixedColumns = columns;
            selectedIndex = ClampSelection(selectedIndex);
            UpdateSelectionName();
            UpdateHover(IsMouseOver ? HitIndex(Mouse.GetPosition(this)) : -1);
            InvalidateVisual();
        }

        private int ClampSelection(int index)
        {
            return cells.Length == 0 ? -1 : Math.Min(Math.Max(index, 0), cells.Length - 1);
        }

        // Marks refer to the cells from the last SetCells call, in display order.
        public void SetFileOverlay(bool[] matches, Brush color, string label)
        {
            VerifyAccess();
            if (matches != null && matches.Length != cells.Length)
                throw new ArgumentException("The file overlay needs one entry per visible cell.", "matches");
            if (matches != null && color == null) throw new ArgumentNullException("color");
            fileMatches = matches == null ? null : (bool[])matches.Clone();
            fileColor = color;
            fileLabel = label;
            UpdateSelectionName();
            if (hoverIndex >= 0) UpdateHover(hoverIndex);
            InvalidateVisual();
        }

        public bool IsFileMarked(int index)
        {
            return fileMatches != null && index >= 0 && index < fileMatches.Length && fileMatches[index];
        }

        // Inclusive, zero-based indices in the current SetCells snapshot.
        public void SetIncludedCells(int first, int last)
        {
            VerifyAccess();
            if (cells.Length == 0) return;
            if (first < 0 || first > last || last >= cells.Length)
                throw new ArgumentOutOfRangeException("first", "The interval must lie within the active cells.");
            if (first == firstIncluded && last == lastIncluded) return;
            firstIncluded = first;
            lastIncluded = last;
            UpdateSelectionName();
            if (hoverIndex >= 0) UpdateHover(hoverIndex);
            InvalidateVisual();
        }

        internal static SolidColorBrush StateBrush(string state)
        {
            switch (state)
            {
                case "Unknown": case "Unsupported": case "Restricted": case "Error": case "Partial": return Unknown;
                case "Readable": return Readable;
                case "Verified": return Verified;
                case "Verify failed": return VerifyFailed;
                case "Unreadable": return Unreadable;
                default: throw new ArgumentException("Unrecognized sector state: " + state, "states");
            }
        }

        internal static Brush FreeCheckedBrush(string state)
        {
            switch (state)
            {
                case "Readable": return ReadableOnFree;
                case "Verified": return VerifiedOnFree;
                case "Unreadable": return UnreadableOnFree;
                case "Verify failed": return VerifyFailedOnFree;
                default: return FreeCluster;
            }
        }

        private static LinearGradientBrush HorizontalBands()
        {
            return new LinearGradientBrush { StartPoint = new Point(0, .5), EndPoint = new Point(1, .5) };
        }

        private static void AddBand(LinearGradientBrush brush, SolidColorBrush color, double left, double right)
        {
            if (right <= left) return;
            brush.GradientStops.Add(new GradientStop(color.Color, left));
            brush.GradientStops.Add(new GradientStop(color.Color, right));
        }

        private static Brush Split(SolidColorBrush left, SolidColorBrush right, double split)
        {
            if (split <= 0) return right;
            if (split >= 1) return left;
            var brush = HorizontalBands();
            AddBand(brush, left, 0, split);
            AddBand(brush, right, split, 1);
            brush.Freeze();
            return brush;
        }

        private static Brush CheckBands(CellCheckCounts checks, double widthPerSector, SolidColorBrush remainder)
        {
            double verifiedEnd = Math.Min(1, checks.Verified * widthPerSector);
            double readableEnd = Math.Min(1, verifiedEnd + checks.Readable * widthPerSector);
            double verifyFailedEnd = Math.Min(1, readableEnd + checks.VerifyFailed * widthPerSector);
            double unreadableEnd = Math.Min(1, verifyFailedEnd + checks.Unreadable * widthPerSector);
            var brush = HorizontalBands();
            AddBand(brush, Verified, 0, verifiedEnd);
            AddBand(brush, Readable, verifiedEnd, readableEnd);
            AddBand(brush, VerifyFailed, readableEnd, verifyFailedEnd);
            AddBand(brush, Unreadable, verifyFailedEnd, unreadableEnd);
            AddBand(brush, remainder, unreadableEnd, 1);
            brush.Freeze();
            return brush;
        }

        private static Brush TileFill(ref Cell cell, double freeShare)
        {
            var solid = StateBrush(cell.State);
            cell.SeparateRows = false;
            if (cell.State != "Partial" ||
                (cell.Checks.Verified == 0 && cell.Checks.Readable == 0 && cell.Checks.VerifyFailed == 0 && cell.Checks.Unreadable == 0))
            {
                if (freeShare == 0) return solid;
                if (freeShare == 1) return FreeCheckedBrush(cell.State);
                return Split(solid, FreeCluster, 1 - freeShare * (solid == Unknown ? 1 : .5));
            }

            double sectors = (cell.LastLba - cell.FirstLba) + 1d;
            if (freeShare == 1) return CheckBands(cell.Checks, .5 / sectors, FreeCluster);
            Brush checks = CheckBands(cell.Checks, 1 / sectors, Unknown);
            if (freeShare == 0) return checks;

            // Counts alone cannot tell which individual results overlapped a free cluster.
            // Keep both measured distributions exact by giving each its own row.
            cell.SeparateRows = true;
            var drawing = new DrawingGroup();
            using (var context = drawing.Open())
            {
                context.DrawRectangle(checks, null, new Rect(0, 0, 1, .5));
                context.DrawRectangle(Split(Unknown, FreeCluster, 1 - freeShare), null, new Rect(0, .5, 1, .5));
            }
            var rows = new DrawingBrush(drawing);
            rows.Freeze();
            return rows;
        }

        private static SolidColorBrush CreateBrush(byte red, byte green, byte blue, byte alpha = 255)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
            brush.Freeze();
            return brush;
        }

        private static Pen CreatePen(Brush brush, double width)
        {
            Pen pen = new Pen(brush, width);
            pen.Freeze();
            return pen;
        }

        private int ColumnCount()
        {
            if (fixedColumns > 0) return fixedColumns;
            if (cells.Length == 0 || ActualWidth == 0 || ActualHeight == 0) return 1;
            double ideal = Math.Sqrt(cells.Length * ActualWidth / ActualHeight);
            return (int)Math.Max(1, Math.Min(cells.Length, Math.Round(ideal)));
        }

        private int HitIndex(Point point)
        {
            if (cells.Length == 0 || point.X < 0 || point.Y < 0 || point.X >= ActualWidth || point.Y >= ActualHeight) return -1;
            int columns = ColumnCount();
            int rows = RowCount(columns);
            int row = (int)(point.Y * rows / ActualHeight);
            int column = (int)(point.X * columns / ActualWidth);
            int index = row * columns + column;
            return index < cells.Length ? index : -1;
        }

        private int RowCount(int columns)
        {
            return fixedRows > 0 ? fixedRows : (cells.Length + columns - 1) / columns;
        }

        protected override void OnRender(DrawingContext context)
        {
            base.OnRender(context);
            context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            if (cells.Length == 0 || ActualWidth <= 0 || ActualHeight <= 0) return;

            int columns = ColumnCount();
            int rows = RowCount(columns);
            double width = ActualWidth / columns;
            double height = ActualHeight / rows;
            double gap = Math.Min(3, Math.Min(width, height) * 0.22);
            double radius = Math.Min(2.4, Math.Min(width, height) * 0.15);
            int positions = fixedRows > 0 ? rows * columns : cells.Length;
            for (int index = 0; index < positions; ++index)
            {
                Rect rect = new Rect((index % columns) * width + gap / 2, (index / columns) * height + gap / 2,
                    width - gap, height - gap);
                Brush fill = index < cells.Length ? cells[index].Fill : OutsideRange;
                context.DrawRoundedRectangle(fill, null, rect, radius, radius);
                if (ClusterDetail && ClusterLabels != null && index < cells.Length && rect.Width >= 42 && rect.Height >= 20)
                {
                    Cell cell = cells[index];
                    long sectorOffset = (cell.FirstLba - ClusterLabels.FirstLba) % ClusterLabels.SectorsPerCluster;
                    Brush ink = LabelInk(cell);
                    string caption = rect.Width >= 76 ? "Sector " + sectorOffset : sectorOffset.ToString(CultureInfo.CurrentCulture);
                    double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                    var label = new FormattedText(caption, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, TileTypeface, 12, ink, dpi);
                    FormattedText address = null;
                    if (rect.Width >= 75 && rect.Height >= 46)
                    {
                        address = new FormattedText("LBA " + cell.FirstLba.ToString("N0", CultureInfo.CurrentCulture),
                            CultureInfo.CurrentCulture, FlowDirection.LeftToRight, TileTypeface, 11, ink, dpi);
                        if (address.Width + 8 > rect.Width) address = null;
                    }
                    double top = rect.Y + (rect.Height - label.Height - (address == null ? 0 : address.Height + 2)) / 2;
                    DrawCaption(context, cell, label, new Point(rect.X + (rect.Width - label.Width) / 2, top));
                    if (address != null)
                        DrawCaption(context, cell, address, new Point(rect.X + (rect.Width - address.Width) / 2, top + label.Height + 2));
                }
                else if (!ClusterDetail && ClusterLabels != null && ownerText != null && index < cells.Length &&
                    rect.Width >= 54 && rect.Height >= 19 && ClusterNumber(cells[index].FirstLba) == ClusterNumber(cells[index].LastLba))
                    DrawOwnerCaption(context, cells[index], rect);
                if (index < cells.Length && (index < firstIncluded || index > lastIncluded))
                    context.DrawRoundedRectangle(ExcludedOverlay, null, rect, radius, radius);
                if (index < cells.Length && cells[index].ContainsMft)
                {
                    double stripe = Math.Min(5, Math.Max(1.1, rect.Width * .30));
                    context.DrawRoundedRectangle(MftColor, MftEdge,
                        new Rect(rect.X + .35, rect.Y + .35, Math.Min(stripe, rect.Width), Math.Max(1, rect.Height - .7)), 1, 1);
                }
                if (IsFileMarked(index))
                {
                    double stripe = Math.Min(7, rect.Width * .46);
                    double edge = rect.Right - stripe;
                    if (rect.Width >= 12)
                        context.DrawRectangle(Brushes.White, null, new Rect(edge - 1, rect.Y, 1, rect.Height));
                    context.DrawRoundedRectangle(fileColor, null, new Rect(edge, rect.Y, stripe, rect.Height), 1, 1);
                }
                if ((index != selectedIndex && index != hoverIndex) || rect.Width <= 2 || rect.Height <= 2) continue;
                rect.Inflate(-0.9, -0.9);
                context.DrawRoundedRectangle(null, index == selectedIndex ? Selection : Hover, rect, radius, radius);
                if (index == selectedIndex && rect.Width > 4 && rect.Height > 4)
                {
                    rect.Inflate(-1.4, -1.4);
                    context.DrawRoundedRectangle(null, InnerRing, rect, radius / 2, radius / 2);
                }
            }
        }

        public bool ShowMacroBlockNumbers { get; set; }
        internal ClusterVolume ClusterLabels { get; set; }
        internal bool ClusterDetail { get; set; }
        internal string SelectedCellState { get { return selectedIndex < 0 ? "Unknown" : cells[selectedIndex].State; } }
        internal string SelectedCheckSummary { get { return selectedIndex < 0 ? "" : CheckSummary(cells[selectedIndex]); } }

        internal void SetOwnership(Func<long, long, bool> intersects, Func<long, string> owner, Func<long, long, long> freeCount)
        {
            mftIntersects = intersects;
            ownerText = owner;
            countFreeClusters = freeCount;
            UpdateAllocationFlags();
            UpdateSelectionName();
            if (hoverIndex >= 0) UpdateHover(hoverIndex);
            InvalidateVisual();
        }

        private long ClusterNumber(long lba)
        {
            return (lba - ClusterLabels.FirstLba) / ClusterLabels.SectorsPerCluster;
        }

        private void UpdateAllocationFlags()
        {
            for (int i = 0; i < cells.Length; ++i)
            {
                cells[i].ContainsMft = false;
                cells[i].FreeClusters = -1;
                double share = 0;
                if (ClusterLabels != null)
                {
                    long first = ClusterNumber(cells[i].FirstLba), last = ClusterNumber(cells[i].LastLba);
                    cells[i].ContainsMft = mftIntersects != null && mftIntersects(first, last);
                    long count = last - first + 1;
                    long free = countFreeClusters == null ? -1 : countFreeClusters(first, last);
                    if (free >= 0 && free <= count && !(cells[i].ContainsMft && free == count))
                    {
                        cells[i].FreeClusters = free;
                        share = (double)free / count;
                    }
                }
                cells[i].Fill = TileFill(ref cells[i], share);
            }
        }

        private static Brush LabelInk(Cell cell)
        {
            return cell.Fill == Readable || cell.Fill == Unreadable ? Brushes.White : TileText;
        }

        private static void DrawCaption(DrawingContext context, Cell cell, FormattedText text, Point at)
        {
            if (!(cell.Fill is SolidColorBrush))
                context.DrawRoundedRectangle(Brushes.White, null,
                    new Rect(at.X - 2, at.Y, text.Width + 4, text.Height), 2, 2);
            context.DrawText(text, at);
        }

        private void DrawOwnerCaption(DrawingContext context, Cell cell, Rect tile)
        {
            string name = ownerText(ClusterNumber(cell.FirstLba));
            if (String.IsNullOrEmpty(name)) return;
            int newline = name.IndexOf('\n');
            if (newline >= 0) name = name.Substring(0, newline).TrimEnd('\r');
            int slash = name.LastIndexOf('\\');
            if (slash >= 0 && slash < name.Length - 1) name = name.Substring(slash + 1);
            if (newline >= 0) name += " …";
            Brush ink = LabelInk(cell);
            var label = new FormattedText(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, TileTypeface, 11,
                ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            label.MaxTextWidth = tile.Width - 12;
            label.MaxLineCount = 1;
            label.Trimming = TextTrimming.CharacterEllipsis;
            DrawCaption(context, cell, label, new Point(tile.X + 7, tile.Y + (tile.Height - label.Height) / 2));
        }

        private static void AddCount(List<string> parts, long count, string label)
        {
            if (count > 0) parts.Add(count.ToString("N0", CultureInfo.CurrentCulture) + " " + label);
        }

        private static string CheckSummary(Cell cell)
        {
            var parts = new List<string>();
            AddCount(parts, cell.Checks.Verified, "verified");
            AddCount(parts, cell.Checks.Readable, "readable");
            AddCount(parts, cell.Checks.VerifyFailed, "failed verification");
            AddCount(parts, cell.Checks.Unreadable, "failed raw read");
            AddCount(parts, cell.Checks.Restricted, "restricted");
            AddCount(parts, cell.Checks.Unsupported, "unsupported");
            AddCount(parts, cell.Checks.Error, "other error");
            AddCount(parts, cell.Checks.Unknown, "unchecked");
            string counts = String.Join(", ", parts);
            if (parts.Count != 0) counts = "By sector, " + counts + ".";
            if (cell.SeparateRows) counts += " Top row shows sector checks. Bottom row shows free clusters in green.";
            return counts;
        }

        private string Describe(int index)
        {
            Cell cell = cells[index];
            string prefix = index < firstIncluded || index > lastIncluded ? "Outside selected interval · " : "";
            if (ShowMacroBlockNumbers)
                prefix += String.Format(CultureInfo.CurrentCulture, "Block {0:N0} · ", index + 1);
            if (IsFileMarked(index))
                prefix += String.IsNullOrEmpty(fileLabel) ? "Tracked file · " : "Tracked file " + fileLabel + " · ";
            if (ClusterLabels != null)
            {
                long first = ClusterNumber(cell.FirstLba);
                long last = ClusterNumber(cell.LastLba);
                prefix += first == last ? String.Format(CultureInfo.CurrentCulture, "Cluster {0:N0} · ", first)
                    : String.Format(CultureInfo.CurrentCulture, "Clusters {0:N0} – {1:N0} · ", first, last);
                if (cell.ContainsMft)
                    prefix += first == last ? "$MFT · " : "Includes $MFT clusters · ";
                if (cell.FreeClusters == last - first + 1 && (first != last || ownerText == null))
                    prefix += first == last ? "Free cluster · " : "All clusters free · ";
                else if (cell.FreeClusters > 0 && first != last)
                    prefix += String.Format(CultureInfo.CurrentCulture, "{0:N0} of {1:N0} clusters free · ", cell.FreeClusters, last - first + 1);
                if (ownerText != null && first == last)
                {
                    string owner = ownerText(first);
                    if (!String.IsNullOrEmpty(owner) && !(cell.ContainsMft && owner.EndsWith("\\$MFT", StringComparison.OrdinalIgnoreCase)))
                        prefix += owner + " · ";
                }
            }
            bool mixed = cell.State == "Partial";
            if (mixed) prefix += CheckSummary(cell) + " · ";
            string state = mixed ? "Mixed results" : cell.State;
            if (cell.FirstLba == cell.LastLba)
                return prefix + String.Format(CultureInfo.CurrentCulture, "LBA {0:N0} · {1}", cell.FirstLba, state);
            return prefix + String.Format(CultureInfo.CurrentCulture, "LBA {0:N0} – {1:N0} · {2}", cell.FirstLba, cell.LastLba, state);
        }

        private void UpdateSelectionName()
        {
            string name = ClusterLabels == null ? "Physical sector map" : "Volume cluster map";
            if (selectedIndex >= 0)
                name += String.Format(CultureInfo.CurrentCulture, ". Cell {0:N0} of {1:N0}. {2}",
                    selectedIndex + 1, cells.Length, Describe(selectedIndex));
            AutomationProperties.SetName(this, name);
        }

        protected override AutomationPeer OnCreateAutomationPeer()
        {
            return new FrameworkElementAutomationPeer(this);
        }

        private void UpdateHover(int index)
        {
            hoverIndex = index;
            if (index >= 0)
            {
                tipText.Text = Describe(index);
                ToolTip = cellTip;
            }
            else
            {
                cellTip.IsOpen = false;
                ToolTip = null;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = HitIndex(e.GetPosition(this));
            if (index == hoverIndex) return;
            UpdateHover(index);
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            UpdateHover(-1);
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            int index = HitIndex(e.GetPosition(this));
            if (index < 0) return;
            Focus();
            Cell cell = cells[index];
            bool doubleClick = e.ClickCount == 2 && cell.FirstLba == lastClickedFirst && cell.LastLba == lastClickedLast;
            lastClickedFirst = cell.FirstLba;
            lastClickedLast = cell.LastLba;
            SelectedIndex = index;
            if (doubleClick) ActivateSelection();
            e.Handled = true;
        }

        private void ActivateSelection()
        {
            EventHandler activate = ActivateCell;
            if (selectedIndex >= 0 && activate != null) activate(this, EventArgs.Empty);
        }

        public void MoveHorizontal(int direction)
        {
            if (direction != -1 && direction != 1) throw new ArgumentOutOfRangeException("direction");
            if (selectedIndex < 0) return;
            Action<int> move = HorizontalSectorRequested;
            if (move != null) move(direction);
            else SelectedIndex += direction;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (selectedIndex < 0) return;
            switch (e.Key)
            {
                case Key.Home: SelectedIndex = 0; break;
                case Key.End: SelectedIndex = cells.Length - 1; break;
                case Key.Left:
                case Key.Right:
                    if (e.KeyboardDevice.Modifiers != ModifierKeys.None) return;
                    MoveHorizontal(e.Key == Key.Left ? -1 : 1);
                    break;
                case Key.Up: SelectedIndex -= ColumnCount(); break;
                case Key.Down: SelectedIndex += ColumnCount(); break;
                case Key.Return:
                    if (!e.IsRepeat)
                    {
                        if (e.KeyboardDevice.Modifiers == ModifierKeys.Control)
                        {
                            EventHandler read = ReadPageRequested;
                            if (read != null) read(this, EventArgs.Empty);
                        }
                        else if (e.KeyboardDevice.Modifiers == ModifierKeys.None)
                            ActivateSelection();
                    }
                    break;
                default: return;
            }
            e.Handled = true;
        }
    }
}
