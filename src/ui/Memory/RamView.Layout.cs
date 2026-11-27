using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DiskMap
{
    internal sealed partial class RamView
    {
        private RamMapLayout draftLayout;
        private int displayedRows, displayedColumns;

        private void InitializeLayoutEditor()
        {
            var sizes = Element<ComboBox>("InnerTileSize");
            foreach (int pages in RamMapLayout.InnerPageCounts)
            {
                var choice = new ComboBoxItem {
                    Tag = pages,
                    Content = Size((double)pages * Environment.SystemPageSize) + " · " +
                        Number(pages) + (pages == 1 ? " page" : " pages")
                };
                sizes.Items.Add(choice);
                if (pages == mapLayout.PagesPerInnerTile) sizes.SelectedItem = choice;
            }
            for (int i = 0; i < LayerNames.Length; i++)
            {
                InitializeDimension(LayerNames[i] + "Rows", mapLayout.Rows(i));
                InitializeDimension(LayerNames[i] + "Columns", mapLayout.Columns(i));
            }
            sizes.SelectionChanged += delegate { PreviewLayout(); };
            ButtonClick("ApplyLayout", ApplyDraftLayout);
            Element<Grid>("TileViewport").SizeChanged += delegate(object sender, SizeChangedEventArgs e) {
                if (e.WidthChanged) SizeTileGrid();
            };
            PreviewLayout();
        }

        private void InitializeDimension(string field, int value)
        {
            var input = Element<TextBox>(field);
            input.Text = value.ToString(CultureInfo.InvariantCulture);
            input.TextChanged += delegate { PreviewLayout(); };
            input.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Enter && e.KeyboardDevice.Modifiers == ModifierKeys.None)
                {
                    e.Handled = true;
                    ApplyDraftLayout();
                }
            };
        }

        private bool ReadDimension(string field, out int value)
        {
            return Int32.TryParse(Element<TextBox>(field).Text.Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out value) && value >= 1 && value <= RamMapLayout.MaxDimension;
        }

        private void PreviewLayout()
        {
            int[] rows = new int[LayerNames.Length], columns = new int[LayerNames.Length];
            for (int i = 0; i < LayerNames.Length; i++)
            {
                string layer = LayerNames[i];
                if (!ReadDimension(layer + "Rows", out rows[i]))
                {
                    InvalidDimension(layer + " rows");
                    return;
                }
                if (!ReadDimension(layer + "Columns", out columns[i]))
                {
                    InvalidDimension(layer + " columns");
                    return;
                }
            }

            var size = (ComboBoxItem)Element<ComboBox>("InnerTileSize").SelectedItem;
            if (size == null) { RejectLayout("Choose the size of an inner tile."); return; }
            int pages = (int)size.Tag;
            draftLayout = new RamMapLayout(rows[0], columns[0], rows[1], columns[1], rows[2], columns[2], pages);
            bool changed = pages != mapLayout.PagesPerInnerTile;
            for (int i = 0; i < LayerNames.Length; i++)
            {
                int count = rows[i] * columns[i];
                double bytesPerPage = Environment.SystemPageSize;
                SetText(LayerNames[i] + "Capacity", Number(count) + (count == 1 ? " tile" : " tiles") +
                    " × " + Size(draftLayout.PagesPerTile(i) * bytesPerPage) + " = " + Size(draftLayout.Span(i) * bytesPerPage));
                changed |= rows[i] != mapLayout.Rows(i) || columns[i] != mapLayout.Columns(i);
            }
            Notice("LayoutError", null);
            Element<Button>("ApplyLayout").IsEnabled = changed;
        }

        private void InvalidDimension(string field)
        {
            RejectLayout(field + " must be a whole number from 1 to " + RamMapLayout.MaxDimension + ".");
        }

        private void RejectLayout(string message)
        {
            draftLayout = null;
            Element<Button>("ApplyLayout").IsEnabled = false;
            Notice("LayoutError", message);
            foreach (string name in LayerNames) SetText(name + "Capacity", "—");
        }

        private void ApplyDraftLayout()
        {
            var button = Element<Button>("ApplyLayout");
            if (draftLayout == null || !button.IsEnabled) return;
            button.IsEnabled = false;
            Notice("LayoutError", null);
            ApplyMapLayout(draftLayout);
        }

        private void SetGridShape(int layer)
        {
            int rows = mapLayout.Rows(layer), columns = mapLayout.Columns(layer);
            if (rows == displayedRows && columns == displayedColumns) return;
            displayedRows = rows;
            displayedColumns = columns;
            var grid = new FrameworkElementFactory(typeof(UniformGrid));
            grid.SetValue(UniformGrid.RowsProperty, rows);
            grid.SetValue(UniformGrid.ColumnsProperty, columns);
            Element<ListBox>("Tiles").ItemsPanel = new ItemsPanelTemplate(grid);
            SizeTileGrid();
        }

        private void SizeTileGrid()
        {
            if (displayedColumns == 0) return;
            double available = Element<Grid>("TileViewport").ActualWidth;
            // Keep the chosen proportions even on a clipped final window.
            const double preferredCellSize = 20;
            double side = available > 0 ? Math.Min(preferredCellSize, available / displayedColumns) : preferredCellSize;
            var tiles = Element<ListBox>("Tiles");
            tiles.Width = displayedColumns * side;
            tiles.Height = displayedRows * side;
        }
    }
}
