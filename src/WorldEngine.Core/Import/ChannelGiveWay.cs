using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Ticket-122: a ground road running beside a river or creek (not across it) inside the channel
    /// planned for it, which is wider than the stream for the game's 7 m water cells (Monaco's Route de
    /// Laghet, Honolulu's Koali Road). The water gives way, not the road: the planned water is taken out
    /// of the cells under the road and a margin beside it, and the ground there is raised to stay
    /// <see cref="FreeboardMetres"/> above the water's surface (as cuttings do, ticket-116), with banks
    /// down to the channel and gentle ramps along the road; the water left in the channel keeps its
    /// bed, so the stream still flows past. The road stays whole, connected and on the
    /// ground; the water report gets an Approximated entry saying the channel was narrowed.
    /// The Roads Layer notes the stretches while it finishes each pass (RoadsFinish) and narrows the
    /// channels once, after its last pass.
    /// </summary>
    public sealed class ChannelGiveWay
    {
        /// <summary>The water's report note ({0} the water, {1} metres of road, {2} the roads).</summary>
        public const string NarrowedNote = "the channel of {0} was narrowed beside the road for {1:0} m ({2}), with the ground under the road raised above its water";

        /// <summary>The road's ground stays this far above the planned water surface beside it (the cuttings' freeboard).</summary>
        public const double FreeboardMetres = 0.8d;

        /// <summary>The planned water keeps this far clear of the road's edges.</summary>
        public const double MarginMetres = 1.5d;

        // The raised ground meets the ground beside the road this many metres across per metre of height, at most MaxBankMetres out.
        internal const double BankPerMetre = 1.5d;
        internal const double MaxBankMetres = 8d;
        // Along the road the raised ground ramps down at the street grade.
        private const double RampGrade = 0.08d;

        /// <summary>The channels narrowed beside a road: water feature and metres of road, one per water body.</summary>
        public static IReadOnlyList<(string Feature, double Metres)> Narrowed(WaterPlan water) =>
            water.Narrowed.Select(p => (p.Key.Feature, p.Value.Metres)).ToArray();

        /// <summary>
        /// Adds an Approximated water report entry for each channel narrowed beside a road (its own entry:
        /// water bodies can share a name, so the body's entry cannot be told apart from the others).
        /// </summary>
        public static void Report(WaterPlan? water, List<ReportEntry> report)
        {
            if (water == null) return;
            foreach (string feature in water.StreamsEndingAtRoads.OrderBy(f => f, StringComparer.Ordinal))
                report.Add(new ReportEntry(Outcome.Approximated, feature, "the stream ends at a ground-level highway crossing, with no surface water placed across the road"));
            foreach (var d in water.DriedBesideRoads.OrderBy(d => d.Feature, StringComparer.Ordinal))
            {
                string roads = d.Roads.Count <= 3 ? string.Join("; ", d.Roads) : string.Join("; ", d.Roads.Take(3)) + " and " + (d.Roads.Count - 3).ToString(CultureInfo.InvariantCulture) + " more";
                report.Add(new ReportEntry(Outcome.Approximated, d.Feature, string.Format(CultureInfo.InvariantCulture, DriedNote, d.Fall, d.Metres, roads)));
            }
            foreach (var p in water.Narrowed.OrderBy(p => p.Key.Feature, StringComparer.Ordinal))
            {
                SortedSet<string> r = p.Value.Roads;
                string roads = r.Count <= 3 ? string.Join("; ", r) : string.Join("; ", r.Take(3)) + " and " + (r.Count - 3).ToString(CultureInfo.InvariantCulture) + " more";
                report.Add(new ReportEntry(Outcome.Approximated, p.Key.Feature, string.Format(CultureInfo.InvariantCulture, NarrowedNote, WaterCrossings.Describe(p.Key), p.Value.Metres, roads)));
            }
        }

        /// <summary>A creek narrowed beside roads for at least this long, and falling at least <see cref="SteepCreekFallMetres"/>, is left dry.</summary>
        public const double LongNarrowingMetres = 300d;
        public const double SteepCreekFallMetres = 100d;
        public const string DriedNote = "a steep creek (it falls {0:0} m) whose channel would be narrowed beside roads for {1:0} m ({2}): the narrowed channel cannot carry its water, which would run over the roads and the ground beside them: carved as a dry channel";

        /// <summary>
        /// True for a creek that falls steeply and would be narrowed beside roads for a long way. In Zermatt the Täschbach
        /// falls 250 m into Täsch, where its channel was narrowed for 637 m; in the running game its water
        /// spread over the village (the owner, 2026-12-03). Rivers, canals and flat creeks (Davis's Willow Slough) keep their water.
        /// </summary>
        internal static bool DriesWhenNarrowed(WaterBody body, double narrowedMetres)
        {
            if (narrowedMetres < LongNarrowingMetres || !body.Feature.StartsWith("Stream", StringComparison.Ordinal) || body.Course.Count < 2) return false;
            return Fall(body) >= SteepCreekFallMetres && Fall(body) >= SteepCreekGradient * Length(body);
        }

        /// <summary>
        /// The fall per metre of course from which a creek is a torrent: Täschbach falls 663 m over 2.6 km (0.25)
        /// and Schalibach 1571 m over 5.2 km (0.30); Honolulu's valley streams, which hold their narrowed
        /// water, fall less than 0.10 (Kamanaiki Stream, 400 m over about 4.5 km).
        /// </summary>
        internal const double SteepCreekGradient = 0.15d;

        private static double Length(WaterBody body)
        {
            double length = 0d;
            for (int i = 1; i < body.Course.Count; i++)
                length += Math.Sqrt(Math.Pow(body.Course[i].X - body.Course[i - 1].X, 2) + Math.Pow(body.Course[i].Z - body.Course[i - 1].Z, 2));
            return length;
        }

        private static double Fall(WaterBody body) => body.Course.Max(c => c.SurfaceMetres) - body.Course.Min(c => c.SurfaceMetres);

        private readonly List<(RoadSubmission Piece, int From, int To, int Samples, double HalfWidth, double Metres, WaterBody Body)> _stretches =
            new List<(RoadSubmission, int, int, int, double, double, WaterBody)>();

        /// <summary>The stretches of road whose channel is to be narrowed.</summary>
        public int Count => _stretches.Count;

        /// <summary>
        /// Notes that the channel of <paramref name="body"/> gives way beside samples i..j (of n, along the
        /// piece) of a ground road, <paramref name="metres"/> of road. Nothing changes until <see cref="Apply"/>,
        /// so a Roads Layer pass planned again (and its bridges) sees the water and terrain as planned.
        /// </summary>
        internal void Add(RoadSubmission s, int i, int j, int n, double halfWidth, double metres, WaterBody body) => _stretches.Add((s, i, j, n, halfWidth, metres, body));

        /// <summary>
        /// Narrows the channels beside the stretches noted and raises the ground under the road above the
        /// water's surface; the water plan records each channel narrowed for <see cref="Report"/>.
        /// </summary>
        public void Apply(WaterPlan water, TerrainPlan terrain)
        {
            // A steep creek narrowed for a long way cannot carry its water past the roads: it stays dry (Täsch, 2026-12-03).
            foreach (var group in _stretches.GroupBy(st => st.Body).ToArray())
            {
                WaterBody body = group.Key;
                double metres = group.Sum(st => st.Metres);
                if (!DriesWhenNarrowed(body, metres)) continue;
                water.Dry(body);
                water.DriedBesideRoads.Add((body.Feature, Fall(body), metres, new SortedSet<string>(group.Select(st => st.Piece.Feature), StringComparer.Ordinal)));
                _stretches.RemoveAll(st => st.Body == body);
            }
            // Every target first, from the water as planned, so one stretch's narrowing does not hide the water from the next.
            var work = new List<(RoadPoint[] Points, double[] Target, int Lo, int Hi, double Flat)>();
            foreach (var st in _stretches)
            {
                int n = st.Samples;
                double flat = st.HalfWidth + MarginMetres, step = RoadsFinish.LengthOf(st.Piece) / n;
                int lo = st.From, hi = st.To;
                var points = new RoadPoint[n + 1];
                var target = new double[n + 1];
                for (int k = 0; k <= n; k++)
                {
                    points[k] = RoadsFinish.PointAt(st.Piece, k / (double)n);
                    target[k] = double.NegativeInfinity;
                }
                // The highest planned surface the road comes near.
                for (int k = lo; k <= hi; k++)
                {
                    double surface = HighestSurface(water, points[k], flat + water.CellSizeMetres);
                    if (surface > double.MinValue) target[k] = surface + FreeboardMetres;
                }
                // Ramps along the road at the street grade.
                for (int k = 1; k <= n; k++) target[k] = Math.Max(target[k], target[k - 1] - RampGrade * step);
                for (int k = n - 1; k >= 0; k--) target[k] = Math.Max(target[k], target[k + 1] - RampGrade * step);
                work.Add((points, target, lo, hi, flat));
                if (!water.Narrowed.TryGetValue(st.Body, out var was)) was = (0d, new SortedSet<string>(StringComparer.Ordinal));
                was.Roads.Add(st.Piece.Feature);
                water.Narrowed[st.Body] = (was.Metres + st.Metres, was.Roads);
            }
            foreach (var w in work)
                for (int k = w.Lo; k <= w.Hi; k++) water.ClearAround(w.Points[k].X, w.Points[k].Z, w.Flat);
            foreach (var w in work)
                for (int k = 0; k < w.Points.Length; k++)
                {
                    if (double.IsNegativeInfinity(w.Target[k])) continue;
                    RoadPoint at = w.Points[k];
                    double rise = w.Target[k] - terrain.HeightAt(at.X, at.Z);
                    if (rise <= 0) continue;
                    double outer = w.Flat + Math.Min(MaxBankMetres, BankPerMetre * rise);
                    (int r0, int c0) = terrain.SampleOf(at.X - outer, at.Z + outer);
                    (int r1, int c1) = terrain.SampleOf(at.X + outer, at.Z - outer);
                    for (int r = r0; r <= r1; r++)
                        for (int c = c0; c <= c1; c++)
                        {
                            (double x, double z) = terrain.PositionOf(r, c);
                            double d = Math.Sqrt((x - at.X) * (x - at.X) + (z - at.Z) * (z - at.Z));
                            // The water left in the channel keeps its bed: the banks stop at it.
                            if (d > outer || water.SeedDepthAt(x, z) > 0) continue;
                            terrain.RaiseTo(r, c, d <= w.Flat ? w.Target[k] : w.Target[k] - (d - w.Flat) / BankPerMetre);
                        }
                }
            _stretches.Clear();
        }

        /// <summary>
        /// The most the ground under a road is raised for the channel beside it to give way. The channel is
        /// carved into the valley floor, often under the road (Route de Laghet needs up to 6.3 m back); more
        /// means the planned water stands far above the road (a levelled step of a steep stream, a gorge),
        /// and the road is left as before there (Innsbruck: a track 40 m under a levelled stream surface
        /// became a spike).
        /// </summary>
        public const double MaxRiseMetres = 10d;

        /// <summary>How far the ground under a road at a point would be raised for the channel beside it to give way (negative: none).</summary>
        internal static double RiseAt(WaterPlan water, RoadPoint at, double halfWidth, double ground)
        {
            double surface = HighestSurface(water, at, halfWidth + MarginMetres + water.CellSizeMetres);
            return surface > double.MinValue ? surface + FreeboardMetres - ground : double.NegativeInfinity;
        }

        /// <summary>True when planned lake, river or creek water lies within reach of a point.</summary>
        internal static bool Touches(WaterPlan water, RoadPoint at, double reach) => !double.IsNegativeInfinity(HighestSurface(water, at, reach));

        // The highest planned lake, river or creek surface within reach of a point, or minus infinity.
        private static double HighestSurface(WaterPlan water, RoadPoint at, double reach) => water.HighestSurfaceAround(at.X, at.Z, reach);
    }
}
