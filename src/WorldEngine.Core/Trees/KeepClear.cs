using System;
using System.Collections.Generic;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// An area trees must keep clear of, such as water or a road corridor. The Trees Layer takes
    /// any number of them; each one counts the trees it removed for the Import report. Points are
    /// CS2 metres from the map centre (x east, z north). <see cref="Contains"/> is called from
    /// several threads at once and must not change state.
    /// </summary>
    public sealed class KeepClear
    {
        private readonly Func<double, double, bool> _contains;

        /// <param name="what">What is kept clear, for the Import report, for example "water".</param>
        public KeepClear(string what, Func<double, double, bool> contains)
        {
            if (string.IsNullOrWhiteSpace(what)) throw new ArgumentException("Say what is kept clear.", nameof(what));
            What = what;
            _contains = contains ?? throw new ArgumentNullException(nameof(contains));
        }

        public string What { get; }

        public bool Contains(double x, double z) => _contains(x, z);

        /// <summary>The sea, lakes, rivers and canals of a water plan; dry stream channels are not water.</summary>
        public static KeepClear Water(WaterPlan water)
        {
            if (water == null) throw new ArgumentNullException(nameof(water));
            return new KeepClear("water", water.IsWaterAt);
        }

        /// <summary>
        /// Corridors along lines, such as roads, paths or rail: a point within
        /// <paramref name="halfWidth"/> of a line is inside. Each line carries its own half width.
        /// </summary>
        public static KeepClear Corridors(string what, IEnumerable<(IReadOnlyList<Cs2HorizontalCoordinate> Line, double HalfWidth)> lines)
        {
            var index = new CorridorIndex(lines ?? throw new ArgumentNullException(nameof(lines)));
            return new KeepClear(what, index.Contains);
        }

        /// <summary>Segments bucketed on a coarse grid so a point checks only the segments near it.</summary>
        private sealed class CorridorIndex
        {
            private const double Bucket = 64d;
            private readonly Dictionary<long, List<Segment>> _buckets = new Dictionary<long, List<Segment>>();

            public CorridorIndex(IEnumerable<(IReadOnlyList<Cs2HorizontalCoordinate> Line, double HalfWidth)> lines)
            {
                foreach ((IReadOnlyList<Cs2HorizontalCoordinate> line, double halfWidth) in lines)
                {
                    if (line == null || halfWidth <= 0) continue;
                    for (int i = 0; i + 1 < line.Count; i++)
                    {
                        var s = new Segment(line[i], line[i + 1], halfWidth);
                        int x0 = Cell(Math.Min(s.Ax, s.Bx) - halfWidth), x1 = Cell(Math.Max(s.Ax, s.Bx) + halfWidth);
                        int z0 = Cell(Math.Min(s.Az, s.Bz) - halfWidth), z1 = Cell(Math.Max(s.Az, s.Bz) + halfWidth);
                        for (int bx = x0; bx <= x1; bx++)
                            for (int bz = z0; bz <= z1; bz++)
                            {
                                long key = Key(bx, bz);
                                if (!_buckets.TryGetValue(key, out List<Segment>? list)) _buckets[key] = list = new List<Segment>();
                                list.Add(s);
                            }
                    }
                }
            }

            public bool Contains(double x, double z)
            {
                if (!_buckets.TryGetValue(Key(Cell(x), Cell(z)), out List<Segment>? list)) return false;
                foreach (Segment s in list) if (s.Within(x, z)) return true;
                return false;
            }

            private static int Cell(double v) => (int)Math.Floor(v / Bucket);

            private static long Key(int x, int z) => ((long)x << 32) ^ (uint)z;

            private readonly struct Segment
            {
                public Segment(Cs2HorizontalCoordinate a, Cs2HorizontalCoordinate b, double halfWidth)
                {
                    Ax = a.X; Az = a.Z; Bx = b.X; Bz = b.Z; HalfWidth = halfWidth;
                }

                public double Ax { get; }
                public double Az { get; }
                public double Bx { get; }
                public double Bz { get; }
                public double HalfWidth { get; }

                public bool Within(double x, double z)
                {
                    double dx = Bx - Ax, dz = Bz - Az, length = dx * dx + dz * dz;
                    double t = length <= 0 ? 0 : Math.Max(0, Math.Min(1, ((x - Ax) * dx + (z - Az) * dz) / length));
                    double ex = Ax + t * dx - x, ez = Az + t * dz - z;
                    return ex * ex + ez * ez <= HalfWidth * HalfWidth;
                }
            }
        }
    }
}
