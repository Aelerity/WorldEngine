using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Road upgrades (ticket #74) through two seams: the OpenStreetMap tag table
    /// (<see cref="RoadUpgradeTable"/>) and the plan seam (the Road upgrades Layer of
    /// <see cref="ImportPlanner"/>) on the recorded test places.
    /// </summary>
    internal static class RoadUpgradesTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            Check(Array.IndexOf(ImportPlan.ApplyOrder.ToArray(), Layer.Paths) < Array.IndexOf(ImportPlan.ApplyOrder.ToArray(), Layer.RoadUpgrades),
                "road upgrades apply to the live edges after Paths can split them");
            checks++;
            checks += TagsChooseBikeLanesPerSide();
            checks += TagsChooseWideSidewalksLightsAndNotVanilla();
            checks += CatalogueRecordsWhichUpgradesEachRoadTypeTakes();
            checks += BuiltEdgesFindTheirUpgradesTurnedToTheirDirection();
            checks += UpgradesTheGameDoesNotHoldAreApproximated();
            checks += StreetTreesGoWhereTreesAreMappedAlongTheKerb();
            checks += await Davis();
            foreach (TestPlace place in new[] { TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam }) checks += await Place(place);
            Console.WriteLine("Road upgrades tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static Task<ImportResult> Plan(TestPlace place, ISourceData recorded) =>
            ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.RoadUpgrades }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue()
            }, recorded, null, CancellationToken.None);

        // In-game checks named in ticket #74: 5th Street has bike lanes on both sides; Russell and
        // Covell Boulevards are divided roads and get medians.
        private static async Task<int> Davis()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await Plan(place, recorded);
            RoadUpgradesPlan plan = result.Plan.RoadUpgrades ?? throw new Exception("Davis road upgrades were not planned: " + string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries).Select(e => e.Reason)));
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.RoadUpgrades);
            Print(place, plan, layer);
            int checks = 0;
            PlannedRoadUpgrade[] fifth = Named(plan, "5th Street");
            Check(fifth.Any(p => (p.Left & p.Right & RoadUpgrades.BikeLane) != 0), "5th Street has bike lanes on both sides: " + string.Join("; ", fifth.Select(p => p.ToString())));
            checks++;
            // A divided road is either merged into one two-way road with the game's median upgrade, or
            // (carriageways too far apart to merge) kept as two one-way roads with the real median
            // ground between them; either way it has a median in the game.
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var oneWayTypes = new HashSet<string>(catalogue.Types.Where(t => t.OneWay).Select(t => t.PrefabId), StringComparer.Ordinal);
            foreach (string boulevard in new[] { "Russell Boulevard", "West Covell Boulevard", "East Covell Boulevard" })
            {
                PlannedRoadUpgrade[] pieces = Named(plan, boulevard);
                int carriageways = result.Plan.Roads!.Submissions.Count(s => s.Name == boulevard && oneWayTypes.Contains(s.PrefabId));
                bool medianUpgrade = pieces.Any(p => (p.Whole & (RoadUpgrades.GrassMedian | RoadUpgrades.TreeMedian)) != 0);
                Console.WriteLine("    " + boulevard + ": " + pieces.Count(p => (p.Whole & (RoadUpgrades.GrassMedian | RoadUpgrades.TreeMedian)) != 0)
                    + " merged pieces with a median upgrade, " + carriageways + " one-way carriageway pieces");
                Check(medianUpgrade || carriageways >= 2, boulevard + " has a median in the game: " + string.Join("; ", pieces.Select(p => p.ToString())));
                checks++;
            }
            Check(plan.Pieces.Where(p => (p.Whole & (RoadUpgrades.GrassMedian | RoadUpgrades.TreeMedian)) != 0)
                .All(p => !oneWayTypes.Contains(p.Piece.PrefabId)), "medians go only on two-way roads that were merged from two carriageways");
            checks++;
            Check(plan.Pieces.Any(p => ((p.Left | p.Right) & RoadUpgrades.Trees) != 0), "some Davis streets get street trees from the trees mapped along their kerbs");
            Check(layer.Notes.Any(n => n.StartsWith("Road upgrades: bike lane ", StringComparison.Ordinal)), "a note counts the roads per upgrade: " + string.Join(" | ", layer.Notes));
            var upgraded = new HashSet<string>(plan.Pieces.Select(p => p.Piece.Feature), StringComparer.Ordinal);
            Check(upgraded.All(f => layer.Entries.Count(e => e.Feature == f) == 1), "every upgraded road has one report entry with its upgrades");
            checks += 3;
            ImportResult again = await Plan(place, recorded);
            Check(again.Plan.RoadUpgrades!.Pieces.Select(p => p.ToString()).SequenceEqual(plan.Pieces.Select(p => p.ToString())), "planning Davis twice gives the same upgrades");
            return checks + 1;
        }

        // Main Street runs west to east from (0,0) to (300,0) with a bike lane on its north (left) side.
        private static int BuiltEdgesFindTheirUpgradesTurnedToTheirDirection()
        {
            RoadSubmission main = new RoadSubmission("road osm:way:1 Main Street", "osm:way:1", "1a", "prefab", "W", "E",
                new RoadPoint(0, 0), new RoadPoint(100, 0), new RoadPoint(200, 0), new RoadPoint(300, 0), "Main Street");
            var plan = new RoadUpgradesPlan(new[] { new PlannedRoadUpgrade(main, RoadUpgrades.BikeLane, RoadUpgrades.Trees, RoadUpgrades.Lighting, new[] { "test" }) });
            EdgeRoadUpgrade? along = plan.ForEdge(Line(0, 150));
            Check(along != null && !along.Reversed && along.Left == RoadUpgrades.BikeLane && along.Right == RoadUpgrades.Trees && along.Whole == RoadUpgrades.Lighting,
                "an edge built along the piece takes its sides as planned");
            EdgeRoadUpgrade? back = plan.ForEdge(Line(300, 150));
            Check(back != null && back.Reversed && back.Left == RoadUpgrades.Trees && back.Right == RoadUpgrades.BikeLane, "an edge built the other way round takes the sides swapped");
            Check(plan.ForEdge(new[] { new RoadPoint(0, 50), new RoadPoint(100, 50) }) == null, "an edge away from every upgraded piece has no upgrades");
            Check(plan.ForEdge(Line(250, 400)) == null, "an edge only partly along the piece (less than half) has no upgrades");
            return 4;
        }

        // Main Street runs west to east (0,0)-(300,0), 12 m wide: its left kerb is at z = +6, its right at z = -6.
        private static int StreetTreesGoWhereTreesAreMappedAlongTheKerb()
        {
            RoadSubmission main = new RoadSubmission("road osm:way:1 Main Street", "osm:way:1", "1a", "prefab", "W", "E",
                new RoadPoint(0, 0), new RoadPoint(100, 0), new RoadPoint(200, 0), new RoadPoint(300, 0), "Main Street");
            RoadPoint[] northRow = Enumerable.Range(0, 26).Select(i => new RoadPoint(i * 12d, 8)).ToArray();
            var north = new StreetTrees(northRow, Array.Empty<IReadOnlyList<RoadPoint>>());
            Check(north.AlongKerb(main, -6) && !north.AlongKerb(main, 6), "trees mapped every 12 m along the north kerb: street trees on the left side only");
            var one = new StreetTrees(new[] { new RoadPoint(150, 8) }, Array.Empty<IReadOnlyList<RoadPoint>>());
            Check(!one.AlongKerb(main, -6), "one mapped tree is no row of street trees");
            var half = new StreetTrees(northRow.Where(p => p.X < 100), Array.Empty<IReadOnlyList<RoadPoint>>());
            Check(!half.AlongKerb(main, -6), "trees along only a third of the kerb: no street trees on the piece");
            var row = new StreetTrees(Array.Empty<RoadPoint>(), new[] { (IReadOnlyList<RoadPoint>)new[] { new RoadPoint(-10, -9), new RoadPoint(310, -9) } });
            Check(row.AlongKerb(main, 6) && !row.AlongKerb(main, -6), "a tree row mapped along the south kerb: street trees on the right side");
            var far = new StreetTrees(northRow.Select(p => new RoadPoint(p.X, 30)), Array.Empty<IReadOnlyList<RoadPoint>>());
            Check(!far.AlongKerb(main, -6), "trees 24 m beyond the kerb (in gardens) are no street trees");
            var median = new StreetTrees(northRow.Select(p => new RoadPoint(p.X, 0)), Array.Empty<IReadOnlyList<RoadPoint>>());
            Check(median.AlongMedian(main, 12) && !north.AlongMedian(main, 12), "trees mapped down the middle of a 24 m road are a tree median; kerb trees are not");
            return 6;
        }

        private static RoadPoint[] Line(double fromX, double toX)
        {
            int n = (int)Math.Ceiling(Math.Abs(toX - fromX) / 4d);
            return Enumerable.Range(0, n + 1).Select(i => new RoadPoint(fromX + (toX - fromX) * i / n, 0)).ToArray();
        }

        private static int UpgradesTheGameDoesNotHoldAreApproximated()
        {
            RoadSubmission a = new RoadSubmission("road osm:way:1 Main Street", "osm:way:1", "1a", "prefab", "W", "E", new RoadPoint(0, 0), new RoadPoint(1, 0), new RoadPoint(2, 0), new RoadPoint(3, 0), "Main Street");
            RoadSubmission b = new RoadSubmission("road osm:way:2 Oak Street", "osm:way:2", "2a", "prefab", "S", "N", new RoadPoint(0, 0), new RoadPoint(0, 1), new RoadPoint(0, 2), new RoadPoint(0, 3), "Oak Street");
            var pa = new PlannedRoadUpgrade(a, RoadUpgrades.BikeLane, RoadUpgrades.BikeLane, 0, new[] { "cycleway=lane" });
            var pb = new PlannedRoadUpgrade(b, RoadUpgrades.Trees, 0, 0, new[] { "tree cover" });
            var plan = new RoadUpgradesPlan(new[] { pa, pb });
            var report = new ImportReport(new[] { new LayerReport(Layer.RoadUpgrades, new[] { new ReportEntry(Outcome.Built, a.Feature, "bike lane both sides"), new ReportEntry(Outcome.Built, b.Feature, "street trees left") }) });
            LayerReport after = report.WithRoadUpgradesApplied(plan, new Dictionary<PlannedRoadUpgrade, string> { { pb, "the game holds no street trees on the left" } }).Layers.Single();
            Check(after.Entries.Single(e => e.Feature == b.Feature).Outcome == Outcome.Approximated && after.Entries.Single(e => e.Feature == b.Feature).Reason.Contains("holds no street trees"),
                "a road whose upgrade the game did not hold is approximated with the reason");
            Check(after.Entries.Single(e => e.Feature == a.Feature).Outcome == Outcome.Built, "the other roads stay built");
            Check(after.Notes.Any(n => n.StartsWith("1 of 2 upgraded road pieces", StringComparison.Ordinal)), "a note counts the pieces that do not hold their upgrades: " + string.Join("; ", after.Notes));
            return 3;
        }

        // The other recorded places: every planned road whose own way maps a cycle lane gets a bike lane.
        private static async Task<int> Place(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await Plan(place, recorded);
            RoadUpgradesPlan plan = result.Plan.RoadUpgrades ?? throw new Exception(place.Name + " road upgrades were not planned");
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.RoadUpgrades);
            Console.WriteLine("  " + place.Name + " road upgrades: " + string.Join(" | ", layer.Notes));
            var upgraded = new HashSet<string>(plan.Pieces.Select(p => p.Piece.Feature), StringComparer.Ordinal);
            Check(upgraded.Count > 0 && upgraded.All(f => layer.Entries.Count(e => e.Feature == f) == 1), place.Name + ": every upgraded road has one report entry");
            Check(plan.Pieces.Any(p => ((p.Left | p.Right) & RoadUpgrades.BikeLane) != 0), place.Name + " has roads with bike lanes");
            return 2;
        }

        private static PlannedRoadUpgrade[] Named(RoadUpgradesPlan plan, string name) => plan.Pieces.Where(p => p.Piece.Name == name).ToArray();

        private static void Print(TestPlace place, RoadUpgradesPlan plan, LayerReport layer)
        {
            Console.WriteLine("  " + place.Name + " road upgrades: " + string.Join(" | ", layer.Notes));
            foreach (ReportEntry e in layer.Entries.Where(e => e.Outcome == Outcome.Approximated && e.Count > 1)) Console.WriteLine("    approximated " + e.Count + " " + e.Feature + ": " + e.Reason);
            foreach (string name in new[] { "5th Street", "Russell Boulevard", "West Covell Boulevard", "East Covell Boulevard" })
                foreach (PlannedRoadUpgrade p in Named(plan, name).Take(3)) Console.WriteLine("    " + name + " " + p.Piece.Start + ": " + p.Describe() + " [" + string.Join("; ", p.Why) + "]");
        }

        // Sides are relative to the way's drawing direction, as OpenStreetMap's left and right are.
        private static int TagsChooseBikeLanesPerSide()
        {
            Check(Side(Choose("cycleway", "lane")) == (RoadUpgrades.BikeLane, RoadUpgrades.BikeLane), "cycleway=lane on a two-way street: bike lanes on both sides");
            Check(Side(Choose("cycleway:both", "track")) == (RoadUpgrades.BikeLane, RoadUpgrades.BikeLane), "cycleway:both=track: bike lanes on both sides");
            Check(Side(Choose("cycleway:right", "lane")) == (RoadUpgrades.None, RoadUpgrades.BikeLane), "cycleway:right=lane: the right side only");
            Check(Side(Choose("cycleway:left", "track", "cycleway:right", "no")) == (RoadUpgrades.BikeLane, RoadUpgrades.None), "cycleway:left=track: the left side only");
            Check(Side(Choose("cycleway", "shared_lane")) == (RoadUpgrades.None, RoadUpgrades.None), "a shared lane (sharrows) is no bike lane");
            Check(Side(Choose("oneway", "yes", "cycleway", "lane")) == (RoadUpgrades.None, RoadUpgrades.BikeLane), "a one-way street's cycleway=lane runs with the traffic, on its right");
            Check(Side(Choose("oneway", "-1", "cycleway", "lane")) == (RoadUpgrades.BikeLane, RoadUpgrades.None), "against the drawing direction (oneway=-1) the traffic's right is the way's left");
            Check(Side(Choose("oneway", "yes", "cycleway", "opposite_lane")) == (RoadUpgrades.BikeLane, RoadUpgrades.None), "a contraflow lane (opposite_lane) is on the traffic's left");
            Check(Side(Choose("cycleway:both", "lane", "cycleway:left", "no")) == (RoadUpgrades.None, RoadUpgrades.BikeLane), "a side tag overrides cycleway:both");
            return 9;
        }

        private static int TagsChooseWideSidewalksLightsAndNotVanilla()
        {
            Check(Side(Choose("sidewalk", "both", "sidewalk:both:width", "3.5")) == (RoadUpgrades.WideSidewalk, RoadUpgrades.WideSidewalk), "a 3.5 m sidewalk on both sides: wide sidewalks");
            Check(Side(Choose("sidewalk", "right", "sidewalk:width", "4 m")) == (RoadUpgrades.None, RoadUpgrades.WideSidewalk), "a wide sidewalk only where a sidewalk is mapped");
            Check(Side(Choose("sidewalk", "both", "sidewalk:width", "1.8")) == (RoadUpgrades.None, RoadUpgrades.None), "an ordinary 1.8 m sidewalk is not widened");
            Check(Choose("lit", "yes").Whole == RoadUpgrades.Lighting && Choose("lit", "no").Whole == RoadUpgrades.None, "lit=yes asks for street lighting, lit=no does not");
            RoadUpgradeChoice none = Choose("sidewalk", "no", "lit", "no", "parking:both", "no_stopping");
            Check(none.NotVanilla.SequenceEqual(new[] { "no sidewalk", "no street lights", "no kerbside parking" }),
                "a missing sidewalk, missing lights and a parking ban have no vanilla upgrade and are named: " + string.Join(", ", none.NotVanilla));
            return 5;
        }

        private static int CatalogueRecordsWhichUpgradesEachRoadTypeTakes()
        {
            RoadCatalogue fixture = RoadsLayerTests.FixtureCatalogue();
            Check(fixture.Types.All(t => t.Upgrades == null), "the fixture export predates the upgrade masks: every type's upgrades are unknown");
            var typed = new RoadType("RoadPrefab:Test Road", 24, 2, 2, false, false, true, false, 0, 0, 0, 0, 0, upgrades: RoadUpgrades.BikeLane | RoadUpgrades.TreeMedian);
            var bare = new RoadType("RoadPrefab:Bare Road", 8, 1, 1, false, false, true, false, 0, 0, 0, 0, 0, upgrades: RoadUpgrades.None);
            RoadCatalogue parsed = RoadCatalogue.Parse(new RoadCatalogue("test", new[] { typed, bare }).ToText());
            Check(parsed.Types.Single(t => t.PrefabId == typed.PrefabId).Upgrades == (RoadUpgrades.BikeLane | RoadUpgrades.TreeMedian)
                && parsed.Types.Single(t => t.PrefabId == bare.PrefabId).Upgrades == RoadUpgrades.None, "the upgrades a road type takes survive the catalogue file");
            Check(RoadCatalogue.Parse(new RoadCatalogue("test", new[] { typed }).ToText()).ToText().Contains("\tupgrades=bikeLane,treeMedian"), "the catalogue lists them by name");
            return 3;
        }

        private static RoadUpgradeChoice Choose(params string[] tags)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal) { { "highway", "residential" } };
            for (int i = 0; i + 1 < tags.Length; i += 2) d[tags[i]] = tags[i + 1];
            return RoadUpgradeTable.Choose(d);
        }

        private static (RoadUpgrades Left, RoadUpgrades Right) Side(RoadUpgradeChoice c) => (c.Left, c.Right);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
