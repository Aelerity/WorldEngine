using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;
using Cubic = WorldEngine.Core.Import.RoadCurveFit.Cubic;

namespace WorldEngine.Core.Import
{
    /// <summary>Estimates the topology changes before GameShape builds road outlines.</summary>
    internal static class CourseConnections
    {
        private const int Steps = 12;
        private const double CellSize = 64;

        internal sealed class Result
        {
            public Result(IReadOnlyList<RoadSubmission> pieces) { Pieces = pieces; }
            public IReadOnlyList<RoadSubmission> Pieces { get; set; }
            public int MovedEnds { get; set; }
            public int ExtraCuts { get; set; }
            public int CourseCuts { get; set; }
            public List<(RoadSubmission Piece, RoadPoint At)> TerrainCuts { get; } = new List<(RoadSubmission, RoadPoint)>();
            public List<(RoadSubmission Piece, RoadPoint At)> TurnCuts { get; } = new List<(RoadSubmission, RoadPoint)>();
            public List<(RoadSubmission Piece, RoadPoint At)> LengthCuts { get; } = new List<(RoadSubmission, RoadPoint)>();
            public Dictionary<RoadSubmission, RoadSubmission> SourceOf { get; } = new Dictionary<RoadSubmission, RoadSubmission>();
            public int SameBatchContacts { get; set; }
        }

        private sealed class Course
        {
            public Course(RoadSubmission piece, int batch, RoadType? type, double width)
            {
                Piece = piece;
                Batch = batch;
                Curve = new Cubic(piece.Start, piece.Control1, piece.Control2, piece.End);
                Line = Enumerable.Range(0, Steps + 1).Select(i => RoadCurveFit.Evaluate(Curve, (double)i / Steps)).ToArray();
                Radius = width / 2;
                Length = RoadsFinish.LengthOf(piece);
                Range = (piece.Level > 0 ? type?.ElevatedHeight : type?.GroundHeight) ?? new HeightRange(-1.75, 5);
                RequiresElevation = type?.BuildsOnGround == false;
            }

            public RoadSubmission Piece { get; }
            public int Batch { get; }
            public Cubic Curve { get; }
            public RoadPoint[] Line { get; }
            public double Radius { get; }
            public double Length { get; }
            public HeightRange Range { get; }
            public bool RequiresElevation { get; }
            public SortedDictionary<double, Joint> Cuts { get; } = new SortedDictionary<double, Joint>();
            public string EndId(double t) => t == 0 ? Piece.StartEndpoint : Piece.EndEndpoint;
        }

        private sealed class Joint
        {
            public Joint(string id, RoadPoint point) { Id = id; Point = point; }
            public string Id { get; }
            public RoadPoint Point { get; }
        }

        private sealed class Contact
        {
            public Contact(Course other, double from, double to, double distance)
            { Other = other; From = from; To = to; Distance = distance; }
            public Course Other { get; }
            public double From { get; }
            public double To { get; }
            public double Distance { get; }
        }

        public static Result Predict(IReadOnlyList<RoadSubmission> pieces, RoadCatalogue catalogue,
            Func<double, double, double>? ground, bool allowOverlapConnections)
        {
            var result = new Result(pieces);
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            int size = SubmissionBatches.Size(cullPatchActive: true);
            var batches = SubmissionBatches.Plan(pieces.Where(p => p.Level == 0), size).ToList();
            foreach (int sign in new[] { 1, -1 })
                foreach (var group in SubmissionBatches.GradedGroups(pieces.Where(p => Math.Sign(p.Level) == sign)))
                    for (int i = 0; i < group.Count; i += size) batches.Add(group.GetRange(i, Math.Min(size, group.Count - i)));
            var courses = batches.SelectMany((batch, i) => batch.Select(p =>
                new Course(p, i, types.TryGetValue(p.PrefabId, out RoadType? t) ? t : null, t?.WidthMeters ?? 8))).ToArray();
            var seenEnds = new Dictionary<string, Joint>(StringComparer.Ordinal);
            var grid = new Dictionary<(int X, int Z), List<Course>>();
            int nextJoint = 0;
            foreach (var batch in courses.GroupBy(c => c.Batch))
            {
                var positions = new Dictionary<(float X, float Y, float Z), Joint>();
                var newEnds = new Dictionary<string, Joint>(StringComparer.Ordinal);
                foreach (Course current in batch)
                {
                    SetEnd(0, current.Piece.Start);
                    SetEnd(1, current.Piece.End);
                    if (!allowOverlapConnections) continue;
                    foreach (Contact contact in Cells(current).Where(grid.ContainsKey).SelectMany(key => grid[key]).Distinct()
                        .Where(other => !SharesEnd(current, other)).SelectMany(other => Contacts(current, other))
                        .OrderBy(c => c.Distance))
                    {
                        Course other = contact.Other;
                        if (other.Batch == current.Batch) { result.SameBatchContacts++; continue; }
                        if (IsEnd(contact.From) && (seenEnds.ContainsKey(current.EndId(contact.From))
                            || current.Cuts[contact.From].Id != current.EndId(contact.From))) continue;
                        if (!IsEnd(contact.From) && NearbyCut(current, contact.From) != null) continue;
                        Joint? target = NearbyCut(other, contact.To);
                        if (target == null)
                        {
                            target = new Joint("predicted junction:" + nextJoint++, RoadCurveFit.Evaluate(other.Curve, contact.To));
                            other.Cuts[contact.To] = target;
                            result.ExtraCuts++;
                        }
                        if (IsEnd(contact.From)) result.MovedEnds++;
                        else result.ExtraCuts++;
                        current.Cuts[contact.From] = target;
                    }

                    void SetEnd(double t, RoadPoint point)
                    {
                        string id = current.EndId(t);
                        if (!seenEnds.TryGetValue(id, out Joint? joint))
                        {
                            if (!allowOverlapConnections && newEnds.TryGetValue(id, out joint)) { current.Cuts[t] = joint; return; }
                            var key = ((float)point.X, (float)Height(current, t, point), (float)point.Z);
                            if (!positions.TryGetValue(key, out joint)) positions[key] = joint = new Joint(id, point);
                            else if (joint.Id != id) result.MovedEnds++;
                            newEnds[id] = joint;
                        }
                        current.Cuts[t] = joint;
                    }

                    // Earlier definitions of the same batch are counted but cannot enter the overlap search tree.
                    if (allowOverlapConnections)
                        foreach (var key in Cells(current))
                        {
                            if (!grid.TryGetValue(key, out var list)) grid[key] = list = new List<Course>();
                            list.Add(current);
                        }
                }
                foreach (Course c in batch)
                {
                    seenEnds[c.Piece.StartEndpoint] = c.Cuts[0];
                    seenEnds[c.Piece.EndEndpoint] = c.Cuts[1];
                }
            }
            foreach (Course c in courses)
            {
                if (!allowOverlapConnections && ground != null && !c.RequiresElevation && c.Length >= c.Radius * 4)
                {
                    // CheckHeightRange measures each side about every 4 m and removes short runs.
                    // Keep sustained changes of the side composition. Water depth and the game's
                    // height adjustment within the course are unavailable to this estimator.
                    int samples = Math.Max(2, (int)Math.Round(c.Length / 4));
                    int runStart = 0;
                    (int Left, int Right)? previous = null;
                    var runs = new List<(int Start, int End, (int Left, int Right) Type)>();
                    for (int i = 0; i < samples; i++)
                    {
                        double t = (i + 0.5) / samples;
                        RoadPoint point = RoadCurveFit.Evaluate(c.Curve, t);
                        RoadPoint tangent = Between(RoadCurveFit.Evaluate(c.Curve, t - 0.001), RoadCurveFit.Evaluate(c.Curve, t + 0.001));
                        double scale = c.Radius / Math.Max(1e-6, Math.Sqrt(Squared(tangent)));
                        double height = Height(c, t, point);
                        var type = (SideType(height - ground(point.X - tangent.Z * scale, point.Z + tangent.X * scale)),
                            SideType(height - ground(point.X + tangent.Z * scale, point.Z - tangent.X * scale)));
                        if (type == previous) continue;
                        if (previous.HasValue) runs.Add((runStart, i, previous.Value));
                        previous = type;
                        runStart = i;
                    }
                    runs.Add((runStart, samples, previous!.Value));
                    var sustained = runs.Where(r => (r.End - r.Start) * c.Length / samples >= 2 * c.Radius).ToArray();
                    for (int i = 1; i < sustained.Length; i++)
                    {
                        var before = sustained[i - 1].Type;
                        var after = sustained[i].Type;
                        // A change on just one side is sensitive to the in-game height adjustment.
                        if (before.Left == after.Left || before.Right == after.Right) continue;
                        AddCut((sustained[i - 1].End + sustained[i].Start) / (2d * samples), result.TerrainCuts);
                    }
                }
                double[] ends = c.Cuts.Keys.ToArray();
                for (int i = 1; i < ends.Length; i++)
                {
                    double start = ends[i - 1], end = ends[i];
                    double? turn = GameShape.CourseTurnCut(c.Curve, start, end);
                    if (turn is double t)
                    {
                        AddCut(t, result.TurnCuts);
                        CutByLength(start, t);
                        CutByLength(t, end);
                    }
                    else CutByLength(start, end);
                }

                void CutByLength(double start, double end)
                {
                    // Approximate the elevated composition from the centre grade over planned terrain.
                    bool elevated = c.RequiresElevation || (c.Piece.Level > 0 && Math.Max(Rise(start), Math.Max(Rise(end), Rise((start + end) / 2))) >= 8);
                    double limit = elevated ? 80 : RoadCurveFit.MaximumLengthMetres;
                    if (c.Length <= limit) return;
                    double length = RoadCurveFit.Length(RoadCurveFit.Slice(c.Curve, start, end));
                    int segments = (int)Math.Ceiling((length - 0.16) / limit);
                    if (segments <= 1) return;
                    // Use cumulative lengths along the cubic, since t need not be proportional to distance.
                    for (int part = 1; part < segments; part++)
                    {
                        double lo = start, hi = end, goal = length * part / segments;
                        for (int step = 0; step < 12; step++)
                        {
                            double at = (lo + hi) / 2;
                            if (RoadCurveFit.Length(RoadCurveFit.Slice(c.Curve, start, at)) < goal) lo = at;
                            else hi = at;
                        }
                        AddCut((lo + hi) / 2, result.LengthCuts);
                    }

                    double Rise(double t)
                    {
                        var p = RoadCurveFit.Evaluate(c.Curve, t);
                        return Height(c, t, p) - (ground?.Invoke(p.X, p.Z) ?? 0);
                    }
                }

                void AddCut(double t, List<(RoadSubmission, RoadPoint)> cuts)
                {
                    if (c.Cuts.ContainsKey(t)) return;
                    RoadPoint at = RoadCurveFit.Evaluate(c.Curve, t);
                    c.Cuts[t] = new Joint("predicted cut:" + nextJoint++, at);
                    cuts.Add((c.Piece, at));
                    result.CourseCuts++;
                }
            }
            if (result.MovedEnds != 0 || result.ExtraCuts != 0 || result.CourseCuts != 0)
                result.Pieces = courses.SelectMany(c => c.Cuts.Zip(c.Cuts.Skip(1), (a, b) =>
                {
                    RoadSubmission part = Slice(c, a, b);
                    if (part != c.Piece) result.SourceOf.Add(part, c.Piece);
                    return part;
                })).ToArray();
            return result;

            IEnumerable<Contact> Contacts(Course a, Course b)
            {
                // The game checks outline quads and endpoint caps. Use centreline crossings and
                // endpoint-to-curve distances as the available offline approximation of those shapes.
                double reach = a.Radius + b.Radius;
                var contact = new List<Contact>();
                NearEnd(a, 0, b, reverse: false);
                NearEnd(a, 1, b, reverse: false);
                NearEnd(b, 0, a, reverse: true);
                NearEnd(b, 1, a, reverse: true);
                for (int i = 0; i < Steps; i++)
                    for (int j = 0; j < Steps; j++)
                    {
                        RoadPoint u = Between(a.Line[i], a.Line[i + 1]);
                        RoadPoint v = Between(b.Line[j], b.Line[j + 1]);
                        RoadPoint delta = Between(a.Line[i], b.Line[j]);
                        double cross = Cross(u, v);
                        if (Math.Abs(cross) < 1e-8) continue;
                        double x = Cross(delta, v) / cross, y = Cross(delta, u) / cross;
                        if (x >= 0 && x <= 1 && y >= 0 && y <= 1) Add((i + x) / Steps, (j + y) / Steps, 0);
                    }
                return contact;

                void NearEnd(Course from, int t, Course to, bool reverse)
                {
                    RoadPoint p = from.Line[t * Steps];
                    double best = reach * reach, nearest = -1;
                    for (int i = 0; i < Steps; i++)
                    {
                        RoadPoint d = Between(to.Line[i], to.Line[i + 1]);
                        RoadPoint v = Between(to.Line[i], p);
                        double f = Project(v, d);
                        double sq = Squared(new RoadPoint(v.X - d.X * f, v.Z - d.Z * f));
                        if (sq < best) { best = sq; nearest = (i + f) / Steps; }
                    }
                    if (nearest < 0) return;
                    if (reverse) Add(nearest, t, best); else Add(t, nearest, best);
                }

                void Add(double from, double to, double distance)
                {
                    from = NearEndpoint(a, from);
                    to = NearEndpoint(b, to);
                    var pa = RoadCurveFit.Evaluate(a.Curve, from);
                    var pb = RoadCurveFit.Evaluate(b.Curve, to);
                    double rise = Height(a, from, pa) - Height(b, to, pb);
                    // IsOver/IsUnder can admit a crossing once available centre-height separation
                    // exceeds the remaining overlap. Estimate both bounds at the contact centre.
                    double gap = rise >= 0 ? b.Range.Max - a.Range.Min : a.Range.Max - b.Range.Min;
                    if (Math.Abs(rise) <= gap / 2) contact.Add(new Contact(b, from, to, distance));
                }
            }

            double Height(Course c, double t, RoadPoint at) => c.Piece.Level == 0 ? ground?.Invoke(at.X, at.Z) ?? 0
                : c.Piece.StartHeightMetres + (c.Piece.EndHeightMetres - c.Piece.StartHeightMetres) * t;
        }

        private static int SideType(double elevation) =>
            elevation >= 4 ? 2 : elevation >= 2 ? 1 : elevation <= -12 ? -3 : elevation <= -4 ? -2 : elevation <= -2 ? -1 : 0;

        private static bool SharesEnd(Course a, Course b) =>
            a.Piece.StartEndpoint == b.Piece.StartEndpoint || a.Piece.StartEndpoint == b.Piece.EndEndpoint
            || a.Piece.EndEndpoint == b.Piece.StartEndpoint || a.Piece.EndEndpoint == b.Piece.EndEndpoint;

        private static bool IsEnd(double t) => t == 0 || t == 1;
        private static double NearEndpoint(Course c, double t) => t < 0.5 && t * c.Length <= c.Radius ? 0
            : t >= 0.5 && (1 - t) * c.Length <= c.Radius ? 1 : t;

        private static Joint? NearbyCut(Course c, double t) => c.Cuts
            .Where(pair => Math.Abs(pair.Key - t) * c.Length <= Math.Max(1, c.Radius))
            .OrderBy(pair => Math.Abs(pair.Key - t)).Select(pair => pair.Value).FirstOrDefault();

        private static RoadPoint Between(RoadPoint a, RoadPoint b) => new RoadPoint(b.X - a.X, b.Z - a.Z);
        private static double Cross(RoadPoint a, RoadPoint b) => a.X * b.Z - a.Z * b.X;
        private static double Squared(RoadPoint p) => p.X * p.X + p.Z * p.Z;
        private static double Project(RoadPoint a, RoadPoint d) => Math.Max(0, Math.Min(1, (a.X * d.X + a.Z * d.Z) / Math.Max(Squared(d), 1e-12)));

        private static IEnumerable<(int X, int Z)> Cells(Course c)
        {
            int Cell(double value) => (int)Math.Floor(value / CellSize);
            for (int x = Cell(c.Line.Min(p => p.X) - c.Radius); x <= Cell(c.Line.Max(p => p.X) + c.Radius); x++)
                for (int z = Cell(c.Line.Min(p => p.Z) - c.Radius); z <= Cell(c.Line.Max(p => p.Z) + c.Radius); z++)
                    yield return (x, z);
        }

        private static RoadSubmission Slice(Course c, KeyValuePair<double, Joint> a, KeyValuePair<double, Joint> b)
        {
            var piece = c.Piece;
            if (a.Key == 0 && b.Key == 1 && a.Value.Id == piece.StartEndpoint && b.Value.Id == piece.EndEndpoint) return piece;
            Cubic curve = RoadCurveFit.Slice(c.Curve, a.Key, b.Key);
            return new RoadSubmission(piece.Feature, piece.SourceId, piece.PieceId, piece.PrefabId,
                a.Value.Id, b.Value.Id, a.Value.Point, curve.B, curve.C, b.Value.Point, piece.Name)
            {
                Level = piece.Level,
                StartHeightMetres = piece.StartHeightMetres + (piece.EndHeightMetres - piece.StartHeightMetres) * a.Key,
                EndHeightMetres = piece.StartHeightMetres + (piece.EndHeightMetres - piece.StartHeightMetres) * b.Key
            };
        }
    }
}
