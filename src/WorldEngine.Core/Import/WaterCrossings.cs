using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>What a road crosses where it runs over planned water (ticket #99).</summary>
    public enum WaterCrossingKind
    {
        /// <summary>A stream planned with water (a creek, ticket #77).</summary>
        Stream,
        River,
        Canal,
        Lake,
        Sea
    }

    /// <summary>
    /// One stretch of a ground-level road (no bridge tag) over planned water, long enough that the
    /// Roads Layer would otherwise leave it out (<see cref="RoadsFinish"/>), and what became of it.
    /// </summary>
    public sealed class WaterCrossing
    {
        internal WaterCrossing(string feature, string sourceId, WaterCrossingKind kind, string water, double lengthMetres, RoadPoint at)
        {
            Feature = feature; SourceId = sourceId; Kind = kind; Water = water; LengthMetres = lengthMetres; At = at;
        }

        /// <summary>The road's report entry.</summary>
        public string Feature { get; }

        public string SourceId { get; }

        public WaterCrossingKind Kind { get; }

        /// <summary>The water as the report names it, for example "the creek Mill Creek".</summary>
        public string Water { get; }

        /// <summary>The stretch over the water, between the last dry points on either bank.</summary>
        public double LengthMetres { get; }

        /// <summary>Which stretch of the plan it is (the same on every try of the bridge planning).</summary>
        internal string Key { get; set; } = string.Empty;

        // The crossings whose stretches share this one's bridge pieces (two close together), itself first.
        internal IReadOnlyList<WaterCrossing> Shared { get; set; } = Array.Empty<WaterCrossing>();

        internal IEnumerable<WaterCrossing> AndShared => Shared.Count > 0 ? Shared : new[] { this };

        /// <summary>The roads the stretch runs over (two where ways meet at the water).</summary>
        public IReadOnlyList<string> Features { get; internal set; } = Array.Empty<string>();

        /// <summary>The middle of the stretch.</summary>
        public RoadPoint At { get; }

        /// <summary>Planned as a short bridge (it may still be left out by the bridge planning: <see cref="Built"/>).</summary>
        public bool Bridged { get; internal set; }

        /// <summary>The crossing is kept as a bridge or causeway.</summary>
        public bool Built { get; internal set; }

        /// <summary>The planned bridge's length (the stretch, widened to what the game can build).</summary>
        public double BridgeLengthMetres { get; internal set; }
        internal bool Causeway { get; set; }
        internal IReadOnlyList<(RoadSubmission Road, int Lo, int Hi, int Intervals)> CausewayRuns { get; set; }
            = Array.Empty<(RoadSubmission, int, int, int)>();

        /// <summary>Why it is not planned as a bridge (the stretch is left out as before), or null.</summary>
        public string? NotBridged { get; internal set; }

        /// <summary>Why a bridge planned here was left out after all, or null.</summary>
        public string? LeftOut { get; internal set; }

        internal string LeftOutReason(string why) =>
            "a " + Metres(LengthMetres) + " stretch over " + Water + " has no mapped bridge, and no bridge fits there (" + why + ")";

        internal string BuiltNote() => "crosses " + Water + " without a mapped bridge: built as "
            + (Causeway ? "a causeway " : "a bridge ") + Metres(BridgeLengthMetres) + " long";

        private static string Metres(double v) => v.ToString("0", CultureInfo.InvariantCulture) + " m";
    }

    /// <summary>
    /// Ticket #99: a road that crosses a narrow planned water body (a creek, river or canal) where
    /// OpenStreetMap maps no bridge (often a culvert) is kept connected: the stretch over the water
    /// becomes a short bridge planned by <see cref="Bridges"/> (deck <see cref="Bridges.WaterClearanceMetres"/>
    /// over the planned water surface, ramps within the road type's grade, the usual junction rules),
    /// reported Approximated. Before, it was left out and the road ended at both banks.
    /// </summary>
    /// <remarks>
    /// <para>What the game needs (CS2 1.6.4f1, checked read-only in Game.dll): CourseSplitSystem keeps
    /// a course with no owner (ours) at least 2 x NetGeometryData.m_ElevationLimit (8 m for roads) over
    /// water deeper than 0.2 m; NetCompositionHelpers.GetElevationFlags builds the elevated composition
    /// (pillars) when the elevation over the ground (the channel bed) reaches 8 m at the start, middle
    /// or end; ValidationHelpers.CheckSurface refuses an OnGround road "in water" wherever the water
    /// surface stands above its road surface plus its composition's lowest height, also on a raised
    /// road. The bridge planning's 8.5 m over the planned surface meets all three.</para>
    /// <para>A short sea cut can also be bridged. Where its deck does not fit, a shallow causeway can
    /// keep the mapped course. Lakes, longer sea spans, stretches longer than
    /// <see cref="MaximumBridgeMetres"/>, and stretches running into a junction or a road end. A bridge
    /// the bridge planning cannot fit (ramps longer than 400 m even at the game's steepest grade) is
    /// left out by it, and the road says so.</para>
    /// </remarks>
    public static class WaterCrossings
    {
        /// <summary>
        /// The longest stretch over a creek, river or canal planned as a bridge without a mapped one.
        /// A planned creek channel is 25 m wide (InlandWater) plus the 7 m water cells either side, so
        /// creek crossings are 30-45 m (Mount Horeb, build 05f22884); 120 m also takes a crossing of a
        /// small river at a slant. A longer untagged stretch is more likely a causeway, a ford or a
        /// mapping error than a missing small bridge, so it is left out as before.
        /// </summary>
        public const double MaximumBridgeMetres = 120d;

        /// <summary>Stretches shorter than this are kept on the ground by RoadsFinish (its MinimumWetRunMeters).</summary>
        private const double MinimumWetRunMetres = 16d;

        private const double SampleMetres = 2d;

        // Tries of the bridge planning: each leaves out the unmapped bridges the one before could not fit.
        private const int MaximumAttempts = 3;

        // The ramp cut: the climb to the deck at the road type's grade plus this, at most MaximumRampCutMetres.
        private const double RampMarginMetres = 10d;
        private const double MaximumRampCutMetres = 300d;

        // A crossing belongs to a river, creek or canal when its middle lies this close to the body's course.
        private const double CourseReachMetres = 60d;
        private const double GridMetres = 64d;

        /// <summary>
        /// How far beside a raised road's edge the game spreads it into the water's obstacle layer:
        /// Game.Simulation.TerrainSystem draws the lanes of a road built raised (not elevated) into its
        /// objects layer, which WaterSimulation reads as solid, over the road's width plus
        /// NetUtils.GetTerrainSmoothingWidth (8 m for roads) either side (1.6.4f1).
        /// </summary>
        public const double RaisedFootprintMetres = 8d;

        /// <summary>
        /// Where a raised, not elevated, piece of an unmapped crossing's bridge stands on or beside water
        /// or a dry stream channel: the game's water cannot pass there. One entry per piece.
        /// </summary>
        public static IReadOnlyList<(WaterCrossing Crossing, RoadSubmission Piece, RoadPoint At, bool DryChannel)> BlockedChannels(
            RoadsPlan plan, WaterPlan? water, Func<double, double, double>? ground, RoadCatalogue catalogue)
        {
            var found = new List<(WaterCrossing, RoadSubmission, RoadPoint, bool)>();
            if (water == null || ground == null) return found;
            var widths = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().WidthMeters, StringComparer.Ordinal);
            foreach ((RoadSubmission s, WaterCrossing c) in RaisedStretches(plan))
            {
                if (Clearance.Elevated(s, ground)) continue;
                double half = (widths.TryGetValue(s.PrefabId, out double w) ? w : 8d) / 2d;
                int n = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / SampleMetres));
                for (int i = 0; i <= n; i++)
                {
                    double t = i / (double)n;
                    RoadPoint p = RoadsFinish.PointAt(s, t);
                    if (s.HeightAt(t) - ground(p.X, p.Z) < 0.25) continue;
                    (bool hit, bool dry) = Beside(s, t, p, half + RaisedFootprintMetres, water);
                    if (!hit) continue;
                    found.Add((c, s, p, dry));
                    break;
                }
            }
            return found;
        }

        // Water or a dry stream channel across the road at curve parameter t, within reach of its centreline.
        private static (bool Hit, bool Dry) Beside(RoadSubmission s, double t, RoadPoint p, double reach, WaterPlan water)
        {
            RoadPoint a = RoadsFinish.PointAt(s, Math.Max(0, t - 0.01)), b = RoadsFinish.PointAt(s, Math.Min(1, t + 0.01));
            double dx = b.X - a.X, dz = b.Z - a.Z, l = Math.Sqrt(dx * dx + dz * dz);
            if (l <= 0) return (false, false);
            int kind = Beside(water, p, -dz / l, dx / l, reach, null, out _);
            return (kind != 0, kind == 2);
        }

        /// <summary>
        /// Whether planned water (1) or a dry stream channel (2) lies across a road at p, within reach
        /// of its centreline along the unit normal (nx, nz), else 0; surface is the highest planned
        /// water surface found there, or the ground at p for a dry channel (NaN without ground).
        /// </summary>
        internal static int Beside(WaterPlan water, RoadPoint p, double nx, double nz, double reach, Func<double, double, double>? ground, out double surface)
        {
            surface = double.NaN;
            int kind = 0;
            for (double d = -reach; d <= reach + 1e-9; d += SampleMetres)
            {
                double x = p.X + nx * d, z = p.Z + nz * d;
                if (!water.IsWaterAt(x, z)) continue;
                double here = water.SeedSurfaceAt(x, z);
                if (double.IsNaN(here)) here = water.IsSeaAt(x, z) ? 0d : ground?.Invoke(x, z) ?? double.NaN;
                if (double.IsNaN(surface) || here > surface) surface = here;
                kind = 1;
            }
            if (kind != 0) return kind;
            if (double.IsInfinity(water.DistanceToDryChannel(p.X, p.Z, reach))) return 0;
            surface = ground?.Invoke(p.X, p.Z) ?? double.NaN;
            return 2;
        }

        /// <summary>
        /// How far either side of an unmapped crossing's centreline its deck must stay elevated over
        /// water or a dry stream channel: the road's half width, its raised footprint and a margin.
        /// </summary>
        internal static double KeepElevatedReach(double halfWidth) => halfWidth + RaisedFootprintMetres + KeepElevatedMarginMetres;

        private const double KeepElevatedMarginMetres = 2d;

        // Whether a ramp left beside a dry stream channel also leaves its crossing out.
        private const bool BlockDryChannels = false;

        // How far an elevated stretch goes on into the pieces next to a crossing's own piece.
        private const double MaximumElevatedMetres = 300d;

        // The pieces of every raised stretch (joined raised pieces) holding an unmapped crossing's deck,
        // each with one of the crossings it serves.
        private static IEnumerable<(RoadSubmission, WaterCrossing)> RaisedStretches(RoadsPlan plan)
        {
            RoadSubmission[] raised = plan.Submissions.Where(s => s.Level > 0).ToArray();
            var parent = new Dictionary<string, string>(StringComparer.Ordinal);
            string Find(string x) { while (parent.TryGetValue(x, out string? p) && p != x) x = p; return x; }
            foreach (RoadSubmission s in raised)
            {
                string a = Find(s.StartEndpoint), b = Find(s.EndEndpoint);
                if (a != b) parent[a] = b;
            }
            foreach (IGrouping<string, RoadSubmission> group in raised.GroupBy(s => Find(s.StartEndpoint), StringComparer.Ordinal))
            {
                WaterCrossing? c = group.Select(s => s.UnmappedCrossing).FirstOrDefault(x => x != null);
                if (c == null) continue;
                foreach (RoadSubmission s in group) yield return (s, s.UnmappedCrossing ?? c);
            }
        }

        /// <summary>Stretches over a lake are left out with this reason.</summary>
        public const string LakeReason = "a lake: no bridge is planned where none is mapped (a causeway or dam, or water past the shore)";

        /// <summary>Stretches over the sea are left out with this reason.</summary>
        public const string SeaReason = "the sea: a bridge where none is mapped needs a short span between two banks";

        /// <summary>
        /// The Roads Layer's bridges and tunnels (<see cref="Bridges"/>), with the stretches of
        /// ground-level roads over a creek, river, canal or narrow sea inlet planned as short bridges first when
        /// <paramref name="bridgeUnmapped"/> (else only found and listed). The result's
        /// <see cref="RoadsPlan.WaterCrossings"/> lists every such stretch and what became of it.
        /// </summary>
        public static RoadsPlan PlanBridges(RoadsPlan plan, IReadOnlyDictionary<string, int> levels, RoadCatalogue catalogue, Func<double, double, double>? ground,
            WaterPlan? water, List<ReportEntry> report, IProgress<string>? progress = null, double mapSizeMetres = 0, bool bridgeUnmapped = true,
            ISet<string>? motorwayMainlines = null, ISet<string>? explicitTunnels = null)
        {
            List<WaterCrossing> crossings = new List<WaterCrossing>();
            if (water == null || !bridgeUnmapped)
            {
                if (water != null) Mark(plan, levels, catalogue, water, ground, false, null, out crossings);
                // Switched off: found and listed only; the report reads as before.
                foreach (WaterCrossing c in crossings) c.NotBridged = null;
                RoadsPlan planned = Bridges.Plan(plan, levels, catalogue, ground, water, report, progress, mapSizeMetres: mapSizeMetres, motorwayMainlines: motorwayMainlines, explicitTunnels: explicitTunnels);
                planned.WaterCrossings = crossings;
                return planned;
            }
            // A bridge the bridge planning leaves out is not planned at all on the next try, so that road is
            // exactly as before (its stretch over the water left out by RoadsFinish, with why), and the
            // bridges whose ramps it would have shared are planned without it.
            var excluded = new Dictionary<string, string>(StringComparer.Ordinal);
            ReportEntry[] before = report.ToArray();
            // The bridge planning writes heights onto the pieces it raises (ramps are the plan's own pieces): put back before a new try.
            var saved = plan.Submissions.Select(s => (s, s.Level, s.StartElevationMetres, s.EndElevationMetres, s.StartHeightMetres, s.EndHeightMetres, s.Crossings)).ToArray();
            RoadsPlan result = plan;
            for (int attempt = 0; attempt < MaximumAttempts; attempt++)
            {
                if (attempt > 0)
                {
                    report.Clear();
                    report.AddRange(before);
                    foreach (var p in saved)
                    {
                        p.s.Level = p.Level; p.s.StartElevationMetres = p.StartElevationMetres; p.s.EndElevationMetres = p.EndElevationMetres;
                        p.s.StartHeightMetres = p.StartHeightMetres; p.s.EndHeightMetres = p.EndHeightMetres; p.s.Crossings = p.Crossings;
                    }
                }
                RoadsPlan marked = Mark(plan, levels, catalogue, water, ground, true, excluded, out crossings);
                result = Bridges.Plan(marked, levels, catalogue, ground, water, report, progress, mapSizeMetres: mapSizeMetres, motorwayMainlines: motorwayMainlines, explicitTunnels: explicitTunnels);
                var kept = new HashSet<WaterCrossing>(result.Submissions.Where(s => s.UnmappedCrossing != null && s.Level > 0).SelectMany(s => s.UnmappedCrossing!.AndShared));
                WaterCrossing[] failed = crossings.Where(c => c.Bridged && !kept.Contains(c)).ToArray();
                // A bridge where none is mapped is for a creek alone: one whose deck or ramps pass over or
                // under another road would raise that road's clearance problem instead (Monaco's valleys).
                if (kept.Count > 0 && attempt + 1 < MaximumAttempts)
                    foreach ((WaterCrossing c, string why) in AboveOrBelowRoads(result, levels, catalogue, ground, water).SelectMany(p => p.Key.AndShared.Select(x => (x, p.Value))).Where(p => kept.Contains(p.x)).ToArray())
                    { c.LeftOut = why; failed = failed.Append(c).ToArray(); }
                if (failed.Length == 0 || attempt + 1 == MaximumAttempts) break;
                foreach (WaterCrossing c in failed)
                    excluded[c.Key] = c.LeftOut ?? "the bridge planning left it out";
            }
            if (crossings.Count > 0)
            {
                var built = new Dictionary<WaterCrossing, double>();
                foreach (RoadSubmission s in result.Submissions)
                    if (s.UnmappedCrossing != null && s.Level > 0)
                        foreach (WaterCrossing x in s.UnmappedCrossing.AndShared)
                            built[x] = (built.TryGetValue(x, out double l) ? l : 0) + RoadsFinish.LengthOf(s);
                foreach (WaterCrossing c in crossings.Where(c => c.Bridged))
                {
                    c.Built = built.ContainsKey(c);
                    if (c.Built) c.BridgeLengthMetres = built[c];
                    else c.LeftOut ??= "the bridge planning left it out";
                }
                // Every road with a piece of the bridge says so (a stretch may run over two ways meeting at the water).
                var notes = result.Submissions.Where(s => s.UnmappedCrossing != null && s.Level > 0).GroupBy(s => s.Feature, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => string.Join("; ", g.SelectMany(s => s.UnmappedCrossing!.AndShared).Distinct().Select(c => c.BuiltNote())), StringComparer.Ordinal);
                for (int i = 0; i < report.Count && notes.Count > 0; i++)
                    if (report[i].Outcome != Outcome.Skipped && notes.TryGetValue(report[i].Feature, out string? note))
                        report[i] = new ReportEntry(report[i].Outcome == Outcome.Forced ? Outcome.Forced : Outcome.Approximated, report[i].Feature,
                            (report[i].Reason.Length > 0 ? report[i].Reason + "; " : string.Empty) + note, report[i].Count);
                // A ramp left beside a dry stream channel (no water is planned in it): said, not left out.
                var beside = BlockedChannels(result, water, ground, catalogue).Where(b => b.DryChannel)
                    .GroupBy(b => b.Piece.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                for (int i = 0; i < report.Count && beside.Count > 0; i++)
                    if (report[i].Outcome != Outcome.Skipped && beside.TryGetValue(report[i].Feature, out var side))
                        report[i] = new ReportEntry(report[i].Outcome == Outcome.Forced ? Outcome.Forced : Outcome.Approximated, report[i].Feature,
                            (report[i].Reason.Length > 0 ? report[i].Reason + "; " : string.Empty) + string.Format(CultureInfo.InvariantCulture,
                                "the ramp of its bridge over {0} stands beside a dry stream channel at ({1:0}, {2:0}): the game's water cannot run along the channel past the raised road there",
                                side.Crossing.Water, side.At.X, side.At.Z), report[i].Count);
            }
            result.WaterCrossings = crossings;
            return result;
        }

        // A low, short fill keeps the mapped course and its junctions when an elevated deck cannot fit.
        internal static HashSet<RoadSubmission> BuildCauseways(RoadsPlan plan, RoadCatalogue catalogue, WaterPlan water,
            TerrainPlan terrain, TerrainPlan original, List<ReportEntry> report)
        {
            var built = new HashSet<RoadSubmission>();
            var candidates = plan.WaterCrossings.Where(c => !c.Built && c.CausewayRuns.Count != 0).ToArray();
            if (candidates.Length == 0) return built;
            var existing = new HashSet<RoadSubmission>(plan.Submissions);
            var types = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First());
            var changed = new Dictionary<string, string>(StringComparer.Ordinal);
            int remaining = RoadWaterClearance.RemainingFillSamples(terrain, original);
            double unit = terrain.HeightScaleMetres / ushort.MaxValue;
            double crest = RoadWaterClearance.SeaClearanceMetres + unit;
            foreach (WaterCrossing crossing in candidates)
            {
                var patch = new Dictionary<(int, int), double>();
                if (!crossing.CausewayRuns.All(FillRun)) continue;
                int fill = patch.Keys.Count(c => terrain.HeightMetres(c.Item1, c.Item2) <= original.HeightMetres(c.Item1, c.Item2));
                if (fill > remaining) continue;
                foreach (var c in patch) terrain.RaiseTo(c.Key.Item1, c.Key.Item2, c.Value);
                remaining -= fill;
                crossing.Built = crossing.Causeway = true;
                crossing.BridgeLengthMetres = crossing.LengthMetres;
                crossing.LeftOut = crossing.NotBridged = null;
                foreach (var run in crossing.CausewayRuns)
                {
                    built.Add(run.Road);
                    changed[run.Road.Feature] = crossing.BuiltNote();
                }

                bool FillRun((RoadSubmission Road, int Lo, int Hi, int Intervals) run)
                {
                    var (road, lo, hi, intervals) = run;
                    if (!existing.Contains(road) || !RoadWaterClearance.OnGround(road) || !types.TryGetValue(road.PrefabId, out var type)) return false;
                    double step = RoadsFinish.LengthOf(road) / intervals;
                    double grade = Math.Min(type.MaxSlope ?? Bridges.GameSteepestGrade, type.Highway ? Bridges.MotorwayGrade : Bridges.StreetGrade);
                    for (int i = 0; i <= intervals; i++)
                    {
                        double target = crest - Math.Max(lo - i, i - hi) * step * grade;
                        RoadPoint p = Point(i), a = Point(Math.Max(0, i - 1)), b = Point(Math.Min(intervals, i + 1));
                        double dx = b.X - a.X, dz = b.Z - a.Z, length = Math.Sqrt(dx * dx + dz * dz);
                        if (length <= 0) return false;
                        foreach (RoadPoint at in RoadQuays.Across(p, -dz / length, dx / length, type.WidthMeters / 2))
                        {
                            if (terrain.HeightWithPatch(at, patch) >= target) continue;
                            var (row, col, _, _) = terrain.InterpolationCell(at);
                            Put(row, col, target); Put(row + 1, col, target); Put(row, col + 1, target); Put(row + 1, col + 1, target);
                            if (terrain.HeightWithPatch(at, patch) + unit < target) return false;
                        }
                    }
                    return true;

                    RoadPoint Point(int i) => RoadsFinish.PointAt(road, i / (double)intervals);
                    void Put(int row, int col, double target)
                    {
                        var (x, z) = terrain.PositionOf(row, col);
                        if (water.InlandSeedAt(x, z) >= 0 || target > original.HeightMetres(row, col) + BridgeEmbankments.MaxFillRise - unit
                            || target <= terrain.HeightMetres(row, col)) return;
                        var key = (row, col);
                        if (!patch.TryGetValue(key, out double was) || target > was) patch[key] = target;
                    }
                }
            }
            RoadWaterClearance.Note(report, changed);
            return built;
        }

        // The unmapped crossings whose raised stretch (the deck and the ramps joined to it) passes over
        // another road, or under a bridge, with why. Mapped bridges in the same raised stretch are not
        // counted: they cross what they cross either way.
        private static Dictionary<WaterCrossing, string> AboveOrBelowRoads(RoadsPlan plan, IReadOnlyDictionary<string, int> levels, RoadCatalogue catalogue, Func<double, double, double>? ground, WaterPlan water)
        {
            var found = new Dictionary<WaterCrossing, string>();
            RoadSubmission[] raised = plan.Submissions.Where(s => s.Level > 0).ToArray();
            if (!raised.Any(s => s.UnmappedCrossing != null)) return found;
            var parent = new Dictionary<string, string>(StringComparer.Ordinal);
            string Find(string x) { while (parent.TryGetValue(x, out string? p) && p != x) x = p; return x; }
            foreach (RoadSubmission s in raised)
            {
                string a = Find(s.StartEndpoint), b = Find(s.EndEndpoint);
                if (a != b) parent[a] = b;
            }
            ILookup<string, RoadSubmission> groups = raised.ToLookup(s => Find(s.StartEndpoint), StringComparer.Ordinal);
            ILookup<string, (RoadSubmission Road, RoadCrossing Crossing, int Order)>? crossingsByLowerPiece = null;
            foreach (IGrouping<string, RoadSubmission> group in groups)
            {
                WaterCrossing[] mine = group.Where(s => s.UnmappedCrossing != null).Select(s => s.UnmappedCrossing!).Distinct().ToArray();
                if (mine.Length == 0) continue;
                RoadSubmission[] own = group.Where(s => !(levels.TryGetValue(s.SourceId, out int l) && l != 0)).ToArray();
                string? why = own.SelectMany(s => s.Crossings).Where(c => c.Beneath != RoadCrossing.Water)
                    .Select(c => "its deck or ramps would pass over " + c.BeneathFeature).FirstOrDefault();
                if (why == null)
                {
                    double minX = own.Min(s => Math.Min(s.Start.X, s.End.X)) - 10, maxX = own.Max(s => Math.Max(s.Start.X, s.End.X)) + 10;
                    double minZ = own.Min(s => Math.Min(s.Start.Z, s.End.Z)) - 10, maxZ = own.Max(s => Math.Max(s.Start.Z, s.End.Z)) + 10;
                    crossingsByLowerPiece ??= raised.SelectMany(road => road.Crossings.Select(c => (Road: road, Crossing: c)))
                        .Select((p, order) => (p.Road, p.Crossing, Order: order)).ToLookup(p => p.Crossing.Beneath, StringComparer.Ordinal);
                    int first = int.MaxValue;
                    foreach (RoadSubmission s in own)
                        foreach (var candidate in crossingsByLowerPiece[s.PieceId])
                        {
                            if (candidate.Order >= first || Find(candidate.Road.StartEndpoint) == group.Key) continue;
                            RoadCrossing c = candidate.Crossing;
                            if (c.X < minX || c.X > maxX || c.Z < minZ || c.Z > maxZ) continue;
                            first = candidate.Order;
                            why = "its deck or ramps would pass under " + candidate.Road.Feature;
                        }
                }
                if (why != null)
                    foreach (WaterCrossing c in mine) found[c] = why;
            }
            // Raising a ramp can also bring it, or a bridge it joins, short of the game's clearance under or
            // over another deck: any raised stretch with such a pair keeps its creek crossings off.
            var mineOf = groups
                .ToDictionary(g => g.Key, g => g.Where(s => s.UnmappedCrossing != null).Select(s => s.UnmappedCrossing!).Distinct().ToArray(), StringComparer.Ordinal);
            foreach (RoadClearanceConflict k in Clearance.Check(plan, catalogue, ground, new List<ReportEntry>()))
                foreach (RoadSubmission s in new[] { k.Upper, k.Lower })
                    if (s.Level > 0 && mineOf.TryGetValue(Find(s.StartEndpoint), out WaterCrossing[]? mine))
                        foreach (WaterCrossing c in mine)
                            if (!found.ContainsKey(c))
                                found[c] = string.Format(CultureInfo.InvariantCulture, "its ramps would bring {0} within {1:0.0} m of {2}, less than the game's clearance", k.Upper.Feature, k.GapMetres, k.Lower.Feature);
            // A ramp that cannot come down to where it meets another road at one height (a tunnel's portal).
            var heights = new Dictionary<string, List<(RoadSubmission Piece, double Elevation)>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
            {
                if (!heights.TryGetValue(s.StartEndpoint, out var a)) heights.Add(s.StartEndpoint, a = new List<(RoadSubmission, double)>());
                a.Add((s, s.StartElevationMetres));
                if (!heights.TryGetValue(s.EndEndpoint, out var b)) heights.Add(s.EndEndpoint, b = new List<(RoadSubmission, double)>());
                b.Add((s, s.EndElevationMetres));
            }
            foreach (var node in heights.Where(h => h.Value.Count > 1 && h.Value.Max(v => v.Elevation) - h.Value.Min(v => v.Elevation) > 0.05))
                foreach ((RoadSubmission s, _) in node.Value)
                    if (s.Level > 0 && mineOf.TryGetValue(Find(s.StartEndpoint), out WaterCrossing[]? mine))
                        foreach (WaterCrossing c in mine)
                            if (!found.ContainsKey(c))
                                found[c] = "its ramp would not meet " + (node.Value.Where(v => v.Piece != s).Select(v => v.Piece.Feature).FirstOrDefault() ?? s.Feature) + " at one height where they join";
            // A ramp the deck could not keep off the water (the water runs on beside the road past a junction):
            // the game's water would not pass the raised road there.
            foreach (var b in BlockedChannels(plan, water, ground, catalogue))
                if (!found.ContainsKey(b.Crossing) && (!b.DryChannel || BlockDryChannels))
                    found[b.Crossing] = string.Format(CultureInfo.InvariantCulture, "its ramp on {0} would stand on or beside {1} at ({2:0}, {3:0}), where the game's water cannot pass a raised road",
                        b.Piece.Feature, b.DryChannel ? "a stream channel" : "the water", b.At.X, b.At.Z);
            return found;
        }

        /// <summary>
        /// For RoadsFinish: why a road's stretches over water were not planned as bridges, or null
        /// (nothing to add to its "crosses water" reason).
        /// </summary>
        public static string? NotBridgedNote(IReadOnlyList<WaterCrossing> crossings, string feature)
        {
            string[] why = crossings.Where(c => !c.Bridged && c.NotBridged != null && c.Features.Contains(feature))
                .Select(c => "not planned as a bridge over " + c.Water + ": " + c.NotBridged).Distinct().ToArray();
            return why.Length == 0 ? null : string.Join("; ", why);
        }

        /// <summary>A river, creek or canal as the report names it ("the creek Mill Creek").</summary>
        internal static string Describe(WaterBody body)
        {
            WaterCrossingKind kind = body.Kind == WaterBodyKind.Canal ? WaterCrossingKind.Canal
                : body.Feature.StartsWith("Stream", StringComparison.Ordinal) ? WaterCrossingKind.Stream : WaterCrossingKind.River;
            return BodyIndex.Name(kind, body.Feature);
        }

        // A ground road piece with planned water under it: its samples and its stretches over water.
        private sealed class Wet
        {
            public Wet(int index, RoadSubmission s, RoadType type, WaterPlan water, Func<double, double, double>? ground, bool near = false)
            {
                Index = index; Piece = s; Type = type;
                N = Math.Max(8, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / SampleMetres));
                Along = new double[N + 1];
                var wet = new bool[N + 1];
                var sea = new bool[N + 1];
                RoadPoint previous = s.Start;
                for (int i = 0; i <= N; i++)
                {
                    RoadPoint p = RoadsFinish.PointAt(s, i / (double)N);
                    sea[i] = water.HasSea && RoadsFinish.IsSeaBelowLevel(s, i / (double)N, p, type.WidthMeters / 2d, water, ground);
                    wet[i] = sea[i] || water.IsWaterAt(p.X, p.Z);
                    // Length along the piece between samples (chords of about 2 m).
                    if (i > 0) Along[i] = Along[i - 1] + Math.Sqrt((p.X - previous.X) * (p.X - previous.X) + (p.Z - previous.Z) * (p.Z - previous.Z));
                    previous = p;
                }
                // Water or a dry stream channel within the raised footprint of the road here: a bridge's
                // deck stays elevated over these samples, so its ramps do not block them.
                Near = new bool[N + 1];
                double reach = KeepElevatedReach(type.WidthMeters / 2d);
                bool anyWet = near || Array.IndexOf(wet, true) >= 0;
                for (int i = 0; i <= N && anyWet; i++)
                {
                    RoadPoint a = RoadsFinish.PointAt(s, Math.Max(0, i - 1) / (double)N), b = RoadsFinish.PointAt(s, Math.Min(N, i + 1) / (double)N);
                    double dx = b.X - a.X, dz = b.Z - a.Z, l = Math.Sqrt(dx * dx + dz * dz);
                    Near[i] = wet[i] || (l > 0 && Beside(water, RoadsFinish.PointAt(s, i / (double)N), -dz / l, dx / l, reach, null, out _) != 0);
                }
                for (int i = 0; i <= N;)
                {
                    if (!wet[i]) { i++; continue; }
                    int j = i;
                    while (j + 1 <= N && wet[j + 1]) j++;
                    var run = new Run(this, i, j, Array.IndexOf(sea, true, i, j - i + 1) >= 0);
                    // A stretch inside the piece shorter than this stays on the ground (RoadsFinish keeps it too).
                    if (run.Sea || run.AtStart || run.AtEnd || run.Span >= MinimumWetRunMetres) Runs.Add(run);
                    i = j + 1;
                }
            }
            public int Index { get; }
            public RoadSubmission Piece { get; }
            public RoadType Type { get; }
            public int N { get; }
            public double[] Along { get; }
            public bool[] Near { get; }
            public List<Run> Runs { get; } = new List<Run>();

            public double L(int a, int b) => Math.Abs(Along[b] - Along[a]);

            // How far the ramp next to a bridge on this road reaches: the climb to the deck at its grade.
            public double RampReach => Bridges.WaterClearanceMetres / (Type.Highway ? Bridges.MotorwayGrade : Bridges.StreetGrade) + RampMarginMetres;

            // From sample from in direction dir (+1, -1): the last sample with water or a channel beside it
            // (Near) that the ramp would still reach, each within RampReach of the one before
            // (carried: the length since the last such sample before this piece).
            public int Extend(int from, int dir, double carried = 0)
            {
                int last = from;
                double offset = carried;
                for (int k = from + dir; k >= 0 && k <= N; k += dir)
                {
                    if (L(last, k) + offset > RampReach) break;
                    if (Near[k]) { last = k; offset = 0; }
                }
                return last;
            }

            // The deck's end past sample k (the first sample beyond it), or k at the piece's end.
            public int Past(int k, int dir) => Near[k] && k + dir >= 0 && k + dir <= N ? k + dir : k;
        }

        // One stretch over water: wet samples First..Last, from the last dry sample before (Lo) to the first after (Hi).
        private sealed class Run
        {
            public Run(Wet piece, int first, int last, bool sea)
            {
                Piece = piece; First = first; Last = last;
                Lo = Math.Max(0, first - 1); Hi = Math.Min(piece.N, last + 1);
                Span = piece.L(Lo, Hi);
                Sea = sea;
            }
            public Wet Piece { get; }
            public int First { get; }
            public int Last { get; }
            public int Lo { get; }
            public int Hi { get; }
            public double Span { get; }
            public bool Sea { get; }
            public bool AtStart => First == 0;
            public bool AtEnd => Last == Piece.N;
            public Run? Parent;
            public WaterCrossing? Crossing;
            public Run Root() { Run r = this; while (r.Parent != null) r = r.Parent; return r; }
        }

        // Splits each ground piece of a road (no bridge or tunnel tag) at its stretches over planned
        // water: a stretch to bridge becomes a piece of its own carrying UnmappedCrossing. A stretch
        // running on through the end of a piece into the next piece of the road (a curve joint, or
        // two ways meeting at the water) is one stretch over both.
        private static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
        {
            if (!map.TryGetValue(key, out List<T>? list)) map.Add(key, list = new List<T>());
            list.Add(value);
        }

        private static RoadsPlan Mark(RoadsPlan plan, IReadOnlyDictionary<string, int> levels, RoadCatalogue catalogue, WaterPlan water, Func<double, double, double>? ground, bool bridgeUnmapped,
            IReadOnlyDictionary<string, string>? excluded, out List<WaterCrossing> crossings)
        {
            crossings = new List<WaterCrossing>();
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var degree = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint })
                    degree[id] = (degree.TryGetValue(id, out int d) ? d : 0) + 1;
            var bodies = new BodyIndex(water);
            var pieces = new Dictionary<int, Wet>();
            for (int index = 0; index < plan.Submissions.Count; index++)
            {
                RoadSubmission s = plan.Submissions[index];
                if (s.Level != 0 || levels.ContainsKey(s.SourceId) || !types.TryGetValue(s.PrefabId, out RoadType? type) || !water.MayCrossWater(s)) continue;
                var w = new Wet(index, s, type, water, ground);
                if (w.Runs.Count > 0) pieces.Add(index, w);
            }
            // Stretches meeting at a node only two pieces reach, both ground road pieces, are one stretch.
            var atNode = new Dictionary<string, List<(Run Run, bool AtStart)>>(StringComparer.Ordinal);
            foreach (Wet w in pieces.Values)
                foreach (Run r in w.Runs)
                {
                    if (r.AtStart) Add(atNode, w.Piece.StartEndpoint, (r, true));
                    if (r.AtEnd) Add(atNode, w.Piece.EndEndpoint, (r, false));
                }
            foreach (var pair in atNode)
                if ((pair.Value.Count == 2 && degree[pair.Key] == 2) || pair.Value.All(p => p.Run.Sea))
                {
                    Run root = pair.Value[0].Run.Root();
                    foreach (var arm in pair.Value.Skip(1))
                    {
                        Run other = arm.Run.Root();
                        if (root != other) other.Parent = root;
                    }
                }
            foreach (var group in pieces.Values.SelectMany(w => w.Runs).GroupBy(r => r.Root()))
            {
                Run[] members = group.ToArray();
                double span = members.Sum(r => r.Span);
                // Shorter stretches clip a water cell or two at a bank or a joint; they stay on the ground
                // (RoadsFinish keeps a short one inside a piece; Davis had no gap from those before).
                bool sea = members.Any(r => r.Sea);
                if (!sea && span < MinimumWetRunMetres) { foreach (Run r in members) r.Piece.Runs.Remove(r); continue; }
                Run main = members.OrderByDescending(r => r.Span).First();
                (WaterCrossingKind kind, string name) = sea ? (WaterCrossingKind.Sea, "the sea")
                    : bodies.Classify(main.Piece.Piece, main.First, main.Last, main.Piece.N, water);
                var crossing = new WaterCrossing(main.Piece.Piece.Feature, main.Piece.Piece.SourceId, kind, name, span,
                    RoadsFinish.PointAt(main.Piece.Piece, (main.First + main.Last) / 2d / main.Piece.N));
                crossing.Key = main.Piece.Index.ToString(CultureInfo.InvariantCulture) + ":" + main.First.ToString(CultureInfo.InvariantCulture);
                crossing.Features = members.Select(r => r.Piece.Piece.Feature).Distinct(StringComparer.Ordinal).ToArray();
                crossings.Add(crossing);
                foreach (Run r in members) r.Crossing = crossing;
                // Ends of the stretch not joined on over the water.
                string? open = null;
                foreach (Run r in members)
                    foreach ((bool touches, string node) in new[] { (r.AtStart, r.Piece.Piece.StartEndpoint), (r.AtEnd, r.Piece.Piece.EndEndpoint) })
                    {
                        if (!touches || (atNode.TryGetValue(node, out var here) && here.Count == 2 && degree[node] == 2)) continue;
                        int d = degree.TryGetValue(node, out int v) ? v : 1;
                        if (kind == WaterCrossingKind.Sea && d > 1) continue;
                        open ??= d >= 3 ? "it reaches a junction over the water" : d == 1 ? "it reaches the road's end over the water"
                            : "it runs on over the water into a bridge, a tunnel or a path";
                    }
                if (kind == WaterCrossingKind.Lake) crossing.NotBridged = LakeReason;
                else if (kind == WaterCrossingKind.Sea && (!sea || span >= WaterSpread.RoadSpanMetres)) crossing.NotBridged = SeaReason;
                else if (open != null) crossing.NotBridged = open;
                else if (span > MaximumBridgeMetres)
                    crossing.NotBridged = "longer than the " + MaximumBridgeMetres.ToString("0", CultureInfo.InvariantCulture) + " m planned for a bridge where none is mapped";
                else if (excluded != null && excluded.TryGetValue(crossing.Key, out string? why))
                {
                    crossing.LeftOut = why;
                    crossing.NotBridged = "no bridge fits there (" + why + ")";
                    if (kind == WaterCrossingKind.Sea && members.All(r => r.Sea))
                        crossing.CausewayRuns = members.Select(r => (r.Piece.Piece, r.First, r.Last, r.Piece.N)).ToArray();
                }
                else if (bridgeUnmapped) crossing.Bridged = true;
            }

            // A bridge whose elevated stretch must go on past the end of its piece (water or a stream
            // channel still beside the road there) goes on into the next piece of a road through a node
            // only the two reach, as far as that lasts (see Wet.Near).
            var extra = new Dictionary<int, List<(int Lo, int Hi, WaterCrossing Crossing)>>();
            var atEnds = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int index = 0; index < plan.Submissions.Count; index++)
            {
                RoadSubmission s = plan.Submissions[index];
                Add(atEnds, s.StartEndpoint, index);
                Add(atEnds, s.EndEndpoint, index);
            }
            var queue = new Queue<(int From, string Node, WaterCrossing Crossing, double Length, double Carried)>();
            foreach (Wet w in pieces.Values)
                foreach (Run r in w.Runs.Where(r => r.Crossing!.Bridged))
                {
                    int first = w.Extend(r.Lo, -1), last = w.Extend(r.Hi, 1);
                    double length = w.L(first, last);
                    // The ramp would reach on into the next piece: look for water or channels beside it there.
                    if (!r.AtStart && w.L(0, first) < w.RampReach) queue.Enqueue((w.Index, w.Piece.StartEndpoint, r.Crossing!, length, w.L(0, first)));
                    if (!r.AtEnd && w.L(last, w.N) < w.RampReach) queue.Enqueue((w.Index, w.Piece.EndEndpoint, r.Crossing!, length, w.L(last, w.N)));
                }
            var nearPieces = new Dictionary<int, Wet>();
            while (queue.Count > 0)
            {
                (int from, string node, WaterCrossing crossing, double length, double carried) = queue.Dequeue();
                if (!degree.TryGetValue(node, out int dn) || dn != 2 || !atEnds.TryGetValue(node, out List<int>? two) || two.Count != 2) continue;
                int next = two[0] == from ? two[1] : two[0];
                if (next == from) continue;
                RoadSubmission o = plan.Submissions[next];
                if (o.Level != 0 || levels.ContainsKey(o.SourceId) || !types.TryGetValue(o.PrefabId, out RoadType? otype)) continue;
                if (!pieces.TryGetValue(next, out Wet? ow) && !nearPieces.TryGetValue(next, out ow))
                    nearPieces.Add(next, ow = new Wet(next, o, otype, water, ground, near: true));
                bool fromStart = o.StartEndpoint == node;
                int dir = fromStart ? 1 : -1, end = fromStart ? 0 : ow.N, far = fromStart ? ow.N : 0;
                int k = ow.Extend(end, dir, carried);
                if (k == end && !ow.Near[end]) continue;
                k = ow.Past(k, dir);
                (int lo, int hi) = fromStart ? (0, k) : (k, ow.N);
                if (hi <= lo) continue;
                if (!extra.TryGetValue(next, out var list)) extra.Add(next, list = new List<(int, int, WaterCrossing)>());
                if (list.Any(e => e.Lo == lo && e.Hi == hi)) continue;
                list.Add((lo, hi, crossing));
                double total = length + ow.L(lo, hi);
                // Goes on into the piece after while its ramp would still reach water or a channel there.
                if (ow.L(k, far) < ow.RampReach && total < MaximumElevatedMetres)
                    queue.Enqueue((next, fromStart ? o.EndEndpoint : o.StartEndpoint, crossing, total, ow.L(k, far)));
            }
            foreach (var pair in nearPieces) pieces[pair.Key] = pair.Value;

            var result = new List<RoadSubmission>(plan.Submissions.Count);
            bool changed = false;
            for (int index = 0; index < plan.Submissions.Count; index++)
            {
                RoadSubmission s = plan.Submissions[index];
                extra.TryGetValue(index, out var more);
                if (!pieces.TryGetValue(index, out Wet? w) || (!w.Runs.Any(r => r.Crossing!.Bridged) && more == null)) { result.Add(s); continue; }
                RoadType type = w.Type;
                int n = w.N;
                double[] along = w.Along;
                double L(int a, int b) => w.L(a, b);
                double minimum = RoadsCleanup.ConnectedMinimumMeters(type) * 1.2;
                var spans = w.Runs.Where(r => r.Crossing!.Bridged).Select(r => (r.Lo, r.Hi, Crossing: r.Crossing!))
                    .Concat(more ?? Enumerable.Empty<(int Lo, int Hi, WaterCrossing Crossing)>()).OrderBy(x => x.Lo).ToList();
                // Each bridge at least the game's minimum for a road connected at both ends (with the
                // margin of the retry parts); a dry stretch left too short for the game joins the bridge.
                var ranges = new List<(int Lo, int Hi, List<WaterCrossing> Crossings)>();
                foreach (var sp in spans)
                {
                    int lo = sp.Lo, hi = sp.Hi;
                    // Elevated until clear of the water and the channels beside the road (see Near).
                    lo = w.Past(w.Extend(lo, -1), -1);
                    hi = w.Past(w.Extend(hi, 1), 1);
                    while (L(lo, hi) < minimum && (lo > 0 || hi < n)) { if (lo > 0) lo--; if (hi < n) hi++; }
                    if (ranges.Count > 0 && (lo <= ranges[ranges.Count - 1].Hi || L(ranges[ranges.Count - 1].Hi, lo) < minimum))
                    {
                        var last = ranges[ranges.Count - 1];
                        last.Crossings.Add(sp.Crossing);
                        ranges[ranges.Count - 1] = (last.Lo, Math.Max(last.Hi, hi), last.Crossings);
                    }
                    else ranges.Add((lo, hi, new List<WaterCrossing> { sp.Crossing }));
                }
                if (L(0, ranges[0].Lo) < minimum) ranges[0] = (0, ranges[0].Hi, ranges[0].Crossings);
                int lastIndex = ranges.Count - 1;
                if (L(ranges[lastIndex].Hi, n) < minimum) ranges[lastIndex] = (ranges[lastIndex].Lo, n, ranges[lastIndex].Crossings);

                // Ramps: the approach next to each bridge is cut where the ramp up to the deck should
                // reach the ground (the climb at the road type's grade), so only that stretch is raised,
                // not the whole approach to the next junction (farmland: often 800 m and more).
                double grade = type.Highway ? Bridges.MotorwayGrade : Bridges.StreetGrade;
                var points = new SortedSet<int> { 0, n };
                foreach (var r in ranges) { points.Add(r.Lo); points.Add(r.Hi); }
                double Ramp(int lo, int hi, int bank)
                {
                    double surface = double.NegativeInfinity;
                    for (int k = lo; k <= hi; k++)
                    {
                        RoadPoint p = RoadsFinish.PointAt(s, k / (double)n);
                        double w = water.SeedSurfaceAt(p.X, p.Z);
                        if (!double.IsNaN(w)) surface = Math.Max(surface, w);
                    }
                    RoadPoint b = RoadsFinish.PointAt(s, bank / (double)n);
                    double climb = double.IsNegativeInfinity(surface) ? Bridges.WaterClearanceMetres : surface + Bridges.WaterClearanceMetres - (ground?.Invoke(b.X, b.Z) ?? surface);
                    return Math.Max(minimum, Math.Min(MaximumRampCutMetres, climb / grade + RampMarginMetres));
                }
                bool Fits(int c) => points.All(q => q == c || Math.Abs(along[q] - along[c]) >= minimum);
                foreach (var r in ranges)
                {
                    double before = Ramp(r.Lo, r.Hi, r.Lo), after = Ramp(r.Lo, r.Hi, r.Hi);
                    int c1 = r.Lo;
                    while (c1 > 0 && along[r.Lo] - along[c1] < before) c1--;
                    if (c1 > 0 && Fits(c1) && !points.Any(q => q > c1 && q < r.Lo)) points.Add(c1);
                    int c2 = r.Hi;
                    while (c2 < n && along[c2] - along[r.Hi] < after) c2++;
                    if (c2 < n && Fits(c2) && !points.Any(q => q > r.Hi && q < c2)) points.Add(c2);
                }

                string prefix = "water-bridge:" + index.ToString(CultureInfo.InvariantCulture) + ":";
                int[] at = points.ToArray();
                for (int k = 0; k + 1 < at.Length; k++)
                {
                    string startId = k == 0 ? s.StartEndpoint : prefix + k.ToString(CultureInfo.InvariantCulture);
                    string endId = k + 2 == at.Length ? s.EndEndpoint : prefix + (k + 1).ToString(CultureInfo.InvariantCulture);
                    RoadSubmission part = RoadsFinish.Segment(s, at[k] / (double)n, at[k + 1] / (double)n, startId, endId);
                    var r = ranges.FirstOrDefault(x => x.Lo <= at[k] && at[k + 1] <= x.Hi);
                    if (r.Crossings != null)
                    {
                        // One crossing per bridge piece names the water; two close together share the piece.
                        part.UnmappedCrossing = r.Crossings[0];
                        foreach (WaterCrossing x in r.Crossings) x.Bridged = true;
                        if (r.Crossings.Count > 1) r.Crossings[0].Shared = r.Crossings[0].AndShared.Concat(r.Crossings).Distinct().ToArray();
                    }
                    result.Add(part);
                }
                changed = true;
            }
            if (!changed) return plan;
            return new RoadsPlan(result, plan.JunctionsMerged, plan.DividedRoadsMerged, plan.DividedRoadsLeft, plan.BridgesPlanned, plan.BridgesSkipped, plan.TunnelsPlanned, plan.TunnelsSkipped);
        }

        /// <summary>Which water body a stretch crosses: the sea, the nearest river, creek or canal course, else a lake.</summary>
        private sealed class BodyIndex
        {
            private readonly Dictionary<(int, int), List<(WaterBody Body, double X, double Z)>> _courses = new Dictionary<(int, int), List<(WaterBody, double, double)>>();
            private readonly Dictionary<(int, int), List<(WaterBody Body, double X, double Z)>> _lakes = new Dictionary<(int, int), List<(WaterBody, double, double)>>();

            public BodyIndex(WaterPlan water)
            {
                foreach (WaterBody b in water.Bodies)
                {
                    if (b.Kind == WaterBodyKind.River || b.Kind == WaterBodyKind.Canal)
                        foreach (CoursePoint p in b.Course) Put(_courses, b, p.X, p.Z);
                    else if (b.Kind == WaterBodyKind.Lake)
                        foreach (WaterCheckPoint p in b.CheckPoints) Put(_lakes, b, p.X, p.Z);
                }
            }

            private static void Put(Dictionary<(int, int), List<(WaterBody, double, double)>> grid, WaterBody b, double x, double z)
            {
                var key = (Cell(x), Cell(z));
                if (!grid.TryGetValue(key, out var list)) grid.Add(key, list = new List<(WaterBody, double, double)>());
                list.Add((b, x, z));
            }

            private static int Cell(double v) => (int)Math.Floor(v / GridMetres);

            private static WaterBody? Nearest(Dictionary<(int, int), List<(WaterBody Body, double X, double Z)>> grid, RoadPoint p, double within)
            {
                WaterBody? best = null;
                double bestD = within * within;
                int r = (int)Math.Ceiling(within / GridMetres);
                for (int cx = Cell(p.X) - r; cx <= Cell(p.X) + r; cx++)
                    for (int cz = Cell(p.Z) - r; cz <= Cell(p.Z) + r; cz++)
                    {
                        if (!grid.TryGetValue((cx, cz), out var list)) continue;
                        foreach (var q in list)
                        {
                            double d = (q.X - p.X) * (q.X - p.X) + (q.Z - p.Z) * (q.Z - p.Z);
                            if (d < bestD) { bestD = d; best = q.Body; }
                        }
                    }
                return best;
            }

            public (WaterCrossingKind Kind, string Name) Classify(RoadSubmission s, int first, int last, int n, WaterPlan water)
            {
                for (int k = first; k <= last; k++)
                {
                    RoadPoint q = RoadsFinish.PointAt(s, k / (double)n);
                    if (water.IsSeaAt(q.X, q.Z)) return (WaterCrossingKind.Sea, "the sea");
                }
                RoadPoint mid = RoadsFinish.PointAt(s, (first + last) / 2d / n);
                WaterBody? course = Nearest(_courses, mid, CourseReachMetres);
                if (course != null)
                {
                    WaterCrossingKind kind = course.Kind == WaterBodyKind.Canal ? WaterCrossingKind.Canal
                        : course.Feature.StartsWith("Stream", StringComparison.Ordinal) ? WaterCrossingKind.Stream : WaterCrossingKind.River;
                    return (kind, Name(kind, course.Feature));
                }
                WaterBody? lake = Nearest(_lakes, mid, 2000d);
                return (WaterCrossingKind.Lake, lake == null ? "a lake" : Name(WaterCrossingKind.Lake, lake.Feature));
            }

            // "Stream Mill Creek" -> "the creek Mill Creek"; "River at 43.0,-89.7" -> "the river at 43.0,-89.7".
            internal static string Name(WaterCrossingKind kind, string feature)
            {
                string noun = kind == WaterCrossingKind.Stream ? "creek" : kind == WaterCrossingKind.River ? "river" : kind == WaterCrossingKind.Canal ? "canal" : "lake";
                int space = feature.IndexOf(' ');
                string rest = space > 0 ? feature.Substring(space + 1) : feature;
                return rest.Length == 0 ? "a " + noun : "the " + noun + " " + rest;
            }
        }
    }
}
