using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    internal static class ShapeVsGame
    {
        public static async Task<int> Run(string[] args)
        {
            TestPlace? place = args.FirstOrDefault() switch
            {
                "atlanta" => TestPlaces.Atlanta,
                "honolulu-city" => TestPlaces.HonoluluCity,
                "san-francisco" => TestPlaces.SanFrancisco,
                _ => null
            };
            if (place == null || args.Length < 5 || args.Length % 2 == 0 || args[1] != "--cache" || args[3] != "--game-report") return Usage();
            string? placementFlags = null, built = null;
            for (int i = 5; i < args.Length; i += 2)
            {
                if (args[i] == "--placement-flags" && placementFlags == null) placementFlags = args[i + 1];
                else if (args[i] == "--built" && built == null) built = args[i + 1];
                else return Usage();
            }

            var game = ReadWays(args[4]);
            ISourceData source = new RecordedSourceData(args[2], allowSameArea: true);
            var (net, result, request) = await DrivabilityTests.Plan(place, source, gameSettings: true);
            RoadsPlan plan = result.Plan.Roads!;
            var pieces = plan.Submissions;
            Console.WriteLine(DrivabilityTests.ClearanceClasses(plan, net));
            var nets = GameShape.Nets(request.RoadCatalogue!, 0.5);
            Func<double, double, double>? ground = result.Plan.Terrain is TerrainPlan terrain ? terrain.HeightAt : null;
            var folds = GameShape.Predict(pieces, nets, null, ground);
            var predicted = folds.Select(f => f.Piece.SourceId).ToHashSet(StringComparer.Ordinal);
            var misses = game.Except(predicted).ToHashSet(StringComparer.Ordinal);
            var falseAlarms = predicted.Except(game).ToHashSet(StringComparer.Ordinal);
            int hits = game.Count - misses.Count;
            var plannedWays = pieces.Select(p => p.SourceId).ToHashSet(StringComparer.Ordinal);
            Console.WriteLine(FormattableString.Invariant(
                $"{place.Name}: {plan.Source}, {pieces.Count} pieces, {folds.Count} predicted folds; game {game.Count} ways, model {predicted.Count} ways"));
            Console.WriteLine(FormattableString.Invariant(
                $"hits {hits}, misses {misses.Count} ({misses.Count(w => !plannedWays.Contains(w))} absent from plan), false alarms {falseAlarms.Count}"));
            Console.WriteLine($"recall {Percent(hits, game.Count)}, precision {Percent(hits, predicted.Count)}");
            var legacy = CourseConnections.Predict(pieces, request.RoadCatalogue!, ground, allowOverlapConnections: true);
            var explicitRoads = CourseConnections.Predict(pieces, request.RoadCatalogue!, ground, allowOverlapConnections: false);
            var legacyWays = CheckConnections("Legacy placement", legacy);
            CheckConnections("Explicit Roads placement", explicitRoads);
            Console.WriteLine($"Explicit cut estimates: {explicitRoads.LengthCuts.Count} length, {explicitRoads.TurnCuts.Count} turn, {explicitRoads.TerrainCuts.Count} terrain");
            Console.WriteLine($"Legacy same-batch footprint contacts ignored: {legacy.SameBatchContacts}");
            if (game.Count != 0 && !game.Overlaps(plannedWays))
            {
                Console.Error.WriteLine("No game-flagged way exists in the replay. Check that the cache uses the same road source as the Import.");
                return 1;
            }
            var previewFolds = new Dictionary<RoadSubmission, (GameShape.Fold[] Folds, int Batch)>();
            var previews = PreviewGround(pieces, nets, ground, previewFolds);
            var staged = previews.Select(p => p.SourceId)
                .Concat(folds.Where(f => f.Piece.Level != 0).Select(f => f.Piece.SourceId)).ToHashSet(StringComparer.Ordinal);
            int stagedHits = staged.Count(game.Contains);
            Console.WriteLine($"Ground previews + final raised/lowered geometry: {stagedHits} hits, {game.Count - stagedHits} misses, {staged.Count - stagedHits} false alarms; "
                + $"recall {Percent(stagedHits, game.Count)}, precision {Percent(stagedHits, staged.Count)}");
            var cutPreviews = PreviewGround(pieces, nets, ground, placement: explicitRoads);
            var cutStaged = cutPreviews.Select(p => p.SourceId)
                .Concat(GameShape.Predict(explicitRoads.Pieces, nets, null, ground).Where(f => f.Piece.Level != 0).Select(f => f.Piece.SourceId))
                .ToHashSet(StringComparer.Ordinal);
            int cutHits = cutStaged.Count(game.Contains);
            Console.WriteLine($"Ground previews with course cuts + final raised/lowered geometry: {cutPreviews.Select(p => p.SourceId).Distinct().Count()} ground ways; "
                + $"{cutHits} hits, {game.Count - cutHits} misses, {cutStaged.Count - cutHits} false alarms; recall {Percent(cutHits, game.Count)}, precision {Percent(cutHits, cutStaged.Count)}");
            var entries = result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries;
            var repaired = entries.Where(e => e.Outcome == Outcome.Approximated && e.Reason.Contains(GroundJunctionRepair.Note, StringComparison.Ordinal))
                .Select(e => e.Feature.Split(' ')[1]).ToHashSet(StringComparer.Ordinal);
            var stillFlagged = repaired.Intersect(game).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Console.WriteLine($"Ground junction repair: {repaired.Count} approximated ways; {stillFlagged.Length} on the game's forced-shape list: {string.Join(", ", stillFlagged)}");
            var divided = entries.Where(e => e.Reason.Contains("divided road", StringComparison.Ordinal))
                .Select(e => e.Feature).ToHashSet(StringComparer.Ordinal);
            var merged = entries.Where(e => e.Reason.Contains("onto a merged junction", StringComparison.Ordinal))
                .Select(e => e.Feature).ToHashSet(StringComparer.Ordinal);
            var junctionFolds = placementFlags == null ? null
                : ComparePlacementFlags(placementFlags, plan, folds, previews, previewFolds, nets, ground, net, merged, divided);
            if (placementFlags != null && result.Plan.Water is WaterPlan water && ground != null)
                CompareWaterFlags(placementFlags, pieces, water, ground, nets);
            if (built != null)
            {
                try { using var reader = File.OpenText(built); BuiltRoadComparison.Write(Console.Out, BuiltRoadsTsv.Read(reader), pieces, nets, game, predicted, legacyWays, explicitRoads, junctionFolds, stillFlagged); }
                catch (IOException ex) { Console.Error.WriteLine($"Could not read built roads: {ex.Message}"); return 1; }
                catch (InvalidDataException ex) { Console.Error.WriteLine($"Could not read built roads: {ex.Message}"); return 1; }
            }

            var byNode = pieces.SelectMany(s => new[] { (Id: s.StartEndpoint, Piece: s, Start: true), (Id: s.EndEndpoint, Piece: s, Start: false) })
                .ToLookup(end => end.Id, StringComparer.Ordinal);
            var highway = net.OsmEdges.ToLookup(e => e.SourceId, StringComparer.Ordinal);
            var roundabouts = result.Plan.Roundabouts?.Roundabouts.Select(r => r.Endpoint).ToHashSet(StringComparer.Ordinal);
            var groups = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (RoadSubmission p in pieces.Where(p => misses.Contains(p.SourceId)))
            {
                Bucket("level", p.Level > 0 ? "raised" : p.Level < 0 ? "lowered" : "ground", p);
                Bucket("source class", highway[p.SourceId].FirstOrDefault()?.Highway ?? "unknown", p);
                Bucket("prefab", p.PrefabId, p);
                double width = nets(p).Width;
                double length = ShapeModel.LengthOf(p);
                Bucket("length / width", length < width ? "<1" : length < 2 * width ? "1–2" : "2+", p);
                foreach (bool start in new[] { true, false })
                {
                    string node = start ? p.StartEndpoint : p.EndEndpoint;
                    var arms = byNode[node];
                    int count = arms.Count();
                    Bucket("degree", count >= 6 ? "6+" : count.ToString(), p);
                    if (roundabouts?.Contains(node) == true) Bucket("planned roundabout", "yes", p);
                    if (arms.Any(a => merged.Contains(a.Piece.Feature))) Bucket("near merged junction", "yes", p);
                    if (arms.Any(a => divided.Contains(a.Piece.Feature)))
                        Bucket("near divided merge", "yes", p);
                    if (count < 2) continue;
                    var dir = Direction(p, start);
                    double nearest = arms.Where(a => a.Piece != p || a.Start != start)
                        .Select(a => Direction(a.Piece, a.Start))
                        .Min(o => Math.Acos(Math.Clamp(o.X * dir.X + o.Z * dir.Z, -1d, 1d)) * 180d / Math.PI);
                    Bucket("nearest arm", nearest < 5 ? "<5°" : nearest < 30 ? "5–30°" : nearest < 60 ? "30–60°" : "60°+", p);
                }
            }
            Console.WriteLine("Miss situations (distinct ways per group, using all their planned pieces):");
            foreach (var group in groups.OrderBy(g => g.Key, StringComparer.Ordinal))
                Console.WriteLine($"  {group.Key}: {group.Value.Count}");
            return 0;

            HashSet<string> CheckConnections(string label, CourseConnections.Result placement)
            {
                var estimatedFolds = GameShape.Predict(placement.Pieces, nets, null, ground);
                var ways = estimatedFolds.Select(f => f.Piece.SourceId).ToHashSet(StringComparer.Ordinal);
                int affected = ways.Count(game.Contains);
                Console.WriteLine($"{label}: {placement.MovedEnds} endpoint rebindings, {placement.ExtraCuts} junction cuts, {placement.CourseCuts} course cuts, {estimatedFolds.Count} folds; "
                    + $"recall {Percent(affected, game.Count)}, precision {Percent(affected, ways.Count)}");
                return ways;
            }

            void Bucket(string dimension, string value, RoadSubmission piece)
            {
                string key = dimension + " " + value;
                if (!groups.TryGetValue(key, out var ways))
                    groups.Add(key, ways = new HashSet<string>(StringComparer.Ordinal));
                ways.Add(piece.SourceId);
            }
        }

        private static int Usage()
        {
            Console.Error.WriteLine("shape-vs-game <atlanta|honolulu-city|san-francisco> --cache <dir> --game-report <json> [--placement-flags <tsv>] [--built <tsv>]");
            return 1;
        }

        internal static string Percent(int hits, int total) =>
            total == 0 ? "n/a" : FormattableString.Invariant($"{(double)hits / total:P1}");

        private static bool SameEndpoint(RoadPoint a, RoadPoint b)
        {
            double x = a.X - b.X, z = a.Z - b.Z;
            return x * x + z * z <= 0.05 * 0.05;
        }

        // Apply only clean ground pieces, as the Mod does on its first pass. Finishing the whole
        // plan at once can leave out a transient fold or introduce one that the preview never sees.
        internal static HashSet<RoadSubmission> PreviewGround(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, GameShape.Net> nets,
            Func<double, double, double>? ground, Dictionary<RoadSubmission, (GameShape.Fold[] Folds, int Batch)>? previewFolds = null,
            CourseConnections.Result? placement = null)
        {
            var byNode = new Dictionary<string, HashSet<RoadSubmission>>(StringComparer.Ordinal);
            IEnumerable<RoadSubmission> At(RoadSubmission piece) =>
                SubmissionBatches.Endpoints(piece).SelectMany(n => byNode.TryGetValue(n, out var arms) ? arms : Enumerable.Empty<RoadSubmission>());
            var flagged = new HashSet<RoadSubmission>();
            var parts = placement?.Pieces.ToLookup(p => placement.SourceOf.TryGetValue(p, out var source) ? source : p);
            IEnumerable<RoadSubmission> Parts(RoadSubmission p) => parts == null ? new[] { p } : parts[p];
            var batches = SubmissionBatches.Plan(pieces.Where(p => p.Level == 0), SubmissionBatches.Size(cullPatchActive: true)).ToArray();
            for (int index = 0; index < batches.Length; index++)
            {
                var batch = batches[index];
                foreach (var piece in batch.SelectMany(Parts))
                    foreach (string node in SubmissionBatches.Endpoints(piece))
                    {
                        if (!byNode.TryGetValue(node, out var arms))
                            byNode.Add(node, arms = new HashSet<RoadSubmission>());
                        arms.Add(piece);
                    }
                foreach (var piece in batch)
                {
                    var changed = Parts(piece).SelectMany(At).ToHashSet();
                    var context = changed.SelectMany(At).SelectMany(At).Distinct().ToArray();
                    var folds = GameShape.Predict(context, nets, null, ground).Where(f => changed.Contains(f.Piece)).ToArray();
                    if (folds.Length != 0)
                    {
                        flagged.Add(piece);
                        if (previewFolds != null) previewFolds[piece] = (folds, index);
                    }
                }
                foreach (var piece in batch.Where(flagged.Contains).SelectMany(Parts))
                    foreach (string node in SubmissionBatches.Endpoints(piece))
                        byNode[node].Remove(piece);
            }
            return flagged;
        }

        private static void CompareAlternatives(RoadsPlan plan, HashSet<RoadSubmission> setAside, IReadOnlyDictionary<string, int> rows,
            Func<RoadSubmission, GameShape.Net> nets, Func<double, double, double>? ground)
        {
            Console.WriteLine("Alternatives for saved first-pass set-asides (matched by piece ID and both endpoints):");
            var atNode = plan.Submissions.SelectMany(s => SubmissionBatches.Endpoints(s).Select(id => (id, s)))
                .GroupBy(a => a.id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(a => a.s).ToList(), StringComparer.Ordinal);
            int size = SubmissionBatches.Size(cullPatchActive: true);
            foreach (var (level, name) in new[] { (0, "ground"), (1, "raised"), (-1, "lowered") })
            {
                var phase = plan.Submissions.Where(s => Math.Sign(s.Level) == level).ToList();
                var groups = level == 0 ? null : SubmissionBatches.GradedGroups(phase);
                var matched = (groups?.SelectMany(g => g) ?? phase).Where(setAside.Contains).ToArray();
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var rounds = plan.AlternativesFor(matched);
                timer.Stop();
                var clean = new HashSet<RoadSubmission>();
                var eased = new HashSet<RoadSubmission>();
                var narrowed = new HashSet<RoadSubmission>();
                var timing = new List<string>();
                var baselineClean = matched.Where(s => Clean(s, level)).ToHashSet();
                for (var round = rounds.Next(); round.Count != 0; round = rounds.Next())
                {
                    foreach (RoadAlternative alternative in round)
                    {
                        (alternative.Course.PrefabId == alternative.Original.PrefabId ? eased : narrowed).Add(alternative.Original);
                        if (Clean(alternative.Course, level)) clean.Add(alternative.Original);
                    }
                    var originals = round.Select(a => a.Original).ToHashSet();
                    int batches = groups == null ? SubmissionBatches.Plan(round.Select(a => a.Course), size).Count
                        : groups.Sum(g => (g.Count(originals.Contains) + size - 1) / size);
                    timing.Add($"{round.Count} candidates in {batches} initial batches");
                }
                int eligible = eased.Union(narrowed).Count();
                Console.WriteLine($"  {name}: {matched.Length}/{rows.GetValueOrDefault(name)} matched, {eligible} with alternatives"
                    + $" ({eased.Count} eased, {narrowed.Count} narrower), {clean.Count} with a fold-free alternative"
                    + $" ({clean.Count(s => !baselineClean.Contains(s))} with a predicted fold on the original, {baselineClean.Count} originals fold-free)"
                    + FormattableString.Invariant($"; alternatives planned in {timer.Elapsed.TotalSeconds:0.00} s"));
                if (timing.Count != 0) Console.WriteLine($"    rounds with no early acceptance: {string.Join("; ", timing)}");
            }

            // Forecast each course in isolation at the end of its first pass, with earlier phases
            // represented by their plan and other same-phase set-asides still absent.
            bool Clean(RoadSubmission candidate, int level)
            {
                int order = level < 0 ? 2 : level;
                return FoldRepair.FoldsOn(SubmissionBatches.Endpoints(candidate), atNode, nets, ground,
                    added: new List<RoadSubmission> { candidate }, present: s =>
                    {
                        int otherOrder = s.Level < 0 ? 2 : Math.Sign(s.Level);
                        return otherOrder < order || otherOrder == order && !setAside.Contains(s);
                    }).Count == 0;
            }
        }

        private static JunctionFoldGroups ComparePlacementFlags(string path, RoadsPlan plan,
            IReadOnlyList<GameShape.Fold> folds, HashSet<RoadSubmission> previews,
            IReadOnlyDictionary<RoadSubmission, (GameShape.Fold[] Folds, int Batch)> previewFolds,
            Func<RoadSubmission, GameShape.Net> nets, Func<double, double, double>? ground,
            Drivability.Net net, IReadOnlySet<string> merged, IReadOnlySet<string> divided)
        {
            var pieces = plan.Submissions;
            using var reader = File.ReadLines(path).GetEnumerator();
            if (!reader.MoveNext()) throw new InvalidDataException("The placement-flags file has no header.");
            var columns = reader.Current.Split('\t').Select((name, i) => (name, i)).ToDictionary(c => c.name, c => c.i);
            var rows = new List<(string Level, string Blame, RoadSubmission? Piece)>();
            var byId = pieces.ToLookup(p => p.PieceId, StringComparer.Ordinal);
            var final = folds.Select(f => f.Piece).ToHashSet();
            var causes = new Dictionary<string, int>(StringComparer.Ordinal);
            var setAside = new HashSet<RoadSubmission>();
            var setAsideRows = new Dictionary<string, int>(StringComparer.Ordinal);
            var junctions = new JunctionFoldGroups(pieces, nets, net, merged, divided);
            while (reader.MoveNext())
            {
                string[] row = reader.Current.Split('\t');
                if (!row[columns["pass"]].EndsWith("first pass set aside", StringComparison.Ordinal)) continue;
                double Get(string key) => double.Parse(row[columns[key]], CultureInfo.InvariantCulture);
                var start = new RoadPoint(Get("start_x"), Get("start_z"));
                var end = new RoadPoint(Get("end_x"), Get("end_z"));
                RoadSubmission? piece = byId[row[columns["source"]]].FirstOrDefault(p => SameEndpoint(p.Start, start) && SameEndpoint(p.End, end));
                string level = row[columns["level"]];
                setAsideRows[level] = setAsideRows.GetValueOrDefault(level) + 1;
                if (piece != null) setAside.Add(piece);
                if (!row[columns["errors"]].Contains("invalid shape", StringComparison.Ordinal)) continue;
                rows.Add((row[columns["level"]], row[columns["blame"]], piece));
                string blame = row[columns["blame"]];
                if (row[columns["level"]] == "ground" && piece != null && blame is "direct:own-edge" or "direct:disturbed-edge"
                    && TryGet("error_x", out double x) && TryGet("error_z", out double z))
                {
                    previewFolds.TryGetValue(piece, out var staged);
                    junctions.Record(piece, new RoadPoint(x, z), blame == "direct:disturbed-edge", staged.Folds?
                        .Where(f => f.Piece == piece || !previewFolds.ContainsKey(f.Piece)));
                }
                bool TryGet(string key, out double value) =>
                    double.TryParse(row[columns[key]], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
                if (row[columns["level"]] == "ground" && row[columns["blame"]] == "direct:disturbed-edge")
                {
                    string cause = piece == null ? "unmatched submission" : !previewFolds.TryGetValue(piece, out var preview) ? "no modeled fold at either shared end"
                        : preview.Folds.Any(f => f.Piece != piece && !previewFolds.ContainsKey(f.Piece)) ? "fold on an earlier edge sharing an end"
                        : preview.Folds.Any(f => f.Piece != piece && previewFolds.TryGetValue(f.Piece, out var other) && other.Batch == preview.Batch) ? "fold on a same-batch edge sharing an end"
                        : "only the incoming edge folds in the model";
                    causes[cause] = causes.GetValueOrDefault(cause) + 1;
                }
            }
            CompareAlternatives(plan, setAside, setAsideRows, nets, ground);
            Console.WriteLine("First-pass InvalidShape rows by level and blame (matched by piece ID and both endpoints):");
            foreach (var group in rows.GroupBy(row => (row.Level, row.Blame)).OrderBy(g => g.Key))
            {
                int matched = group.Count(row => row.Piece != null);
                int finalHits = group.Count(row => row.Piece != null && final.Contains(row.Piece));
                int stagedHits = group.Count(row => row.Piece != null && (row.Level == "ground" ? previews : final).Contains(row.Piece));
                Console.WriteLine($"  {group.Key.Level} {group.Key.Blame}: {group.Count()} rows, {matched} match the plan, {finalHits} final hits, {stagedHits} staged hits");
            }
            Console.WriteLine("Ground disturbed-edge rows by modeled cause: " + string.Join(", ", causes.OrderBy(p => p.Key).Select(p => p.Key + " " + p.Value)));
            junctions.WriteForecast(Console.Out, previewFolds);
            return junctions;
        }

        private static HashSet<string> ReadWays(string path)
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var roads = json.RootElement.GetProperty("layers").EnumerateArray()
                .Single(layer => layer.GetProperty("layer").GetString() == nameof(Layer.Roads));
            return roads.GetProperty("entries").EnumerateArray()
                .Where(entry => entry.GetProperty("outcome").GetString() == nameof(Outcome.Forced)
                    && entry.GetProperty("reason").GetString()!.Contains(RoadsReport.ForcedShapeReason, StringComparison.Ordinal))
                .Select(entry => entry.GetProperty("feature").GetString()!.Split(' '))
                .Where(feature => feature.Length > 1 && feature[0] == "road")
                .Select(feature => feature[1]).ToHashSet(StringComparer.Ordinal);
        }

        private static void CompareWaterFlags(string path, IReadOnlyList<RoadSubmission> pieces, WaterPlan water,
            Func<double, double, double> ground, Func<RoadSubmission, GameShape.Net> nets)
        {
            var spread = WaterSpread.Predict(water, ground, pieces, p => nets(p).Width);
            var flooded = spread.Flooded;
            var rows = File.ReadLines(path).Select(line => line.Split('\t'));
            var columns = rows.First().Select((name, index) => (name, index)).ToDictionary(c => c.name, c => c.index);
            var causes = new Dictionary<(string Pass, string Cause), int>();
            foreach (var row in rows.Skip(1))
            {
                string pass = row[columns["pass"]];
                if (!pass.EndsWith("water pass forced", StringComparison.Ordinal)) continue;
                string id = row[columns["source"]].Split(":part:")[0];
                string cause = flooded.TryGetValue(id, out var wet) ? wet.Cause : "no modeled flooding on way";
                causes[(pass, cause)] = causes.GetValueOrDefault((pass, cause)) + 1;
            }
            Console.WriteLine("Water pass rows by predicted flooding on the same source way: " + string.Join(", ",
                causes.OrderBy(p => p.Key).Select(p => $"{p.Key.Pass}, {p.Key.Cause}: {p.Value}")));
        }

        internal static (double X, double Z) Direction(RoadSubmission piece, bool start)
        {
            RoadPoint origin = start ? piece.Start : piece.End;
            foreach (RoadPoint target in start ? new[] { piece.Control1, piece.Control2, piece.End } : new[] { piece.Control2, piece.Control1, piece.Start })
            {
                double x = target.X - origin.X, z = target.Z - origin.Z;
                double length = Math.Sqrt(x * x + z * z);
                if (length > 1e-6) return (x / length, z / length);
            }
            return (1, 0);
        }
    }
}
