using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Plans the game's roundabout objects on the junctions the Roads Layer made from small
    /// OpenStreetMap roundabout rings and on mini-roundabout nodes, and reports every mapped
    /// roundabout as built, approximated (kept as a one-way ring, or a plain junction) or skipped.
    /// </summary>
    public static class RoundaboutsLayer
    {
        /// <summary>A mini-roundabout belongs to the nearest planned junction within this many metres at 1:1 (<see cref="MatchDistance"/> at other scales).</summary>
        public const double MiniSnapMetres = 12d;

        /// <summary>The ring radius (CS2 metres, whatever the scale) planned for a mini-roundabout: a small painted island.</summary>
        public const double MiniRadiusMetres = 6d;

        private const string Feature = "Roundabouts";

        internal static RoundaboutsPlan? Plan(bool roadsRequested, RoadsPlan? roads, RoadCatalogue? catalogue, double scale, List<ReportEntry> report, List<string> notes)
        {
            if (!roadsRequested)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "roundabouts need the Roads Layer, which was not selected"));
                return null;
            }
            if (roads == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "no roads were planned, so there are no junctions"));
                return null;
            }
            RoundaboutsPlan plan = Attach(roads, roads.RoundaboutSources, catalogue, scale, report);
            if (roads.Source == RoadSource.MapTiles)
                notes.Add("Roundabouts from map tiles: the tiles do not mark roundabouts, so a round ring of roads with three or more roads leaving it outwards is taken for one; mini-roundabouts are not in the tiles");
            notes.Add("Roundabouts: " + plan.Count(RoundaboutKind.Ring).ToString(CultureInfo.InvariantCulture) + " rings as the game's roundabouts, "
                + plan.KeptAsRings.ToString(CultureInfo.InvariantCulture) + " kept as one-way rings, "
                + plan.Count(RoundaboutKind.Mini).ToString(CultureInfo.InvariantCulture) + " mini-roundabouts");
            return plan;
        }

        /// <summary>
        /// One planned roundabout per collapsed ring (at its centre junction) and per mini-roundabout
        /// at a planned junction; a Built, Approximated or Skipped entry for every mapped roundabout.
        /// </summary>
        public static RoundaboutsPlan Attach(RoadsPlan roads, IEnumerable<RoundaboutSource> sources, RoadCatalogue? catalogue, double scale, List<ReportEntry> report)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            if (sources == null) throw new ArgumentNullException(nameof(sources));
            if (report == null) throw new ArgumentNullException(nameof(report));
            var uses = Uses(roads);
            double Width(RoadSubmission s) => WidthOf(catalogue, s);

            var planned = new List<PlannedRoundabout>();
            var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var taken = new HashSet<string>(StringComparer.Ordinal);
            int kept = 0;
            foreach (RoundaboutSource source in sources.OrderBy(s => s.Kind).ThenBy(s => s.SourceId, StringComparer.Ordinal))
            {
                string what = source.Kind == RoundaboutKind.Ring ? "Roundabout" : "Mini-roundabout";
                string where = source.Names.Count == 0 ? string.Empty : " on " + string.Join(", ", source.Names.Take(3));
                switch (source.Handling)
                {
                    case RoundaboutHandling.Skipped:
                        Count(skipped, what + ": " + source.Reason);
                        continue;
                    case RoundaboutHandling.KeptAsRing:
                        kept++;
                        report.Add(new ReportEntry(Outcome.Approximated, "roundabout" + where + " (" + source.SourceId + ")", "built as one-way ring roads, as mapped: " + source.Reason));
                        continue;
                }

                string? endpoint = source.Handling == RoundaboutHandling.Collapsed
                    ? uses.Keys.Where(k => k.StartsWith(source.CentreEndpointPrefix, StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault()
                        ?? Nearest(uses, source.Centre, Math.Max(source.RadiusMetres, 4d), 2)
                    : Nearest(uses, source.Centre, MatchDistance.At(MiniSnapMetres, scale), 3);
                if (endpoint == null)
                {
                    Count(skipped, what + ": " + (source.Handling == RoundaboutHandling.Collapsed
                        ? "its approach roads were not planned (left out as too short or cut away), so there is no junction to put it on"
                        : "not at a planned junction of three or more roads within 12 m"));
                    continue;
                }
                if (!taken.Add(endpoint)) { Count(skipped, what + ": another roundabout is already planned on the same junction"); continue; }
                var (at, pieces) = uses[endpoint];
                if (pieces.Count > RoundaboutCollapse.MaximumArms)
                {
                    report.Add(new ReportEntry(Outcome.Approximated, "mini-roundabout" + where + " (" + source.SourceId + ")",
                        "a plain junction: " + pieces.Count + " roads meet it, more than World Engine joins to one roundabout (" + RoundaboutCollapse.MaximumArms + ")"));
                    continue;
                }
                // A mini-roundabout is the game's Small roundabout object, a fixed size in CS2 metres whatever the scale.
                double radius = source.Kind == RoundaboutKind.Ring ? source.RadiusMetres : MiniRadiusMetres;
                RoundaboutSize planSize = source.Kind == RoundaboutKind.Ring && source.Handling == RoundaboutHandling.Collapsed ? source.Size : RoundaboutSize.Small;
                RoundaboutSize? fits = FitPieces(endpoint, uses, planSize, Width, NetsOf(catalogue), out string unfit);
                if (fits == null)
                {
                    report.Add(new ReportEntry(Outcome.Approximated, (source.Kind == RoundaboutKind.Ring ? "roundabout" : "mini-roundabout") + where + " (" + source.SourceId + ")",
                        "a plain junction: " + unfit));
                    continue;
                }
                RoundaboutSize size = fits.Value;
                double island = RoundaboutObjects.IslandRadius(size);
                string feature = (source.Kind == RoundaboutKind.Ring ? "roundabout" : "mini-roundabout") + " (" + size + ")" + where + " (" + source.SourceId + ")";
                planned.Add(new PlannedRoundabout(endpoint, at, source.Kind, size, radius, island, pieces.Count, feature, source.SourceId));
                // Which check forced a smaller roundabout than the mapped ring holds, if any.
                string smaller = source.Handling != RoundaboutHandling.Collapsed ? string.Empty
                    : size == planSize ? source.Reason
                    : source.Reason.Length != 0 ? source.Reason + "; then " + unfit
                    : "smaller than the mapped ring holds (" + planSize + "): " + unfit;
                report.Add(new ReportEntry(Outcome.Built, feature, smaller));
            }
            foreach (KeyValuePair<string, int> pair in skipped)
            {
                int colon = pair.Key.IndexOf(": ", StringComparison.Ordinal);
                report.Add(new ReportEntry(Outcome.Skipped, pair.Key.Substring(0, colon), pair.Key.Substring(colon + 2), pair.Value));
            }
            return new RoundaboutsPlan(planned, kept);
        }

        /// <summary>
        /// The report after the Mod placed the roundabouts: one it could not place is approximated
        /// (its roads meet at a plain junction), with the game's reason; a note counts them.
        /// </summary>
        public static ImportReport WithRoundaboutsApplied(this ImportReport report, RoundaboutsPlan plan, IReadOnlyDictionary<PlannedRoundabout, string> notApplied)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (notApplied == null) throw new ArgumentNullException(nameof(notApplied));
            if (notApplied.Count == 0) return report;
            var byFeature = notApplied.ToDictionary(p => p.Key.Feature, p => p.Value, StringComparer.Ordinal);
            string note = notApplied.Count.ToString(CultureInfo.InvariantCulture) + " roundabouts not placed (plain junctions left): "
                + string.Join(", ", notApplied.Values.GroupBy(r => r, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Count().ToString(CultureInfo.InvariantCulture) + " " + g.Key));
            return new ImportReport(report.Layers.Select(layer => layer.Layer != Layer.Roundabouts ? layer : new LayerReport(Layer.Roundabouts,
                layer.Entries.Select(e => e.Outcome == Outcome.Built && byFeature.TryGetValue(e.Feature, out string? reason)
                    ? new ReportEntry(Outcome.Approximated, e.Feature, reason + "; its roads meet at a plain junction") : e),
                layer.Notes.Append(note))));
        }

        /// <summary>
        /// The collapsed rings for which no game roundabout fits the roads as planned (the Roads
        /// Layer joins the carriageways of a divided road, and merges close junctions, after the
        /// rings were collapsed), with why; the Roads Layer plans these again as rings.
        /// </summary>
        internal static IReadOnlyDictionary<string, string> Unfit(RoadsPlan roads, IEnumerable<RoundaboutSource> sources, RoadCatalogue? catalogue)
        {
            var unfit = new Dictionary<string, string>(StringComparer.Ordinal);
            var uses = Uses(roads);
            Func<RoadSubmission, GameShape.Net> nets = NetsOf(catalogue);
            foreach (RoundaboutSource source in sources.Where(s => s.Handling == RoundaboutHandling.Collapsed))
            {
                string? endpoint = uses.Keys.Where(k => k.StartsWith(source.CentreEndpointPrefix, StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();
                if (endpoint != null && FitPieces(endpoint, uses, source.Size, s => WidthOf(catalogue, s), nets, out string why) == null)
                    unfit[source.SourceId] = "no game roundabout fits the roads as planned: " + why;
            }
            return unfit;
        }

        private static Dictionary<string, (RoadPoint At, List<RoadSubmission> Pieces)> Uses(RoadsPlan roads)
        {
            var uses = new Dictionary<string, (RoadPoint At, List<RoadSubmission> Pieces)>(StringComparer.Ordinal);
            foreach (RoadSubmission s in roads.Submissions)
                foreach ((string id, RoadPoint at) in new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                {
                    if (!uses.TryGetValue(id, out var u)) uses.Add(id, u = (at, new List<RoadSubmission>()));
                    u.Pieces.Add(s);
                }
            return uses;
        }

        private static Func<RoadSubmission, GameShape.Net> NetsOf(RoadCatalogue? catalogue) =>
            catalogue != null ? GameShape.Nets(catalogue) : s => GameShape.Net.Road(s.PrefabId, RoundaboutObjects.DefaultRoadWidthMetres, false);

        private static double WidthOf(RoadCatalogue? catalogue, RoadSubmission s) =>
            catalogue?.Types.FirstOrDefault(t => t.PrefabId == s.PrefabId)?.WidthMeters ?? RoundaboutObjects.DefaultRoadWidthMetres;

        // The largest game roundabout up to `largest` whose ring keeps clear of the next junction along
        // every planned piece at the endpoint (a far end where just two pieces continue is not one);
        // `unfit` says why when it is smaller than `largest`, or why none fits.
        private static RoundaboutSize? FitPieces(string endpoint, Dictionary<string, (RoadPoint At, List<RoadSubmission> Pieces)> uses, RoundaboutSize largest,
            Func<RoadSubmission, double> width, Func<RoadSubmission, GameShape.Net> nets, out string unfit)
        {
            List<RoadSubmission> pieces = uses[endpoint].Pieces;
            double roadWidth = pieces.Max(width);
            double next = pieces.Where(s => uses[s.StartEndpoint == endpoint ? s.EndEndpoint : s.StartEndpoint].Pieces.Count != 2)
                .Select(s => RoundaboutCollapse.Distance(s.Start, s.End)).DefaultIfEmpty(double.MaxValue).Min();
            unfit = string.Empty;
            string? folds = null;
            for (RoundaboutSize s = largest; s >= RoundaboutSize.Small; s--)
            {
                if (next < RoundaboutObjects.ArmClearance(s, roadWidth)) continue;
                string? fold = Folds(endpoint, uses, s, roadWidth, nets);
                if (fold != null) { folds ??= fold; continue; }
                if (s != largest)
                    unfit = folds != null ? folds
                        : "the next junction on the planned roads is " + RoundaboutCollapse.Metres(next) + " from its centre; the game's " + (s + 1)
                        + " roundabout needs " + RoundaboutCollapse.Metres(RoundaboutObjects.ArmClearance(s + 1, roadWidth));
                return s;
            }
            unfit = folds ?? "the next junction is " + RoundaboutCollapse.Metres(next) + " from it, closer than the game's smallest roundabout needs ("
                + RoundaboutCollapse.Metres(RoundaboutObjects.ArmClearance(RoundaboutSize.Small, roadWidth)) + ")";
            return null;
        }

        // Whether the game would fold the outline of the roads at `endpoint` with its `size` roundabout
        // there (GameShape's model of its invalid-shape test, roads only: tracks and paths are placed
        // later); why, or null. Two carriageways leaving the centre close together and lying on top of
        // each other where the ring cuts them do (Hutchison Drive at Campbell Road, Davis).
        private static string? Folds(string endpoint, Dictionary<string, (RoadPoint At, List<RoadSubmission> Pieces)> uses, RoundaboutSize size, double roadWidth,
            Func<RoadSubmission, GameShape.Net> nets)
        {
            var (at, arms) = uses[endpoint];
            var pieces = new HashSet<RoadSubmission>(arms);
            foreach (RoadSubmission arm in arms)
                foreach (RoadSubmission next in uses[arm.StartEndpoint == endpoint ? arm.EndEndpoint : arm.StartEndpoint].Pieces) pieces.Add(next);
            var ring = new Dictionary<string, GameShape.RoundaboutNode>(StringComparer.Ordinal)
            {
                [endpoint] = new GameShape.RoundaboutNode(at, RoundaboutObjects.IslandRadius(size) + 1d, RoundaboutObjects.RingRadius(size, roadWidth) - RoundaboutObjects.IslandRadius(size) - 1d)
            };
            var folded = GameShape.Predict(pieces.ToList(), nets, ring).Where(f => f.Node == endpoint).Select(f => f.Piece.Name.Length != 0 ? f.Piece.Name : f.Piece.SourceId)
                .Distinct(StringComparer.Ordinal).ToList();
            return folded.Count == 0 ? null
                : "the game's " + size + " roundabout would fold the outline of the roads where they meet its ring (" + string.Join(", ", folded) + "), which it refuses as an invalid shape";
        }

        // The nearest endpoint within reach where at least `roads` planned pieces meet.
        private static string? Nearest(Dictionary<string, (RoadPoint At, List<RoadSubmission> Pieces)> uses, RoadPoint p, double within, int roads)
        {
            string? best = null;
            double bestDistance = double.MaxValue;
            foreach (KeyValuePair<string, (RoadPoint At, List<RoadSubmission> Pieces)> u in uses)
            {
                if (u.Value.Pieces.Count < roads || u.Value.Pieces.Any(s => s.Level != 0)) continue;
                double d = RoundaboutCollapse.Distance(u.Value.At, p);
                if (d > within || d > bestDistance || (d == bestDistance && string.CompareOrdinal(u.Key, best) >= 0)) continue;
                best = u.Key; bestDistance = d;
            }
            return best;
        }

        private static void Count(SortedDictionary<string, int> skipped, string key) => skipped[key] = skipped.TryGetValue(key, out int n) ? n + 1 : 1;
    }
}
