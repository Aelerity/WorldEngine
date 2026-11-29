using System.Collections.Generic;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Switches chosen placement errors off while WorldEngine's roads are handed to the game, and
    /// back on exactly as they were. <see cref="RoadErrors"/> ("too short", "overlapping", "too
    /// steep", "tight curve") are off in the first pass and available in fallback previews.
    /// Other switches relax their checks only after a strict fallback preview refuses them.
    /// </summary>
    /// <remarks>
    /// Verified in the installed Game.dll (1.6.4f1): each error is a notification icon prefab with
    /// <see cref="ToolErrorData"/> (set from the prefab's ToolError component). Every frame
    /// <c>ValidationSystem</c> (ModificationEnd phase) fills its error-prefab table from the prefabs
    /// whose flags lack <see cref="ToolErrorFlags.DisableInEditor"/> (in the editor) or
    /// <see cref="ToolErrorFlags.DisableInGame"/> (in a city), and drops any error whose type has no
    /// prefab in that table (<c>ProcessError</c>, the same path for every <see cref="ErrorType"/>,
    /// <see cref="ErrorType.InvalidShape"/> included): no icon, no Error on the temporary road, so
    /// the road is applied.
    /// "Too short" (ShortDistance) fires only below NetGeometryData.m_EdgeLengthRange.min, which is 0
    /// for ordinary roads (Game.Net.ValidationHelpers, NetInitializeSystem), so switching it off
    /// forces nothing for them; a road too short to build fails as InvalidShape. Core therefore never
    /// hands over a road shorter than its physical floor, in either pass (RoadsRetry).
    /// Setting both flags on these prefabs and clearing them afterwards is the technique of
    /// Anarchy's DisableToolErrorsSystem / EnableToolErrorsSystem (MIT, see THIRD_PARTY_NOTICES.md).
    /// </remarks>
    internal sealed class PlacementErrorSwitch
    {
        /// <summary>Ignored in the first pass and available to fallback previews.</summary>
        public static readonly ErrorType[] RoadErrors =
        {
            ErrorType.ShortDistance, ErrorType.OverlapExisting, ErrorType.SteepSlope, ErrorType.TightCurve
        };

        /// <summary>Off in the second pass only, when the Import forces invalid shapes.</summary>
        public static readonly ErrorType[] ShapeErrors = { ErrorType.InvalidShape };

        /// <summary>
        /// Off in the second passes only, when the Import forces too little clearance. Verified in the
        /// installed Game.dll: Game.Net.ValidationHelpers.CheckOverlap raises NotEnoughClearance instead
        /// of OverlapExisting only where the upper road is elevated and its structure's bottom stays
        /// above the lower road's surface, so no road is built into another by switching it off.
        /// </summary>
        public static readonly ErrorType[] ClearanceErrors = { ErrorType.NotEnoughClearance };

        /// <summary>
        /// Off in the water pass only (ticket #98), for road parts the second pass refused for water
        /// alone. Verified in the installed Game.dll: Game.Net.ValidationHelpers.ValidateEdge raises
        /// InWater from CheckSurface (water at least 0.2 m deep under the road's edge or node outline
        /// and its surface above the road's bottom); Game.Simulation.FloodCheckSystem floods buildings
        /// only, so a road built there stays a working road.
        /// </summary>
        public static readonly ErrorType[] WaterErrors = { ErrorType.InWater };

        private const ToolErrorFlags Off = ToolErrorFlags.DisableInGame | ToolErrorFlags.DisableInEditor;

        private readonly EntityManager _entities;
        private readonly EntityQuery _errorPrefabs;
        private readonly ErrorType[] _types;
        // The original flags of each prefab switched off, restored exactly.
        private readonly Dictionary<Entity, ToolErrorFlags> _original = new Dictionary<Entity, ToolErrorFlags>();

        public PlacementErrorSwitch(EntityManager entities, EntityQuery errorPrefabs, ErrorType[] types)
        {
            _entities = entities;
            _errorPrefabs = errorPrefabs;
            _types = types;
        }

        /// <summary>Whether the errors are switched off now.</summary>
        public bool IsOff => _original.Count > 0;

        /// <summary>The errors this switch turns off, for the log.</summary>
        public string Names => string.Join(", ", _types);

        /// <summary>The query <see cref="PlacementErrorSwitch"/> needs: the same one ValidationSystem uses.</summary>
        public static ComponentType[] Query => new[] { ComponentType.ReadOnly<NotificationIconData>(), ComponentType.ReadOnly<ToolErrorData>() };

        /// <summary>Switches this switch's errors off on every prefab that carries one; main thread only.</summary>
        public void SwitchOff()
        {
            if (IsOff) return;
            using (NativeArray<Entity> prefabs = _errorPrefabs.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity prefab in prefabs)
                {
                    ToolErrorData data = _entities.GetComponentData<ToolErrorData>(prefab);
                    if (System.Array.IndexOf(_types, data.m_Error) < 0) continue;
                    _original[prefab] = data.m_Flags;
                    data.m_Flags |= Off;
                    _entities.SetComponentData(prefab, data);
                }
            }
            Mod.Log.Info("WorldEngine: placement errors " + Names + " switched off on " + _original.Count + " prefabs while roads are applied");
        }

        /// <summary>Puts every switched-off prefab's flags back exactly; safe to call any number of times.</summary>
        public void Restore()
        {
            if (!IsOff) return;
            int restored = 0;
            foreach (KeyValuePair<Entity, ToolErrorFlags> pair in _original)
            {
                if (!_entities.Exists(pair.Key) || !_entities.HasComponent<ToolErrorData>(pair.Key)) continue;
                ToolErrorData data = _entities.GetComponentData<ToolErrorData>(pair.Key);
                data.m_Flags = pair.Value;
                _entities.SetComponentData(pair.Key, data);
                restored++;
            }
            _original.Clear();
            Mod.Log.Info("WorldEngine: placement errors " + Names + " restored on " + restored + " prefabs");
        }
    }
}
