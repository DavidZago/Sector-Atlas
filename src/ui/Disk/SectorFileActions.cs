using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        internal Action<string> CopyFilePath = Clipboard.SetText;
        private string[] selectedFilePaths;
        private PhysicalDisk fileActionDisk;
        private ClusterVolume fileActionVolume;
        private long fileActionLba;
        private bool fileActionTracked;
        private TrackedFileMap inspectedTrackingMap;
        private long inspectedTrackingLba;
        private string[] inspectedTrackingPaths;

        private string[] TrackedSectorFiles()
        {
            TrackedFileMap map = TrackingThisPage ? ActiveTrackedMap : null;
            if (map != inspectedTrackingMap)
            {
                inspectedTrackingMap = null;
                inspectedTrackingPaths = null;
            }
            if (map == null || map.FirstMatch(selectedLba, selectedLba, true) < 0) return null;
            if (installFolderPath == null) return new[] { trackedPath };
            if (installFolderEntry != null) return new[] { Path.Combine(installFolderPath, installFolderEntry.RelativePath) };
            if (map == inspectedTrackingMap && inspectedTrackingLba == selectedLba) return inspectedTrackingPaths;
            inspectedTrackingMap = map;
            inspectedTrackingLba = selectedLba;
            inspectedTrackingPaths = installFolderMap.Entries
                .Where(entry => entry.Map != null && entry.Map.FirstMatch(selectedLba, selectedLba, true) >= 0)
                .Select(entry => Path.Combine(installFolderPath, entry.RelativePath)).ToArray();
            return inspectedTrackingPaths;
        }

        private void ShowSectorFile()
        {
            bool sector = InspectingSingleSector;
            string[] paths = sector ? TrackedSectorFiles() : null;
            bool tracked = paths != null && paths.Length > 0;
            ClusterVolume volume = tracked ? ActiveTrackedMap.Volume : ownershipVolume;
            string description, label;
            if (tracked)
            {
                label = "File data at sector";
                description = String.Join("\n", paths);
            }
            else if (volume != null && volume.ClusterAt(selectedLba) >= 0)
            {
                long cluster = volume.ClusterAt(selectedLba);
                label = (sector ? "Owner of cluster " : "File at cluster ") + Number(cluster);
                bool pending;
                description = OwnerText(cluster, out paths, out pending);
                if (pending) description = FileLookupWaitMessage;
            }
            else
            {
                label = "File at sector";
                description = !hasAdministratorAccess ? "Use administrator access to look up the cluster owner." :
                    sectorVolumeStatus ?? "File ownership unavailable.";
            }
            Text("ClusterFileLabel", label);
            var caption = Element<TextBlock>("SelectedClusterFile");
            bool same = fileActionDisk == physical && fileActionVolume == volume && fileActionLba == selectedLba &&
                fileActionTracked == tracked && (paths == selectedFilePaths ||
                    (paths != null && selectedFilePaths != null && paths.SequenceEqual(selectedFilePaths)));
            if (same && (paths != null || caption.Text == description)) return;
            ClearSelectedFileActions();
            fileActionDisk = physical;
            fileActionVolume = volume;
            fileActionLba = selectedLba;
            fileActionTracked = tracked;
            if (paths == null || paths.Length == 0)
            {
                caption.Text = description;
                return;
            }
            selectedFilePaths = paths;
            var selection = paths;
            caption.Inlines.Clear();
            foreach (string path in paths)
            {
                if (caption.Inlines.Count > 0) caption.Inlines.Add(new LineBreak());
                string issue;
                string explorerPath = tracked ? path : ExplorerOwnerPath(volume, path, out issue);
                if (explorerPath == null) caption.Inlines.Add(new Run(path));
                else
                {
                    var link = new Hyperlink(new Run(path)) { ToolTip = "Select in File Explorer" };
                    link.Click += delegate {
                        if (CanActOnSectorFile(selection)) OpenOwnerInExplorer(explorerPath, SetSectorFileMessage);
                    };
                    caption.Inlines.Add(link);
                }
            }
            Element<Button>("CopySectorPath").Visibility = Visibility.Visible;
        }

        private bool CanActOnSectorFile(string[] selection)
        {
            bool detailed = InspectingSingleSector || (showingPhysical && page != null && clusterMode && view == SectorView.OneMiB);
            return selection != null && selectedFilePaths == selection && detailed &&
                fileActionDisk == physical && fileActionLba == selectedLba;
        }

        private void CopySelectedSectorPath()
        {
            var selection = selectedFilePaths;
            if (!CanActOnSectorFile(selection)) return;
            if (selection.Length == 1) { CopySectorFile(selection[0]); return; }
            var menu = new ContextMenu { PlacementTarget = Element<Button>("CopySectorPath"), Placement = PlacementMode.Bottom };
            foreach (var path in selection)
            {
                var item = new MenuItem { Header = new TextBlock { Text = path } };
                item.Click += delegate { if (CanActOnSectorFile(selection)) CopySectorFile(path); };
                menu.Items.Add(item);
            }
            Element<Button>("CopySectorPath").ContextMenu = menu;
            menu.IsOpen = true;
        }

        private void CopySectorFile(string path)
        {
            try { CopyFilePath(path); SetSectorFileMessage("Path copied."); }
            catch (ExternalException) { SetSectorFileMessage("Windows could not copy the path. Try again."); }
        }

        private void ClearSelectedFileActions()
        {
            selectedFilePaths = null;
            fileActionDisk = null;
            var copy = Element<Button>("CopySectorPath");
            if (copy.ContextMenu != null) { copy.ContextMenu.IsOpen = false; copy.ContextMenu = null; }
            copy.Visibility = Visibility.Collapsed;
            SetSectorFileMessage("");
        }

        private void SetSectorFileMessage(string message)
        {
            var status = Element<TextBlock>("SectorFileMessage");
            status.Text = message;
            status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
