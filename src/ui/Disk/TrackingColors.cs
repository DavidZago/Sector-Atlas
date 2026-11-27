using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace DiskMap
{
    public sealed partial class MainWindow : Forms.IWin32Window
    {
        private Brush trackingMarkerBrush;
        internal Func<Color, Color?> PickTrackingColor { get; set; }

        IntPtr Forms.IWin32Window.Handle { get { return new WindowInteropHelper(this).Handle; } }

        private void InitializeTrackingColors()
        {
            var picker = Element<ComboBox>("TrackColorPicker");
            var custom = Element<ComboBoxItem>("TrackCustomColor");
            var edit = Element<Button>("EditTrackColorButton");
            trackingMarkerBrush = Ink((string)((ComboBoxItem)picker.SelectedItem).Tag);
            PickTrackingColor = ShowTrackingColorDialog;
            picker.SelectionChanged += delegate(object sender, SelectionChangedEventArgs args) {
                if (picker.SelectedItem == custom)
                {
                    picker.IsDropDownOpen = false;
                    if (!ChooseCustomTrackingColor())
                    {
                        picker.SelectedItem = args.RemovedItems.Count > 0 ? args.RemovedItems[0] : picker.Items[0];
                        return;
                    }
                    edit.Visibility = Visibility.Visible;
                }
                else
                {
                    var preset = picker.SelectedItem as ComboBoxItem;
                    if (preset == null) return;
                    trackingMarkerBrush = Ink((string)preset.Tag);
                    edit.Visibility = Visibility.Collapsed;
                }
                PaintTrackedFile();
            };
            edit.Click += delegate { if (ChooseCustomTrackingColor()) PaintTrackedFile(); };
        }

        private bool ChooseCustomTrackingColor()
        {
            var custom = Element<ComboBoxItem>("TrackCustomColor");
            var swatch = Element<Border>("TrackCustomSwatch");
            var initial = swatch.Background as SolidColorBrush ?? (SolidColorBrush)trackingMarkerBrush;
            Color? result = PickTrackingColor(initial.Color);
            if (!result.HasValue) return false;
            Color color = Color.FromRgb(result.Value.R, result.Value.G, result.Value.B);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            trackingMarkerBrush = swatch.Background = brush;
            string hex = String.Format("#{0:X2}{1:X2}{2:X2}", color.R, color.G, color.B);
            custom.Tag = hex;
            string detail = String.Format("{0} (R {1}, G {2}, B {3})", hex, color.R, color.G, color.B);
            custom.ToolTip = detail;
            AutomationProperties.SetHelpText(custom, detail);
            Element<Button>("EditTrackColorButton").ToolTip = "Edit " + detail;
            return true;
        }

        private Color? ShowTrackingColorDialog(Color initial)
        {
            using (var dialog = new Forms.ColorDialog {
                FullOpen = true, AnyColor = true, Color = System.Drawing.Color.FromArgb(initial.R, initial.G, initial.B)
            })
            {
                if (dialog.ShowDialog(this) != Forms.DialogResult.OK) return null;
                return Color.FromRgb(dialog.Color.R, dialog.Color.G, dialog.Color.B);
            }
        }
    }
}
