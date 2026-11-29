using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>A pre-ticket merge and the roads it directly changes.</summary>
    internal sealed class HighwayMerge
    {
        public HighwayMerge(bool raised, IEnumerable<RoadSubmission> corridor, IEnumerable<RoadSubmission> neighbours,
            RoadPoint start, RoadPoint end)
        {
            RoadSubmission[] ways = corridor.ToArray();
            Sources = new HashSet<string>(ways.Select(s => s.SourceId), StringComparer.Ordinal);
            Junctions = new HashSet<string>(ways.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            Affected = new HashSet<string>(Sources.Concat(neighbours.Select(s => s.SourceId)), StringComparer.Ordinal);
            Start = start; End = end; Raised = raised;
        }

        public HashSet<string> Sources { get; }
        public HashSet<string> Affected { get; }
        public HashSet<string> Junctions { get; }
        public RoadPoint Start { get; }
        public RoadPoint End { get; }
        public bool Raised { get; }

        public bool Near(RoadPoint at, double reach)
        {
            double x = End.X - Start.X, z = End.Z - Start.Z, length = x * x + z * z;
            double t = length == 0 ? 0 : Math.Max(0, Math.Min(1, ((at.X - Start.X) * x + (at.Z - Start.Z) * z) / length));
            return Distance(at, new RoadPoint(Start.X + x * t, Start.Z + z * t)) <= reach;
        }

        public bool SameStretch(HighwayMerge other) => Raised == other.Raised && Sources.SetEquals(other.Sources)
            && (Distance(Start, other.Start) <= 2 && Distance(End, other.End) <= 2
                || Distance(Start, other.End) <= 2 && Distance(End, other.Start) <= 2);

        internal static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }

    internal sealed class HighwayFallback
    {
        private readonly IReadOnlyList<(HighwayMerge Merge, string Reason, bool Grade)>? _selection;
        internal HighwayFallback(IReadOnlyList<(HighwayMerge Merge, string Reason, bool Grade)>? selection = null)
        { _selection = selection; }

        internal List<HighwayMerge> Merges { get; } = new List<HighwayMerge>();

        // Discover using the legacy merger. On the real retry, unrelated highways are still ineligible.
        internal bool Includes(string source) => _selection == null || _selection.Any(p => p.Merge.Sources.Contains(source));
        internal bool TryUse(HighwayMerge merge, out string? reason)
        {
            reason = null;
            if (_selection == null) return true;
            foreach (var choice in _selection)
                if (choice.Merge.SameStretch(merge)) { reason = choice.Reason; return true; }
            return false;
        }

        internal static bool HasProblem(RoadsPlan plan, IEnumerable<ReportEntry> report) =>
            plan.ClearanceConflicts.Count > 0 || plan.Submissions.Any(TooSteep) || report.Any(BlockedApproach);

        internal static List<(HighwayMerge Merge, string Reason, bool Grade)> Select(RoadsPlan separate, RoadsPlan merged,
            IEnumerable<HighwayMerge> candidates, IEnumerable<RoadSubmission> mapped, IReadOnlyList<ReportEntry> separateReport)
        {
            const double approachReach = 120; // Include adjoining approaches whose height is set by the deck.
            var oldByPair = merged.ClearanceConflicts.ToLookup(c => Pair(c.Upper, c.Lower));
            var newConflicts = separate.ClearanceConflicts.Where(c => !oldByPair[Pair(c.Upper, c.Lower)]
                .Any(o => HighwayMerge.Distance(c.At, o.At) <= 12)).ToArray();
            var oldSteep = merged.Submissions.Where(TooSteep).ToLookup(p => p.SourceId);
            var newSteep = separate.Submissions.Where(TooSteep).Where(p => !oldSteep[p.SourceId]
                .Any(o => HighwayMerge.Distance(Mid(p), Mid(o)) <= 25)).ToArray();
            var blockedFeatures = new HashSet<string>(separateReport.Where(BlockedApproach).Select(e => e.Feature), StringComparer.Ordinal);
            var blockedPortals = mapped.Where(p => blockedFeatures.Contains(p.Feature))
                .SelectMany(p => new[] { (Id: p.StartEndpoint, Source: p.SourceId, Start: true), (Id: p.EndEndpoint, Source: p.SourceId, Start: false) })
                .ToLookup(p => p.Id);
            var selected = new List<(HighwayMerge, string, bool)>();
            foreach (var candidate in candidates)
            {
                var conflict = newConflicts.FirstOrDefault(c => candidate.Near(c.At, approachReach)
                    && (candidate.Affected.Contains(c.Upper.SourceId) || candidate.Affected.Contains(c.Lower.SourceId)));
                var steep = newSteep.FirstOrDefault(p => candidate.Affected.Contains(p.SourceId) && candidate.Near(Mid(p), approachReach));
                // Opposite tunnel approaches can both fail before producing any submission.
                // The older merged deck connects their bridge approaches without either tunnel.
                string[] portals = Array.Empty<string>();
                if (conflict == null && steep == null && candidate.Raised)
                {
                    var ends = candidate.Junctions.SelectMany(id => blockedPortals[id]).ToArray();
                    string? first = ends.FirstOrDefault(p => p.Start).Source;
                    string? last = ends.FirstOrDefault(p => !p.Start && p.Source != first).Source;
                    if (first != null && last != null) portals = new[] { first, last };
                }
                if (conflict == null && steep == null && portals.Length < 2) continue;
                string reason = conflict != null
                    ? FormattableString.Invariant($"kept the pre-ticket merge at {candidate.Start} to clear {conflict.Upper.SourceId} over {conflict.Lower.SourceId} ({conflict.GapMetres:0.0} m with separate decks)")
                    : steep != null ? "kept the pre-ticket merge at " + candidate.Start + " because separating the decks makes " + steep.SourceId + " steeper than the game's 20% limit"
                    : "kept the pre-ticket merge at " + candidate.Start + " to connect the bridge approaches without the over-grade tunnels " + string.Join(" and ", portals);
                selected.Add((candidate, reason, steep != null || portals.Length == 2));
            }
            return selected;

            static RoadPoint Mid(RoadSubmission p) => RoadsFinish.PointAt(p, 0.5);
            static (string, string) Pair(RoadSubmission a, RoadSubmission b) => string.CompareOrdinal(a.SourceId, b.SourceId) < 0
                ? (a.SourceId, b.SourceId) : (b.SourceId, a.SourceId);
        }

        private static bool TooSteep(RoadSubmission p) => p.Level != 0 && Math.Abs(p.EndHeightMetres - p.StartHeightMetres) > Bridges.GameSteepestGrade * RoadsFinish.LengthOf(p) + 1e-6;

        private static bool BlockedApproach(ReportEntry e) => e.Outcome == Outcome.Skipped
            && e.Reason.StartsWith("the tunnel was not built: too steep:", StringComparison.Ordinal)
            && e.Reason.Contains("is raised on a bridge or its ramp");
    }
}
