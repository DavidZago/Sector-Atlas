using System.Globalization;

namespace DiskMap
{
    internal static class ByteSize
    {
        private static readonly string[] Units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB", "ZiB", "YiB" };

        internal static string Format(decimal bytes, bool lowerBound = false)
        {
            int unit = 0;
            while (bytes >= 1024 && unit < Units.Length - 1)
            {
                bytes /= 1024;
                ++unit;
            }
            if (lowerBound) bytes = decimal.Truncate(bytes * 100) / 100;
            return bytes.ToString("0.##", CultureInfo.InvariantCulture) + " " + Units[unit];
        }
    }
}
