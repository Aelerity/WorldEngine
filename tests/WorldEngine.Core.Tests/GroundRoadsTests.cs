using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ground-level roads stay on the ground (ticket #75). A road at ground level in the source leaves
    /// the planned terrain only on the ramp of a bridge or tunnel that has to clear something: a road
    /// or water it crosses. Mount Horeb's drive-through lanes on layer -1 and Monaco's tunnels into the
    /// hillside used to be planned 12.5 m under the ground from their very ends, so their portal ramps
    /// dug the streets around them (and the roundabout of County Highway ID) into trenches with walls.
    /// </summary>
    internal static class GroundRoadsTests
    {
        /// <summary>How far a ground road's planned height may leave the planned terrain along its length.</summary>
        public const double ToleranceMetres = 0.5d;

        public static async Task<int> Run()
        {
            int checks = await AGeometricCrossingDoesNotInventAJunction();
            checks += await ADriveThroughUnderNothingKeepsItsStreetsOnTheGround();
            checks += await ATunnelIntoAHillStartsAtTheHillside();
            checks += await PlaceRoadsLieOnTheGround(TestPlaces.MountHoreb, "Mount Horeb");
            // Ticket-120: 10 -> 16. Too-short pieces kept connected give one more Monaco tunnel (65 -> 66 planned) a
            // way to the surface; its portal ramp lowers six pieces of Avenue du Docteur Onimus (and a service way
            // beside it) 2-6 m. All six extra pieces are that one ramp; the worst stays 6.1 m (Lacets Saint-Léon).
            checks += await PlaceRoadsLieOnTheGround(TestPlaces.Monaco, "Monaco", allLowered: 16, worstLowered: 8d);
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam, TestPlaces.MountHoreb, TestPlaces.Yosemite, TestPlaces.Monaco })
                checks += await PlaceNodesSitOnTheGround(place);
            Console.WriteLine("Ground roads tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> AGeometricCrossingDoesNotInventAJunction()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -70, 0).Node(2, 70, 0).Node(3, 0, -70).Node(4, 0, 70)
                .Way(10, "secondary", 1, 2).Way(20, "residential", 3, 4);
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Streets, Layer.Roads);
            RoadsPlan? plan = result.Plan.Roads;
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(plan != null, "the crossing roads are planned");
            var roads = plan!.Submissions.GroupBy(s => s.SourceId).ToArray();
            Check(roads.Length == 2 && !roads[0].SelectMany(SubmissionBatches.Endpoints)
                .Intersect(roads[1].SelectMany(SubmissionBatches.Endpoints)).Any(), "a geometric crossing does not add a junction");
            Check(report.Entries.Count(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("without a junction")) == 2,
                "both crossing roads have a reason in the Import report");
            return 3;
        }

        /// <summary>
        /// A primary road whose middle 150 m is on layer -1 without a tunnel tag (OpenStreetMap puts
        /// drive-throughs under a canopy this way), on flat ground with nothing above it. Nothing has to
        /// be cleared, so no road around it is lowered and every piece lies on the ground.
        /// </summary>
        private static async Task<int> ADriveThroughUnderNothingKeepsItsStreetsOnTheGround()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -600, 0).Node(2, -75, 0).Node(3, 75, 0).Node(4, 600, 0)
                .Node(5, -75, -500)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("layer", "-1") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(13, "primary", 5, 2);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");
            foreach (long id in new long[] { 10, 12, 13 })
            {
                ReportEntry e = report.Entries.Single(x => x.Feature.StartsWith("road osm:way:" + id + " ", StringComparison.Ordinal));
                Check(!e.Reason.Contains(Tunnels.RampReason) && plan!.Submissions.Where(s => s.SourceId == "osm:way:" + id).All(s => s.Level == 0),
                    "road " + id + " is not lowered on a ramp: " + e.Outcome + " " + e.Reason);
            }
            Check(LiesOnTheGround(plan!.Submissions, (x, z) => 0d, report, out string what), "every piece lies on the ground: " + what);
            return 4;
        }

        /// <summary>
        /// A 600 m tunnel=yes through a hill rising 80 m over flat ground at 100 m, its portals 32 m up
        /// the hillside. It starts at the hillside: its approach roads are not lowered, its portals are
        /// at ground level, it stays under the planned ground along its length and is deep enough in
        /// the middle for the game to build it as a tunnel there.
        /// </summary>
        private static async Task<int> ATunnelIntoAHillStartsAtTheHillside()
        {
            static double Hill(double x, double z) => 100d + 80d * Math.Max(0d, 1d - Math.Sqrt(x * x + z * z) / 500d);
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -950, 0).Node(2, -300, 0).Node(3, 300, 0).Node(4, 950, 0)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes"), ("name", "Hill Tunnel") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Terrain(Hill);
            ImportResult result = await osm.PlanAllAsync();
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("the synthetic terrain was not planned");
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("the roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(plan.TunnelsPlanned == 1, "the tunnel is planned: " + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Reason)));
            foreach (long id in new long[] { 10, 12 })
                Check(plan.Submissions.Where(s => s.SourceId == "osm:way:" + id).All(s => s.Level == 0), "approach road " + id + " stays at ground level: " + string.Join(" ", plan.Submissions.Where(s => s.SourceId == "osm:way:" + id).Select(s => s.Level + ":" + F(s.StartElevationMetres) + "/" + F(s.EndElevationMetres))) + " tunnel " + string.Join(" ", plan.Submissions.Where(s => s.SourceId == "osm:way:11").Select(s => F(s.StartElevationMetres) + "/" + F(s.EndElevationMetres))));
            RoadSubmission[] tunnel = plan.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            Check(tunnel.Length > 0 && tunnel.All(s => s.Level == -1), "the tunnel is handed over on level -1");
            Check(LiesOnTheGround(plan.Submissions, terrain.HeightAt, report, out string what), "the approach roads lie on the ground: " + what);
            double least = double.PositiveInfinity, middle = double.NegativeInfinity;
            foreach (RoadSubmission s in tunnel)
                for (int k = 0; k <= 16; k++)
                {
                    RoadPoint p = PointAt(s, k / 16d);
                    double cover = terrain.HeightAt(p.X, p.Z) - s.HeightAt(k / 16d);
                    least = Math.Min(least, cover);
                    if (Math.Abs(p.X) < 20) middle = Math.Max(middle, cover);
                }
            Check(least >= -0.25, "the tunnel stays under the ground along its length: least cover " + F(least) + " m");
            Check(middle >= Tunnels.DepthMetres, "the tunnel is deep enough under the hilltop to be a tunnel there: " + F(middle) + " m");
            return 6;
        }

        /// <summary>Every road of a recorded place at Detail level Everything, with terrain and water.</summary>
        private static async Task<int> PlaceRoadsLieOnTheGround(TestPlace place, string name, int allLowered = -1, double worstLowered = 0)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place))
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Everything,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(name + " roads were not planned");
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception(name + " terrain was not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            bool ok = LiesOnTheGround(plan.Submissions, terrain.HeightAt, report, out string what);
            int lowered = OffTheGround(plan.Submissions, terrain.HeightAt, report, true, out double worst, out string sunk);
            Console.WriteLine(name + " ground roads: " + what + "; lowered only: " + sunk + "; " + plan.Submissions.Count(s => s.Level < 0) + " lowered and " + plan.Submissions.Count(s => s.Level > 0)
                + " raised pieces; tunnels " + plan.TunnelsPlanned + " planned, " + plan.TunnelsSkipped + " left out; bridges " + plan.BridgesPlanned + " planned, " + plan.BridgesSkipped + " left out");
            if (allLowered < 0)
                Check(ok, name + ": every ground road lies on the planned ground unless it ramps to a bridge or tunnel clearing a road or water: " + what);
            else
                // Known left: ground roads meeting a tunnel at a junction the source puts inside it, and
                // ramps chording under bumps of a 30 m elevation model (see the overhaul notes, roads.md).
                Check(lowered <= allLowered && worst <= worstLowered, name + ": at most " + allLowered + " lowered pieces of ground roads clearing nothing leave the ground, none by more than "
                    + F(worstLowered) + " m: " + sunk);
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 1);
        }

        /// <summary>
        /// Ticket #88 (Monaco's terrain spike and walled pits on the quays): at every node of a recorded
        /// place at Detail level Everything, all pieces meeting there have one height; no node of a
        /// ground-level or lowered piece lies above the planned terrain by more than
        /// <see cref="ToleranceMetres"/> (unless it belongs to a tunnel climbing to a bridge it joins); and no ground road lowered on a tunnel's ramp ends below the
        /// ground at a dead end (a pit with nothing to come out to). The extremes of node height minus
        /// terrain per kind of piece are printed, with where they are.
        /// </summary>
        private static async Task<int> PlaceNodesSitOnTheGround(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            // With the tracks and paths too (ticket #89): the game's check reads every network's edges.
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Rail, Layer.Paths }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place))
            {
                RoadCatalogue = RailTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Everything,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(place.Name + " roads were not planned");
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception(place.Name + " terrain was not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            GroundPiecesFollowTheTerrain(place, terrain, plan.Submissions.Concat(result.Plan.Rail?.Tracks.Submissions ?? Array.Empty<RoadSubmission>())
                .Concat(result.Plan.Paths?.Network.Submissions ?? Array.Empty<RoadSubmission>()).ToList());
            var ramps = new HashSet<string>(report.Entries.Where(e => e.Reason.Contains(Tunnels.RampReason)).Select(e => e.Feature), StringComparer.Ordinal);
            double edge = place.MapSizeMetres / 2 - 50d;

            var ends = new Dictionary<string, List<(RoadSubmission Piece, double Elevation, RoadPoint At)>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
            {
                Add(s.StartEndpoint, s, s.StartElevationMetres, s.Start);
                Add(s.EndEndpoint, s, s.EndElevationMetres, s.End);
            }
            void Add(string id, RoadSubmission s, double elevation, RoadPoint at)
            {
                if (!ends.TryGetValue(id, out var list)) ends.Add(id, list = new List<(RoadSubmission, double, RoadPoint)>());
                list.Add((s, elevation, at));
            }

            // Lowered pieces connected (through shared nodes) to a raised road: a tunnel joining a bridge at
            // its height (ticket #85, SF's Presidio Parkway) climbs out of the ground to it on its own pieces.
            var parent = plan.Submissions.Where(s => s.Level < 0).ToDictionary(s => s, s => s);
            RoadSubmission Find(RoadSubmission s) { while (parent[s] != s) s = parent[s] = parent[parent[s]]; return s; }
            foreach (var list in ends.Values)
            {
                RoadSubmission? first = null;
                foreach (var e in list.Where(e => e.Piece.Level < 0)) { if (first == null) first = e.Piece; else parent[Find(e.Piece)] = Find(first); }
            }
            var toBridges = new HashSet<RoadSubmission>(ends.Values.Where(l => l.Any(e => e.Piece.Level > 0)).SelectMany(l => l.Where(e => e.Piece.Level < 0)).Select(e => Find(e.Piece)));

            var extremes = new Dictionary<string, (double Low, string LowAt, double High, string HighAt)>(StringComparer.Ordinal);
            int mixed = 0, above = 0, pits = 0, buried = 0;
            string firstBad = string.Empty;
            foreach (var pair in ends)
            {
                var list = pair.Value;
                if (list.Max(e => e.Elevation) - list.Min(e => e.Elevation) > 0.05) { mixed++; Note("mixed heights at " + Where(list[0].At) + ": " + string.Join(", ", list.Select(e => e.Piece.Feature + " " + F(e.Elevation)))); }
                // (A tunnel joining a raised road at its node takes that road's height there, ticket #85.)
                bool raisedHere = list.Any(o => o.Piece.Level > 0);
                foreach (var e in list)
                {
                    string kind = e.Piece.Level == 0 ? "ground" : e.Piece.Level < 0 ? "lowered" : "raised";
                    // The node's height over the terrain as handed to the Mod, which places it at the game's terrain plus this.
                    double off = e.Elevation;
                    if (e.Piece.Level <= 0 && off > ToleranceMetres && !raisedHere && !(e.Piece.Level < 0 && toBridges.Contains(Find(e.Piece)))) { above++; Note(e.Piece.Feature + " " + kind + " node " + F(off) + " m above the terrain at " + Where(e.At)); }
                    // Ticket #89: nor a raised piece under it (a deck cut at the map edge on a hillside).
                    if (e.Piece.Level > 0 && off < -ToleranceMetres) { buried++; Note(e.Piece.Feature + " raised node " + F(-off) + " m under the terrain at " + Where(e.At)); }
                    if (!extremes.TryGetValue(kind, out var x)) x = (double.PositiveInfinity, string.Empty, double.NegativeInfinity, string.Empty);
                    if (off < x.Low) x = (off, Where(e.At), x.High, x.HighAt);
                    if (off > x.High) x = (x.Low, x.LowAt, off, Where(e.At));
                    extremes[kind] = x;
                }
                if (list.Count == 1 && list[0].Piece.Level < 0 && list[0].Elevation < -ToleranceMetres && ramps.Contains(list[0].Piece.Feature)
                    && Math.Max(Math.Abs(list[0].At.X), Math.Abs(list[0].At.Z)) < edge)
                { pits++; Note(list[0].Piece.Feature + " ends " + F(-list[0].Elevation) + " m below the ground at a dead end at " + Where(list[0].At)); }
            }
            void Note(string what) { if (firstBad.Length == 0) firstBad = what; }

            Console.WriteLine(place.Name + " road nodes: " + ends.Count + " nodes; height minus terrain " + string.Join("; ", extremes.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => x.Key + " " + F(x.Value.Low) + " m at " + x.Value.LowAt + " to " + F(x.Value.High) + " m at " + x.Value.HighAt))
                + "; " + mixed + " with mixed heights, " + above + " ground or lowered ends above the terrain, " + pits + " lowered ramp dead ends, " + buried + " raised ends under the terrain");
            Check(mixed == 0 && above == 0 && pits == 0 && buried == 0, place.Name + ": every node has one height, none of a ground or lowered piece above the terrain nor of a raised one under it, no lowered ramp ends at a dead end: " + firstBad);
            return 1;
        }

        /// <summary>
        /// Ticket #89: the offline figures of the game's road ground check (RoadGroundCheck), for the
        /// ground-level pieces of every network. The Mod lays a ground piece's ends and control points
        /// on the terrain, so its middle stands at the Bezier mean of those four heights: the terrain
        /// there minus that is the check's middle figure (Monaco read -21.3 m, a track across the rim
        /// of Le Fossan's 110 m trench). An end over the mean terrain 30 m around it is the spike figure
        /// (49.5 m on the same rim). The worst of each is printed per place and must stay inside the
        /// figures recorded after the trench fix (<see cref="GroundFigures"/>), so a new outlier fails.
        /// </summary>
        private static void GroundPiecesFollowTheTerrain(TestPlace place, TerrainPlan terrain, IReadOnlyList<RoadSubmission> pieces)
        {
            double lowest = double.PositiveInfinity, spike = double.NegativeInfinity;
            string lowestAt = string.Empty, spikeAt = string.Empty;
            int far = 0, ground = 0;
            foreach (RoadSubmission s in pieces.Where(p => p.Level == 0))
            {
                ground++;
                RoadPoint mid = PointAt(s, 0.5);
                double chord = 0.125 * terrain.HeightAt(s.Start.X, s.Start.Z) + 0.375 * terrain.HeightAt(s.Control1.X, s.Control1.Z)
                    + 0.375 * terrain.HeightAt(s.Control2.X, s.Control2.Z) + 0.125 * terrain.HeightAt(s.End.X, s.End.Z);
                double off = terrain.HeightAt(mid.X, mid.Z) - chord;
                if (Math.Abs(off) > 1d) far++;
                if (off < lowest) { lowest = off; lowestAt = s.Feature + " " + Where(mid); }
                foreach (RoadPoint end in new[] { s.Start, s.End })
                {
                    double around = 0;
                    for (int k = 0; k < 4; k++) around += terrain.HeightAt(end.X + 30d * Math.Cos(k * Math.PI / 2d), end.Z + 30d * Math.Sin(k * Math.PI / 2d));
                    double over = terrain.HeightAt(end.X, end.Z) - around / 4d;
                    if (over > spike) { spike = over; spikeAt = s.Feature + " " + Where(end); }
                }
            }
            (double lowest, double spike) allowed = GroundFigures[place.Name];
            Console.WriteLine(place.Name + " ground pieces of all networks: " + ground + "; terrain minus the piece at its middle lowest " + F(lowest) + " m at " + lowestAt
                + " (" + far + " more than 1 m off); end over the terrain 30 m around highest " + F(spike) + " m at " + spikeAt);
            Check(lowest >= allowed.lowest && spike <= allowed.spike, place.Name + ": no ground piece spans a drop deeper than " + F(-allowed.lowest) + " m (lowest " + F(lowest) + " m at " + lowestAt
                + ") and no end stands more than " + F(allowed.spike) + " m over the terrain around it (" + F(spike) + " m at " + spikeAt + ")");
        }

        /// <summary>
        /// The worst middle and spike figures per recorded place after ticket #89, rounded out by about a
        /// metre: what is left is the real ground (steps and stairs down Monaco's and San Francisco's
        /// hillsides drawn as one straight piece, trails along cliff tops).
        /// </summary>
        private static readonly Dictionary<string, (double Lowest, double Spike)> GroundFigures = new Dictionary<string, (double, double)>(StringComparer.Ordinal)
        {
            // Before the fix: Monaco -45.5 m / 56.3 m (Le Fossan's trench), Innsbruck -81.2 m / 88.2 m (the Ramsbach's head).
            // Ticket #95: Innsbruck's spike 25.5 -> 29 m: a joint PathTerrain cuts into a steep trail on the Nordkette
            // (path osm:way:519742581, 28.2 m) lands on a real crest; the joint is on the terrain.
            { "davis", (-3d, 8d) }, { "san-francisco", (-8d, 15.5d) }, { "innsbruck", (-22d, 29d) }, { "amsterdam", (-5d, 9d) },
            // Yosemite's Pohono Trail runs along the rim of the valley's 900 m cliffs.
            { "mount-horeb", (-8.5d, 10d) }, { "yosemite", (-10d, 86.5d) }, { "monaco", (-9.5d, 28d) },
        };

        private static string Where(RoadPoint p) => "(" + F(p.X) + ", " + F(p.Z) + ")";

        /// <summary>
        /// The offline check: a raised or lowered piece belongs to a ramp only when the bridge or tunnel
        /// it leads to (its connected raised or lowered pieces) crosses a road or water; every other
        /// piece of a road at ground level in the source stays within <see cref="ToleranceMetres"/> of
        /// the ground along its length (a ground-level piece is laid on the game's terrain by the Mod).
        /// The ground roads on ramps are those the report notes as raised or lowered on a ramp.
        /// </summary>
        internal static bool LiesOnTheGround(IReadOnlyList<RoadSubmission> pieces, Func<double, double, double> ground, LayerReport report, out string what) =>
            OffTheGround(pieces, ground, report, false, out _, out what) == 0;

        /// <summary>The pieces <see cref="LiesOnTheGround"/> finds off the ground (lowered ones only, or all), the worst distance and a description.</summary>
        internal static int OffTheGround(IReadOnlyList<RoadSubmission> pieces, Func<double, double, double> ground, LayerReport report, bool loweredOnly, out double worst, out string what)
        {
            // Roads at ground level in the source raised or lowered on a ramp carry the ramp note.
            var ramps = new HashSet<string>(report.Entries.Where(e => e.Reason.Contains(Bridges.RampReason) || e.Reason.Contains(Tunnels.RampReason)).Select(e => e.Feature), StringComparer.Ordinal);
            RoadSubmission[] off = pieces.Where(s => loweredOnly ? s.Level < 0 : s.Level != 0).ToArray();
            // Components of raised and lowered pieces through shared ends (each sign apart).
            var parent = new Dictionary<RoadSubmission, RoadSubmission>();
            RoadSubmission Find(RoadSubmission s) { while (parent[s] != s) s = parent[s] = parent[parent[s]]; return s; }
            foreach (RoadSubmission s in off) parent[s] = s;
            foreach (var group in off.SelectMany(s => new[] { (Key: (s.StartEndpoint, Math.Sign(s.Level)), s), (Key: (s.EndEndpoint, Math.Sign(s.Level)), s) }).GroupBy(p => p.Key))
            {
                RoadSubmission first = group.First().s;
                foreach (var p in group) parent[Find(p.s)] = Find(first);
            }
            var justified = new HashSet<RoadSubmission>(off.Where(s => s.Crossings.Count > 0).Select(Find));
            worst = 0;
            string at = string.Empty;
            int bad = 0, checkedPieces = 0;
            foreach (RoadSubmission s in off)
            {
                if (!ramps.Contains(s.Feature) || justified.Contains(Find(s))) continue;
                // Both ends within 1 m of the ground: the game lays the course on the terrain (CourseSplitSystem.CourseHeightData).
                if (Math.Max(Math.Abs(s.StartElevationMetres), Math.Abs(s.EndElevationMetres)) <= 1d) continue;
                checkedPieces++;
                double piece = 0;
                RoadPoint where = s.Start;
                for (int k = 0; k <= 16; k++)
                {
                    RoadPoint p = PointAt(s, k / 16d);
                    double d = Math.Abs(s.HeightAt(k / 16d) - ground(p.X, p.Z));
                    if (d > piece) { piece = d; where = p; }
                }
                if (piece > ToleranceMetres) bad++;
                if (piece > worst) { worst = piece; at = s.Feature + " at (" + F(where.X) + ", " + F(where.Z) + ")"; }
            }
            what = off.Length + " raised or lowered pieces, " + checkedPieces + " of ground roads on ramps clearing nothing; " + bad + " leave the ground by more than " + F(ToleranceMetres) + " m"
                + (bad > 0 ? ", worst " + F(worst) + " m: " + at : string.Empty);
            return bad;
        }

        private static RoadPoint PointAt(RoadSubmission s, double t)
        {
            double u = 1 - t;
            return new RoadPoint(
                u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
        }

        private static string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Ground roads check failed: " + what);
        }
    }
}
