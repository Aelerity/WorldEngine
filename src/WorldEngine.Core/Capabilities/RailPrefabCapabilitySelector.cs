using System;
using System.Collections.Generic;

namespace WorldEngine.Core.Capabilities
{
    /// <summary>Game-independent evidence used to select a generic train-track source prefab.</summary>
    public sealed class RailPrefabCapabilityCandidate
    {
        public string StableId { get; set; } = string.Empty;
        public int DeterministicOrder { get; set; }
        public bool HasPrefabData { get; set; }
        public bool HasNetData { get; set; }
        public bool HasPlaceableNetData { get; set; }
        public bool HasTrackData { get; set; }
        public bool HasNetGeometryData { get; set; }
        public byte TrackTypes { get; set; }
        public bool OnGround { get; set; }
        public bool RequiredLayerIncludesTrainTrack { get; set; }
        public bool RequireElevated { get; set; }
        public bool HasStopRequirements { get; set; }
        public bool IsAsymmetric { get; set; }
        public double ElevationMinimum { get; set; }
        public double ElevationMaximum { get; set; }
        public double EdgeLengthMinimum { get; set; }
        public double EdgeLengthMaximum { get; set; }
        public double Width { get; set; }
    }

    public sealed class RailPrefabCapabilityDecision
    {
        internal RailPrefabCapabilityDecision(bool accepted, int score, string reason)
        {
            Accepted = accepted;
            Score = score;
            Reason = reason;
        }

        public bool Accepted { get; }
        public int Score { get; }
        public string Reason { get; }
    }

    public static class RailPrefabCapabilitySelector
    {
        public const byte TrainFlag = 1;
        public const double FixtureLengthMeters = 400d;
        public const double FixtureElevationMeters = 16d;

        public static RailPrefabCapabilityDecision Evaluate(RailPrefabCapabilityCandidate candidate)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            List<string> rejection = new List<string>();
            if (!candidate.HasPrefabData) rejection.Add("missing PrefabData");
            if (!candidate.HasNetData) rejection.Add("missing NetData");
            if (!candidate.HasPlaceableNetData) rejection.Add("missing PlaceableNetData");
            if (!candidate.HasTrackData) rejection.Add("missing TrackData");
            if (!candidate.HasNetGeometryData) rejection.Add("missing NetGeometryData");
            if ((candidate.TrackTypes & TrainFlag) == 0) rejection.Add("TrackTypes does not contain Train");
            if (!candidate.OnGround) rejection.Add("not ground-placeable");
            if (!candidate.RequiredLayerIncludesTrainTrack) rejection.Add("required layers do not include TrainTrack");
            if (candidate.RequireElevated) rejection.Add("specialized RequireElevated geometry");
            if (candidate.HasStopRequirements) rejection.Add("station/stop section requirements");
            if (candidate.ElevationMinimum > 0d || candidate.ElevationMaximum < 0d) rejection.Add("elevation range excludes ground");
            if (candidate.ElevationMinimum > FixtureElevationMeters || candidate.ElevationMaximum < FixtureElevationMeters)
                rejection.Add("elevation range excludes +16m fixture");
            if (candidate.EdgeLengthMaximum <= 0d || candidate.EdgeLengthMinimum > FixtureLengthMeters)
                rejection.Add("edge-length range cannot realize 400m fixture");
            if (rejection.Count != 0) return new RailPrefabCapabilityDecision(false, int.MinValue, string.Join("; ", rejection));

            int score = 0;
            score += candidate.EdgeLengthMinimum <= 0d ? 200 : 0;
            score += candidate.EdgeLengthMaximum >= 300d ? 100 : 0;
            score += candidate.IsAsymmetric ? 0 : 50;
            score -= (int)Math.Round(Math.Abs(candidate.Width - 12d) * 4d);
            return new RailPrefabCapabilityDecision(true, score, "accepted generic surface/elevated train capability");
        }

        public static RailPrefabCapabilityCandidate? SelectBest(IEnumerable<RailPrefabCapabilityCandidate> candidates)
        {
            if (candidates == null) throw new ArgumentNullException(nameof(candidates));
            RailPrefabCapabilityCandidate? best = null;
            int bestScore = int.MinValue;
            foreach (RailPrefabCapabilityCandidate candidate in candidates)
            {
                RailPrefabCapabilityDecision decision = Evaluate(candidate);
                if (!decision.Accepted) continue;
                if (best == null || decision.Score > bestScore
                    || (decision.Score == bestScore && Compare(candidate, best) < 0))
                {
                    best = candidate;
                    bestScore = decision.Score;
                }
            }
            return best;
        }

        private static int Compare(RailPrefabCapabilityCandidate left, RailPrefabCapabilityCandidate right)
        {
            int stableId = string.CompareOrdinal(left.StableId, right.StableId);
            return stableId != 0 ? stableId : left.DeterministicOrder.CompareTo(right.DeterministicOrder);
        }
    }
}
