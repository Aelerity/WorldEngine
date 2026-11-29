using System;
using System.IO;
using System.IO.Compression;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// The Köppen-Geiger climate zone of a point, from the 1991-2020 map of Beck et al. (2023,
    /// Scientific Data 10, 724; CC BY 4.0) at 0.1 degree, shipped inside Core as an embedded
    /// resource (165 kB) made by tools/koppen/make_koppen_grid.py. No download is needed.
    /// Codes are the dataset's: 0 sea or no data, 1 Af to 30 EF.
    /// </summary>
    public static class KoppenGeiger
    {
        private const string Resource = "WorldEngine.Core.Trees.koppen-geiger-0p1.bin";
        private const double CellDegrees = 0.1;

        private static readonly Lazy<Grid> Map = new Lazy<Grid>(Load);

        /// <summary>Symbols and descriptions in the dataset's order (legend.txt of the dataset).</summary>
        private static readonly (string Symbol, string Description)[] Legend =
        {
            ("", "sea"),
            ("Af", "tropical rainforest"), ("Am", "tropical monsoon"), ("Aw", "tropical savannah"),
            ("BWh", "hot desert"), ("BWk", "cold desert"), ("BSh", "hot steppe"), ("BSk", "cold steppe"),
            ("Csa", "temperate, dry hot summer"), ("Csb", "temperate, dry warm summer"), ("Csc", "temperate, dry cold summer"),
            ("Cwa", "temperate, dry winter, hot summer"), ("Cwb", "temperate, dry winter, warm summer"), ("Cwc", "temperate, dry winter, cold summer"),
            ("Cfa", "temperate, no dry season, hot summer"), ("Cfb", "temperate, no dry season, warm summer"), ("Cfc", "temperate, no dry season, cold summer"),
            ("Dsa", "cold, dry hot summer"), ("Dsb", "cold, dry warm summer"), ("Dsc", "cold, dry cold summer"), ("Dsd", "cold, dry summer, very cold winter"),
            ("Dwa", "cold, dry winter, hot summer"), ("Dwb", "cold, dry winter, warm summer"), ("Dwc", "cold, dry winter, cold summer"), ("Dwd", "cold, dry winter, very cold winter"),
            ("Dfa", "cold, no dry season, hot summer"), ("Dfb", "cold, no dry season, warm summer"), ("Dfc", "cold, no dry season, cold summer"), ("Dfd", "cold, no dry season, very cold winter"),
            ("ET", "tundra"), ("EF", "ice cap"),
        };

        /// <summary>Highest code in the dataset.</summary>
        public const int MaxCode = 30;

        /// <summary>The zone code at a point; 0 over sea.</summary>
        public static int CodeAt(double latitudeDegrees, double longitudeDegrees)
        {
            if (double.IsNaN(latitudeDegrees) || double.IsNaN(longitudeDegrees)) return 0;
            Grid grid = Map.Value;
            int row = (int)Math.Floor((90d - latitudeDegrees) / CellDegrees);
            double lon = ((longitudeDegrees + 180d) % 360d + 360d) % 360d;
            int col = (int)Math.Floor(lon / CellDegrees);
            row = Math.Max(0, Math.Min(grid.Height - 1, row));
            col = Math.Max(0, Math.Min(grid.Width - 1, col));
            // Walk the row's runs: (code, length as two little-endian bytes).
            int at = grid.RowStart[row], runs = grid.Runs[at] | grid.Runs[at + 1] << 8, c = 0;
            at += 2;
            for (int k = 0; k < runs; k++, at += 3)
            {
                c += grid.Runs[at + 1] | grid.Runs[at + 2] << 8;
                if (col < c) return grid.Runs[at];
            }
            return 0;
        }

        /// <summary>"Cfb".</summary>
        public static string Symbol(int code) => code > 0 && code <= MaxCode ? Legend[code].Symbol : "none";

        /// <summary>"temperate, no dry season, warm summer".</summary>
        public static string Description(int code) => code > 0 && code <= MaxCode ? Legend[code].Description : "sea";

        /// <summary>Reads the resource and checks every row adds up to the width; keeps the rows run-length coded (about 0.4 MB).</summary>
        private static Grid Load()
        {
            using Stream? stream = typeof(KoppenGeiger).Assembly.GetManifestResourceStream(Resource);
            if (stream == null) throw new InvalidOperationException("the climate zone map " + Resource + " is missing from WorldEngine.Core");
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var bytes = new MemoryStream();
            gzip.CopyTo(bytes);
            byte[] data = bytes.ToArray();
            if (data.Length < 8 || data[0] != 'W' || data[1] != 'E' || data[2] != 'K' || data[3] != 'G')
                throw new InvalidDataException("the climate zone map has an unknown format");
            int width = data[4] | data[5] << 8, height = data[6] | data[7] << 8;
            var starts = new int[height];
            int at = 8;
            for (int r = 0; r < height; r++)
            {
                starts[r] = at;
                int runs = data[at] | data[at + 1] << 8, c = 0;
                at += 2;
                for (int k = 0; k < runs; k++, at += 3)
                {
                    if (data[at] > MaxCode) throw new InvalidDataException("the climate zone map has an unknown zone code " + data[at]);
                    c += data[at + 1] | data[at + 2] << 8;
                }
                if (c != width) throw new InvalidDataException("the climate zone map has a row of " + c + " cells instead of " + width);
            }
            return new Grid(width, height, data, starts);
        }

        private sealed class Grid
        {
            public Grid(int width, int height, byte[] runs, int[] rowStart) { Width = width; Height = height; Runs = runs; RowStart = rowStart; }
            public readonly int Width, Height;
            public readonly byte[] Runs;
            public readonly int[] RowStart;
        }
    }
}
