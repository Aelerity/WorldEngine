using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>What travels through an outside connection.</summary>
    public enum OutsideConnectionKind { Road, Train }

    /// <summary>The side of the map a connection leaves by (x east, z north).</summary>
    public enum MapBorder { East, West, North, South }

    /// <summary>Which way traffic can pass the border: out of the map, into it, or both.</summary>
    public enum OutsideConnectionDirection { Out, In, Both }

    /// <summary>
    /// A road or track planned to end on the map border, where the game gives its end node an
    /// outside connection (Game.Tools.GenerateNodesSystem: a node outside the terrain bounds shrunk
    /// by 0.1 m gets Game.Net.OutsideConnection; the net's RequireOutsideConnection sub-object, the
    /// outside connection marker, is then placed on it).
    /// </summary>
    public sealed class PlannedOutsideConnection
    {
        internal PlannedOutsideConnection(OutsideConnectionKind kind, string feature, string sourceId, string endpoint, RoadPoint position,
            MapBorder border, OutsideConnectionDirection direction, string prefabId, string sourceClass, double extendedMetres, double elevationMetres = 0)
        {
            ElevationMetres = elevationMetres;
            Kind = kind; Feature = feature; SourceId = sourceId; Endpoint = endpoint; Position = position; Border = border;
            Direction = direction; PrefabId = prefabId; SourceClass = sourceClass; ExtendedMetres = extendedMetres;
        }

        public OutsideConnectionKind Kind { get; }
        /// <summary>The road's or track's report entry.</summary>
        public string Feature { get; }
        public string SourceId { get; }
        /// <summary>The border end's endpoint id (a "map-edge:oc:" id) on the piece in the Roads or Rail plan.</summary>
        public string Endpoint { get; }
        /// <summary>Where the end node is planned: on the border line, half the road's width beyond the game's terrain bound.</summary>
        public RoadPoint Position { get; }
        public MapBorder Border { get; }
        public OutsideConnectionDirection Direction { get; }
        public string PrefabId { get; }
        /// <summary>The OpenStreetMap highway or railway value.</summary>
        public string SourceClass { get; }
        /// <summary>
        /// How far the end was carried on straight inside the map beyond where its source data
        /// stopped (0 when the data reached the map edge; the stretch beyond the edge, up to the node,
        /// is never counted: no source data lies there).
        /// </summary>
        public double ExtendedMetres { get; }

        /// <summary>Height of the road surface over the ground at the border end: above 0 for a road leaving the map on a bridge.</summary>
        public double ElevationMetres { get; }

        /// <summary>The connection's entry in the Import report.</summary>
        public string ReportFeature => "outside connection " + Feature + " (" + Border.ToString().ToLowerInvariant() + " edge, " + Direction.ToString().ToLowerInvariant() + ")";
    }

    /// <summary>The Outside connections Layer's plan: the roads and tracks that end on the border.</summary>
    public sealed class OutsideConnectionsPlan
    {
        internal OutsideConnectionsPlan(IEnumerable<PlannedOutsideConnection> connections) => Connections = connections.ToArray();

        public IReadOnlyList<PlannedOutsideConnection> Connections { get; }
    }

    /// <summary>
    /// Which pieces of a Roads or Rail plan end on the border (handed to <see cref="RoadsFinish.Run"/>).
    /// <see cref="Rank"/> gives a candidate's importance (lower first) or null for a piece that just
    /// ends at the edge; at most <see cref="Cap"/> connections are made, the least important left out.
    /// </summary>
    internal sealed class OutsideConnectionRule
    {
        public OutsideConnectionRule(OutsideConnectionKind kind, Func<RoadSubmission, int?> rank, Func<RoadSubmission, string> sourceClass, int cap)
        {
            Kind = kind; Rank = rank; SourceClass = sourceClass; Cap = cap;
        }
        public OutsideConnectionKind Kind { get; }
        public Func<RoadSubmission, int?> Rank { get; }
        public Func<RoadSubmission, string> SourceClass { get; }
        public int Cap { get; }
        /// <summary>
        /// Ticket 186: ranks tried in turn, each only when nothing before it reached the border
        /// (Yosemite has no motorway, trunk or primary road, and the game does not list a map
        /// without an outside road connection).
        /// </summary>
        public IReadOnlyList<Func<RoadSubmission, int?>> Fallbacks { get; set; } = Array.Empty<Func<RoadSubmission, int?>>();
    }

    /// <summary>The Outside connections Layer: collects what the Roads and Rail Layers took to the border, and reports it.</summary>
    internal static class OutsideConnectionsLayer
    {
        public static OutsideConnectionsPlan? Plan(ImportRequest request, RoadsPlan? roads, RailPlan? rail, List<ReportEntry> report, List<string> notes)
        {
            if (!request.Includes(Layer.Roads) && !request.Includes(Layer.Rail))
            {
                report.Add(new ReportEntry(Outcome.Skipped, "Outside connections", "needs the Roads or Rail Layer: the connections are the ends of its roads and tracks on the map border"));
                return null;
            }
            if (roads == null && rail == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, "Outside connections", "no roads or tracks were planned, so none end on the map border"));
                return null;
            }
            var all = new List<PlannedOutsideConnection>();
            foreach (RoadsPlan? p in new[] { roads, rail?.Tracks })
            {
                if (p == null) continue;
                all.AddRange(p.OutsideConnections);
                report.AddRange(p.OutsideConnectionsLeftOut);
            }
            foreach (PlannedOutsideConnection c in all)
            {
                var notes2 = new List<string>();
                if (c.ExtendedMetres > 1) notes2.Add("carried on straight " + c.ExtendedMetres.ToString("0", CultureInfo.InvariantCulture) + " m beyond its source data to reach the border");
                if (c.ElevationMetres > 0.5) notes2.Add("leaves the map raised " + c.ElevationMetres.ToString("0", CultureInfo.InvariantCulture) + " m on a bridge");
                report.Add(new ReportEntry(notes2.Count > 0 ? Outcome.Approximated : Outcome.Built, c.ReportFeature, string.Join("; ", notes2)));
            }
            PlannedOutsideConnection[] roadConnections = all.Where(c => c.Kind == OutsideConnectionKind.Road).ToArray();
            if (roadConnections.Length > 0 && !roadConnections.Any(c => c.SourceClass == "motorway" || c.SourceClass == "trunk" || c.SourceClass == "primary"))
                notes.Add("no motorway, trunk or primary road leaves the map, so the most important lesser roads that do ("
                    + string.Join(", ", roadConnections.Select(c => c.SourceClass).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal))
                    + ") got the outside connections: the game does not list a map without one");
            notes.Add(all.Count(c => c.Kind == OutsideConnectionKind.Road).ToString(CultureInfo.InvariantCulture) + " road and "
                + all.Count(c => c.Kind == OutsideConnectionKind.Train).ToString(CultureInfo.InvariantCulture) + " railway outside connections planned (a divided road's two carriageways are two)");
            return new OutsideConnectionsPlan(all);
        }
    }

    public static class OutsideConnectionsReport
    {
        /// <summary>
        /// The report after the Mod read the built border nodes back: a connection the game did not
        /// make (its road refused, or the node without the game's outside connection) is skipped with
        /// the reason; a note counts what the game made.
        /// </summary>
        public static ImportReport WithOutsideConnectionsChecked(this ImportReport report, OutsideConnectionsPlan plan, IReadOnlyDictionary<PlannedOutsideConnection, string> notMade)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (notMade == null) throw new ArgumentNullException(nameof(notMade));
            var byFeature = notMade.GroupBy(p => p.Key.ReportFeature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
            string note = "the game made " + (plan.Connections.Count - notMade.Count).ToString(CultureInfo.InvariantCulture) + " of the "
                + plan.Connections.Count.ToString(CultureInfo.InvariantCulture) + " planned outside connections" + (notMade.Count == 0 ? string.Empty : "; not made: "
                + string.Join(", ", notMade.Values.GroupBy(r => r, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Count().ToString(CultureInfo.InvariantCulture) + " " + g.Key)));
            return new ImportReport(report.Layers.Select(layer => layer.Layer != Layer.OutsideConnections ? layer : new LayerReport(Layer.OutsideConnections,
                layer.Entries.Select(e => e.Outcome != Outcome.Skipped && byFeature.TryGetValue(e.Feature, out string? reason) ? new ReportEntry(Outcome.Skipped, e.Feature, reason) : e),
                layer.Notes.Append(note))));
        }
    }

    internal static class OutsideConnections
    {
        /// <summary>Endpoint ids of border ends start with this (still "map-edge:", so road-end Layers treat them as map-edge ends).</summary>
        public const string EndpointPrefix = "map-edge:oc:";

        /// <summary>
        /// The game's terrain bound: half the map size less half a heightmap cell
        /// (Game.Simulation.TerrainSystem.GetHeightData: offset by 0.5 / scale, a 4096 heightmap).
        /// </summary>
        public static double TerrainBound(double mapSizeMetres) => mapSizeMetres / 2 - mapSizeMetres / HeightmapResolution / 2;

        /// <summary>The playable heightmap's samples per side in the game.</summary>
        public const int HeightmapResolution = 4096;

        /// <summary>A border end raised more than this stops on the terrain bound (ticket #85).</summary>
        public const double RaisedElevationMetres = 0.5d;

        /// <summary>Furthest the plan carries a road on straight to reach the border.</summary>
        public const double MaxExtensionMetres = 40d;

        /// <summary>A road meeting the border at less than this angle (sine) runs along it and gets no connection.</summary>
        private const double MinCrossingSine = 0.3d;

        /// <summary>
        /// The piece trimmed or carried on straight so that its end on the border lies on the line the
        /// game's road tool snaps an end to (Game.Tools.NetToolSystem.HandleWorldSize: the terrain bound
        /// plus half the road's default width), that end renamed; or null with why not.
        /// </summary>
        public static (RoadSubmission? Piece, MapBorder Border, bool AtEnd, double Extended, string? Why) ToBorder(RoadSubmission s, double mapSizeMetres, double width, double insideLimit, int index)
        {
            static double Reach(RoadPoint p) => Math.Max(Math.Abs(p.X), Math.Abs(p.Z));
            bool startOut = Reach(s.Start) > insideLimit, endOut = Reach(s.End) > insideLimit;
            // Ticket #85: a raised end stops on the terrain bound itself, not half its width beyond it
            // (SF's way 48191417 ended 10 m past the map edge on the snap line and was refused as
            // exceeding the city limits). The game still connects a node outside the bound shrunk by
            // 0.1 m (Game.Net outside connections), so it keeps its connection.
            bool raisedEnd = (endOut ? s.EndElevationMetres : s.StartElevationMetres) > RaisedElevationMetres;
            double target = TerrainBound(mapSizeMetres) + (raisedEnd ? 0d : width / 2);
            if (startOut == endOut) return (null, default, false, 0, startOut ? "both of its ends lie at the map edge" : "it does not end at the map edge");
            // A road on a bridge may end on the border raised (the road tool allows it); one in a tunnel may not come up there.
            if (s.Level < 0) return (null, default, false, 0, "it leaves the map in a tunnel");
            bool atEnd = endOut;
            // Oriented so the border end is at t = 1.
            RoadPoint a = atEnd ? s.Start : s.End, b = atEnd ? s.Control1 : s.Control2, c = atEnd ? s.Control2 : s.Control1, d = atEnd ? s.End : s.Start;
            Func<double, RoadPoint> at = t => Bezier(a, b, c, d, t);
            const int n = 64;
            int first = -1;
            for (int i = 1; i <= n; i++) if (Reach(at(i / (double)n)) > target) { first = i; break; }
            RoadPoint ea, eb, ec, ed;
            double extended = 0, tEnd = 1;
            if (first > 0)
            {
                double lo = (first - 1) / (double)n, hi = first / (double)n;
                for (int k = 0; k < 50; k++) { double mid = (lo + hi) / 2; if (Reach(at(mid)) > target) hi = mid; else lo = mid; }
                (ea, eb, ec, ed) = Sub(a, b, c, d, hi);
                tEnd = hi;
            }
            else
            {
                (ea, eb, ec, ed) = (a, b, c, d);
            }
            // The border it leaves by and the exact end on its line.
            bool alongX = Math.Abs(ed.X) >= Math.Abs(ed.Z);
            double dx = ed.X - ec.X, dz = ed.Z - ec.Z, len = Math.Sqrt(dx * dx + dz * dz);
            if (len < 1e-6) { dx = ed.X - ea.X; dz = ed.Z - ea.Z; len = Math.Sqrt(dx * dx + dz * dz); }
            if (len < 1e-6) return (null, default, false, 0, "its end has no direction");
            double ux = dx / len, uz = dz / len;
            double across = alongX ? ux * Math.Sign(ed.X) : uz * Math.Sign(ed.Z);
            if (across < MinCrossingSine) return (null, default, false, 0, "it runs along the map edge instead of leaving the map");
            double reached = alongX ? Math.Abs(ed.X) : Math.Abs(ed.Z);
            double step = (target - reached) / across;
            // The source data is clipped at the map edge: carrying it on beyond the edge invents nothing on the map.
            double invented = (mapSizeMetres / 2 - reached) / across;
            if (invented > MaxExtensionMetres)
                return (null, default, false, 0, "its source data stops " + invented.ToString("0", CultureInfo.InvariantCulture) + " m short of the border");
            if (invented > 0) extended = invented;
            // Carry the end (and its control point, keeping the end direction) on to the border line.
            ec = new RoadPoint(ec.X + ux * step, ec.Z + uz * step);
            ed = alongX ? new RoadPoint(Math.Sign(ed.X) * target, ed.Z + uz * step) : new RoadPoint(ed.X + ux * step, Math.Sign(ed.Z) * target);
            MapBorder border = alongX ? (ed.X > 0 ? MapBorder.East : MapBorder.West) : (ed.Z > 0 ? MapBorder.North : MapBorder.South);
            string id = EndpointPrefix + index.ToString(CultureInfo.InvariantCulture);
            // Elevation and height run linear in the curve parameter: the trimmed end takes them at its parameter.
            double Lerp(double inner, double outer) => inner + (outer - inner) * tEnd;
            RoadSubmission piece = atEnd
                ? Copy(s, s.StartEndpoint, id, ea, eb, ec, ed, s.StartElevationMetres, Lerp(s.StartElevationMetres, s.EndElevationMetres), s.StartHeightMetres, Lerp(s.StartHeightMetres, s.EndHeightMetres))
                : Copy(s, id, s.EndEndpoint, ed, ec, eb, ea, Lerp(s.EndElevationMetres, s.StartElevationMetres), s.EndElevationMetres, Lerp(s.EndHeightMetres, s.StartHeightMetres), s.EndHeightMetres);
            return (piece, border, atEnd, extended, null);
        }

        /// <summary>The piece with its border end (and the control point next to it) moved by (dx, dz).</summary>
        internal static RoadSubmission Shifted(RoadSubmission s, bool atEnd, double dx, double dz) => atEnd
            ? Copy(s, s.StartEndpoint, s.EndEndpoint, s.Start, s.Control1, new RoadPoint(s.Control2.X + dx, s.Control2.Z + dz), new RoadPoint(s.End.X + dx, s.End.Z + dz),
                s.StartElevationMetres, s.EndElevationMetres, s.StartHeightMetres, s.EndHeightMetres)
            : Copy(s, s.StartEndpoint, s.EndEndpoint, new RoadPoint(s.Start.X + dx, s.Start.Z + dz), new RoadPoint(s.Control1.X + dx, s.Control1.Z + dz), s.Control2, s.End,
                s.StartElevationMetres, s.EndElevationMetres, s.StartHeightMetres, s.EndHeightMetres);

        private static RoadSubmission Copy(RoadSubmission s, string startId, string endId, RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d,
            double startElevation, double endElevation, double startHeight, double endHeight) =>
            new RoadSubmission(s.Feature, s.SourceId, s.PieceId, s.PrefabId, startId, endId, a, b, c, d, s.Name, s.PredictedRefusal)
            {
                TramTracks = s.TramTracks,
                Level = s.Level,
                StartElevationMetres = startElevation,
                EndElevationMetres = endElevation,
                StartHeightMetres = startHeight,
                EndHeightMetres = endHeight,
                Crossings = s.Crossings
            };

        private static RoadPoint Bezier(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, double t)
        {
            double u = 1 - t;
            double w0 = u * u * u, w1 = 3 * u * u * t, w2 = 3 * u * t * t, w3 = t * t * t;
            return new RoadPoint(w0 * a.X + w1 * b.X + w2 * c.X + w3 * d.X, w0 * a.Z + w1 * b.Z + w2 * c.Z + w3 * d.Z);
        }

        // The part [0, t] of the curve (de Casteljau).
        private static (RoadPoint, RoadPoint, RoadPoint, RoadPoint) Sub(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, double t)
        {
            RoadPoint L(RoadPoint p, RoadPoint q) => new RoadPoint(p.X + (q.X - p.X) * t, p.Z + (q.Z - p.Z) * t);
            RoadPoint ab = L(a, b), bc = L(b, c), cd = L(c, d), abc = L(ab, bc), bcd = L(bc, cd), m = L(abc, bcd);
            return (a, ab, abc, m);
        }
    }
}
