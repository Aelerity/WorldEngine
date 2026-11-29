using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The Road names Layer: after the roads are built, the Mod gives each street the game formed
    /// from them (CS2 joins connected roads of one kind into a street) the source name of its roads.
    /// The names travel on the road submissions; this plan only says that the Layer is applied.
    /// </summary>
    public sealed class RoadNamesPlan
    {
        public RoadNamesPlan(RoadsPlan roads)
        {
            Roads = roads ?? throw new ArgumentNullException(nameof(roads));
        }

        /// <summary>The roads whose names are applied; each submission carries its name.</summary>
        public RoadsPlan Roads { get; }
    }

    /// <summary>A built road piece inside a game street, with the length the game built of it.</summary>
    public readonly struct StreetPiece
    {
        public StreetPiece(RoadSubmission submission, double lengthMetres)
        {
            Submission = submission ?? throw new ArgumentNullException(nameof(submission));
            LengthMetres = lengthMetres;
        }

        public RoadSubmission Submission { get; }
        public double LengthMetres { get; }
    }

    /// <summary>
    /// One street as the game formed it from built roads. It can hold roads with different source
    /// names; it takes the name that covers the greatest length, leaving out side streets when the
    /// plan is known (<see cref="StreetNamer"/>).
    /// </summary>
    public sealed class GameStreet
    {
        public GameStreet(IEnumerable<StreetPiece> pieces) : this(pieces, Array.Empty<string>()) { }

        internal GameStreet(IEnumerable<StreetPiece> pieces, ICollection<string> sideStreets)
        {
            Pieces = (pieces ?? throw new ArgumentNullException(nameof(pieces))).ToArray();
            string[] byLength = Pieces.Where(p => p.Submission.Name.Length != 0)
                .GroupBy(p => p.Submission.Name, StringComparer.Ordinal)
                .Select(g => (Name: g.Key, Length: g.Sum(p => p.LengthMetres)))
                .OrderByDescending(n => n.Length).ThenBy(n => n.Name, StringComparer.Ordinal)
                .Select(n => n.Name).ToArray();
            Name = byLength.FirstOrDefault(n => !sideStreets.Contains(n)) ?? byLength.FirstOrDefault();
            Shown = Name;
        }

        private GameStreet(GameStreet street, string? customName)
        {
            Pieces = street.Pieces;
            Name = street.Name;
            ShowsGameName = string.IsNullOrWhiteSpace(customName);
            Shown = ShowsGameName || customName == NoLabel ? null : customName;
        }

        /// <summary>
        /// The custom name given to a street none of whose roads has a name (ticket #117), so the game
        /// shows no label instead of one of its random street names: a zero-width space (U+200B). The
        /// game removes a null or white-space custom name (Game.UI.NameSystem.SetCustomName) and then
        /// draws the street's random name; U+200B is not white space and draws nothing.
        /// </summary>
        public const string NoLabel = "​";

        public IReadOnlyList<StreetPiece> Pieces { get; }

        /// <summary>The name to give the street, or null when none of its roads has one.</summary>
        public string? Name { get; }

        /// <summary>
        /// The name the game shows on the street: <see cref="Name"/> until the Mod read the street
        /// back from the game (<see cref="AsShown"/>); null when it shows no name of ours.
        /// </summary>
        public string? Shown { get; }

        /// <summary>True when the game shows one of its own random street names on the street (it carries no custom name).</summary>
        public bool ShowsGameName { get; }

        /// <summary>This street as the game shows it once named: <paramref name="customName"/> is the
        /// street's custom name in the game: null when it has none (the game draws a random name),
        /// <see cref="NoLabel"/> when it shows no label.</summary>
        public GameStreet AsShown(string? customName) => new GameStreet(this, customName);
    }

    /// <summary>
    /// The roads on the map before an Import (the game's road edges as cubic curves: start, two
    /// control points, end). The Road names Layer leaves the game's name on a street holding one,
    /// unless one of the Import's roads in it has a name.
    /// </summary>
    public sealed class RoadsBeforeImport
    {
        public static readonly RoadsBeforeImport None = new RoadsBeforeImport(Array.Empty<RoadPoint[]>());

        private readonly BuiltEdgeMatcher _matcher;

        public RoadsBeforeImport(IEnumerable<RoadPoint[]> curves)
        {
            if (curves == null) throw new ArgumentNullException(nameof(curves));
            var roads = new List<RoadSubmission>();
            foreach (RoadPoint[] c in curves)
            {
                if (c == null || c.Length != 4) throw new ArgumentException("each road is a cubic curve of four points", nameof(curves));
                string id = "before:" + roads.Count.ToString(CultureInfo.InvariantCulture);
                roads.Add(new RoadSubmission("road on the map before the Import", id, id, string.Empty, id + ":s", id + ":e", c[0], c[1], c[2], c[3]));
            }
            Count = roads.Count;
            _matcher = new BuiltEdgeMatcher(roads);
        }

        public int Count { get; }

        /// <summary>True when at least half of the built edge runs along a road from before the Import.</summary>
        public bool Holds(IReadOnlyList<RoadPoint> edge)
        {
            if (edge == null) throw new ArgumentNullException(nameof(edge));
            if (Count == 0) return false;
            double length = 0;
            for (int k = 0; k + 1 < edge.Count; k++)
                length += Math.Sqrt((edge[k + 1].X - edge[k].X) * (edge[k + 1].X - edge[k].X) + (edge[k + 1].Z - edge[k].Z) * (edge[k + 1].Z - edge[k].Z));
            return length > 0 && _matcher.Match(edge).Sum(p => p.LengthMetres) >= 0.5 * length;
        }
    }

    /// <summary>
    /// The game's streets (CS2 aggregates of road edges) after an Import, gathered edge by edge, and
    /// the label each takes (ticket-129): the name <see cref="StreetNamer"/> chooses; <see cref="GameStreet.NoLabel"/>
    /// when none of its roads has a name; the game's own name (label null) only when none of its
    /// roads has a name and it also holds a road that was on the map before the Import. An edge
    /// lying on no planned piece is still the Import's (the game moved, split or rebuilt it), so it
    /// never keeps a street from being labelled; a street none of whose edges matched a planned
    /// piece is the Import's too, unless its edges are roads from before.
    /// </summary>
    /// <typeparam name="TStreet">The game's handle of a street (the aggregate entity in the Mod).</typeparam>
    public sealed class ImportStreets<TStreet> where TStreet : notnull
    {
        private readonly BuiltEdgeMatcher _planned;
        private readonly RoadsBeforeImport _before;
        private readonly StreetNamer _namer;
        private readonly Dictionary<TStreet, (List<StreetPiece> Pieces, bool Ours, bool Before)> _streets = new Dictionary<TStreet, (List<StreetPiece>, bool, bool)>();
        private readonly List<TStreet> _order = new List<TStreet>();

        public ImportStreets(RoadsPlan roads, RoadsBeforeImport? before = null)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            _planned = new BuiltEdgeMatcher(roads.Submissions);
            _before = before ?? RoadsBeforeImport.None;
            _namer = new StreetNamer(roads);
        }

        /// <summary>One road edge of the game's street <paramref name="street"/>, as a polyline along its curve.</summary>
        public void Add(TStreet street, IReadOnlyList<RoadPoint> edge)
        {
            IReadOnlyList<StreetPiece> found = _planned.Match(edge);
            if (!_streets.TryGetValue(street, out var s)) { s = (new List<StreetPiece>(), false, false); _order.Add(street); }
            s.Pieces.AddRange(found);
            if (found.Count > 0 || !_before.Holds(edge)) s.Ours = true;
            else s.Before = true;
            _streets[street] = s;
        }

        /// <summary>Each street holding a road of the Import, with the street as named and the label to give it (null: leave the game's name).</summary>
        public IReadOnlyList<(TStreet Street, GameStreet Game, string? Label)> Streets() =>
            _order.Where(k => _streets[k].Ours).Select(k =>
            {
                var s = _streets[k];
                GameStreet street = _namer.Street(s.Pieces);
                return (k, street, street.Name ?? (s.Before ? null : GameStreet.NoLabel));
            }).ToList();
    }

    /// <summary>
    /// Chooses the name of each street the game formed, knowing the planned roads. The game joins
    /// the edges meeting at a node by the straightest mutual continuation among edges of one
    /// aggregate type, whatever their names (Game.Net.AggregateSystem, CS2 1.6.4f1), so a side
    /// street ending at a road can be joined to it, for example where a divided road's carriageways
    /// meet at a T junction. A side street never names the road it meets: a name whose road ends at
    /// a junction inside the street, where another name of the street runs on past that junction
    /// outside the street, is left out of the choice (unless every name of the street is).
    /// </summary>
    public sealed class StreetNamer
    {
        private readonly ILookup<string, RoadSubmission> _byEndpoint;

        public StreetNamer(RoadsPlan roads)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            _byEndpoint = roads.Submissions.SelectMany(s => new[] { (End: s.StartEndpoint, Road: s), (End: s.EndEndpoint, Road: s) })
                .ToLookup(e => e.End, e => e.Road, StringComparer.Ordinal);
        }

        /// <summary>The street the game formed from these pieces, with the name it should carry.</summary>
        public GameStreet Street(IEnumerable<StreetPiece> pieces)
        {
            StreetPiece[] all = (pieces ?? throw new ArgumentNullException(nameof(pieces))).ToArray();
            var inside = new HashSet<RoadSubmission>(all.Select(p => p.Submission.Planned));
            var side = new HashSet<string>(StringComparer.Ordinal);
            foreach (RoadSubmission s in inside)
            {
                if (s.Name.Length == 0) continue;
                foreach (string node in new[] { s.StartEndpoint, s.EndEndpoint })
                {
                    RoadSubmission[] here = _byEndpoint[node].ToArray();
                    if (RunsOnPast(here, inside, s, node)) continue;
                    // s's road ends here, while another name of the street runs on past this junction outside it.
                    if (here.Any(o => inside.Contains(o) && o.Name.Length != 0 && !string.Equals(o.Name, s.Name, StringComparison.Ordinal)
                            && RunsOnPast(here, inside, o, node)))
                        side.Add(s.Name);
                }
            }
            return new GameStreet(all, side);
        }

        // A piece of the same name outside the street leaves the junction on the far side from the
        // piece inside it (more than 120 degrees apart): the road runs on through the junction. The
        // other carriageway of a divided road leaves on the same side, so it does not count.
        private static bool RunsOnPast(IEnumerable<RoadSubmission> here, HashSet<RoadSubmission> inside, RoadSubmission piece, string node)
        {
            (double x, double z) d = Away(piece, node);
            return here.Any(o => !inside.Contains(o) && string.Equals(o.Name, piece.Name, StringComparison.Ordinal)
                && Away(o, node) is var e && d.x * e.x + d.z * e.z < -0.5);
        }

        // The unit direction in which the piece leaves the junction.
        private static (double x, double z) Away(RoadSubmission s, string node)
        {
            bool atStart = string.Equals(s.StartEndpoint, node, StringComparison.Ordinal);
            RoadPoint from = atStart ? s.Start : s.End;
            foreach (RoadPoint to in atStart ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
            {
                double dx = to.X - from.X, dz = to.Z - from.Z, length = Math.Sqrt(dx * dx + dz * dz);
                if (length > 1e-6) return (dx / length, dz / length);
            }
            return (0, 0);
        }
    }

    public static class RoadNamesReport
    {
        private const string NotFound = "not found in the game's streets after the roads were built";
        private const string Refused = "not named: the game refused the road, so it was not built";

        /// <summary>
        /// The street name a player sees for an OpenStreetMap road: its <c>name</c> tag; for an
        /// unnamed numbered road its <c>ref</c> (route number, several joined by " / ", for example
        /// "I 80 / US 40"); empty when it has neither.
        /// </summary>
        /// <remarks>Roads with neither keep an empty name; the Mod shows them without a name (RoadNamingSystem).</remarks>
        public static string StreetName(string? name, string? reference)
        {
            if (!string.IsNullOrWhiteSpace(name)) return name!.Trim();
            return string.Join(" / ", (reference ?? string.Empty).Split(';').Select(r => r.Trim()).Where(r => r.Length != 0));
        }

        /// <summary>
        /// The street name for an OpenStreetMap road: <see cref="StreetName(string?, string?)"/>, except
        /// that an unnamed ramp (highway=*_link) is named from its signpost tags (ticket #117), so the
        /// game does not show one of its random street names on it:
        /// <list type="bullet">
        /// <item>its target: up to two <c>destination:ref</c> values joined by " / ", else the first <c>destination</c> value;</item>
        /// <item>with an exit number (<c>junction:ref</c>): "Exit 21A to H-1 West", or "Exit 21A" without a target;</item>
        /// <item>without one: "Ramp to H-1 West";</item>
        /// <item>with neither but a route number (<c>ref</c>): "H-1 ramp";</item>
        /// <item>otherwise empty, like any other road without a name or route number.</item>
        /// </list>
        /// </summary>
        public static string StreetName(Transport.TransportWay way)
        {
            if (way == null) throw new ArgumentNullException(nameof(way));
            Transport.TransportWaySemantics s = way.Semantics;
            if (!string.IsNullOrWhiteSpace(s.Name) || !IsRamp(s.Highway)) return StreetName(s.Name, s.Reference);
            return RampName(way);
        }

        /// <summary>True when <see cref="StreetName(Transport.TransportWay)"/> built the road's name from its signpost tags.</summary>
        public static bool HasDerivedName(Transport.TransportWay way)
        {
            if (way == null) throw new ArgumentNullException(nameof(way));
            return string.IsNullOrWhiteSpace(way.Semantics.Name) && IsRamp(way.Semantics.Highway) && RampName(way).Length != 0;
        }

        private static bool IsRamp(string highway) => highway.EndsWith("_link", StringComparison.Ordinal);

        private static string RampName(Transport.TransportWay way)
        {
            string exit = Values(way, "junction:ref").FirstOrDefault() ?? string.Empty;
            string target = string.Join(" / ", Values(way, "destination:ref").Take(2));
            if (target.Length == 0) target = Values(way, "destination").FirstOrDefault() ?? string.Empty;
            if (exit.Length != 0) return target.Length != 0 ? "Exit " + exit + " to " + target : "Exit " + exit;
            if (target.Length != 0) return "Ramp to " + target;
            string route = StreetName(null, way.Semantics.Reference);
            return route.Length != 0 ? route + " ramp" : string.Empty;
        }

        // A tag's values: OpenStreetMap separates several by ';'.
        private static IEnumerable<string> Values(Transport.TransportWay way, string key) =>
            way.Tags.Where(t => string.Equals(t.Key, key, StringComparison.Ordinal))
                .SelectMany(t => (t.Value ?? string.Empty).Split(';')).Select(v => v.Trim()).Where(v => v.Length != 0);

        private const string NoNameFeature = "roads with no name in OpenStreetMap";
        private const string NoNameReason = "shown without a name, instead of one of the game's random street names";
        private const string DerivedReason = "no name in OpenStreetMap: named from its signpost tags (exit number, destination or route number)";

        /// <summary>
        /// The Road names Layer's planned entries: each named source road once, as built (a ramp
        /// named from its signposts, <see cref="RoadsPlan.DerivedNameSources"/>, as approximated), and
        /// one summary entry skipping the roads with no name at all.
        /// </summary>
        public static IEnumerable<ReportEntry> Planned(RoadsPlan roads)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            var entries = NamedRoads(roads).Select(r => roads.DerivedNameSources.Contains(r.Key)
                ? new ReportEntry(Outcome.Approximated, FeatureOf(r.First()), DerivedReason)
                : new ReportEntry(Outcome.Built, FeatureOf(r.First()), string.Empty)).ToList();
            int unnamed = roads.Submissions.Where(s => s.Name.Length == 0).Select(s => s.SourceId).Distinct(StringComparer.Ordinal).Count();
            if (unnamed > 0) entries.Add(new ReportEntry(Outcome.Skipped, NoNameFeature, NoNameReason, unnamed));
            return entries;
        }

        internal static RoadNamesPlan? Plan(bool roadsRequested, RoadsPlan? roads, List<ReportEntry> report)
        {
            if (!roadsRequested)
            {
                report.Add(new ReportEntry(Outcome.Skipped, "Road names", "road names need the Roads Layer, which was not selected"));
                return null;
            }
            if (roads == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, "Road names", "no roads were planned, so there is nothing to name"));
                return null;
            }
            report.AddRange(Planned(roads));
            return new RoadNamesPlan(roads);
        }

        /// <summary>
        /// The report after the Mod named the game's streets. A source road all of whose pieces sit in
        /// streets the game shows with its name (<see cref="GameStreet.Shown"/>) is built; one whose
        /// pieces sit (partly) in streets shown with another name, or none, is approximated with the
        /// name shown; one not found in the game is skipped. When naming failed as a
        /// whole, every name is skipped with <paramref name="failure"/> as reason.
        /// </summary>
        /// <param name="named">The streets the Mod named (or found unnamed), each with its pieces.</param>
        /// <param name="refusals">The pieces the game refused (Roads Layer): a road all of whose pieces were
        /// refused is skipped as not built; refused pieces of a road otherwise built are not counted.</param>
        public static ImportReport WithRoadNames(this ImportReport report, RoadsPlan roads, IEnumerable<GameStreet> named, string? failure = null,
            IEnumerable<RoadRefusal>? refusals = null)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            if (named == null) throw new ArgumentNullException(nameof(named));

            var outcomes = new Dictionary<string, ReportEntry>(StringComparer.Ordinal);
            var unnamedEntries = new List<ReportEntry>();
            if (!string.IsNullOrEmpty(failure))
            {
                foreach (IGrouping<string, RoadSubmission> road in NamedRoads(roads))
                    outcomes[FeatureOf(road.First())] = new ReportEntry(Outcome.Skipped, FeatureOf(road.First()), "could not be named: " + failure);
                int unnamed = roads.Submissions.Where(s => s.Name.Length == 0).Select(s => s.SourceId).Distinct(StringComparer.Ordinal).Count();
                if (unnamed > 0)
                    outcomes[NoNameFeature] = new ReportEntry(Outcome.Skipped, NoNameFeature, "the game may show its random street names on them: could not be named: " + failure, unnamed);
            }
            else
            {
                // The names each submission's built pieces ended up with (null: no label; GameName: the game's random name).
                var received = new Dictionary<RoadSubmission, HashSet<string?>>();
                foreach (GameStreet street in named)
                    foreach (StreetPiece piece in street.Pieces)
                    {
                        if (!received.TryGetValue(piece.Submission, out HashSet<string?>? names)) received.Add(piece.Submission, names = new HashSet<string?>());
                        names.Add(street.ShowsGameName ? GameName : street.Shown);
                    }

                // Pieces the game did not build at all; a piece with only some retry parts refused was built.
                RoadRefusal[] allRefusals = (refusals ?? Enumerable.Empty<RoadRefusal>()).ToArray();
                HashSet<RoadSubmission> refused = RoadsReport.NotBuilt(allRefusals);
                ILookup<string, RoadRefusal> refusalsBySource = allRefusals.ToLookup(r => r.Submission.SourceId, StringComparer.Ordinal);
                foreach (IGrouping<string, RoadSubmission> road in NamedRoads(roads))
                {
                    string feature = FeatureOf(road.First());
                    string own = road.First().Name;
                    if (road.All(refused.Contains)) { outcomes[feature] = new ReportEntry(Outcome.Skipped, feature, RefusedBecause(refusalsBySource[road.Key])); continue; }
                    int total = 0, carrying = 0, missing = 0;
                    var others = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (RoadSubmission s in road)
                    {
                        if (refused.Contains(s) && !received.ContainsKey(s)) continue;
                        total++;
                        if (!received.TryGetValue(s, out HashSet<string?>? names)) { missing++; continue; }
                        bool onlyOwn = true;
                        foreach (string? n in names)
                            if (!string.Equals(n, own, StringComparison.Ordinal)) { onlyOwn = false; others.Add(n == null ? "no name" : n == GameName ? RandomName : "\"" + n + "\""); }
                        if (onlyOwn) carrying++;
                    }

                    if (carrying == total)
                    {
                        outcomes[feature] = roads.DerivedNameSources.Contains(road.Key)
                            ? new ReportEntry(Outcome.Approximated, feature, DerivedReason)
                            : new ReportEntry(Outcome.Built, feature, string.Empty);
                        continue;
                    }
                    if (missing == total) { outcomes[feature] = new ReportEntry(Outcome.Skipped, feature, NotFound); continue; }
                    var reasons = new List<string>
                    {
                        carrying.ToString(CultureInfo.InvariantCulture) + " of its " + total.ToString(CultureInfo.InvariantCulture) + " pieces carry its name"
                    };
                    if (others.Count > 0)
                        reasons.Add("the game joined part of it into another street and shows " + string.Join(", ", others) + " there");
                    if (missing > 0)
                        reasons.Add(missing.ToString(CultureInfo.InvariantCulture) + " pieces were " + NotFound);
                    outcomes[feature] = new ReportEntry(Outcome.Approximated, feature, string.Join("; ", reasons));
                }

                unnamedEntries.AddRange(UnnamedAsShown(roads, received, refused));
            }

            return new ImportReport(report.Layers.Select(layer => layer.Layer != Layer.RoadNames ? layer : new LayerReport(Layer.RoadNames,
                layer.Entries.SelectMany<ReportEntry, ReportEntry>(e =>
                    e.Feature == NoNameFeature && e.Outcome == Outcome.Skipped && unnamedEntries.Count > 0 ? unnamedEntries
                    : new[] { (e.Outcome != Outcome.Skipped || e.Feature == NoNameFeature) && outcomes.TryGetValue(e.Feature, out ReportEntry? updated) ? updated : e }))));
        }

        // Marks a piece in a street on which the game shows one of its random names.
        private const string GameName = "\0game";
        private const string RandomName = "one of the game's random street names";

        // The roads without a name by what the game shows on them (ticket-129): no label, the name of the
        // street they were joined into, a random name, not found, or not built. Each source road counts
        // once, by the worst of its pieces.
        private static IEnumerable<ReportEntry> UnnamedAsShown(RoadsPlan roads, Dictionary<RoadSubmission, HashSet<string?>> received, HashSet<RoadSubmission> refused)
        {
            int hidden = 0, joined = 0, random = 0, missing = 0, notBuilt = 0;
            foreach (IGrouping<string, RoadSubmission> road in roads.Submissions.Where(s => s.Name.Length == 0).GroupBy(s => s.SourceId, StringComparer.Ordinal))
            {
                if (road.All(refused.Contains)) { notBuilt++; continue; }
                var shown = new HashSet<string?>();
                bool any = false;
                foreach (RoadSubmission s in road)
                    if (received.TryGetValue(s, out HashSet<string?>? names)) { any = true; shown.UnionWith(names); }
                if (!any) missing++;
                else if (shown.Contains(GameName)) random++;
                else if (shown.Any(n => n != null)) joined++;
                else hidden++;
            }
            if (hidden > 0) yield return new ReportEntry(Outcome.Skipped, NoNameFeature, NoNameReason, hidden);
            if (joined > 0) yield return new ReportEntry(Outcome.Approximated, NoNameFeature,
                "the game joined them into the street of a named road and shows that road's name on them", joined);
            if (random > 0) yield return new ReportEntry(Outcome.Skipped, NoNameFeature,
                "the game shows " + RandomName + " on them: their street also holds roads that were on the map before the Import, or the game re-formed it after naming", random);
            if (missing > 0) yield return new ReportEntry(Outcome.Skipped, NoNameFeature, NotFound, missing);
            if (notBuilt > 0) yield return new ReportEntry(Outcome.Skipped, NoNameFeature, Refused, notBuilt);
        }

        // "not named: the game refused the road, so it was not built (invalid shape; in water)": the
        // Roads Layer's reasons, without the "the game refused it: " each of them starts with.
        private static string RefusedBecause(IEnumerable<RoadRefusal> refusals)
        {
            const string prefix = "the game refused it: ";
            string[] causes = refusals.Select(r => r.Reason.StartsWith(prefix, StringComparison.Ordinal) ? r.Reason.Substring(prefix.Length) : r.Reason)
                .Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToArray();
            return causes.Length == 0 ? Refused : Refused + " (" + string.Join("; ", causes) + ")";
        }

        private static IEnumerable<IGrouping<string, RoadSubmission>> NamedRoads(RoadsPlan roads) =>
            roads.Submissions.Where(s => s.Name.Length != 0).GroupBy(s => s.SourceId, StringComparer.Ordinal);

        private static string FeatureOf(RoadSubmission s) => "name \"" + s.Name + "\" on road " + s.SourceId;
    }
}
