using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DiskMap
{
    internal static class RamLayoutPreferences
    {
        internal static string UserPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                      "SectorAtlas", "ram-layout.ini"); }
        }

        internal static RamMapLayout Load(string path)
        {
            try
            {
                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadAllLines(path))
                {
                    string entry = line.Trim();
                    if (entry.Length == 0 || entry.StartsWith("#", StringComparison.Ordinal)) continue;
                    int separator = entry.IndexOf('=');
                    if (separator <= 0) return RamMapLayout.Default;
                    string key = entry.Substring(0, separator).Trim();
                    if (fields.ContainsKey(key)) return RamMapLayout.Default;
                    fields[key] = entry.Substring(separator + 1).Trim();
                }
                int pages, outerRows, outerCols, middleRows, middleCols, innerRows, innerCols;
                string group;
                if (!fields.TryGetValue("innerTilePages", out group) ||
                    !int.TryParse(group, NumberStyles.None, CultureInfo.InvariantCulture, out pages) ||
                    Array.IndexOf(RamMapLayout.InnerPageCounts, pages) < 0 ||
                    !ReadShape(fields, "outer", out outerRows, out outerCols) ||
                    !ReadShape(fields, "middle", out middleRows, out middleCols) ||
                    !ReadShape(fields, "inner", out innerRows, out innerCols)) return RamMapLayout.Default;
                return new RamMapLayout(outerRows, outerCols, middleRows, middleCols, innerRows, innerCols, pages);
            }
            catch (IOException) { return RamMapLayout.Default; }
            catch (UnauthorizedAccessException) { return RamMapLayout.Default; }
        }

        private static bool ReadShape(Dictionary<string, string> fields, string key, out int rows, out int columns)
        {
            rows = columns = 0;
            string shape;
            if (!fields.TryGetValue(key, out shape)) return false;
            string[] sides = shape.Split('x', 'X');
            return sides.Length == 2 &&
                int.TryParse(sides[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out rows) &&
                int.TryParse(sides[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out columns) &&
                rows >= 1 && rows <= RamMapLayout.MaxDimension && columns >= 1 && columns <= RamMapLayout.MaxDimension;
        }

        internal static void Save(string path, RamMapLayout layout)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(directory);
            string pending = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            string text = string.Format(CultureInfo.InvariantCulture,
                "# Rows x columns per RAM map layer\r\nouter={0}x{1}\r\nmiddle={2}x{3}\r\ninner={4}x{5}\r\ninnerTilePages={6}\r\n",
                layout.Rows(0), layout.Columns(0), layout.Rows(1), layout.Columns(1),
                layout.Rows(2), layout.Columns(2), layout.PagesPerInnerTile);
            try
            {
                File.WriteAllText(pending, text, new UTF8Encoding(false));
                if (!File.Exists(path))
                {
                    try { File.Move(pending, path); return; }
                    catch (IOException) { if (!File.Exists(path)) throw; }
                }
                File.Replace(pending, path, null);
            }
            finally { File.Delete(pending); }
        }
    }
}
