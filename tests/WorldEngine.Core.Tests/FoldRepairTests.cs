using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket-125: a piece shorter than the cut its junction needs folds (the game cuts each end back
    /// until the outlines clear, both cuts capped at 0.99 of the edge: Game.Net.GeometrySystem).
    /// <see cref="FoldRepair"/> lengthens it through the plain node at its other end, or narrows it,
    /// and keeps a repair only where <see cref="GameShape"/> expects fewer folds.
    /// </summary>
    internal static class FoldRepairTests
    {
        private static readonly GameShape.Net Street = GameShape.Net.Road("S", 12, false, 0.5), Alley = GameShape.Net.Road("A", 8, false, 0.5), Path = GameShape.Net.Road("P", 3, false, 0.5);

        public static int Run()
        {
            int checks = 0;
            checks += AShortPieceAtASharpJunctionFoldsAsMapped();
            checks += ALocalPredictionKeepsTheNeighbouringOutlines();
            checks += TheShortPieceRunsOnThroughThePlainNode();
            checks += APlainNodeBetweenTwoRoadsMovesAlongTheNext();
            checks += OneWayPiecesMeetingHeadToHeadStayAsMapped();
            checks += APieceWithoutAPlainNodeTakesANarrowerAllowedType();
            Console.WriteLine("Fold repair tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int AShortPieceAtASharpJunctionFoldsAsMapped()
        {
            IReadOnlyList<GameShape.Fold> folds = GameShape.Predict(Fork(), Nets);
            Check(folds.Any(f => f.Node == "n1" && f.Piece.PieceId == "p"), "the 15 m alley piece leaving the street at 25 degrees folds there: " + string.Join(", ", folds));
            return 1;
        }

        private static int ALocalPredictionKeepsTheNeighbouringOutlines()
        {
            RoadSubmission[] network = Fork();
            var judged = new HashSet<RoadSubmission>(network.Where(s => s.PieceId == "p"));
            (RoadSubmission Piece, GameShape.Part Part, double X, double Z) Result(GameShape.Fold fold) => (fold.Piece, fold.Part, fold.X, fold.Z);
            var expected = GameShape.Predict(network, Nets).Where(f => judged.Contains(f.Piece)).Select(Result).ToArray();
            var local = GameShape.PredictLocal(network, judged, Nets, null).Select(Result).ToArray();
            Check(expected.Length > 0 && local.SequenceEqual(expected), "local prediction finds the same fold with neighbouring outlines present");
            return 1;
        }

        // The alley's two pieces become one through the plain node: long enough for the cut, same course and ends.
        private static int TheShortPieceRunsOnThroughThePlainNode()
        {
            RoadSubmission[] mapped = Fork();
            var notes = new Dictionary<string, string>();
            IReadOnlyList<RoadSubmission> repaired = FoldRepair.Run(mapped, Nets, s => true, OneWay, notes);
            IReadOnlyList<GameShape.Fold> folds = GameShape.Predict(repaired, Nets);
            Check(folds.Count == 0, "no fold left: " + string.Join(", ", folds) + " (before: " + string.Join(", ", GameShape.Predict(mapped, Nets)) + "; pieces " + string.Join(" | ", repaired) + ")");
            RoadSubmission[] alley = repaired.Where(s => s.SourceId == "alley").ToArray();
            Check(alley.Length == 1 && alley[0].StartEndpoint == "n1" && alley[0].EndEndpoint == "n9", "the alley runs from the junction to its dead end in one piece");
            Check(alley[0].Start.X == 100 && alley[0].Start.Z == 0 && Math.Abs(alley[0].End.Z - 115 * Math.Sin(25 * Math.PI / 180)) < 1e-9, "its ends stay where they were mapped");
            Check(repaired.Count(s => s.SourceId == "street") == 2, "the street is untouched");
            return 4;
        }

        // Two different roads meet at the plain node: each keeps a piece; the node moves along the second.
        private static int APlainNodeBetweenTwoRoadsMovesAlongTheNext()
        {
            RoadSubmission[] mapped = Fork();
            RoadSubmission q = mapped[3];
            mapped[3] = S("q", "lane", "A", "j", "n9", q.Start.X, q.Start.Z, q.End.X, q.End.Z);
            var notes = new Dictionary<string, string>();
            IReadOnlyList<RoadSubmission> repaired = FoldRepair.Run(mapped, Nets, s => true, OneWay, notes, s => 16.3);
            Check(!GameShape.Predict(repaired, Nets).Any(f => f.Piece.SourceId == "alley"), "the alley no longer folds");
            RoadSubmission alley = repaired.Single(s => s.SourceId == "alley"), lane = repaired.Single(s => s.SourceId == "lane");
            Check(alley.StartEndpoint == "n1" && alley.EndEndpoint == "j" && lane.StartEndpoint == "j" && lane.EndEndpoint == "n9", "both roads keep a piece, meeting at the plain node");
            double moved = Math.Sqrt(Math.Pow(alley.End.X - q.Start.X, 2) + Math.Pow(alley.End.Z - q.Start.Z, 2));
            Check(moved > 10 && alley.End.X == lane.Start.X && alley.End.Z == lane.Start.Z, "the plain node moved along the lane: " + moved);
            Check(lane.End.X == q.End.X && lane.End.Z == q.End.Z && RoadsLength(lane) >= 16.3, "the lane keeps its far end and its minimum length");
            Check(notes.ContainsKey("f:alley") && notes.ContainsKey("f:lane") && notes["f:alley"].Contains("lane"), "both roads are noted: " + string.Join("; ", notes));
            return 5;
        }

        // Two one-way pieces pointing at each other never become one piece: that would reverse one (ticket-120).
        private static int OneWayPiecesMeetingHeadToHeadStayAsMapped()
        {
            RoadSubmission[] mapped = Fork();
            RoadSubmission q = mapped[3];
            mapped[3] = S("q", "alley", "A", "n9", "j", q.End.X, q.End.Z, q.Start.X, q.Start.Z);
            var notes = new Dictionary<string, string>();
            IReadOnlyList<RoadSubmission> repaired = FoldRepair.Run(mapped, Nets, s => true, s => s.SourceId == "alley", notes);
            Check(ReferenceEquals(repaired, mapped) && notes.Count == 0, "the head-to-head one-way pieces stay as mapped: " + string.Join(" | ", repaired));
            return 1;
        }

        // The piece beyond the plain node may not move (say it lies beneath a deck): the alley takes the narrower type its road allows.
        private static int APieceWithoutAPlainNodeTakesANarrowerAllowedType()
        {
            RoadSubmission[] mapped = Fork(25, 22);
            var notes = new Dictionary<string, string>();
            IReadOnlyList<RoadSubmission> repaired = FoldRepair.Run(mapped, Nets, s => s.PieceId != "q", OneWay, notes, null, s => s.PrefabId == "A" ? new[] { "P" } : Array.Empty<string>());
            RoadSubmission p = repaired.Single(s => s.PieceId == "p");
            Check(p.PrefabId == "P" && p.StartEndpoint == "n1" && p.EndEndpoint == "j", "the short alley piece keeps its ends and takes the path type: " + p + " folds before " + string.Join(", ", GameShape.Predict(mapped, Nets)) + " with P " + string.Join(", ", GameShape.Predict(mapped.Select(s => s.PieceId == "p" ? S("p", "alley", "P", s.StartEndpoint, s.EndEndpoint, s.Start.X, s.Start.Z, s.End.X, s.End.Z) : s).ToArray(), Nets)));
            Check(!GameShape.Predict(repaired, Nets).Any(f => f.Piece.PieceId == "p"), "it no longer folds: " + string.Join(", ", GameShape.Predict(repaired, Nets)) + " before " + string.Join(", ", GameShape.Predict(mapped, Nets)));
            Check(notes.ContainsKey("f:alley") && repaired.Single(s => s.PieceId == "q").PrefabId == "A", "it is noted; the long piece keeps its type");
            return 3;
        }

        private static double RoadsLength(RoadSubmission s) => ShapeModel.LengthOf(s);

        // Recorded places: the repair leaves fewer expected folds, every source road accounted for, and repaired roads reported.
        public static async System.Threading.Tasks.Task<int> Places()
        {
            int checks = 0;
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Monaco })
                checks += await Place(place);
            return checks;
        }

        private static async System.Threading.Tasks.Task<int> Place(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            Func<RoadSubmission, GameShape.Net> nets = GameShape.Nets(catalogue, FoldRepair.DefaultNodeOffsetMetres);
            async System.Threading.Tasks.Task<(IReadOnlyList<RoadSubmission> Pieces, ImportReport Report)> Plan(bool repair)
            {
                ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
                {
                    RoadCatalogue = catalogue, RoadRetryPause = TimeSpan.Zero, DetailLevel = DetailLevel.Everything, RepairFolds = repair
                }, recorded, null, System.Threading.CancellationToken.None);
                return (result.Plan.Roads?.Submissions ?? throw new Exception(place.Name + ": no roads planned"), result.Report);
            }
            var (mapped, mappedReport) = await Plan(false);
            var (repaired, repairedReport) = await Plan(true);
            int before = GameShape.Predict(mapped, nets).Count, after = GameShape.Predict(repaired, nets).Count;
            Console.WriteLine(place.Name + ": expected folds with the fold repair " + before + " -> " + after + "; pieces " + mapped.Count + " -> " + repaired.Count);
            Check(after < before, place.Name + ": fewer expected folds: " + before + " -> " + after);
            LayerReport a = mappedReport.Layers.Single(l => l.Layer == Layer.Roads), b = repairedReport.Layers.Single(l => l.Layer == Layer.Roads);
            Check(a.Entries.Sum(e => e.Count) == b.Entries.Sum(e => e.Count), place.Name + ": every source road is still accounted for");
            Check(b.Entries.Any(e => e.Reason.Contains("so that the game can shape the junction")), place.Name + ": repaired roads are reported as approximated");
            return 3;
        }

        private static GameShape.Net Nets(RoadSubmission s) => s.PrefabId == "A" ? Alley : s.PrefabId == "P" ? Path : Street;
        private static bool OneWay(RoadSubmission s) => false;

        // A street n0 -> n1 -> n2 along x; an alley leaves it at n1 at 25 degrees: a 15 m piece to a plain
        // node j (OSM split the alley there), then 100 m on in the same direction to a dead end n9.
        private static RoadSubmission[] Fork(double degrees = 25, double first = 15)
        {
            double c = Math.Cos(degrees * Math.PI / 180), s = Math.Sin(degrees * Math.PI / 180);
            return new[]
            {
                S("a", "street", "S", "n0", "n1", 0, 0, 100, 0),
                S("b", "street", "S", "n1", "n2", 100, 0, 200, 0),
                S("p", "alley", "A", "n1", "j", 100, 0, 100 + first * c, first * s),
                S("q", "alley", "A", "j", "n9", 100 + first * c, first * s, 100 + (first + 100) * c, (first + 100) * s),
            };
        }

        internal static RoadSubmission S(string id, string source, string prefab, string a, string b, double ax, double az, double bx, double bz, string? name = null) =>
            new RoadSubmission("f:" + source, source, id, prefab, a, b, new RoadPoint(ax, az), new RoadPoint(ax + (bx - ax) / 3, az + (bz - az) / 3),
                new RoadPoint(ax + 2 * (bx - ax) / 3, az + 2 * (bz - az) / 3), new RoadPoint(bx, bz), name ?? source);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
