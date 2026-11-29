using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    internal static class RoadAlternativesTests
    {
        public static int Run()
        {
            int checks = 0;
            var wide = Type("Wide", 12);
            var narrow = Type("Narrow", 8);
            var tiny = Type("Tiny", 6);
            var blocked = Type("One-way", 10, oneWay: true);
            var catalogue = new RoadCatalogue("fixture", new[] { wide, narrow, tiny, blocked });
            foreach (int level in new[] { 0, 1, -1 })
            {
                RoadSubmission a = Fork("a", 0, level), b = Fork("b", 300, level);
                RoadSubmission isolated = Piece("isolated", "Tiny", "c:start", "c:end", 600, 0, 640, 0);
                var plan = new RoadsPlan(new[] { a, b, isolated }.Concat(Arms(a)).Concat(Arms(b)));
                plan.AlternativePlanner = new RoadAlternativePlanner(plan, catalogue, _ => new[] { tiny, narrow, blocked },
                    _ => false, null, 10000);

                var rounds = plan.AlternativesFor(new[] { a, b, isolated });
                var first = rounds.Next();
                Check(first.Select(c => c.Original).SequenceEqual(new[] { a, b }), "round 1 skips an isolated road with no alternatives");
                Check(first.All(c => c.Course.PrefabId == wide.PrefabId && c.Change.Contains("at its start")), "the smallest handle change comes first");
                foreach (RoadAlternative choice in first) rounds.MarkTried(choice.Course);
                rounds.MarkTried(first[0].Course);
                RoadAlternative accepted = rounds.Accept(first[0].Course);
                Check(rounds.Tried == 2 && rounds.Accepted == 1 && rounds.StillRefusedCount == 2, "re-preview counts once and only apply accepts");
                var second = rounds.Next();
                Check(second.Count == 1 && second[0].Original == b && second[0].Change.Contains("at its end"), "only pending roads get their second-ranked alternative");
                var third = rounds.Next();
                Check(third.Count == 1 && third[0].Course.PrefabId == narrow.PrefabId, "the closest compatible narrower prefab follows easing");
                Check(rounds.Next().Count == 0 && rounds.StillRefused.SequenceEqual(new[] { b, isolated }), "only the remaining originals go to fallback, in order");

                var unchanged = new UnchangedRoadRetries(new[] { a, b, isolated });
                unchanged.Next(0);
                unchanged.MarkTried(a);
                unchanged.MarkBuilt(a);
                unchanged.Next(UnchangedRoadRetries.BudgetSeconds);
                var afterUnchanged = plan.AlternativesFor(unchanged.Remaining);
                foreach (RoadAlternative legacy in new[] { first[1], second[0], third[0] })
                {
                    RoadAlternative candidate = afterUnchanged.Next().Single();
                    Check(candidate.Original == b && candidate.Change == legacy.Change && candidate.Course.PrefabId == legacy.Course.PrefabId,
                        "the unchanged retry hands remaining pieces to the same legacy alternative ranks");
                    checks++;
                }
                Check(afterUnchanged.Next().Count == 0 && afterUnchanged.StillRefused.SequenceEqual(new[] { b, isolated }),
                    "an exhausted unchanged retry leaves failed and untried originals available to fallback");
                checks++;

                foreach (RoadAlternative choice in first.Concat(second).Concat(third))
                {
                    RoadSubmission s = choice.Original, c = choice.Course;
                    Check(c.StartEndpoint == s.StartEndpoint && c.EndEndpoint == s.EndEndpoint && c.Start.Equals(s.Start) && c.End.Equals(s.End),
                        "directed junction identities and positions are unchanged, including a coincident distinct junction");
                    Check(c.PieceId == s.PieceId && c.SourceId == s.SourceId && c.Feature == s.Feature && c.Level == s.Level,
                        "one alternative replaces one original course and preserves its identity");
                    Check(c.StartHeightMetres == s.StartHeightMetres && c.EndHeightMetres == s.EndHeightMetres
                        && c.StartElevationMetres == s.StartElevationMetres && c.EndElevationMetres == s.EndElevationMetres,
                        "elevations and shared endpoint heights stay fixed");
                    Check(Distance(c.Control1, s.Control1) + Distance(c.Control2, s.Control2) <= 2.000001,
                        "at most one handle moves and it moves at most two metres");
                    checks += 4;
                }

                var report = new ImportReport(new[] { new LayerReport(Layer.Roads, new[] { new ReportEntry(Outcome.Built, a.Feature, ""),
                    new ReportEntry(Outcome.Built, b.Feature, "") }) });
                var after = report.WithRoadsRefused(plan, Array.Empty<RoadRefusal>(), new[] { new RoadForcing(b, RoadsReport.ForcedShapeReason) },
                    alternatives: new[] { accepted }).Layers.Single().Entries;
                Check(after[0].Outcome == Outcome.Approximated && after[0].Reason.Contains(accepted.Change), "applied alternative names its change as Approximated");
                Check(after[1].Outcome == Outcome.Forced, "fallback forcing keeps its outcome");
                var empty = plan.AlternativesFor(new[] { isolated });
                Check(empty.Next().Count == 0 && empty.StillRefused.Single() == isolated, "a road with no alternatives goes straight to fallback");
                checks += 9;
            }
            Console.WriteLine("Road alternatives tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static RoadType Type(string id, double width, bool oneWay = false) =>
            new RoadType(id, width, 1, 1, oneWay, false, true, false, null, null, null, null, 0);

        private static RoadSubmission Fork(string id, double x, int level) =>
            new RoadSubmission(id, id, id, "Wide", id + ":a", id + ":b", new RoadPoint(x, 0), new RoadPoint(x + 16, 0.6),
                new RoadPoint(x + 34, 1.1), new RoadPoint(x + 50, 0))
            {
                Level = level, StartHeightMetres = level * 12, EndHeightMetres = level * 15,
                StartElevationMetres = level * 12, EndElevationMetres = level * 15
            };

        private static IEnumerable<RoadSubmission> Arms(RoadSubmission p)
        {
            yield return Piece(p.PieceId + ":north", "Wide", p.StartEndpoint, p.PieceId + ":n", p.Start.X, 0, p.Start.X, 50);
            yield return Piece(p.PieceId + ":south", "Wide", p.EndEndpoint, p.PieceId + ":s", p.End.X, 0, p.End.X, -50);
            yield return Piece(p.PieceId + ":coincident", "Wide", p.PieceId + ":different", p.PieceId + ":other", p.Start.X, 0, p.Start.X - 50, 0);
        }

        private static RoadSubmission Piece(string id, string prefab, string a, string b, double ax, double az, double bx, double bz) =>
            FoldRepairTests.S(id, id, prefab, a, b, ax, az, bx, bz);

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Z - b.Z, 2));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
