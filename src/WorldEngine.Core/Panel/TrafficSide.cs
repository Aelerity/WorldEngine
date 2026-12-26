using System;
using System.IO;
using System.IO.Compression;

namespace WorldEngine.Core.Panel
{
    /// <summary>Local driving conventions by 0.01 degree cell. See tools/traffic/make_grid.py.</summary>
    internal static class TrafficSide
    {
        private static readonly Lazy<(ushort Start, ushort End, bool Left)[][]> Rows =
            new Lazy<(ushort, ushort, bool)[][]>(ReadGrid);

        internal static bool? LeftAt(double latitude, double longitude) =>
            Cell((int)Math.Floor((latitude + 90) * 100), (int)Math.Floor((longitude + 180) * 100)).Side;

        /// <summary>
        /// The side at the centre, or, when the centre lies in water or anywhere else without a country, at the
        /// nearest land within the distance (half the map): a centre in Osaka Bay drives on the left like the city around it.
        /// Null where two countries meet, and where no land is near.
        /// </summary>
        internal static bool? LeftNear(double latitude, double longitude, double withinMetres)
        {
            int row = (int)Math.Floor((latitude + 90) * 100), column = (int)Math.Floor((longitude + 180) * 100);
            (bool Known, bool? Side) centre = Cell(row, column);
            if (centre.Known) return centre.Side;
            const double cellMetres = 1112d; // 0.01 degree of latitude
            double eastMetres = cellMetres * Math.Max(0.05, Math.Cos(latitude * Math.PI / 180));
            int rows = (int)Math.Ceiling(withinMetres / cellMetres), columns = (int)Math.Ceiling(withinMetres / eastMetres);
            double nearest = withinMetres * withinMetres;
            bool? side = null;
            for (int y = -rows; y <= rows; y++)
                for (int x = -columns; x <= columns; x++)
                {
                    double north = y * cellMetres, east = x * eastMetres, distance = north * north + east * east;
                    if (distance > nearest) continue;
                    (bool Known, bool? Side) cell = Cell(row + y, ((column + x) % 36000 + 36000) % 36000);
                    if (!cell.Known) continue;
                    nearest = distance;
                    side = cell.Side;
                }
            return side;
        }

        // Known: some country covers the cell. Side: null when countries driving on different sides share it.
        private static (bool Known, bool? Side) Cell(int row, int column)
        {
            if (row < 0 || row >= Rows.Value.Length) return (false, null);
            bool? side = null;
            foreach (var span in Rows.Value[row])
            {
                if (span.Start > column) break;
                if (column >= span.End) continue;
                if (side.HasValue && side != span.Left) return (true, null);
                side = span.Left;
            }
            return (side.HasValue, side);
        }

        private static (ushort, ushort, bool)[][] ReadGrid()
        {
            using var stream = typeof(TrafficSide).Assembly.GetManifestResourceStream("WorldEngine.Core.Panel.traffic-side.gz");
            if (stream == null) return Array.Empty<(ushort, ushort, bool)[]>();
            using var reader = new BinaryReader(new GZipStream(stream, CompressionMode.Decompress));
            var rows = new (ushort, ushort, bool)[18000][];
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i] = new (ushort, ushort, bool)[reader.ReadUInt16()];
                for (int j = 0; j < row.Length; j++)
                    row[j] = (reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadBoolean());
            }
            return rows;
        }
    }
}
