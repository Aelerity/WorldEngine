using System;

namespace WorldEngine.Mod.Bridge
{
    public enum RoadPrefabOrigin { Unknown, BuiltinGame, ExternalOrMod }

    /// <summary>Neutral observations of the exact engine origin predicates, not name heuristics.</summary>
    public sealed class RoadPrefabOriginObservation
    {
        public RoadPrefabOriginObservation(bool? isBuiltin, bool? isSubscribedMod)
        { IsBuiltin = isBuiltin; IsSubscribedMod = isSubscribedMod; }

        public bool? IsBuiltin { get; }
        public bool? IsSubscribedMod { get; }
        public RoadPrefabOrigin Origin => RoadPrefabOriginPolicy.Classify(this);
        /// <summary>Only road types that ship with the game are used.</summary>
        public bool DefaultEligible => Origin == RoadPrefabOrigin.BuiltinGame;
    }

    public static class RoadPrefabOriginPolicy
    {
        public static RoadPrefabOrigin Classify(RoadPrefabOriginObservation observation)
        {
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            // Contradictory or incomplete witnesses never make a prefab eligible.
            if (observation.IsBuiltin == true)
                return observation.IsSubscribedMod == false ? RoadPrefabOrigin.BuiltinGame : RoadPrefabOrigin.Unknown;
            if (observation.IsSubscribedMod == true) return RoadPrefabOrigin.ExternalOrMod;
            // Engine isBuiltin=false positively places the object outside both
            // engine built-in sources. This includes dynamically created objects.
            return observation.IsBuiltin == false && observation.IsSubscribedMod == false
                ? RoadPrefabOrigin.ExternalOrMod : RoadPrefabOrigin.Unknown;
        }
    }
}
