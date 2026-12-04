using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Turn channels: a short one-way slip road (OpenStreetMap primary_link, secondary_link or
    /// tertiary_link) that cuts the corner of a junction, from one of its arms to another. In CS2
    /// it would be a full road hugging the corner, overlapping both arms and the junction, which
    /// the game refuses or builds tangled; the junction itself carries the turn. Such a channel is
    /// left out and its road reported approximated. Motorway and trunk ramps are never touched.
    /// Runs once, first in the clean-up, so the junction and divided-road rules see the junction
    /// without its channels.
    /// </summary>
    internal static class TurnChannels
    {
        /// <summary>Both ends of a channel lie within this of the junction it bypasses.</summary>
        public const double ReachMeters = 80d;
        /// <summary>Longer slip roads are real roads, not turn channels.</summary>
        public const double MaximumLengthMeters = 150d;
        /// <summary>A channel bypasses the corner: it passes the junction at least this far away.</summary>
        public const double ClearanceMeters = 5d;
        public const string Reason = "a turn channel cutting the corner of a junction was left out; the junction itself carries the turn";

        public static List<(RoadSubmission Road, RoadTypeChoice Choice)> Absorb(IReadOnlyList<(RoadSubmission Road, RoadTypeChoice Choice)> pieces,
            IReadOnlyDictionary<string, CarriagewayFacts>? facts, List<ReportEntry> report, out int absorbed,
            HashSet<string>? restrictedJunctions = null, HashSet<string>? viaWays = null)
        {
            absorbed = 0;
            if (facts == null) return pieces.ToList();
            var ends = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            var position = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            var oneWay = new HashSet<RoadSubmission>();
            foreach ((RoadSubmission s, RoadTypeChoice choice) in pieces)
            {
                Add(ends, s.StartEndpoint, s); Add(ends, s.EndEndpoint, s);
                position[s.StartEndpoint] = s.Start; position[s.EndEndpoint] = s.End;
                if (choice.Best.OneWay) oneWay.Add(s);
            }

            var removed = new HashSet<string>(StringComparer.Ordinal);
            foreach (IGrouping<string, (RoadSubmission Road, RoadTypeChoice Choice)> road in pieces.GroupBy(p => p.Road.SourceId, StringComparer.Ordinal))
            {
                if (!facts.TryGetValue(road.Key, out CarriagewayFacts? f) || !f.Link || f.Class < RoadClass.Primary) continue;
                RoadSubmission[] channel = road.Select(p => p.Road).ToArray();
                if (!channel.All(oneWay.Contains) || viaWays?.Contains(road.Key) == true) continue;
                if (channel.Sum(Length) > MaximumLengthMeters) continue;
                var own = new HashSet<RoadSubmission>(channel);
                string[] tips = channel.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(x => x, StringComparer.Ordinal)
                    .Where(g => g.Count() == 1).Select(g => g.Key).ToArray();
                if (tips.Length != 2) continue;
                string from = tips[0], to = tips[1];
                if (channel.Any(s => s.EndEndpoint == from)) (from, to) = (to, from);
                if (channel.Any(s => s.EndEndpoint == from || s.StartEndpoint == to)
                    || channel.Any(s => restrictedJunctions?.Contains(s.StartEndpoint) == true
                        || restrictedJunctions?.Contains(s.EndEndpoint) == true)) continue;
                // Each end lies on a through road (two pieces that are not themselves links): removing the
                // channel leaves no dead end and strands no other link.
                if (tips.Any(t => ends[t].Count(s => !own.Contains(s) && !(facts.TryGetValue(s.SourceId, out CarriagewayFacts? g) && g.Link)) < 2)) continue;
                // Another road joins the channel along its way (a driveway off a slip road): the channel is that road's
                // only way out, so it stays (2026-12-02: 3rd Street at Lane Street in San Francisco, where the service
                // road was left as a dead end lying on 3rd Street).
                if (channel.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Where(id => !tips.Contains(id)).Any(id => ends[id].Any(s => !own.Contains(s)))) continue;
                RoadPoint[] samples = channel.SelectMany(s => Enumerable.Range(0, 9).Select(i => Evaluate(s, i / 8d))).ToArray();
                bool bypasses = Reachable(from, own, ends, oneWay, restrictedJunctions, viaWays, backwards: false)
                    .Where(id => !tips.Contains(id) && ends[id].Count(s => !own.Contains(s)) >= 3)
                    .Where(id => tips.All(t => Distance(position[t], position[id]) <= ReachMeters))
                    .Where(id => samples.All(p => Distance(p, position[id]) >= ClearanceMeters))
                    .Intersect(Reachable(to, own, ends, oneWay, restrictedJunctions, viaWays, backwards: true), StringComparer.Ordinal).Any();
                if (!bypasses) continue;
                removed.Add(road.Key);
                absorbed++;
                // Later channels see the junction without this one (two channels must not strand a road between them).
                foreach (RoadSubmission s in channel) { ends[s.StartEndpoint].Remove(s); ends[s.EndEndpoint].Remove(s); }
            }
            if (removed.Count == 0) return pieces.ToList();

            var features = new HashSet<string>(pieces.Where(p => removed.Contains(p.Road.SourceId)).Select(p => p.Road.Feature), StringComparer.Ordinal);
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (!features.Contains(e.Feature) || e.Outcome == Outcome.Skipped) continue;
                report[i] = new ReportEntry(Outcome.Approximated, e.Feature, e.Reason.Length == 0 ? Reason : e.Reason + "; " + Reason, e.Count);
            }
            return pieces.Where(p => !removed.Contains(p.Road.SourceId)).ToList();
        }

        // Walk the arrivals into the junction and the departures from it independently.
        private static IEnumerable<string> Reachable(string from, HashSet<RoadSubmission> own,
            Dictionary<string, List<RoadSubmission>> ends, HashSet<RoadSubmission> oneWay,
            HashSet<string>? restrictedJunctions, HashSet<string>? viaWays, bool backwards)
        {
            var frontier = new List<(string Id, double Travelled)> { (from, 0) };
            for (int hop = 0; hop < 3; hop++)
            {
                var next = new List<(string, double)>();
                foreach ((string id, double travelled) in frontier)
                {
                    foreach (RoadSubmission s in ends[id])
                    {
                        if (own.Contains(s) || viaWays?.Contains(s.SourceId) == true
                            || (oneWay.Contains(s) && (backwards ? s.EndEndpoint : s.StartEndpoint) != id)) continue;
                        string other = s.StartEndpoint == id ? s.EndEndpoint : s.StartEndpoint;
                        double t = travelled + Length(s);
                        if (t > 1.5 * ReachMeters || restrictedJunctions?.Contains(other) == true) continue;
                        yield return other;
                        next.Add((other, t));
                    }
                }
                frontier = next;
            }
        }

        private static void Add(Dictionary<string, List<RoadSubmission>> d, string id, RoadSubmission s)
        {
            if (!d.TryGetValue(id, out List<RoadSubmission>? list)) d.Add(id, list = new List<RoadSubmission>());
            list.Add(s);
        }

        private static double Length(RoadSubmission s)
        {
            double l = 0;
            RoadPoint p = s.Start;
            for (int i = 1; i <= 16; i++) { RoadPoint q = Evaluate(s, i / 16d); l += Distance(p, q); p = q; }
            return l;
        }

        private static RoadPoint Evaluate(RoadSubmission s, double t)
        {
            double u = 1 - t, w0 = u * u * u, w1 = 3 * u * u * t, w2 = 3 * u * t * t, w3 = t * t * t;
            return new RoadPoint(w0 * s.Start.X + w1 * s.Control1.X + w2 * s.Control2.X + w3 * s.End.X, w0 * s.Start.Z + w1 * s.Control1.Z + w2 * s.Control2.Z + w3 * s.End.Z);
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
