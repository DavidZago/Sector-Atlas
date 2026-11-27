using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskMap
{
    public sealed class BlockIntervalSlider : FrameworkElement
    {
        private enum Part { None, First, Last, Interval }
        private const double ThumbOffset = 7;
        private const double ThumbRadius = 5;
        private const double Padding = 15;
        private static readonly Brush Track = new SolidColorBrush(Color.FromRgb(213, 225, 219));
        private static readonly Brush Band = new SolidColorBrush(Color.FromRgb(35, 134, 120));
        private static readonly Pen ThumbPen = new Pen(Band, 2);
        private static readonly Pen FocusPen = new Pen(new SolidColorBrush(Color.FromRgb(20, 72, 63)), 1);

        private Part active = Part.First;
        private Part dragging;
        private double startX;
        private int startFirst, startLast, maximum = 1;

        static BlockIntervalSlider()
        {
            Track.Freeze();
            Band.Freeze();
            ThumbPen.Freeze();
            FocusPen.Freeze();
        }

        public BlockIntervalSlider()
        {
            First = Last = 1;
            Height = 31;
            Focusable = true;
            ClipToBounds = true;
            Cursor = Cursors.SizeWE;
            ToolTip = "Drag a handle to resize or the selected interval to move it.";
            AutomationProperties.SetHelpText(this, "Left and Right adjust the active endpoint. Space switches endpoints. Shift with Left or Right moves both.");
            UpdateName();
        }

        public int First { get; private set; }
        public int Last { get; private set; }
        public event EventHandler RangeChanged;

        public void SetRange(int maximum, int first, int last)
        {
            if (maximum < 1) throw new ArgumentOutOfRangeException("maximum");
            if (first < 1 || first > maximum) throw new ArgumentOutOfRangeException("first");
            if (last < first || last > maximum) throw new ArgumentOutOfRangeException("last");
            if (this.maximum == maximum && First == first && Last == last) return;
            if (IsMouseCaptured) ReleaseMouseCapture();
            this.maximum = maximum;
            First = first;
            Last = last;
            UpdateName();
            InvalidateVisual();
        }

        private double TrackWidth { get { return Math.Max(0, ActualWidth - 2 * Padding); } }

        private double Position(int value)
        {
            if (maximum == 1) return ActualWidth / 2;
            return Padding + TrackWidth * (value - 1) / (maximum - 1);
        }

        private int BlockDelta(double pixels)
        {
            if (TrackWidth == 0) return 0;
            double fraction = Math.Max(-1, Math.Min(1, pixels / TrackWidth));
            return (int)Math.Round(fraction * (maximum - 1), MidpointRounding.AwayFromZero);
        }

        private static int Clamp(int value, int minimum, int maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }

        private void Change(int first, int last)
        {
            if (First == first && Last == last) return;
            First = first;
            Last = last;
            UpdateName();
            InvalidateVisual();
            EventHandler changed = RangeChanged;
            if (changed != null) changed(this, EventArgs.Empty);
        }

        private void UpdateName()
        {
            AutomationProperties.SetName(this, String.Format("Block interval {0:N0} through {1:N0} of {2:N0}. Active endpoint: {3}.",
                First, Last, maximum, active == Part.First ? "first" : "last"));
        }

        protected override AutomationPeer OnCreateAutomationPeer() { return new FrameworkElementAutomationPeer(this); }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            double y = ActualHeight / 2;
            double left = Position(First) - ThumbOffset;
            double right = Position(Last) + ThumbOffset;
            if (maximum > 1)
                dc.DrawRoundedRectangle(Track, null, new Rect(Padding - ThumbOffset, y - 3, TrackWidth + 2 * ThumbOffset, 6), 3, 3);
            dc.DrawRoundedRectangle(Band, null, new Rect(left, y - 3, right - left, 6), 3, 3);
            dc.DrawEllipse(Brushes.White, ThumbPen, new Point(left, y), ThumbRadius, ThumbRadius);
            dc.DrawEllipse(Brushes.White, ThumbPen, new Point(right, y), ThumbRadius, ThumbRadius);
            if (IsKeyboardFocused)
                dc.DrawEllipse(null, FocusPen, new Point(active == Part.First ? left : right, y), ThumbRadius + 3, ThumbRadius + 3);
        }

        private void BeginDrag(double x)
        {
            double leftThumb = Position(First) - ThumbOffset;
            double rightThumb = Position(Last) + ThumbOffset;
            if (x <= leftThumb + ThumbRadius)
            {
                dragging = active = Part.First;
                if (x < leftThumb - ThumbRadius - 2)
                    Change(Clamp(1 + BlockDelta(x - Padding), 1, Last), Last);
            }
            else if (x >= rightThumb - ThumbRadius)
            {
                dragging = active = Part.Last;
                if (x > rightThumb + ThumbRadius + 2)
                    Change(First, Clamp(1 + BlockDelta(x - Padding), First, maximum));
            }
            else dragging = Part.Interval;
            startX = x;
            startFirst = First;
            startLast = Last;
            UpdateName();
            InvalidateVisual();
        }

        private void MovePart(Part part, int first, int last, int delta)
        {
            switch (part)
            {
                case Part.First:
                    Change(first + Clamp(delta, 1 - first, last - first), last);
                    break;
                case Part.Last:
                    Change(first, last + Clamp(delta, first - last, maximum - last));
                    break;
                case Part.Interval:
                    delta = Clamp(delta, 1 - first, maximum - last);
                    Change(first + delta, last + delta);
                    break;
            }
        }

        private void DragTo(double x)
        {
            MovePart(dragging, startFirst, startLast, BlockDelta(x - startX));
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Focus();
            if (CaptureMouse()) BeginDrag(e.GetPosition(this).X);
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (IsMouseCaptured && dragging != Part.None) DragTo(e.GetPosition(this).X);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!IsMouseCaptured) return;
            DragTo(e.GetPosition(this).X);
            ReleaseMouseCapture();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            dragging = Part.None;
        }

        protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnIsKeyboardFocusedChanged(e);
            InvalidateVisual();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            ModifierKeys modifiers = e.KeyboardDevice.Modifiers;
            if (modifiers != ModifierKeys.None && modifiers != ModifierKeys.Shift) return;
            if (e.Key == Key.Space && modifiers == ModifierKeys.None)
            {
                if (!e.IsRepeat) active = active == Part.First ? Part.Last : Part.First;
                UpdateName();
                InvalidateVisual();
            }
            else if (e.Key == Key.Left || e.Key == Key.Right)
                MovePart(modifiers == ModifierKeys.Shift ? Part.Interval : active, First, Last, e.Key == Key.Left ? -1 : 1);
            else return;
            e.Handled = true;
        }
    }
}
