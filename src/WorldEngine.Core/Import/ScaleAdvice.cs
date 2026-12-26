using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The Import scale recommended for a place, from its downloaded roads (scale study, 2026-11-26).
    /// The Import scale stretches positions while road widths and minimum piece lengths stay fixed,
    /// so at a larger scale fewer street pieces are too short for the game; the map then shows less
    /// of the place. Every source street piece between two junctions needs the scale at which it is
    /// as long as the game's shortest piece of its road type with roads at both ends
    /// (<see cref="RoadsCleanup.ConnectedMinimumMeters"/> over its real length). The recommendation is
    /// the smallest of <see cref="Steps"/> at which at most <see cref="AcceptableShortShare"/> of those
    /// pieces are still too short; a place that does not get there by the largest step (a dense
    /// street grid) gets the largest step with a note saying how many stay too short.
    /// </summary>
    public sealed class ScaleAdvice
    {
        /// <summary>The scales recommended from: the panel's steps from 1:1 to 150%.</summary>
        public static readonly IReadOnlyList<double> Steps = new[] { 1d, 1.1d, 1.2d, 1.3d, 1.5d };

        /// <summary>
        /// The largest share of street pieces between junctions that may stay shorter than the game
        /// allows at the recommended scale. Calibrated on the study's four places (14.3 km, Everything):
        /// Davis 10.4% at 1:1 and 8.7% at 110%; San Francisco 11.0% at 110% and 9.3% at 120%; Amsterdam
        /// 11.8% and Monaco 14.0% still at 150%. In the game San Francisco forced 3.9% of its roads at
        /// 100% and 1.6% at 150%.
        /// </summary>
        public const double AcceptableShortShare = 0.10d;

        // The scale each piece needs, ascending (infinity for a piece of no length).
        private readonly double[] _needed;

        private ScaleAdvice(double[] needed)
        {
            _needed = needed;
            Array.Sort(_needed);
            Scale = Steps.FirstOrDefault(s => ShortShare(s) <= AcceptableShortShare);
            DenseGrid = Scale == 0d;
            if (DenseGrid) Scale = Steps[Steps.Count - 1];
        }

        /// <summary>The recommended scale, one of <see cref="Steps"/>.</summary>
        public double Scale { get; }

        /// <summary>True when even the largest step leaves more than <see cref="AcceptableShortShare"/> of the pieces too short.</summary>
        public bool DenseGrid { get; }

        /// <summary>How many street pieces between two junctions were measured.</summary>
        public int Pieces => _needed.Length;

        /// <summary>
        /// The real-world length in metres of every road piece (split at each shared node, not only
        /// between junctions) whose middle lies within the measured area and whose way gets a road
        /// type; 0 for a recommendation made from bare pieces. The time estimate before an Import
        /// (ticket #93) works from it: an Import plans about 14 road pieces per kilometre of road.
        /// </summary>
        public double RoadMetres { get; private set; }

        /// <summary>
        /// What was measured, for example "Streets, the game's own roads, 14.3 km area"; empty for a
        /// recommendation made from bare pieces (<see cref="FromPieces"/>). The recommendation depends on
        /// the Detail level, the road types and the area, so the panel's suggestion (the 1:1 area, the
        /// road types known before an Import) and an Import's report line can differ.
        /// </summary>
        public string MeasuredWith { get; private set; } = string.Empty;

        /// <summary>The share (0 to 1) of the measured pieces that are shorter than the game allows at a scale; never rises with the scale.</summary>
        public double ShortShare(double scale)
        {
            // The first piece needing more than this scale; every piece from there on is too short.
            int lo = 0, hi = _needed.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (_needed[mid] > scale) hi = mid; else lo = mid + 1;
            }
            return (_needed.Length - lo) / (double)_needed.Length;
        }

        /// <summary>The share of the 1:1 area the map shows at a scale.</summary>
        public static double AreaShare(double scale) => 1d / (scale * scale);

        /// <summary>
        /// The recommendation from each piece's real length (metres) and its road type's shortest
        /// piece with roads at both ends (CS2 metres); null when there is no piece.
        /// </summary>
        public static ScaleAdvice? FromPieces(IEnumerable<(double RealMetres, double MinimumMetres)> pieces)
        {
            if (pieces == null) throw new ArgumentNullException(nameof(pieces));
            double[] needed = pieces.Select(p => p.RealMetres > 0d ? p.MinimumMetres / p.RealMetres : double.PositiveInfinity).ToArray();
            return needed.Length == 0 ? null : new ScaleAdvice(needed);
        }

        /// <summary>
        /// The recommendation from a road graph in real-world metres (<see cref="RoadsPlan.SourceGraph"/>):
        /// every edge between two nodes where three or more edges meet, whose middle lies within the
        /// map and whose way gets a road type.
        /// </summary>
        internal static ScaleAdvice? Measure(CanonicalTransportGraph graph, Func<long, RoadType?> typeOfWay, double realHalfWidthMetres,
            DetailLevel detail, bool roadBuilderTypes)
        {
            ScaleAdvice? advice = MeasurePieces(graph, typeOfWay, realHalfWidthMetres);
            if (advice != null)
                advice.MeasuredWith = DetailName(detail) + ", " + (roadBuilderTypes ? "Road Builder roads and the game's own roads" : "the game's own roads") + ", "
                    + Kilometres(2d * realHalfWidthMetres) + " area";
            return advice;
        }

        private static string DetailName(DetailLevel detail) => detail switch
        {
            DetailLevel.MainRoads => "Main roads",
            DetailLevel.Streets => "Streets",
            _ => "Everything",
        };

        private static ScaleAdvice? MeasurePieces(CanonicalTransportGraph graph, Func<long, RoadType?> typeOfWay, double realHalfWidthMetres)
        {
            var degree = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (TransportGraphEdge e in graph.Edges)
            {
                degree[e.FromNodeId] = degree.TryGetValue(e.FromNodeId, out int a) ? a + 1 : 1;
                degree[e.ToNodeId] = degree.TryGetValue(e.ToNodeId, out int b) ? b + 1 : 1;
            }
            var pieces = new List<(double, double)>();
            var minimum = new Dictionary<long, double?>();
            double roadMetres = 0d;
            foreach (TransportGraphEdge e in graph.Edges)
            {
                if (e.Shape.Count < 2) continue;
                var middle = e.Shape[e.Shape.Count / 2].Coordinate;
                if (Math.Abs(middle.X) > realHalfWidthMetres || Math.Abs(middle.Z) > realHalfWidthMetres) continue;
                if (!minimum.TryGetValue(e.SourceWayId, out double? min))
                    minimum.Add(e.SourceWayId, min = typeOfWay(e.SourceWayId) is RoadType type ? RoadsCleanup.ConnectedMinimumMeters(type) : (double?)null);
                if (min == null) continue;
                double length = 0d;
                for (int i = 1; i < e.Shape.Count; i++)
                {
                    double dx = e.Shape[i].Coordinate.X - e.Shape[i - 1].Coordinate.X, dz = e.Shape[i].Coordinate.Z - e.Shape[i - 1].Coordinate.Z;
                    length += Math.Sqrt(dx * dx + dz * dz);
                }
                roadMetres += length;
                if (degree[e.FromNodeId] < 3 || degree[e.ToNodeId] < 3) continue;
                pieces.Add((length, min.Value));
            }
            ScaleAdvice? advice = FromPieces(pieces);
            if (advice != null) advice.RoadMetres = roadMetres;
            return advice;
        }

        /// <summary>
        /// Downloads the OpenStreetMap roads of the 1:1 area around the request's centre (whatever
        /// its scale) and recommends a scale from them, before any Import. Uses the request's map
        /// size, road catalogue, Detail level and road download budget. Null when the roads could not
        /// be downloaded (then <paramref name="failure"/> says why) or no street piece lies between
        /// two junctions. An Import at a larger scale can reuse this download from the cache
        /// (<see cref="DownloadedSourceData"/> answers a smaller road area from a larger one).
        /// </summary>
        public static async Task<(ScaleAdvice? Advice, string Failure)> SuggestAsync(ImportRequest request, ISourceData source, IProgress<string>? progress, CancellationToken token)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (request.RoadCatalogue == null) return (null, "the game's road catalogue was not available");
            try
            {
                ScaleAdvice? advice = await RoadsLayer.SuggestScaleAsync(request, source, progress, token).ConfigureAwait(false);
                return (advice, advice == null ? "no street piece between two junctions was found" : string.Empty);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (RoadsLayer.RoadDownloadException ex) { return (null, ex.Message); }
            catch (System.IO.IOException ex) { return (null, ex.Message); }
        }

        /// <summary>
        /// One line for the Import report, for example "Recommended scale for this place: 120%. At
        /// 100% about 13% of street pieces between junctions are shorter than the game allows; at 120%
        /// 9%. The map would show 11.9 km instead of 14.3 km across (69% of the area). Measured with
        /// Everything, the game's own roads, 14.3 km area." ASCII only, like the rest of the report.
        /// </summary>
        /// <param name="mapSizeMetres">The playable width in CS2 metres.</param>
        public string ReportLine(double mapSizeMetres)
        {
            string line = "Recommended scale for this place: " + Label(Scale) + ". ";
            string atOne = Percent(ShortShare(1d)) + " of street pieces between junctions are shorter than the game allows";
            string measured = MeasuredWith.Length == 0 ? string.Empty : " Measured with " + MeasuredWith + ".";
            if (Scale == 1d) return line + "About " + atOne + " at 1:1, few enough; larger scales would show less of the place." + measured;
            string across = " The map would show " + Kilometres(mapSizeMetres / Scale) + " instead of " + Kilometres(mapSizeMetres) + " across ("
                + Percent(AreaShare(Scale)) + " of the area).";
            if (DenseGrid)
                return line + "A dense street grid: at 100% about " + atOne + ", and even at " + Label(Scale) + " " + Percent(ShortShare(Scale)) + " are." + across + measured;
            return line + "At 100% about " + atOne + "; at " + Label(Scale) + " " + Percent(ShortShare(Scale)) + "." + across + measured;
        }

        /// <summary>
        /// The panel's short line, ASCII only (the game font has no dash), for example "Suggested 120%
        /// (Streets, the game's own roads, 14.3 km area): 15% of street pieces too short at 100%, 9% at 120%."
        /// The report line has the details.
        /// </summary>
        public string PanelLine()
        {
            string with = MeasuredWith.Length == 0 ? string.Empty : " (" + MeasuredWith + ")";
            string atOne = Percent(ShortShare(1d)) + " of street pieces too short at 100%";
            if (Scale == 1d) return "Suggested 1:1 (100%)" + with + ": " + atOne + ".";
            if (DenseGrid) return "Suggested " + Label(Scale) + with + ", a dense street grid: " + atOne + ", still " + Percent(ShortShare(Scale)) + " at " + Label(Scale) + ".";
            return "Suggested " + Label(Scale) + with + ": " + atOne + ", " + Percent(ShortShare(Scale)) + " at " + Label(Scale) + ".";
        }

        /// <summary>"1:1 (100%)" or "120%".</summary>
        public static string Label(double scale) => scale == 1d ? "1:1 (100%)" : Percent(scale);

        private static string Percent(double share) => (share * 100d).ToString("0", CultureInfo.InvariantCulture) + "%";

        private static string Kilometres(double metres) => (metres / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " km";
    }
}
