using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The offline model of the game's invalid-shape rule (<see cref="ShapeModel"/>, ticket #81):
    /// both node cuts count against a piece, the cut follows where the outlines meet at any angle,
    /// and paths have their own widths.
    /// </summary>
    internal static class ShapeModelTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += BothEndsCutThePiece();
            checks += APathIsJudgedAtItsOwnWidth();
            checks += StraightOnIsNoFold();
            checks += AKinkCutsTheInnerOutline();
            Console.WriteLine("Shape model tests: PASS (" + checks + " checks)");
            return checks;
        }

        // A 20 m piece between two junctions, each with a road leaving 30 degrees from it: each cut
        // (about 15 m for 8 m roads) fits on its own, both together do not.
        private static int BothEndsCutThePiece()
        {
            RoadSubmission piece = Straight("p", "a", "b", 0, 0, 20, 0);
            RoadSubmission left = Straight("l", "a", "la", 0, 0, 50 * Math.Cos(Math.PI / 6), 50 * Math.Sin(Math.PI / 6));
            RoadSubmission right = Straight("r", "b", "rb", 20, 0, 20 - 50 * Math.Cos(Math.PI / 6), -50 * Math.Sin(Math.PI / 6));
            double cut = ShapeModel.Cut(4, 4, Math.PI / 6);
            Check(cut < 20 && 2 * cut > 20, "each end's cut fits, both do not: " + cut.ToString("0.0", CultureInfo.InvariantCulture));
            IReadOnlyList<ShapeModel.Fold> folds = ShapeModel.Predict(new[] { piece, left, right }, s => 8d);
            Check(folds.Any(f => f.Piece == piece && f.Reason == ShapeModel.CutReason), "the piece between two acute junctions folds: " + string.Join("; ", folds));
            return 2;
        }

        // A 3 m footpath leaving a 3 m footpath at 45 degrees, 6 m long: at 16 m (an unknown width) it would fold.
        private static int APathIsJudgedAtItsOwnWidth()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            string pavement = catalogue.Paths.First(t => t.PrefabId == "PathwayPrefab:Pavement Path").PrefabId;
            RoadSubmission a = Straight("a", "n", "x", 0, 0, 6, 0, pavement);
            RoadSubmission b = Straight("b", "n", "y", 0, 0, 30 * Math.Cos(Math.PI / 4), 30 * Math.Sin(Math.PI / 4), pavement);
            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
            Check(width(a) == 3d, "the path's width comes from the catalogue's path types: " + width(a));
            Check(ShapeModel.Predict(new[] { a, b }, width).Count == 0, "a 6 m footpath leaving another at 45 degrees does not fold");
            Check(ShapeModel.Predict(new[] { a, b }, s => 16d).Any(f => f.Piece == a), "at 16 m it would");
            return 3;
        }

        private static int StraightOnIsNoFold()
        {
            RoadSubmission a = Straight("a", "n", "x", 0, 0, 5, 0), b = Straight("b", "n", "y", 0, 0, -40, 0.5);
            Check(ShapeModel.Predict(new[] { a, b }, s => 12d).Count == 0, "a short piece carrying straight on does not fold");
            return 1;
        }

        // A 90 degree corner between two 8 m roads: the inner outlines meet 4 m from the node along each.
        private static int AKinkCutsTheInnerOutline()
        {
            Check(Math.Abs(ShapeModel.Cut(4, 4, Math.PI / 2) - 4) < 1e-9, "a right-angle corner cuts each arm at the other's half width");
            Check(Math.Abs(ShapeModel.Cut(4, 4, 5 * Math.PI / 6) - 4 * Math.Tan(Math.PI / 12)) < 1e-9, "a 30 degree kink cuts h tan(15 degrees)");
            return 2;
        }

        private static RoadSubmission Straight(string id, string from, string to, double x0, double z0, double x1, double z1, string prefab = "RoadPrefab:Test")
        {
            var a = new RoadPoint(x0, z0); var d = new RoadPoint(x1, z1);
            var b = new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3); var c = new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3);
            return new RoadSubmission("road " + id, "test:" + id, id, prefab, from, to, a, b, c, d);
        }

        /// <summary>
        /// Diagnostic, not part of the default run (`dotnet run -- shape-model &lt;the owner's Monaco report&gt;`): plans the
        /// Monaco recording at Everything and compares, way by way, the pieces each model expects the
        /// game to flag with the roads, tracks and paths the game forced for "folding back on itself".
        /// </summary>
        public static async Task<int> Monaco(string reportPath)
        {
            var forced = new HashSet<string>(StringComparer.Ordinal);
            var reported = new HashSet<string>(StringComparer.Ordinal);
            var line = new Regex(@"^  (Built|Approximated|Forced|Skipped) (road|path|railway) (osm:way:\d+) ");
            foreach (string l in File.ReadLines(reportPath))
            {
                Match m = line.Match(l);
                if (!m.Success) continue;
                string id = m.Groups[2].Value + " " + m.Groups[3].Value;
                if (m.Groups[1].Value != "Skipped") reported.Add(id);
                if (m.Groups[1].Value == "Forced" && l.Contains("folding back")) forced.Add(id);
            }
            TestPlace place = TestPlaces.Monaco;
            ISourceData recorded = TestPlaces.OpenRecording(place) ?? throw new Exception("monaco: no recording");
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts, Layer.CulDeSacs, Layer.Paths }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue, RoadRetryPause = TimeSpan.Zero, DetailLevel = DetailLevel.Everything
            }, recorded, null, CancellationToken.None);
            var pieces = new List<(RoadSubmission Piece, string Layer)>();
            pieces.AddRange(result.Plan.Roads!.Submissions.Select(s => (s, "road")));
            if (result.Plan.Paths != null) pieces.AddRange(result.Plan.Paths.Network.Submissions.Select(s => (s, "path")));
            string Way(RoadSubmission s, string layer) => layer + " " + s.SourceId;
            var layerOf = pieces.ToDictionary(p => p.Piece, p => p.Layer);
            var planned = new HashSet<string>(pieces.Select(p => Way(p.Piece, p.Layer)).Where(reported.Contains), StringComparer.Ordinal);
            var truth = new HashSet<string>(forced.Where(planned.Contains), StringComparer.Ordinal);
            Console.WriteLine("monaco: " + forced.Count + " ways forced for folding in the owner's report, " + reported.Count + " reported built or forced; " + planned.Count + " of those planned here, " + truth.Count + " forced");

            void Score(string name, IEnumerable<RoadSubmission> flagged)
            {
                var predicted = new HashSet<string>(flagged.Select(s => Way(s, layerOf[s])).Where(planned.Contains), StringComparer.Ordinal);
                int hit = predicted.Count(truth.Contains);
                string ByLayer(Func<string, bool> f) => string.Join(", ", new[] { "road", "path" }.Select(l => l + " " + truth.Count(t => t.StartsWith(l + " ", StringComparison.Ordinal) && f(t)) + "/" + truth.Count(t => t.StartsWith(l + " ", StringComparison.Ordinal))));
                Console.WriteLine("  " + name + ": predicts " + hit + " of " + truth.Count + " forced ways (" + ByLayer(predicted.Contains) + "); flags " + predicted.Count + ", " + (predicted.Count - hit) + " of them not forced");
            }

            // The earlier model: an arm under 90 degrees overlapping its neighbour for longer than the
            // whole piece, (w1 + w2) / 2 / sin, roads' widths only (16 m for anything else).
            var roadWidths = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First().WidthMeters);
            double Old(RoadSubmission s) => roadWidths.TryGetValue(s.PrefabId, out double w) ? w : 16d;
            var oldFlags = new HashSet<RoadSubmission>();
            var arms = pieces.Select(p => p.Piece).Where(s => s.StartEndpoint != s.EndEndpoint)
                .SelectMany(s => new[] { (Node: s.StartEndpoint, Piece: s, Dir: Dir(s, true)), (Node: s.EndEndpoint, Piece: s, Dir: Dir(s, false)) }).GroupBy(a => a.Node);
            foreach (var node in arms)
                foreach (var a in node)
                    foreach (var b in node)
                    {
                        if (ReferenceEquals(a.Piece, b.Piece)) continue;
                        double angle = Math.Acos(Math.Max(-1, Math.Min(1, a.Dir.X * b.Dir.X + a.Dir.Z * b.Dir.Z)));
                        if (angle < Math.PI / 2 && (Old(a.Piece) + Old(b.Piece)) / 2 / Math.Max(Math.Sin(angle), 1e-9) > ShapeModel.LengthOf(a.Piece)) oldFlags.Add(a.Piece);
                    }
            Score("earlier model", oldFlags);

            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
            // A path end joining a road between its ends splits the road there: the two road halves meet the path.
            var stubs = new List<RoadSubmission>();
            foreach (PathAttachment j in result.Plan.Paths?.Attachments ?? Array.Empty<PathAttachment>())
            {
                RoadSubmission r = j.Road;
                double t = j.RoadT, u = 1 - t;
                double dx = 3 * u * u * (r.Control1.X - r.Start.X) + 6 * u * t * (r.Control2.X - r.Control1.X) + 3 * t * t * (r.End.X - r.Control2.X);
                double dz = 3 * u * u * (r.Control1.Z - r.Start.Z) + 6 * u * t * (r.Control2.Z - r.Control1.Z) + 3 * t * t * (r.End.Z - r.Control2.Z);
                double n = Math.Sqrt(dx * dx + dz * dz);
                if (n < 1e-9) continue;
                foreach (int sign in new[] { 1, -1 })
                    stubs.Add(Straight("stub" + stubs.Count, j.Endpoint, "stub-end" + stubs.Count, j.Position.X, j.Position.Z, j.Position.X + sign * 40 * dx / n, j.Position.Z + sign * 40 * dz / n, r.PrefabId));
            }
            IReadOnlyList<ShapeModel.Fold> folds = ShapeModel.Predict(pieces.Select(p => p.Piece).Concat(stubs).ToList(), width)
                .Where(f => layerOf.ContainsKey(f.Piece)).ToList();
            Score("corrected model, own pieces", folds.Select(f => f.Piece));
            // The game also flags the pieces meeting a folding junction.
            var foldingNodes = new HashSet<string>(folds.SelectMany(f => f.Nodes), StringComparer.Ordinal);
            Score("corrected model, with the pieces meeting a folding junction", pieces.Select(p => p.Piece).Where(s => foldingNodes.Contains(s.StartEndpoint) || foldingNodes.Contains(s.EndEndpoint)).Concat(folds.Select(f => f.Piece)));
            return 0;
        }

        private static (double X, double Z) Dir(RoadSubmission s, bool atStart)
        {
            RoadPoint o = atStart ? s.Start : s.End;
            foreach (RoadPoint p in atStart ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
            {
                double d = Math.Sqrt((p.X - o.X) * (p.X - o.X) + (p.Z - o.Z) * (p.Z - o.Z));
                if (d > 1e-6) return ((p.X - o.X) / d, (p.Z - o.Z) / d);
            }
            return (1, 0);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
