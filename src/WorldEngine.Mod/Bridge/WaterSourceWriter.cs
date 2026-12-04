using System;
using Game.Common;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Fills the planned lakes, rivers and canals: replaces the map's water sources with the
    /// planned ones, places the planned water straight into the simulation so it is full at once,
    /// and runs the water faster for a few seconds so it settles.
    /// <para>
    /// Verified in the installed game (CS2 1.6.4f1, Game.dll, read with ilspycmd on 2026-11-11):
    /// a water source is an entity with <c>Game.Simulation.WaterSourceData</c> and
    /// <c>Game.Objects.Transform</c>; the simulation holds the water inside
    /// <c>m_Radius * m_Modifier</c> at <c>m_Position.y + m_Height</c>, so <c>m_Modifier</c> must be
    /// 1. The water texture (<c>WaterSystem.WaterTexture</c>, R32G32B32A32_SFloat, 7 m cells, rows
    /// running south to north) holds depth, velocity x, velocity z and pollution per cell.
    /// <c>WaterSystem.WaterSimSpeed</c> sets the simulation steps per frame.
    /// </para>
    /// <para>
    /// All of this needs the terrain's height offset (<c>TerrainSystem.heightScaleOffset.y</c>) at 0,
    /// as on vanilla maps (see TerrainHeightmapWriter.Apply): SourceJob passes
    /// <c>m_Position - TerrainSystem.positionOffset</c> to the GPU, and the sea kernels get the offset
    /// in another vector slot than the others. With offset 531.7 m nothing showed on screen.
    /// </para>
    /// Same calls and order as Real World Maps: Overlay &amp; Builder (TerrainBuilder
    /// PlaceWaterSources, SeedWater and Settle, MIT).
    /// </summary>
    public sealed class WaterSourceWriter
    {
        /// <summary>Simulation steps per frame while the water settles.</summary>
        private const int SettleSpeed = 4;
        private const float SettleSeconds = 12f;

        private readonly World _world;
        private readonly WaterSystem _water;
        private readonly SimulationSystem _simulation;
        private float _settleLeft;
        private int _settleRestore;

        public WaterSourceWriter(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _water = world.GetOrCreateSystemManaged<WaterSystem>();
            _simulation = world.GetOrCreateSystemManaged<SimulationSystem>();
        }

        /// <summary>True on maps that still use the old water sources, which these sources do not drive.</summary>
        public bool UsesLegacyWater => _water.UseLegacyWaterSources;

        /// <summary>
        /// Deletes the map's water sources and creates the planned ones. Returns how many were
        /// created. Heights in the plan are relative to sea level; the terrain write anchors them
        /// to the game's sea level.
        /// </summary>
        public int ReplaceSources(WaterPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            float seaLevel = _water.SeaLevel;
            if (float.IsNaN(seaLevel) || float.IsInfinity(seaLevel))
                throw new InvalidOperationException("CS2 WaterSystem SeaLevel is not finite.");
            EntityManager entities = _world.EntityManager;
            var old = new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<WaterSourceData>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>() },
            };
            using (EntityQuery query = entities.CreateEntityQuery(old))
                entities.AddComponent<Deleted>(query);

            int created = 0;
            TerrainSystem terrain = _world.GetOrCreateSystemManaged<TerrainSystem>();
            TerrainHeightData heights = terrain.GetHeightData(true);
            var logged = new System.Text.StringBuilder();
            var loggedBodies = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (WaterBody body in plan.Bodies)
                foreach (WaterSource source in body.Sources)
                {
                    float bed = (float)(source.BedMetres + seaLevel);
                    float height = (float)Math.Max(1d, source.SurfaceMetres - source.BedMetres);
                    if (float.IsNaN(bed) || float.IsInfinity(bed) || float.IsNaN(height) || float.IsInfinity(height)) continue;
                    var position = new float3((float)source.X, bed, (float)source.Z);
                    // As the game's own water tool (Water_Features CustomWaterToolSystem.TryAddWaterSource):
                    // a constant-level source (m_ConstantDepth 0) holds the water at m_Position.y + m_Height
                    // within m_Radius * m_Modifier (WaterSimulation.SourceJob/SourceStep); m_Multiplier
                    // is used only by the legacy sources but is set the way the game computes it.
                    var data = new WaterSourceData
                    {
                        m_ConstantDepth = 0,
                        m_Radius = (float)source.RadiusMetres,
                        m_Height = height,
                        m_Polluted = 0f,
                        m_Id = _water.GetNextSourceId(),
                        m_Modifier = 1f,
                    };
                    data.m_Multiplier = WaterSystem.CalculateSourceMultiplier(data, position);
                    Entity entity = entities.CreateEntity();
                    entities.AddComponentData(entity, data);
                    entities.AddComponentData(entity, new Game.Objects.Transform(position, quaternion.identity));
                    entities.AddComponent<Created>(entity);
                    entities.AddComponent<Updated>(entity);
                    if (loggedBodies.Count < LoggedSources && loggedBodies.Add(body.Feature))
                        logged.Append("\n  ").Append(body.Feature).Append(": m_ConstantDepth ").Append(data.m_ConstantDepth)
                            .Append(", m_Radius ").Append(F(data.m_Radius)).Append(", m_Height ").Append(F(data.m_Height))
                            .Append(", m_Multiplier ").Append(data.m_Multiplier.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture))
                            .Append(", m_Polluted ").Append(F(data.m_Polluted)).Append(", m_Id ").Append(data.m_Id).Append(", m_Modifier ").Append(F(data.m_Modifier))
                            .Append("; Transform (").Append(F(position.x)).Append(", ").Append(F(position.y)).Append(", ").Append(F(position.z))
                            .Append("); held surface ").Append(F(position.y + data.m_Height)).Append(" (planned ").Append(F(source.SurfaceMetres + seaLevel))
                            .Append("); ground there ")
                            .Append(heights.isCreated ? F(TerrainUtils.SampleHeight(ref heights, position)) : "unknown");
                    created++;
                }
            Mod.Log.Info("WorldEngine water sources: " + created + " created, sea level " + F(seaLevel) + ", legacy water sources "
                + _water.UseLegacyWaterSources + ", terrain height scale " + F(terrain.heightScaleOffset.x) + " offset " + F(terrain.heightScaleOffset.y)
                + " (must be 0 for the game's water)" + logged);
            return created;
        }

        /// <summary>Sources whose every field is logged, one per water body.</summary>
        private const int LoggedSources = 3;

        private static string F(double value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// The water depth the game holds at each point (CS2 metres, x east, z north), from its own
        /// CPU copy of the water simulation (WaterSystem.GetSurfaceData, refreshed a part at a time
        /// as the water runs), as WaterUtils.SampleDepth reads it.
        /// </summary>
        public float[] SampleDepths(System.Collections.Generic.IReadOnlyList<float2> points)
        {
            WaterSurfaceData<SurfaceWater> surface = _water.GetSurfaceData(out Unity.Jobs.JobHandle dependencies);
            dependencies.Complete();
            var depths = new float[points.Count];
            if (!surface.isCreated) throw new InvalidOperationException("the game's water surface data is not available");
            for (int i = 0; i < depths.Length; i++)
                depths[i] = WaterUtils.SampleDepth(ref surface, new float3(points[i].x, 0f, points[i].y));
            return depths;
        }

        /// <summary>The game's ground height (absolute game metres) at each point, from TerrainSystem's CPU heights.</summary>
        public float[] SampleGround(System.Collections.Generic.IReadOnlyList<float2> points)
        {
            TerrainHeightData heights = _world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
            var ground = new float[points.Count];
            for (int i = 0; i < ground.Length; i++)
                ground[i] = heights.isCreated ? TerrainUtils.SampleHeight(ref heights, new float3(points[i].x, 0f, points[i].y)) : float.NaN;
            return ground;
        }

        /// <summary>The map's sea level in game metres.</summary>
        public float SeaLevel => _water.SeaLevel;

        /// <summary>True while the game's water steps run (simulation not paused, water speed above 0), so its readback refreshes.</summary>
        public bool WaterRunning => _simulation.selectedSpeed > 0f && _water.WaterSimSpeed > 0;

        /// <summary>
        /// Sets a paused game running at normal speed; true when it was paused. An Import needs the
        /// game's water steps: paused, the game's own copy of the water depths is not refreshed, so road
        /// placement reads stale water and refuses roads as in water (public issue 1).
        /// </summary>
        public bool Unpause()
        {
            if (_simulation.selectedSpeed > 0f) return false;
            _simulation.selectedSpeed = 1f;
            return true;
        }

        /// <summary>
        /// Writes the planned depth of lakes, rivers and canals into the water simulation; everything
        /// else starts dry, and the game's sea refill brings the sea back afterwards. Returns the
        /// number of wet cells. With <paramref name="overCurrentGround"/> each planned cell is filled
        /// up to its planned surface over the ground the game has now (TerrainUtils.SampleHeight on
        /// TerrainSystem.GetHeightData, as for the sources), so a later Layer that changed the ground
        /// (a road along a shore) neither leaves water above the planned level nor a dry patch;
        /// <paramref name="changed"/> counts the cells where that differs from the planned depth by
        /// more than half a metre.
        /// </summary>
        public int SeedWater(WaterPlan plan) => SeedWater(plan, false, out _);

        public int SeedWater(WaterPlan plan, bool overCurrentGround, out int changed)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            changed = 0;
            float seaLevel = _water.SeaLevel;
            TerrainHeightData heights = overCurrentGround ? _world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true) : default;
            bool ground = overCurrentGround && heights.isCreated && !float.IsNaN(seaLevel) && !float.IsInfinity(seaLevel);
            RenderTexture target = _water.WaterTexture;
            int width = target.width, height = target.height;
            if (target.graphicsFormat != GraphicsFormat.R32G32B32A32_SFloat)
                throw new InvalidOperationException("Unexpected water texture format " + target.graphicsFormat + ".");
            float cell = _water.CellSize;
            double westEdge = -width * cell / 2d, southEdge = -height * cell / 2d;
            var data = new NativeArray<float>(width * height * 4, Allocator.Temp, NativeArrayOptions.ClearMemory);
            Texture2D? texture = null;
            int wet = 0;
            try
            {
                for (int row = 0; row < height; row++)
                {
                    double z = southEdge + (row + 0.5d) * cell;
                    for (int column = 0; column < width; column++)
                    {
                        double x = westEdge + (column + 0.5d) * cell;
                        double depth = plan.SeedDepthAt(x, z);
                        if (!(depth > 0d)) continue;
                        double surface = plan.SeedSurfaceAt(x, z);
                        if (ground && !double.IsNaN(surface))
                        {
                            double now = surface + seaLevel - TerrainUtils.SampleHeight(ref heights, new float3((float)x, 0f, (float)z));
                            if (Math.Abs(now - depth) > 0.5d) changed++;
                            depth = now;
                            if (!(depth > 0d)) continue;
                        }
                        data[(row * width + column) * 4] = (float)depth;
                        wet++;
                    }
                }
                texture = new Texture2D(width, height, GraphicsFormat.R32G32B32A32_SFloat, TextureCreationFlags.DontInitializePixels);
                texture.SetPixelData(data, 0);
                texture.Apply(false, false);
                Graphics.CopyTexture(texture, target);
            }
            finally
            {
                data.Dispose();
                if (texture != null) UnityEngine.Object.Destroy(texture);
            }
            return wet;
        }

        /// <summary>
        /// The game's simulation and water speed for the log: with the simulation paused
        /// (SimulationSystem.selectedSpeed 0) WaterSystem.GetTimeStep is 0, so sources add nothing
        /// and water does not flow.
        /// </summary>
        public string SimulationState() =>
            "simulation speed " + _simulation.selectedSpeed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
            + ", water steps per frame " + _water.WaterSimSpeed + (_settleRestore != 0 ? " (settling)" : string.Empty)
            + ", water max speed " + _water.MaxSpeed + ", terrain height offset "
            + F(_world.GetOrCreateSystemManaged<TerrainSystem>().heightScaleOffset.y);

        /// <summary>Runs the water faster for the next seconds of play so it settles soon.</summary>
        public void StartSettling()
        {
            _settleRestore = Math.Max(1, _water.WaterSimSpeed);
            _settleLeft = SettleSeconds;
        }

        /// <summary>
        /// Stops settling now and puts the water speed back as it was before, if it is still the
        /// settling speed. For an Import abandoned mid-way (map unloaded, mod shut down).
        /// </summary>
        public void StopSettling()
        {
            if (_settleRestore == 0) return;
            if (_water.WaterSimSpeed == SettleSpeed) _water.WaterSimSpeed = _settleRestore;
            _settleRestore = 0;
            _settleLeft = 0f;
        }

        /// <summary>
        /// Call every frame. Counts only while the simulation runs; the game drops the water speed
        /// to 0 while terrain changes, and that is left alone.
        /// </summary>
        public void Settle()
        {
            if (_settleRestore == 0) return;
            if (_simulation.selectedSpeed <= 0f || _water.WaterSimSpeed == 0) return;
            _water.WaterSimSpeed = SettleSpeed;
            _settleLeft -= Time.unscaledDeltaTime;
            if (_settleLeft > 0f) return;
            if (_water.WaterSimSpeed == SettleSpeed) _water.WaterSimSpeed = _settleRestore;
            _settleRestore = 0;
        }
    }
}
