using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    internal static class HighwayScores
    {
        internal static string Measure(RoadsPlan plan, IReadOnlyDictionary<string, CarriagewayFacts> facts,
            RoadCatalogue catalogue, IReadOnlyList<string> mergeReasons, HashSet<(string Source, string Piece)> sourcePieces, Action<string>? trace)
        {
            var types = catalogue.Types.ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            var highway = plan.Submissions.Where(s => facts.TryGetValue(s.SourceId, out var f) && f.Highway).ToArray();
            bool Ramp(RoadSubmission s) => facts[s.SourceId].Link;
            var ends = highway.SelectMany(s => new[] { (Id: s.StartEndpoint, Road: s), (Id: s.EndEndpoint, Road: s) })
                .ToLookup(e => e.Id, e => e.Road, StringComparer.Ordinal);
            var joins = new HashSet<string>(ends.Where(g => g.Any(Ramp) && g.Any(s => !Ramp(s))).Select(g => g.Key), StringComparer.Ordinal);
            var overlap = new Dictionary<(RoadSubmission Ramp, RoadSubmission Main), double>();
            int close = 0;
            foreach (string join in joins)
            {
                RoadSubmission[] ramps = ends[join].Where(Ramp).Distinct().ToArray();
                close += ramps.Length - 1;
                foreach (RoadSubmission main in ends[join].Where(s => !Ramp(s)))
                {
                    bool forward = main.StartEndpoint == join;
                    double span = 0;
                    foreach (RoadSubmission s in Walk(main, join, ramp: false, limit: 250))
                    {
                        span += RoadsFinish.LengthOf(s);
                        string far = forward ? s.EndEndpoint : s.StartEndpoint;
                        if (!joins.Contains(far)) continue;
                        if (forward && span + 0.05 < RoadsCleanup.ConnectedMinimumMeters(types[main.PrefabId])) close++;
                        break;
                    }
                    foreach (RoadSubmission s in Walk(main, join, ramp: false, limit: 250))
                        foreach (RoadSubmission ramp in ramps)
                            foreach (RoadSubmission r in Walk(ramp, join, ramp: true, limit: 250))
                            {
                                if (s.Level != r.Level) continue;
                                double metres = StreetScores.ParallelOverlapMetres(r, s, types[r.PrefabId].WidthMeters, types[s.PrefabId].WidthMeters);
                                if (metres > 0) overlap[(r, s)] = metres;
                            }
                }
            }
            sourcePieces.ExceptWith(highway.Select(s => (s.SourceId, s.PieceId)));
            if (trace != null)
                foreach (var p in overlap.OrderByDescending(p => p.Value).Take(60))
                    trace(FormattableString.Invariant($"highway overlap {p.Key.Ramp.SourceId} / {p.Key.Main.SourceId} at {p.Key.Ramp.Start} -> {p.Key.Ramp.End}, {p.Value:0.0} m"));
            return FormattableString.Invariant($"Highway scores (plan): carriageway pairs merged {mergeReasons.Count}, close ramp joins {close}, ramp overlap {overlap.Values.Sum():0.0} m, source pieces without a submission {sourcePieces.Count}, pairs kept merged: {mergeReasons.Count}")
                + (mergeReasons.Count == 0 ? "" : ". " + string.Join(". ", mergeReasons.GroupBy(reason => reason).Select(g => $"{g.Count()} × {g.Key}")));

            IEnumerable<RoadSubmission> Walk(RoadSubmission first, string at, bool ramp, double limit)
            {
                bool forward = first.StartEndpoint == at;
                var seen = new HashSet<RoadSubmission>();
                var road = first;
                double length = 0;
                while (seen.Add(road))
                {
                    yield return road;
                    length += RoadsFinish.LengthOf(road);
                    if (length >= limit) break;
                    at = forward ? road.EndEndpoint : road.StartEndpoint;
                    var next = ends[at].Where(s => s != road && Ramp(s) == ramp && (forward ? s.StartEndpoint : s.EndEndpoint) == at).Take(2).ToArray();
                    if (next.Length != 1) break;
                    road = next[0];
                }
            }
        }
    }
}
