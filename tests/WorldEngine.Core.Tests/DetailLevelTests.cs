using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Detail level through the plan seam: which source roads each level includes, and how the
    /// roads it leaves out are counted in the Import report.
    /// </summary>
    internal static class DetailLevelTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += DefaultIsStreets();
            checks += await EachTagCombinationLandsAtItsLevel();
            checks += await Davis();
            Console.WriteLine("Detail level tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int DefaultIsStreets()
        {
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Roads }, 14336d);
            Check(request.DetailLevel == DetailLevel.Streets, "the default Detail level is Streets, not " + request.DetailLevel);
            return 1;
        }

        // A small made-up network near Davis. Each way is tagged to land at one level:
        // the lowest level that includes it, or null for a way no level includes.
        private static readonly (long Way, DetailLevel? Level, string What)[] Expected =
        {
            (100, DetailLevel.MainRoads, "primary road"),
            (117, DetailLevel.MainRoads, "motorway link"),
            (101, DetailLevel.Streets, "residential street"),
            (102, DetailLevel.Streets, "residential street"),
            (103, DetailLevel.Streets, "untagged service road joining two streets through another service road"),
            (104, DetailLevel.Streets, "alley joining two streets through another service road"),
            (110, DetailLevel.Streets, "living street"),
            (111, DetailLevel.Streets, "unclassified road"),
            (105, DetailLevel.Everything, "dead-end service road"),
            (106, DetailLevel.Everything, "dead-end alley"),
            (107, DetailLevel.Everything, "driveway"),
            (108, DetailLevel.Everything, "parking aisle"),
            (109, DetailLevel.Everything, "private service road joining two streets"),
            (112, DetailLevel.Everything, "private residential street"),
            (116, DetailLevel.Everything, "track"),
            (118, DetailLevel.Everything, "drive-through joining two streets"),
            (113, null, "road under construction"),
            (114, null, "proposed road"),
            (115, null, "footway"),
            (119, null, "abandoned road"),
            (120, null, "parking area drawn as an area"),
        };

        private static async Task<int> EachTagCombinationLandsAtItsLevel()
        {
            int checks = 0;
            foreach (DetailLevel level in Levels)
            {
                var request = RoadsLayerTests.RoadsRequest(TestPlaces.Davis);
                request.DetailLevel = level;
                ImportResult result = await ImportPlanner.PlanAsync(request, new FixedOsm(SmallNetwork()), null, CancellationToken.None);
                LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
                foreach (var (way, lowest, what) in Expected)
                {
                    bool included = report.Entries.Any(e => e.Feature.StartsWith("road osm:way:" + way + " ", StringComparison.Ordinal));
                    bool expected = lowest.HasValue && lowest.Value <= level;
                    Check(included == expected, "at Detail level " + level + " the " + what + " (way " + way + ") is " + (expected ? "included" : "left out")
                        + "; report: " + string.Join(" | ", report.Entries.Select(e => e.Outcome + " " + e.Feature + ": " + e.Reason)));
                    checks++;
                }
                Check(Total(report) == Expected.Length, "at Detail level " + level + " the report counts all " + Expected.Length + " source ways, not " + Total(report)
                    + "; report: " + string.Join(" | ", report.Entries.Select(e => e.Count + "x " + e.Outcome + " " + e.Feature + ": " + e.Reason)));
                checks++;
            }
            return checks;
        }

        private static async Task<int> Davis()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            OsmMainRoads? osm = recorded == null ? null : await OsmMainRoads.ReadAsync(TestPlaces.Davis, recorded);
            if (recorded == null) return 0;
            if (osm == null) return PlaceSuites.Skip(TestPlaces.SuiteName(TestPlaces.Davis), TestPlaces.Davis, "road recording");

            int checks = 0;
            HashSet<string>? below = null;
            foreach (DetailLevel level in Levels)
            {
                var request = RoadsLayerTests.RoadsRequest(TestPlaces.Davis);
                request.DetailLevel = level;
                var timer = Stopwatch.StartNew();
                ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
                timer.Stop();
                LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
                var roads = new HashSet<string>(report.Entries.Where(e => e.Feature.StartsWith("road osm:way:", StringComparison.Ordinal)).Select(e => e.Feature.Split(' ')[1]));
                Console.WriteLine("Davis " + level + ": " + roads.Count + " source roads, " + (result.Plan.Roads?.Submissions.Count ?? 0) + " submissions in "
                    + timer.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s; " + report.Built + " built, " + report.Approximated
                    + " approximated, " + report.Skipped + " skipped of " + osm.HighwayWays + " source ways");

                Check(Total(report) == osm.HighwayWays, "at Detail level " + level + " the report counts add up to the " + osm.HighwayWays + " source ways, not " + Total(report));
                Check(report.Entries.Count(e => e.Count > 1) <= 12, "roads left out are counted in a few summary entries, not listed one by one");
                if (below != null)
                    Check(below.IsSubsetOf(roads) && roads.Count > below.Count, "Detail level " + level + " includes every road of the level below and more ("
                        + roads.Count + " vs " + below.Count + "; missing " + string.Join(", ", below.Except(roads).Take(5)) + ")");
                below = roads;
                checks += 3;
            }
            return checks;
        }

        private static readonly DetailLevel[] Levels = { DetailLevel.MainRoads, DetailLevel.Streets, DetailLevel.Everything };

        private static int Total(LayerReport report) => report.Built + report.Approximated + report.Forced + report.Skipped;

        private static string SmallNetwork()
        {
            const double lat = 38.5449, lon = -121.7405, step = 0.002;
            var nodes = new Dictionary<long, (double Y, double X)>
            {
                { 1, (0, 0) }, { 2, (0, 1) }, { 3, (0, 2) }, { 4, (0, 3) },
                { 11, (1, 1) }, { 12, (1, 3) }, { 21, (1, 2) },
                { 31, (-1, 2) }, { 41, (-1, 0) }, { 52, (1.5, 3) }, { 61, (-1, 1) }, { 81, (0.5, 1.5) },
                { 91, (2, 3) }, { 92, (2, 4) }, { 93, (3, 4) }, { 94, (3, 5) }, { 95, (3, 6) }, { 96, (-0.5, -0.5) },
                { 97, (3, 7) }, { 98, (-2, -1) }, { 99, (-2, 0) }, { 82, (0.5, 2.5) }, { 83, (4, 4) }, { 84, (-1.5, 2) }, { 85, (-1.5, 2.5) },
            };
            var ways = new (long Id, long[] Nodes, string[] Tags)[]
            {
                (100, new long[] { 1, 2, 3, 4 }, new[] { "highway", "primary" }),
                (117, new long[] { 98, 99, 1 }, new[] { "highway", "motorway_link", "oneway", "yes" }),
                (101, new long[] { 2, 11 }, new[] { "highway", "residential" }),
                (102, new long[] { 4, 12 }, new[] { "highway", "residential" }),
                (103, new long[] { 11, 21 }, new[] { "highway", "service" }),
                (104, new long[] { 21, 12 }, new[] { "highway", "service", "service", "alley" }),
                (110, new long[] { 12, 91 }, new[] { "highway", "living_street" }),
                (111, new long[] { 91, 92 }, new[] { "highway", "unclassified" }),
                (105, new long[] { 3, 31 }, new[] { "highway", "service" }),
                (106, new long[] { 1, 41 }, new[] { "highway", "service", "service", "alley" }),
                (107, new long[] { 12, 52 }, new[] { "highway", "service", "service", "driveway" }),
                (108, new long[] { 41, 61 }, new[] { "highway", "service", "service", "parking_aisle" }),
                (109, new long[] { 2, 81, 3 }, new[] { "highway", "service", "access", "private" }),
                (112, new long[] { 92, 93 }, new[] { "highway", "residential", "access", "private" }),
                (116, new long[] { 94, 95 }, new[] { "highway", "track" }),
                (118, new long[] { 3, 82, 4 }, new[] { "highway", "service", "service", "drive-through" }),
                (113, new long[] { 93, 94 }, new[] { "highway", "construction", "construction", "residential" }),
                (114, new long[] { 95, 97 }, new[] { "highway", "proposed" }),
                (115, new long[] { 1, 96 }, new[] { "highway", "footway" }),
                (119, new long[] { 93, 83 }, new[] { "highway", "abandoned" }),
                (120, new long[] { 31, 84, 85, 31 }, new[] { "highway", "service", "area", "yes" }),
            };
            var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<osm version=\"0.6\">\n");
            foreach (var n in nodes.OrderBy(n => n.Key))
                xml.Append("<node id=\"").Append(n.Key).Append("\" lat=\"").Append((lat + n.Value.Y * step).ToString("R", CultureInfo.InvariantCulture))
                    .Append("\" lon=\"").Append((lon + n.Value.X * step).ToString("R", CultureInfo.InvariantCulture)).Append("\"/>\n");
            foreach (var w in ways)
            {
                xml.Append("<way id=\"").Append(w.Id).Append("\">");
                foreach (long n in w.Nodes) xml.Append("<nd ref=\"").Append(n).Append("\"/>");
                for (int i = 0; i < w.Tags.Length; i += 2) xml.Append("<tag k=\"").Append(w.Tags[i]).Append("\" v=\"").Append(w.Tags[i + 1]).Append("\"/>");
                xml.Append("</way>\n");
            }
            return xml.Append("</osm>\n").ToString();
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        /// <summary>Serves the same OpenStreetMap XML for the first request and an empty file after it.</summary>
        private sealed class FixedOsm : ISourceData
        {
            private readonly string _xml;
            private int _calls;
            public FixedOsm(string xml) { _xml = xml; }
            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                string body = Interlocked.Increment(ref _calls) == 1 ? _xml : "<?xml version=\"1.0\"?>\n<osm version=\"0.6\"></osm>\n";
                return Task.FromResult(SourceResponse.Content(() => new MemoryStream(Encoding.UTF8.GetBytes(body))));
            }
        }
    }
}
