using System;
using System.Threading;
using System.Threading.Tasks;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private SectorPage freeGroupPage;
        private long[] freeGroups;
        private CancellationTokenSource freeGroupLoad;
        private string freeGroupError;

        private void ResetFreeGroups()
        {
            if (freeGroupLoad != null) freeGroupLoad.Cancel();
            freeGroupLoad = null;
            freeGroupPage = null;
            freeGroups = null;
            freeGroupError = null;
        }

        private void UpdateFreeGroups()
        {
            var source = backend as IClusterAllocationBackend;
            bool grouped = view == SectorView.WholeDrive || view == SectorView.HalfGiB;
            SectorPage target = showingPhysical && clusterMode && hasAdministratorAccess && grouped &&
                source != null && clusterVolume != null && ownershipVolume == clusterVolume &&
                clusterVolume.SupportsAllocationBitmap ? page : null;
            if (target == freeGroupPage) return;
            ResetFreeGroups();
            if (target == null) return;
            freeGroupPage = target;
            freeGroupLoad = new CancellationTokenSource();
            LoadFreeGroups(source, physical, clusterVolume, target, freeGroupLoad);
        }

        private async void LoadFreeGroups(IClusterAllocationBackend source, PhysicalDisk disk, ClusterVolume volume,
            SectorPage target, CancellationTokenSource stop)
        {
            try
            {
                await Task.Delay(150, stop.Token);
                long first = volume.ClusterAt(target.FirstLba);
                long stride = target.SectorsPerCell / volume.SectorsPerCluster;
                var result = await Task.Run(() => source.CountFreeClusters(disk, volume, first, stride,
                    target.CellCount, stop.Token), stop.Token);
                if (freeGroupLoad != stop) return;
                if (result == null || result.Length != target.CellCount)
                    throw new InvalidOperationException("Windows returned an incomplete allocation bitmap.");
                freeGroups = result;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (freeGroupLoad == stop)
                {
                    freeGroupError = "Cluster group allocation unavailable. " + ex.Message;
                }
            }
            finally
            {
                if (freeGroupLoad == stop) { freeGroupLoad = null; PresentOwnerState(); }
                stop.Dispose();
            }
        }
    }
}
