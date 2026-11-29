using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The map tiles a new city starts with. The game lists a map under New Game only when its
    /// starting tiles hold surface or ground water (Game.UI.Editor.MapRequirementSystem, CS2 1.6.4f1),
    /// and a new editor map starts with the nine tiles round the centre
    /// (Game.Areas.MapTileSystem.LegacyGenerateMapTiles: a 23 x 23 grid of 623.3043 m tiles, tiles
    /// 10 to 12 each way). Where those nine hold no planned water, the starting area is extended in
    /// a line of tiles to the nearest tile that does.
    /// </summary>
    public static class StartTiles
    {
        public const int Grid = 23;
        public const double TileMetres = 623.3043;

        /// <summary>The share of a tile's area that planned sea must cover for the tile to count as wet.</summary>
        private const double SeaShare = 0.02;

        /// <summary>Planned inland water points (at least this deep) a tile needs to count as wet.</summary>
        private const int InlandPoints = 3;
        private const double InlandDepthMetres = 0.5;

        /// <summary>The nine tiles a new editor map starts with.</summary>
        public static IReadOnlyList<(int X, int Z)> Default { get; } =
            (from z in Enumerable.Range(10, 3) from x in Enumerable.Range(10, 3) select (x, z)).ToArray();

        /// <summary>The tile at a point in CS2 metres from the map centre; outside the grid when the point is off the map.</summary>
        public static (int X, int Z) TileAt(double x, double z)
            => ((int)Math.Floor(x / TileMetres + Grid / 2d), (int)Math.Floor(z / TileMetres + Grid / 2d));

        /// <summary>The tiles that hold planned water: sea over a share of the tile, or several planned points of a lake, river or canal.</summary>
        public static ISet<(int X, int Z)> WetTiles(WaterPlan water)
        {
            var wet = new HashSet<(int, int)>();
            double cell = water.CellSizeMetres, half = water.MapSizeMetres / 2d;
            {
                var cells = new Dictionary<(int, int), int>();
                for (int r = 0; r < water.Resolution; r++)
                    for (int c = 0; c < water.Resolution; c++)
                    {
                        if (!water.IsSea(r, c)) continue;
                        var tile = TileAt(-half + (c + 0.5) * cell, half - (r + 0.5) * cell);
                        cells.TryGetValue(tile, out int n);
                        cells[tile] = n + 1;
                    }
                double needed = SeaShare * TileMetres * TileMetres / (cell * cell);
                foreach (var t in cells.Where(t => t.Value >= needed)) wet.Add(t.Key);
            }
            foreach (var tile in water.Bodies.SelectMany(b => b.CheckPoints).Where(p => p.PlannedDepthMetres >= InlandDepthMetres)
                .GroupBy(p => TileAt(p.X, p.Z)).Where(g => g.Count() >= InlandPoints))
                wet.Add(tile.Key);
            wet.RemoveWhere(t => !OnGrid(t));
            return wet;
        }

        /// <summary>
        /// The tiles to add to the starting tiles so they reach water: none when a starting tile is
        /// already wet or the map has no wet tile; otherwise the tiles in a line (east or west first,
        /// then north or south) from the nearest starting tile to the nearest wet tile, that tile included.
        /// </summary>
        public static IReadOnlyList<(int X, int Z)> ToWater(IReadOnlyCollection<(int X, int Z)> start, ISet<(int X, int Z)> wet)
        {
            if (start.Count == 0 || wet.Count == 0 || start.Any(wet.Contains)) return Array.Empty<(int, int)>();
            var best = (from s in start from w in wet
                        let d = Math.Abs(s.X - w.X) + Math.Abs(s.Z - w.Z)
                        orderby d, w.X, w.Z, s.X, s.Z
                        select (From: s, To: w)).First();
            var added = new List<(int, int)>();
            var at = best.From;
            while (at != best.To)
            {
                at = at.X != best.To.X ? (at.X + Math.Sign(best.To.X - at.X), at.Z) : (at.X, at.Z + Math.Sign(best.To.Z - at.Z));
                if (!start.Contains(at)) added.Add(at);
            }
            return added;
        }

        private static bool OnGrid((int X, int Z) t) => t.X >= 0 && t.X < Grid && t.Z >= 0 && t.Z < Grid;
    }
}