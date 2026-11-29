using System;
using System.Collections;
using System.Reflection;
using Game.Prefabs;
using Game.SceneFlow;
using Unity.Entities;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Roads;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>Adapter for the optional Road Builder 0.8 registration path.</summary>
    internal sealed class RoadBuilderRoads
    {
        private readonly ComponentSystemBase _builder;
        private readonly ComponentSystemBase _generation;
        private readonly ComponentSystemBase _initializer;
        private readonly PrefabSystem _registry;
        private readonly Type _roadConfig;
        private readonly Type _laneConfig;
        private readonly Type _roadPrefab;
        private readonly PropertyInfo _data;
        private readonly PropertyInfo _sections;
        private readonly PropertyInfo _configurations;
        private readonly PropertyInfo _prefab;
        private readonly MethodInfo _addPrefab;

        private RoadBuilderRoads(World world, Assembly assembly, ComponentSystemBase builder)
        {
            Type Get(string name) => assembly.GetType("RoadBuilder." + name, throwOnError: true)!;
            ComponentSystemBase Find(Type type) => world.GetExistingSystemManaged(type)
                ?? throw new InvalidOperationException(type.Name + " is unavailable in this world.");

            _builder = builder;
            _generation = Find(Get("Systems.RoadBuilderGenerationDataSystem"));
            _initializer = Find(Get("Systems.RoadBuilderInitializerSystem"));
            _registry = Find(typeof(PrefabSystem)) as PrefabSystem ?? throw new InvalidOperationException("Prefab registry unavailable.");
            _roadConfig = Get("Domain.Configurations.RoadConfig");
            _laneConfig = Get("Domain.Configurations.LaneConfig");
            _roadPrefab = Get("Domain.Prefabs.RoadBuilderPrefab");
            _data = Property(_generation.GetType(), "RoadGenerationData");
            _sections = Property(_data.PropertyType, "NetSectionPrefabs");
            _configurations = Property(_builder.GetType(), "Configurations");
            Type wrapper = Get("Domain.Prefabs.INetworkBuilderPrefab");
            _prefab = Property(wrapper, "Prefab");
            _addPrefab = builder.GetType().GetMethod("AddPrefab", new[] { Get("Domain.Configurations.INetworkConfig"), typeof(bool) })
                ?? throw new MissingMethodException(builder.GetType().FullName, "AddPrefab");
            if (_addPrefab.ReturnType != wrapper) throw new InvalidOperationException("Road Builder AddPrefab has an unexpected return type.");
        }

        /// <summary>
        /// Road Builder is present: the game's mod manager has a loaded mod whose assembly is named
        /// "RoadBuilder", whatever its version or state. Without it WorldEngine never mentions Road Builder.
        /// </summary>
        public static bool IsLoaded() => FindLoaded() != null;

        private static Assembly? FindLoaded()
        {
            var mods = GameManager.instance?.modManager;
            if (mods == null) return null;
            foreach (var mod in mods)
                if (mod.isLoaded && mod.asset.assembly is Assembly assembly && assembly.GetName().Name == "RoadBuilder") return assembly;
            return null;
        }

        public static RoadBuilderRoads? Connect(World world, out string reason)
        {
            if (FindLoaded() is not Assembly assembly)
            {
                reason = PanelTexts.RoadBuilderNotActive;
                return null;
            }
            Version version = assembly.GetName().Version;
            if (version.Major != 0 || version.Minor != 8)
            {
                reason = PanelTexts.RoadBuilderUnsupported(version.ToString(3));
                return null;
            }

            Type? type = assembly.GetType("RoadBuilder.Systems.RoadBuilderSystem");
            if (type != null && world.GetExistingSystemManaged(type) is { Enabled: true } builder)
            {
                reason = string.Empty;
                return new RoadBuilderRoads(world, assembly, builder);
            }
            reason = PanelTexts.RoadBuilderNotInThisWorld;
            return null;
        }

        public bool Ready => _data.GetValue(_generation) != null && !_initializer.Enabled;

        public PrefabBase Register(RoadBuilderRecipe recipe)
        {
            // The registry knows about additions before Road Builder refreshes Configurations.
            if (_registry.TryGetPrefab(new PrefabID(_roadPrefab.Name, recipe.Id), out PrefabBase existing) && existing != null)
                return Validate(existing, recipe);
            if (_configurations.GetValue(_builder) is not IDictionary configurations)
                throw new InvalidOperationException("Road Builder configurations are unavailable.");
            object? wrapper = configurations[recipe.Id];
            if (wrapper == null)
                wrapper = _addPrefab.Invoke(_builder, new[] { CreateConfig(recipe), (object)false });
            if (wrapper == null || _prefab.GetValue(wrapper) is not PrefabBase prefab)
                throw new InvalidOperationException("Road Builder did not return the requested prefab.");
            return Validate(prefab, recipe);
        }

        private PrefabBase Validate(PrefabBase prefab, RoadBuilderRecipe recipe)
        {
            if (prefab == null || prefab.GetType() != _roadPrefab || prefab.name != recipe.Id || prefab is not NetGeometryPrefab geometry)
                throw new InvalidOperationException("Road Builder did not return the requested prefab.");
            if (prefab is RoadPrefab road && road.m_ZoneBlock == null)
                throw new InvalidOperationException("Road Builder returned a road with no zone block: " + recipe.Id);
            int matched = 0;
            foreach (NetSectionInfo section in geometry.m_Sections)
            {
                var expected = recipe.Sections[matched];
                if (section.m_Section != null && section.m_Section.name == expected.Name && section.m_Invert == expected.Invert
                    && ++matched == recipe.Sections.Count) return prefab;
            }
            throw new InvalidOperationException("Generated sections did not match the recipe.");
        }

        private object CreateConfig(RoadBuilderRecipe recipe)
        {
            object data = _data.GetValue(_generation) ?? throw new InvalidOperationException("Road Builder generation data is unavailable.");
            if (_sections.GetValue(data) is not IDictionary sections)
                throw new InvalidOperationException("Road Builder sections are unavailable.");

            object config = Activator.CreateInstance(_roadConfig);
            Property(_roadConfig, "ID").SetValue(config, recipe.Id);
            Property(_roadConfig, "Name").SetValue(config, recipe.Name);
            Property(_roadConfig, "Version").SetValue(config, (ushort)5);
            Property(_roadConfig, "SpeedLimit").SetValue(config, 60f); // 30 km/h, in Road Builder's internal units.
            Property(_roadConfig, "MaxSlopeSteepness").SetValue(config, 0.2f); // CS2's geometry prefab default.
            // RoadAddons: HasUndergroundWaterPipes 1, HasUndergroundElectricityCable 2, GeneratesTrafficLights 8,
            // GeneratesZoningBlocks 16. Without them Road Builder makes a road with no zone cells, pipes, cables or lights.
            PropertyInfo addons = Property(_roadConfig, "Addons");
            addons.SetValue(config, Enum.ToObject(addons.PropertyType, 27UL));
            PropertyInfo toolbar = Property(_roadConfig, "ToolbarState");
            toolbar.SetValue(config, Enum.Parse(toolbar.PropertyType, "Show"));
            var lanes = (IList)Property(_roadConfig, "Lanes").GetValue(config);
            PropertyInfo name = Property(_laneConfig, "SectionPrefabName");
            PropertyInfo invert = Property(_laneConfig, "Invert");
            foreach (var section in recipe.Sections)
            {
                // The generator can otherwise skip missing sections and still return a prefab.
                if (sections[section.Name] is not NetSectionPrefab prefab || prefab == null)
                    throw new InvalidOperationException("Road Builder section is missing: " + section.Name);
                object lane = Activator.CreateInstance(_laneConfig);
                name.SetValue(lane, section.Name);
                invert.SetValue(lane, section.Invert);
                lanes.Add(lane);
            }
            return config;
        }

        private static PropertyInfo Property(Type type, string name) => type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingMemberException(type.FullName, name);
    }
}
