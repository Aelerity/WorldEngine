using System;
using System.Collections.Generic;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Ticket-123: where the game's water will stand once its sources run, on the 7 m water cells,
    /// and which planned roads it will cover. The planned water (<see cref="WaterPlan.SeedSurfaceAt"/>)
    /// is only where the plan put it; in the game every source keeps pumping, so water that cannot
    /// leave by its channel spreads: it runs downhill off a channel's end or over a low bank, fills
    /// every pit it reaches to the brim and runs on from there, and stands behind a road laid across
    /// its channel (a ground road flattens the terrain under it, so in the game it is a dam) until it
    /// runs over it. Honolulu (build b08b7289): the plan put creek water under 32 roads, the game found
    /// water over 136.
    /// </summary>
    /// <remarks>
    /// The model: the terrain on the water cells with every road's surface pressed into it (ground
    /// pieces bridge dips narrower than <see cref="RoadSpanMetres"/>, as the game lays a
    /// road between its ends; raised pieces under 8 m are solid to the water); the level each cell
    /// fills to before water can leave the map (priority flood from the sea and the map edge); then
    /// a flood from every planned water cell and the sea, highest first: water enters a lower cell,
    /// fills a pit to its brim plus a film, and off the water runs only downhill, at most
    /// <see cref="MaximumOverlandCells"/> cells from a pit or planned water. A road is in water where
    /// the predicted surface stands <see cref="WetMetres"/> over its surface.
    /// </remarks>
    public static class WaterSpread
    {
        /// <summary>Water running over ground or spilling over a brim stands this deep.</summary>
        public const float FilmMetres = 0.25f;

        /// <summary>A road is in water where the predicted surface stands this far above it.</summary>
        public const double WetMetres = 0.2;

        /// <summary>The game's sea washes this high over the shore it meets (game metres over sea level), <see cref="SeaReachMetres"/> inland.</summary>
        public const double SeaSurfaceMetres = 2d;

        /// <summary>How far past the planned coast the sea washes.</summary>
        public const double SeaReachMetres = 14d;

        /// <summary>Cells water runs downhill over dry ground from a channel, a lake or a filled pit.</summary>
        public const int MaximumOverlandCells = 60;

        /// <summary>A ground road bridges dips in the terrain narrower than this (a creek channel and its slopes).</summary>
        public const double RoadSpanMetres = 40d;

        // Raised pieces lower than this over the ground are solid to the water (Game.Net elevation limit 2 x 4 m).
        private const double ElevatedMetres = 8d;
        private const double TunnelMetres = -6d;
        private const double SampleMetres = 2d;
        private const float PitMetres = 0.05f;

        /// <summary>Predicts the game's water over the plan; <paramref name="width"/> gives each piece's road width.</summary>
        public static WaterSpreadResult Predict(WaterPlan water, Func<double, double, double> ground, IEnumerable<RoadSubmission> roads, Func<RoadSubmission, double> width, double seaSurfaceMetres = SeaSurfaceMetres)
            => Predict(water, ground, roads, width, seaSurfaceMetres, inspectRoads: true);

        internal static WaterSpreadResult Forecast(WaterPlan water, Func<double, double, double> ground, IEnumerable<RoadSubmission> roads, Func<RoadSubmission, double> width,
            bool recordFlowOrder = false)
            => Predict(water, ground, roads, width, SeaSurfaceMetres, inspectRoads: false, recordFlowOrder: recordFlowOrder);

        private static WaterSpreadResult Predict(WaterPlan water, Func<double, double, double> ground, IEnumerable<RoadSubmission> roads, Func<RoadSubmission, double> width,
            double seaSurfaceMetres, bool inspectRoads, bool recordFlowOrder = false)
        {
            int n = water.Resolution;
            double cell = water.CellSizeMetres, half = water.MapSizeMetres / 2d;
            var g = new float[n * n];
            for (int c = 0; c < g.Length; c++) g[c] = (float)ground((c % n + 0.5) * cell - half, half - (c / n + 0.5) * cell);
            var pieces = inspectRoads ? new List<(RoadSubmission Piece, double Half, RoadPoint[] Points, double[] Heights, double[] Grounds)>() : null;
            // Press the road profile into the water cells. A forecast does not need to keep the profiles.
            RoadPoint[] points = Array.Empty<RoadPoint>();
            double[] heights = Array.Empty<double>(), grounds = Array.Empty<double>();
            bool solidOnly = false;
            float h = 0;
            void Press(int cellIndex) { if (!solidOnly || h > g[cellIndex]) g[cellIndex] = h; }
            Action<int> press = Press;
            foreach (RoadSubmission s in roads)
            {
                double length = RoadsFinish.LengthOf(s);
                int samples = Math.Max(2, (int)Math.Ceiling(length / SampleMetres));
                if (inspectRoads || points.Length <= samples)
                {
                    points = new RoadPoint[samples + 1];
                    heights = new double[samples + 1];
                    grounds = new double[samples + 1];
                }
                Profile(s, ground, length, samples, points, heights, grounds);
                double roadHalfWidth = width(s) / 2d;
                pieces?.Add((s, roadHalfWidth, points, heights, grounds));
                for (int i = 0; i <= samples; i++)
                {
                    double elevation = heights[i] - grounds[i];
                    if (elevation >= ElevatedMetres || elevation < TunnelMetres) continue;
                    solidOnly = elevation > 1d;
                    h = (float)heights[i];
                    ForCells(water, points[i], roadHalfWidth, press);
                }
            }

            // The level each cell fills to before its water can leave the map.
            var fill = new float[n * n];
            var heap = new Heap(n * n / 8);
            var neighbours = new int[4];
            for (int c = 0; c < fill.Length; c++)
            {
                fill[c] = float.NaN;
                int row = c / n, col = c % n;
                if (water.IsSea(row, col)) { fill[c] = Math.Min(g[c], 0f); heap.Push(fill[c], c); }
                else if (row == 0 || col == 0 || row == n - 1 || col == n - 1) { fill[c] = g[c]; heap.Push(g[c], c); }
            }
            while (heap.Count > 0)
            {
                (float level, int c) = heap.Pop();
                int count = Neighbours(c, n, neighbours);
                for (int i = 0; i < count; i++)
                {
                    int next = neighbours[i];
                    if (!float.IsNaN(fill[next])) continue;
                    fill[next] = Math.Max(g[next], level);
                    heap.Push(fill[next], next);
                }
            }

            // The water, highest first (a max-heap on minus the level).
            var surface = new float[n * n];
            var steps = new int[n * n];
            var planned = new bool[n * n];
            var entrance = inspectRoads ? null : new int[n * n];
            var entranceHead = inspectRoads ? null : new float[n * n];
            var flowOrder = recordFlowOrder ? new int[n * n] : null;
            int arrival = 0;
            heap.FlowOrder = water.RoadRepairFlowOrder;
            for (int c = 0; c < surface.Length; c++)
            {
                surface[c] = float.NaN;
                if (water.IsSea(c / n, c % n)) surface[c] = 0f;
                else
                {
                    float s = water.SeedSurfaceAtCell(c);
                    if (!(s > g[c])) continue;
                    surface[c] = s;
                }
                planned[c] = true;
                heap.Push(-surface[c], c);
            }
            while (heap.Count > 0)
            {
                (float negative, int c) = heap.Pop();
                float level = -negative;
                if (level < surface[c]) continue;
                if (flowOrder != null) flowOrder[c] = ++arrival;
                int count = Neighbours(c, n, neighbours);
                for (int i = 0; i < count; i++)
                {
                    int next = neighbours[i];
                    if (g[next] >= level - 1e-3f) continue;
                    bool pit = fill[next] > g[next] + PitMetres;
                    // Off the water it only runs downhill or along flat ground (a road's crown).
                    if (!pit && steps[c] > 0 && g[next] > g[c] + 0.01f) continue;
                    int step = planned[next] ? 0 : steps[c] + 1;
                    if (step > MaximumOverlandCells) continue;
                    float candidate = Math.Min(level, (pit ? fill[next] : g[next]) + FilmMetres);
                    if (!float.IsNaN(surface[next]) && candidate <= surface[next] + 1e-3f) continue;
                    surface[next] = candidate;
                    steps[next] = step;
                    if (entrance != null && entranceHead != null && !planned[next])
                    {
                        entrance[next] = planned[c] ? next + 1 : entrance[c];
                        if (planned[c]) entranceHead[next] = level;
                    }
                    heap.Push(-candidate, next);
                }
            }

            // The roads under it.
            var flooded = new Dictionary<string, (double Depth, RoadPoint At, int Level, double Elevation, string Cause)>(StringComparer.Ordinal);
            if (pieces == null) return new WaterSpreadResult(water, surface, g, flooded, entrance, entranceHead, flowOrder);
            foreach (var p in pieces)
                for (int i = 0; i < p.Points.Length; i++)
                {
                    double elevation = p.Heights[i] - p.Grounds[i];
                    if (elevation < TunnelMetres) continue;
                    double road = p.Heights[i];
                    double worst = 0;
                    string cause = "";
                    ForCells(water, p.Points[i], p.Half, c =>
                    {
                        float s = surface[c];
                        if (float.IsNaN(s) || !(s - road > worst)) return;
                        worst = s - road;
                        cause = !planned[c] ? (fill[c] > g[c] + PitMetres ? "pool" : "overland")
                            : s > water.SeedSurfaceAtCell(c) + 0.05 ? "dammed" : "planned";
                    });
                    // The sea washes over a low shore beside it.
                    if (road < seaSurfaceMetres)
                        ForCells(water, p.Points[i], p.Half + SeaReachMetres, c =>
                        {
                            if (water.IsSea(c / n, c % n) && seaSurfaceMetres - road > worst) { worst = seaSurfaceMetres - road; cause = "sea"; }
                        });
                    if (worst < WetMetres) continue;
                    if (!flooded.TryGetValue(p.Piece.SourceId, out var was) || worst > was.Depth) flooded[p.Piece.SourceId] = (worst, p.Points[i], p.Piece.Level, elevation, cause);
                }
            return new WaterSpreadResult(water, surface, g, flooded);
        }

        // Samples along a piece: point, road surface height, ground under it.
        private static void Profile(RoadSubmission s, Func<double, double, double> ground, double length, int m,
            RoadPoint[] points, double[] heights, double[] grounds)
        {
            for (int i = 0; i <= m; i++)
            {
                points[i] = RoadsFinish.PointAt(s, i / (double)m);
                grounds[i] = ground(points[i].X, points[i].Z);
            }
            if (s.Level != 0)
            {
                for (int i = 0; i <= m; i++) heights[i] = s.HeightAt(i / (double)m);
                return;
            }
            int k = Math.Max(1, (int)Math.Round(RoadSpanMetres / (length / m)));
            for (int i = 0; i <= m; i++)
            {
                double left = double.NegativeInfinity, right = double.NegativeInfinity;
                for (int j = Math.Max(0, i - k); j <= i; j++) left = Math.Max(left, grounds[j]);
                for (int j = i; j <= Math.Min(m, i + k); j++) right = Math.Max(right, grounds[j]);
                heights[i] = Math.Max(grounds[i], Math.Min(left, right));
            }
        }

        internal static void ForCells(WaterPlan water, RoadPoint p, double radius, Action<int> take)
        {
            int n = water.Resolution;
            double cell = water.CellSizeMetres, half = water.MapSizeMetres / 2d;
            double reach = Math.Max(radius, cell / 2d);
            int c0 = Math.Max(0, (int)Math.Floor((p.X - reach + half) / cell)), c1 = Math.Min(n - 1, (int)Math.Floor((p.X + reach + half) / cell));
            int r0 = Math.Max(0, (int)Math.Floor((half - p.Z - reach) / cell)), r1 = Math.Min(n - 1, (int)Math.Floor((half - p.Z + reach) / cell));
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    double x = (c + 0.5) * cell - half - p.X, z = half - (r + 0.5) * cell - p.Z;
                    // A cell counts when the road covers its centre, or the road falls inside the cell.
                    if (x * x + z * z <= reach * reach || (Math.Abs(x) <= cell / 2d && Math.Abs(z) <= cell / 2d)) take(r * n + c);
                }
        }

        private static int Neighbours(int c, int n, int[] neighbours)
        {
            int r = c / n, col = c % n;
            int count = 0;
            if (r > 0) neighbours[count++] = c - n;
            if (r < n - 1) neighbours[count++] = c + n;
            if (col > 0) neighbours[count++] = c - 1;
            if (col < n - 1) neighbours[count++] = c + 1;
            return count;
        }

        private sealed class Heap
        {
            private float[] _keys;
            private int[] _values;
            internal int[]? FlowOrder { get; set; }
            public int Count { get; private set; }

            public Heap(int capacity) { _keys = new float[Math.Max(16, capacity)]; _values = new int[_keys.Length]; }

            public void Push(float key, int value)
            {
                if (Count == _keys.Length) { Array.Resize(ref _keys, Count * 2); Array.Resize(ref _values, Count * 2); }
                int i = Count++;
                while (i > 0)
                {
                    int parent = (i - 1) / 2;
                    if (!Before(key, value, _keys[parent], _values[parent])) break;
                    _keys[i] = _keys[parent]; _values[i] = _values[parent]; i = parent;
                }
                _keys[i] = key; _values[i] = value;
            }

            public (float, int) Pop()
            {
                float key = _keys[0]; int value = _values[0];
                Count--;
                if (Count > 0)
                {
                    float k = _keys[Count]; int v = _values[Count];
                    int i = 0;
                    while (true)
                    {
                        int child = 2 * i + 1;
                        if (child >= Count) break;
                        if (child + 1 < Count && Before(_keys[child + 1], _values[child + 1], _keys[child], _values[child])) child++;
                        if (!Before(_keys[child], _values[child], k, v)) break;
                        _keys[i] = _keys[child]; _values[i] = _values[child]; i = child;
                    }
                    _keys[i] = k; _values[i] = v;
                }
                return (key, value);
            }

            private bool Before(float a, int cellA, float b, int cellB) => a < b
                || a == b && FlowOrder is int[] order && Rank(cellA, order) < Rank(cellB, order);

            private static int Rank(int cell, int[] order) => order[cell] != 0 ? order[cell] : order.Length + cell;
        }
    }

    /// <summary>The game's predicted water (<see cref="WaterSpread"/>).</summary>
    public sealed class WaterSpreadResult
    {
        private readonly WaterPlan _water;
        private readonly float[] _surface, _ground;
        private readonly int[]? _entrance;
        private readonly float[]? _entranceHead;

        internal WaterSpreadResult(WaterPlan water, float[] surface, float[] ground, Dictionary<string, (double Depth, RoadPoint At, int Level, double Elevation, string Cause)> flooded,
            int[]? entrance = null, float[]? entranceHead = null, int[]? flowOrder = null)
        {
            _water = water; _surface = surface; _ground = ground; Flooded = flooded;
            _entrance = entrance; _entranceHead = entranceHead;
            FlowOrder = flowOrder;
        }

        internal int[]? FlowOrder { get; }

        internal double SurfaceUnder(RoadPoint at, double halfWidth)
        {
            double surface = double.NegativeInfinity;
            WaterSpread.ForCells(_water, at, halfWidth, c =>
            {
                if (_surface[c] > surface) surface = _surface[c];
                float seed = _water.SeedSurfaceAtCell(c);
                if (seed > surface) surface = seed;
            });
            return surface;
        }

        internal (RoadPoint At, double Head)? BankAt(double x, double z)
        {
            int c = Cell(x, z);
            return c < 0 ? null : BankAt(c);
        }

        internal (RoadPoint At, double Head)? BankAt(int c)
        {
            if (_entrance == null || _entranceHead == null || _entrance[c] == 0) return null;
            int bank = _entrance[c] - 1;
            return (_water.CellCentre(bank / _water.Resolution, bank % _water.Resolution, _water.Resolution), _entranceHead[bank]);
        }

        internal bool WetsOutlineAt(int cell, double height) =>
            _surface[cell] - _ground[cell] >= WaterSpread.WetMetres && _surface[cell] > height - WaterSpread.WetMetres;

        /// <summary>Roads (source id) the predicted water stands on, with the deepest point.</summary>
        public IReadOnlyDictionary<string, (double Depth, RoadPoint At, int Level, double Elevation, string Cause)> Flooded { get; }

        /// <summary>The predicted water surface on the cell at (x, z), NaN where dry.</summary>
        public double SurfaceAt(double x, double z)
        {
            int c = Cell(x, z);
            return c < 0 ? double.NaN : _surface[c];
        }

        /// <summary>The cell's ground with the roads pressed in.</summary>
        public double GroundAt(double x, double z)
        {
            int c = Cell(x, z);
            return c < 0 ? double.NaN : _ground[c];
        }

        private int Cell(double x, double z)
        {
            int n = _water.Resolution;
            double cell = _water.CellSizeMetres, half = _water.MapSizeMetres / 2d;
            int col = (int)Math.Floor((x + half) / cell), row = (int)Math.Floor((half - z) / cell);
            return col < 0 || row < 0 || col >= n || row >= n ? -1 : row * n + col;
        }
    }
}
