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
    /// Diagnostic (ticket #90): "raised-pairs &lt;place&gt; [lat lon]" plans a recorded place's roads at
    /// Everything and prints the figures of the raised-carriageway merge: stretches merged and their
    /// length, raised one-way pairs whose surfaces still overlap, bridges and tunnels left out, forced
    /// predictions, and around a point (default SF's Central Freeway / US 101 interchange) the folds
    /// the shape model predicts, clearance conflicts and the raised pieces there.
    /// </summary>
    internal static class RaisedMergeDiagnostics
    {
        public static async Task<int> Run(string name, double? latitude, double? longitude)
        {
            TestPlace place = new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam, TestPlaces.MountHoreb, TestPlaces.Yosemite, TestPlaces.Monaco }
                .Single(p => p.Name == name);
            ISourceData recorded = TestPlaces.OpenRecording(place) ?? throw new Exception("no recording of " + name);
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything
            };
            var progress = new SyncProgress(m => { if (m.Contains("raised") || m.Contains("divided")) Console.WriteLine("  progress: " + m); });
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, progress, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("roads not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
            var types = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First());
            bool OneWay(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) && t.OneWay;

            Console.WriteLine(name + ": " + plan.Submissions.Count + " submissions; bridges " + plan.BridgesPlanned + "/" + plan.BridgesSkipped
                + " left out; tunnels " + plan.TunnelsPlanned + "/" + plan.TunnelsSkipped + " left out; forced " + report.Entries.Count(e => e.Outcome == Outcome.Forced)
                + "; divided merged " + plan.DividedRoadsMerged + ", left " + plan.DividedRoadsLeft);
            int merged = report.Entries.Count(e => e.Reason.Contains(RoadsReport.RaisedMergedMarker));
            Console.WriteLine("raised roads merged with a carriageway beside them: " + merged + " (" + RaisedStretches(plan) + ")");
            Console.WriteLine("raised roads narrowed (ticket #84): " + report.Entries.Count(e => e.Reason.Contains("uses the narrower")));

            RoadSubmission[] raised = plan.Submissions.Where(s => s.Level > 0 && OneWay(s)).ToArray();
            var overlapping = Overlaps(raised, width);
            Console.WriteLine("raised one-way pairs whose surfaces overlap (no shared node): " + overlapping.Count + ", "
                + overlapping.Sum(o => o.Length).ToString("0", CultureInfo.InvariantCulture) + " m");

            var map = GoToTargets.ToMap(request, latitude ?? 37.7694, longitude ?? -122.4178); (double X, double Z) centre = (map.X, map.Z);
            bool Near(RoadSubmission s, double r) => Math.Min(Dist(s.Start, centre), Dist(s.End, centre)) < r;
            var folds = ShapeModel.Predict(plan.Submissions, width);
            Console.WriteLine("within 400 m of " + centre.X.ToString("0") + "," + centre.Z.ToString("0") + ": pieces " + plan.Submissions.Count(s => Near(s, 400))
                + ", folds " + folds.Count(f => Near(f.Piece, 400)) + " (raised " + folds.Count(f => Near(f.Piece, 400) && f.Piece.Level > 0) + ")"
                + ", clearance conflicts " + plan.ClearanceConflicts.Count(c => Dist(c.At, centre) < 400)
                + ", overlapping raised pairs " + overlapping.Count(o => Near(o.A, 400)));
            foreach (var o in overlapping.Where(o => Near(o.A, 400)))
                Console.WriteLine("  overlap " + Id(o.A) + " / " + Id(o.B) + " " + o.Length.ToString("0") + " m, closest " + o.Closest.ToString("0.0") + " m");
            foreach (var c in plan.ClearanceConflicts.Where(c => Dist(c.At, centre) < 400))
                Console.WriteLine("  clearance " + Id(c.Upper) + " L" + c.Upper.Level + " over " + Id(c.Lower) + " L" + c.Lower.Level + " gap " + c.GapMetres.ToString("0.0") + " of " + c.ClearanceMetres.ToString("0.0"));
            foreach (var f in folds.Where(f => Near(f.Piece, 400) && f.Piece.Level > 0))
                Console.WriteLine("  fold " + Id(f.Piece) + " " + f.Reason + " cuts " + f.StartCutMetres.ToString("0") + "+" + f.EndCutMetres.ToString("0") + " of " + f.LengthMetres.ToString("0"));
            foreach (string way in (Environment.GetEnvironmentVariable("WORLDENGINE_WAYS") ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                foreach (ReportEntry e in report.Entries.Where(x => x.Feature.StartsWith("road osm:way:" + way + " ", StringComparison.Ordinal)))
                    Console.WriteLine("  report " + e.Feature + ": " + e.Outcome + " " + e.Reason);
            if (Environment.GetEnvironmentVariable("WORLDENGINE_MERGED") == "1")
                foreach (ReportEntry e in report.Entries.Where(x => x.Reason.Contains(RoadsReport.RaisedMergedMarker)))
                    Console.WriteLine("  merged " + e.Feature + ": " + e.Outcome);
            foreach (ReportEntry e in report.Entries.Where(x => x.Outcome == Outcome.Skipped && Environment.GetEnvironmentVariable("WORLDENGINE_SKIPPED") == "1"))
                Console.WriteLine("  skipped " + e.Feature + ": " + e.Reason);
            foreach (ReportEntry e in report.Entries.Where(x => x.Outcome == Outcome.Forced))
                Console.WriteLine("  forced " + e.Feature + ": " + e.Reason);
            if (Environment.GetEnvironmentVariable("WORLDENGINE_DUMP") == "1")
                foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level != 0 && Near(s, 400)))
                    Console.WriteLine("  " + Id(s) + " " + s.StartEndpoint + " -> " + s.EndEndpoint + " " + s.Start + " -> " + s.End + " L" + s.Level + " "
                        + s.StartElevationMetres.ToString("0.0") + "->" + s.EndElevationMetres.ToString("0.0") + " " + s.PrefabId.Substring(s.PrefabId.IndexOf(':') + 1));
            return 0;
        }

        private sealed class SyncProgress : IProgress<string>
        {
            private readonly Action<string> _report;
            public SyncProgress(Action<string> report) { _report = report; }
            public void Report(string value) => _report(value);
        }

        private static string Id(RoadSubmission s) => s.SourceId.Replace("osm:way:", string.Empty) + (s.Name.Length > 0 ? "(" + s.Name + ")" : string.Empty);

        /// <summary>The merged raised stretches and their total length, from the plan's merged pieces.</summary>
        internal static string RaisedStretches(RoadsPlan plan)
        {
            var pieces = plan.Submissions.Where(s => s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)).ToArray();
            int stretches = pieces.Select(s => s.PieceId.Split(':')[1]).Distinct().Count();
            return stretches + " stretches, " + pieces.Sum(ShapeModel.LengthOf).ToString("0", CultureInfo.InvariantCulture) + " m";
        }

        /// <summary>Pairs of raised one-way pieces sharing no node whose surfaces overlap, with how far along.</summary>
        internal static List<(RoadSubmission A, RoadSubmission B, double Length, double Closest)> Overlaps(IReadOnlyList<RoadSubmission> raised, Func<RoadSubmission, double> width)
        {
            var result = new List<(RoadSubmission, RoadSubmission, double, double)>();
            var lines = raised.ToDictionary(s => s, s => Samples(s, 16));
            var grid = new Dictionary<(long, long), List<RoadSubmission>>();
            foreach (RoadSubmission s in raised)
                foreach (var key in lines[s].Select(p => ((long)Math.Floor(p.X / 50), (long)Math.Floor(p.Z / 50))).Distinct())
                {
                    if (!grid.TryGetValue(key, out var list)) grid.Add(key, list = new List<RoadSubmission>());
                    list.Add(s);
                }
            foreach (RoadSubmission a in raised)
            {
                var near = new HashSet<RoadSubmission>();
                foreach (RoadPoint p in lines[a])
                    for (long dx = -1; dx <= 1; dx++) for (long dz = -1; dz <= 1; dz++)
                            if (grid.TryGetValue(((long)Math.Floor(p.X / 50) + dx, (long)Math.Floor(p.Z / 50) + dz), out var list)) near.UnionWith(list);
                foreach (RoadSubmission b in near)
                {
                    if (string.CompareOrdinal(a.PieceId + a.StartEndpoint, b.PieceId + b.StartEndpoint) >= 0 || a.Level != b.Level) continue;
                    if (a.StartEndpoint == b.StartEndpoint || a.StartEndpoint == b.EndEndpoint || a.EndEndpoint == b.StartEndpoint || a.EndEndpoint == b.EndEndpoint) continue;
                    double reach = (width(a) + width(b)) / 2, length = 0, closest = double.MaxValue;
                    RoadPoint[] la = lines[a];
                    for (int i = 1; i < la.Length; i++)
                    {
                        double d = Polyline(la[i], lines[b]);
                        closest = Math.Min(closest, d);
                        if (d < reach) length += Dist(la[i - 1], (la[i].X, la[i].Z));
                    }
                    if (length > 0) result.Add((a, b, length, closest));
                }
            }
            return result;
        }

        private static RoadPoint[] Samples(RoadSubmission s, int steps)
        {
            var points = new RoadPoint[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                double t = i / (double)steps, u = 1 - t;
                double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
                points[i] = new RoadPoint(a * s.Start.X + b * s.Control1.X + c * s.Control2.X + d * s.End.X, a * s.Start.Z + b * s.Control1.Z + c * s.Control2.Z + d * s.End.Z);
            }
            return points;
        }

        private static double Polyline(RoadPoint p, RoadPoint[] line)
        {
            double best = double.MaxValue;
            for (int i = 1; i < line.Length; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
                double ex = a.X + dx * t - p.X, ez = a.Z + dz * t - p.Z;
                best = Math.Min(best, Math.Sqrt(ex * ex + ez * ez));
            }
            return best;
        }

        private static double Dist(RoadPoint a, (double X, double Z) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
