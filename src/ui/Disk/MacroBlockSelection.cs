using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace DiskMap
{
    public sealed partial class MainWindow
    {
        private struct BlockInterval
        {
            public readonly int First;
            public readonly int Last;

            public BlockInterval(int first, int last)
            {
                First = first;
                Last = last;
            }

            public string Caption
            {
                get { return First == Last ? "block " + Number(First) : "blocks " + Number(First) + "–" + Number(Last); }
            }

            public SectorRange Sectors(SectorPage overviewPage)
            {
                long start = overviewPage.GetCell(First - 1).FirstLba;
                long end = overviewPage.GetCell(Last - 1).LastLba;
                return new SectorRange(start, end - start + 1);
            }
        }

        private readonly BlockIntervalSlider macroSlider = new BlockIntervalSlider();
        private readonly Dictionary<PhysicalDisk, BlockInterval> savedIntervals = new Dictionary<PhysicalDisk, BlockInterval>();
        private readonly Dictionary<ClusterVolume, BlockInterval> savedClusterIntervals = new Dictionary<ClusterVolume, BlockInterval>();
        private BlockInterval macroInterval;
        private bool macroInputValid;
        private bool settingMacroFields;

        private void InitializeMacroSelection()
        {
            Element<Border>("MacroIntervalHost").Child = macroSlider;
            macroSlider.RangeChanged += delegate {
                if (view == SectorView.WholeDrive && page != null)
                    SetMacroInterval(new BlockInterval(macroSlider.First, macroSlider.Last), true);
            };
            Element<TextBox>("MacroFirst").TextChanged += MacroFieldChanged;
            Element<TextBox>("MacroLast").TextChanged += MacroFieldChanged;
            OnClick("MacroFull", delegate { SetMacroInterval(new BlockInterval(1, page.CellCount), true); });
        }

        private void ConfigureMacroSelection()
        {
            bool whole = view == SectorView.WholeDrive;
            Element<Border>("MacroPanel").Visibility = whole ? Visibility.Visible : Visibility.Collapsed;
            if (!whole) return;
            BlockInterval saved;
            bool found = clusterMode ? savedClusterIntervals.TryGetValue(clusterVolume, out saved) : savedIntervals.TryGetValue(physical, out saved);
            if (!found) saved = new BlockInterval(1, page.CellCount);
            SetMacroInterval(saved, true, false);
        }

        private void MacroFieldChanged(object sender, TextChangedEventArgs args)
        {
            if (settingMacroFields || page == null || view != SectorView.WholeDrive) return;
            int first, last;
            if (int.TryParse(Element<TextBox>("MacroFirst").Text.Trim(), NumberStyles.None, NumberCulture, out first) &&
                int.TryParse(Element<TextBox>("MacroLast").Text.Trim(), NumberStyles.None, NumberCulture, out last) &&
                first >= 1 && first <= last && last <= page.CellCount)
            {
                SetMacroInterval(new BlockInterval(first, last), false);
                return;
            }
            macroInputValid = false;
            Text("MacroSelectionText", "Enter a first and last block from 1 to " + Number(page.CellCount) + ", in ascending order.");
            Element<TextBlock>("MacroSelectionText").Foreground = Ink("#933E30");
            UpdateRangeControls();
        }

        private void SetMacroInterval(BlockInterval interval, bool syncFields, bool gridReady = true)
        {
            macroInterval = interval;
            if (clusterMode) savedClusterIntervals[clusterVolume] = interval;
            else savedIntervals[physical] = interval;
            macroInputValid = true;
            if (syncFields)
            {
                settingMacroFields = true;
                try
                {
                    Element<TextBox>("MacroFirst").Text = interval.First.ToString(NumberCulture);
                    Element<TextBox>("MacroLast").Text = interval.Last.ToString(NumberCulture);
                }
                finally { settingMacroFields = false; }
            }
            macroSlider.SetRange(page.CellCount, interval.First, interval.Last);
            SectorRange sectors = interval.Sectors(page);
            Text("MacroSelectionText", Number(interval.Last - interval.First + 1) + " of " + Number(page.CellCount) +
                " blocks   ·   LBA " + Number(sectors.FirstLba) + " – " + Number(sectors.LastLba) +
                "   ·   " + Size(sectors.SectorCount * physical.SectorBytes));
            Element<TextBlock>("MacroSelectionText").Foreground = Ink("#36584D");
            if (gridReady)
                sectorGrid.SetIncludedCells(interval.First - 1, interval.Last - 1);
            UpdateRangeControls();
        }
    }
}
