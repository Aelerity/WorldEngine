using System;
using System.Linq;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using static WorldEngine.Core.Tests.RoadsCleanupTests;

namespace WorldEngine.Core.Tests
{
    internal static class HighwaysTests
    {
        private static readonly (string, string)[] Motorway = { ("highway", "motorway"), ("lanes", "2") };
        private static readonly (string, string)[] Ramp = { ("highway", "motorway_link"), ("oneway", "yes"), ("lanes", "1") };

        internal static async Task<int> Run()
        {
            await ACloseDividedTrunkStaysOneWayInEachDirection();
            await ASurfaceTrunkKeepsBothCrossStreetJunctions();
            await AdjacentExitsAreSpacedOnTheSameCarriageway();
            await AShallowRampLeavesWhenItsOutlineParts();
            await AHighwayWayIsReportedWhenItsLanesCannotFit();
            Console.WriteLine("Highway tests: PASS");
            return 5;
        }

        private static async Task ACloseDividedTrunkStaysOneWayInEachDirection()
        {
            var trunk = new[] { ("highway", "trunk"), ("oneway", "yes"), ("name", "Test Trunk"), ("lanes", "2"), ("expressway", "yes") };
            var osm = new SyntheticOsm().Node(1, -300, 5).Node(2, 300, 5).Node(3, 300, -5).Node(4, -300, -5)
                .Way(10, trunk, 1, 2).Way(20, trunk, 3, 4);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.DividedRoadsMerged == 0, "the two trunk carriageways were kept: " + Describe(report));
            Check(plan!.Submissions.Select(s => s.SourceId).Distinct().Count() == 2
                && plan.Submissions.All(s => s.PrefabId.Contains("Oneway")), "both directions keep their one-way pieces");
        }

        private static async Task ASurfaceTrunkKeepsBothCrossStreetJunctions()
        {
            var trunk = new[] { ("highway", "trunk"), ("oneway", "yes"), ("name", "Test Boulevard"), ("lanes", "2") };
            var osm = new SyntheticOsm().Node(1, -300, 24).Node(2, 0, 24, ("highway", "traffic_signals")).Node(3, 300, 24)
                .Node(4, 300, -24).Node(5, 0, -24, ("highway", "traffic_signals")).Node(6, -300, -24)
                .Node(7, 0, -120).Node(8, 0, 120)
                .Way(10, trunk, 1, 2, 3).Way(20, trunk, 4, 5, 6).Way(30, "secondary", 7, 5, 2, 8);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, Describe(report));
            var crossing = plan!.Submissions.Where(s => s.SourceId == "osm:way:30").ToArray();
            var ends = crossing.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).ToLookup(e => e);
            var joined = plan.Submissions.Where(s => s.Name == "Test Boulevard")
                .SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Distinct().Where(id => ends[id].Count() == 2).ToArray();
            Check(joined.Length == 2 && crossing.Any(s => joined.Contains(s.StartEndpoint) && joined.Contains(s.EndEndpoint)),
                "the cross street runs between real junctions with both carriageways");
        }

        private static async Task AdjacentExitsAreSpacedOnTheSameCarriageway()
        {
            var osm = new SyntheticOsm().Node(1, -130, 0).Node(2, 0, 0).Node(3, 8, 0).Node(4, 130, 0)
                .Node(5, 0, 90).Node(6, 8, -90)
                .Way(10, Motorway, 1, 2, 3, 4).Way(20, Ramp, 2, 5).Way(30, Ramp, 3, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, Describe(report));
            RoadSubmission first = RampAt(plan!, 20), second = RampAt(plan!, 30);
            Check(first.Start.X < second.Start.X && Math.Abs(first.Start.Z - second.Start.Z) < 0.01, "the exits stay on the carriageway in source order");
            RoadSubmission? between = plan!.Submissions.FirstOrDefault(s => s.SourceId == "osm:way:10"
                && s.StartEndpoint == first.StartEndpoint && s.EndEndpoint == second.StartEndpoint);
            Check(between != null && RoadsFinish.LengthOf(between) >= between.MinimumLengthMetres, "the prefab has enough room between the joins");
            Check(report.Entries.Any(e => e.Reason.Contains("to leave room between ramp joins")), "the ramp join movements are reported");
        }

        private static async Task AShallowRampLeavesWhenItsOutlineParts()
        {
            var osm = new SyntheticOsm().Node(1, -140, 0).Node(2, 0, 0).Node(3, 175, 0)
                .Node(4, 30, 2).Node(5, 53, 7).Node(6, 71, 14).Node(7, 120, 55)
                .Way(10, Motorway, 1, 2, 3).Way(20, Ramp, 2, 4, 5, 6, 7);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, Describe(report));
            RoadSubmission ramp = RampAt(plan!, 20);
            Check(ramp.Start.X > osm.At(0, 0).X + 15 && Math.Abs(ramp.Start.Z - osm.At(0, 0).Z) < 0.01, "the exit slides along its own carriageway");
            Check(plan!.Submissions.Where(p => p.SourceId == "osm:way:10").Sum(main => StreetScores.ParallelOverlapMetres(ramp, main, 8, 12)) < 2,
                "the reshaped ramp leaves the highway across the edge of its outline");
            Check(report.Entries.Any(e => e.Reason.Contains("parallel stem was trimmed")), "the ramp trim is reported");
        }

        private static RoadSubmission RampAt(RoadsPlan plan, int id) =>
            plan.Submissions.First(s => s.SourceId == $"osm:way:{id}" &&
                plan.Submissions.Any(main => main.SourceId == "osm:way:10" && main.EndEndpoint == s.StartEndpoint));

        private static async Task AHighwayWayIsReportedWhenItsLanesCannotFit()
        {
            var osm = new SyntheticOsm().Node(1, 0, 0).Node(2, 150, 0)
                .Way(10, new[] { ("highway", "motorway"), ("lanes", "7") }, 1, 2);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            var widest = RoadsLayerTests.FixtureCatalogue().Types.Where(t => t.Highway && t.OneWay && t.ForwardLanes == 5)
                .Select(t => t.PrefabId).ToHashSet();
            Check(plan != null && plan.Submissions.Count > 0 && plan.Submissions.All(s => widest.Contains(s.PrefabId)),
                "the way stays connected with the widest stock prefab: " + Describe(report));
            Check(report.Entries.Any(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("uses 5 of the 7 mapped lanes")),
                "the lane shortfall is reported as an approximation");
        }

        private static string Describe(LayerReport report) => string.Join("; ", report.Entries.Select(e => e.Feature + " " + e.Reason));

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Highways: " + message);
        }
    }
}
