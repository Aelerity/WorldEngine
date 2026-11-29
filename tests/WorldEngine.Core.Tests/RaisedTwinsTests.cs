using System;
using System.Linq;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using static WorldEngine.Core.Tests.RoadsCleanupTests;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #84: San Francisco's Central Freeway runs as two raised 3-lane carriageways whose
    /// centrelines are 10-11 m apart, while a 3-lane one-way highway is 16 m wide. Built as they were,
    /// the two decks overlapped and the game refused them as invalid shapes and for clearance (2141335f:
    /// 62 of the 105 road pieces flagged within 400 m of the interchange). Of raised highway pieces
    /// overlapping their opposite carriageway by 4-6 m the game flagged 82%, by 2-4 m 53%, by 0-2 m 23%.
    /// </summary>
    internal static class RaisedTwinsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await RaisedCarriagewaysKeepTheirLaneBudget(10.6);
            checks += await RaisedCarriagewaysKeepTheirLaneBudget(9.3);
            Console.WriteLine("Raised twins tests: PASS (" + checks + " checks)");
            return checks;
        }

        // Two raised 3-lane carriageways of "Test Freeway" run 600 m side by side, gap metres apart; their
        // ground approaches spread 120 m apart. At 10.6 m a one-lane reduction fits, while
        // at 9.3 m the carriageways retain three lanes because two lanes would still overlap.
        private static async Task<int> RaisedCarriagewaysKeepTheirLaneBudget(double gap)
        {
            (string, string)[] Deck() => new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "3"), ("name", "Test Freeway"), ("bridge", "yes"), ("layer", "1") };
            (string, string)[] Road() => new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "3"), ("name", "Test Freeway") };
            double h = gap / 2;
            var osm = new SyntheticOsm()
                .Node(1, -900, 60).Node(2, -300, h).Node(3, 300, h).Node(4, 900, 60)
                .Node(5, 900, -60).Node(6, 300, -h).Node(7, -300, -h).Node(8, -900, -60)
                .Way(10, Road(), 1, 2).Way(11, Deck(), 2, 3).Way(12, Road(), 3, 4)
                .Way(20, Road(), 5, 6).Way(21, Deck(), 6, 7).Way(22, Road(), 7, 8);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");
            var decks = plan!.Submissions.Where(s => s.Level > 0 && s.SourceId is "osm:way:11" or "osm:way:21").ToArray();
            int lanes = gap > 10 ? 2 : 3;
            Check(decks.Select(s => s.SourceId).Distinct().Count() == 2
                && decks.All(s => s.PrefabId == $"RoadPrefab:Highway Oneway - {lanes} lanes"), "both decks keep the expected lane count");
            ReportEntry deck = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:11 ", StringComparison.Ordinal));
            Check(deck.Reason.Contains("uses the narrower") == (lanes == 2), "the report accounts for lane narrowing: " + deck.Reason);
            return 2;
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Raised twins: " + message);
        }
    }
}
