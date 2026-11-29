using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The upgrades one planned road piece gets once it is built, by side of the piece (left and
    /// right looking from its start to its end) and for the whole road.
    /// </summary>
    public sealed class PlannedRoadUpgrade
    {
        public PlannedRoadUpgrade(RoadSubmission piece, RoadUpgrades left, RoadUpgrades right, RoadUpgrades whole, IEnumerable<string> why)
        {
            Piece = piece ?? throw new ArgumentNullException(nameof(piece));
            Left = left & RoadUpgradeKinds.SideUpgrades;
            Right = right & RoadUpgradeKinds.SideUpgrades;
            Whole = whole & RoadUpgradeKinds.WholeRoadUpgrades;
            Why = (why ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray();
        }

        public RoadSubmission Piece { get; }

        /// <summary>Upgrades on the piece's left side, looking from its start to its end.</summary>
        public RoadUpgrades Left { get; }

        /// <summary>Upgrades on the piece's right side, looking from its start to its end.</summary>
        public RoadUpgrades Right { get; }

        /// <summary>Median and lighting upgrades.</summary>
        public RoadUpgrades Whole { get; }

        /// <summary>The evidence for each upgrade ("cycleway:right=lane", "trees mapped along the left kerb").</summary>
        public IReadOnlyList<string> Why { get; }

        public RoadUpgrades All => Left | Right | Whole;

        /// <summary>"bike lane both sides, street trees left, tree median".</summary>
        public string Describe()
        {
            var parts = new List<string>();
            foreach (RoadUpgrades u in RoadUpgradeKinds.Each(Left | Right))
            {
                bool l = (Left & u) != 0, r = (Right & u) != 0;
                parts.Add(RoadUpgradeKinds.Name(u) + (l && r ? " both sides" : l ? " left" : " right"));
            }
            parts.AddRange(RoadUpgradeKinds.Each(Whole).Select(RoadUpgradeKinds.Name));
            return string.Join(", ", parts);
        }

        public override string ToString() => Piece.PieceId + ": " + Describe();
    }

    /// <summary>The upgrades of one built edge, its sides as the edge runs (start node to end node).</summary>
    public sealed class EdgeRoadUpgrade
    {
        public EdgeRoadUpgrade(PlannedRoadUpgrade planned, bool reversed)
        {
            Planned = planned; Reversed = reversed;
        }

        public PlannedRoadUpgrade Planned { get; }

        /// <summary>The edge runs against the planned piece: its left is the piece's right.</summary>
        public bool Reversed { get; }

        public RoadUpgrades Left => Reversed ? Planned.Right : Planned.Left;
        public RoadUpgrades Right => Reversed ? Planned.Left : Planned.Right;
        public RoadUpgrades Whole => Planned.Whole;
    }

    /// <summary>The Road upgrades Layer: the vanilla upgrades to set on the built roads.</summary>
    public sealed class RoadUpgradesPlan
    {
        private BuiltEdgeMatcher? _matcher;

        public RoadUpgradesPlan(IEnumerable<PlannedRoadUpgrade> pieces)
        {
            Pieces = (pieces ?? throw new ArgumentNullException(nameof(pieces))).ToArray();
        }

        /// <summary>Every planned piece with at least one upgrade, in road submission order.</summary>
        public IReadOnlyList<PlannedRoadUpgrade> Pieces { get; }

        /// <summary>
        /// The upgrades of a built edge (its polyline from start to end node, a few metres between
        /// points): those of the upgraded piece it runs along for at least half its length, sides
        /// turned to the edge's direction; null when it runs along none.
        /// </summary>
        public EdgeRoadUpgrade? ForEdge(IReadOnlyList<RoadPoint> edge)
        {
            if (edge == null) throw new ArgumentNullException(nameof(edge));
            if (edge.Count < 2) return null;
            _matcher ??= new BuiltEdgeMatcher(Pieces.Select(p => p.Piece).ToArray());
            double length = 0;
            for (int i = 0; i + 1 < edge.Count; i++) length += Distance(edge[i], edge[i + 1]);
            IReadOnlyList<StreetPiece> matches = _matcher.Match(edge);
            if (matches.Count == 0) return null;
            StreetPiece best = matches.OrderByDescending(m => m.LengthMetres).First();
            if (best.LengthMetres < length / 2d) return null;
            PlannedRoadUpgrade planned = Pieces.First(p => ReferenceEquals(p.Piece, best.Submission));
            int mid = edge.Count / 2;
            RoadPoint a = edge[Math.Max(0, mid - 1)], b = edge[Math.Min(edge.Count - 1, mid)];
            if (Distance(a, b) < 1e-6) { a = edge[0]; b = edge[edge.Count - 1]; }
            RoadPoint tangent = TangentNear(planned.Piece, new RoadPoint((a.X + b.X) / 2d, (a.Z + b.Z) / 2d));
            bool reversed = (b.X - a.X) * tangent.X + (b.Z - a.Z) * tangent.Z < 0;
            return new EdgeRoadUpgrade(planned, reversed);
        }

        internal static RoadPoint TangentNear(RoadSubmission s, RoadPoint p)
        {
            double bestT = 0, best = double.MaxValue;
            for (int i = 0; i <= 64; i++)
            {
                double t = i / 64d, d = Distance(RoadUpgradesLayer.At(s, t), p);
                if (d < best) { best = d; bestT = t; }
            }
            return RoadUpgradesLayer.Tangent(s, bestT);
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }

    /// <summary>Chooses each planned road's upgrades and reports them.</summary>
    public static class RoadUpgradesLayer
    {
        /// <summary>
        /// The street trees' crowns reach this far (CS2 metres) beyond the road: the Trees Layer
        /// keeps its own trees that much further from a road side with tree upgrades, so the same
        /// tree cover is not planted twice.
        /// </summary>
        public const double StreetTreeCrownMetres = 5d;

        private const string Feature = "Road upgrades";

        internal static async Task<RoadUpgradesPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, IProgress<string>? progress,
            RoadsPlan? roads, List<ReportEntry> report, List<string> notes, Task<StreetTrees>? streetTrees, CancellationToken token)
        {
            if (!request.Includes(Layer.Roads))
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "road upgrades need the Roads Layer, which was not selected"));
                return null;
            }
            if (roads == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "no roads were planned, so there is nothing to upgrade"));
                return null;
            }
            if (roads.SourceDataset == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the roads came from map tiles, which carry no cycle lane, sidewalk or lighting data"));
                return null;
            }
            StreetTrees? trees = null;
            try
            {
                progress?.Report("Road upgrades: downloading the street trees OpenStreetMap maps");
                trees = await streetTrees!.ConfigureAwait(false);
                notes.Add("Street trees only where OpenStreetMap maps trees along the kerb: " + trees.Trees.ToString(CultureInfo.InvariantCulture)
                    + " mapped trees and " + trees.Rows.ToString(CultureInfo.InvariantCulture) + " tree rows on the map");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                notes.Add("No street trees or tree medians: the OpenStreetMap street tree download failed (" + ex.Message + ")");
            }
            return Plan(roads, roads.SourceDataset, request.RoadCatalogue, context, trees, report, notes);
        }

        /// <summary>
        /// The upgrades of every planned piece from its source way's tags (<see cref="RoadUpgradeTable"/>),
        /// the trees OpenStreetMap maps along its kerbs and median (<paramref name="trees"/>, null when unknown)
        /// and the divided-road merge; one report entry per upgraded source road.
        /// </summary>
        internal static RoadUpgradesPlan Plan(RoadsPlan roads, TransportDataset dataset, RoadCatalogue? catalogue, MapCoordinateContext context,
            StreetTrees? trees, List<ReportEntry> report, List<string> notes)
        {
            Dictionary<string, RoadType> types = (catalogue?.Types ?? Array.Empty<RoadType>()).ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            var ways = new Dictionary<string, TransportWay>(StringComparer.Ordinal);
            foreach (TransportWay w in dataset.Ways) ways["osm:way:" + w.OsmWayId.ToString(CultureInfo.InvariantCulture)] = w;
            var points = new Dictionary<long, RoadPoint>();
            RoadPoint NodeAt(long id)
            {
                if (points.TryGetValue(id, out RoadPoint p)) return p;
                Cs2HorizontalCoordinate c = context.RealToCS2(dataset.GetNode(id).Coordinate);
                return points[id] = new RoadPoint(c.X, c.Z);
            }

            var planned = new List<PlannedRoadUpgrade>();
            var notVanilla = new SortedDictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var refusedByType = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in roads.Submissions)
            {
                if (!ways.TryGetValue(s.SourceId, out TransportWay? way)) continue;
                var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (TransportTag t in way.Tags) tags[t.Key] = t.Value;
                RoadUpgradeChoice choice = RoadUpgradeTable.Choose(tags);
                foreach (string phrase in choice.NotVanilla)
                {
                    if (!notVanilla.TryGetValue(phrase, out HashSet<string>? set)) notVanilla.Add(phrase, set = new HashSet<string>(StringComparer.Ordinal));
                    set.Add(s.Feature);
                }
                types.TryGetValue(s.PrefabId, out RoadType? type);
                var why = new List<string>();
                bool sameWay = SameDirection(s, way, NodeAt);
                RoadUpgrades left = sameWay ? choice.Left : choice.Right, right = sameWay ? choice.Right : choice.Left, whole = choice.Whole;
                if ((choice.Left | choice.Right) != 0) why.Add(TagEvidence(tags));
                if ((whole & RoadUpgrades.Lighting) != 0) why.Add("lit=" + tags["lit"]);

                // Two one-way carriageways merged into this two-way road: only one of their ways is
                // the piece's source, so its kerb-side upgrades are taken for both sides, and the space
                // between the carriageways becomes the median.
                bool merged = IsOneWay(tags) && type != null && !type.OneWay;
                if (merged)
                {
                    RoadUpgrades kerb = left | right;
                    left = kerb; right = kerb;
                    if (kerb != 0) why.Add("the merged carriageway's " + RoadUpgradeKinds.Names(kerb) + " taken for both sides");
                }
                bool ground = s.Level == 0;
                bool highway = type?.Highway ?? false;
                double width = type?.WidthMeters ?? NetworkCorridors.UnknownWidthMetres;
                if (ground && merged)
                {
                    bool treeMedian = trees != null && trees.AlongMedian(s, width / 2d);
                    whole |= treeMedian ? RoadUpgrades.TreeMedian : RoadUpgrades.GrassMedian;
                    why.Add(treeMedian ? "divided road with trees mapped down its median" : "divided road (its carriageways merged)");
                }
                if (ground && !highway && trees != null)
                {
                    if (trees.AlongKerb(s, -width / 2d)) { left = KerbStrip(left, RoadUpgrades.Trees); why.Add("trees mapped along the left kerb"); }
                    if (trees.AlongKerb(s, width / 2d)) { right = KerbStrip(right, RoadUpgrades.Trees); why.Add("trees mapped along the right kerb"); }
                }
                if (!ground)
                {
                    // The game drops kerb strips and medians on bridges and in tunnels (CompositionSelectSystem.GetEdgeFlags).
                    left &= ~RoadUpgradeKinds.KerbStrip; right &= ~RoadUpgradeKinds.KerbStrip; whole &= ~(RoadUpgrades.GrassMedian | RoadUpgrades.TreeMedian);
                }
                if (type?.IsRoadBuilder == true && type.BikeLanes == 2)
                {
                    left &= ~RoadUpgrades.BikeLane;
                    right &= ~RoadUpgrades.BikeLane;
                }
                if (type?.Upgrades is RoadUpgrades takes)
                {
                    // A type that takes no lighting upgrade has street lights of its own: the game's
                    // Lighting upgrade is "for roads that do not already have them".
                    RoadUpgrades refused = (left | right | whole) & ~takes & ~RoadUpgrades.Lighting;
                    if (refused != 0)
                    {
                        if (!refusedByType.TryGetValue(s.Feature, out List<string>? list)) refusedByType.Add(s.Feature, list = new List<string>());
                        list.Add("the road type " + type.PrefabId + " takes no " + RoadUpgradeKinds.Names(refused));
                    }
                    if ((whole & RoadUpgrades.Lighting & ~takes) != 0) why.Add("street lights come with the road type");
                    left &= takes; right &= takes; whole &= takes;
                }
                if ((left | right | whole) == 0) continue;
                planned.Add(new PlannedRoadUpgrade(s, left, right, whole, why));
            }

            var plan = new RoadUpgradesPlan(planned);
            foreach (IGrouping<string, PlannedRoadUpgrade> road in planned.GroupBy(p => p.Piece.Feature, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                string reason = Describe(road);
                if (refusedByType.TryGetValue(road.Key, out List<string>? refused) && refused.Count > 0)
                    report.Add(new ReportEntry(Outcome.Approximated, road.Key, reason + "; " + string.Join("; ", refused.Distinct(StringComparer.Ordinal))));
                else
                    report.Add(new ReportEntry(Outcome.Built, road.Key, reason));
            }
            var upgradedFeatures = new HashSet<string>(planned.Select(p => p.Piece.Feature), StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<string>> pair in refusedByType.Where(p => !upgradedFeatures.Contains(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal))
                report.Add(new ReportEntry(Outcome.Approximated, pair.Key, "no upgrade set: " + string.Join("; ", pair.Value.Distinct(StringComparer.Ordinal))));
            foreach (KeyValuePair<string, HashSet<string>> pair in notVanilla)
                report.Add(new ReportEntry(Outcome.Approximated, "Roads mapped with " + pair.Key, NotVanillaReason(pair.Key), pair.Value.Count));
            notes.Add(NoteText(plan, roads));
            return plan;
        }

        /// <summary>
        /// The report after the Mod set the upgrades: a road whose upgrades the game did not hold
        /// (or whose road it could not find) is approximated with the reason; a note counts them.
        /// </summary>
        public static ImportReport WithRoadUpgradesApplied(this ImportReport report, RoadUpgradesPlan plan, IReadOnlyDictionary<PlannedRoadUpgrade, string> notHeld)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (notHeld == null) throw new ArgumentNullException(nameof(notHeld));
            if (notHeld.Count == 0) return report;
            var byFeature = notHeld.GroupBy(p => p.Key.Piece.Feature, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => string.Join("; ", g.Select(p => p.Value).Distinct(StringComparer.Ordinal)), StringComparer.Ordinal);
            string note = notHeld.Count.ToString(CultureInfo.InvariantCulture) + " of " + plan.Pieces.Count.ToString(CultureInfo.InvariantCulture)
                + " upgraded road pieces do not hold every upgrade asked for: " + string.Join(", ", notHeld.Values.GroupBy(v => v, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Count().ToString(CultureInfo.InvariantCulture) + " " + g.Key));
            return new ImportReport(report.Layers.Select(layer => layer.Layer != Layer.RoadUpgrades ? layer : new LayerReport(Layer.RoadUpgrades,
                layer.Entries.Select(e => e.Outcome != Outcome.Skipped && byFeature.TryGetValue(e.Feature, out string? reason)
                    ? new ReportEntry(Outcome.Approximated, e.Feature, e.Reason + "; " + reason, e.Count) : e),
                layer.Notes.Concat(new[] { note }))));
        }

        /// <summary>
        /// The keep-clear corridors for the Trees Layer along road pieces with street trees or a tree
        /// median: the road's width plus the crowns of its trees on each side.
        /// </summary>
        public static KeepClear StreetTreeCorridors(RoadUpgradesPlan plan, RoadCatalogue catalogue)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (catalogue == null) throw new ArgumentNullException(nameof(catalogue));
            Dictionary<string, double> widths = catalogue.Types.ToDictionary(t => t.PrefabId, t => t.WidthMeters, StringComparer.Ordinal);
            return NetworkCorridors.Curves("roads with street trees", plan.Pieces
                .Where(p => (p.All & (RoadUpgrades.Trees | RoadUpgrades.TreeMedian)) != 0)
                .Select(p => (p.Piece.Start, p.Piece.Control1, p.Piece.Control2, p.Piece.End,
                    (widths.TryGetValue(p.Piece.PrefabId, out double w) && w > 0 ? w : NetworkCorridors.UnknownWidthMetres) + 2d * StreetTreeCrownMetres)));
        }

        private static string NotVanillaReason(string phrase)
        {
            switch (phrase)
            {
                case "no sidewalk": return "CS2 has no upgrade that removes a road type's sidewalks, so the roads keep theirs";
                case "no street lights": return "CS2 has no upgrade that removes a road type's street lights, so the roads keep theirs";
                case "no kerbside parking": return "CS2 has no upgrade that removes a road type's parking, so the roads keep theirs";
                default: return "CS2 has no upgrade for it";
            }
        }

        private static string Describe(IEnumerable<PlannedRoadUpgrade> pieces)
        {
            PlannedRoadUpgrade[] all = pieces.ToArray();
            IEnumerable<string> described = all.Select(p => p.Describe()).Distinct(StringComparer.Ordinal);
            string why = string.Join("; ", all.SelectMany(p => p.Why).Distinct(StringComparer.Ordinal));
            return string.Join(" / ", described) + " on " + all.Length.ToString(CultureInfo.InvariantCulture) + (all.Length == 1 ? " piece" : " pieces") + (why.Length == 0 ? string.Empty : " (" + why + ")");
        }

        private static string NoteText(RoadUpgradesPlan plan, RoadsPlan roads)
        {
            int roadsTotal = roads.Submissions.Select(s => s.Feature).Distinct(StringComparer.Ordinal).Count();
            int upgraded = plan.Pieces.Select(p => p.Piece.Feature).Distinct(StringComparer.Ordinal).Count();
            var parts = new List<string>();
            foreach (RoadUpgrades u in RoadUpgradeKinds.All)
            {
                int n = plan.Pieces.Where(p => (p.All & u) != 0).Select(p => p.Piece.Feature).Distinct(StringComparer.Ordinal).Count();
                int sides = (u & RoadUpgradeKinds.SideUpgrades) != 0 ? plan.Pieces.Sum(p => ((p.Left & u) != 0 ? 1 : 0) + ((p.Right & u) != 0 ? 1 : 0)) : 0;
                parts.Add(RoadUpgradeKinds.Name(u) + " " + n.ToString(CultureInfo.InvariantCulture) + " roads"
                    + ((u & RoadUpgradeKinds.SideUpgrades) != 0 ? " (" + sides.ToString(CultureInfo.InvariantCulture) + " piece sides)" : string.Empty));
            }
            return "Road upgrades: " + string.Join(", ", parts) + "; " + upgraded.ToString(CultureInfo.InvariantCulture) + " of " + roadsTotal.ToString(CultureInfo.InvariantCulture)
                + " roads upgraded on " + plan.Pieces.Count.ToString(CultureInfo.InvariantCulture) + " pieces";
        }

        private static RoadUpgrades KerbStrip(RoadUpgrades side, RoadUpgrades strip) => (side & ~RoadUpgradeKinds.KerbStrip) | strip;

        private static bool IsOneWay(IReadOnlyDictionary<string, string> tags) =>
            tags.TryGetValue("oneway", out string? v) && (v == "yes" || v == "1" || v == "true" || v == "-1");

        private static string TagEvidence(IReadOnlyDictionary<string, string> tags) =>
            string.Join(", ", tags.Where(t => t.Key == "cycleway" || t.Key.StartsWith("cycleway:", StringComparison.Ordinal) || t.Key.StartsWith("sidewalk", StringComparison.Ordinal))
                .OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => t.Key + "=" + t.Value));

        // Whether the piece runs the way the source way is drawn, near the piece's middle.
        private static bool SameDirection(RoadSubmission s, TransportWay way, Func<long, RoadPoint> at)
        {
            RoadPoint mid = At(s, 0.5), tangent = Tangent(s, 0.5);
            double best = double.MaxValue, dot = 1;
            for (int i = 0; i + 1 < way.OrderedNodeIds.Count; i++)
            {
                RoadPoint a = at(way.OrderedNodeIds[i]), b = at(way.OrderedNodeIds[i + 1]);
                double abx = b.X - a.X, abz = b.Z - a.Z, len2 = abx * abx + abz * abz;
                if (len2 < 1e-9) continue;
                double t = Math.Max(0, Math.Min(1, ((mid.X - a.X) * abx + (mid.Z - a.Z) * abz) / len2));
                double dx = a.X + abx * t - mid.X, dz = a.Z + abz * t - mid.Z, d = dx * dx + dz * dz;
                if (d < best) { best = d; dot = abx * tangent.X + abz * tangent.Z; }
            }
            return dot >= 0;
        }

        internal static RoadPoint At(RoadSubmission s, double t)
        {
            double u = 1 - t;
            return new RoadPoint(
                u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
        }

        internal static RoadPoint Tangent(RoadSubmission s, double t)
        {
            double u = 1 - t;
            double x = 3 * u * u * (s.Control1.X - s.Start.X) + 6 * u * t * (s.Control2.X - s.Control1.X) + 3 * t * t * (s.End.X - s.Control2.X);
            double z = 3 * u * u * (s.Control1.Z - s.Start.Z) + 6 * u * t * (s.Control2.Z - s.Control1.Z) + 3 * t * t * (s.End.Z - s.Control2.Z);
            double len = Math.Sqrt(x * x + z * z);
            if (len < 1e-9) { x = s.End.X - s.Start.X; z = s.End.Z - s.Start.Z; len = Math.Max(1e-9, Math.Sqrt(x * x + z * z)); }
            return new RoadPoint(x / len, z / len);
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
