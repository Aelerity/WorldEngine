using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket 181: the planned track piece ends of a recorded place against the recorded OpenStreetMap
    /// tracks. Which ends are shared, which are true line ends (buffer stop, mapped line end, map edge),
    /// which open ends have their mapped track continue (and whether that track is built), and where piece
    /// ends lie in a ground road's footprint, where the game's net tool would join them to the road.
    /// </summary>
    internal static class TrackEnds
    {
        internal sealed class Counts
        {
            public int Ends, Shared, StreetJoins, Open;
            public int BufferStops, LineEnds, MapEdge;
            /// <summary>Open ends whose mapped track continues on a track that is built (or merged into a double track): the defect.</summary>
            public int Unjoined;
            public int ContinuesOnStreet, ContinuationNotBuilt, OtherOpen;
            public int NearMiss;
            public int AtRoadNode, InJunction, InRoadEdge, Clear;
            public readonly List<string> UnjoinedExamples = new List<string>();
            public readonly List<string> JunctionExamples = new List<string>();
            public readonly Dictionary<string, int> NotBuiltReasons = new Dictionary<string, int>(StringComparer.Ordinal);
            /// <summary>Ends inside a road junction's or road's footprint, by what the end is.</summary>
            public readonly Dictionary<string, int> InFootprintKinds = new Dictionary<string, int>(StringComparer.Ordinal);

            public int TrueEnds => BufferStops + LineEnds + MapEdge;

            public override string ToString() =>
                Ends + " track piece ends: " + Shared + " shared, " + StreetJoins + " on a street's tram tracks, " + Open + " open; open: "
                + TrueEnds + " true line ends (" + BufferStops + " buffer stop, " + LineEnds + " mapped line end, " + MapEdge + " map edge), "
                + Unjoined + " unjoined though the mapped track continues on a built track, " + ContinuesOnStreet + " continue on a street, "
                + ContinuationNotBuilt + " continue on a track not built, " + OtherOpen + " other; " + NearMiss + " open ends within 12 m of another track end; "
                + "ends at a road node " + AtRoadNode + ", inside a road junction's footprint " + InJunction + ", inside a road's footprint " + InRoadEdge + ", clear " + Clear;
        }

        private static readonly Regex NodeId = new Regex(@"osm:node:(\d+)", RegexOptions.CultureInvariant);

        public static Counts Measure(ImportResult result, Railways osm, RoadCatalogue catalogue, double mapSizeMetres)
        {
            var counts = new Counts();
            RoadSubmission[] tracks = result.Plan.Rail!.Tracks.Submissions.ToArray();
            RoadSubmission[] roads = result.Plan.Roads?.Submissions.Where(s => s.Level == 0).ToArray() ?? Array.Empty<RoadSubmission>();
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Rail);
            var reasonOf = new Dictionary<long, string>();
            foreach (ReportEntry e in report.Entries)
            {
                Match m = Regex.Match(e.Feature, @"^railway osm:way:(\d+) ");
                if (m.Success) reasonOf[long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = e.Outcome + ": " + e.Reason;
            }
            var builtWays = new HashSet<long>(tracks.Select(s => WayOf(s.SourceId)).Where(w => w.HasValue).Select(w => w!.Value));
            bool Represented(long way) => builtWays.Contains(way) || (reasonOf.TryGetValue(way, out string? r) && r.Contains("built as one double track with it", StringComparison.Ordinal));
            var waysAt = new Dictionary<long, List<Railways.Track>>();
            foreach (Railways.Track t in osm.Tracks)
                foreach (long n in t.Nodes.Distinct())
                {
                    if (!waysAt.TryGetValue(n, out var list)) waysAt[n] = list = new List<Railways.Track>();
                    list.Add(t);
                }

            var slots = tracks.SelectMany(s => new[] { (Piece: s, Id: s.StartEndpoint, At: s.Start), (Piece: s, Id: s.EndEndpoint, At: s.End) }).ToArray();
            var uses = slots.GroupBy(x => x.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var widths = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First().WidthMeters, StringComparer.Ordinal);
            var trackWidths = catalogue.Tracks.ToDictionary(t => t.PrefabId, t => t.WidthMeters, StringComparer.Ordinal);
            var grid = new Dictionary<(long, long), List<(RoadPoint A, RoadPoint B, double Half)>>();
            var roadNodes = new Dictionary<string, (RoadPoint At, double Half)>(StringComparer.Ordinal);
            foreach (RoadSubmission r in roads)
            {
                double half = widths.TryGetValue(r.PrefabId, out double w) ? w / 2 : 8;
                foreach ((string id, RoadPoint at) in new[] { (r.StartEndpoint, r.Start), (r.EndEndpoint, r.End) })
                    roadNodes[id] = (at, Math.Max(half, roadNodes.TryGetValue(id, out var have) ? have.Half : 0));
                RoadPoint[] line = Sample(r);
                for (int i = 0; i + 1 < line.Length; i++)
                    foreach ((long, long) c in Cells(line[i], line[i + 1], 24))
                    {
                        if (!grid.TryGetValue(c, out var list)) grid[c] = list = new List<(RoadPoint, RoadPoint, double)>();
                        list.Add((line[i], line[i + 1], half));
                    }
            }
            var nodeGrid = new Dictionary<(long, long), List<(RoadPoint At, double Half)>>();
            foreach (var n in roadNodes.Values)
            {
                var c = Cell(n.At);
                if (!nodeGrid.TryGetValue(c, out var list)) nodeGrid[c] = list = new List<(RoadPoint, double)>();
                list.Add(n);
            }
            var trackGrid = new Dictionary<(long, long), List<(RoadSubmission Piece, RoadPoint A, RoadPoint B)>>();
            foreach (RoadSubmission t in tracks)
            {
                RoadPoint[] line = Sample(t);
                for (int i = 0; i + 1 < line.Length; i++)
                    foreach ((long, long) c in Cells(line[i], line[i + 1], 0))
                    {
                        if (!trackGrid.TryGetValue(c, out var list)) trackGrid[c] = list = new List<(RoadSubmission, RoadPoint, RoadPoint)>();
                        list.Add((t, line[i], line[i + 1]));
                    }
            }
            var endGrid = new Dictionary<(long, long), List<(string Id, RoadPoint At)>>();
            foreach (var x in slots)
            {
                var c = Cell(x.At);
                if (!endGrid.TryGetValue(c, out var list)) endGrid[c] = list = new List<(string, RoadPoint)>();
                list.Add((x.Id, x.At));
            }

            double half2 = mapSizeMetres / 2;
            foreach (var x in slots)
            {
                counts.Ends++;
                double trackHalf = trackWidths.TryGetValue(x.Piece.PrefabId, out double tw) ? tw / 2 : 4;
                bool street = x.Id.StartsWith("rail:street:", StringComparison.Ordinal);
                if (street) counts.StreetJoins++;
                else if (uses[x.Id] > 1) counts.Shared++;
                else
                {
                    counts.Open++;
                    Classify(x.Piece, x.Id, x.At);
                    if (Near(endGrid, x.At, 12).Any(e => e.Id != x.Id && Distance(e.At, x.At) <= 12)) counts.NearMiss++;
                }
                if (x.Piece.Level != 0 || street) continue;
                // The footprint the net tool joins a course end to: a road node's (its widest road) or a road's, widened by the track's half width.
                double node = double.MaxValue, nodeReach = 0;
                foreach (var n in Near(nodeGrid, x.At, 1))
                {
                    double d = Distance(n.At, x.At);
                    if (d < node) { node = d; nodeReach = n.Half + trackHalf; }
                }
                bool inEdge = Near(grid, x.At, 0).Any(g => DistanceToSegment(x.At, g.A, g.B) <= g.Half + trackHalf);
                if (node > 0.05 && (node <= nodeReach || inEdge))
                {
                    Match nm = NodeId.Match(x.Id);
                    string kind = x.Id.Contains(":joint:", StringComparison.Ordinal) ? "curve joint" : x.Id.StartsWith("rail:join:", StringComparison.Ordinal) ? "pairing join"
                        : nm.Success && osm.LevelCrossings.Contains(long.Parse(nm.Groups[1].Value, CultureInfo.InvariantCulture)) ? "level crossing node"
                        : uses[x.Id] == 1 ? "open end" : uses[x.Id] == 2 ? "node of 2 pieces" : "node of 3+ pieces";
                    kind = (node <= nodeReach ? "junction " : "road ") + kind;
                    counts.InFootprintKinds[kind] = (counts.InFootprintKinds.TryGetValue(kind, out int k) ? k : 0) + 1;
                }
                if (node <= 0.05) counts.AtRoadNode++;
                else if (node <= nodeReach)
                {
                    counts.InJunction++;
                    if (counts.JunctionExamples.Count < 8) counts.JunctionExamples.Add(x.Id + " (" + F(x.At.X) + "," + F(x.At.Z) + ") " + F(node) + " m from a road node");
                }
                else if (inEdge) counts.InRoadEdge++;
                else counts.Clear++;
            }
            return counts;

            void Classify(RoadSubmission piece, string id, RoadPoint at)
            {
                if (id.Contains("boundary", StringComparison.Ordinal) || Math.Abs(at.X) >= half2 - 1 || Math.Abs(at.Z) >= half2 - 1) { counts.MapEdge++; return; }
                Match m = NodeId.Match(id);
                long? way = WayOf(piece.SourceId);
                if (!m.Success || way == null) { counts.OtherOpen++; return; }
                long n = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (osm.BufferStops.Contains(n)) { counts.BufferStops++; return; }
                List<Railways.Track> at2 = waysAt.TryGetValue(n, out var l) ? l : new List<Railways.Track>();
                var continuing = at2.Where(t => t.Id != way.Value).ToList();
                Railways.Track? own = at2.FirstOrDefault(t => t.Id == way.Value);
                if (own != null && own.Nodes.Count > 0 && own.Nodes[0] != n && own.Nodes[own.Nodes.Count - 1] != n) continuing.Add(own);
                if (continuing.Count == 0) { counts.LineEnds++; return; }
                // The continuing track is built and a planned track passes within 12 m: the two should share an endpoint.
                bool trackNear = Near(trackGrid, at, 1).Any(t => t.Piece != piece && DistanceToSegment(at, t.A, t.B) <= 12);
                if (continuing.Any(t => Represented(t.Id)) && trackNear)
                {
                    counts.Unjoined++;
                    if (counts.UnjoinedExamples.Count < 30)
                    {
                        var nearest = slots.Where(s => s.Id != id).Select(s => (s.Id, s.Piece, D: Distance(s.At, at))).OrderBy(s => s.D).First();
                        counts.UnjoinedExamples.Add(id + " of " + piece.SourceId + " " + piece.PrefabId + " at (" + F(at.X) + "," + F(at.Z) + "), continues on "
                            + string.Join(", ", continuing.Where(t => Represented(t.Id)).Select(t => "way " + t.Id + (builtWays.Contains(t.Id) ? "" : " (paired away)")))
                            + "; nearest end " + F(nearest.D) + " m: " + nearest.Id + " of " + nearest.Piece.SourceId + " " + nearest.Piece.PrefabId
                            + "; own way: " + (reasonOf.TryGetValue(way.Value, out string? ownWhy) ? ownWhy : "?"));
                    }
                    return;
                }
                if (continuing.Any(t => reasonOf.TryGetValue(t.Id, out string? r) && r.Contains("tram tracks on the street", StringComparison.Ordinal))) { counts.ContinuesOnStreet++; return; }
                if (continuing.Any(t => Represented(t.Id))) { counts.ContinuationNotBuilt++; Reason("its continuation there is not built (way built elsewhere)"); return; }
                counts.ContinuationNotBuilt++;
                Reason(continuing.Select(t => reasonOf.TryGetValue(t.Id, out string? r) ? r.Split(';')[0] : "not in the report").First());
            }

            void Reason(string why) => counts.NotBuiltReasons[why] = (counts.NotBuiltReasons.TryGetValue(why, out int k) ? k : 0) + 1;
        }

        public static void Print(string place, Counts c)
        {
            Console.WriteLine("    track ends (" + place + "): " + c);
            foreach (string e in c.UnjoinedExamples) Console.WriteLine("      unjoined: " + e);
            foreach (string e in c.JunctionExamples.Take(4)) Console.WriteLine("      in a junction: " + e);
            Console.WriteLine("      in a footprint: " + string.Join(", ", c.InFootprintKinds.OrderByDescending(p => p.Value).Select(p => p.Value + " " + p.Key)));
            foreach (var p in c.NotBuiltReasons.OrderByDescending(p => p.Value).Take(4)) Console.WriteLine("      continuation not built: " + p.Value + " x " + p.Key);
        }

        private static long? WayOf(string sourceId) =>
            sourceId.StartsWith("osm:way:", StringComparison.Ordinal) && long.TryParse(sourceId.Substring(8), NumberStyles.Integer, CultureInfo.InvariantCulture, out long w) ? w : (long?)null;

        private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

        private static RoadPoint[] Sample(RoadSubmission s)
        {
            double length = Distance(s.Start, s.Control1) + Distance(s.Control1, s.Control2) + Distance(s.Control2, s.End);
            int n = Math.Max(1, (int)Math.Ceiling(length / 4));
            var points = new RoadPoint[n + 1];
            for (int i = 0; i <= n; i++)
            {
                double t = i / (double)n, u = 1 - t;
                points[i] = new RoadPoint(u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                    u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
            }
            return points;
        }

        private static IEnumerable<T> Near<T>(Dictionary<(long, long), List<T>> grid, RoadPoint p, int reach)
        {
            (long x, long z) = Cell(p);
            for (long dx = -reach; dx <= reach; dx++)
                for (long dz = -reach; dz <= reach; dz++)
                    if (grid.TryGetValue((x + dx, z + dz), out var list))
                        foreach (T t in list) yield return t;
        }

        private static IEnumerable<(long, long)> Cells(RoadPoint a, RoadPoint b, double margin)
        {
            long x0 = (long)Math.Floor((Math.Min(a.X, b.X) - margin) / 32), x1 = (long)Math.Floor((Math.Max(a.X, b.X) + margin) / 32);
            long z0 = (long)Math.Floor((Math.Min(a.Z, b.Z) - margin) / 32), z1 = (long)Math.Floor((Math.Max(a.Z, b.Z) + margin) / 32);
            for (long x = x0; x <= x1; x++)
                for (long z = z0; z <= z1; z++)
                    yield return (x, z);
        }

        private static (long, long) Cell(RoadPoint p) => ((long)Math.Floor(p.X / 32), (long)Math.Floor(p.Z / 32));

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static double DistanceToSegment(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
            return Distance(p, new RoadPoint(a.X + t * dx, a.Z + t * dz));
        }
    }
}
