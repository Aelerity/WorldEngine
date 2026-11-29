using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    internal static class MotorwayClearance
    {
        internal static void Resolve(RoadsPlan plan, RoadCatalogue catalogue, IReadOnlyDictionary<string, string> highways,
            Func<double, double, double> ground, WaterPlan? water, List<ReportEntry> report, HashSet<RoadSubmission> throughRepairs, RoadRepairWater? repairWater = null)
        {
            var pieces = plan.Submissions.ToArray();
            var types = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var mainlines = new HashSet<string>(highways.Where(w => w.Value == "motorway").Select(w => w.Key), StringComparer.Ordinal);
            bool Mainline(RoadSubmission s) => mainlines.Contains(s.SourceId);
            if (!pieces.Any(Mainline)) return;
            var mainlineEnds = pieces.Where(Mainline).SelectMany(s => SubmissionBatches.Endpoints(s).Select(id => (id, s)))
                .ToLookup(a => a.id, a => a.s, StringComparer.Ordinal);
            // Cleanup can absorb the last mapped way of a street into its neighbour on the same
            // street. At the source junction that continuation still belongs to the motorway exit.
            var approachNames = plan.SourceGraph!.Edges.Where(e => e.PrimaryName.Length != 0)
                .SelectMany(e => new[] { (Id: e.FromNodeId, e.PrimaryName), (Id: e.ToNodeId, e.PrimaryName) })
                .Where(e => mainlineEnds.Contains(e.Id)).ToLookup(e => e.Id, e => e.PrimaryName, StringComparer.Ordinal);
            var groundContinuations = new HashSet<RoadSubmission>(pieces.Where(s => s.Level == 0 && !Mainline(s)
                && SubmissionBatches.Endpoints(s).Any(id => approachNames[id].Contains(s.Name, StringComparer.Ordinal)
                    || mainlineEnds[id].Any(m => plan.ShareSourceNode(s, m)))));

            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) ? t.WidthMeters : 8d;
            bool Protect(RoadSubmission a, RoadSubmission b)
            {
                bool aMotorway = Mainline(a), bMotorway = Mainline(b);
                if (aMotorway == bMotorway || a.Level < 0 || b.Level < 0) return false;
                RoadSubmission mainline = aMotorway ? a : b, other = aMotorway ? b : a;
                // A raised ramp near a repaired through piece must clear it before either is
                // handed over. Elsewhere raised ramps keep their planned joins for strict preview.
                bool groundStreet = other.Level == 0 && (!highways.TryGetValue(other.SourceId, out string highway)
                    || highway != "motorway_link" && highway != "trunk") && !groundContinuations.Contains(other);
                bool repairedDeck = other.Level == mainline.Level && throughRepairs.Contains(mainline)
                    && (!mainline.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)
                        || !SubmissionBatches.Endpoints(other).Any(id => mainlineEnds[id].Any(m => m.PieceId == mainline.PieceId)));
                return (groundStreet || repairedDeck) && !plan.ShareSourceNode(a, b);
            }
            bool Conflicts(Clearance.Overlap overlap, IReadOnlyList<RoadSubmission> roads)
            {
                var m = Clearance.Measure(overlap, (i, t, g) => roads[i].Level == 0 ? g : roads[i].HeightAt(t),
                    roads, types, i => Clearance.Elevated(roads[i], ground), actualUpperRange: true);
                return m.Gap < m.Need;
            }

            // First use the deck fitter, including overlaps below the game's clearance-error threshold.
            var overlaps = Clearance.Overlaps(pieces, Width, ground, anchor: i => Mainline(pieces[i]),
                pairFilter: (i, j) => Protect(pieces[i], pieces[j]));
            if (overlaps.Any(o => (pieces[o.A].Level > 0 || pieces[o.B].Level > 0) && Conflicts(o, pieces)))
                DeckClearance.Raise(plan, catalogue, ground, report, plan.SourceLevels, protect: Protect, water: repairWater);

            var conflicts = new Dictionary<int, SortedSet<string>>();
            foreach (Clearance.Overlap o in overlaps)
                if (Conflicts(o, pieces)) Add(o.B, o.A);
            // A synthetic join is a conflict even when the wide road's centre curve has already been raised clear.
            foreach (var join in pieces.SelectMany((s, i) => SubmissionBatches.Endpoints(s).Select(id => (id, i))).GroupBy(a => a.id))
                foreach (var deck in join.Where(a => Mainline(pieces[a.i])))
                    foreach (var street in join.Where(a => Protect(pieces[deck.i], pieces[a.i]))) Add(street.i, deck.i);
            if (conflicts.Count == 0) return;

            var leftOut = new HashSet<RoadSubmission>();
            var clipped = new Dictionary<RoadSubmission, List<RoadSubmission>>();
            var grid = new RaisedShape.Grid();
            var cutEnds = new List<RoadSubmission>();
            for (int i = 0; i < pieces.Length; i++)
                if (pieces[i].Level >= 0) grid.Add(i, RoadsFinish.Bounds(pieces[i], Width(pieces[i]) / 2));
            var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var conflict in conflicts)
            {
                int i = conflict.Key;
                RoadSubmission s = pieces[i];
                string roads = string.Join(", ", conflict.Value);
                RoadSubmission? shifted = Shift(i);
                if (shifted != null)
                {
                    pieces[i] = shifted;
                    grid.Add(i, RoadsFinish.Bounds(shifted, Width(shifted) / 2));
                    Note(s, "its course was shifted sideways to clear " + roads);
                }
                else
                {
                    leftOut.Add(s);
                    List<RoadSubmission> retained = ClipGroundPiece(i);
                    if (retained.Count > 0)
                    {
                        clipped.Add(s, retained);
                        foreach (RoadSubmission end in retained)
                        {
                            grid.Add(pieces.Length + cutEnds.Count, RoadsFinish.Bounds(end, Width(end) / 2));
                            cutEnds.Add(end);
                        }
                    }
                    double omitted = RoadsFinish.LengthOf(s) - retained.Sum(RoadsFinish.LengthOf);
                    Note(s, FormattableString.Invariant($"its {omitted:0.0} m stretch was left out because it could not clear {roads} without an unmapped junction"));
                }
            }
            var retainedPieces = new List<RoadSubmission>(pieces.Length);
            foreach (RoadSubmission piece in pieces)
            {
                if (clipped.TryGetValue(piece, out var ends)) retainedPieces.AddRange(ends);
                else if (!leftOut.Contains(piece)) retainedPieces.Add(piece);
            }
            repairWater?.KeepFlowOrder();
            plan.Submissions = retainedPieces;
            var remaining = new HashSet<string>(plan.Submissions.Select(s => s.Feature), StringComparer.Ordinal);
            if (leftOut.Count > 0 && (plan.MapEdgeEnds.Count > 0 || plan.OutsideConnections.Count > 0))
            {
                var liveEnds = new HashSet<string>(plan.Submissions.SelectMany(SubmissionBatches.Endpoints), StringComparer.Ordinal);
                plan.MapEdgeEnds = plan.MapEdgeEnds.Where(e => liveEnds.Contains(e.Endpoint)).ToArray();
                foreach (PlannedOutsideConnection connection in plan.OutsideConnections.Where(e => !liveEnds.Contains(e.Endpoint)))
                    plan.OutsideConnectionsLeftOut = plan.OutsideConnectionsLeftOut.Append(new ReportEntry(Outcome.Skipped,
                        "outside connection " + connection.Feature, "no outside connection: the road here could not clear the motorway")).ToArray();
                plan.OutsideConnections = plan.OutsideConnections.Where(e => liveEnds.Contains(e.Endpoint)).ToArray();
            }
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out var reasons)) continue;
                report[i] = new ReportEntry(remaining.Contains(e.Feature) ? Outcome.Approximated : Outcome.Skipped, e.Feature,
                    string.Join("; ", new[] { e.Reason }.Where(r => r.Length != 0).Concat(reasons)), e.Count);
            }

            void Add(int street, int deck)
            {
                if (!conflicts.TryGetValue(street, out var names)) conflicts.Add(street, names = new SortedSet<string>(StringComparer.Ordinal));
                names.Add(pieces[deck].Feature);
            }

            void Note(RoadSubmission s, string note)
            {
                if (!notes.TryGetValue(s.Feature, out var list)) notes.Add(s.Feature, list = new List<string>());
                list.Add(note);
            }

            List<RoadSubmission> ClipGroundPiece(int i)
            {
                RoadSubmission s = pieces[i];
                var retained = new List<RoadSubmission>(2);
                double minimum = s.MinimumLengthMetres;
                if (s.Level != 0 || minimum <= 0) return retained;
                double[]? cuts = RoadsFinish.Cuts(s, minimum, minimum);
                if (cuts == null) return retained;
                var nearby = Nearby(s, 0).Where(road => Protect(s, road)).Prepend(s).ToArray();
                string cutId = "motorway-cut:" + s.PieceId + ":" + s.StartEndpoint + ":" + s.EndEndpoint;
                int left = 0;
                for (int k = cuts.Length - 2; k > 0; k--)
                    if (Retain(0, k)) { left = k; break; }
                for (int k = left + 1; k < cuts.Length - 1; k++)
                    if (Retain(k, cuts.Length - 1)) break;
                return retained;

                bool Retain(int a, int b)
                {
                    var part = RoadsFinish.Segment(s, cuts[a], cuts[b], a == 0 ? s.StartEndpoint : cutId + ":start",
                        b == cuts.Length - 1 ? s.EndEndpoint : cutId + ":end", ground);
                    part.MinimumLengthMetres = minimum;
                    part.TramTracks = s.TramTracks;
                    if (RoadsFinish.LengthOf(part) + RoadsRetry.LengthToleranceMetres < minimum
                        || nearby.Skip(1).Any(road => Clearance.Touch(part, road))) return false;
                    nearby[0] = part;
                    if (Clearance.Overlaps(nearby, Width, ground, anchor: n => n == 0).Any(o => Conflicts(o, nearby))
                        || repairWater?.KeepsFreeboard(null, part) == false) return false;
                    RoadsFinish.AddRetryParts(part, cutId + ":" + a,
                        s.RetryParts.FirstOrDefault()?.MinimumLengthMetres ?? minimum, ground);
                    retained.Add(part);
                    return true;
                }
            }

            IEnumerable<RoadSubmission> Nearby(RoadSubmission s, double margin)
            {
                var box = RoadsFinish.Bounds(s, margin + Width(s) / 2);
                return grid.Nearby(box).Select(i => i < pieces.Length ? pieces[i] : cutEnds[i - pieces.Length])
                    .Where(p => p != s && !leftOut.Contains(p) && InRange(p));

                bool InRange(RoadSubmission road)
                {
                    var b = RoadsFinish.Bounds(road, Width(road) / 2);
                    return road.Level >= 0 && box.MinX <= b.MaxX && box.MaxX >= b.MinX && box.MinZ <= b.MaxZ && box.MaxZ >= b.MinZ;
                }
            }

            RoadSubmission? Shift(int i)
            {
                RoadSubmission s = pieces[i];
                const double cap = StreetScores.MaximumEndMove;
                var nearby = Nearby(s, cap).Prepend(s).ToArray();
                if (nearby.Skip(1).Any(p => Protect(s, p) && Clearance.Touch(s, p))) return null;
                var old = new HashSet<int>(NewOverlaps().Where(o => Conflicts(o, nearby)).Select(o => o.B));
                double length = StreetScores.Distance(s.Start, s.End);
                if (length <= 0) return null;
                foreach (double move in new[] { -cap / 2, cap / 2, -cap, cap })
                {
                    // Moving both handles by the same amount moves the curve most at its midpoint, by three quarters.
                    double handleMove = move / 0.75;
                    double dx = (s.End.Z - s.Start.Z) * handleMove / length, dz = (s.Start.X - s.End.X) * handleMove / length;
                    RoadPoint Offset(RoadPoint p) => new RoadPoint(p.X + dx, p.Z + dz);
                    RoadSubmission candidate = ShapeRepair.Reshaped(s, Offset(s.Control1), Offset(s.Control2));
                    double candidateLength = RoadsFinish.LengthOf(candidate), rise = Math.Abs(s.EndHeightMetres - s.StartHeightMetres);
                    if (candidateLength + RoadsRetry.LengthToleranceMetres < s.MinimumLengthMetres
                        || rise / candidateLength > Math.Max(Bridges.GameSteepestGrade, rise / RoadsFinish.LengthOf(s))
                        || RoadCurveFit.MinimumRadius(candidate.Start, candidate.Control1, candidate.Control2, candidate.End) < Width(candidate) / 2
                        || (water != null && GroundJunctionRepair.EntersWater(s, candidate, water))) continue;
                    nearby[0] = candidate;
                    if (NewOverlaps().Any(o => Conflicts(o, nearby) && (Protect(candidate, nearby[o.B]) || !old.Contains(o.B)))) continue;
                    if (repairWater?.KeepsFreeboard(s, candidate) == false) continue;
                    RoadsFinish.AddRetryParts(candidate, "motorway-clearance:" + i, s.RetryParts.FirstOrDefault()?.MinimumLengthMetres ?? s.MinimumLengthMetres, ground);
                    return candidate;
                }
                return null;

                List<Clearance.Overlap> NewOverlaps() => Clearance.Overlaps(nearby, Width, ground, anchor: n => n == 0);
            }
        }
    }
}
