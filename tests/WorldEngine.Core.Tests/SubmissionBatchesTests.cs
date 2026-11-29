using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// How the Mod groups planned pieces into the batches it previews in the game (ticket #82):
    /// pieces of one batch never meet, so every piece the game flags shows in the first preview and
    /// a batch costs at most two; and, through <see cref="BatchSimulation"/>, how many previews and
    /// frames a San Francisco-sized network needs before and after.
    /// </summary>
    internal static class SubmissionBatchesTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += PiecesOfABatchNeverMeet();
            checks += PlanOrderIsKeptWhereNothingMeets();
            checks += ExtraKeysKeepPiecesApart();
            checks += PiecesNamedLastComeAfterTheRest();
            checks += BatchesAreLargerWithTheCullPatchOnly();
            checks += CollisionsGoAloneWithoutSplittingIndependentBystanders();
            checks += ASanFranciscoSizedNetworkNeedsAThirdOfThePreviews();
            Console.WriteLine("Submission batches tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int PiecesOfABatchNeverMeet()
        {
            List<RoadSubmission> grid = Grid(20, 20);
            IReadOnlyList<IReadOnlyList<RoadSubmission>> batches = SubmissionBatches.Plan(grid, 16);
            Check(batches.SelectMany(b => b).Count() == grid.Count && batches.SelectMany(b => b).Distinct().Count() == grid.Count, "every piece is in exactly one batch");
            Check(batches.All(b => b.Count >= 1 && b.Count <= 16), "no batch is empty or larger than 16");
            Check(batches.All(b => b.SelectMany(SubmissionBatches.Endpoints).Distinct(StringComparer.Ordinal).Count() == 2 * b.Count),
                "no two pieces of a batch share an endpoint");
            // The batches stay nearly full: at most the open window of batches is left part full.
            Check(batches.Count <= grid.Count / 16 + 8, "the batches are nearly full: " + batches.Count + " for " + grid.Count + " pieces");
            Check(batches[0][0] == grid[0], "the first planned piece goes first");
            return 5;
        }

        private static int PlanOrderIsKeptWhereNothingMeets()
        {
            var apart = Enumerable.Range(0, 50).Select(i => Piece("p" + i, "a" + i, "b" + i, i * 10, 0, i * 10 + 5, 0)).ToList();
            IReadOnlyList<IReadOnlyList<RoadSubmission>> batches = SubmissionBatches.Plan(apart, 16);
            Check(batches.Select(b => b.Count).SequenceEqual(new[] { 16, 16, 16, 2 }), "pieces that meet nothing fill the batches in turn");
            Check(batches.SelectMany(b => b).SequenceEqual(apart), "in plan order");
            return 2;
        }

        private static int ExtraKeysKeepPiecesApart()
        {
            // Four pieces apart from each other whose ends join the same road between its ends: one per batch.
            var joins = Enumerable.Range(0, 4).Select(i => Piece("j" + i, "s" + i, "e" + i, i, 0, i, 5)).ToList();
            IReadOnlyList<IReadOnlyList<RoadSubmission>> batches = SubmissionBatches.Plan(joins, 16, s => SubmissionBatches.Endpoints(s).Concat(new[] { "road:r1" }));
            Check(batches.Count == 4 && batches.All(b => b.Count == 1), "pieces sharing a key are never in one batch");
            return 1;
        }

        private static int PiecesNamedLastComeAfterTheRest()
        {
            List<RoadSubmission> grid = Grid(6, 6);
            var last = new HashSet<RoadSubmission>(grid.Where((s, i) => i % 5 == 0));
            IReadOnlyList<IReadOnlyList<RoadSubmission>> batches = SubmissionBatches.Plan(grid, 8, last: last);
            List<RoadSubmission> order = batches.SelectMany(b => b).ToList();
            int firstLast = order.FindIndex(last.Contains);
            Check(order.Skip(firstLast).All(last.Contains) && order.Take(firstLast).All(s => !last.Contains(s)), "the pieces named last follow every other piece");
            Check(batches.All(b => b.All(last.Contains) || b.All(s => !last.Contains(s))), "and are never mixed into a batch with the rest");
            return 2;
        }

        private static int BatchesAreLargerWithTheCullPatchOnly()
        {
            Check(SubmissionBatches.Size(cullPatchActive: true) == 128, "128 pieces a batch with the road-cull patch");
            Check(SubmissionBatches.Size(cullPatchActive: false) == 64, "64 without it, as the cull-list guard was measured with");
            return 2;
        }

        private static int CollisionsGoAloneWithoutSplittingIndependentBystanders()
        {
            var pieces = Enumerable.Range(0, 5).Select(i => Piece("p" + i, "a" + i, "b" + i,
                i * 300, 0, i * 300 + 30, 0)).ToList();
            var collisions = new HashSet<RoadSubmission> { pieces[0], pieces[3] };
            var split = SubmissionBatches.IsolateCollisionRefusals(pieces, collisions, _ => 8, SubmissionBatches.Endpoints);
            Check(split.Select(b => b.Count).SequenceEqual(new[] { 1, 2, 1, 1 }) && split.SelectMany(b => b).SequenceEqual(pieces),
                "send isolated collisions to a solo preview and keep contiguous bystanders together in order");
            Check(SubmissionBatches.IsolateCollisionRefusals(pieces, collisions, _ => 8, _ => new[] { "shared existing road" }).Count == 0,
                "a shared live road requires ordinary bisection");
            pieces[1] = Piece("near", "separate-a", "separate-b", 25, 12, 55, 12);
            Check(SubmissionBatches.IsolateCollisionRefusals(pieces, collisions, _ => 8, SubmissionBatches.Endpoints).Count == 0,
                "nearby footprints require ordinary bisection even with different endpoints");
            return 3;
        }

        // San Francisco "Everything" (the owner's run 2026-11-12): 20,457 path pieces, 37% set aside in the
        // first pass, 6,412 previews over 24 min 23 s. A grid of the same size with the same share
        // flagged, before (plan order, 64 a batch, 5 frames a preview) and after (batches whose
        // pieces never meet, 128 a batch, 2 frames an applied preview, 1 a re-submission).
        private static int ASanFranciscoSizedNetworkNeedsAThirdOfThePreviews()
        {
            List<RoadSubmission> paths = Grid(102, 101);
            Check(Math.Abs(paths.Count - 20457) < 300, "the grid is San Francisco-sized: " + paths.Count + " pieces");
            HashSet<RoadSubmission> flagged = BatchSimulation.Flag(paths, 7576d / 20457d, seed: 82);
            BatchSimulation.Result before = BatchSimulation.Before(paths, BatchSimulation.OnePerTouchingGroup(flagged));
            BatchSimulation.Result after = BatchSimulation.After(paths, BatchSimulation.OnePerTouchingGroup(flagged), cullPatchActive: true);
            Console.WriteLine("  simulated San Francisco paths: before " + before + "; after " + after);
            foreach (BatchSimulation.Result r in new[] { before, after })
            {
                Check(r.Built + r.SetAside == paths.Count, "every piece is built or set aside once: " + r);
                Check(r.SetAside == flagged.Count, "exactly the flagged pieces are set aside: " + r);
                Check(r.ForcedBuilt == r.SetAside, "every piece set aside is handed over once in the second pass: " + r);
            }
            Check(after.Previews * 3 <= before.Previews, "a third of the previews or fewer: " + before.Previews + " -> " + after.Previews);
            Check(after.Frames * 5 <= before.Frames, "a fifth of the frames or fewer: " + before.Frames + " -> " + after.Frames);
            // Even if the game showed every flag of a batch at once already, the new batches are no worse.
            BatchSimulation.Result allBefore = BatchSimulation.Before(paths, BatchSimulation.AllAtOnce(flagged));
            BatchSimulation.Result allAfter = BatchSimulation.After(paths, BatchSimulation.AllAtOnce(flagged), cullPatchActive: true);
            Console.WriteLine("  if the game showed every flag at once: before " + allBefore + "; after " + allAfter);
            Check(allAfter.Previews <= allBefore.Previews && allAfter.Frames < allBefore.Frames, "fewer previews and frames either way");
            return 2 * 3 + 4;
        }

        /// <summary>
        /// "batches &lt;place&gt;": plans a recorded place at Everything with every Layer and simulates its
        /// ground roads and ground paths before and after, flagged at the share the owner's San Francisco
        /// run set aside (roads 1,956 of 26,596; paths 7,576 of 20,457): pieces the shape model
        /// predicts at its measured precision (54%, Monaco), the rest at random.
        /// </summary>
        public static async System.Threading.Tasks.Task<int> Place(string name)
        {
            TestPlace place = new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam, TestPlaces.MountHoreb, TestPlaces.Yosemite, TestPlaces.Monaco }
                .Single(p => p.Name == name);
            var request = new ImportRequest(place.Latitude, place.Longitude, (Layer[])Enum.GetValues(typeof(Layer)), place.MapSizeMetres)
            {
                RoadCatalogue = RailTests.FixtureCatalogue(), DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero
            };
            ImportResult planned = await ImportPlanner.PlanAsync(request, new RecordedSourceData(TestPlaces.RecordingFolder(place)), null, System.Threading.CancellationToken.None);
            List<RoadSubmission> roads = planned.Plan.Roads?.Submissions.Where(s => s.Level == 0).ToList() ?? new List<RoadSubmission>();
            List<RoadSubmission> paths = planned.Plan.Paths?.Network.Submissions.Where(s => s.Level == 0).ToList() ?? new List<RoadSubmission>();
            Func<RoadSubmission, double> width = ShapeModel.Widths(request.RoadCatalogue!);
            var predicted = new HashSet<RoadSubmission>(ShapeModel.Predict(roads.Concat(paths).ToList(), width).Select(f => f.Piece));
            var joins = (planned.Plan.Paths?.Attachments ?? Array.Empty<PathAttachment>()).ToDictionary(a => a.Endpoint, a => "road:" + a.Road.PieceId, StringComparer.Ordinal);
            Func<RoadSubmission, IEnumerable<string>> pathKeys = s => SubmissionBatches.Endpoints(s).Concat(SubmissionBatches.Endpoints(s).Where(joins.ContainsKey).Select(e => joins[e]));
            foreach (var (what, pieces, share, keys) in new[] { ("roads", roads, 1956d / 26596d, (Func<RoadSubmission, IEnumerable<string>>?)null), ("paths", paths, 7576d / 20457d, pathKeys) })
            {
                if (pieces.Count == 0) continue;
                HashSet<RoadSubmission> flagged = FlagWithModel(pieces, predicted, share, seed: 82);
                Console.WriteLine(place.Name + " " + what + ": " + pieces.Count + " ground pieces, " + flagged.Count + " flagged (" + pieces.Count(predicted.Contains) + " predicted by the shape model)");
                foreach (var (model, game) in new[] { ("one flag per touching flagged group", BatchSimulation.OnePerTouchingGroup(flagged)),
                    ("one flag per joined group", BatchSimulation.OnePerJoinedGroup(flagged)), ("every flag at once", BatchSimulation.AllAtOnce(flagged)) })
                {
                    BatchSimulation.Result before = BatchSimulation.Before(pieces, game);
                    BatchSimulation.Result after = BatchSimulation.After(pieces, game, cullPatchActive: true, keys: keys);
                    BatchSimulation.Result suspectsLast = BatchSimulation.After(pieces, game, cullPatchActive: true, keys: keys, last: predicted);
                    Console.WriteLine("  game model: " + model);
                    Console.WriteLine("    before: " + before + "; set aside per discarded preview 1..5+: " + string.Join(" ", before.SetAsidePerDiscard.Skip(1)));
                    Console.WriteLine("    after:  " + after + "; set aside per discarded preview 1..5+: " + string.Join(" ", after.SetAsidePerDiscard.Skip(1)));
                    Console.WriteLine("    after, predicted pieces last: " + suspectsLast);
                }
            }
            return 0;
        }

        // A share of the pieces: of the shape model's predictions as many as its precision gives, the rest at random.
        private static HashSet<RoadSubmission> FlagWithModel(List<RoadSubmission> pieces, HashSet<RoadSubmission> predicted, double share, int seed)
        {
            var random = new Random(seed);
            int target = (int)Math.Round(share * pieces.Count);
            var flagged = new HashSet<RoadSubmission>(pieces.Where(predicted.Contains).OrderBy(_ => random.Next()).Take(Math.Min(target, (int)Math.Round(0.54 * pieces.Count(predicted.Contains)))));
            foreach (RoadSubmission s in pieces.Where(s => !predicted.Contains(s)).OrderBy(_ => random.Next()))
            {
                if (flagged.Count >= target) break;
                flagged.Add(s);
            }
            return flagged;
        }

        /// <summary>A grid of streets, each a chain of pieces, planned street by street (rows, then columns).</summary>
        internal static List<RoadSubmission> Grid(int columns, int rows)
        {
            var result = new List<RoadSubmission>();
            string Node(int x, int z) => "n" + x.ToString(CultureInfo.InvariantCulture) + "_" + z.ToString(CultureInfo.InvariantCulture);
            for (int z = 0; z < rows; z++)
                for (int x = 0; x + 1 < columns; x++)
                    result.Add(Piece("h" + x + "_" + z, Node(x, z), Node(x + 1, z), x * 50, z * 50, (x + 1) * 50, z * 50));
            for (int x = 0; x < columns; x++)
                for (int z = 0; z + 1 < rows; z++)
                    result.Add(Piece("v" + x + "_" + z, Node(x, z), Node(x, z + 1), x * 50, z * 50, x * 50, (z + 1) * 50));
            return result;
        }

        private static RoadSubmission Piece(string id, string from, string to, double x0, double z0, double x1, double z1)
        {
            var a = new RoadPoint(x0, z0); var d = new RoadPoint(x1, z1);
            var b = new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3); var c = new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3);
            return new RoadSubmission("path " + id, "test:" + id, id, "PathwayPrefab:Pavement Path", from, to, a, b, c, d);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException("Submission batches check failed: " + what);
        }
    }
}
