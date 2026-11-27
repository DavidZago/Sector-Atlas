using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;

namespace DiskMap
{
    internal sealed class WindowsAppPicker : Window
    {
        private readonly Func<CancellationToken, WindowsAppEntry[]> getApps;
        private readonly TextBox search;
        private readonly ListBox results;
        private readonly TextBlock status, details;
        private readonly Button track;
        private WindowsAppEntry[] entries;
        private CancellationTokenSource loading;

        internal WindowsAppEntry SelectedApp { get; private set; }

        internal WindowsAppPicker(Window owner, Func<CancellationToken, WindowsAppEntry[]> load)
        {
            if (load == null) throw new ArgumentNullException("load");
            getApps = load;
            Title = "Choose a Windows app";
            if (owner != null && owner.IsVisible) Owner = owner;
            WindowStartupLocation = Owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            MinWidth = 360;
            MinHeight = 280;
            Width = Math.Min(550, SystemParameters.WorkArea.Width);
            Height = Math.Min(490, SystemParameters.WorkArea.Height);

            FrameworkElement layout;
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DiskMap.WindowsAppPicker.xaml"))
                layout = (FrameworkElement)XamlReader.Load(stream);
            Content = layout;
            search = (TextBox)layout.FindName("AppSearch");
            results = (ListBox)layout.FindName("AppResults");
            status = (TextBlock)layout.FindName("AppResultStatus");
            details = (TextBlock)layout.FindName("AppDetails");
            track = (Button)layout.FindName("TrackSelectedApp");
            var ownerLayout = owner == null ? null : owner.Content as FrameworkElement;
            if (ownerLayout != null)
            {
                var buttonStyle = ownerLayout.TryFindResource(typeof(Button)) as Style;
                track.Style = buttonStyle;
                ((Button)layout.FindName("CancelAppPicker")).Style = buttonStyle;
            }
            search.TextChanged += delegate { FilterApps(); };
            search.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key != Key.Down || results.SelectedItem == null) return;
                var row = results.ItemContainerGenerator.ContainerFromItem(results.SelectedItem) as ListBoxItem;
                if (row != null) row.Focus();
                else results.Focus();
                e.Handled = true;
            };
            results.SelectionChanged += delegate { ShowSelection(); };
            results.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e) {
                var row = ItemsControl.ContainerFromElement(results, e.OriginalSource as DependencyObject) as ListBoxItem;
                if (e.ChangedButton == MouseButton.Left && row != null && row.IsSelected) AcceptSelection();
            };
            PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key != Key.Enter || (!search.IsKeyboardFocusWithin && !results.IsKeyboardFocusWithin)) return;
                e.Handled = true;
                AcceptSelection();
            };
            track.Click += delegate { AcceptSelection(); };
            Loaded += LoadApps;
            Closed += delegate { if (loading != null) loading.Cancel(); };
        }

        private async void LoadApps(object sender, RoutedEventArgs args)
        {
            Loaded -= LoadApps;
            search.Focus();
            using (var request = new CancellationTokenSource())
            {
                loading = request;
                try
                {
                    var found = await Task.Run(() => getApps(request.Token), request.Token);
                    if (request.IsCancellationRequested) return;
                    entries = found.Where(e => e.CanTrack).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(e => e.ExecutablePath, StringComparer.OrdinalIgnoreCase).ToArray();
                    FilterApps();
                }
                catch (Exception ex)
                {
                    if (!request.IsCancellationRequested) status.Text = "Could not list Windows apps. " + ex.Message;
                }
                finally { loading = null; }
            }
        }

        private void FilterApps()
        {
            if (entries == null) return;
            string query = search.Text.Trim();
            WindowsAppEntry[] filtered = query.Length == 0 ? entries : entries.Where(e =>
                e.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0).ToArray();
            var previous = results.SelectedItem as WindowsAppEntry;
            results.ItemsSource = filtered;
            results.SelectedItem = previous != null && filtered.Contains(previous) ? previous : filtered.FirstOrDefault();
            if (results.SelectedItem != null) results.ScrollIntoView(results.SelectedItem);
            status.Text = filtered.Length == 0 ? (entries.Length == 0 ? "No Windows apps with a local executable were found." : "No matching apps.") :
                filtered.Length.ToString("N0") + (filtered.Length == 1 ? " app" : " apps");
            ShowSelection();
        }

        private void ShowSelection()
        {
            var selected = results.SelectedItem as WindowsAppEntry;
            track.IsEnabled = selected != null;
            details.Text = selected == null ? String.Empty : selected.ExecutablePath;
        }

        private void AcceptSelection()
        {
            var selected = results.SelectedItem as WindowsAppEntry;
            if (selected == null || !selected.CanTrack) return;
            SelectedApp = selected;
            DialogResult = true;
        }
    }
}
