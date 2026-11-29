using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    internal static class HighwayOutlineAudit
    {
        private const double SampleMetres = 2;
        private const double CellMetres = 32;

        internal static void Print(Drivability.Net net, RoadCatalogue catalogue, MapCoordinateContext context)
        {
            // Use the same OSM participants on both builds, regardless of the planner's
            // access-control decision. Measure each stretch of a ramp only once.
            var tags = net.OsmEdges.ToLookup(e => e.SourceId, e => e.Highway, StringComparer.Ordinal);
            var widths = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().WidthMeters / 2, StringComparer.Ordinal);
            var grid = new Dictionary<(int X, int Z), List<(Drivability.Piece Piece, int Step, double Half)>>();
            foreach (var piece in net.Pieces.Where(p => tags[p.SourceId].Any(t => t is "motorway" or "trunk")))
            {
                if (piece.Heights == null || !widths.TryGetValue(piece.Prefab, out double half)) continue;
                for (int i = 1; i < piece.Line.Length; i++)
                {
                    RoadPoint a = piece.Line[i - 1], b = piece.Line[i];
                    for (int x = Cell(Math.Min(a.X, b.X) - half); x <= Cell(Math.Max(a.X, b.X) + half); x++)
                        for (int z = Cell(Math.Min(a.Z, b.Z) - half); z <= Cell(Math.Max(a.Z, b.Z) + half); z++)
                        {
                            if (!grid.TryGetValue((x, z), out var spans)) grid.Add((x, z), spans = new List<(Drivability.Piece, int, double)>());
                            spans.Add((piece, i, half));
                        }
                }
            }
            var ramps = new Dictionary<string, (double Length, double Overlap, double Separated)>(StringComparer.Ordinal);
            var pairs = new Dictionary<(string Ramp, string Main), (double Length, RoadPoint At, double Gap)>();
            foreach (var ramp in net.Pieces.Where(p => tags[p.SourceId].Any(t => t is "motorway_link" or "trunk_link")))
            {
                if (ramp.Heights == null || !widths.TryGetValue(ramp.Prefab, out double half)) continue;
                for (int i = 1; i < ramp.Line.Length; i++)
                {
                    RoadPoint a = ramp.Line[i - 1], b = ramp.Line[i];
                    double dx = b.X - a.X, dz = b.Z - a.Z, length = Math.Sqrt(dx * dx + dz * dz);
                    if (length < 0.01) continue;
                    int count = (int)Math.Ceiling(length / SampleMetres);
                    for (int j = 0; j < count; j++)
                    {
                        double t = (j + 0.5) / count, x = a.X + dx * t, z = a.Z + dz * t;
                        double h = At(ramp, i, t);
                        string? match = null;
                        double closest = double.PositiveInfinity;
                        double gap = 0;
                        bool separated = false;
                        for (int cx = Cell(x - half); cx <= Cell(x + half); cx++)
                            for (int cz = Cell(z - half); cz <= Cell(z + half); cz++)
                                if (grid.TryGetValue((cx, cz), out var spans))
                                    foreach (var other in spans)
                                    {
                                        RoadPoint p = other.Piece.Line[other.Step - 1], q = other.Piece.Line[other.Step];
                                        double mx = q.X - p.X, mz = q.Z - p.Z, ml = Math.Sqrt(mx * mx + mz * mz);
                                        if (ml < 0.01) continue;
                                        double parallel = Math.Abs(dx * mx + dz * mz) / (length * ml);
                                        if (parallel < 0.966) continue;
                                        double u = ((x - p.X) * mx + (z - p.Z) * mz) / (ml * ml);
                                        if (u < 0 || u >= 1) continue;
                                        double offset = Math.Abs((x - p.X) * mz - (z - p.Z) * mx) / ml;
                                        if (offset >= half * parallel + other.Half) continue;
                                        double vertical = Math.Abs(h - At(other.Piece, other.Step, u));
                                        if (vertical >= 2) { separated = true; continue; }
                                        if (offset >= closest) continue;
                                        match = other.Piece.SourceId;
                                        closest = offset;
                                        gap = vertical;
                                    }
                        double step = length / count;
                        var total = ramps.GetValueOrDefault(ramp.SourceId);
                        ramps[ramp.SourceId] = (total.Length + step, total.Overlap + (match != null ? step : 0),
                            total.Separated + (match == null && separated ? step : 0));
                        if (match != null)
                        {
                            var key = (ramp.SourceId, match);
                            var pair = pairs.GetValueOrDefault(key);
                            pairs[key] = (pair.Length + step, pair.Length == 0 ? new RoadPoint(x, z) : pair.At, pair.Length == 0 ? gap : pair.Gap);
                        }
                    }
                }
            }
            double overlap = ramps.Values.Sum(r => r.Overlap), totalBuilt = ramps.Values.Sum(r => r.Length);
            Console.WriteLine(FormattableString.Invariant($"Parallel ramp outline overlap (same-height, each ramp stretch counted once): {overlap:0.0} m"));
            Console.WriteLine(FormattableString.Invariant($"Built ramps: {totalBuilt / 1000:0.000} km, overlap {1000 * overlap / Math.Max(1, totalBuilt):0.0} m/km, different-height outline coincidence {ramps.Values.Sum(r => r.Separated):0.0} m"));
            foreach (var pair in pairs.OrderByDescending(p => p.Value.Length).Take(10))
                Console.WriteLine(FormattableString.Invariant($"  outline {pair.Key.Ramp} / {pair.Key.Main}: {pair.Value.Length:0.0} m"));
            string? trace = Environment.GetEnvironmentVariable("WORLDENGINE_RAMP_OUTLINE_TRACE");
            if (trace == null) return;
            var byRamp = pairs.ToLookup(p => p.Key.Ramp, StringComparer.Ordinal);
            using var writer = new StreamWriter(trace);
            writer.WriteLine("ramp\tbuilt_m\toverlap_m\tseparated_m\tmain\tlatitude\tlongitude\theight_gap_m\treason");
            foreach (var ramp in ramps.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                var worst = byRamp[ramp.Key].OrderByDescending(p => p.Value.Length).FirstOrDefault();
                var point = context.CS2ToReal(new Cs2HorizontalCoordinate(worst.Value.At.X, worst.Value.At.Z));
                string note = net.Reasons.GetValueOrDefault(ramp.Key).Reason ?? "";
                writer.WriteLine(FormattableString.Invariant($"{ramp.Key}\t{ramp.Value.Length:0.000}\t{ramp.Value.Overlap:0.000}\t{ramp.Value.Separated:0.000}\t{worst.Key.Main}\t{point.LatitudeDegrees:F6}\t{point.LongitudeDegrees:F6}\t{worst.Value.Gap:F2}\t{note}"));
            }

            static int Cell(double value) => (int)Math.Floor(value / CellMetres);
            static double At(Drivability.Piece p, int i, double t) => p.Heights![i - 1] + (p.Heights[i] - p.Heights[i - 1]) * t;
        }
    }
}
