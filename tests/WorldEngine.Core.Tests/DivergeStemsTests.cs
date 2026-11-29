using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket-124: a road leaving another at a shallow angle (an exit ramp off a motorway, a
    /// driveway off a service road) overlaps it for longer than the game can cut back, and the
    /// game refuses the junction as an invalid shape. <see cref="DivergeStems"/> moves the split to
    /// where the two outlines part: the shared stretch is carried by the wider road.
    /// </summary>
    internal static class DivergeStemsTests
    {
        private static readonly GameShape.Net Motorway = GameShape.Net.Road("M", 16, true, 0.5), Ramp = GameShape.Net.Road("L", 8, true, 0.5), Street = GameShape.Net.Road("S", 12, false, 0.5);

        public static int Run()
        {
            int checks = 0;
            checks += AShallowExitFoldsAsMapped();
            checks += TheExitLeavesWhereTheOutlinesPart();
            checks += AnExitTheMotorwayCannotCarryStaysAsMapped();
            checks += ArmsThatNeverPartStayAsMapped();
            Console.WriteLine("Diverge stems tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int AShallowExitFoldsAsMapped()
        {
            IReadOnlyList<GameShape.Fold> folds = GameShape.Predict(Exit(), Nets);
            Check(folds.Any(f => f.Node == "n1"), "a ramp leaving the motorway at 7 degrees folds at the split: " + string.Join(", ", folds));
            return 1;
        }

        private static int TheExitLeavesWhereTheOutlinesPart()
        {
            RoadSubmission[] mapped = Exit();
            var notes = new Dictionary<string, string>();
            IReadOnlyList<RoadSubmission> moved = DivergeStems.Run(mapped, Nets, s => true, OneWay, notes);
            IReadOnlyList<GameShape.Fold> folds = GameShape.Predict(moved, Nets);
            Check(folds.Count == 0, "no fold left: " + string.Join(", ", folds));
            RoadSubmission[] ramp = moved.Where(s => s.SourceId == "c").ToArray();
            RoadSubmission[] motorway = moved.Where(s => s.SourceId == "motorway").ToArray();
            Check(ramp.Length > 0 && ramp.Any(s => s.EndEndpoint == "n3" && s.End.X == 200 && s.End.Z == 35), "the ramp still ends where it was mapped");
            Check(!ramp.Any(s => s.StartEndpoint == "n1"), "the ramp no longer leaves at the mapped split");
            // Driving: from the motorway before the split along the motorway, then onto the ramp, to its end.
            Check(Reaches(moved, "n0", "n3"), "a car on the motorway still reaches the ramp's end");
            Check(Reaches(moved, "n0", "n4"), "and the motorway still runs through");
            RoadSubmission start = ramp.Single(s => !ramp.Any(o => o.EndEndpoint == s.StartEndpoint));
            Check(motorway.Any(s => s.EndEndpoint == start.StartEndpoint) && motorway.Any(s => s.StartEndpoint == start.StartEndpoint), "the ramp leaves from a new split on the motorway");
            double moveMetres = Math.Sqrt(Math.Pow(start.Start.X - 100, 2) + Math.Pow(start.Start.Z, 2));
            Check(moveMetres > 10 && moveMetres < 100, "the split moved along the motorway by a stem's length: " + moveMetres);
            // Its first metres now run on the motorway; past that it keeps within the overlap of its course.
            Check(MaxDeviation(mapped.Single(s => s.SourceId == "c"), ramp.Concat(motorway).ToArray()) < 14, "the ramp keeps near its course (within the overlap)");
            Check(notes.TryGetValue("f:c", out string? note) && note.Contains("motorway"), "the moved ramp is noted, naming the road that carries it: " + string.Join("; ", notes));
            return 9;
        }

        // A two-way street leaving a one-way carriageway cannot share it: traffic back towards the
        // split would have to drive against the carriageway's direction.
        private static int AnExitTheMotorwayCannotCarryStaysAsMapped()
        {
            RoadSubmission[] mapped = Exit();
            IReadOnlyList<RoadSubmission> moved = DivergeStems.Run(mapped, Nets, s => true, s => s.PrefabId == "M", new Dictionary<string, string>());
            Check(moved.Count == mapped.Length && moved.Zip(mapped, (a, b) => ReferenceEquals(a, b)).All(x => x), "a two-way ramp off a one-way motorway stays as mapped");
            moved = DivergeStems.Run(mapped, Nets, s => s.SourceId != "c", OneWay, new Dictionary<string, string>());
            Check(moved.Zip(mapped, (a, b) => ReferenceEquals(a, b)).All(x => x), "a ramp that may not move stays as mapped");
            return 2;
        }

        // Two roads side by side to their next junctions overlap all the way: moving the split does not help.
        private static int ArmsThatNeverPartStayAsMapped()
        {
            RoadSubmission[] pieces =
            {
                S("a", "motorway", "M", "n0", "n1", 0, 0, 100, 0),
                S("b", "motorway", "M", "n1", "n2", 100, 0, 200, 0),
                S("c", "c", "L", "n1", "n3", 100, 0, 200, 6),
                S("d", "d", "S", "n3", "n5", 200, 6, 200, 70),
            };
            IReadOnlyList<RoadSubmission> moved = DivergeStems.Run(pieces, Nets, s => true, OneWay, new Dictionary<string, string>());
            Check(moved.Zip(pieces, (a, b) => ReferenceEquals(a, b)).All(x => x), "arms side by side to their ends stay as mapped");
            return 1;
        }

        /// <summary>
        /// The recorded places: stems cut the model's expected invalid shapes of the road pass; every
        /// source road is still accounted for, and every piece keeps its junctions or leaves by a reported stem.
        /// </summary>
        public static async Task<int> Places()
        {
            int checks = 0;
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Monaco })
                checks += await Place(place);
            return checks;
        }

        private static async Task<int> Place(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            Func<RoadSubmission, GameShape.Net> nets = GameShape.Nets(catalogue);
            async Task<(IReadOnlyList<RoadSubmission> Pieces, ImportReport Report)> Plan(bool stems)
            {
                ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
                {
                    RoadCatalogue = catalogue, RoadRetryPause = TimeSpan.Zero, DetailLevel = DetailLevel.Everything, CommonStems = stems, RepairFolds = false
                }, recorded, null, CancellationToken.None);
                return (result.Plan.Roads?.Submissions ?? throw new Exception(place.Name + ": no roads planned"), result.Report);
            }
            var (mapped, mappedReport) = await Plan(false);
            var (stemmed, stemmedReport) = await Plan(true);
            int before = GameShape.Predict(mapped, nets).Count, after = GameShape.Predict(stemmed, nets).Count;
            Console.WriteLine(place.Name + ": expected invalid shapes of the road pass with stems " + before + " -> " + after + "; pieces " + mapped.Count + " -> " + stemmed.Count);
            Check(after < before, place.Name + ": fewer expected invalid shapes: " + before + " -> " + after);
            LayerReport a = mappedReport.Layers.Single(l => l.Layer == Layer.Roads), b = stemmedReport.Layers.Single(l => l.Layer == Layer.Roads);
            Check(a.Entries.Sum(e => e.Count) == b.Entries.Sum(e => e.Count), place.Name + ": every source road is still accounted for");
            var noted = new HashSet<string>(b.Entries.Where(e => e.Reason.Contains("where the two outlines part")).Select(e => e.Feature), StringComparer.Ordinal);
            Check(noted.Count > 0, place.Name + ": roads given a stem are reported as approximated");
            noted.UnionWith(b.Entries.Where(e => e.Reason.Contains("its wide fork was trimmed")
                || e.Reason.Contains("to share the junction at the end of a wide fork")
                || e.Reason.Contains("to the shared junction where their outlines separate")).Select(e => e.Feature));
            var repaired = new HashSet<string>(b.Entries.Where(e => e.Outcome == Outcome.Approximated
                && (e.Reason.Contains("than mapped so the two roads do not overlap")
                    || e.Reason.Contains("before the roads split so they do not overlap"))).Select(e => e.Feature), StringComparer.Ordinal);
            var repairedJunctions = new HashSet<string>(stemmed.Where(s => repaired.Contains(s.Feature))
                .SelectMany(SubmissionBatches.Endpoints).Where(n => n.StartsWith("join-repair:", StringComparison.Ordinal)), StringComparer.Ordinal);
            var ends = new HashSet<string>(mapped.Select(s => s.PieceId + "|" + s.StartEndpoint + "|" + s.EndEndpoint), StringComparer.Ordinal);
            var unexplained = stemmed.Where(s => !ends.Contains(s.PieceId + "|" + s.StartEndpoint + "|" + s.EndEndpoint)
                && !noted.Contains(s.Feature) && !s.StartEndpoint.StartsWith("stem:", StringComparison.Ordinal)
                && !s.EndEndpoint.StartsWith("stem:", StringComparison.Ordinal) && !repaired.Contains(s.Feature)
                && !SubmissionBatches.Endpoints(s).Any(repairedJunctions.Contains)).ToArray();
            Check(unexplained.Length == 0, place.Name + ": every junction change is reported: "
                + string.Join(", ", unexplained.Take(5).Select(s => s.PieceId + " at " + s.StartEndpoint + " / " + s.EndEndpoint)));
            return 4;
        }
        private static GameShape.Net Nets(RoadSubmission s) => s.PrefabId == "M" ? Motorway : s.PrefabId == "L" ? Ramp : Street;
        private static bool OneWay(RoadSubmission s) => s.PrefabId != "S";

        // A one-way motorway n0 -> n1 -> n2 -> n4 and a one-way exit ramp leaving it at n1 at 7 degrees,
        // curving away to a street at n3. The motorway has another node 40 m past the split (OSM
        // often puts one at the gore), too short to absorb the overlap.
        private static RoadSubmission[] Exit() => new[]
        {
            S("a", "motorway", "M", "n0", "n1", 0, 0, 100, 0),
            S("b", "motorway", "M", "n1", "n2", 100, 0, 140, 0),
            S("e", "motorway", "M", "n2", "n4", 140, 0, 400, 0),
            new RoadSubmission("f:c", "c", "c", "L", "n1", "n3", new RoadPoint(100, 0), new RoadPoint(130, 3.7), new RoadPoint(170, 15), new RoadPoint(200, 35)),
            S("d", "d", "S", "n3", "n5", 200, 35, 200, 100),
        };

        private static bool Reaches(IReadOnlyList<RoadSubmission> pieces, string from, string to)
        {
            var seen = new HashSet<string> { from };
            var queue = new Queue<string>(seen);
            while (queue.Count > 0)
            {
                string n = queue.Dequeue();
                if (n == to) return true;
                foreach (RoadSubmission s in pieces)
                {
                    if (s.StartEndpoint == n && seen.Add(s.EndEndpoint)) queue.Enqueue(s.EndEndpoint);
                    if (!OneWay(s) && s.EndEndpoint == n && seen.Add(s.StartEndpoint)) queue.Enqueue(s.StartEndpoint);
                }
            }
            return false;
        }

        // The largest distance from the mapped curve's points (past where the new pieces begin) to the new pieces.
        private static double MaxDeviation(RoadSubmission mapped, IReadOnlyList<RoadSubmission> now)
        {
            double worst = 0;
            for (int i = 0; i <= 32; i++)
            {
                RoadPoint p = At(mapped, i / 32d);
                double best = double.MaxValue;
                foreach (RoadSubmission s in now)
                    for (int k = 0; k <= 32; k++)
                    {
                        RoadPoint q = At(s, k / 32d);
                        best = Math.Min(best, Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Z - q.Z) * (p.Z - q.Z)));
                    }
                worst = Math.Max(worst, best);
            }
            return worst;
        }

        private static RoadPoint At(RoadSubmission s, double t)
        {
            double u = 1 - t;
            return new RoadPoint(u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
        }

        private static RoadSubmission S(string id, string source, string prefab, string a, string b, double ax, double az, double bx, double bz) =>
            new RoadSubmission("f:" + source, source, id, prefab, a, b, new RoadPoint(ax, az), new RoadPoint(ax + (bx - ax) / 3, az + (bz - az) / 3),
                new RoadPoint(ax + 2 * (bx - ax) / 3, az + 2 * (bz - az) / 3), new RoadPoint(bx, bz));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
