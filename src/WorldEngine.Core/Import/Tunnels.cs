using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Tunnels in the Roads Layer: every run of tunnel pieces (OpenStreetMap tunnel=* other than a
    /// building passage, a road on a negative layer, or location=underground) is planned by the
    /// bridges' machinery mirrored downward (<see cref="Bridges"/>): its road surface follows the
    /// straight line between its portals, lowered where it must stay under the ground, water or roads
    /// above it, and its portals ramp down the approach roads (open cuts) within the same grade limits,
    /// approach roads shared by several tunnels carrying the lower envelope. Tunnels are planned after
    /// the bridges, shallowest level first, so a layer -2 tunnel passes under a layer -1 tunnel.
    /// </summary>
    /// <remarks>
    /// What the game does with it (CS2 1.6.4f1 Game.dll, read-only; see the overhaul notes, roads.md):
    /// NetCompositionHelpers.GetElevationFlags gives an edge the Tunnel composition when at its start,
    /// middle and end the lower edge side is at least 2 x m_ElevationLimit (8 m for roads) below the
    /// terrain and at one of them both sides are 3 x m_ElevationLimit (12 m) below; between 4 m and that
    /// it is Lowered (an open cut with retaining walls). ValidationHelpers.CheckSurface skips the
    /// InWater check for Tunnel compositions, so a tunnel may pass under a river or the sea; an open
    /// cut may not. CourseSplitSystem keeps a course whose end elevation is 4 m or more below the
    /// terrain at or under the straight line between its end heights (and at the shallower end's
    /// depth under any dip in the terrain), ignoring water.
    /// </remarks>
    public static class Tunnels
    {
        /// <summary>
        /// The tunnel's road surface below the ground (the lowest point across its width), below the
        /// bed of water above it and below the road surface of a road above it: 0.5 m more than the
        /// 12 m at which the game builds a road as a tunnel (3 x NetGeometryData.m_ElevationLimit).
        /// Portal ramps on the approach roads descend to it within the bridges' grade limits.
        /// </summary>
        public const double DepthMetres = 12.5d;

        /// <summary>
        /// How far a tunnel may stand above the ground at its centreline where nothing is above it
        /// (ticket #75): less than the 4 m (NetGeometryData.m_ElevationLimit) within which the game
        /// builds a road as a ground road and shapes the terrain up or down to it, as its own road tool
        /// does. Without it, a dip in the ground inside the tunnel (a 30 m elevation model under a
        /// cliff) lowered the approach roads into trenches to stay under it.
        /// </summary>
        public const double AboveGroundMetres = 3.5d;

        /// <summary>Start of the reason for a tunnel that cannot descend deep enough in time.</summary>
        public const string TooSteepReason = "the tunnel was not built: too steep";

        /// <summary>The report note on an approach road lowered on the ramp down to a tunnel portal.</summary>
        public const string RampReason = "lowered on the ramp down to a tunnel";

        /// <summary>Road tunnels and underground roads. A building passage at ground level is a surface road.</summary>
        internal static bool IsMapped(TransportWay way) => !way.Semantics.IsBridge
            && ((way.Semantics.IsTunnel && !string.Equals(way.Semantics.Tunnel, "building_passage", StringComparison.OrdinalIgnoreCase))
                || way.Semantics.Layer < 0
                || way.Tags.Any(t => t.Key == "location" && string.Equals(t.Value, "underground", StringComparison.OrdinalIgnoreCase)));

        private const string MappedEnds = ". The tunnel's mapped ends are at ";

        internal static void ReportOmissions(RoadsPlan plan, IList<ReportEntry> entries)
        {
            TransportDataset? source = plan.SourceDataset ?? plan.TilesDataset;
            if (source == null) return;
            var mapped = source.Ways.Where(w => w.Semantics.Highway.Length != 0 && IsMapped(w))
                .ToDictionary(RoadsLayer.FeatureName, StringComparer.Ordinal);
            // A short tunnel can share a submission with its neighbour. If that neighbour is
            // omitted or refused outright, the original tunnel needs its own skipped outcome.
            if (plan.TunnelCarriers.Count > 0)
            {
                var carriers = plan.TunnelCarriers.ToLookup(p => p.Tunnel, p => p.Carrier, StringComparer.Ordinal);
                var outcomes = entries.GroupBy(e => e.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                var withPieces = new HashSet<string>(plan.Submissions.Select(s => s.Feature), StringComparer.Ordinal);
                var visiting = new HashSet<string>(StringComparer.Ordinal);
                string? WhyMissing(string feature)
                {
                    if (!outcomes.TryGetValue(feature, out ReportEntry? outcome)) return null;
                    if (outcome.Outcome == Outcome.Skipped) return outcome.Reason.Split(new[] { MappedEnds }, 2, StringSplitOptions.None)[0];
                    if (withPieces.Contains(feature) || !carriers.Contains(feature) || !visiting.Add(feature)) return null;
                    string?[] reasons = carriers[feature].Distinct(StringComparer.Ordinal).Select(WhyMissing).ToArray();
                    visiting.Remove(feature);
                    return reasons.All(r => r != null) ? string.Join("; ", reasons.Distinct(StringComparer.Ordinal)) : null;
                }

                for (int i = 0; i < entries.Count; i++)
                {
                    ReportEntry e = entries[i];
                    if (e.Outcome == Outcome.Skipped || !mapped.ContainsKey(e.Feature)) continue;
                    string? why = WhyMissing(e.Feature);
                    if (why != null)
                        entries[i] = new ReportEntry(Outcome.Skipped, e.Feature,
                            "the road carrying its tunnel piece was left out: " + why + "; " + e.Reason, e.Count);
                }
            }
            for (int i = 0; i < entries.Count; i++)
            {
                ReportEntry e = entries[i];
                if (e.Outcome != Outcome.Skipped || e.Reason.Contains(MappedEnds) || !mapped.TryGetValue(e.Feature, out TransportWay? way)) continue;
                var ids = way.OrderedNodeIds;
                if (ids.Count == 0) continue;
                entries[i] = new ReportEntry(e.Outcome, e.Feature,
                    e.Reason.TrimEnd('.') + MappedEnds + At(ids[0]) + " and " + At(ids[ids.Count - 1]), e.Count);
            }

            string At(long id)
            {
                Wgs84Coordinate p = source.GetNode(id).Coordinate;
                return string.Format(CultureInfo.InvariantCulture, "{0:F6}, {1:F6}", p.LatitudeDegrees, p.LongitudeDegrees);
            }
        }
    }
}
