using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private bool clusterMode;
        private ClusterVolume clusterVolume;
        private long savedSectorAddress;
        private SectorView savedSectorView = SectorView.WholeDrive;
        private int mapGeneration;
        private bool settingVolume;
        private readonly Dictionary<PhysicalDisk, Task<ClusterVolume[]>> volumeLoads =
            new Dictionary<PhysicalDisk, Task<ClusterVolume[]>>();

        private void InitializeClusterMode()
        {
            FormatTab("SectorModeButton", true);
            FormatTab("ClusterModeButton", false);
            OnClick("SectorModeButton", delegate { ChangeMapMode(false); });
            OnClick("ClusterModeButton", delegate { ChangeMapMode(true); });
            var picker = Element<ComboBox>("ClusterVolumePicker");
            picker.SelectionChanged += delegate {
                if (settingVolume || !clusterMode || physical == null || physical.Map == null) return;
                var selected = picker.SelectedItem as ClusterVolume;
                if (selected != null) OpenClusterMap(selected, selected.FirstLba);
            };
        }

        private void ChangeMapMode(bool clusters)
        {
            if (clusterMode == clusters || physical == null || physical.Map == null) return;
            if (!clusterMode && page != null)
            {
                savedSectorAddress = selectedLba;
                savedSectorView = view;
            }
            clusterMode = clusters;
            OpenMapMode();
        }

        private async void OpenMapMode(long? trackedFocus = null)
        {
            ClearMapHistory();
            int generation = ++mapGeneration;
            clusterVolume = null;
            FormatTab("SectorModeButton", !clusterMode);
            FormatTab("ClusterModeButton", clusterMode);
            Element<StackPanel>("ClusterVolumePanel").Visibility = clusterMode ? Visibility.Visible : Visibility.Collapsed;
            if (!clusterMode)
            {
                SetMapNotice(null);
                ShowSectorView(savedSectorAddress, savedSectorView);
                sectorGrid.Focus();
                return;
            }

            PhysicalDisk disk = physical;
            TrackedFileMap focusMap = trackedFocus.HasValue ? ActiveTrackedMap : null;
            var picker = Element<ComboBox>("ClusterVolumePicker");
            picker.ItemsSource = null;
            picker.IsEnabled = false;
            SetMapNotice("Finding volumes on this drive…");
            var source = backend as IClusterVolumeBackend;
            if (source == null)
            {
                SetMapNotice("This device backend cannot report filesystem cluster locations.");
                return;
            }
            Task<ClusterVolume[]> load = GetVolumeLoad(disk, source);
            ClusterVolume[] volumes;
            try { volumes = await load; }
            catch (Exception ex)
            {
                if (generation != mapGeneration) return;
                volumeLoads.Remove(disk);
                SetMapNotice("Windows could not map the volumes on this drive. " + ex.Message);
                return;
            }
            if (generation != mapGeneration || !showingPhysical || disk.Map == null) return;
            if (volumes.Length == 0)
            {
                SetMapNotice("No supported volumes with a verified cluster layout were found on this drive.");
                return;
            }

            ClusterVolume focusVolume = focusMap != null && focusMap == ActiveTrackedMap
                ? volumes.FirstOrDefault(focusMap.SameVolume) : null;
            ClusterVolume match = focusVolume ?? volumes.FirstOrDefault(v => v.ClusterAt(savedSectorAddress) >= 0);
            long anchor = match == null ? volumes[0].FirstLba : savedSectorAddress;
            if (match == null) match = volumes[0];
            settingVolume = true;
            try
            {
                picker.ItemsSource = volumes;
                picker.SelectedItem = match;
                picker.IsEnabled = true;
            }
            finally { settingVolume = false; }
            if (focusVolume != null)
            {
                clusterVolume = match;
                SetMapNotice(null);
                ShowFixedView(trackedFocus.Value, SectorView.WholeDrive);
            }
            else
            {
                OpenClusterMap(match, anchor);
                if (focusMap != null && focusMap == ActiveTrackedMap)
                {
                    if (installFolderPath != null) InvalidateInstallFolder("The folder’s volume could not be matched. Refresh the drive list and rescan.");
                    else InvalidateTrackedVolume("The file’s volume could not be matched. Refresh its layout.");
                }
            }
            sectorGrid.Focus();
        }

        private Task<ClusterVolume[]> GetVolumeLoad(PhysicalDisk disk, IClusterVolumeBackend source)
        {
            Task<ClusterVolume[]> load;
            if (!volumeLoads.TryGetValue(disk, out load))
            {
                load = Task.Run(() => source.EnumerateVolumes(disk));
                volumeLoads.Add(disk, load);
            }
            return load;
        }

        private void OpenClusterMap(ClusterVolume volume, long anchor)
        {
            ClearMapHistory();
            clusterVolume = volume;
            SetMapNotice(null);
            Element<TextBox>("JumpLba").Clear();
            ShowClusterVolume(anchor);
        }

        private void SetMapNotice(string notice)
        {
            bool ready = notice == null;
            if (!ready)
            {
                ClearMapHistory();
                page = null;
                ResetOwnership();
            }
            var message = Element<TextBlock>("ClusterNotice");
            message.Text = notice ?? "";
            message.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
            Element<StackPanel>("ClusterMapContent").Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            Element<Border>("PhysicalInspector").Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            if (!ready) UpdateRangeControls();
        }

        private bool IsCurrentVolume(PhysicalDisk disk, ClusterVolume volume)
        {
            return volume == null || ((IClusterVolumeBackend)backend).IsVolumeCurrent(disk, volume);
        }

        private void VolumeChanged(PhysicalDisk disk, ClusterVolume volume)
        {
            disk.Allocation = new DiskAllocation();
            if (physical == disk) UpdateDiskAllocation();
            if (installFolderMap != null && disk == installFolderDisk && installFolderMap.Group.SameVolume(volume))
                InvalidateInstallFolder("The folder’s volume changed. Refresh the drive list and rescan.");
            if (trackedFile != null && disk == trackedDisk && trackedFile.SameVolume(volume))
                InvalidateTrackedVolume("The file’s volume changed. Refresh its layout.");
            volumeLoads.Remove(disk);
            savedClusterIntervals.Remove(volume);
            if (!clusterMode || physical != disk || clusterVolume != volume) return;
            ++mapGeneration;
            clusterVolume = null;
            var picker = Element<ComboBox>("ClusterVolumePicker");
            picker.ItemsSource = null;
            picker.IsEnabled = false;
            SetMapNotice("The volume layout changed or could no longer be verified. Refresh the drive list to reload its clusters.");
        }
    }
}
