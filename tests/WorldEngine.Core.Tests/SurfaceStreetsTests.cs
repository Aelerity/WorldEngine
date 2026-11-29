using System;
using System.Linq;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using static WorldEngine.Core.Tests.RoadsCleanupTests;

namespace WorldEngine.Core.Tests
{
    internal static class SurfaceStreetsTests
    {
        public static async Task<int> Run()
        {
            await OneTypePerBlock();
            await FoldOpposingTurnChannels();
            await KeepWideCarriagewaysApart();
            await KeepForkWhenAnArmIsOneWay();
            await KeepTheOnlyConnector();
            Console.WriteLine("Surface street tests: PASS (11 checks)");
            return 11;
        }

        private static async Task OneTypePerBlock()
        {
            var osm = new SyntheticOsm()
                .Node(1, -160, 0).Node(2, -50, 0).Node(3, 0, 0).Node(4, 150, 0).Node(5, 0, 90)
                .Way(10, Street("Avenue", "2"), 1, 2).Way(11, Street("Avenue", "4"), 2, 3)
                .Way(12, Street("Avenue", "4"), 3, 4).Way(13, Street("Cross Street", "2"), 3, 5);
            var (plan, report) = await Plan(osm);
            Check(plan != null, "the avenue was planned");
            var avenue = plan!.Submissions.Where(p => p.Name == "Avenue").ToArray();
            Check(avenue.Length == 2 && avenue.Select(p => p.PrefabId).Distinct().Count() == 2,
                "one type per block, with a lane change at Cross Street: " + string.Join(", ", avenue.Select(p => p.ToString())));
            var cross = plan.Submissions.Single(p => p.Name == "Cross Street");
            Check(avenue.All(p => p.StartEndpoint == cross.StartEndpoint || p.EndEndpoint == cross.StartEndpoint),
                "the mapped junction is still connected");
            Check(report.Entries.Any(e => e.Feature.Contains("osm:way:11 ") && e.Outcome == Outcome.Approximated && e.Reason.Contains("street block")),
                "the source way simplified into its block has an outcome");
        }

        private static async Task FoldOpposingTurnChannels()
        {
            var osm = new SyntheticOsm()
                .Node(1, -120, 0).Node(2, -38, 0).Node(3, 0, 0).Node(4, 120, 0).Node(5, 0, 35).Node(6, 0, 130)
                .Way(10, Street("Boulevard", "4"), 1, 2, 3, 4)
                .Way(11, Street("Side Street", "2"), 5, 6)
                .Way(12, Street("Side Street", "1", true), 5, 2)
                .Way(13, Street("Side Street", "1", true), 3, 5);
            var (plan, report) = await Plan(osm);
            RoadSubmission[] side = plan!.Submissions.Where(p => p.Name == "Side Street").ToArray();
            var meeting = plan.Submissions.Where(p => p.Name == "Boulevard").SelectMany(p => new[] { p.StartEndpoint, p.EndEndpoint }).ToHashSet();
            Check(side.SelectMany(p => new[] { (p.StartEndpoint, p.Start), (p.EndEndpoint, p.End) }).Where(p => meeting.Contains(p.Item1))
                .Select(p => p.Item2).Distinct().Single().Equals(osm.At(0, 0)), "the straight approach meets the boulevard at the mapped T");
            Check(report.Entries.Any(e => e.Feature.Contains("osm:way:12 ") && e.Outcome == Outcome.Approximated && e.Reason.Contains("turn channel")),
                "the folded turn channel is reported");
        }

        private static async Task KeepWideCarriagewaysApart()
        {
            var osm = new SyntheticOsm()
                .Node(1, -150, 12).Node(2, 150, 12).Node(3, 150, -12).Node(4, -150, -12)
                .Way(21, Street("Avenue", "2", true), 1, 2).Way(22, Street("Avenue", "2", true), 3, 4);
            var (plan, _) = await Plan(osm);
            Check(plan != null && plan.DividedRoadsMerged == 0, "the 24 m pair cannot be merged within the movement cap");
            Check(plan!.Submissions.Where(p => p.Name == "Avenue").SelectMany(p => new[] { p.Start, p.End })
                .All(p => Math.Abs(p.Z - osm.At(0, 12).Z) < 0.1 || Math.Abs(p.Z - osm.At(0, -12).Z) < 0.1),
                "both carriageways stay at their mapped positions");
        }

        private static async Task KeepForkWhenAnArmIsOneWay()
        {
            var osm = new SyntheticOsm()
                .Node(1, -120, 0).Node(2, -38, 0).Node(3, 0, 0).Node(4, 120, 0).Node(5, 0, 35).Node(6, 0, 130)
                .Way(10, Street("Boulevard", "2"), 2, 3, 4)
                .Way(14, Street("Boulevard", "1", true), 2, 1)
                .Way(11, Street("Side Street", "2"), 5, 6)
                .Way(12, Street("Side Street", "1", true), 5, 2)
                .Way(13, Street("Side Street", "1", true), 3, 5);
            var (_, report) = await Plan(osm);
            Check(report.Entries.Where(e => e.Feature.Contains("Side Street")).All(e => !e.Reason.Contains("simplified to one two-way connection")
                && !e.Reason.Contains("simplified into the approach's two-way connection")),
                "an asymmetric junction keeps the two mapped turns");
        }

        private static async Task KeepTheOnlyConnector()
        {
            var osm = new SyntheticOsm()
                .Node(1, -130, 6).Node(2, 0, 6).Node(3, 130, 6)
                .Node(4, 130, -6).Node(5, -130, -6)
                .Node(6, 4, -7).Node(7, 4, -85).Node(8, 80, -55)
                .Way(10, Street("Avenue", "1", true), 1, 2, 3)
                .Way(11, Street("Avenue", "1", true), 4, 5)
                .Way(12, "service", 2, 6)
                .Way(13, Street("First Street", "2"), 6, 7)
                .Way(14, Street("Second Street", "2"), 6, 8);
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Everything, Layer.Roads);
            RoadsPlan? plan = result.Plan.Roads;
            Check(plan != null && plan.DividedRoadsMerged == 0, "centring would discard the only connector, so the avenue stays divided");
            var avenue = plan!.Submissions.Where(p => p.Name == "Avenue").SelectMany(p => new[] { p.StartEndpoint, p.EndEndpoint }).ToHashSet();
            Check(plan.Submissions.Where(p => p.Name == "First Street").Any(p => avenue.Contains(p.StartEndpoint) || avenue.Contains(p.EndEndpoint)),
                "the short connector still gives First Street access to the avenue");
        }

        private static (string, string)[] Street(string name, string lanes, bool oneWay = false) =>
            new[] { ("highway", "residential"), ("name", name), ("lanes", lanes), ("oneway", oneWay ? "yes" : "no") };

        private static async Task<(RoadsPlan? Plan, LayerReport Report)> Plan(SyntheticOsm osm)
        {
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Streets, Layer.Roads);
            return (result.Plan.Roads, result.Report.Layers.Single(l => l.Layer == Layer.Roads));
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
    }
}
