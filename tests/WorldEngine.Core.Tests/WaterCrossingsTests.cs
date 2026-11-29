using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #99: a road crossing a planned creek, river or canal where OpenStreetMap maps no bridge
    /// (Mount Horeb's County Road JG over a creek, a culvert in reality) was cut at both banks and left
    /// two road ends with a gap over the water. Now the stretch is a short bridge planned like a mapped
    /// one. Short cuts at the sea can use the same bridge planner or a causeway fill.
    /// </summary>
    internal static class WaterCrossingsTests
    {
        private static int _checks;

        public static async Task<int> Run()
        {
            _checks = 0;
            ALongRuralRoadOverACreekGetsShortRamps();
            ARoadOverACreekWithoutABridgeTagIsBuiltAsAShortBridge();
            ARoadAcrossAShortSeaCutKeepsBothBanksConnected();
            AShortSeaCutWithoutRoomForRampsUsesACauseway();
            ARoadOverALakeIsLeftOutAsBefore();
            ATooLongStretchIsLeftOutAsBefore();
            ABridgeThatCannotClimbInTimeIsLeftOutWithWhy();
            AStreamChannelBesideTheRoadStaysOpen();
            AStreetAlongACreekInsideItsChannelIsKept();
            ARealCrossingWithoutABridgeIsStillLeftOut();
            MappedDryEndsUseTheEmbankment(false);
            MappedDryEndsUseTheEmbankment(true);
            await MountHoreb();
            Console.WriteLine("Water crossings tests: PASS (" + _checks + " checks)");
            return _checks;
        }

        // A 2000 m map in 10 m cells. A channel runs north-south over |x| < halfWidth: bed at 0 m, water
        // surface at 2 m, banks at 2 m. Kind River with a course along x = 0, or Lake.
        private static (WaterPlan Water, Func<double, double, double> Ground) Channel(double halfWidth, WaterBodyKind kind, string feature, IReadOnlyList<CoursePoint>[]? dryChannels = null)
        {
            const int n = 200;
            var sea = new bool[n * n];
            var depths = new float[n * n];
            var surfaces = new float[n * n];
            for (int i = 0; i < surfaces.Length; i++) surfaces[i] = float.NaN;
            for (int row = 0; row < n; row++)
                for (int col = 0; col < n; col++)
                {
                    double x = -1000 + (col + 0.5) * 10;
                    if (Math.Abs(x) >= halfWidth) continue;
                    depths[row * n + col] = 2f;
                    surfaces[row * n + col] = 2f;
                }
            var course = kind == WaterBodyKind.Lake ? null : Enumerable.Range(0, 201).Select(k => new CoursePoint(0, -1000 + 10 * k, 2)).ToArray();
            var checkPoints = kind == WaterBodyKind.Lake ? Enumerable.Range(0, 50).Select(k => new WaterCheckPoint(0, -500 + 20 * k, 2)).ToArray() : null;
            var body = new WaterBody(kind, feature, 2, Array.Empty<WaterSource>(), course, checkPoints);
            double Ground(double x, double z) => Math.Abs(x) < halfWidth ? 0 : 2;
            return (new WaterPlan(n, 2000d, sea, new[] { body }, depths, surfaces, dryChannels), Ground);
        }

        private static RoadType Street(RoadCatalogue catalogue) => catalogue.Types.First(t => !t.Highway && !t.OneWay && t.BuildsOnGround && !t.UpgradeOnly && t.WidthMeters <= 16);

        private static void ARoadAcrossAShortSeaCutKeepsBothBanksConnected()
        {
            const int n = 200;
            var sea = new bool[n * n];
            for (int row = 0; row < n; row++)
                sea[row * n + 99] = sea[row * n + 100] = true;
            var water = new WaterPlan(n, 2000d, sea, new[] { new WaterBody(WaterBodyKind.Sea, "Sea", 0, Array.Empty<WaterSource>()) });
            double Ground(double x, double z) => water.IsSeaAt(x, z) ? -1 : 2;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (RoadsPlan plan, List<ReportEntry> report) = CountyRoad(water, Ground, catalogue);
            var crossing = plan.WaterCrossings.Single();
            Check(crossing.Kind == WaterCrossingKind.Sea && crossing.Built, "the short bounded sea cut is planned as a bridge");
            RoadSubmission[] road = plan.Submissions.Where(p => p.SourceId == "osm:way:1").OrderBy(p => p.Start.X).ToArray();
            Check(road[0].StartEndpoint == "w" && road[^1].EndEndpoint == "e"
                && road.Zip(road.Skip(1), (a, b) => a.EndEndpoint == b.StartEndpoint).All(shared => shared),
                "the marked crossing preserves the source way's endpoints and all its joins");
            Check(report.Any(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("crosses the sea without a mapped bridge")),
                "the report explains the short sea bridge as an approximation");
        }

        private static void AShortSeaCutWithoutRoomForRampsUsesACauseway()
        {
            const int n = 200;
            var sea = new bool[n * n];
            for (int row = 0; row < n; row++)
                sea[row * n + 99] = sea[row * n + 100] = true;
            var water = new WaterPlan(n, 2000, sea, new[] { new WaterBody(WaterBodyKind.Sea, "Sea", 0, Array.Empty<WaterSource>()) });
            const int terrainSize = 1001;
            var terrain = new TerrainPlan(terrainSize, 2, new byte[terrainSize * terrainSize * 2], 100, 0, "test");
            for (int row = 490; row <= 510; row++)
                for (int col = 470; col <= 530; col++)
                {
                    var (x, z) = terrain.PositionOf(row, col);
                    if (!water.IsSeaAt(x, z)) terrain.RaiseTo(row, col, 2.25);
                }
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            const string feature = "road osm:way:1 (residential)";
            var road = Piece(Street(catalogue), feature, "osm:way:1", "west", "east", -36, 0, 36, 0);
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, feature, "") };
            var crossing = new WaterCrossing(feature, "osm:way:1", WaterCrossingKind.Sea, "the sea", 22, new RoadPoint(0, 0))
            {
                CausewayRuns = new[] { (road, 13, 23, 36) },
                LeftOut = "the bridge's ramp does not fit within the grade limits"
            };
            var plan = new RoadsPlan(new[] { road }) { WaterCrossings = new[] { crossing } };
            var causeways = WaterCrossings.BuildCauseways(plan, catalogue, water, terrain, terrain.CopyHeights(), report);
            RoadsPlan finished = RoadsFinish.Run(plan, catalogue, water, report, terrain.HeightAt, causeways: causeways);
            RoadSubmission kept = finished.Submissions.Single();
            Check(kept.StartEndpoint == "west" && kept.EndEndpoint == "east" && kept.Level == 0,
                "the ground causeway keeps the mapped way and both endpoints");
            Check(terrain.HeightAt(0, 0) >= WaterSpread.SeaSurfaceMetres && report[0].Outcome == Outcome.Approximated
                && report[0].Reason.Contains("causeway"), "the causeway is dry and reported as Approximated");
        }

        private static RoadSubmission Piece(RoadType type, string feature, string sourceId, string a, string b, double x0, double z0, double x1, double z1) =>
            new RoadSubmission(feature, sourceId, sourceId + ":part:" + a, type.PrefabId, a, b,
                new RoadPoint(x0, z0), new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));

        // A county road west-east over the channel between two junctions 600 m apart, each with a side road.
        private static (RoadsPlan Plan, List<ReportEntry> Report) CountyRoad(WaterPlan water, Func<double, double, double> ground, RoadCatalogue catalogue)
        {
            RoadType street = Street(catalogue);
            const string road = "road osm:way:1 County Road JG (tertiary)";
            var pieces = new[]
            {
                Piece(street, road, "osm:way:1", "w", "j1", -700, 0, -300, 0),
                Piece(street, road, "osm:way:1", "j1", "j2", -300, 0, 300, 0),
                Piece(street, road, "osm:way:1", "j2", "e", 300, 0, 700, 0),
                Piece(street, "road osm:way:2 (residential)", "osm:way:2", "j1", "s1", -300, 0, -300, -400),
                Piece(street, "road osm:way:3 (residential)", "osm:way:3", "j2", "n2", 300, 0, 300, 400),
            };
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, road, ""), new ReportEntry(Outcome.Built, "road osm:way:2 (residential)", ""), new ReportEntry(Outcome.Built, "road osm:way:3 (residential)", "") };
            RoadsPlan plan = WaterCrossings.PlanBridges(new RoadsPlan(pieces), new Dictionary<string, int>(), catalogue, ground, water, report, null, 2000d);
            return (plan, report);
        }

        private static void MappedDryEndsUseTheEmbankment(bool crossesRoad)
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            RoadType type = Street(catalogue);
            WaterPlan water = Channel(20, WaterBodyKind.River, "Canal").Water;
            var terrain = new TerrainPlan(401, 5, new byte[401 * 401 * 2], 100, 0, "fixture");
            for (int row = 0; row < terrain.Resolution; row++)
                for (int col = 0; col < terrain.Resolution; col++)
                    if (Math.Abs(terrain.PositionOf(row, col).X) >= 20)
                        terrain.RaiseTo(row, col, 2);

            const string source = "osm:way:1", feature = "road osm:way:1 Canal Road";
            RoadSubmission deck = Piece(type, feature, source, "west-bank", "east-bank", -70, 0, 35, 0);
            RoadSubmission ramp = Piece(type, "approach", "osm:way:2", "junction", "west-bank", -100, 0, -70, 0);
            foreach (RoadSubmission s in new[] { deck, ramp })
            {
                s.Level = 1;
                s.StartHeightMetres = s.EndHeightMetres = 10.5;
                s.StartElevationMetres = s.EndElevationMetres = 8.5;
                s.MinimumLengthMetres = RoadsCleanup.ConnectedMinimumMeters(type);
            }
            RoadSubmission cross = Piece(type, "crossing road", "osm:way:3", "south", "north", -145, -100, -145, 100);
            deck.Crossings = new[] { new RoadCrossing(RoadCrossing.Water, "Canal", 0, 0, 10.5, 2) };
            if (crossesRoad)
                deck.Crossings = deck.Crossings.Append(new RoadCrossing(cross.PieceId, cross.Feature, -50, 0, 10.5, 2)).ToArray();
            var plan = new RoadsPlan(new[]
            {
                ramp, deck,
                Piece(type, "through road", "osm:way:4", "west", "junction", -400, 0, -100, 0),
                Piece(type, "side road", "osm:way:5", "junction", "north", -100, 0, -100, 400)
            });
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, feature, string.Empty) };
            BridgeEmbankments.Apply(plan, new Dictionary<string, int> { [source] = 1 }, catalogue, water, terrain, report, new[] { source });

            RoadSubmission[] bridge = plan.Submissions.Where(s => s.SourceId == source).ToArray();
            if (crossesRoad)
            {
                Check(bridge.Length == 1 && bridge[0] == deck && deck.Level == 1 && deck.Crossings.Count == 2,
                    "a mapped bridge over a road as well as water keeps its deck");
                return;
            }
            Check(bridge.Length == 2, "the mapped bridge is split on the dry bank: " + string.Join("; ", report.Select(e => e.Reason)));
            RoadSubmission dry = bridge.Single(s => s.Level == 0), wet = bridge.Single(s => s.Level == 1);
            Check(dry.StartEndpoint == "west-bank" && dry.EndEndpoint == wet.StartEndpoint && wet.EndEndpoint == "east-bank",
                "the split preserves both mapped junctions and joins the deck to the ground approach");
            Check(dry.End.X is > -30 and < -20 && Math.Abs(wet.StartElevationMetres) <= 0.5
                && wet.HeightAt(0.5) - water.SeedSurfaceAt(0, 0) >= Bridges.WaterClearanceMetres - 0.01
                && terrain.HeightAt(0, 0) == 0,
                $"the land section stops on the dry bank, with water clearance and channel bed preserved: {dry.End.X}, {wet.StartElevationMetres}, {wet.HeightAt(0.5)}, {terrain.HeightAt(0, 0)}");
            Check(report.Single(e => e.Feature == feature) is { Outcome: Outcome.Approximated } entry
                && entry.Reason.Contains("the dry end of bridge"), "the converted source way is reported as approximated");
        }

        private static void ARoadOverACreekWithoutABridgeTagIsBuiltAsAShortBridge()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (WaterPlan water, Func<double, double, double> ground) = Channel(20, WaterBodyKind.River, "Stream Mill Creek");
            (RoadsPlan plan, List<ReportEntry> report) = CountyRoad(water, ground, catalogue);
            WaterCrossing crossing = plan.WaterCrossings.Single();
            Check(crossing.Kind == WaterCrossingKind.Stream && crossing.Water == "the creek Mill Creek", "the crossing is of the creek: " + crossing.Kind + " " + crossing.Water);
            Check(crossing.LengthMetres > 38 && crossing.LengthMetres < 48, "the stretch over the water is about 40 m: " + crossing.LengthMetres.ToString("0.0", CultureInfo.InvariantCulture));
            Check(crossing.Bridged && crossing.Built, "it is planned as a bridge and kept: " + crossing.NotBridged + " " + crossing.LeftOut);
            RoadSubmission[] county = plan.Submissions.Where(s => s.SourceId == "osm:way:1").ToArray();
            RoadSubmission[] deck = county.Where(s => s.UnmappedCrossing != null).ToArray();
            Check(deck.Length > 0 && deck.All(s => s.Level == 1), "the stretch over the creek is a raised piece on level 1");
            // Over the water the deck clears the planned surface by the bridge clearance (the game keeps 8 m).
            double lowest = double.PositiveInfinity;
            foreach (RoadSubmission s in county.Where(s => s.Level > 0))
                for (int k = 0; k <= 64; k++)
                {
                    RoadPoint p = RoadPiecesTests.At(s, k / 64d);
                    if (water.IsWaterAt(p.X, p.Z)) lowest = Math.Min(lowest, s.HeightAt(k / 64d) - water.SeedSurfaceAt(p.X, p.Z));
                }
            Check(lowest >= Bridges.WaterClearanceMetres - 0.5 && lowest < 30, "the deck clears the creek's surface by about 8.5 m: " + lowest.ToString("0.0", CultureInfo.InvariantCulture));
            Check(deck.Any(s => s.Crossings.Any(c => c.Beneath == RoadCrossing.Water)), "the deck records its water crossing");
            // Still one road from junction to junction: a chain of pieces sharing their ends, no gap.
            Check(Connected(county, "w", "e"), "the county road is connected from end to end: " + string.Join(" | ", county.Select(s => s.StartEndpoint + "-" + s.EndEndpoint)));
            // The ramps come down to the ground at the junctions, within the street grade.
            foreach (RoadSubmission s in county.Where(s => s.Level > 0))
            {
                double grade = Math.Abs(s.EndHeightMetres - s.StartHeightMetres) / RoadsCleanupTests.Distance(s.Start, s.End);
                Check(grade <= Bridges.StreetGrade + 0.005, "the ramps keep to 8%: " + (grade * 100).ToString("0.0", CultureInfo.InvariantCulture) + "% on " + s);
            }
            Check(plan.Submissions.Where(s => s.SourceId != "osm:way:1").All(s => s.Level == 0), "the side roads stay on the ground");
            ReportEntry entry = report.Single(e => e.Feature.Contains("County Road JG"));
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("crosses the creek Mill Creek without a mapped bridge: built as a bridge"),
                "the report says it is built as a bridge without a mapped one: " + entry.Outcome + " " + entry.Reason);
            Check(plan.BridgesPlanned == 1 && plan.BridgesSkipped == 0, "one bridge is planned: " + plan.BridgesPlanned + "/" + plan.BridgesSkipped);
        }

        /// <summary>
        /// Farmland: the creek lies 800 m from the junctions on either side. The ramps up to the bridge
        /// are short pieces cut off the long approaches next to the bridge, so a ramp never has to run
        /// the length of the whole approach (the bridge planning allows 400 m).
        /// </summary>
        private static void ALongRuralRoadOverACreekGetsShortRamps()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (WaterPlan water, Func<double, double, double> ground) = Channel(20, WaterBodyKind.River, "Stream Mill Creek");
            RoadType street = Street(catalogue);
            const string road = "road osm:way:1 County Road JG (tertiary)";
            var pieces = new[]
            {
                Piece(street, road, "osm:way:1", "j1", "j2", -900, 0, 900, 0),
                Piece(street, "road osm:way:2 (residential)", "osm:way:2", "j1", "s1", -900, 0, -900, -400),
                Piece(street, "road osm:way:3 (residential)", "osm:way:3", "j2", "n2", 900, 0, 900, 400),
            };
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, road, ""), new ReportEntry(Outcome.Built, "road osm:way:2 (residential)", ""), new ReportEntry(Outcome.Built, "road osm:way:3 (residential)", "") };
            RoadsPlan plan = WaterCrossings.PlanBridges(new RoadsPlan(pieces), new Dictionary<string, int>(), catalogue, ground, water, report, null, 2000d);
            WaterCrossing crossing = plan.WaterCrossings.Single();
            Check(crossing.Built, "the bridge is planned: " + crossing.LeftOut + " / " + report[0].Outcome + " " + report[0].Reason);
            RoadSubmission[] raised = plan.Submissions.Where(s => s.Level > 0).ToArray();
            Check(raised.All(s => Math.Max(Math.Abs(s.Start.X), Math.Abs(s.End.X)) < 400), "only the stretch near the creek is raised: " + string.Join(" | ", raised.Select(s => s.ToString())));
            Check(Connected(plan.Submissions.Where(s => s.SourceId == "osm:way:1").ToArray(), "j1", "j2"), "the road is connected");
        }

        /// <summary>
        /// Mount Horeb's County Road JG at Moen Creek (in game, build 6c297312): the creek's upstream
        /// stretch, carved as a dry stream channel, runs on beside the road's east side from the crossing.
        /// The game draws a raised (not elevated) road into the layer its water treats as solid, over the
        /// road's width and 8 m either side, so the ramp beside the channel shut it and the creek ended at
        /// the bridge. Now the deck stays elevated until the ramps are clear of the channel.
        /// </summary>
        private static void AStreamChannelBesideTheRoadStaysOpen()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            // From the creek, a dry channel 14 m south of the road's centreline for 130 m, then away south.
            var dry = new IReadOnlyList<CoursePoint>[]
            {
                new[] { new CoursePoint(20, -14, double.NaN), new CoursePoint(150, -14, double.NaN), new CoursePoint(200, -200, double.NaN) }
            };
            (WaterPlan water, Func<double, double, double> ground) = Channel(20, WaterBodyKind.River, "Stream Mill Creek", dry);
            (RoadsPlan plan, List<ReportEntry> report) = CountyRoad(water, ground, catalogue);
            WaterCrossing crossing = plan.WaterCrossings.Single();
            Check(crossing.Built, "the bridge is planned: " + crossing.LeftOut);
            var blocked = WaterCrossings.BlockedChannels(plan, water, ground, catalogue);
            Check(blocked.Count == 0, "no raised, not elevated piece stands on or beside the water or the channel: "
                + string.Join(" | ", blocked.Select(b => b.Piece + " at " + b.At + (b.DryChannel ? " (channel)" : ""))));
            RoadSubmission[] county = plan.Submissions.Where(s => s.SourceId == "osm:way:1").ToArray();
            // Beside the channel (x 20-150) the road is elevated: 8 m up at both ends and the middle of its pieces.
            foreach (RoadSubmission s in county.Where(s => Math.Max(s.Start.X, s.End.X) > 20 && Math.Min(s.Start.X, s.End.X) < 150))
                Check(s.Level == 1 && s.StartElevationMetres >= 8 - 1e-6 && s.EndElevationMetres >= 8 - 1e-6,
                    "the road beside the channel is elevated: " + s);
            Check(Connected(county, "w", "e"), "the county road is connected: " + string.Join(" | ", county.Select(s => s.StartEndpoint + "-" + s.EndEndpoint)));
            Check(report.Single(e => e.Feature.Contains("County Road JG")).Reason.Contains("built as a bridge"), "the report says it is a bridge");
        }

        // Ticket-122: the stretches of a road RoadsFinish leaves out, after the bridge planning.
        private static (RoadsPlan Plan, List<ReportEntry> Report) Finished(RoadSubmission[] pieces, WaterPlan water, Func<double, double, double> ground, RoadCatalogue catalogue, TerrainPlan? terrain = null)
        {
            var report = pieces.Select(p => p.Feature).Distinct().Select(f => new ReportEntry(Outcome.Built, f, "")).ToList();
            RoadsPlan bridged = WaterCrossings.PlanBridges(new RoadsPlan(pieces), new Dictionary<string, int>(), catalogue, ground, water, report, null, 2000d);
            // RoadsFinish is internal to the Core: called as the Roads Layer calls it.
            var run = typeof(WaterCrossings).Assembly.GetType("WorldEngine.Core.Import.RoadsFinish")!.GetMethod("Run")!;
            var args = run.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray();
            args[0] = bridged; args[1] = catalogue; args[2] = water; args[3] = report; args[4] = ground; args[5] = 2000d;
            args[run.GetParameters().Single(p => p.Name == "crossings").Position] = bridged.WaterCrossings;
            var giveWay = terrain != null ? new ChannelGiveWay() : null;
            args[run.GetParameters().Single(p => p.Name == "giveWay").Position] = giveWay;
            RoadsPlan plan = (RoadsPlan)run.Invoke(null, args)!;
            giveWay?.Apply(water, terrain!);
            return (plan, report);
        }

        // The Channel fixture's ground as a terrain plan (5 m samples): 0 m in the channel, 2 m beside it.
        private static TerrainPlan ChannelTerrain(double halfWidth)
        {
            const int n = 401;
            const double scale = 100d, offset = -10d;
            var heights = new byte[n * n * 2];
            var terrain = new TerrainPlan(n, 5d, heights, scale, offset, "test");
            for (int row = 0; row < n; row++)
                for (int col = 0; col < n; col++)
                {
                    double x = col * 5d - 1000d;
                    double metres = Math.Abs(x) < halfWidth ? 0 : 2;
                    ushort q = (ushort)Math.Round((metres - offset) * ushort.MaxValue / scale);
                    int index = ((n - 1 - row) * n + col) * 2;
                    heights[index] = (byte)q;
                    heights[index + 1] = (byte)(q >> 8);
                }
            return terrain;
        }

        /// <summary>
        /// Ticket-122 (Monaco's Route de Laghet, Honolulu's Koali Road): a street running along a creek
        /// 8 m from its line lies inside the 40 m channel planned for it (wider than the stream, for the
        /// game's 7 m water cells), but never crosses it. The water gives way: the channel is narrowed
        /// beside the street so no planned water lies under it, and the ground under it is raised above the
        /// water's surface. The street stays whole, connected and on the ground; the creek's own report
        /// entry says its channel was narrowed.
        /// </summary>
        private static void AStreetAlongACreekInsideItsChannelIsKept()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (WaterPlan water, _) = Channel(20, WaterBodyKind.River, "Stream Mill Creek");
            TerrainPlan terrain = ChannelTerrain(20);
            RoadType street = Street(catalogue);
            const string road = "road osm:way:7 Creek Road (residential)";
            var pieces = new[]
            {
                Piece(street, road, "osm:way:7", "s", "j", 30, -300, 8, -150),
                Piece(street, road, "osm:way:7", "j", "k", 8, -150, 8, 150),
                Piece(street, road, "osm:way:7", "k", "n", 8, 150, 30, 300),
                Piece(street, "road osm:way:8 (residential)", "osm:way:8", "j", "e1", 8, -150, 300, -150),
                Piece(street, "road osm:way:9 (residential)", "osm:way:9", "k", "e2", 8, 150, 300, 150),
            };
            (RoadsPlan plan, List<ReportEntry> report) = Finished(pieces, water, terrain.HeightAt, catalogue, terrain);
            RoadSubmission[] creek = plan.Submissions.Where(s => s.SourceId == "osm:way:7").ToArray();
            Check(Connected(creek, "s", "n"), "the street along the creek is connected from end to end: " + string.Join(" | ", creek.Select(s => s.StartEndpoint + "-" + s.EndEndpoint)));
            Check(creek.All(s => s.Level == 0), "it stays on the ground (no viaduct along the creek)");
            // No planned water under the street's outline, and its ground 0.8 m above the creek's surface.
            double half = street.WidthMeters / 2, lowest = double.PositiveInfinity;
            bool wet = false;
            string where = "";
            foreach (RoadSubmission s in creek)
                for (int k = 0; k <= 64; k++)
                {
                    RoadPoint p = RoadPiecesTests.At(s, k / 64d);
                    foreach (double o in new[] { -half, 0, half })
                        if (water.IsWaterAt(p.X + o, p.Z) || !double.IsNaN(water.SeedSurfaceAt(p.X + o, p.Z))) { if (!wet) where = s.StartEndpoint + "-" + s.EndEndpoint + " at " + (p.X + o).ToString("0.0", CultureInfo.InvariantCulture) + "," + p.Z.ToString("0.0", CultureInfo.InvariantCulture); wet = true; }
                    if (Math.Abs(p.X - 8) < 1e-6) lowest = Math.Min(lowest, terrain.HeightAt(p.X, p.Z));
                }
            Check(!wet, "no planned water lies under the street's outline: " + where);
            Check(lowest >= 2 + 0.8 - 0.05, "the ground under the street is 0.8 m above the creek's surface: " + lowest.ToString("0.00", CultureInfo.InvariantCulture));
            Check(water.IsWaterAt(-10, 0) && water.IsWaterAt(-10, 140), "the creek still flows past on the other side of its line");
            ReportEntry entry = report.Single(e => e.Feature == road);
            Check(!entry.Reason.Contains("crosses water") && !entry.Reason.Contains("water over it"), "the street's report says nothing was left out or flooded: " + entry.Outcome + " " + entry.Reason);
            // The water side: the creek's report entry.
            var waterReport = new List<ReportEntry> { new ReportEntry(Outcome.Built, "Stream Mill Creek", "levelled channel, 0 water source(s)") };
            ChannelGiveWay.Report(water, waterReport);
            ReportEntry? narrowed = waterReport.SingleOrDefault(e => e.Feature == "Stream Mill Creek" && e.Reason.Contains("narrowed"));
            Check(narrowed != null && narrowed.Outcome == Outcome.Approximated && narrowed.Reason.Contains("the channel of the creek Mill Creek was narrowed beside the road") && narrowed.Reason.Contains("Creek Road"),
                "the water report says the creek's channel was narrowed beside the road: " + string.Join(" | ", waterReport.Select(e => e.Outcome + " " + e.Feature + ": " + e.Reason)));
        }

        /// <summary>
        /// Ticket-122: a lane that really crosses the creek, where no bridge fits, still has its stretch
        /// over the water left out with why (the last resort).
        /// </summary>
        private static void ARealCrossingWithoutABridgeIsStillLeftOut()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (WaterPlan water, _) = Channel(20, WaterBodyKind.River, "Stream Mill Creek");
            RoadType street = Street(catalogue);
            const string road = "road osm:way:9 Mill Lane (service)";
            TerrainPlan terrain = ChannelTerrain(20);
            (RoadsPlan plan, List<ReportEntry> report) = Finished(new[] { Piece(street, road, "osm:way:9", "a", "b", -60, 0, 60, 0) }, water, terrain.HeightAt, catalogue, terrain);
            Check(water.IsWaterAt(0, 0) && water.IsWaterAt(-15, 0), "the creek's channel is left whole where the lane crosses it");
            Check(ChannelGiveWay.Narrowed(water).Count == 0, "nothing was narrowed for a crossing");
            Check(!Connected(plan.Submissions.ToArray(), "a", "b"), "the lane has a gap over the creek: " + string.Join(" | ", plan.Submissions));
            ReportEntry entry = report.Single();
            Check(entry.Reason.Contains("crosses water and is not marked as a bridge") && entry.Reason.Contains("no bridge fits there"), "the report says why: " + entry.Reason);
        }

        private static void ARoadOverALakeIsLeftOutAsBefore()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (WaterPlan water, Func<double, double, double> ground) = Channel(20, WaterBodyKind.Lake, "Lake Mill Pond");
            (RoadsPlan plan, List<ReportEntry> report) = CountyRoad(water, ground, catalogue);
            WaterCrossing crossing = plan.WaterCrossings.Single();
            Check(crossing.Kind == WaterCrossingKind.Lake && !crossing.Bridged && crossing.NotBridged == WaterCrossings.LakeReason, "a lake stretch is not bridged: " + crossing.Kind + " " + crossing.NotBridged);
            Check(plan.Submissions.All(s => s.Level == 0 && s.UnmappedCrossing == null), "nothing is raised (RoadsFinish leaves the stretch out as before)");
            Check(report.All(e => e.Outcome == Outcome.Built), "the report is unchanged before RoadsFinish");
            Check(WaterCrossings.NotBridgedNote(plan.WaterCrossings, crossing.Feature)!.Contains("a lake"), "RoadsFinish's reason gets why: " + WaterCrossings.NotBridgedNote(plan.WaterCrossings, crossing.Feature));
        }

        private static void ATooLongStretchIsLeftOutAsBefore()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (WaterPlan water, Func<double, double, double> ground) = Channel(80, WaterBodyKind.River, "River Wide River");
            (RoadsPlan plan, _) = CountyRoad(water, ground, catalogue);
            WaterCrossing crossing = plan.WaterCrossings.Single();
            Check(crossing.Kind == WaterCrossingKind.River && crossing.LengthMetres > WaterCrossings.MaximumBridgeMetres && !crossing.Bridged
                && crossing.NotBridged!.Contains("longer than the 120 m"), "a 160 m stretch is not bridged: " + crossing.LengthMetres.ToString("0", CultureInfo.InvariantCulture) + " " + crossing.NotBridged);
            Check(plan.Submissions.All(s => s.Level == 0), "nothing is raised");
        }

        private static void ABridgeThatCannotClimbInTimeIsLeftOutWithWhy()
        {
            // A dead-end lane 120 m long over the creek: from each dead end (held at the ground) only
            // 40 m to the water, too short to climb 8.5 m even at the game's 20%.
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (WaterPlan water, Func<double, double, double> ground) = Channel(20, WaterBodyKind.River, "Stream Mill Creek");
            RoadType street = Street(catalogue);
            const string road = "road osm:way:9 Mill Lane (service)";
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, road, "") };
            RoadsPlan plan = WaterCrossings.PlanBridges(new RoadsPlan(new[] { Piece(street, road, "osm:way:9", "a", "b", -60, 0, 60, 0) }),
                new Dictionary<string, int>(), catalogue, ground, water, report, null, 2000d);
            WaterCrossing crossing = plan.WaterCrossings.Single();
            Check(!crossing.Bridged && !crossing.Built && crossing.LeftOut != null && crossing.LeftOut.Contains("dead end"),
                "the bridge planning could not fit it, so it is not planned as a bridge: " + crossing.LeftOut + " / " + string.Join(" | ", plan.Submissions));
            Check(plan.Submissions.Count == 1 && plan.Submissions[0].Level == 0 && plan.Submissions[0].UnmappedCrossing == null && plan.BridgesPlanned == 0,
                "the lane is exactly as before (RoadsFinish leaves the stretch out): " + string.Join(" | ", plan.Submissions));
            Check(report[0].Outcome == Outcome.Built && report[0].Reason.Length == 0, "the bridge planning's try leaves nothing in the report: " + report[0].Reason);
            string? note = WaterCrossings.NotBridgedNote(plan.WaterCrossings, road);
            Check(note != null && note.Contains("not planned as a bridge over the creek Mill Creek: no bridge fits there (the bridge was not built: its ramp could not come down"),
                "RoadsFinish's reason says why no bridge fits: " + note);
        }

        /// <summary>
        /// Mount Horeb at Everything (the in-game run of 05f22884 had 38 roads with a gap over a creek):
        /// the creek crossings become short bridges, County Road JG among them, and every road still ends
        /// built, approximated or skipped with a reason.
        /// </summary>
        private static async Task MountHoreb()
        {
            TestPlace place = TestPlaces.MountHoreb;
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return;
            (Counts before, _) = await Count(place, source, false);
            (Counts after, ImportResult result) = await Count(place, source, true);
            Console.WriteLine("  " + place.Name + " before: " + before);
            Console.WriteLine("  " + place.Name + " after:  " + after);
            // 20 before ticket-122; one of them ran along the creek inside its channel and is now kept whole.
            // 17 since ticket-123: Fryes Feeder, Deer Creek and Little Norway Creek end on land and are dry channels.
            Check(before.WaterGapRoads >= 15, "before, many roads have a gap over water: " + before.WaterGapRoads);
            // Most are bridged; a crossing whose ramps would stand beside water the deck cannot stay elevated
            // over (past a junction), or whose longer deck leaves a dead end no room to come down, keeps its gap.
            Check(after.WaterGapRoads <= before.WaterGapRoads / 2, "after, most are bridged: " + before.WaterGapRoads + " -> " + after.WaterGapRoads);
            Check(after.BlockedPieces == 0, "no new bridge's raised ramp stands on or beside the water or a stream channel: " + after.BlockedPieces);
            Check(after.BridgesBuilt >= before.WaterGapRoads / 2, "short bridges built: " + after.BridgesBuilt);
            Check(after.WaterEnds < before.WaterEnds, "fewer road ends at water cuts: " + before.WaterEnds + " -> " + after.WaterEnds);
            Check(after.Features == before.Features && after.Skipped <= before.Skipped, "every road is still accounted for, none newly skipped: " + before.Features + "/" + before.Skipped + " -> " + after.Features + "/" + after.Skipped);
            // County Road JG at the creek near game position (-1441, 650): the stretch of Moen Creek there reaches
            // no outlet (it ends on land or in a culvert), so since ticket-123 it is a dry channel (in game its
            // water would have filled the end and run over the road) and JG runs whole across it on the ground.
            RoadsPlan plan = result.Plan.Roads!;
            var crossing = new RoadPoint(-1441, 650);
            RoadSubmission? jg = plan.Submissions.Where(s => s.SourceId == "osm:way:6728210")
                .FirstOrDefault(s => Enumerable.Range(0, 65).Any(k => RoadsCleanupTests.Distance(RoadPiecesTests.At(s, k / 64d), crossing) < 3));
            Check(jg != null && !jg.StartEndpoint.StartsWith("water-cut", StringComparison.Ordinal) && !jg.EndEndpoint.StartsWith("water-cut", StringComparison.Ordinal)
                && !result.Plan.Water!.IsWaterAt(crossing.X, crossing.Z),
                "County Road JG runs unbroken across Moen Creek's dry channel near (-1441, 650): " + jg);
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(roads.Entries.Where(e => e.Reason.Contains("without a mapped bridge: built as a bridge")).All(e => e.Outcome == Outcome.Approximated || e.Outcome == Outcome.Forced),
                "bridged roads are reported approximated");
            PlaceSuites.Ran(TestPlaces.SuiteName(place), 0);
        }

        internal sealed class Counts
        {
            public int WaterGapRoads, BridgesBuilt, BridgesLeftOut, WaterEnds, OpenEnds, Features, Skipped, Submissions, BlockedCrossings, BlockedPieces, BlockedDry;
            public int[] ByKind = new int[5];
            public string Lengths = string.Empty, NotBridged = string.Empty;
            public override string ToString() =>
                "roads with a water gap " + WaterGapRoads + ", unmapped-crossing bridges built " + BridgesBuilt + ", left out by bridge planning " + BridgesLeftOut
                + ", bridges whose raised ramps block water or a channel " + BlockedCrossings + " (" + BlockedPieces + " pieces, " + BlockedDry + " at dry channels)"
                + ", road ends at water cuts " + WaterEnds + ", open road ends " + OpenEnds + ", report entries " + Features + " (" + Skipped + " skipped), pieces " + Submissions
                + "; crossings by water " + string.Join(", ", Enum.GetNames(typeof(WaterCrossingKind)).Select((k, i) => k + " " + ByKind[i])) + "; lengths " + Lengths
                + (NotBridged.Length > 0 ? "; not bridged: " + NotBridged : string.Empty);
        }

        private const string WaterReason = "crosses water and is not marked as a bridge";

        internal static async Task<(Counts, ImportResult)> Count(TestPlace place, ISourceData source, bool bridge)
        {
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts, Layer.OutsideConnections }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place))
            { RoadCatalogue = RoadsLayerTests.FixtureCatalogue(), DetailLevel = DetailLevel.Everything, BridgeUnmappedCrossings = bridge, RoadRetryPause = TimeSpan.Zero };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads!;
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            var c = new Counts
            {
                WaterGapRoads = roads.Entries.Count(e => e.Reason.Contains(WaterReason) || e.Reason.Contains("has no mapped bridge, and no bridge fits there")),
                BridgesBuilt = plan.WaterCrossings.Count(x => x.Built),
                BridgesLeftOut = plan.WaterCrossings.Count(x => !x.Built && x.LeftOut != null),
                Features = roads.Entries.Count,
                Skipped = roads.Entries.Count(e => e.Outcome == Outcome.Skipped),
                Submissions = plan.Submissions.Count
            };
            var blocked = WaterCrossings.BlockedChannels(plan, result.Plan.Water, result.Plan.Terrain == null ? null : new Func<double, double, double>(result.Plan.Terrain.HeightAt), request.RoadCatalogue!);
            c.BlockedPieces = blocked.Count;
            c.BlockedDry = blocked.Count(b => b.DryChannel);
            c.BlockedCrossings = blocked.Select(b => b.Crossing).Distinct().Count();
            var degree = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint }) degree[id] = (degree.TryGetValue(id, out int d) ? d : 0) + 1;
            c.OpenEnds = degree.Count(p => p.Value == 1);
            c.WaterEnds = degree.Count(p => p.Value == 1 && (p.Key.StartsWith("water-cut:", StringComparison.Ordinal) || p.Key.StartsWith("water-bridge:", StringComparison.Ordinal)));
            foreach (WaterCrossing x in plan.WaterCrossings) c.ByKind[(int)x.Kind]++;
            double[] edges = { 16, 30, 45, 60, 80, 120, double.PositiveInfinity };
            var buckets = new int[edges.Length];
            foreach (WaterCrossing x in plan.WaterCrossings) buckets[Array.FindIndex(edges, e => x.LengthMetres < e)]++;
            c.Lengths = string.Join(" ", buckets.Select((b, i) => (i == 0 ? "<16" : i == edges.Length - 1 ? ">=120" : edges[i - 1].ToString("0", CultureInfo.InvariantCulture) + "-" + edges[i].ToString("0", CultureInfo.InvariantCulture)) + ":" + b));
            c.NotBridged = string.Join(", ", plan.WaterCrossings.Where(x => x.NotBridged != null).GroupBy(x => x.Kind + " " + Shorten(x.NotBridged!)).OrderByDescending(g => g.Count()).Select(g => g.Key + " " + g.Count()));
            return (c, result);
        }

        private static string Shorten(string why) => why.StartsWith("longer than", StringComparison.Ordinal) ? "too long" : why.StartsWith("a lake", StringComparison.Ordinal) ? "lake" : why.StartsWith("the sea", StringComparison.Ordinal) ? "sea" : why.StartsWith("no bridge fits", StringComparison.Ordinal) ? "no bridge fits" : why;

        /// <summary>Console command "water-crossings [place ...]": before and after counts for the ticket report.</summary>
        public static async Task<int> Places(string[] names)
        {
            TestPlace[] all = { TestPlaces.MountHoreb, TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Monaco, TestPlaces.Yosemite, TestPlaces.Amsterdam, TestPlaces.Innsbruck };
            foreach (TestPlace place in all.Where(p => names.Length == 0 || names.Contains(p.Name)))
            {
                var source = new RecordedSourceData(TestPlaces.RecordingFolder(place));
                (Counts before, _) = await Count(place, source, false);
                (Counts after, ImportResult result) = await Count(place, source, true);
                Console.WriteLine(place.Name + " before: " + before);
                Console.WriteLine(place.Name + " after:  " + after);
                foreach (var b in WaterCrossings.BlockedChannels(result.Plan.Roads!, result.Plan.Water, new Func<double, double, double>(result.Plan.Terrain!.HeightAt), RoadsLayerTests.FixtureCatalogue()).Take(20))
                    Console.WriteLine("    blocked: " + b.Crossing.Feature + " over " + b.Crossing.Water + " at " + b.Crossing.At + ": " + b.Piece + " at " + b.At + (b.DryChannel ? " (dry channel)" : ""));
                foreach (WaterCrossing x in result.Plan.Roads!.WaterCrossings.Where(x => !x.Built && x.LeftOut != null).Take(6))
                    Console.WriteLine("    left out: " + x.Feature + " over " + x.Water + " at " + x.At + ": " + x.LeftOut);
                foreach (var e in result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.Where(e => e.Reason.Contains("no bridge fits there")).Take(3))
                    Console.WriteLine("    " + e.Outcome + " " + e.Feature + ": " + e.Reason);
            }
            return 0;
        }

        public static async Task<int> Near(double x, double z, double radius)
        {
            TestPlace place = TestPlaces.MountHoreb;
            var source = new RecordedSourceData(TestPlaces.RecordingFolder(place));
            foreach (bool bridge in new[] { false, true })
            {
                (_, ImportResult result) = await Count(place, source, bridge);
                RoadsPlan plan = result.Plan.Roads!;
                WaterPlan water = result.Plan.Water!;
                TerrainPlan terrain = result.Plan.Terrain!;
                Console.WriteLine("=== bridge " + bridge);
                var at = new RoadPoint(x, z);
                foreach (RoadSubmission s in plan.Submissions.Where(s => Enumerable.Range(0, 9).Any(i => RoadsCleanupTests.Distance(RoadPiecesTests.At(s, i / 8d), at) < radius)))
                    Console.WriteLine(s + " | " + s.Feature + " h " + s.StartHeightMetres.ToString("0.0") + "-" + s.EndHeightMetres.ToString("0.0") + " ground " + terrain.HeightAt(s.Start.X, s.Start.Z).ToString("0.0") + "-" + terrain.HeightAt(s.End.X, s.End.Z).ToString("0.0") + " ends " + s.StartEndpoint + " " + s.EndEndpoint + (s.UnmappedCrossing != null ? " UNMAPPED" : ""));
                if (bridge) continue;
                foreach (WaterBody b in water.Bodies.Where(b => b.Course.Any(c => Math.Abs(c.X - x) < radius && Math.Abs(c.Z - z) < radius)))
                    Console.WriteLine("body " + b.Kind + " " + b.Feature + ": " + string.Join(" ", b.Course.Where(c => Math.Abs(c.X - x) < radius && Math.Abs(c.Z - z) < radius).Select(c => "(" + c.X.ToString("0") + "," + c.Z.ToString("0") + " s" + c.SurfaceMetres.ToString("0.0") + " g" + terrain.HeightAt(c.X, c.Z).ToString("0.0") + ")")));
                foreach (WaterBody b in water.Bodies.Where(b => b.CheckPoints.Any(c => Math.Abs(c.X - x) < radius && Math.Abs(c.Z - z) < radius)))
                    Console.WriteLine("body with check points here: " + b.Kind + " " + b.Feature);
                for (double zz = z + radius; zz >= z - radius; zz -= 4)
                {
                    var line = new System.Text.StringBuilder();
                    for (double xx = x - radius; xx <= x + radius; xx += 4)
                    {
                        bool road = plan.Submissions.Any(s => Enumerable.Range(0, 41).Any(i => RoadsCleanupTests.Distance(RoadPiecesTests.At(s, i / 40d), new RoadPoint(xx, zz)) < 3));
                        line.Append(road ? '#' : water.IsWaterAt(xx, zz) ? '~' : water.SeedSurfaceAt(xx, zz) is double v && !double.IsNaN(v) ? ':' : ".,-=+*%@"[Math.Max(0, Math.Min(7, (int)((terrain.HeightAt(xx, zz) - terrain.HeightAt(x, z) + 4) / 1.5)))]);
                    }
                    Console.WriteLine(line);
                }
            }
            return 0;
        }

        private static bool Connected(RoadSubmission[] pieces, string from, string to)
        {
            var seen = new HashSet<string> { from };
            var queue = new Queue<string>(seen);
            while (queue.Count > 0)
            {
                string id = queue.Dequeue();
                foreach (RoadSubmission s in pieces)
                {
                    string? next = s.StartEndpoint == id ? s.EndEndpoint : s.EndEndpoint == id ? s.StartEndpoint : null;
                    if (next != null && seen.Add(next)) queue.Enqueue(next);
                }
            }
            return seen.Contains(to);
        }

        private static void Check(bool condition, string what)
        {
            _checks++;
            if (!condition) throw new Exception("Water crossings check failed: " + what);
        }
    }
}
