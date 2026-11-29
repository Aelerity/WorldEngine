using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    /// <summary>Repairs a refused-looking ground junction while keeping the roads' mapped corridors.</summary>
    internal static class PlannedRoadJoins
    {
        private const double SlideLimit = 155d;
        private const double ConnectorLimit = 110d;
        private const double MaxMove = PreviewShapeRepair.MaximumMoveMetres;
        private const double PrefixLimit = MaxMove - 0.6d; // Samples are at most 1 m apart; leave room between them.
        private static readonly double[] JoinAngles = { 15, 22.5, 30, 37.5, 45, 55, 65, 75 };
        private static readonly (double AtJoin, double AtFar)[] Handles = { (0.33, 0.33), (0.23, 0.33), (0.42, 0.33), (0.33, 0.23), (0.33, 0.43) };

        internal static void Run(RoadsPlan plan, RoadCatalogue catalogue, IReadOnlyDictionary<string, string> highways,
            Func<RoadSubmission, bool> keep, Func<double, double, double>? ground, RoadRepairWater? water, List<ReportEntry> report)
        {
            var dataset = plan.SourceDataset;
            var map = plan.SourceContext;
            if (dataset == null || map == null) return;
            var ways = dataset.Ways.ToLookup(RoadsLayer.SourceId, StringComparer.Ordinal);
            var routes = new Dictionary<string, RoadPoint[]>(StringComparer.Ordinal);
            RoadPoint[] Mapped(RoadSubmission s)
            {
                if (routes.TryGetValue(s.SourceId, out RoadPoint[]? route)) return route;
                var way = ways[s.SourceId].FirstOrDefault();
                return routes[s.SourceId] = way == null ? Array.Empty<RoadPoint>() : way.OrderedNodeIds.Select(id =>
                {
                    var p = map.RealToCS2(dataset.GetNode(id).Coordinate);
                    return new RoadPoint(p.X, p.Z);
                }).ToArray();
            }
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            int Rank(RoadSubmission s) => highways.TryGetValue(s.SourceId, out string? tag) ? RoadsRetry.YieldRank(tag) : int.MaxValue;
            bool Ground(RoadSubmission s) => RoadWaterClearance.OnGround(s) && !plan.SourceLevels.ContainsKey(s.SourceId);
            bool Usable(RoadSubmission s) => Ground(s) && s.StartEndpoint != s.EndEndpoint && !keep(s) && s.UnmappedCrossing == null
                && s.TramTracks == RoadTramTracks.None && !s.StartEndpoint.StartsWith("map-edge:", StringComparison.Ordinal)
                && !s.EndEndpoint.StartsWith("map-edge:", StringComparison.Ordinal) && Rank(s) != int.MaxValue && types.ContainsKey(s.PrefabId);
            var deck = NetworkCorridors.Curves("grade-separated road outlines", plan.Submissions.Where(s => !Ground(s))
                .Select(s => (s.Start, s.Control1, s.Control2, s.End, (types.TryGetValue(s.PrefabId, out RoadType? t) ? t.WidthMeters : 16d) + 4d)));
            var byNode = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions) Add(s);
            var nets = GameShape.Nets(catalogue);
            var changed = new HashSet<RoadSubmission>();
            var removed = new HashSet<RoadSubmission>();
            var slots = new Dictionary<RoadSubmission, List<RoadSubmission>>();
            int newPieceCount = 0;
            var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            int serial = 0;

            foreach (string oldNode in byNode.Keys.ToArray())
            {
                List<RoadSubmission> arms = byNode[oldNode];
                if (arms.Count < 3 || arms.Any(s => !Usable(s) || changed.Contains(s))) continue;
                (RoadSubmission A, RoadSubmission B) pair = default;
                double best = Math.Cos(35d * Math.PI / 180d);
                for (int i = 0; i < arms.Count; i++)
                    for (int j = i + 1; j < arms.Count; j++)
                    {
                        RoadSubmission a = arms[i], b = arms[j];
                        if (a.SourceId == b.SourceId) continue;
                        double d = Dot(Away(a, oldNode), Away(b, oldNode));
                        if (d > best) { best = d; pair = (a, b); }
                    }
                if (pair.A == null || pair.B == null || !plan.ShareSourceNode(pair.A, pair.B)) continue;
                var original = Neighbourhood(new[] { pair.A, pair.B });
                var folded = GameShape.Predict(original, nets, null, ground);
                RoadPoint oldPoint = AtEnd(pair.A, oldNode);
                if (deck.Contains(oldPoint.X, oldPoint.Z)) continue;
                bool adjacentFold = folded.Any(f => (f.Piece == pair.A || f.Piece == pair.B)
                    && (f.Node == oldNode || f.Part == GameShape.Part.Edge && Distance(oldPoint, new RoadPoint(f.X, f.Z)) <= 60d));
                if (!adjacentFold && !GameShape.JoinOverlaps(original, nets, new[] { pair.A }, new[] { pair.B }, ground)) continue;
                string id = "join-repair:" + serial.ToString(CultureInfo.InvariantCulture);
                if (Rank(pair.A) < Rank(pair.B) || Rank(pair.A) == Rank(pair.B) && RoadsFinish.LengthOf(pair.A) > RoadsFinish.LengthOf(pair.B))
                    pair = (pair.B, pair.A);
                var aTrack = TrackFrom(pair.A, oldNode);
                var bTrack = TrackFrom(pair.B, oldNode);
                double separation = (nets(pair.A).Width + nets(pair.B).Width) / 2d;
                if (Rank(pair.A) > Rank(pair.B) || Rank(pair.A) == 1 && Rank(pair.B) == 1)
                    if (Late(pair.A, aTrack, pair.B, bTrack, separation, id)) { serial++; continue; }
                if (Rank(pair.A) == Rank(pair.B) && Rank(pair.A) != 0 && arms.Count == 3
                    && Shared(pair.A, aTrack, pair.B, bTrack, separation, id)) serial++;
            }
            if (serial == 0) return;
            plan.Submissions = plan.Submissions.SelectMany(s => slots.TryGetValue(s, out var replacement)
                ? replacement : removed.Contains(s) ? Enumerable.Empty<RoadSubmission>() : new[] { s }).ToArray();
            for (int i = 0; i < report.Count; i++)
                if (notes.TryGetValue(report[i].Feature, out var reasons) && report[i].Outcome != Outcome.Skipped)
                {
                    ReportEntry e = report[i];
                    string reason = string.Join("; ", reasons);
                    report[i] = new ReportEntry(Outcome.Approximated, e.Feature, e.Reason.Length == 0 ? reason : e.Reason + "; " + reason, e.Count);
                }

            bool Late(RoadSubmission lower, Course branch, RoadSubmission through, Course carrier, double separation, string id)
            {
                if (Rank(lower) == 0 || Rank(through) == 0 && Rank(lower) != 1 || !Carries(lower, branch.Forward, through, carrier.Forward)) return false;
                RoadPoint[] raw = Mapped(lower);
                if (raw.Length < 2) return false;
                string junction = id + ":join";
                var clear = branch.Samples.TakeWhile(q => !deck.Contains(q.Point.X, q.Point.Z)).Where(q => q.Along > 3d && carrier.Nearest(q.Point) is var near
                    && near.Distance >= separation && near.Along < carrier.Length - 0.25d).ToArray();
                if (clear.Length == 0) return false;
                double firstSeparation = carrier.Nearest(clear[0].Point).Along;
                for (double slide = Math.Min(SlideLimit, firstSeparation); slide >= 3d; slide -= 2d)
                {
                    Spot on = carrier.At(slide);
                    double slideMetres = carrier.LengthTo(on);
                    if (slideMetres > SlideLimit || on.T < 0.01 || on.T > 0.99 || !plan.ShareSourceNode(lower, on.Piece)) continue;
                    var before = Slice(on.Piece, 0d, on.T, on.Piece.StartEndpoint, junction);
                    var after = Slice(on.Piece, on.T, 1d, junction, on.Piece.EndEndpoint);
                    if (!LongEnough(before) || !LongEnough(after)) continue;
                    var cutAt = branch.Nearest(on.Point);
                        if (cutAt.Distance > MaxMove || !PrefixFits(branch, cutAt.Along, carrier, raw)) continue;
                    foreach (Spot q in clear.Where(k => k.Along <= clear[0].Along + 65d || k.Along >= branch.Length - 0.01).Where((_, i) => i % 2 == 0))
                    {
                        if (q.Along <= cutAt.Along || carrier.Nearest(q.Point).Along <= slide || Distance(on.Point, q.Point) > ConnectorLimit) continue;
                        if (Tail(branch, q, id + ":tail") is not { } tail || !ClearOfDeck(branch, q.Along)) continue;
                        RoadPoint tangent = Directed(on), chord = Minus(q.Point, on.Point);
                        double signed = Angle(tangent, chord);
                        if (Math.Abs(signed) >= Math.PI / 2 || Math.Abs(signed) < 1e-4) continue;
                        foreach (double degrees in JoinAngles.Append(Math.Abs(signed) * 180d / Math.PI).OrderBy(a => Math.Abs(Math.Abs(signed) - a * Math.PI / 180d)))
                            foreach (var handles in Handles)
                            {
                                RoadSubmission connector = Link(lower, branch.Forward, junction, tail.Node, on.Point, q.Point,
                                    Rotate(tangent, Math.Sign(signed) * degrees * Math.PI / 180d), Directed(q), handles);
                                if (!Fits(connector, lower, raw) || !Separates(connector, branch.Forward, carrier, separation)
                                    || !Covered(branch, cutAt.Along, q.Along, connector, carrier)) continue;
                                var drop = tail.Remove.Append(on.Piece).ToArray();
                                var add = new[] { before, after, connector }.Concat(tail.Keep).ToArray();
                                if (!Accept(drop, add, new[] { connector }, new[] { before, after })) continue;
                                string direction = branch.Forward ? "leaves" : "joins";
                                string timing = branch.Forward ? "later" : "earlier";
                                string name = through.Name.Length == 0 ? through.SourceId : through.Name;
                                Note(lower, FormattableString.Invariant($"{direction} {name} {slideMetres:0} m {timing} than mapped so the two roads do not overlap ({lower.SourceId})"));
                                return true;
                            }
                    }
                }
                return false;
            }

            bool Shared(RoadSubmission a, Course ca, RoadSubmission b, Course cb, double separation, string id)
            {
                RoadPoint[] ma = Mapped(a), mb = Mapped(b);
                if (ma.Length < 2 || mb.Length < 2 || separation >= 2 * MaxMove) return false;
                RoadType ta = types[a.PrefabId], tb = types[b.PrefabId];
                if (ta.Highway != tb.Highway || !ta.ForwardLanes.HasValue || !ta.BackwardLanes.HasValue
                    || !tb.ForwardLanes.HasValue || !tb.BackwardLanes.HasValue) return false;
                int away = (ca.Forward ? ta.ForwardLanes.Value : ta.BackwardLanes.Value) + (cb.Forward ? tb.ForwardLanes.Value : tb.BackwardLanes.Value);
                int towards = ta.ForwardLanes.Value + ta.BackwardLanes.Value + tb.ForwardLanes.Value + tb.BackwardLanes.Value - away;
                bool stemForward = away >= towards;
                RoadType[] stems = types.Values.Where(t => t.BuildsOnGround && !t.UpgradeOnly && !t.HasBuiltInTram && t.Highway == ta.Highway
                    && t.ForwardLanes >= Math.Max(away, towards) && t.BackwardLanes >= Math.Min(away, towards)
                    && t.OneWay == (away == 0 || towards == 0) && t.WidthMeters >= Math.Max(ta.WidthMeters, tb.WidthMeters))
                    .OrderBy(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal).ToArray();
                if (stems.Length == 0) return false;
                RoadType? vanilla = stems.FirstOrDefault(t => !t.IsRoadBuilder);
                string junction = id + ":join";
                foreach (Spot sa in ca.Samples.Where(s => s.Along >= 5d && s.Along <= SlideLimit))
                {
                    var near = cb.Nearest(sa.Point);
                    if (near.Distance < separation || near.Distance > 2 * MaxMove || near.Along >= cb.Length - 0.25 || near.Along > SlideLimit) continue;
                    Spot sb = cb.At(near.Along);
                    if (ca.LengthTo(sa) > SlideLimit || cb.LengthTo(sb) > SlideLimit) continue;
                    RoadPoint join = Mid(sa.Point, sb.Point), split = Unit(Mid(Directed(sa), Directed(sb)));
                    RoadPoint start = ca.Samples[0].Point;
                    foreach (RoadType type in stems)
                    {
                        if (type.IsRoadBuilder && vanilla == null) continue;
                        RoadSubmission stem = Link(a, stemForward, ca.Start, junction, start, join,
                            Unit(Mid(Directed(ca.Samples[0]), Directed(cb.Samples[0]))), split, (0.33, 0.33), type.PrefabId, id + ":stem");
                        if (type.IsRoadBuilder) stem.SharedStemVanillaPrefab = vanilla!.PrefabId;
                        if (!Fits(stem, a, ma, SlideLimit) || !Inside(stem, mb) || water?.KeepsFreeboard(b, stem) == false
                            || !StemCovers(ca, sa.Along, stem) || !StemCovers(cb, sb.Along, stem)) continue;
                        foreach (double leave in new[] { 12d, 18d, 24d, 32d, 40d, 50d, 60d })
                        {
                            Spot qa = ca.At(Math.Min(ca.Length, sa.Along + leave)), qb = cb.At(Math.Min(cb.Length, sb.Along + leave));
                            if (Tail(ca, qa, id + ":a") is not { } endA || Tail(cb, qb, id + ":b") is not { } endB
                                || endA.Node == endB.Node || endA.Remove.Intersect(endB.Remove).Any()
                                || !ClearOfDeck(ca, qa.Along) || !ClearOfDeck(cb, qb.Along)) continue;
                            double signA = Math.Sign(Angle(split, Minus(qa.Point, join))), signB = Math.Sign(Angle(split, Minus(qb.Point, join)));
                            if (signA * signB >= 0) continue;
                            foreach (double degrees in new[] { 25d, 35d, 45d, 55d })
                            {
                                double rad = degrees * Math.PI / 180d;
                                var left = Link(a, ca.Forward, junction, endA.Node, join, qa.Point, Rotate(split, signA * rad), Directed(qa), (0.32, 0.32));
                                var right = Link(b, cb.Forward, junction, endB.Node, join, qb.Point, Rotate(split, signB * rad), Directed(qb), (0.32, 0.32));
                                if (!Fits(left, a, ma) || !Fits(right, b, mb)) continue;
                                var drop = endA.Remove.Concat(endB.Remove).ToArray();
                                var add = new[] { stem, left, right }.Concat(endA.Keep).Concat(endB.Keep).ToArray();
                                if (!Accept(drop, add, new[] { left, right }, new[] { stem, left, right })) continue;
                                double length = RoadsFinish.LengthOf(stem);
                                Note(a, FormattableString.Invariant($"shares a {length:0} m stem with {Name(b)} before the roads split so they do not overlap ({a.SourceId} and {b.SourceId})"));
                                Note(b, FormattableString.Invariant($"shares a {length:0} m stem with {Name(a)} before the roads split so they do not overlap ({a.SourceId} and {b.SourceId})"));
                                return true;
                            }
                        }
                    }
                }
                return false;
            }

            bool Accept(RoadSubmission[] drop, RoadSubmission[] add, RoadSubmission[] links, RoadSubmission[] rivals)
            {
                if (drop.Any(s => changed.Contains(s) || new[] { s.StartEndpoint, s.EndEndpoint }.Any(n => byNode[n].Any(b => !Ground(b))))) return false;
                var original = Neighbourhood(drop);
                var context = original.Where(s => !drop.Contains(s)).Concat(add).ToArray();
                var previous = new HashSet<(RoadSubmission, GameShape.Part)>(GameShape.Predict(original, nets, null, ground).Select(f => (f.Piece, f.Part)));
                if (GameShape.Predict(context, nets, null, ground).Any(f => !previous.Contains((f.Piece, f.Part)))) return false;
                if (GameShape.JoinOverlaps(context, nets, links, rivals, ground)) return false;
                foreach (RoadSubmission s in drop)
                {
                    removed.Add(s);
                    byNode[s.StartEndpoint].Remove(s); byNode[s.EndEndpoint].Remove(s);
                }
                foreach (RoadSubmission s in add)
                {
                    s.MinimumLengthMetres = Minimum(s);
                    RoadsFinish.AddRetryParts(s, "join-repair:" + (newPieceCount++).ToString(CultureInfo.InvariantCulture), s.MinimumLengthMetres, ground);
                    RoadSubmission slot = drop.FirstOrDefault(o => o.SourceId == s.SourceId && o.PieceId == s.PieceId)
                        ?? drop.First(o => o.SourceId == s.SourceId);
                    if (!slots.TryGetValue(slot, out var replacement)) slots.Add(slot, replacement = new List<RoadSubmission>());
                    replacement.Add(s);
                    Add(s); changed.Add(s);
                }
                return true;
            }

            RoadSubmission[] Neighbourhood(IEnumerable<RoadSubmission> core)
            {
                var neighbours = new HashSet<RoadSubmission>(core);
                for (int i = 0; i < 2; i++)
                    foreach (RoadSubmission s in neighbours.ToArray())
                    { neighbours.UnionWith(byNode[s.StartEndpoint]); neighbours.UnionWith(byNode[s.EndEndpoint]); }
                return neighbours.ToArray();
            }

            bool Fits(RoadSubmission s, RoadSubmission old, RoadPoint[] raw, double max = ConnectorLimit)
            {
                double length = RoadsFinish.LengthOf(s);
                if (length > max || !LongEnough(s) || RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End) < types[s.PrefabId].WidthMeters / 2d
                    || !Inside(s, raw)) return false;
                int steps = Math.Max(2, (int)Math.Ceiling(length / 2d));
                RoadPoint prior = s.Start;
                double previous = ground?.Invoke(s.Start.X, s.Start.Z) ?? 0d;
                double grade = types[s.PrefabId].MaxSlope ?? Bridges.GameSteepestGrade;
                for (int i = 0; i <= steps; i++)
                {
                    RoadPoint p = RoadsFinish.PointAt(s, i / (double)steps);
                    double h = ground?.Invoke(p.X, p.Z) ?? 0d;
                    if (deck.Contains(p.X, p.Z) || Math.Abs(h - previous) > grade * Distance(prior, p) + 0.03) return false;
                    prior = p; previous = h;
                }
                return water?.KeepsFreeboard(old, s) != false;
            }

            bool ClearOfDeck(Course path, double length) => Walk(length, d =>
            {
                RoadPoint p = path.At(d).Point;
                return !deck.Contains(p.X, p.Z);
            });

            bool Carries(RoadSubmission a, bool forward, RoadSubmission b, bool carrierForward) => !types[b.PrefabId].OneWay
                || types[a.PrefabId].OneWay && forward == carrierForward;
            bool LongEnough(RoadSubmission s) => RoadsFinish.LengthOf(s) >= Minimum(s);
            double Minimum(RoadSubmission s) => RoadsCleanup.ConnectedMinimumMeters(types[s.PrefabId]);
            void Add(RoadSubmission s)
            {
                foreach (string n in new[] { s.StartEndpoint, s.EndEndpoint }.Distinct())
                {
                    if (!byNode.TryGetValue(n, out var arms)) byNode.Add(n, arms = new List<RoadSubmission>());
                    arms.Add(s);
                }
            }
            void Note(RoadSubmission s, string note)
            {
                if (!notes.TryGetValue(s.Feature, out var reasons)) notes.Add(s.Feature, reasons = new List<string>());
                reasons.Add(note);
            }

            Course TrackFrom(RoadSubmission start, string node)
            {
                var links = new List<(RoadSubmission Piece, bool Forward)>();
                RoadSubmission current = start;
                string from = node;
                double length = 0;
                while (links.Count < 7 && length < SlideLimit + ConnectorLimit)
                {
                    bool forward = current.StartEndpoint == from;
                    links.Add((current, forward)); length += RoadsFinish.LengthOf(current);
                    string far = forward ? current.EndEndpoint : current.StartEndpoint;
                    var arms = byNode[far];
                    if (arms.Count != 2 || arms.Any(s => !Usable(s))) break;
                    RoadSubmission[] next = arms.Where(s => s != current && !changed.Contains(s) && s.SourceId == start.SourceId
                        && s.PrefabId == start.PrefabId && (!types[s.PrefabId].OneWay || (s.StartEndpoint == far) == forward)
                        && Dot(Away(current, far), Away(s, far)) < -0.8 && !links.Any(l => l.Piece == s)).ToArray();
                    if (next.Length != 1) break;
                    current = next[0]; from = far;
                }
                return new Course(node, links);
            }

            (string Node, RoadSubmission[] Remove, RoadSubmission[] Keep)? Tail(Course path, Spot at, string node)
            {
                RoadSubmission[] drop = path.Links.Take(at.Index + 1).Select(l => l.Piece).ToArray();
                double remaining = at.Forward ? 1d - at.T : at.T;
                string far = at.Forward ? at.Piece.EndEndpoint : at.Piece.StartEndpoint;
                if (remaining <= 1e-9) return (far, drop, Array.Empty<RoadSubmission>());
                RoadSubmission part = at.Forward ? Slice(at.Piece, at.T, 1, node, far) : Slice(at.Piece, 0, at.T, far, node);
                return LongEnough(part) ? (node, drop, new[] { part }) : ((string, RoadSubmission[], RoadSubmission[])?)null;
            }
        }

        private static bool Inside(RoadSubmission s, RoadPoint[] raw) =>
            PreviewShapeRepair.WithinMappedCourse(new RoadCurveFit.Cubic(s.Start, s.Control1, s.Control2, s.End), raw);
        private static bool PrefixFits(Course branch, double stop, Course through, RoadPoint[] raw)
        {
            // Walk the original mapped line between its projections of the old node and abandoned end.
            var original = new Line(raw);
            double from = original.Nearest(branch.Samples[0].Point).Along, to = original.Nearest(branch.At(stop).Point).Along;
            return Walk(Math.Abs(to - from), d => through.Nearest(original.At(from + Math.Sign(to - from) * d)).Distance <= PrefixLimit)
                && Walk(stop, d => through.Nearest(branch.At(d).Point).Distance <= PrefixLimit);
        }
        private static bool Covered(Course path, double start, double end, RoadSubmission link, Course carrier) =>
            Walk(end - start, d => { RoadPoint p = path.At(start + d).Point; return carrier.Nearest(p).Distance <= PrefixLimit
                || ErrorBlame.DistanceToPiece(link, p.X, p.Z) <= PrefixLimit; });
        private static bool StemCovers(Course path, double stop, RoadSubmission stem) =>
            Walk(stop, d => { RoadPoint p = path.At(d).Point; return ErrorBlame.DistanceToPiece(stem, p.X, p.Z) <= PrefixLimit; });
        private static bool Walk(double distance, Func<double, bool> test)
        {
            int intervals = Math.Max(1, (int)Math.Ceiling(distance));
            for (int i = 0; i <= intervals; i++) if (!test(distance * i / intervals)) return false;
            return true;
        }
        private static bool Separates(RoadSubmission link, bool forward, Course carrier, double separation)
        {
            bool clear = false;
            for (int i = 1; i <= 24; i++)
            {
                RoadPoint p = RoadsFinish.PointAt(link, forward ? i / 24d : 1 - i / 24d);
                if (carrier.Nearest(p).Distance >= separation - 0.05d) clear = true;
                else if (clear) return false;
            }
            return clear;
        }
        private static RoadSubmission Slice(RoadSubmission s, double from, double to, string a, string b)
        {
            RoadSubmission part = RoadsFinish.Segment(s, from, to, a, b);
            part.TramTracks = s.TramTracks;
            return part;
        }
        private static RoadSubmission Link(RoadSubmission s, bool forward, string a, string b, RoadPoint p, RoadPoint q,
            RoadPoint inDirection, RoadPoint outDirection, (double AtJoin, double AtFar) handles, string? type = null, string? pieceId = null)
        {
            double length = Distance(p, q);
            RoadPoint h1 = Plus(p, Times(inDirection, length * handles.AtJoin)), h2 = Minus(q, Times(outDirection, length * handles.AtFar));
            return forward ? new RoadSubmission(s.Feature, s.SourceId, pieceId ?? s.PieceId, type ?? s.PrefabId, a, b, p, h1, h2, q, s.Name)
                : new RoadSubmission(s.Feature, s.SourceId, pieceId ?? s.PieceId, type ?? s.PrefabId, b, a, q, h2, h1, p, s.Name);
        }
        private static string Name(RoadSubmission s) => s.Name.Length == 0 ? s.SourceId : s.Name;
        private static RoadPoint AtEnd(RoadSubmission s, string node) => s.StartEndpoint == node ? s.Start : s.End;
        private static RoadPoint Away(RoadSubmission s, string node) => s.StartEndpoint == node
            ? Unit(Minus(s.Control1, s.Start)) : Unit(Minus(s.Control2, s.End));
        private static RoadPoint Directed(Spot at)
        {
            RoadPoint a = RoadsFinish.PointAt(at.Piece, Math.Max(0, at.T - 0.001)), b = RoadsFinish.PointAt(at.Piece, Math.Min(1, at.T + 0.001));
            return Unit(at.Forward ? Minus(b, a) : Minus(a, b));
        }
        private static RoadPoint Unit(RoadPoint p) => Times(p, 1 / Math.Max(0.0001, Math.Sqrt(Dot(p, p))));
        private static RoadPoint Plus(RoadPoint a, RoadPoint b) => new RoadPoint(a.X + b.X, a.Z + b.Z);
        private static RoadPoint Minus(RoadPoint a, RoadPoint b) => new RoadPoint(a.X - b.X, a.Z - b.Z);
        private static RoadPoint Times(RoadPoint a, double b) => new RoadPoint(a.X * b, a.Z * b);
        private static RoadPoint Mid(RoadPoint a, RoadPoint b) => Times(Plus(a, b), 0.5d);
        private static double Distance(RoadPoint a, RoadPoint b) => StreetScores.Distance(a, b);
        private static double Dot(RoadPoint a, RoadPoint b) => a.X * b.X + a.Z * b.Z;
        private static double Angle(RoadPoint a, RoadPoint b) => Math.Atan2(a.X * b.Z - a.Z * b.X, Dot(a, b));
        private static RoadPoint Rotate(RoadPoint p, double a) => new RoadPoint(p.X * Math.Cos(a) - p.Z * Math.Sin(a), p.X * Math.Sin(a) + p.Z * Math.Cos(a));

        private readonly struct Spot
        {
            public Spot(RoadSubmission piece, bool forward, int index, double t, double along)
            { Piece = piece; Forward = forward; Index = index; T = t; Along = along; Point = RoadsFinish.PointAt(piece, t); }
            public readonly RoadSubmission Piece;
            public readonly bool Forward;
            public readonly int Index;
            public readonly double T, Along;
            public readonly RoadPoint Point;
        }

        private sealed class Course
        {
            private readonly Line _line;
            public Course(string start, List<(RoadSubmission Piece, bool Forward)> links)
            {
                Start = start; Links = links;
                var samples = new List<Spot>();
                double along = 0;
                for (int k = 0; k < links.Count; k++)
                {
                    var (piece, forward) = links[k];
                    int n = Math.Max(8, (int)Math.Ceiling(RoadsFinish.LengthOf(piece) / 1.5d));
                    for (int i = k == 0 ? 0 : 1; i <= n; i++)
                    {
                        double t = forward ? i / (double)n : 1 - i / (double)n;
                        RoadPoint p = RoadsFinish.PointAt(piece, t);
                        if (samples.Count != 0) along += Distance(samples[samples.Count - 1].Point, p);
                        samples.Add(new Spot(piece, forward, k, t, along));
                    }
                }
                Samples = samples.ToArray(); _line = new Line(Samples.Select(s => s.Point).ToArray());
            }
            public readonly string Start;
            public bool Forward => Links[0].Forward;
            public readonly List<(RoadSubmission Piece, bool Forward)> Links;
            public readonly Spot[] Samples;
            public double Length => _line.Length;
            public (double Distance, double Along) Nearest(RoadPoint p) => _line.Nearest(p);
            public double LengthTo(Spot at) => Links.Take(at.Index).Sum(l => RoadsFinish.LengthOf(l.Piece))
                + (at.Forward ? RoadsFinish.Length(at.Piece, 0, at.T) : RoadsFinish.Length(at.Piece, at.T, 1));
            public Spot At(double distance)
            {
                (int i, double u) = _line.Locate(distance);
                Spot a = Samples[i - 1], b = Samples[i];
                double begin = a.Index == b.Index ? a.T : b.Forward ? 0 : 1;
                return new Spot(b.Piece, b.Forward, b.Index, begin + (b.T - begin) * u, distance);
            }
        }

        private sealed class Line
        {
            private readonly RoadPoint[] _points;
            private readonly double[] _along;
            public Line(RoadPoint[] points)
            {
                _points = points; _along = new double[points.Length];
                for (int i = 1; i < points.Length; i++) _along[i] = _along[i - 1] + Distance(points[i - 1], points[i]);
            }
            public double Length => _along[_along.Length - 1];
            public (int Index, double Fraction) Locate(double dist)
            {
                int found = Array.BinarySearch(_along, Math.Min(Length, Math.Max(0, dist)));
                int i = Math.Max(1, found < 0 ? ~found : found);
                return (i, Math.Min(1d, Math.Max(0d, (dist - _along[i - 1]) / Math.Max(1e-9, _along[i] - _along[i - 1]))));
            }
            public RoadPoint At(double dist)
            {
                (int i, double f) = Locate(dist);
                return Plus(_points[i - 1], Times(Minus(_points[i], _points[i - 1]), f));
            }
            public (double Distance, double Along) Nearest(RoadPoint p)
            {
                double best = double.PositiveInfinity, where = 0;
                for (int i = 1; i < _points.Length; i++)
                {
                    RoadPoint a = _points[i - 1], d = Minus(_points[i], a), v = Minus(p, a);
                    double f = Math.Min(1, Math.Max(0, Dot(v, d) / Math.Max(1e-9, Dot(d, d))));
                    RoadPoint offset = Minus(v, Times(d, f));
                    double squared = Dot(offset, offset);
                    if (squared < best) { best = squared; where = _along[i - 1] + f * (_along[i] - _along[i - 1]); }
                }
                return (Math.Sqrt(best), where);
            }
        }
    }
}
