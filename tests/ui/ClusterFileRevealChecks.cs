using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskMap
{
    internal sealed partial class PhysicalViewerChecks
    {
        private static TextBlock FindFileCaption(DependencyObject node, string text)
        {
            var label = node as TextBlock;
            if (label != null && label.Text == text) return label;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); ++i)
            {
                var match = FindFileCaption(VisualTreeHelper.GetChild(node, i), text);
                if (match != null) return match;
            }
            return null;
        }

        private void ClickOwnerName(int index, string caption)
        {
            var list = Find<ListBox>("ClusterFileList");
            list.ScrollIntoView(list.Items[index]);
            var size = new Size(1210, 780);
            layout.Measure(size);
            layout.Arrange(new Rect(size));
            layout.UpdateLayout();
            var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
            var label = FindFileCaption(item, caption);
            Check(label != null, "Missing owner entry " + caption);
            for (int count = 1; count <= 2; ++count)
            {
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.MouseDownEvent };
                typeof(MouseButtonEventArgs).GetProperty("ClickCount").GetSetMethod(true).Invoke(click, new object[] { count });
                label.RaiseEvent(click);
                layout.UpdateLayout();
                Check(list.ItemContainerGenerator.ContainerFromIndex(index) == item,
                    "Selecting the clicked owner recycled its row before Explorer selection.");
            }
        }

        private void CheckClusterFileReveal()
        {
            bool elevated;
            int elevationError = ProcessAccess.DmGetProcessElevation(out elevated);
            var original = window.SelectFileInExplorer;
            var originalCopy = window.CopyFilePath;
            try
            {
                window.ShowProcessAccess(0, true);
                Discover();
                SelectDisk(1);
                Click("SectorModeButton");
                Click("ClusterModeButton");
                var files = Find<ListBox>("ClusterFileList");
                Find<Expander>("ClusterFileExpander").IsExpanded = true;
                WaitFor(() => files.Items.Count > 3 && files.Items[3].ToString().Contains("plan.txt"),
                    "The cluster file list loaded its named owner and alternate stream");
                string selected = null;
                int calls = 0;
                window.SelectFileInExplorer = path => { ++calls; selected = path; return 0; };
                using (var hold = new ManualResetEventSlim(false))
                {
                    backend.OwnerLookupStarted.Reset();
                    backend.HoldOwners = hold;
                    try
                    {
                        Jump("2048");
                        WaitFor(() => backend.OwnerLookupStarted.IsSet, "Holding the next owner lookup open");
                        files.SelectedIndex = 1;
                        Check(Text("FileRevealMessage").Contains("please be patient"),
                            "Selecting a row while it loads should ask the user to wait.");
                        ClickOwnerName(1, "Looking up file…");
                        Check(calls == 0 && Text("FileRevealMessage").Contains("please be patient"),
                            "Double-clicking a loading row should wait instead of reporting a missing file.");
                        Jump("3");
                        Check(Text("FileRevealMessage").Length == 0, "A new page kept the previous row’s pending message.");
                        Jump("3073");
                        ClickOwnerName(1025, "Looking up file…");
                    }
                    finally { hold.Set(); backend.HoldOwners = null; }
                    WaitFor(() => Text("SelectedClusterFile") == "Owner unavailable", "Completing the lookup without a file");
                }
                Check(calls == 0 && Text("FileRevealMessage").Length == 0,
                    "Completing an earlier lookup should clear the wait message without opening Explorer.");
                ClickOwnerName(1025, "Owner unavailable");
                Check(calls == 0 && Text("FileRevealMessage").Contains("no file"),
                    "A completed lookup with no owner should keep its normal message.");
                Jump("3");
                ClickOwnerName(3, @"C:\docs\plan.txt");
                Check(calls == 1 && selected == @"C:\docs\plan.txt", "Double-click did not select the clicked file in Explorer.");
                ClickOwnerName(3, @"C:\docs\data:notes");
                Check(calls == 2 && selected == @"C:\docs\data", "Double-click on the second owner did not reveal the named stream's base file.");
                ClickOwnerName(0, "Free cluster");
                Check(calls == 2 && Text("FileRevealMessage").Contains("no file"), "A free row attempted to reveal a file.");
                ClickOwnerName(6, @"C:\$MFTMirr");
                Check(calls == 2 && Text("FileRevealMessage").Contains("metadata"), "A metadata row attempted to reveal a file.");
                window.SelectFileInExplorer = path => unchecked((int)0x80070002);
                ClickOwnerName(3, @"C:\docs\plan.txt");
                Check(Text("FileRevealMessage").Contains("moved"), "A disappeared owner path lost its explanation.");

                int singles = backend.Calls, ranges = backend.RangeCalls;
                window.SelectFileInExplorer = path => { ++calls; selected = path; return 0; };
                string copied = null;
                window.CopyFilePath = path => { copied = path; };
                grid.SelectedIndex = 3;
                Click("ZoomFiner");
                var caption = Find<TextBlock>("SelectedClusterFile");
                var links = caption.Inlines.OfType<Hyperlink>().ToArray();
                Check(links.Length == 2 && Text("ClusterFileLabel") == "Owner of cluster 3",
                    "The sector inside a cluster should offer its allocation owners.");
                links[1].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
                Check(selected == @"C:\docs\data", "Opening a sector's named stream should select the base file in Explorer.");
                var copyButton = Find<Button>("CopySectorPath");
                Click(copyButton);
                var menu = copyButton.ContextMenu;
                ((MenuItem)menu.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.IsOpen = false;
                Check(copied == @"C:\docs\data:notes", "Copy path should keep the exact stream name.");
                Click("SectorModeButton");
                Jump((VolumeFirstLba + 3 * SectorsPerCluster + 2).ToString());
                WaitFor(() => caption.Inlines.OfType<Hyperlink>().Count() == 2,
                    "Resolve the selected physical sector to its containing volume and file");
                Check(Text("ClusterFileLabel") == "Owner of cluster 3", "A physical sector mislabeled cluster ownership as file data.");
                var oldLink = caption.Inlines.OfType<Hyperlink>().First();
                oldLink.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
                Check(selected == @"C:\docs\plan.txt", "The physical sector's owner link selected a different file.");
                Jump(SecondVolumeLba.ToString());
                WaitFor(() => caption.Inlines.OfType<Hyperlink>().Count() == 1, "Resolve the physical sector on another volume");
                Click(copyButton);
                Check(copied == @"D:\second-volume.bin", "The other volume's sector copied a stale path.");
                calls = 0;
                oldLink.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
                Jump("0");
                Check(calls == 0 && !caption.Inlines.OfType<Hyperlink>().Any() && copyButton.Visibility == Visibility.Collapsed &&
                    caption.Text.Contains("Outside"), "A sector outside mapped volumes kept an actionable owner.");
                Check(backend.Calls == singles && backend.RangeCalls == ranges, "Opening or copying a sector's file triggered a raw disk request.");
            }
            finally
            {
                window.SelectFileInExplorer = original;
                window.CopyFilePath = originalCopy;
                window.ShowProcessAccess(elevationError, elevated);
            }
            Console.WriteLine("PASS  Pending file lookups ask the user to wait. Physical sectors resolve across volumes, reveal the selected file or copy its exact stream path, and discard stale links without disk probes.");
        }
    }
}
