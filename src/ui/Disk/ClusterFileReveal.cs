using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private const string FileLookupWaitMessage = "Looking up file… please be patient.";

        [DllImport("SectorIO.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern int DmSelectFileInExplorer(string path);

        internal Func<string, int> SelectFileInExplorer = DmSelectFileInExplorer;

        private void InitializeClusterFileReveal(ListBox list)
        {
            list.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e) {
                if (e.ChangedButton != MouseButton.Left) return;
                var source = e.OriginalSource as DependencyObject;
                var item = ItemsControl.ContainerFromElement(list, source) as ListBoxItem;
                if (item == null) return;
                var label = source as FrameworkElement;
                RevealClusterFile(item, label == null ? null : label.DataContext as string);
                e.Handled = true;
            };
            list.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || list.SelectedIndex < 0) return;
                var item = list.ItemContainerGenerator.ContainerFromIndex(list.SelectedIndex) as ListBoxItem;
                if (item == null) return;
                RevealClusterFile(item, null);
                e.Handled = true;
            };
        }

        private void RevealClusterFile(ListBoxItem item, string clickedPath)
        {
            var row = item.Content as ClusterFileRow;
            if (row == null || !hasAdministratorAccess || !clusterMode || clusterVolume == null || view != SectorView.OneMiB) return;
            if (row.OwnerPaths == null || row.OwnerPaths.Length == 0)
            {
                SetFileRevealMessage(row.LookupPending ? FileLookupWaitMessage : "This cluster has no file that File Explorer can select.");
                return;
            }
            if (clickedPath != null && Array.IndexOf(row.OwnerPaths, clickedPath) >= 0)
            {
                RevealOwnerPath(clusterVolume, clickedPath);
                return;
            }
            if (row.OwnerPaths.Length == 1)
            {
                RevealOwnerPath(clusterVolume, row.OwnerPaths[0]);
                return;
            }
            var volume = clusterVolume;
            var menu = new ContextMenu { PlacementTarget = item, Placement = PlacementMode.Bottom };
            foreach (string path in row.OwnerPaths)
            {
                var option = new MenuItem { Header = new TextBlock { Text = path } };
                string owner = path;
                option.Click += delegate { if (volume == clusterVolume) RevealOwnerPath(volume, owner); };
                menu.Items.Add(option);
            }
            menu.IsOpen = true;
        }

        private void RevealOwnerPath(ClusterVolume volume, string owner)
        {
            string issue;
            string path = ExplorerOwnerPath(volume, owner, out issue);
            if (path == null) SetFileRevealMessage(issue);
            else OpenOwnerInExplorer(path, SetFileRevealMessage);
        }

        private static string ExplorerOwnerPath(ClusterVolume volume, string owner, out string issue)
        {
            issue = null;
            string prefix = volume.Name.TrimEnd('\\') + "\\";
            if (prefix.Length < 3 || prefix[1] != ':' || prefix[2] != '\\')
            {
                issue = "This volume has no drive letter or mounted folder that File Explorer can open.";
                return null;
            }
            if (owner == null || !owner.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                issue = "This entry has no local file path on the selected volume.";
                return null;
            }
            string relative = owner.Substring(prefix.Length);
            // File Explorer selects the directory entry for the base file of a named stream.
            int stream = relative.IndexOf(':');
            if (stream >= 0) relative = relative.Substring(0, stream);
            string[] parts = relative.Split('\\');
            if (parts.Any(part => part.Length == 0 || part == "." || part == "..") || relative.IndexOf('/') >= 0)
            {
                issue = "This entry has no selectable file path.";
                return null;
            }
            if (String.Equals(volume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) &&
                NtfsMetadataNames.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            {
                issue = "This entry is NTFS metadata and has no selectable item in File Explorer.";
                return null;
            }
            return prefix + relative;
        }

        private void OpenOwnerInExplorer(string path, Action<string> report)
        {
            int result = SelectFileInExplorer(path);
            if (result >= 0) { report(""); return; }
            string message = result == unchecked((int)0x80070002) || result == unchecked((int)0x80070003) ?
                "The file or its folder has moved or been deleted. Refresh the map to update its location." :
                result == unchecked((int)0x80070005) ? "Windows denied access to this file in File Explorer." :
                "File Explorer could not select this item. " + Marshal.GetExceptionForHR(result).Message;
            report(message);
        }

        private static readonly string[] NtfsMetadataNames = { "$MFT", "$MFTMirr", "$LogFile", "$Volume", "$AttrDef",
            "$Bitmap", "$Boot", "$BadClus", "$Secure", "$UpCase", "$Extend" };

        private void SetFileRevealMessage(string message)
        {
            var status = Element<TextBlock>("FileRevealMessage");
            status.Text = message;
            status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
