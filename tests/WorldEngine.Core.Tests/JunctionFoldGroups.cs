using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using WorldEngine.Core.Import;
using static WorldEngine.Core.Tests.BuiltRoadMatching;

namespace WorldEngine.Core.Tests
{
    internal sealed class JunctionFoldGroups
    {
        private sealed record Arm(RoadSubmission Piece, bool Start)
        {
            public string Node => Start ? Piece.StartEndpoint : Piece.EndEndpoint;
            public string Far => Start ? Piece.EndEndpoint : Piece.StartEndpoint;
            public RoadPoint At => Start ? Piece.Start : Piece.End;
        }

        private sealed record Row(Arm Incoming, bool Disturbed, RoadSubmission? Earlier);

        private readonly ILookup<string, Arm> _arms;
        private readonly ILookup<string, string> _highways;
        private readonly Func<RoadSubmission, GameShape.Net> _nets;
        private readonly IReadOnlySet<string> _merged, _divided;
        private readonly List<Row> _rows = new();

        public JunctionFoldGroups(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, GameShape.Net> nets,
            Drivability.Net net, IReadOnlySet<string> merged, IReadOnlySet<string> divided)
        {
            _arms = pieces.SelectMany(p => new[] { new Arm(p, true), new Arm(p, false) }).ToLookup(a => a.Node, StringComparer.Ordinal);
            _highways = net.OsmEdges.ToLookup(e => e.SourceId, e => e.Highway, StringComparer.Ordinal);
            _nets = nets;
            _merged = merged;
            _divided = divided;
        }

        public void Record(RoadSubmission incoming, RoadPoint mark, bool disturbed, IEnumerable<GameShape.Fold>? staged)
        {
            var ends = Ends(incoming).Where(a => _arms[a.Node].Count() >= 2).OrderBy(a => Distance(a.At, mark)).ToArray();
            if (ends.Length == 0) return;
            Arm end = ends[0];
            var candidates = (staged ?? Enumerable.Empty<GameShape.Fold>()).Where(f => f.Piece.Level == 0 && (f.Piece != incoming) == disturbed)
                .SelectMany(f => ends.Where(a => f.Node == a.Node || (f.Node == null && Shares(f.Piece, a.Node)))
                    .Select(a => (End: a, Fold: f)))
                .OrderBy(x => Distance(x.End.At, mark))
                .ThenBy(x => Distance(new RoadPoint(x.Fold.X, x.Fold.Z), mark)).ToArray();
            if (Distance(end.At, mark) > 16)
            {
                if (candidates.Length == 0) return;
                end = candidates[0].End;
            }
            var cause = candidates.FirstOrDefault(x => x.End == end).Fold;
            _rows.Add(new Row(end, disturbed, disturbed ? cause?.Piece : null));
        }

        public void WriteForecast(TextWriter output, IReadOnlyDictionary<RoadSubmission, (GameShape.Fold[] Folds, int Batch)> previews)
        {
            var predicted = previews.Where(p => p.Value.Folds.Any(f => f.Piece.Level == 0)).Select(p =>
            {
                var fold = p.Value.Folds.Where(f => f.Piece.Level == 0)
                    .OrderBy(f => f.Piece == p.Key).First();
                var end = Ends(p.Key).Where(a => Shares(fold.Piece, a.Node) && _arms[a.Node].Count() >= 2)
                    .OrderBy(a => Distance(a.At, new RoadPoint(fold.X, fold.Z))).FirstOrDefault();
                return (Incoming: p.Key, End: end);
            }).ToArray();
            output.WriteLine($"Ground preview predicted forced ways by junction group ({predicted.Select(p => p.Incoming.SourceId).Distinct().Count()} distinct overall):");
            foreach (var group in predicted.GroupBy(p => p.End == null ? "no shared junction" : Group(p.End)).OrderBy(g => g.Key))
                output.WriteLine($"  {group.Key}: {group.Select(p => p.Incoming.SourceId).Distinct().Count()} ways");
        }

        public void WriteBuilt(TextWriter output, IEnumerable<(RoadSubmission Submission, Match Match)> matches, IReadOnlyList<GameShape.Fold> predictions)
        {
            var builtEnds = matches.SelectMany(e => new[] { (e.Submission.StartEndpoint, e.Match.StartEndpoint), (e.Submission.EndEndpoint, e.Match.EndEndpoint) })
                .Where(e => e.Item2 != null).ToLookup(e => e.Item2!, e => e.Item1, StringComparer.Ordinal);
            var matched = matches.ToDictionary(e => e.Submission, e => e.Match.Piece);
            var folded = predictions.Where(f => matched.ContainsKey(f.Piece)).SelectMany(f => Ends(f.Piece)
                .Where(a => a.Node == f.Node || (f.Node == null && Distance(a.At, new RoadPoint(f.X, f.Z)) <= 16))
                .Select(a => (a.Node, Piece: matched[f.Piece]))).ToLookup(e => e.Node, e => e.Piece, StringComparer.Ordinal);
            var rows = _rows.Select(r =>
            {
                var nodes = builtEnds[r.Incoming.Node].Distinct().ToArray();
                bool reproduced = nodes.SelectMany(n => folded[n]).Any(p => r.Disturbed
                    ? p != r.Incoming.Piece && Shares(p, r.Incoming.Node) && (r.Earlier == null || p == r.Earlier)
                    : p == r.Incoming.Piece);
                return (Row: r, Covered: nodes.Length != 0, Reproduced: reproduced);
            }).ToArray();
            output.WriteLine($"Ground first-pass junction flags: {rows.Length} rows, {rows.Count(x => x.Row.Earlier != null)} with a modeled disturbed arm.");
            output.WriteLine("  Rows (own / disturbed), then covered and reproduced on the same arm at a matched built junction:");
            foreach (var group in rows.GroupBy(r => Group(r.Row.Incoming)).OrderBy(g => g.Key))
                output.WriteLine($"  {group.Key}: {group.Count(r => !r.Row.Disturbed)} / {group.Count(r => r.Row.Disturbed)}, "
                    + $"{group.Count(r => r.Covered)} covered, {group.Count(r => r.Reproduced)} reproduced");
            foreach (var dimension in new[] { "arms", "angle", "length/width", "road class and width", "prefab and width", "merge", "next junction" })
            {
                var counts = rows.SelectMany(r => r.Row.Earlier is RoadSubmission earlier
                        ? new[] { (r.Row.Incoming, Role: "incoming"), (Ends(earlier).First(a => a.Node == r.Row.Incoming.Node), Role: "disturbed") }
                        : new[] { (r.Row.Incoming, Role: "incoming") })
                    .GroupBy(r => (r.Role, Value: Dimension(dimension, r.Item1))).OrderBy(g => g.Key.Role).ThenByDescending(g => g.Count());
                output.WriteLine($"  {dimension}: " + string.Join(", ", counts.GroupBy(g => g.Key.Role)
                    .SelectMany(g => g.Take(10)).Select(g => $"{g.Key.Role} {g.Key.Value} {g.Count()}")));
            }
        }

        private string Group(Arm arm)
        {
            Arm[] arms = _arms[arm.Node].ToArray();
            double angle = MinimumAngle(arms);
            return arms.Length == 2 ? "two arms" : angle < 5 ? "3+ arms, <5°"
                : angle < 30 ? "3+ arms, 5–30°" : angle < 60 ? "3+ arms, 30–60°" : "3+ arms, 60°+";
        }

        private string Dimension(string dimension, Arm arm)
        {
            Arm[] arms = _arms[arm.Node].ToArray();
            double width = _nets(arm.Piece).Width;
            double length = ShapeModel.LengthOf(arm.Piece);
            return dimension switch
            {
                "arms" => arms.Length >= 6 ? "6+" : arms.Length.ToString(CultureInfo.InvariantCulture),
                "angle" => Band(MinimumAngle(arms), 5, 30, 60),
                "length/width" => Band(length / width, 1, 2, 4),
                "road class and width" => FormattableString.Invariant($"{_highways[arm.Piece.SourceId].FirstOrDefault() ?? "unknown"} {width:0.#} m"),
                "prefab and width" => FormattableString.Invariant($"{arm.Piece.PrefabId} {width:0.#} m"),
                "merge" => (arms.Any(a => _merged.Contains(a.Piece.Feature)) ? "merged nearby" : "no merge note")
                    + (arms.Any(a => _divided.Contains(a.Piece.Feature)) ? ", divided nearby" : ""),
                _ => DistanceToJunction(arm)
            };
        }

        private string DistanceToJunction(Arm arm)
        {
            double distance = 0;
            var visited = new HashSet<RoadSubmission>();
            while (visited.Add(arm.Piece))
            {
                distance += ShapeModel.LengthOf(arm.Piece);
                var next = _arms[arm.Far];
                if (next.Count() >= 3) return Band(distance, 25, 50, 100) + " m";
                if (next.Count() < 2) return "dead end";
                var following = next.FirstOrDefault(a => a.Piece != arm.Piece);
                if (following == null) break;
                arm = following;
            }
            return "loop";
        }

        private static string Band(double n, int x, int y, int z) => n < x ? $"<{x}" : n < y ? $"{x}–{y}" : n < z ? $"{y}–{z}" : $"{z}+";
        private static double MinimumAngle(Arm[] arms)
        {
            var dirs = arms.Select(a => ShapeVsGame.Direction(a.Piece, a.Start)).ToArray();
            double dot = -1;
            for (int i = 0; i < dirs.Length; i++)
                for (int j = i + 1; j < dirs.Length; j++)
                    dot = Math.Max(dot, dirs[i].X * dirs[j].X + dirs[i].Z * dirs[j].Z);
            return Math.Acos(Math.Clamp(dot, -1, 1)) * 180 / Math.PI;
        }
        private static Arm[] Ends(RoadSubmission p) => new[] { new Arm(p, true), new Arm(p, false) };
        private static bool Shares(RoadSubmission p, string node) => p.StartEndpoint == node || p.EndEndpoint == node;
    }
}
