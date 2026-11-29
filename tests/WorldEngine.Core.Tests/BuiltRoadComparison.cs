using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WorldEngine.Core.Import;
using static WorldEngine.Core.Tests.BuiltRoadMatching;

namespace WorldEngine.Core.Tests
{
    internal static class BuiltRoadComparison
    {
        private const double ChangeMetres = 0.1;

        private sealed record ModelEdge(BuiltRoadsTsv.Edge Edge, RoadSubmission Submission, Match? Match);

        public static void Write(TextWriter output, IReadOnlyList<BuiltRoadsTsv.Edge> edges, IReadOnlyList<RoadSubmission> plan,
            Func<RoadSubmission, GameShape.Net> nets, IReadOnlySet<string> flagged, IReadOnlySet<string> plannedFolds,
            IReadOnlySet<string>? legacyFolds = null, CourseConnections.Result? placement = null, JunctionFoldGroups? junctions = null,
            IReadOnlyCollection<string>? repairedAndFlagged = null)
        {
            var matcher = new BuiltRoadMatching(plan);
            var model = edges.Select(edge =>
            {
                Match? match = matcher.Find(edge);
                var piece = new RoadSubmission(match?.Piece.Feature ?? string.Empty, match?.Piece.SourceId ?? string.Empty, edge.Id, edge.Net,
                    edge.Start.Id.Length == 0 ? edge.Id + ":start" : edge.Start.Id, edge.End.Id.Length == 0 ? edge.Id + ":end" : edge.End.Id,
                    edge.Curve.A, edge.Curve.B, edge.Curve.C, edge.Curve.D);
                return new ModelEdge(edge, piece, match);
            }).ToArray();
            var bySubmission = model.ToDictionary(e => e.Submission);
            var predictions = GameShape.PredictBuilt(model.Select(e => e.Submission).ToArray(), nets, s => Placement(bySubmission[s].Edge));
            var builtFolds = predictions.Where(f => bySubmission[f.Piece].Match != null).Select(f => f.Piece.SourceId).ToHashSet(StringComparer.Ordinal);
            var covered = model.Where(e => e.Match != null && flagged.Contains(e.Submission.SourceId)).Select(e => e.Submission.SourceId).ToHashSet(StringComparer.Ordinal);
            int hits = builtFolds.Count(flagged.Contains), plannedHits = covered.Count(plannedFolds.Contains);

            var builtDegrees = model.SelectMany(e => new[] { e.Submission.StartEndpoint, e.Submission.EndEndpoint }).ToLookup(id => id, StringComparer.Ordinal);
            var observed = edges.SelectMany(e => new[] { e.Start, e.End }).Where(n => n.Id.Length > 0 && n.Degree.HasValue)
                .GroupBy(n => n.Id, StringComparer.Ordinal).ToArray();
            int incomplete = observed.Count(node => node.Any(n => n.Degree != builtDegrees[node.Key].Count()));
            output.WriteLine($"Built roads: {edges.Count} edges, {model.Count(e => e.Match != null)} matched, {covered.Count}/{flagged.Count} game-flagged ways matched.");
            output.WriteLine($"Built junctions: {incomplete}/{observed.Length} nodes with recorded degree have a different degree in the exported graph.");
            output.WriteLine($"GameShape on built curves and node connections: {hits}/{flagged.Count} hits ({ShapeVsGame.Percent(hits, flagged.Count)} of all game-flagged ways), "
                + $"{builtFolds.Count - hits} false alarms among matched ways ({ShapeVsGame.Percent(hits, builtFolds.Count)} precision), "
                + $"{predictions.Count(f => bySubmission[f.Piece].Match == null)} predicted folds on unmatched edges.");
            output.WriteLine($"Recall on the same {covered.Count} matched flagged ways: planned {ShapeVsGame.Percent(plannedHits, covered.Count)}, built {ShapeVsGame.Percent(hits, covered.Count)}.");
            if (repairedAndFlagged != null)
                output.WriteLine($"Repaired game-flagged ways: {repairedAndFlagged.Count(covered.Contains)}/{repairedAndFlagged.Count} matched in the export, "
                    + $"{repairedAndFlagged.Count(plannedFolds.Contains)} fold in the plan and {repairedAndFlagged.Count(builtFolds.Contains)} on the built curves.");
            if (legacyFolds != null)
                output.WriteLine($"Legacy placement estimate on those ways: {covered.Count(legacyFolds.Contains)}/{covered.Count} hits ({ShapeVsGame.Percent(covered.Count(legacyFolds.Contains), covered.Count)} recall).");
            ClassifyTopology(output, model, plan, flagged, placement);

            var withOutlines = model.Where(e => e.Edge.StartOutline.HasValue && e.Edge.EndOutline.HasValue).ToArray();
            var outlineFolds = withOutlines.Where(e => OutlineFolds(e.Edge.StartOutline!.Value, e.Edge.EndOutline!.Value)).ToArray();
            int outlineHits = outlineFolds.Where(e => e.Match != null && flagged.Contains(e.Submission.SourceId)).Select(e => e.Submission.SourceId).Distinct().Count();
            output.WriteLine($"Exported edge outlines: {outlineFolds.Length}/{withOutlines.Length} edges fold, on {outlineHits} matched game-flagged ways. This checks the edge segments only.");
            junctions?.WriteBuilt(output, model.Where(e => e.Match != null).Select(e => (e.Submission, e.Match!)), predictions);

            var plannedDegrees = plan.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).ToLookup(id => id, StringComparer.Ordinal);
            var degreeChanges = new Dictionary<(int Planned, int Built), int>();
            int snapped = 0, handles = 0, retries = 0, splits = 0;
            var splitPieces = new HashSet<RoadSubmission>();
            output.WriteLine("Built edges matched to game-flagged ways (horizontal changes in metres, from built start to end):");
            foreach (ModelEdge e in model.Where(e => e.Match != null && flagged.Contains(e.Submission.SourceId))
                .OrderBy(e => e.Submission.SourceId, StringComparer.Ordinal).ThenBy(e => e.Match!.Piece.PieceId, StringComparer.Ordinal).ThenBy(e => e.Edge.Id, StringComparer.Ordinal))
            {
                Match match = e.Match!;
                var built = e.Edge.Curve;
                var planned = match.Curve;
                double startMove = Distance(e.Edge.Start.Position?.Horizontal ?? built.A, planned.A);
                double endMove = Distance(e.Edge.End.Position?.Horizontal ?? built.D, planned.D);
                double startHandle = HandleChange(built.A, built.B, planned.A, planned.B);
                double endHandle = HandleChange(built.D, built.C, planned.D, planned.C);
                if (startMove >= ChangeMetres) snapped++;
                if (endMove >= ChangeMetres) snapped++;
                if (startHandle >= ChangeMetres) handles++;
                if (endHandle >= ChangeMetres) handles++;
                if (match.Kind == Kind.RetryPart) retries++;
                if (match.Kind == Kind.ExtraSplit) { splits++; splitPieces.Add(match.Piece); }
                string startDegree = Degree(match.StartEndpoint, e.Edge.Start.Degree), endDegree = Degree(match.EndEndpoint, e.Edge.End.Degree);
                string kind = match.Kind switch { Kind.Whole => "whole", Kind.RetryPart => "retry part", _ => "extra split" };
                output.WriteLine(FormattableString.Invariant($"  way {e.Submission.SourceId}, piece {match.Piece.PieceId}, edge {e.Edge.Id} ({kind}): endpoint moves {startMove:0.00}/{endMove:0.00}, handle changes {startHandle:0.00}/{endHandle:0.00}, degree {startDegree}/{endDegree}"));
            }
            output.WriteLine($"Flagged-way differences: {snapped} endpoint moves and {handles} handle changes ≥ 0.1 m, {retries} retry-part edges, "
                + $"{splits} extra-split edges on {splitPieces.Count} planned pieces.");
            output.WriteLine("Degree changes (planned->built): " + (degreeChanges.Count == 0 ? "none" : string.Join(", ", degreeChanges.OrderBy(d => d.Key)
                .Select(d => $"{d.Key.Planned}->{d.Key.Built} ({d.Value} ends)"))));

            string Degree(string? endpoint, int? actual)
            {
                // A cut inside a planned piece would have two arms before any new join.
                int expected = endpoint != null && plannedDegrees.Contains(endpoint) ? plannedDegrees[endpoint].Count() : 2;
                if (!actual.HasValue) return $"{expected}->?";
                if (actual.Value != expected)
                {
                    var key = (expected, actual.Value);
                    degreeChanges[key] = degreeChanges.GetValueOrDefault(key) + 1;
                }
                return $"{expected}->{actual.Value}";
            }
        }

        private static void ClassifyTopology(TextWriter output, ModelEdge[] model, IReadOnlyList<RoadSubmission> plan, IReadOnlySet<string> flagged,
            CourseConnections.Result? placement)
        {
            var expected = plan.SelectMany(p => new[] { p.StartEndpoint, p.EndEndpoint }).ToLookup(x => x, StringComparer.Ordinal);
            var nodes = model.SelectMany(e => new[] { (e.Edge.Start, e.Match?.StartEndpoint, e.Match), (e.Edge.End, e.Match?.EndEndpoint, e.Match) })
                .Where(e => e.Item1.Id.Length != 0).GroupBy(e => e.Item1.Id, StringComparer.Ordinal).ToArray();
            var classes = new Dictionary<string, int>(StringComparer.Ordinal);
            var cutCauses = new Dictionary<string, int>(StringComparer.Ordinal);
            var losses = new Dictionary<string, int>(StringComparer.Ordinal);
            var byExpected = nodes.SelectMany(n => n.Where(e => e.Item2 != null).Select(e => (Endpoint: e.Item2!, Built: n.Key)))
                .ToLookup(e => e.Endpoint, e => e.Built, StringComparer.Ordinal);
            var lengthCuts = placement?.LengthCuts.ToLookup(c => c.Piece, c => c.At);
            var turnCuts = placement?.TurnCuts.ToLookup(c => c.Piece, c => c.At);
            var terrainCuts = placement?.TerrainCuts.ToLookup(c => c.Piece, c => c.At);
            foreach (var node in nodes)
            {
                var matched = node.Where(e => e.Match != null).ToArray();
                if (matched.Length == 0) continue;
                var ids = matched.Select(e => e.Item2).Where(id => id != null).Distinct().ToArray();
                var interior = matched.Where(e => e.Item2 == null).Select(e => e.Match!.Piece).Distinct().ToArray();
                string? label = ids.Length > 1 ? "distinct planned ends coalesced"
                    : interior.Length > 1 ? "multiple interiors joined"
                    : interior.Length == 1 && ids.Length > 0 ? "planned end met an interior"
                    : interior.Length == 1 && node.Count() == matched.Length && matched.Length == 2 ? "interior cut without an extra arm"
                    : interior.Length != 0 || (ids.Length == 1 && expected.Contains(ids[0]!) && node.Count() > expected[ids[0]!].Count())
                        ? "extra arm or cut with unresolved source" : null;
                if (label != null) classes[label] = classes.GetValueOrDefault(label) + 1;
                if (interior.Length == 1 && label is "interior cut without an extra arm" or "planned end met an interior")
                {
                    RoadPoint? at = node.First().Item1.Position?.Horizontal;
                    RoadSubmission piece = interior[0];
                    bool Near(ILookup<RoadSubmission, RoadPoint>? cuts) =>
                        at.HasValue && cuts != null && cuts[piece].Any(p => Distance(p, at.Value) <= 2);
                    string cause = ids.Length > 0 && ids.All(id => !expected.Contains(id!)) && matched.All(e => e.Match!.Piece == piece)
                        ? "retry boundary on the same course" : Near(lengthCuts) ? "near estimated length cut"
                        : Near(turnCuts) ? "near estimated turn cut" : Near(terrainCuts) ? "near estimated terrain cut" : "unresolved";
                    string key = label + ", " + cause;
                    cutCauses[key] = cutCauses.GetValueOrDefault(key) + 1;
                }
                foreach (var end in matched.Where(e => e.Item2 != null && flagged.Contains(e.Match!.Piece.SourceId)))
                {
                    string id = end.Item2!;
                    int want = expected[id].Count(), have = end.Item1.Degree ?? node.Count();
                    if ((want, have) is not ((3, 1) or (4, 2) or (3, 2))) continue;
                    string cause = byExpected[id].Any(other => other != node.Key) ? "planned arms matched at separate built nodes"
                        : "remaining planned arms absent from matched ends";
                    string key = $"{want}->{have} {cause}";
                    losses[key] = losses.GetValueOrDefault(key) + 1;
                }
            }
            output.WriteLine("Built node evidence (all matched ways, one class per node): "
                + string.Join(", ", classes.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value}")));
            if (placement != null)
                foreach (var group in cutCauses.OrderBy(c => c.Key)) output.WriteLine($"  {group.Key}: {group.Value}");
            foreach (var group in losses.OrderBy(c => c.Key)) output.WriteLine($"  lost degree {group.Key}: {group.Value}");
            int elevated = model.Count(e => e.Match?.Piece.Level == 0 && e.Edge.Elevation is { } rise && Math.Min(rise.X, rise.Y) >= 3);
            output.WriteLine($"Matched ground-plan edges with both built elevation values at least 3 m: {elevated}.");
        }

        private static (double StartRise, double EndRise, int Level) Placement(BuiltRoadsTsv.Edge edge)
        {
            int level = 0;
            if (edge.Elevation is { } e)
                level = Math.Sign(Math.Abs(e.X) >= Math.Abs(e.Y) ? e.X : e.Y);
            return (edge.B.Y - edge.A.Y, edge.C.Y - edge.D.Y, level);
        }

        private static bool OutlineFolds(BuiltRoadsTsv.Segment start, BuiltRoadsTsv.Segment end) =>
            (start.LeftLength + end.LeftLength > 0.1 || start.RightLength + end.RightLength > 0.1)
            && (GameShape.OutlineFolds(start.Left, start.Right) || GameShape.OutlineFolds(end.Left, end.Right));

        private static double HandleChange(RoadPoint end, RoadPoint handle, RoadPoint plannedEnd, RoadPoint plannedHandle) =>
            Distance(new RoadPoint(handle.X - end.X, handle.Z - end.Z), new RoadPoint(plannedHandle.X - plannedEnd.X, plannedHandle.Z - plannedEnd.Z));
    }
}
