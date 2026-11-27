using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private sealed class ViewRead
        {
            public readonly PhysicalDisk Disk;
            public readonly SectorMap Map;
            public readonly SectorRange Range;
            public readonly string MacroCaption;
            public readonly SectorCheckMode Mode;
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
            private long completed;
            private long failed;

            public ViewRead(PhysicalDisk disk, SectorRange range, string macroCaption, SectorCheckMode mode)
            {
                Disk = disk;
                Map = disk.Map;
                Range = range;
                MacroCaption = macroCaption;
                Mode = mode;
            }

            public long Completed { get { return Interlocked.Read(ref completed); } }
            public SectorProbeStatus SuccessStatus
            {
                get { return Mode == SectorCheckMode.Verify ? SectorProbeStatus.Verified : SectorProbeStatus.Readable; }
            }

            // Both methods report completed runs in address order on the worker thread.
            public void Record(long first, long count, SectorProbe result)
            {
                long done = Completed;
                var mediaError = Mode == SectorCheckMode.Verify ? SectorProbeStatus.VerifyError : SectorProbeStatus.ReadError;
                if (count <= 0 || count > Range.SectorCount - done || first != Range.FirstLba + done ||
                    result.Mode != Mode || (result.Status != SuccessStatus && result.Status != mediaError))
                    throw new InvalidOperationException("The device check returned an unexpected sector result.");
                Map.RecordRange(first, count, result);
                if (result.Status == mediaError) Interlocked.Add(ref failed, count);
                Interlocked.Add(ref completed, count);
            }

            public string Describe(string state)
            {
                return state + (Mode == SectorCheckMode.Verify ? " · Device verification · " : " · Raw read · ") +
                    Disk.DisplayNumber + (MacroCaption == null ? "" : " · " + MacroCaption) +
                    " · LBA " + Number(Range.FirstLba) + " – " + Number(Range.LastLba) +
                    " · " + Number(Completed) + " of " + Number(Range.SectorCount) + " sectors checked · " +
                    Number(Interlocked.Read(ref failed)) + (Mode == SectorCheckMode.Verify ? " failed verification" : " unreadable");
            }
        }

        private ViewRead rangeRead;
        private readonly DispatcherTimer rangeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        private long lastPaintedCount;
        private readonly Dictionary<PhysicalDisk, string> rangeSummaries = new Dictionary<PhysicalDisk, string>();

        private void InitializeRangeReads()
        {
            sectorGrid.ReadPageRequested += async delegate { await ReadVisibleRange(); };
            // Let the grid handle its own shortcut. Other controls inside the physical view use this route.
            Element<ScrollViewer>("PhysicalView").PreviewKeyDown += async delegate(object sender, KeyEventArgs args) {
                if (sectorGrid.IsKeyboardFocusWithin || args.Key != Key.Enter || args.KeyboardDevice.Modifiers != ModifierKeys.Control) return;
                args.Handled = true;
                if (!args.IsRepeat) await ReadVisibleRange();
            };
            Element<Button>("RangeReadButton").Click += async delegate { await ReadVisibleRange(); };
            OnClick("CancelRangeButton", CancelRangeRead);
            Closed += delegate {
                rangeTimer.Stop();
                if (rangeRead != null) rangeRead.Cancellation.Cancel();
            };
            rangeTimer.Tick += delegate {
                if (rangeRead == null || !showingPhysical || physical == null || physical.Map == null) return;
                long done = rangeRead.Completed;
                if (done == lastPaintedCount) return;
                lastPaintedCount = done;
                if (physical == rangeRead.Disk)
                {
                    UpdateSectorGrid();
                    UpdateProbeInspector();
                }
                UpdateRangeControls();
            };
        }

        private void CancelRangeRead()
        {
            if (rangeRead == null) return;
            rangeRead.Cancellation.Cancel();
            if (showingPhysical && page != null) UpdateRangeControls();
        }

        private async Task ReadVisibleRange()
        {
            var reader = backend as IRangeSectorBackend;
            bool whole = view == SectorView.WholeDrive;
            if (reader == null || !showingPhysical || reading != null || rangeRead != null || page == null ||
                physical == null || physical.Map == null || (whole && !macroInputValid)) return;

            var job = new ViewRead(physical, whole ? macroInterval.Sectors(page) : page.Range,
                whole ? macroInterval.Caption : null, SelectedCheckMode);
            ClusterVolume sourceVolume = clusterMode ? clusterVolume : null;
            rangeRead = job;
            lastPaintedCount = 0;
            operationError = null;
            rangeTimer.Start();
            UpdateRangeControls();
            UpdateProbeInspector();
            try
            {
                SectorProbe outcome = await Task.Run(() => IsCurrentVolume(job.Disk, sourceVolume)
                    ? reader.ProbeRange(job.Disk, job.Range.FirstLba, job.Range.SectorCount, job.Mode, job.Cancellation.Token, job.Record)
                    : null);
                if (!diskButtons.ContainsKey(job.Disk)) return; // A drive refresh discarded this map.
                if (outcome == null)
                {
                    VolumeChanged(job.Disk, sourceVolume);
                    return;
                }
                if (outcome.Status == SectorProbeStatus.DeviceChanged)
                {
                    job.Disk.MediaChanged(outcome);
                    rangeSummaries.Remove(job.Disk);
                    if (showingPhysical && physical == job.Disk) SelectPhysicalDisk(job.Disk);
                    return;
                }
                string summary;
                if (outcome.Status == job.SuccessStatus)
                    summary = job.Describe(job.Completed == job.Range.SectorCount ? "Completed" : "Stopped before the end of the range");
                else if (outcome.Status == SectorProbeStatus.Cancelled)
                    summary = job.Describe("Cancelled");
                else
                {
                    string reason = outcome.Status == SectorProbeStatus.AccessDenied ? "Restricted" :
                        outcome.Status == SectorProbeStatus.VerifyUnsupported ? "Device verification unsupported" : "Stopped";
                    summary = job.Describe(reason) +
                        ". " + NativeSectorBackend.ErrorText(outcome.ErrorCode);
                }
                rangeSummaries[job.Disk] = summary;
            }
            catch (OperationCanceledException)
            {
                if (diskButtons.ContainsKey(job.Disk)) rangeSummaries[job.Disk] = job.Describe("Cancelled");
            }
            catch (Exception ex)
            {
                if (diskButtons.ContainsKey(job.Disk)) rangeSummaries[job.Disk] = job.Describe("Check stopped") + ". " + ex.Message;
            }
            finally
            {
                if (job.Disk.LastLba >= job.Range.FirstLba && job.Disk.LastLba - job.Range.FirstLba < job.Completed)
                    job.Disk.LastResult = null;
                rangeRead = null;
                rangeTimer.Stop();
                job.Cancellation.Dispose();
                if (showingPhysical && physical != null && physical.Map != null)
                {
                    UpdateSectorGrid();
                    UpdateProbeInspector();
                    UpdateRangeControls();
                }
            }
        }

        private void UpdateRangeControls()
        {
            Button start = Element<Button>("RangeReadButton");
            bool whole = view == SectorView.WholeDrive;
            start.IsEnabled = page != null && (!whole || macroInputValid) && reading == null && rangeRead == null && backend is IRangeSectorBackend;
            if (page != null)
            {
                string verb = CheckVerb(SelectedCheckMode);
                start.Content = verb + " " + (whole ? (macroInputValid ? macroInterval.Caption : "blocks")
                    : Size(page.Range.SectorCount * physical.SectorBytes));
                start.ToolTip = verb + (whole ? " the selected macro blocks (Ctrl+Enter)" : " this visible range (Ctrl+Enter)");
            }

            string summary = null;
            bool active = rangeRead != null && diskButtons.ContainsKey(rangeRead.Disk);
            bool cancelling = active && rangeRead.Cancellation.IsCancellationRequested;
            if (active)
                summary = rangeRead.Describe(cancelling ? "Cancelling" : rangeRead.Mode == SectorCheckMode.Verify ? "Verifying" : "Reading");
            else if (physical != null)
                rangeSummaries.TryGetValue(physical, out summary);
            Element<StackPanel>("RangeActivity").Visibility = summary == null ? Visibility.Collapsed : Visibility.Visible;
            Text("RangeStatus", summary ?? "");
            Button cancel = Element<Button>("CancelRangeButton");
            cancel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            cancel.IsEnabled = active && !cancelling;
            ProgressBar progress = Element<ProgressBar>("RangeProgress");
            progress.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (active) progress.Value = (double)rangeRead.Completed / rangeRead.Range.SectorCount;
        }
    }
}
