using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>What the Mod's second pass hands to the game, and what it holds back.</summary>
    public sealed class RetryPlan
    {
        internal RetryPlan(IReadOnlyList<RoadSubmission> parts, IReadOnlyList<RoadRefusal> notHandedOver)
        {
            Parts = parts;
            NotHandedOver = notHandedOver;
        }

        /// <summary>The retry parts (or the pieces themselves, when they have none), in order.</summary>
        public IReadOnlyList<RoadSubmission> Parts { get; }

        /// <summary>Parts shorter than the game can build: never handed over, refused with the reason.</summary>
        public IReadOnlyList<RoadRefusal> NotHandedOver { get; }
    }

    /// <summary>
    /// The second pass of the Mod: the pieces the game set aside in the first pass, each as its retry
    /// parts. That pass may force a part the game calls an invalid shape
    /// (docs/adr/0003-force-invalid-shape.md), so a part shorter than the game can physically build is
    /// held back here instead: forcing it would build a road the game cannot shape at all.
    /// </summary>
    public static class RoadsRetry
    {
        /// <summary>The clean-up measures lengths more coarsely than this; a part this close to its minimum counts as long enough.</summary>
        public const double LengthToleranceMetres = 0.05d;

        /// <summary>The Mod's reason for a part the game refused for water alone, on the part itself.</summary>
        public const string InWaterRefusal = "the game refused it: in water";
        public const string NeighbourSuffix = " (on a road or junction next to it)";
        public const string UntypedError = "an error without a type";

        public static bool CollisionRefusal(string reason) => reason.Contains("overlap existing") || reason.Contains("not enough clearance");

        internal const int ServiceYieldRank = 7;

        internal static int YieldRank(string highway) => highway switch
        {
            "motorway" or "trunk" => 0,
            "motorway_link" or "trunk_link" => 1,
            "primary" => 2,
            "secondary" => 3,
            "tertiary" => 4,
            "primary_link" or "secondary_link" or "tertiary_link" => 5,
            "service" or "track" => ServiceYieldRank,
            _ => 6,
        };

        internal static bool CanYield(string road, string neighbour) =>
            !Cuttings.Carries(road) && YieldRank(road) > YieldRank(neighbour);

        internal static bool CanOmitOverlap(string road, bool hasPlacedStretch) =>
            YieldRank(road) >= ServiceYieldRank || hasPlacedStretch;

        internal static bool SameOverlapLevel(int level, int neighbourLevel, double verticalGap) =>
            Math.Abs(verticalGap) < (level == neighbourLevel ? Clearance.UnknownDeckMetres : LengthToleranceMetres);

        public static HashSet<string> SharedEndpoints(IEnumerable<RoadSubmission> plan) =>
            new HashSet<string>(plan.SelectMany(SubmissionBatches.Endpoints).GroupBy(id => id, StringComparer.Ordinal)
                .Where(group => group.Skip(1).Any()).Select(group => group.Key), StringComparer.Ordinal);

        // A retry part can also leave the next part of its own planned course open.
        public static bool ContinuesRoad(RoadSubmission piece, ISet<string> sharedEndpoints) =>
            piece.RetryOf != null || SubmissionBatches.Endpoints(piece).Any(sharedEndpoints.Contains);

        /// <summary>
        /// Ticket #98: whether a part refused in a second pass with <paramref name="reason"/> is handed
        /// over once more with the game's in-water error switched off (when the plan forces water).
        /// Only a refusal for water alone, on the part's own edge: with any other error the part stays
        /// refused (exceeds city limits, for one, is beyond the map tiles and is never forced).
        /// </summary>
        public static bool ForWaterPass(string? reason) => string.Equals(reason, InWaterRefusal, StringComparison.Ordinal);

        /// <summary>Try a highway course whole before a partly accepted split can leave an open carriageway.</summary>
        public static bool TryWholeFirst(RoadSubmission piece, string highway) =>
            piece.RetryParts.Count > 1 && Cuttings.Carries(highway);

        /// <summary>One-way pieces that link an arrival to a departure. Try the complete course
        /// before cutting it into parts, since a partial placement can strand the through lanes.</summary>
        public static HashSet<RoadSubmission> DirectedContinuations(RoadsPlan plan)
        {
            var result = new HashSet<RoadSubmission>();
            if (plan.AlternativePlanner is not { } types) return result;
            var arrivals = new HashSet<string>(StringComparer.Ordinal);
            var departures = new HashSet<string>(StringComparer.Ordinal);
            foreach (RoadSubmission piece in plan.Submissions)
            {
                (bool forward, bool backward) = types.TravelDirections(piece);
                if (forward) { departures.Add(piece.StartEndpoint); arrivals.Add(piece.EndEndpoint); }
                if (backward) { departures.Add(piece.EndEndpoint); arrivals.Add(piece.StartEndpoint); }
            }
            foreach (RoadSubmission piece in plan.Submissions)
            {
                if (piece.StartEndpoint == piece.EndEndpoint) continue;
                (bool forward, bool backward) = types.TravelDirections(piece);
                if (forward == backward) continue;
                string from = forward ? piece.StartEndpoint : piece.EndEndpoint;
                string to = forward ? piece.EndEndpoint : piece.StartEndpoint;
                if (arrivals.Contains(from) && departures.Contains(to)) result.Add(piece);
            }
            return result;
        }

        public static bool TryWholeTrackFirst(RoadSubmission piece, ISet<string> sharedEndpoints) =>
            piece.RetryParts.Count > 1 && sharedEndpoints.Contains(piece.StartEndpoint) && sharedEndpoints.Contains(piece.EndEndpoint);

        /// <summary>Live repair spends its time on highways and links first, then in road class order.</summary>
        public static int RepairPriority(string highway) => (int)RoadSelection.RoadClassOf(highway);

        /// <summary>Reasons for relaxing the exact placement just refused, if every reported check can be relaxed.</summary>
        public static IReadOnlyList<string> ForcingReasons(string refusal, bool shape, bool clearance, bool water,
            bool isolatedContinuation = false, bool checkCourse = false)
        {
            const string prefix = "the game refused it: ";
            if (!refusal.StartsWith(prefix, StringComparison.Ordinal)) return Array.Empty<string>();
            bool neighbour = refusal.EndsWith(NeighbourSuffix, StringComparison.Ordinal);
            if (neighbour && !isolatedContinuation) return Array.Empty<string>();
            if (neighbour) refusal = refusal.Substring(0, refusal.Length - NeighbourSuffix.Length);
            var reasons = new List<string>();
            foreach (string error in refusal.Substring(prefix.Length).Split(new[] { ", " }, StringSplitOptions.None))
            {
                // Validation can propagate an Error without an icon. Only relax the named checks;
                // the fresh preview must still clear all errors, including any propagated ones.
                if ((neighbour || checkCourse && isolatedContinuation) && error == UntypedError) continue;
                string? reason = error switch
                {
                    "invalid shape" when shape => RoadsReport.ForcedShapeReason,
                    "not enough clearance" when clearance => RoadsReport.ForcedClearanceReason,
                    "in water" when water => RoadsReport.ForcedWaterReason,
                    "short distance" or "overlap existing" or "steep slope" or "tight curve" => "built although the game refused it: " + error,
                    _ => null,
                };
                if (reason == null) return Array.Empty<string>();
                if (!reasons.Contains(reason)) reasons.Add(reason);
            }
            return reasons;
        }

        /// <summary>The second pass for <paramref name="setAside"/> (planned pieces, in the order to hand them over).</summary>
        public static RetryPlan SecondPass(IEnumerable<RoadSubmission> setAside) => SecondPass(setAside, s => s.MinimumLengthMetres);

        /// <summary>The second pass with the minimum length of each part given by <paramref name="minimum"/>.</summary>
        public static RetryPlan SecondPass(IEnumerable<RoadSubmission> setAside, Func<RoadSubmission, double> minimum)
        {
            if (setAside == null) throw new ArgumentNullException(nameof(setAside));
            if (minimum == null) throw new ArgumentNullException(nameof(minimum));
            var parts = new List<RoadSubmission>();
            var held = new List<RoadRefusal>();
            foreach (RoadSubmission planned in setAside)
                foreach (RoadSubmission part in planned.RetryParts.Count > 0 ? planned.RetryParts : (IEnumerable<RoadSubmission>)new[] { planned })
                {
                    double length = RoadsFinish.LengthOf(part), floor = minimum(part);
                    if (length + LengthToleranceMetres >= floor) { parts.Add(part); continue; }
                    held.Add(new RoadRefusal(part, "a " + length.ToString("0.0", CultureInfo.InvariantCulture) + " m stretch is shorter than the "
                        + floor.ToString("0.0", CultureInfo.InvariantCulture) + " m the game can build, so it was not forced"));
                }
            return new RetryPlan(parts, held);
        }
    }
}
