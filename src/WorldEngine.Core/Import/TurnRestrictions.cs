using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The turns the game itself can ban on one approach to a junction: CS2's road upgrades
    /// "forbid left turn", "forbid right turn" and "forbid straight" (CompositionFlags.Side
    /// ForbidLeftTurn, ForbidRightTurn, ForbidStraight on the edge end). The game has no U-turn ban
    /// of its own: its left-turn ban also bans U-turns from that approach (right-hand traffic).
    /// </summary>
    [Flags]
    public enum TurnBans
    {
        None = 0,
        Left = 1,
        Right = 2,
        Straight = 4
    }

    /// <summary>One OpenStreetMap turn restriction (a relation type=restriction), kept aside by the Roads Layer.</summary>
    public sealed class TurnRestrictionSource
    {
        /// <param name="sourceId">"osm:relation:123".</param>
        /// <param name="restriction">The restriction value, such as no_left_turn or only_straight_on.</param>
        /// <param name="fromRoad">The source id of the from way.</param>
        /// <param name="viaNode">The via node, or null when the restriction runs via a way.</param>
        /// <param name="via">Where the via node is, in CS2 metres from the map centre.</param>
        /// <param name="toRoad">The source id of the to way.</param>
        /// <param name="except">The vehicles OpenStreetMap excepts, empty for none.</param>
        /// <param name="unusable">Why the restriction cannot be read, empty when it can.</param>
        public TurnRestrictionSource(string sourceId, string restriction, string fromRoad, long? viaNode, RoadPoint via, string toRoad, string except = "", string unusable = "")
        {
            SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
            Restriction = restriction ?? string.Empty;
            FromRoad = fromRoad ?? string.Empty;
            ViaNode = viaNode;
            Via = via;
            ToRoad = toRoad ?? string.Empty;
            Except = except ?? string.Empty;
            Unusable = unusable ?? string.Empty;
        }

        public string SourceId { get; }
        public string Restriction { get; }
        public string FromRoad { get; }
        public long? ViaNode { get; }
        public RoadPoint Via { get; }
        public string ToRoad { get; }
        public string Except { get; }
        public string Unusable { get; }

        /// <summary>The turn restrictions of an OpenStreetMap road download.</summary>
        internal static IReadOnlyList<TurnRestrictionSource> Read(TransportDataset dataset, MapCoordinateContext context)
        {
            var nodes = dataset.Nodes.ToDictionary(n => n.OsmNodeId);
            var result = new List<TurnRestrictionSource>();
            foreach (TransportRelation relation in dataset.Relations)
            {
                if (!string.Equals(relation.Semantics.Type, "restriction", StringComparison.OrdinalIgnoreCase)) continue;
                string id = "osm:relation:" + relation.OsmRelationId.ToString(CultureInfo.InvariantCulture);
                var tags = relation.Tags.ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
                string unusable = string.Empty;
                string restriction = relation.Semantics.Restriction;
                if (restriction.Length == 0 && !tags.TryGetValue("restriction:motorcar", out restriction!) && !tags.TryGetValue("restriction:motor_vehicle", out restriction!))
                {
                    restriction = string.Empty;
                    string[] only = tags.Keys.Where(k => k.StartsWith("restriction:", StringComparison.Ordinal) && k != "restriction:conditional").Select(k => k.Substring("restriction:".Length)).ToArray();
                    unusable = only.Length != 0 ? "it applies only to " + string.Join(", ", only) + ", and the game's turn bans apply to every vehicle"
                        : "it only applies at some times (restriction:conditional) or names no restriction";
                }
                TransportRelationMember[] from = relation.OrderedMembers.Where(m => m.Role == "from" && m.MemberType == TransportRelationMemberType.Way).ToArray();
                TransportRelationMember[] to = relation.OrderedMembers.Where(m => m.Role == "to" && m.MemberType == TransportRelationMemberType.Way).ToArray();
                TransportRelationMember[] via = relation.OrderedMembers.Where(m => m.Role == "via").ToArray();
                if (unusable.Length == 0 && (from.Length != 1 || to.Length != 1 || via.Length == 0)) unusable = "it does not name exactly one from road, one to road and a via point";
                long? viaNode = via.Length == 1 && via[0].MemberType == TransportRelationMemberType.Node ? via[0].Reference : (long?)null;
                RoadPoint at = default;
                if (viaNode.HasValue && nodes.TryGetValue(viaNode.Value, out TransportNode? node))
                {
                    Cs2HorizontalCoordinate p = context.RealToCS2(node.Coordinate);
                    at = new RoadPoint(p.X, p.Z);
                }
                else if (viaNode.HasValue && unusable.Length == 0) unusable = "its via node was not downloaded";
                result.Add(new TurnRestrictionSource(id, restriction, from.Length == 1 ? "osm:way:" + from[0].Reference.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    viaNode, at, to.Length == 1 ? "osm:way:" + to[0].Reference.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    tags.TryGetValue("except", out string? except) ? except : string.Empty, unusable));
            }
            // Restrictions the download parser left out because a road or node they name was not downloaded.
            var represented = new HashSet<long>(dataset.Relations.Select(r => r.OsmRelationId));
            foreach (TransportSourceDisposition d in dataset.Dispositions)
                if (d.ElementType == TransportSourceElementType.Relation && d.Reason == IncompleteReason && !represented.Contains(d.SourceId))
                    result.Add(new TurnRestrictionSource("osm:relation:" + d.SourceId.ToString(CultureInfo.InvariantCulture), string.Empty, string.Empty, null, default, string.Empty,
                        unusable: "a road or node it names lies outside the road download"));
            return result.OrderBy(s => s.SourceId, StringComparer.Ordinal).ToArray();
        }

        // The road download parser's reason for a restriction whose members were not all downloaded.
        private const string IncompleteReason = "incomplete-critical-restriction-membership-outside-acquired-aoi";
    }

    /// <summary>
    /// The turns banned on one approach to a planned junction: the Mod sets the game's forbid-turn
    /// upgrades on the end of the approach's road at the junction.
    /// </summary>
    public sealed class PlannedTurnBan
    {
        public PlannedTurnBan(string endpoint, RoadPoint position, string approachPiece, bool approachEndsAtJunction, RoadPoint approachToward, TurnBans bans,
            IEnumerable<string> features, IEnumerable<string> sources)
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            Position = position;
            ApproachPiece = approachPiece ?? throw new ArgumentNullException(nameof(approachPiece));
            ApproachEndsAtJunction = approachEndsAtJunction;
            ApproachToward = approachToward;
            Bans = bans;
            Features = (features ?? throw new ArgumentNullException(nameof(features))).ToArray();
            Sources = (sources ?? throw new ArgumentNullException(nameof(sources))).ToArray();
        }

        /// <summary>The junction's endpoint identity in the Roads plan.</summary>
        public string Endpoint { get; }

        /// <summary>Where the junction is; the Mod finds the built node here.</summary>
        public RoadPoint Position { get; }

        /// <summary>The piece id of the planned road the traffic arrives on.</summary>
        public string ApproachPiece { get; }

        /// <summary>True when the approach piece ends at the junction, false when it starts there.</summary>
        public bool ApproachEndsAtJunction { get; }

        /// <summary>A point on the approach just before the junction: the Mod picks the built road leaving the node toward it.</summary>
        public RoadPoint ApproachToward { get; }

        public TurnBans Bans { get; }

        /// <summary>The report entries of the restrictions behind the ban.</summary>
        public IReadOnlyList<string> Features { get; }

        /// <summary>The OpenStreetMap relations behind the ban.</summary>
        public IReadOnlyList<string> Sources { get; }
    }

    /// <summary>Turns OpenStreetMap turn restrictions into the game's per-approach turn bans.</summary>
    public static class TurnRestrictionLayer
    {
        public const string Feature = "Turn restrictions";

        // NetUtils.IsTurn (1.6.4f1): a change of direction of up to about 21 degrees is not a turn.
        private const double StraightDegrees = 21d;

        /// <summary>
        /// Attaches each restriction to the approach of its from road at its via junction and bans
        /// the turns it names there. One report entry per built or approximated restriction; skipped
        /// ones are counted per reason.
        /// </summary>
        public static IReadOnlyList<PlannedTurnBan> Attach(RoadsPlan roads, IEnumerable<TurnRestrictionSource> sources, double scale, double mapSizeMetres, List<ReportEntry> report)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            if (sources == null) throw new ArgumentNullException(nameof(sources));
            if (report == null) throw new ArgumentNullException(nameof(report));
            var ends = new Dictionary<string, List<(RoadSubmission Piece, bool AtEnd)>>(StringComparer.Ordinal);
            var positions = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            foreach (RoadSubmission s in roads.Submissions)
            {
                foreach ((string endpoint, RoadPoint at, bool atEnd) in new[] { (s.StartEndpoint, s.Start, false), (s.EndEndpoint, s.End, true) })
                {
                    if (!ends.TryGetValue(endpoint, out var list)) { ends.Add(endpoint, list = new List<(RoadSubmission, bool)>()); positions.Add(endpoint, at); }
                    list.Add((s, atEnd));
                }
            }
            var planned = new HashSet<string>(roads.Submissions.Select(s => s.SourceId), StringComparer.Ordinal);
            double near = MatchDistance.At(TrafficControlLayer.NearMetres, scale), half = mapSizeMetres / 2d;

            var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
            void Skip(string reason) => skipped[reason] = skipped.TryGetValue(reason, out int n) ? n + 1 : 1;
            var byApproach = new Dictionary<(string Endpoint, string Piece), (RoadSubmission Piece, bool AtEnd, TurnBans Bans, List<string> Features, List<string> Sources)>();

            foreach (TurnRestrictionSource source in sources.OrderBy(s => s.SourceId, StringComparer.Ordinal))
            {
                if (source.Unusable.Length != 0) { Skip("not used: " + source.Unusable); continue; }
                if (!source.ViaNode.HasValue) { Skip("not used: it runs via a road rather than one junction, and the game bans turns only at a junction"); continue; }
                if (!Kinds.TryGetValue(source.Restriction, out (TurnBans Direction, bool Only) kind))
                {
                    Skip(source.Restriction == "no_u_turn" || source.Restriction == "only_u_turn"
                        ? "not used: a U-turn restriction; CS2 has no U-turn ban of its own (its left-turn ban would ban the left turns too)"
                        : "not used: " + (source.Restriction.Length == 0 ? "no restriction value" : source.Restriction) + " is not a turn the game can ban");
                    continue;
                }
                if (Math.Abs(source.Via.X) > half || Math.Abs(source.Via.Z) > half) { Skip("not used: outside the map"); continue; }
                if (!planned.Contains(source.FromRoad) || !planned.Contains(source.ToRoad)) { Skip("not used: a road it names is not planned (left out by the Detail level or merged into another)"); continue; }

                // The junction at the via node: its own endpoint, else the nearest one where both roads meet.
                string prefix = "osm:node:" + source.ViaNode.Value.ToString(CultureInfo.InvariantCulture) + ":";
                string? junction = ends.Keys.Where(e => e.StartsWith(prefix, StringComparison.Ordinal) && ends[e].Count >= 3).OrderBy(e => e, StringComparer.Ordinal).FirstOrDefault()
                    ?? ends.Where(p => p.Value.Count >= 3 && p.Value.Any(x => x.Piece.SourceId == source.FromRoad) && p.Value.Any(x => x.Piece.SourceId == source.ToRoad)
                            && Distance(positions[p.Key], source.Via) <= near)
                        .OrderBy(p => Distance(positions[p.Key], source.Via)).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key).FirstOrDefault();
                if (junction == null) { Skip("not used: no planned junction of three or more roads at its via node"); continue; }
                List<(RoadSubmission Piece, bool AtEnd)> arms = ends[junction];
                var from = arms.Where(a => a.Piece.SourceId == source.FromRoad).ToArray();
                var to = arms.Where(a => a.Piece.SourceId == source.ToRoad).ToArray();
                if (from.Length != 1 || to.Length != 1) { Skip("not used: its from or to road runs through the junction, so the turn is ambiguous"); continue; }
                if (from[0].Piece == to[0].Piece) { Skip("not used: it turns back into the road it came from, a U-turn; CS2 has no U-turn ban of its own"); continue; }

                RoadPoint at = positions[junction];
                RoadPoint toward = Toward(from[0].Piece, from[0].AtEnd);
                TurnBans Class((RoadSubmission Piece, bool AtEnd) arm) => Classify(at, toward, Away(arm.Piece, arm.AtEnd));
                TurnBans actual = Class(to[0]);
                if (actual != kind.Direction)
                {
                    Skip("not used: the road it names is not " + Words(kind.Direction) + " as planned");
                    continue;
                }
                var others = arms.Where(a => a.Piece != from[0].Piece && a.Piece != to[0].Piece).Select(a => (a.Piece, Class(a))).ToArray();
                TurnBans bans = kind.Only ? ~kind.Direction & (TurnBans.Left | TurnBans.Right | TurnBans.Straight) & others.Select(o => o.Item2).Aggregate(TurnBans.None, (x, y) => x | y) : kind.Direction;
                string toName = to[0].Piece.Name.Length == 0 ? "an unnamed road" : to[0].Piece.Name;
                string feature = source.Restriction.Replace('_', ' ') + " from " + (from[0].Piece.Name.Length == 0 ? "an unnamed road" : from[0].Piece.Name) + " into " + toName + " (" + source.SourceId + ")";
                string? approximation = null;
                // Another road in the banned or allowed direction is banned or allowed with it.
                string[] alike = others.Where(o => o.Item2 == kind.Direction).Select(o => o.Piece.Name.Length == 0 ? "an unnamed road" : o.Piece.Name).ToArray();
                if (alike.Length != 0)
                    approximation = kind.Only
                        ? "the game bans turns by direction, so the turn into " + string.Join(", ", alike) + " stays allowed too"
                        : "the game bans turns by direction, so it bans the turn into " + string.Join(", ", alike) + " too";
                if (source.Except.Length != 0)
                    approximation = (approximation == null ? string.Empty : approximation + "; ") + "the game bans the turn for every vehicle, OpenStreetMap excepts " + source.Except;
                if (bans == TurnBans.None) { Skip("not used: there is no other road to ban the turn into"); continue; }

                var key = (junction, from[0].Piece.PieceId);
                if (!byApproach.TryGetValue(key, out var ban)) ban = (from[0].Piece, from[0].AtEnd, TurnBans.None, new List<string>(), new List<string>());
                ban.Bans |= bans;
                ban.Features.Add(feature);
                ban.Sources.Add(source.SourceId);
                byApproach[key] = ban;
                report.Add(approximation == null ? new ReportEntry(Outcome.Built, feature, string.Empty) : new ReportEntry(Outcome.Approximated, feature, approximation));
            }
            foreach (KeyValuePair<string, int> pair in skipped) report.Add(new ReportEntry(Outcome.Skipped, Feature, pair.Key, pair.Value));
            return byApproach.OrderBy(p => p.Key.Endpoint, StringComparer.Ordinal).ThenBy(p => p.Key.Piece, StringComparer.Ordinal)
                .Select(p => new PlannedTurnBan(p.Key.Endpoint, positions[p.Key.Endpoint], p.Key.Piece, p.Value.AtEnd, Toward(p.Value.Piece, p.Value.AtEnd), p.Value.Bans, p.Value.Features, p.Value.Sources))
                .ToArray();
        }

        private static readonly Dictionary<string, (TurnBans, bool)> Kinds = new Dictionary<string, (TurnBans, bool)>(StringComparer.Ordinal)
        {
            { "no_left_turn", (TurnBans.Left, false) },
            { "no_right_turn", (TurnBans.Right, false) },
            { "no_straight_on", (TurnBans.Straight, false) },
            { "only_left_turn", (TurnBans.Left, true) },
            { "only_right_turn", (TurnBans.Right, true) },
            { "only_straight_on", (TurnBans.Straight, true) }
        };

        private static string Words(TurnBans direction) => direction == TurnBans.Left ? "a left turn" : direction == TurnBans.Right ? "a right turn" : "straight on";

        // The point on a piece next to the junction end: its control point there, else its other end.
        private static RoadPoint Toward(RoadSubmission piece, bool atEnd)
        {
            RoadPoint end = atEnd ? piece.End : piece.Start;
            foreach (RoadPoint p in atEnd ? new[] { piece.Control2, piece.Control1, piece.Start } : new[] { piece.Control1, piece.Control2, piece.End })
                if (Distance(p, end) > 0.01) return p;
            return end;
        }

        private static RoadPoint Away(RoadSubmission piece, bool atEnd) => Toward(piece, atEnd);

        // Driving from 'toward' into the junction, then out toward 'away': left, right or straight (Z points north, X east).
        private static TurnBans Classify(RoadPoint junction, RoadPoint toward, RoadPoint away)
        {
            double hx = junction.X - toward.X, hz = junction.Z - toward.Z;
            double ex = away.X - junction.X, ez = away.Z - junction.Z;
            double degrees = Math.Atan2(hx * ez - hz * ex, hx * ex + hz * ez) * 180d / Math.PI;
            if (Math.Abs(degrees) <= StraightDegrees) return TurnBans.Straight;
            return degrees > 0 ? TurnBans.Left : TurnBans.Right;
        }

        private static double Distance(RoadPoint a, RoadPoint b)
        {
            double dx = a.X - b.X, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }
    }
}
