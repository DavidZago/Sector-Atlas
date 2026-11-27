using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private void UseTrackingDialog<T>(string buttonName, Action<T, FrameworkElement> interact) where T : Window
        {
            Exception error = null;
            bool opened = false;
            // ShowDialog pumps this dispatcher. Drive the real picker while the owning test window stays hidden.
            var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(delegate {
                var picker = application.Windows.OfType<T>().SingleOrDefault();
                if (picker == null) return;
                opened = true;
                try
                {
                    picker.Opacity = 0;
                    picker.ShowInTaskbar = false;
                    interact(picker, (FrameworkElement)picker.Content);
                }
                catch (Exception ex) { error = ex; }
                finally { if (picker.IsVisible) picker.Close(); }
            }));
            Click(buttonName);
            Check(opened, buttonName + " did not open its dialog.");
            if (error != null) throw new InvalidOperationException("The " + buttonName + " interaction failed.", error);
        }

        private void InvokePickerButton(Window picker, Button button)
        {
            Check(button.IsEnabled, "The picker disabled " + button.Name);
            var provider = (IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke);
            provider.Invoke();
            WaitFor(() => !picker.IsVisible, "Closing the dialog with " + button.Name);
        }

        private void CheckWindowsAppPicker()
        {
            int probes = backend.Calls, rangeProbes = backend.RangeCalls;
            var disk = backend.Disks[1];
            var volume = backend.EnumerateVolumes(disk)[0];
            backend.TrackedSnapshot = new TrackedFileMap(volume, disk.Number, disk.Length, disk.SectorBytes, 512,
                new[] { new FileMapRun(48, 1) }, new[] { new FileMapRun(volume.LbaAt(48), 1) }, 0, 0);
            const string originalPath = @"C:\fixture\original.exe";
            PickMapTarget(new TrackingSelection(originalPath, false));
            WaitFor(() => backend.LastTrackedPath == originalPath && grid.IsFileMarked(grid.SelectedIndex), "Existing EXE being tracked");

            var first = new WindowsAppEntry("Twin Editor", @"C:\first\editor.exe", null);
            var second = new WindowsAppEntry("Twin Editor", @"D:\second\editor.exe", null);
            var unavailable = new WindowsAppEntry("Web App", @"C:\fixture\web.url", "Windows reports a web link for this app.");
            backend.WindowsApps = new[] { first, second, unavailable };
            int previousTracks = backend.TrackingCalls, previousCatalogs = backend.CatalogCalls;
            Check(Find<Button>("TrackPathButton").IsEnabled && Find<Button>("ChooseWindowsAppButton").IsEnabled,
                "Both file and Windows app pickers must be available.");
            UseTrackingDialog<WindowsAppPicker>("ChooseWindowsAppButton", delegate(WindowsAppPicker picker, FrameworkElement content) {
                var results = (ListBox)content.FindName("AppResults");
                WaitFor(() => results.Items.Count == 2, "Loading only apps with trackable executables");
                Check(!results.Items.Contains(unavailable) && ((TextBlock)content.FindName("AppResultStatus")).Text == "2 apps",
                    "Unavailable apps must be excluded from the list and count.");
                var search = (TextBox)content.FindName("AppSearch");
                var accept = (Button)content.FindName("TrackSelectedApp");
                search.Text = "nO sUcH aPp";
                Check(results.Items.Count == 0 && !accept.IsEnabled, "An empty search retained a trackable selection.");
                search.Text = "web";
                Check(results.Items.Count == 0 && !accept.IsEnabled && ((TextBlock)content.FindName("AppDetails")).Text.Length == 0,
                    "Searching for an unavailable app should return no rows or selection.");
                InvokePickerButton(picker, (Button)content.FindName("CancelAppPicker"));
            });
            Check(backend.TrackingCalls == previousTracks && backend.LastTrackedPath == originalPath &&
                grid.IsFileMarked(grid.SelectedIndex) && Text("TrackedFileName") == "original.exe",
                "Cancel replaced the tracked file or cleared its marked sectors.");

            UseTrackingDialog<WindowsAppPicker>("ChooseWindowsAppButton", delegate(WindowsAppPicker picker, FrameworkElement content) {
                var results = (ListBox)content.FindName("AppResults");
                WaitFor(() => results.Items.Count == 2, "Reloading trackable Windows apps");
                ((TextBox)content.FindName("AppSearch")).Text = "tWiN";
                Check(results.Items.Count == 2, "Two apps with the same display name must remain selectable.");
                results.SelectedItem = second;
                Check(((TextBlock)content.FindName("AppDetails")).Text.Contains(second.ExecutablePath),
                    "The picker must distinguish duplicate app names by their locations.");
                InvokePickerButton(picker, (Button)content.FindName("TrackSelectedApp"));
            });
            WaitFor(() => backend.TrackingCalls == previousTracks + 1 && grid.IsFileMarked(grid.SelectedIndex),
                "Mapping the selected Windows app");
            Check(backend.LastTrackedPath == second.ExecutablePath, "The app picker tracked the wrong executable.");
            string trackedName = Text("TrackedFileName");
            Check(trackedName.Contains(second.Name) && trackedName.Contains("editor.exe"), "The tracker lost the Windows app name or executable.");
            Click("TrackedRefreshButton");
            WaitFor(() => backend.TrackingCalls == previousTracks + 2 && Find<Button>("TrackedRefreshButton").IsEnabled,
                "Refreshing the selected app");
            Check(backend.LastTrackedPath == second.ExecutablePath && Text("TrackedFileName") == trackedName,
                "Refreshing the file discarded its Windows app identity.");
            Check(backend.CatalogCalls == previousCatalogs + 2, "Each picker opening should request the current Windows catalog.");
            backend.WindowsApps = new[] { unavailable };
            UseTrackingDialog<WindowsAppPicker>("ChooseWindowsAppButton", delegate(WindowsAppPicker picker, FrameworkElement content) {
                WaitFor(() => ((TextBlock)content.FindName("AppResultStatus")).Text.Contains("No Windows apps with a local executable"),
                    "Completing a catalog containing only unavailable entries");
                Check(((ListBox)content.FindName("AppResults")).Items.Count == 0 && !((Button)content.FindName("TrackSelectedApp")).IsEnabled,
                    "An all-unavailable catalog should leave the list empty.");
                InvokePickerButton(picker, (Button)content.FindName("CancelAppPicker"));
            });
            Click("TrackedClearButton");
            CheckCalls(probes);
            Check(backend.RangeCalls == rangeProbes, "Choosing a Windows app issued raw disk probes.");
            Console.WriteLine("PASS  Choose app lists and searches only trackable apps. Duplicate names retain their exact paths and Cancel preserves the tracked file.");
        }
    }
}
