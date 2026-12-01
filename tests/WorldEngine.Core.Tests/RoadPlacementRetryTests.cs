using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    internal static class RoadPlacementRetryTests
    {
        public static int Run()
        {
            var pieces = Enumerable.Range(0, 5).Select(i =>
                new RoadSubmission("way " + i, "w" + i, "p" + i, "road", "a" + i, "b" + i,
                    new RoadPoint(i, 0), new RoadPoint(i, 10), new RoadPoint(i, 20), new RoadPoint(i, 30))).ToArray();
            var retries = new UnchangedRoadRetries(pieces);
            Check(retries.Next(0).SequenceEqual(pieces), "the first retry must include every piece in plan order");
            retries.MarkTried(pieces[0]);
            retries.MarkTried(pieces[0]);
            retries.MarkBuilt(pieces[0]);
            retries.MarkBuilt(pieces[0]);
            retries.MarkBuilt(pieces[1]);
            Check(retries.Tried == 1 && retries.Accepted == 1, "count unique previews and settled applies only");
            Check(retries.Next(1).SequenceEqual(pieces.Skip(1)) && retries.PreviewAlone,
                "a successful pass must retry the remaining originals without splitting them again");
            retries.MarkTried(pieces[1]);
            Check(retries.Next(2).Count == 0 && retries.Remaining.SequenceEqual(pieces.Skip(1)),
                "a pass without a build leaves the rest for alternatives");

            // Near: later rounds retry only the pieces meeting a piece the round before built.
            var chain = Enumerable.Range(0, 4).Select(i =>
                new RoadSubmission("chain " + i, "c" + i, "q" + i, "road", "n" + i, "n" + (i == 2 ? 9 : i + 1),
                    new RoadPoint(i, 0), new RoadPoint(i, 10), new RoadPoint(i, 20), new RoadPoint(i, 30))).ToArray();
            retries = new UnchangedRoadRetries(chain, alone: true, near: true);
            Check(retries.Next(0).SequenceEqual(chain) && retries.PreviewAlone, "near: the first round tries every piece, each alone");
            retries.MarkTried(chain[0]);
            retries.MarkBuilt(chain[0]);
            Check(retries.Next(1).SequenceEqual(new[] { chain[1] }), "near: the second round tries only the piece meeting the built one");
            retries.MarkTried(chain[1]);
            retries.MarkBuilt(chain[1]);
            Check(retries.Next(2).SequenceEqual(new[] { chain[2] }), "near: the third round follows the newly built piece");
            retries.MarkTried(chain[2]);
            Check(retries.Next(3).Count == 0 && retries.Remaining.SequenceEqual(chain.Skip(2)), "near: a round that builds nothing ends the retry");
            retries = new UnchangedRoadRetries(chain, alone: true, near: true);
            retries.Next(0);
            retries.MarkTried(chain[3]);
            retries.MarkBuilt(chain[3]);
            Check(retries.Next(1).Count == 0 && retries.Remaining.Count() == 3, "near: no piece meets the built one, so no further round");

            retries = new UnchangedRoadRetries(pieces);
            for (int i = 0; i < 4; i++)
            {
                Check(retries.Next(i).SequenceEqual(pieces.Skip(i)), "retry each remaining piece in the next pass");
                retries.MarkTried(pieces[i]);
                retries.MarkBuilt(pieces[i]);
            }
            Check(retries.Next(4).Count == 0 && retries.Remaining.Single() == pieces[4], "cap the retry at four passes");

            retries = new UnchangedRoadRetries(pieces);
            var first = retries.Next(0).Take(3).ToList();
            foreach (var piece in first) retries.MarkTried(piece);
            var pending = new List<List<RoadSubmission>> { pieces.Skip(3).ToList() };
            retries.SplitRefusedBatch(first, pending);
            Check(pending.Count == 3 && pending[0].SequenceEqual(pieces.Take(1)) && pending[1].SequenceEqual(pieces.Skip(1).Take(2)),
                "a refused odd batch must split in order ahead of untouched batches");
            var single = pending[0];
            pending.RemoveAt(0);
            retries.SplitRefusedBatch(single, pending);
            Check(retries.Splits == 1 && pending.Count == 2, "a refused singleton stays pending for alternatives");
            var sibling = pending[0];
            pending.RemoveAt(0);
            retries.SplitRefusedBatch(sibling, pending);
            Check(pending.Count == 3 && pending[0].SequenceEqual(pieces.Skip(1).Take(1))
                && pending[1].SequenceEqual(pieces.Skip(2).Take(1)) && pending[2].SequenceEqual(pieces.Skip(3)),
                "refused halves can reach singletons without disturbing queued batches");
            retries.MarkTried(pending[0][0]);
            retries.MarkBuilt(pending[0][0]);
            Check(retries.Tried == 3 && retries.Accepted == 1, "an accepted child counts once after its parent refused");
            const int deadline = UnchangedRoadRetries.BudgetSeconds;
            Check(!retries.BudgetExpired(deadline - 0.01) && retries.BudgetExpired(deadline),
                "the deadline is shared across rounds");
            Check(retries.Next(deadline).Count == 0 && retries.Remaining.SequenceEqual(pieces.Where((_, i) => i != 1)),
                "hand off failed and untried originals in plan order when time expires");

            retries = new UnchangedRoadRetries(pieces);
            retries.Next(0);
            RefusedAlone(pieces[0]);
            retries.MarkTried(pieces[1]);
            retries.MarkBuilt(pieces[1]);
            RefusedAlone(pieces[2]);
            Check(retries.Next(1).Where(retries.NeedsSoloPreview).SequenceEqual(new[] { pieces[0], pieces[3], pieces[4] }),
                "retry earlier solo refusals and untried pieces, but skip a solo refusal after the last apply");
            retries.MarkTried(pieces[0]);
            retries.MarkBuilt(pieces[0]);
            Check(retries.Next(2).SequenceEqual(pieces.Skip(2)), "a new apply makes all earlier solo refusals eligible again");
            RefusedAlone(pieces[2]);
            RefusedAlone(pieces[3]);
            RefusedAlone(pieces[4]);
            Check(retries.Next(3).Count == 0 && retries.Remaining.SequenceEqual(pieces.Skip(2)),
                "when there is no new apply, leave all solo refusals for the next phase");

            void RefusedAlone(RoadSubmission piece)
            {
                retries.MarkTried(piece);
                retries.SplitRefusedBatch(new List<RoadSubmission> { piece }, new List<List<RoadSubmission>>(), rememberSoloRefusal: true);
            }

            Check(Reasons("").Length == 0, "a clean current preview has no forcing reason");
            Check(Reasons("the game refused it: invalid shape", shape: false).Length == 0, "respect the shape setting");
            Check(Reasons("the game refused it: invalid shape").Single() == RoadsReport.ForcedShapeReason,
                "the strict preview of the actual part supplies the shape reason");
            Check(Reasons("the game refused it: not enough clearance").Single() == RoadsReport.ForcedClearanceReason,
                "the current clearance error supersedes the first-pass shape error");
            Check(Reasons("the game refused it: in water, invalid shape").Length == 0, "water waits for its own pass");
            Check(Reasons("the game refused it: in water, invalid shape", water: true)
                .SequenceEqual(new[] { RoadsReport.ForcedWaterReason, RoadsReport.ForcedShapeReason }), "report both relaxed checks");
            Check(Reasons("the game refused it: exceeds city limits, invalid shape").Length == 0,
                "a mandatory refusal cannot be forced");
            Check(Reasons("the game refused it: invalid shape (on a road or junction next to it)").Length == 0,
                "an unattributed historical reason is insufficient");
            const string neighbour = "the game refused it: invalid shape, overlap existing (on a road or junction next to it)";
            foreach (string highway in new[] { "motorway", "motorway_link", "trunk", "trunk_link", "residential" })
            {
                var firstArm = new RoadSubmission(highway, "a", "a", "road", "left", "join",
                    new RoadPoint(-30, 0), new RoadPoint(-20, 0), new RoadPoint(-10, 0), new RoadPoint(0, 0));
                var continuation = new RoadSubmission(highway + " continuation", "b", "b", "road", "join", "right",
                    new RoadPoint(0, 0), new RoadPoint(10, 0), new RoadPoint(20, 0), new RoadPoint(30, 0));
                var plan = new RoadsPlan(new[] { firstArm, continuation });
                var shared = RoadsRetry.SharedEndpoints(plan.Submissions);
                Check(RoadsReport.OpenEnds(plan, new[] { new RoadRefusal(continuation, neighbour) }) == 1, highway + " has an open end with the old refusal");
                var recovery = RoadsRetry.ForcingReasons(neighbour, shape: true, clearance: true, water: false,
                    isolatedContinuation: RoadsRetry.ContinuesRoad(continuation, shared));
                Check(recovery.SequenceEqual(new[] { RoadsReport.ForcedShapeReason, "built although the game refused it: overlap existing" }),
                    highway + " can relax both checks after the strict singleton retry");
                var before = new ImportReport(new[] { new LayerReport(Layer.Roads, plan.Submissions
                    .Select(p => new ReportEntry(Outcome.Built, p.Feature, ""))) });
                var after = before.WithRoadsRefused(plan, Array.Empty<RoadRefusal>(),
                    recovery.Select(r => new RoadForcing(continuation, r, onNeighbour: true)));
                Check(after.Layers.Single().Entries.Single(e => e.Feature == continuation.Feature) is { Outcome: Outcome.Forced } entry
                    && entry.Reason.Contains(RoadsRetry.NeighbourSuffix.Trim()), highway + " records the forcing reason and its location");
                Check(RoadsReport.OpenEnds(plan, Array.Empty<RoadRefusal>()) == 0, highway + " has no open end when the recovered course applies");
            }
            Check(RoadsRetry.SharedEndpoints(new[] { pieces[0], pieces[1] }).Count == 0, "separate roads are not continuations");
            Check(RoadsRetry.ForcingReasons("the game refused it: an error without a type, overlap existing" + RoadsRetry.NeighbourSuffix,
                shape: true, clearance: true, water: false, isolatedContinuation: true).Single() == "built although the game refused it: overlap existing",
                "an untyped neighbour flag does not justify relaxing any additional check");
            const string propagated = "the game refused it: an error without a type, not enough clearance";
            Check(RoadsRetry.CollisionRefusal(propagated) && RoadsRetry.ForcingReasons(propagated,
                shape: true, clearance: true, water: false, isolatedContinuation: true, checkCourse: true)
                    .SequenceEqual(new[] { RoadsReport.ForcedClearanceReason }),
                "an isolated continuation with a checked course retries the named refusal even if an untyped flag was propagated to its own edge");
            Check(RoadsRetry.ForcingReasons(propagated, shape: true, clearance: true, water: false, checkCourse: true).Count == 0,
                "an untyped flag on a road outside an isolated continuation still prevents forcing");
            Check(RoadsRetry.RepairPriority("motorway_link") < RoadsRetry.RepairPriority("primary")
                && RoadsRetry.RepairPriority("trunk_link") < RoadsRetry.RepairPriority("primary")
                && RoadsRetry.RepairPriority("primary") < RoadsRetry.RepairPriority("residential"), "live repair serves highways and links first, then road class");
            foreach (string error in new[] { "exceeds city limits", "an error without a type", "invalid shape, exceeds city limits" })
                Check(RoadsRetry.ForcingReasons("the game refused it: " + error + RoadsRetry.NeighbourSuffix,
                    shape: true, clearance: true, water: true, isolatedContinuation: true).Count == 0,
                    "a strict neighbour preview still honours " + error);
            var planned = new LayerReport(Layer.Roads, pieces.Select(p => new ReportEntry(Outcome.Built, p.Feature, "")));
            var forcing = Reasons("the game refused it: not enough clearance").Select(reason => new RoadForcing(pieces[1], reason));
            var report = new ImportReport(new[] { planned }).WithRoadsRefused(new RoadsPlan(pieces), Array.Empty<RoadRefusal>(), forcing);
            var entries = report.Layers.Single().Entries;
            Check(entries.Single(e => e.Feature == pieces[0].Feature).Outcome == Outcome.Built, "the unchanged apply stays Built");
            Check(entries.Single(e => e.Feature == pieces[1].Feature).Outcome == Outcome.Forced
                && entries.Single(e => e.Feature == pieces[1].Feature).Reason.Contains(RoadsReport.ForcedClearanceReason),
                "the part actually built with a check off is Forced for the observed reason");

            var secondPiece = new RoadSubmission(pieces[1].Feature, "w1", "p1-second", "road", "b1", "c1",
                new RoadPoint(1, 30), new RoadPoint(1, 40), new RoadPoint(1, 50), new RoadPoint(1, 60));
            var mixedForcing = new[] { new RoadForcing(pieces[1], RoadsReport.ForcedShapeReason),
                new RoadForcing(secondPiece, RoadsReport.ForcedShapeReason), new RoadForcing(secondPiece, RoadsReport.ForcedWaterReason) };
            string note = new ImportReport(new[] { planned }).WithRoadsRefused(new RoadsPlan(pieces.Append(secondPiece)),
                Array.Empty<RoadRefusal>(), mixedForcing).Layers.Single().Entries.Single(e => e.Feature == pieces[1].Feature).Reason;
            Check(note.Contains(RoadsReport.ForcedShapeReason + " (2 of its 2 pieces)")
                && note.Contains(RoadsReport.ForcedWaterReason + " (1 of its 2 pieces)"),
                "each forcing reason counts only the planned pieces refused for that reason");
            string[] order = { "motorway", "motorway_link", "primary", "secondary", "tertiary", "primary_link", "residential", "service" };
            Check(order.Select(RoadsRetry.YieldRank).SequenceEqual(Enumerable.Range(0, order.Length)), "yielding uses source class rank");
            Check(RoadsRetry.YieldRank("trunk") == RoadsRetry.YieldRank("motorway") && RoadsRetry.YieldRank("trunk_link") == RoadsRetry.YieldRank("motorway_link"),
                "trunks and motorways share ranks with their counterparts");
            Check(!RoadsRetry.CanYield("motorway_link", "motorway") && !RoadsRetry.CanYield("trunk_link", "trunk"),
                "highway ramps retain their forcing path even against their mainline");
            Check(!RoadsRetry.CanYield("primary", "primary") && !RoadsRetry.CanYield("secondary", "secondary")
                && !RoadsRetry.CanYield("unclassified", "residential") && !RoadsRetry.CanYield("track", "service"),
                "equal ranks keep the usual forcing path");
            Check(!RoadsRetry.CanYield("primary", "secondary") && !RoadsRetry.CanYield("secondary", "primary_link")
                && RoadsRetry.CanYield("secondary_link", "secondary"), "a through street takes priority over a slip road, even when the slip road was placed first");
            Check(RoadsRetry.CanOmitOverlap("service", false) && !RoadsRetry.CanOmitOverlap("primary", false)
                && !RoadsRetry.CanOmitOverlap("residential", false) && RoadsRetry.CanOmitOverlap("primary", true),
                "service roads may yield outright and other roads must retain a placed stretch");
            int checks = 63 + CheckOverlapGeometry();
            Console.WriteLine("Road placement retry tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int CheckOverlapGeometry()
        {
            RoadSubmission highway = Line("motorway", "a", "b", 0, 0, 60, 0, 1, 7);
            RoadSubmission street = Line("street", "j", "k", 0, 40, 60, 40, 0, 0);
            RoadSubmission parentStart = Line("parent", "merge", "parent-cut", 0, 80, 7, 80, 0, 0);
            RoadSubmission parent = Line("parent", "parent-cut", "parent-end", 7, 80, 80, 80, 0, 0);
            RoadSubmission nearLink = Line("nearLink", "merge", "link-end", 0, 80, 17, 85, 0, 0, 25);
            RoadSubmission farLink = Line("farLink", "merge", "far-end", 0, 80, 50, 85, 0, 0, 25);
            RoadSubmission redundant = Line("redundant", "merge", "parent-end", 0, 80, 80, 80, 0, 0, 25);
            var classes = new Dictionary<string, string>
            {
                ["motorway"] = "motorway", ["under"] = "service", ["on"] = "residential", ["beyond"] = "service",
                ["cross"] = "service", ["street"] = "primary", ["fork"] = "secondary", ["equal"] = "primary",
                ["parent"] = "secondary", ["nearLink"] = "secondary_link", ["farLink"] = "secondary_link",
                ["redundant"] = "secondary_link",
            };
            bool parentHasBothDirections = false;
            var guard = new RoadOverlapGuard(new RoadsPlan(new[] { highway, street, parentStart, parent, nearLink, farLink, redundant }), classes,
                _ => 5, _ => parentHasBothDirections);
            RoadSubmission under = Line("under", "c", "d", 30, -25, 30, 25, 0, 0);
            RoadSubmission on = Line("on", "c", "d", 4, 5, 56, 5, 1, 7);
            RoadSubmission beyond = Line("beyond", "e", "f", 61, 0, 90, 0, 1, 7);
            RoadSubmission crossing = Line("cross", "b", "g", 60, 0, 60, 25, 1, 7);
            Check(Conflict(under) == null, "a geometric footprint crossing with real vertical separation is allowed");
            Check(Conflict(on) == null, "even a highway may not cause the only buildable stretch of a residential way to be lost");
            guard.RememberPlaced(Line("on", "d", "other", 56, 5, 100, 30, 1, 7));
            Check(Conflict(on) == highway, "a planned highway reserves its deck against the part that actually overlaps it");
            Check(Conflict(beyond) == null, "the overlap check does not extend surfaces past the end of a road");
            Check(Conflict(crossing) == null, "ordinary shared-junction outlines are allowed");
            RoadSubmission fork = Line("fork", "j", "l", 0, 40, 60, 45, 0, 0, 20);
            guard.RememberPlaced(street);
            Check(Conflict(fork, true) == null, "the higher-ranked street cannot cause the loss of the only stretch of the other street");
            guard.RememberPlaced(Line("fork", "l", "m", 60, 45, 100, 60, 0, 0));
            Check(Conflict(fork) == null && Conflict(fork, true) == street, "a lower-ranked retry for an acute fork can yield beyond the junction");
            Check(guard.Conflict(fork, true, (piece, _, t) => piece.HeightAt(t), keepGroundConnection: true) == null,
                "an intact forced preview that closes a directed ground connection can keep its course against another surface street");
            Check(guard.Conflict(on, true, (piece, _, t) => piece.HeightAt(t), keepGroundConnection: true) == highway,
                "a directed connection cannot waive the protection of a motorway deck");
            Check(Conflict(Line("fork", "m", "n", 25, 44, 110, 51, 0, 0, 20), true) == null,
                "a retry stretch with a buildable clear portion stays on the forcing path");
            guard.RememberPlaced(Line("equal", "ee", "ef", 0, 45, 60, 45, 0, 0));
            Check(Conflict(street, true) == null, "an already placed equal rank or lower rank cannot veto a main street");
            guard.RememberPlaced(parent);
            guard.RememberPlaced(Line("nearLink", "link-end", "other", 17, 85, 26, 95, 0, 0));
            guard.RememberPlaced(Line("farLink", "far-end", "other", 50, 85, 65, 100, 0, 0));
            Check(Conflict(nearLink, true) == null, "the link's join on an adjacent piece of its parent is still within the junction");
            Check(Conflict(farLink, true) == parent, "contact extending beyond a link's junction can still yield");
            Check(Conflict(redundant, true) == null, "a partly placed parent does not justify omitting the whole link");
            guard.RememberPlaced(parentStart);
            Check(Conflict(redundant, true) == null, "a one-way parent does not prove the link is redundant");
            parentHasBothDirections = true;
            Check(Conflict(redundant, true) == parent, "a link may yield when the placed parent connects both ends");
            Check(Conflict(highway, true) == null, "the collision check cannot refuse a highway");
            return 17;

            RoadSubmission? Conflict(RoadSubmission road, bool forcedCollision = false) =>
                guard.Conflict(road, forcedCollision, (piece, _, t) => piece.HeightAt(t));

            static RoadSubmission Line(string id, string a, string b, double x, double z, double endX, double endZ, int level, double height,
                double minimum = 15)
            {
                RoadPoint At(double t) => new RoadPoint(x + (endX - x) * t, z + (endZ - z) * t);
                return new RoadSubmission(id, id, id + ":" + a + ":" + b, "road", a, b, At(0), At(1d / 3), At(2d / 3), At(1))
                {
                    Level = level, StartHeightMetres = height, EndHeightMetres = height, MinimumLengthMetres = minimum
                };
            }
        }

        private static string[] Reasons(string refusal, bool shape = true, bool water = false) =>
            RoadsRetry.ForcingReasons(refusal, shape, clearance: true, water: water).ToArray();

        private static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
    }
}
