using System;
using Game.Prefabs;

namespace WorldEngine.Mod.Bridge
{
    internal static class RoadPrefabOriginInspector
    {
        // Exact 1.6.0f1 PrefabBase predicates: resource GUID membership or Game
        // asset database, and subscribed ParadoxMods database respectively.
        // Getter failure is UNKNOWN; exception details (including paths) are not logged.
        internal static RoadPrefabOriginObservation Observe(PrefabBase? prefab)
        {
            bool? builtin = null, subscribed = null;
            if (prefab == null) return new RoadPrefabOriginObservation(null, null);
            try { builtin = prefab.isBuiltin; } catch (Exception) { }
            try { subscribed = prefab.isSubscribedMod; } catch (Exception) { }
            return new RoadPrefabOriginObservation(builtin, subscribed);
        }
    }
}
