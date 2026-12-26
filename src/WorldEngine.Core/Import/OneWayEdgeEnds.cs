using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Public issue 13: a one-way road cut at the map edge without an outside connection leads nowhere, and cars
    /// that take it are stuck. Where the road's other carriageway is cut beside it, a short link just inside the
    /// edge joins the two, so that traffic turns back; any other such stub is trimmed back to the last junction
    /// with another way out (or, for a road coming in, another way in), or left out when it joins no other road. A two-way road may end at the edge: cars
    /// turn there. Roads with an outside connection are never touched.
    /// </summary>
    internal static class OneWayEdgeEnds
    {
        /// <summary>Carriageways further apart than this along the edge are not joined.</summary>
        private const double LinkMetres = 80d;
        /// <summary>A longer stretch is not taken away for its missing way out: it is reported and stays.</summary>
        public const double TrimMetres = 1000d;
        /// <summary>The two carriageways point against each other: at most this cosine between their directions of travel.</summary>
        private const double OppositeCosine = -0.7d;

        internal sealed class Counts
        {
            public int Before, Linked, Trimmed, Kept, After;
            public double TrimmedMetres;
        }

        private static bool Cut(string id) => id.StartsWith("map-edge:", StringComparison.Ordinal) && !Outside(id);
        private static bool Outside(string id) => id.StartsWith(OutsideConnections.EndpointPrefix, StringComparison.Ordinal);

        /// <summary>One-way ends cut at the map edge with no way on (or in) there.</summary>
        internal static int Stranded(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, bool> oneWay)
        {
            var at = ByNode(pieces);
            return pieces.Where(oneWay).Sum(s => (Cut(s.EndEndpoint) && !Leaves(at, s.EndEndpoint, s, oneWay) ? 1 : 0) + (Cut(s.StartEndpoint) && !Arrives(at, s.StartEndpoint, s, oneWay) ? 1 : 0));
        }

        /// <param name="reasons">By report entry: what was linked or left out.</param>
        public static IReadOnlyList<RoadSubmission> Run(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, bool> oneWay, Func<RoadSubmission, double> minimum,
            Func<RoadSubmission, double> width, Dictionary<string, string> reasons, Counts counts)
        {
            counts.Before = Stranded(pieces, oneWay);
            if (counts.Before == 0) return pieces;
            var result = pieces.ToList();
            Link(result, oneWay, minimum, width, reasons, counts);

            var at = ByNode(result);
            var removed = new HashSet<RoadSubmission>();
            foreach (bool leaving in new[] { true, false })
                foreach (RoadSubmission stub in result.Where(oneWay).ToArray())
                {
                    string edge = leaving ? stub.EndEndpoint : stub.StartEndpoint;
                    if (!Cut(edge) || removed.Contains(stub) || On(edge, stub)) continue;
                    // Everything that leads only to this end (or is reached only from it).
                    var gone = new List<RoadSubmission> { stub };
                    var open = new Queue<RoadSubmission>(gone);
                    double metres = 0;
                    bool junction = false;
                    while (open.Count > 0 && metres <= TrimMetres)
                    {
                        RoadSubmission s = open.Dequeue();
                        metres += RoadsFinish.LengthOf(s);
                        string node = leaving ? s.StartEndpoint : s.EndEndpoint;
                        if (at[node].Any(o => !gone.Contains(o) && !removed.Contains(o) && (!oneWay(o) || (leaving ? o.StartEndpoint : o.EndEndpoint) == node))) { junction = true; continue; }
                        foreach (RoadSubmission o in at[node])
                            if (!gone.Contains(o) && !removed.Contains(o)) { gone.Add(o); open.Enqueue(o); }
                    }
                    // With no junction at all the whole road is cut off: no car can reach it (or leave it), unless it has an outside connection elsewhere.
                    bool connected = gone.Any(s => Outside(s.StartEndpoint) || Outside(s.EndEndpoint));
                    if (metres > TrimMetres || connected)
                    {
                        counts.Kept++;
                        Note(reasons, stub.Feature, "it is one-way and ends at the map edge without an outside connection; it stays, because "
                            + (metres > TrimMetres ? "the nearest junction with another way " + (leaving ? "out" : "in") + " is more than " + Text(TrimMetres) + " m back" : "it has an outside connection at its other end"));
                        continue;
                    }
                    counts.Trimmed++;
                    counts.TrimmedMetres += metres;
                    foreach (RoadSubmission s in gone) removed.Add(s);
                    foreach (var feature in gone.GroupBy(s => s.Feature, StringComparer.Ordinal))
                        Note(reasons, feature.Key, "a " + Text(feature.Sum(RoadsFinish.LengthOf)) + " m one-way stretch was left out: it only led " + (leaving ? "to" : "in from")
                            + " the map edge, where it has no outside connection" + (junction ? "" : ", and it joins no other road"));

                    bool On(string id, RoadSubmission s) => leaving ? Leaves(at, id, s, oneWay) : Arrives(at, id, s, oneWay);
                }
            if (removed.Count > 0) result.RemoveAll(removed.Contains);
            counts.After = Stranded(result, oneWay);
            return result;
        }

        // Pairs each end leaving the map with the nearest end coming in of the same road, and joins them.
        private static void Link(List<RoadSubmission> pieces, Func<RoadSubmission, bool> oneWay, Func<RoadSubmission, double> minimum, Func<RoadSubmission, double> width,
            Dictionary<string, string> reasons, Counts counts)
        {
            var at = ByNode(pieces);
            RoadSubmission[] ground = pieces.Where(s => oneWay(s) && s.Level == 0).ToArray();
            RoadSubmission[] leaving = ground.Where(s => Cut(s.EndEndpoint) && at[s.EndEndpoint].Count == 1 && s.EndElevationMetres == 0).ToArray();
            RoadSubmission[] coming = ground.Where(s => Cut(s.StartEndpoint) && at[s.StartEndpoint].Count == 1 && s.StartElevationMetres == 0).ToArray();
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in leaving.SelectMany(o => coming.Where(i => i != o && SameRoad(o, i)).Select(i => (Out: o, In: i, Metres: Distance(o.End, i.Start))))
                .Where(p => p.Metres <= LinkMetres && p.Metres >= Math.Max(minimum(p.Out), (width(p.Out) + width(p.In)) / 2) && Opposite(p.Out, p.In))
                .OrderBy(p => p.Metres).ThenBy(p => p.Out.PieceId, StringComparer.Ordinal).ThenBy(p => p.In.PieceId, StringComparer.Ordinal).ToArray())
            {
                if (used.Contains(pair.Out.EndEndpoint) || used.Contains(pair.In.StartEndpoint)) continue;
                RoadPoint a = pair.Out.End, d = pair.In.Start;
                if (pieces.Any(s => s != pair.Out && s != pair.In && Meets(s, a, d, (width(s) + width(pair.Out)) / 2))) continue;
                used.Add(pair.Out.EndEndpoint); used.Add(pair.In.StartEndpoint);
                RoadPoint At(double t) => new RoadPoint(a.X + (d.X - a.X) * t, a.Z + (d.Z - a.Z) * t);
                pieces.Add(new RoadSubmission(pair.Out.Feature, pair.Out.SourceId, pair.Out.PieceId + ":edge-link", pair.Out.PrefabId, pair.Out.EndEndpoint, pair.In.StartEndpoint,
                    a, At(1 / 3d), At(2 / 3d), d, pair.Out.Name));
                counts.Linked++;
                foreach (RoadSubmission s in new[] { pair.Out, pair.In })
                    Note(reasons, s.Feature, "it leaves the map without an outside connection, so a " + Text(pair.Metres) + " m link just inside the edge joins its two carriageways");
            }
        }

        private static bool SameRoad(RoadSubmission a, RoadSubmission b) => a.Name.Length > 0 || b.Name.Length > 0 ? a.Name == b.Name : a.PrefabId == b.PrefabId;

        private static bool Opposite(RoadSubmission leaving, RoadSubmission coming)
        {
            (double X, double Z) o = Direction(leaving.Control2, leaving.End, leaving.Start), i = Direction(coming.Start, coming.Control1, coming.End, forward: true);
            return o.X * i.X + o.Z * i.Z <= OppositeCosine;
        }

        // The direction from a to b; when they coincide, from (or to) the piece's far end.
        private static (double X, double Z) Direction(RoadPoint a, RoadPoint b, RoadPoint far, bool forward = false)
        {
            if (Distance(a, b) < 0.01) { if (forward) b = far; else a = far; }
            double l = Math.Max(1e-9, Distance(a, b));
            return ((b.X - a.X) / l, (b.Z - a.Z) / l);
        }

        // Whether the piece comes within reach of the straight stretch from a to d.
        private static bool Meets(RoadSubmission s, RoadPoint a, RoadPoint d, double reach)
        {
            var box = RoadsFinish.Bounds(s, reach);
            if (box.MinX > Math.Max(a.X, d.X) || box.MaxX < Math.Min(a.X, d.X) || box.MinZ > Math.Max(a.Z, d.Z) || box.MaxZ < Math.Min(a.Z, d.Z)) return false;
            double dx = d.X - a.X, dz = d.Z - a.Z, square = dx * dx + dz * dz;
            int n = Math.Max(8, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / 2));
            for (int i = 0; i <= n; i++)
            {
                RoadPoint p = RoadsFinish.At(s, i / (double)n);
                double t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / square));
                if (Distance(p, new RoadPoint(a.X + dx * t, a.Z + dz * t)) < reach) return true;
            }
            return false;
        }

        private static bool Leaves(Dictionary<string, List<RoadSubmission>> at, string node, RoadSubmission from, Func<RoadSubmission, bool> oneWay) =>
            at[node].Any(o => o != from && (!oneWay(o) || o.StartEndpoint == node));

        private static bool Arrives(Dictionary<string, List<RoadSubmission>> at, string node, RoadSubmission from, Func<RoadSubmission, bool> oneWay) =>
            at[node].Any(o => o != from && (!oneWay(o) || o.EndEndpoint == node));

        private static Dictionary<string, List<RoadSubmission>> ByNode(IReadOnlyList<RoadSubmission> pieces)
        {
            var at = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in pieces)
                foreach (string id in s.StartEndpoint == s.EndEndpoint ? new[] { s.StartEndpoint } : new[] { s.StartEndpoint, s.EndEndpoint })
                {
                    if (!at.TryGetValue(id, out var list)) at.Add(id, list = new List<RoadSubmission>());
                    list.Add(s);
                }
            return at;
        }

        private static void Note(Dictionary<string, string> reasons, string feature, string note) =>
            reasons[feature] = reasons.TryGetValue(feature, out string? earlier) ? (earlier.Contains(note) ? earlier : earlier + "; " + note) : note;

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
        private static string Text(double metres) => metres.ToString("0", CultureInfo.InvariantCulture);
    }
}
