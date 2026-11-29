using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>Matches an actual lane warning to evidence in this Import's road plan and refusals.</summary>
    public sealed class RoadWarningPlan
    {
        private readonly RoadsPlan _plan;
        private readonly ILookup<string, RoadSubmission> _pieces;
        private readonly ILookup<string, (RoadSubmission Piece, bool Start)> _planned, _refused;
        private readonly Lazy<ILookup<long, TransportWay>> _source;

        public RoadWarningPlan(RoadsPlan plan, IEnumerable<RoadRefusal> refused)
        {
            _plan = plan;
            _pieces = plan.Submissions.ToLookup(p => p.PieceId, StringComparer.Ordinal);
            _planned = Ends(plan.Submissions);
            _refused = Ends(refused.Select(r => r.Submission));
            _source = new Lazy<ILookup<long, TransportWay>>(() => (plan.SourceDataset?.Ways ?? Array.Empty<TransportWay>())
                .Where(w => (w.Semantics.Modes & TransportModeClass.MotorRoad) != 0)
                .SelectMany(w => w.OrderedNodeIds.Distinct().Select(id => (id, w))).ToLookup(n => n.id, n => n.w));
        }

        public string Cause(IEnumerable<string> pieceIds, RoadPoint at, bool needsArrival, bool track, int compatibleEnds,
            int sameDirectionEnds, int incompatibleEnds, bool replacedEdge, double mapSize, int ownerLaneEnds = 0)
        {
            if (mapSize > 0 && Math.Max(Math.Abs(at.X), Math.Abs(at.Z)) >= mapSize / 2 - 12d) return "at the map edge";
            var owners = pieceIds.SelectMany(id => _pieces[id]).ToArray();
            var nearby = owners.SelectMany(p => new[] { (Piece: p, Start: true), (Piece: p, Start: false) })
                .Where(p => Distance(p.Start ? p.Piece.Start : p.Piece.End, at) <= 4d).ToArray();
            if (compatibleEnds == 0)
            {
                foreach (var end in nearby)
                {
                    string node = Endpoint(end);
                    if (_refused[node].Any(p => p.Piece != end.Piece && CanConnect(p))) return "a continuing stretch was refused";
                    if (_planned[node].Any(p => p.Piece != end.Piece && CanConnect(p))) return "a planned continuation is missing at the built junction";
                }
                foreach (RoadSubmission owner in owners)
                    if (owner.RetryParts.Any(part => (_refused[part.StartEndpoint].Any() && Distance(part.Start, at) <= 4d)
                        || (_refused[part.EndEndpoint].Any() && Distance(part.End, at) <= 4d))) return "a continuing stretch was refused";
                if (incompatibleEnds > 0) return "the continuing lane types are incompatible";
                if (sameDirectionEnds > 0) return track ? "track arms point the same way" : "all car arms point the same way";
                if (replacedEdge && nearby.Length == 0 && owners.Any(p => ErrorBlame.DistanceToPiece(p, at.X, at.Z) <= 2d))
                    return "a replacement edge ends inside the planned course";
                if (!track)
                    foreach (string endpoint in nearby.Select(Endpoint).Distinct(StringComparer.Ordinal))
                        if (SourceContinues(endpoint, needsArrival) is bool continues)
                            return continues ? "a mapped continuation is missing" : "the mapped road ends here in this direction";
            }
            if (compatibleEnds > 0 && compatibleEnds < ownerLaneEnds) return "the continuing arm has fewer compatible lanes";
            return track ? "the generated track lane has no connection" : "the generated road lane has no connection";

            bool CanConnect((RoadSubmission Piece, bool Start) end)
            {
                var directions = track
                    ? ((end.Piece.TramTracks & RoadTramTracks.Forward) != 0, (end.Piece.TramTracks & RoadTramTracks.Backward) != 0)
                    : _plan.AlternativePlanner?.TravelDirections(end.Piece) ?? default;
                return end.Start == needsArrival ? directions.Item2 : directions.Item1;
            }
        }

        private bool? SourceContinues(string endpoint, bool arrival)
        {
            const string prefix = "osm:node:";
            if (!endpoint.StartsWith(prefix, StringComparison.Ordinal)) return null;
            int colon = endpoint.IndexOf(':', prefix.Length);
            if (colon < 0 || !long.TryParse(endpoint.Substring(prefix.Length, colon - prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out long id) || !_source.Value.Contains(id)) return null;
            foreach (TransportWay way in _source.Value[id])
            {
                var direction = way.Semantics.Oneway;
                bool forward = direction != TransportOnewayDirection.Reverse;
                bool backward = direction != TransportOnewayDirection.Forward
                    && (direction != TransportOnewayDirection.Unspecified || way.Semantics.Highway != "motorway");
                for (int i = 0; i < way.OrderedNodeIds.Count; i++)
                    if (way.OrderedNodeIds[i] == id && ((i > 0 && (arrival ? forward : backward))
                        || (i + 1 < way.OrderedNodeIds.Count && (arrival ? backward : forward)))) return true;
            }
            return false;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => StreetScores.Distance(a, b);
        private static string Endpoint((RoadSubmission Piece, bool Start) end) => end.Start ? end.Piece.StartEndpoint : end.Piece.EndEndpoint;

        private static ILookup<string, (RoadSubmission Piece, bool Start)> Ends(IEnumerable<RoadSubmission> pieces) =>
            pieces.SelectMany(p => new[] { (Piece: p, Start: true), (Piece: p, Start: false) }).ToLookup(Endpoint, StringComparer.Ordinal);
    }
}
