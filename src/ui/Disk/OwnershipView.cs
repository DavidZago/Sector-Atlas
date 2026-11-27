using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private const int OwnerPageSize = 2048;
        private readonly Dictionary<long, ClusterOwner[]> ownerPages = new Dictionary<long, ClusterOwner[]>();
        private readonly Queue<long> pageAge = new Queue<long>();
        private readonly SemaphoreSlim ownerWorker = new SemaphoreSlim(1);
        private long[] identifiedMft = new long[0];
        private ClusterVolume ownershipVolume;
        private MftLayout mftLayout;
        private CancellationTokenSource mftLoad, ownerLoad;
        private long requestedOwnerPage = -1;
        private string ownerError;
        private CancellationTokenSource indexLoad;
        private IFileOwnerIndex fileIndex;
        private ClusterOwner[] indexedPage;
        private string indexError;
        private Task<ClusterVolume[]> pendingSectorVolumes;
        private string sectorVolumeStatus;

        private void InitializeFileOwnership()
        {
            InitializeOwnershipPresentation();
            OnClick("AccessibleIndexButton", IndexAccessibleFiles);
            OnClick("MftJumpButton", delegate {
                long first = FirstMftCluster();
                if (ownershipVolume == null || clusterVolume != ownershipVolume || first < 0) return;
                NavigateToMap(ClusterStart(first), SectorView.OneMiB);
                sectorGrid.Focus();
            });
            Closed += delegate { pendingSectorVolumes = null; ResetOwnership(); };
        }

        private void ResetOwnership()
        {
            ResetFreeGroups();
            if (ownerLoad != null) ownerLoad.Cancel();
            if (mftLoad != null) mftLoad.Cancel();
            if (indexLoad != null) indexLoad.Cancel();
            indexLoad = null;
            ReplaceFileIndex(null);
            indexedPage = null;
            indexError = null;
            ownerLoad = mftLoad = null;
            ownershipVolume = null;
            mftLayout = null;
            ownerError = null;
            requestedOwnerPage = -1;
            ownerPages.Clear();
            pageAge.Clear();
            identifiedMft = new long[0];
        }

        private bool InspectingSingleSector
        {
            get { return showingPhysical && page != null && view == FinestView; }
        }

        private ClusterVolume FindSectorVolume()
        {
            var source = backend as IClusterVolumeBackend;
            if (!InspectingSingleSector || !hasAdministratorAccess || source == null) return null;
            var load = GetVolumeLoad(physical, source);
            if (!load.IsCompleted)
            {
                sectorVolumeStatus = "Looking up file… please be patient.";
                if (pendingSectorVolumes != load) AwaitSectorVolumes(physical, load);
                return null;
            }
            if (load.IsFaulted || load.IsCanceled)
            {
                sectorVolumeStatus = "Volume information unavailable. Refresh the drive list to try again.";
                return null;
            }
            ClusterVolume match = null;
            foreach (var volume in load.Result)
            {
                if (volume.ClusterAt(selectedLba) < 0) continue;
                if (match != null)
                {
                    sectorVolumeStatus = "This sector belongs to overlapping volume layouts.";
                    return null;
                }
                match = volume;
            }
            sectorVolumeStatus = match == null ? "Outside the mapped filesystem volumes." : null;
            return match;
        }

        private async void AwaitSectorVolumes(PhysicalDisk disk, Task<ClusterVolume[]> load)
        {
            pendingSectorVolumes = load;
            // Publish after the current selection has finished showing its pending state.
            await Task.Yield();
            try { await load; }
            catch (Exception) { /* FindSectorVolume displays the error state. */ }
            if (pendingSectorVolumes != load) return;
            pendingSectorVolumes = null;
            if (physical == disk && !clusterMode && InspectingSingleSector) UpdateOwnershipForPage();
        }

        private void UpdateOwnershipForPage(bool selectionOnly = false)
        {
            ClusterVolume volume = showingPhysical && page != null ? (clusterMode ? clusterVolume : FindSectorVolume()) : null;
            var source = backend as IClusterOwnershipBackend;
            long first = volume != null && source != null &&
                (view == SectorView.OneMiB || view == SectorView.ClusterSectors)
                ? volume.ClusterAt(clusterMode ? page.FirstLba : selectedLba) / OwnerPageSize * OwnerPageSize : -1;
            if (selectionOnly && volume == ownershipVolume && requestedOwnerPage == first) return;
            if (volume != ownershipVolume)
            {
                ResetOwnership();
                ownershipVolume = volume;
                if (volume != null && volume.FileSystem == "NTFS" && source != null)
                {
                    if (volume.MftStartLcn >= 0)
                        mftLayout = new MftLayout(new[] { new MftExtent(volume.MftStartLcn, 1) }, false, "");
                    mftLoad = new CancellationTokenSource();
                    LoadMftLayout(source, physical, volume, mftLoad);
                }
            }
            if (requestedOwnerPage != first)
            {
                if (ownerLoad != null) ownerLoad.Cancel();
                ownerLoad = null;
                ownerError = null;
                requestedOwnerPage = first;
                UpdateIndexedPage();
                if (first >= 0 && !ownerPages.ContainsKey(first))
                {
                    ownerLoad = new CancellationTokenSource();
                    LoadOwnerPage(source, physical, volume, first, ownerLoad);
                }
            }
            PresentOwnerState();
        }

        private void UpdateIndexedPage()
        {
            indexedPage = fileIndex != null && requestedOwnerPage >= 0
                ? fileIndex.Read(requestedOwnerPage, (int)Math.Min(OwnerPageSize, ownershipVolume.ClusterCount - requestedOwnerPage),
                    CancellationToken.None)
                : null;
        }

        private void ReplaceFileIndex(IFileOwnerIndex replacement)
        {
            var old = fileIndex as IDisposable;
            fileIndex = replacement;
            if (old != null) old.Dispose();
        }

        private async void IndexAccessibleFiles()
        {
            if (indexLoad != null) { indexLoad.Cancel(); return; }
            var source = backend as IFileExtentIndexBackend;
            if (source == null || ownershipVolume == null) return;
            var disk = physical;
            var volume = ownershipVolume;
            var stop = new CancellationTokenSource();
            indexLoad = stop;
            indexError = null;
            PresentOwnerState();
            try
            {
                var index = await Task.Run(() => source.BuildFileIndex(disk, volume, stop.Token), stop.Token);
                if (indexLoad == stop && !stop.IsCancellationRequested)
                {
                    ReplaceFileIndex(index);
                    UpdateIndexedPage();
                }
                else
                {
                    var unused = index as IDisposable;
                    if (unused != null) unused.Dispose();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (indexLoad == stop) indexError = "File indexing stopped. " + ex.Message; }
            finally
            {
                if (indexLoad == stop) { indexLoad = null; PresentOwnerState(); }
                stop.Dispose();
            }
        }

        private async void LoadMftLayout(IClusterOwnershipBackend source, PhysicalDisk disk, ClusterVolume volume, CancellationTokenSource stop)
        {
            try
            {
                MftLayout result = await Task.Run(() => source.ReadMftLayout(disk, volume, stop.Token), stop.Token);
                if (mftLoad == stop) mftLayout = result;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (mftLoad == stop)
                    mftLayout = new MftLayout(new MftExtent[0], false, "MFT layout unavailable. " + ex.Message);
            }
            finally
            {
                if (mftLoad == stop) { mftLoad = null; PresentOwnerState(); }
                stop.Dispose();
            }
        }

        private async void LoadOwnerPage(IClusterOwnershipBackend source, PhysicalDisk disk, ClusterVolume volume, long first, CancellationTokenSource stop)
        {
            try
            {
                // Coalesce paging/zooming before asking NTFS to resolve a batch. Even
                // a drive that takes time to cancel has at most one lookup in progress.
                await Task.Delay(150, stop.Token);
                await ownerWorker.WaitAsync(stop.Token);
                try
                {
                    int count = (int)Math.Min(OwnerPageSize, volume.ClusterCount - first);
                    ClusterOwner[] owners = await Task.Run(() => source.ReadOwners(disk, volume, first, count, stop.Token), stop.Token);
                    if (ownerLoad != stop) return;
                    if (owners == null || owners.Length != count || owners.Any(o => o == null))
                        throw new InvalidOperationException("Windows returned an incomplete ownership page.");
                    if (pageAge.Count == 8) ownerPages.Remove(pageAge.Dequeue());
                    ownerPages.Add(first, owners);
                    pageAge.Enqueue(first);
                    identifiedMft = ownerPages.SelectMany(p => p.Value.Select((o, i) => o.IsMft ? p.Key + i : -1))
                        .Where(lcn => lcn >= 0).OrderBy(lcn => lcn).ToArray();
                }
                finally { ownerWorker.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (ownerLoad == stop) ownerError = "File ownership unavailable. " + ex.Message; }
            finally
            {
                if (ownerLoad == stop) { ownerLoad = null; PresentOwnerState(); }
                stop.Dispose();
            }
        }

        private bool MftIntersects(long firstLcn, long lastLcn)
        {
            if (ownershipVolume == null || (clusterMode && ownershipVolume != clusterVolume)) return false;
            if (mftLayout != null && mftLayout.Intersects(firstLcn, lastLcn)) return true;
            int index = Array.BinarySearch(identifiedMft, firstLcn);
            if (index >= 0) return true;
            index = ~index;
            return index < identifiedMft.Length && identifiedMft[index] <= lastLcn;
        }

        private long CountFreeClusters(long firstLcn, long lastLcn)
        {
            if (ownershipVolume != clusterVolume || ownershipVolume == null || firstLcn < 0 ||
                lastLcn < firstLcn || lastLcn >= ownershipVolume.ClusterCount || freeGroupError != null) return -1;
            if (freeGroupPage == page && freeGroups != null)
            {
                long offset = firstLcn - ClusterAt(page.FirstLba);
                long stride = page.SectorsPerCell / clusterVolume.SectorsPerCluster;
                long index = offset / stride;
                long length = Math.Min(stride, ownershipVolume.ClusterCount - firstLcn);
                if (offset >= 0 && offset % stride == 0 && lastLcn - firstLcn == length - 1 &&
                    index < freeGroups.Length && freeGroups[index] >= 0 && freeGroups[index] <= length)
                    return freeGroups[index];
                return -1;
            }
            long free = 0;
            long lcn = firstLcn;
            while (lcn <= lastLcn)
            {
                long pageStart = lcn / OwnerPageSize * OwnerPageSize;
                ClusterOwner[] owners;
                if (!ownerPages.TryGetValue(pageStart, out owners)) return -1;
                int start = (int)(lcn - pageStart);
                int count = (int)Math.Min(lastLcn - lcn + 1, owners.Length - start);
                if (count <= 0) return -1;
                for (int i = start; i < start + count; i++)
                {
                    ClusterOwnerKind kind = owners[i].Kind;
                    if (kind == ClusterOwnerKind.Free) ++free;
                    else if (kind != ClusterOwnerKind.File && kind != ClusterOwnerKind.Allocated) return -1;
                }
                lcn += count;
            }
            return free;
        }

        private long FirstMftCluster()
        {
            if (ownershipVolume == null) return -1;
            if (ownershipVolume.MftStartLcn >= 0 && MftIntersects(ownershipVolume.MftStartLcn, ownershipVolume.MftStartLcn))
                return ownershipVolume.MftStartLcn;
            if (mftLayout != null && mftLayout.Extents.Length != 0) return mftLayout.Extents[0].FirstCluster;
            return identifiedMft.Length == 0 ? -1 : identifiedMft[0];
        }

        private string OwnerText(long lcn)
        {
            string[] names;
            bool lookupPending;
            return OwnerText(lcn, out names, out lookupPending);
        }

        private string OwnerText(long lcn, out string[] names, out bool lookupPending)
        {
            names = null;
            lookupPending = false;
            if (ownershipVolume == null || (clusterMode && ownershipVolume != clusterVolume) || lcn < 0 || lcn >= ownershipVolume.ClusterCount)
                return "Owner unavailable";
            if (MftIntersects(lcn, lcn)) return ownershipVolume.Name + "\\$MFT";
            long first = lcn / OwnerPageSize * OwnerPageSize;
            int position = (int)(lcn - first);
            ClusterOwner[] owners;
            ClusterOwner owner = ownerPages.TryGetValue(first, out owners) ? owners[position] : null;
            if (indexedPage != null && first == requestedOwnerPage && indexedPage[position].Kind == ClusterOwnerKind.File &&
                (owner == null || (owner.Kind != ClusterOwnerKind.Free && owner.Kind != ClusterOwnerKind.File)))
                owner = indexedPage[position];
            if (owner == null)
            {
                lookupPending = ownerLoad != null && first == requestedOwnerPage;
                return lookupPending ? "Looking up file…" : "Owner unavailable";
            }
            switch (owner.Kind)
            {
                case ClusterOwnerKind.File:
                    names = owner.Names;
                    return String.Join("\n", names);
                case ClusterOwnerKind.Free: return "Free cluster";
                case ClusterOwnerKind.Allocated: return "Allocated · owner unavailable";
                case ClusterOwnerKind.Restricted: return "Ownership restricted";
                case ClusterOwnerKind.Unsupported: return "Ownership unsupported";
                default: return "Owner unavailable";
            }
        }

        private void PresentOwnerState()
        {
            UpdateFreeGroups();
            var notes = new List<string>();
            if (freeGroupLoad != null) notes.Add("Counting free clusters in this view…");
            if (freeGroupError != null) notes.Add(freeGroupError);
            bool suggestIndex = false;
            if (ownershipVolume != null)
            {
                if (!(backend is IClusterOwnershipBackend)) notes.Add("File ownership unavailable.");
                else
                {
                    suggestIndex = ownershipVolume.FileSystem != "NTFS";
                    if (mftLoad != null) notes.Add("Locating the Master File Table…");
                    else if (mftLayout != null && !mftLayout.Complete) notes.Add(mftLayout.Detail);
                    if (ownerLoad != null) notes.Add("Looking up files on this page…");
                    else if (ownerError != null) notes.Add(ownerError);
                    else
                    {
                        ClusterOwner[] owners;
                        if (ownerPages.TryGetValue(requestedOwnerPage, out owners))
                        {
                            if (owners.Any(o => o.Kind == ClusterOwnerKind.Restricted))
                            {
                                suggestIndex = true;
                                if (fileIndex == null && indexLoad == null)
                                    notes.Add("Windows restricted file lookup. Use Index accessible files to map files your account can open.");
                            }
                            if (owners.Any(o => o.Kind == ClusterOwnerKind.Unknown || o.Kind == ClusterOwnerKind.Allocated ||
                                o.Kind == ClusterOwnerKind.Unsupported)) suggestIndex = true;
                        }
                    }
                    if (indexLoad != null) notes.Add("Indexing accessible files on this volume…");
                    else if (indexError != null) notes.Add(indexError);
                    else if (fileIndex != null) notes.Add("File names include a snapshot of accessible files. Refresh the index after moving files.");
                    else if (ownershipVolume.FileSystem != "NTFS") notes.Add("Index accessible files to show their names.");
                }
            }
            var notice = Element<TextBlock>("OwnershipNotice");
            notice.Text = string.Join(" ", notes);
            notice.Visibility = notes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Element<Button>("MftJumpButton").IsEnabled = FirstMftCluster() >= 0;
            var indexButton = Element<Button>("AccessibleIndexButton");
            indexButton.Visibility = (suggestIndex || indexLoad != null || fileIndex != null || indexError != null) &&
                backend is IFileExtentIndexBackend ? Visibility.Visible : Visibility.Collapsed;
            indexButton.Content = indexLoad != null ? "Cancel indexing" : fileIndex != null ? "Refresh file index" : "Index accessible files";
            RefreshOwnershipPresentation();
        }
    }
}
