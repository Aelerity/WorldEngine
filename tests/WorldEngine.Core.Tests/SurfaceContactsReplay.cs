using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Diagnostic (issue #81): plans a recorded place and counts the planned ground pieces whose
    /// surface touches a road they share no junction with (<see cref="SurfaceContacts"/>), the
    /// offline stand-in for the game's re-check of built roads. Command:
    /// <c>contacts &lt;place&gt; [main|streets|everything] [csv]</c>.
    /// </summary>
    internal static class SurfaceContactsReplay
    {
        public static async Task<int> Run(string[] args)
        {
            if (args.Length == 0) { Console.Error.WriteLine("Usage: contacts <place> [main|streets|everything] [csv]"); return 1; }
            TestPlace? place = TestPlaces.All.Concat(new[] { TestPlaces.Chongqing }).FirstOrDefault(p => string.Equals(p.Name, args[0], StringComparison.OrdinalIgnoreCase));
            if (place == null) { Console.Error.WriteLine("Unknown place '" + args[0] + "'"); return 2; }
            DetailLevel level = args.Length > 1 && args[1] == "main" ? DetailLevel.MainRoads : args.Length > 1 && args[1] == "streets" ? DetailLevel.Streets : DetailLevel.Everything;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) { Console.Error.WriteLine("No recording for " + place.Name); return 3; }
            ImportRequest request = RoadsLayerTests.RoadsRequest(place);
            request.DetailLevel = level;
            // "merge" as the last argument tries the junction merge for touching roads (issue #81).
            RoadsCleanup.MergeTouching = args.Last() == "merge";
            if (RoadsCleanup.MergeTouching) args = args.Take(args.Length - 1).ToArray();
            // "base" as the last argument switches the contact relief off, for the count before it.
            RoadsCleanup.RelieveContacts = args.Last() != "base";
            if (args.Last() == "base") args = args.Take(args.Length - 1).ToArray();
            RoadsCleanup.MergeRefusals = new Dictionary<string, string>(StringComparer.Ordinal);
            var said = new Lines();
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, said, CancellationToken.None);
            foreach (string line in said.All.Where(l => l.Contains("clean-up merged") || l.Contains("running into a road") || l.Contains("divided road stretches") || l.Contains("Street scores")))
                Console.WriteLine("  " + line);
            Refusals = RoadsCleanup.MergeRefusals;
            RoadsCleanup.MergeRefusals = null;
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(place.Name + " roads were not planned");
            Reasons = result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries
                .GroupBy(e => e.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => string.Join(" | ", g.Select(e => e.Outcome + ": " + e.Reason)), StringComparer.Ordinal);
            Print(place.Name + " " + level, plan, request.RoadCatalogue!, args.Length > 2 ? args[2] : null);
            return 0;
        }

        private sealed class Lines : IProgress<string>
        {
            public List<string> All { get; } = new List<string>();
            public void Report(string value) { lock (All) All.Add(value); }
        }

        // The planner's report reasons per road, for the examples.
        private static Dictionary<string, string>? Reasons;
        // Why the junction merge left a short piece between two junctions (RoadsCleanup.MergeRefusals).
        private static Dictionary<string, string>? Refusals;

        internal static void Print(string title, RoadsPlan plan, RoadCatalogue catalogue, string? csv)
        {
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) ? t.WidthMeters : 8;
            List<SurfaceContacts.Contact> contacts = SurfaceContacts.Find(plan.Submissions, Width);
            int ground = plan.Submissions.Count(s => s.Level == 0);
            var pieces = new HashSet<RoadSubmission>(contacts.SelectMany(c => new[] { c.A, c.B }));
            var deep = new HashSet<RoadSubmission>(contacts.Where(c => c.DepthMetres >= 0.5).SelectMany(c => new[] { c.A, c.B }));
            Console.WriteLine(title + ": " + plan.Submissions.Count + " pieces, " + ground + " on the ground; " + contacts.Count + " contacts between pieces sharing no junction, on "
                + pieces.Count + " pieces (" + (100.0 * pieces.Count / Math.Max(1, ground)).ToString("0.0", CultureInfo.InvariantCulture) + "%), " + deep.Count + " of them 0.5 m or deeper");
            foreach (var g in contacts.GroupBy(c => (c.AngleDegrees < 25 ? "beside" : "across") + ", " + c.Where + (c.OneJunctionApart ? ", one junction apart" : string.Empty))
                .OrderByDescending(g => g.Count()))
                Console.WriteLine("  " + g.Count().ToString().PadLeft(5) + "  " + g.Key + "; median depth " + Median(g.Select(c => c.DepthMetres)).ToString("0.0", CultureInfo.InvariantCulture) + " m");
            foreach (var g in contacts.GroupBy(c => c.DepthMetres < 0.5 ? "under 0.5 m" : c.DepthMetres < 1.5 ? "0.5 to 1.5 m" : c.DepthMetres < 3 ? "1.5 to 3 m" : c.DepthMetres < 6 ? "3 to 6 m" : "6 m or more")
                .OrderBy(g => g.Min(c => c.DepthMetres)))
                Console.WriteLine("  depth " + g.Key + ": " + g.Count());
            // A few examples of each kind, picked evenly, with the piece that joins the two when there is one.
            var at = plan.Submissions.SelectMany(s => new[] { (s.StartEndpoint, s), (s.EndEndpoint, s) }).ToLookup(p => p.Item1, p => p.s, StringComparer.Ordinal);
            string P(RoadPoint p) => "(" + p.X.ToString("0", CultureInfo.InvariantCulture) + "," + p.Z.ToString("0", CultureInfo.InvariantCulture) + ")";
            string Why(RoadSubmission s) => Reasons != null && Reasons.TryGetValue(s.Feature, out string? r) && r.Length > 0 ? "\n           " + (r.Length > 330 ? r.Substring(0, 330) : r) : string.Empty;
            string Show(RoadSubmission s) => s.Feature + " " + s.PrefabId.Split(':').Last() + " " + RoadsFinish.LengthOf(s).ToString("0", CultureInfo.InvariantCulture) + " m " + P(s.Start) + "-" + P(s.End) + Why(s);
            foreach (var g in contacts.GroupBy(c => (c.AngleDegrees < 25 ? "beside" : "across") + ", " + c.Where + (c.OneJunctionApart ? ", one junction apart" : string.Empty)).OrderByDescending(g => g.Count()).Take(8))
            {
                Console.WriteLine("  -- " + g.Key);
                SurfaceContacts.Contact[] all = g.ToArray();
                for (int k = 0; k < 4 && k < all.Length; k++)
                {
                    SurfaceContacts.Contact c = all[(int)((k + 0.5) * all.Length / 4)];
                    var bEnds = new HashSet<string>(StringComparer.Ordinal) { c.B.StartEndpoint, c.B.EndEndpoint };
                    RoadSubmission? link = new[] { c.A.StartEndpoint, c.A.EndEndpoint }.SelectMany(e => at[e]).FirstOrDefault(s => s != c.A && (bEnds.Contains(s.StartEndpoint) || bEnds.Contains(s.EndEndpoint)));
                    Console.WriteLine("     depth " + c.DepthMetres.ToString("0.0", CultureInfo.InvariantCulture) + " at " + P(c.At) + " angle " + c.AngleDegrees.ToString("0", CultureInfo.InvariantCulture)
                        + "\n       A " + Show(c.A) + "\n       B " + Show(c.B) + (link == null ? string.Empty : "\n       joined by " + Show(link)));
                }
            }
            // How many contacts involve a piece end that joins nothing (a loose end beside or on another road).
            int Degree(string endpoint) => at[endpoint].Count();
            string NearEnd(RoadSubmission s, RoadPoint p) => StreetScores.Distance(s.Start, p) <= StreetScores.Distance(s.End, p) ? s.StartEndpoint : s.EndEndpoint;
            double EndGap(RoadSubmission s, RoadPoint p) => Math.Min(StreetScores.Distance(s.Start, p), StreetScores.Distance(s.End, p));
            var linkWhy = new Dictionary<string, int>(StringComparer.Ordinal);
            int loose = 0, looseNearEnd = 0, shortLink = 0;
            foreach (SurfaceContacts.Contact c in contacts)
            {
                bool aLoose = c.AtEndOfA && Degree(NearEnd(c.A, c.At)) == 1, bLoose = c.AtEndOfB && Degree(NearEnd(c.B, c.At)) == 1;
                if (aLoose || bLoose) { loose++; if (c.AtEndOfA && c.AtEndOfB) looseNearEnd++; }
                else if (c.OneJunctionApart)
                {
                    var bEnds = new HashSet<string>(StringComparer.Ordinal) { c.B.StartEndpoint, c.B.EndEndpoint };
                    RoadSubmission? link = new[] { c.A.StartEndpoint, c.A.EndEndpoint }.SelectMany(e => at[e]).FirstOrDefault(s => s != c.A && (bEnds.Contains(s.StartEndpoint) || bEnds.Contains(s.EndEndpoint)));
                    if (link != null && RoadsFinish.LengthOf(link) < 25)
                    {
                        shortLink++;
                        string why = Refusals != null && Refusals.TryGetValue(link.PieceId, out string? r) ? r : "longer than the junctions' footprint when the merge looked";
                        linkWhy[why] = linkWhy.TryGetValue(why, out int n) ? n + 1 : 1;
                    }
                }
            }
            foreach (var pair in linkWhy.OrderByDescending(p => p.Value)) Console.WriteLine("    joining piece not merged away: " + pair.Value + "  " + pair.Key);
            Console.WriteLine("  loose ends: " + loose + " contacts have a touching end that joins nothing (" + looseNearEnd + " of them end to end); "
                + shortLink + " others are joined by a piece under 25 m; " + (contacts.Count - loose - shortLink) + " neither");
            // Distance between the two pieces' nearest junctions, for contacts at both ends.
            double NodeGap(SurfaceContacts.Contact c) => new[] { c.A.Start, c.A.End }.SelectMany(p => new[] { c.B.Start, c.B.End }.Select(q => StreetScores.Distance(p, q))).Min();
            foreach (var g in contacts.GroupBy(c => c.Where + (c.OneJunctionApart ? ", one junction apart" : ", farther apart")).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                double[] gaps = g.Select(NodeGap).OrderBy(x => x).ToArray();
                Console.WriteLine("  junction gap, " + g.Key + " (" + gaps.Length + "): under 8 m " + gaps.Count(x => x < 8) + ", 8 to 12 m " + gaps.Count(x => x >= 8 && x < 12)
                    + ", 12 to 16 m " + gaps.Count(x => x >= 12 && x < 16) + ", 16 to 20 m " + gaps.Count(x => x >= 16 && x < 20) + ", 20 to 30 m " + gaps.Count(x => x >= 20 && x < 30) + ", 30 m or more " + gaps.Count(x => x >= 30));
            }
            if (csv == null) return;
            using var w = new StreamWriter(csv);
            w.WriteLine("piece_a,piece_b,prefab_a,prefab_b,depth_m,x,z,where,angle_deg,one_junction_apart");
            foreach (SurfaceContacts.Contact c in contacts)
                w.WriteLine(string.Join(",", c.A.PieceId, c.B.PieceId, c.A.PrefabId, c.B.PrefabId, c.DepthMetres.ToString("0.00", CultureInfo.InvariantCulture),
                    c.At.X.ToString("0", CultureInfo.InvariantCulture), c.At.Z.ToString("0", CultureInfo.InvariantCulture), c.Where, c.AngleDegrees.ToString("0", CultureInfo.InvariantCulture), c.OneJunctionApart ? "1" : "0"));
        }

        private static double Median(IEnumerable<double> values)
        {
            double[] v = values.OrderBy(x => x).ToArray();
            return v.Length == 0 ? 0 : v[v.Length / 2];
        }
    }
}
