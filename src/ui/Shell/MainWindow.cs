// SPDX-License-Identifier: GPL-3.0-only
// Project attribution is recorded in NOTICE and displayed in About Sector Atlas.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace DiskMap
{
    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            new Application().Run(new MainWindow());
        }
    }

    public sealed partial class MainWindow : Window
    {
        private readonly FrameworkElement layout;
        private static readonly CultureInfo NumberCulture = CultureInfo.InvariantCulture;
        private static readonly Dictionary<string, Brush> Palette = new Dictionary<string, Brush>();
        private enum WorkspaceView { Disk, Ram }
        private WorkspaceView workspace;
        private bool hasAdministratorAccess;
        private RamView ramView;
        private bool showingPhysical { get { return workspace == WorkspaceView.Disk; } }

        public MainWindow() : this(new NativeSectorBackend()) { }

        internal MainWindow(ISectorBackend backend)
        {
            this.backend = backend;
            Title = "Sector Atlas — Disk and memory explorer";
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            MinWidth = 880;
            MinHeight = 480;
            Width = Math.Min(1210, SystemParameters.WorkArea.Width);
            Height = Math.Min(810, SystemParameters.WorkArea.Height);

            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DiskMap.MainWindow.xaml"))
                layout = (FrameworkElement)XamlReader.Load(stream);
            Content = layout;
            bool elevated;
            int elevationError = ProcessAccess.DmGetProcessElevation(out elevated);
            ShowProcessAccess(elevationError, elevated);
            OnClick("RamButton", delegate { ShowWorkspace(WorkspaceView.Ram); });
            OnClick("AboutButton", delegate { new AboutWindow(this).ShowDialog(); });
            KeyDown += delegate(object sender, KeyEventArgs args) {
                if (workspace == WorkspaceView.Ram && args.Key == Key.Escape && args.KeyboardDevice.Modifiers == ModifierKeys.None &&
                    !args.IsRepeat && !ramView.IsKeyboardFocusWithin) args.Handled = ramView.GoBack();
            };
            Closed += delegate { if (ramView != null) ramView.Close(); };
            InitializePhysicalView();
        }

        private T Element<T>(string name) where T : FrameworkElement
        {
            return (T)layout.FindName(name);
        }

        private void Text(string name, string value)
        {
            Element<TextBlock>(name).Text = value;
        }

        internal void ShowProcessAccess(int error, bool elevated)
        {
            hasAdministratorAccess = error == 0 && elevated;
            var rawRead = Element<ComboBoxItem>("RawReadMethod");
            rawRead.IsEnabled = hasAdministratorAccess;
            rawRead.ToolTip = hasAdministratorAccess ? "Read sector bytes into memory." :
                "Open Sector Atlas (Admin) to read raw sector bytes.";
            if (!hasAdministratorAccess) Element<ComboBox>("SectorCheckModePicker").SelectedIndex = 0;
            var label = Element<TextBlock>("ProcessAccessLabel");
            label.Text = error != 0 ? "Access unknown" : elevated ? "Administrator" : "Standard access";
            label.Foreground = Ink(error == 0 && elevated ? "#FFD38A" : "#BDD1C9");
            string detail = error != 0 ? "Windows could not check this process token. " +
                new Win32Exception(error).Message + " (Win32 " + error + ")." :
                elevated ? "This instance of Sector Atlas is running with administrator privileges." :
                "This instance of Sector Atlas is running without administrator privileges.";
            label.ToolTip = detail;
            AutomationProperties.SetName(label, "Sector Atlas access level: " + label.Text);
            AutomationProperties.SetHelpText(label, detail);
            if (page != null) UpdateOwnershipForPage();
        }

        private void OnClick(string name, Action action)
        {
            Element<Button>(name).Click += delegate { action(); };
        }

        private static Brush Ink(string hex)
        {
            Brush brush;
            if (!Palette.TryGetValue(hex, out brush))
            {
                brush = (Brush)new BrushConverter().ConvertFromString(hex);
                brush.Freeze();
                Palette.Add(hex, brush);
            }
            return brush;
        }

        private static string Number(long value)
        {
            return value.ToString("N0", NumberCulture);
        }

        private static string Size(long bytes)
        {
            return ByteSize.Format(bytes);
        }

        private void ShowTileSize(string valueName, string captionName, long sectors, long bytesPerSector, bool clipped)
        {
            const long mebibyte = 1024 * 1024, gibibyte = 1024 * mebibyte;
            long bytes = checked(sectors * bytesPerSector);
            string value = bytes >= gibibyte ? ((decimal)bytes / gibibyte).ToString("0.##", NumberCulture) + " GiB" : Size(bytes);
            string caption = clipped ? "Selected tile" : "Per tile";
            if (bytes < mebibyte)
                caption += " · " + ((decimal)bytes / mebibyte).ToString("0.######", NumberCulture) + " MiB";
            Text(valueName, value);
            Text(captionName, caption);
            var indicator = Element<TextBlock>(valueName);
            indicator.ToolTip = Number(bytes) + " bytes · " + Number(sectors) + (sectors == 1 ? " sector" : " sectors");
            AutomationProperties.SetName(indicator, caption + ", " + value);
        }

        private void FormatTab(string name, bool selected)
        {
            Button tab = Element<Button>(name);
            tab.Background = selected ? Brushes.White : Brushes.Transparent;
            tab.BorderBrush = selected ? Ink("#CAD8CF") : Brushes.Transparent;
            tab.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            tab.Foreground = Ink(selected ? "#1E5146" : "#546762");
            AutomationProperties.SetItemStatus(tab, selected ? "Selected" : "");
        }
    }
}
