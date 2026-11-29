using System;
using System.Reflection;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>Raw playable heightmap with the height scale and offset it was taken under.</summary>
    public sealed class TerrainHeightmapSnapshot
    {
        public TerrainHeightmapSnapshot(byte[] raw, float scale, float offset)
        {
            RawLittleEndian = raw ?? throw new ArgumentNullException(nameof(raw));
            HeightScale = scale;
            HeightOffset = offset;
        }

        public byte[] RawLittleEndian { get; }
        public float HeightScale { get; }
        public float HeightOffset { get; }
    }

    /// <summary>
    /// Writes the playable-area heightmap through TerrainSystem.SetTerrainProperties and
    /// ReplaceHeightmap, the path proven in the game with the old terrain stage.
    /// </summary>
    public sealed class TerrainHeightmapWriter
    {
        public const int Size = 4096;
        private readonly World _world;

        public TerrainHeightmapWriter(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
        }

        public TerrainHeightmapSnapshot Capture()
        {
            TerrainSystem terrain = _world.GetOrCreateSystemManaged<TerrainSystem>();
            TerrainHeightData data = terrain.GetHeightData(true);
            Require(data);
            byte[] raw = new byte[data.heights.Length * 2];
            for (int i = 0; i < data.heights.Length; i++)
            {
                ushort v = data.heights[i];
                raw[i * 2] = (byte)v;
                raw[i * 2 + 1] = (byte)(v >> 8);
            }
            float2 so = terrain.heightScaleOffset;
            return new TerrainHeightmapSnapshot(raw, so.x, so.y);
        }

        /// <summary>
        /// Writes the planned 4096x4096 R16 heightmap with the planned height scale. The plan's
        /// offset is relative to sea level and is anchored to the game's current sea level; the sea
        /// level itself is not changed. The plan is made for the map's sea level so that the game's
        /// height offset comes out 0, as on vanilla maps: the water simulation (CS2 1.6.4f1) does not
        /// work in one vertical frame with any other offset, and lakes and rivers stay invisible.
        /// </summary>
        public void Apply(TerrainPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (plan.Resolution != Size || plan.HeightsR16.Length != Size * Size * 2)
                throw new InvalidOperationException("The terrain write requires an exact 4096x4096 R16 heightmap.");
            TerrainSystem terrain = _world.GetOrCreateSystemManaged<TerrainSystem>();
            WaterSystem water = _world.GetOrCreateSystemManaged<WaterSystem>();
            float seaLevel = water.SeaLevel;
            if (float.IsNaN(seaLevel) || float.IsInfinity(seaLevel))
                throw new InvalidOperationException("CS2 WaterSystem SeaLevel is not finite.");
            double gameOffset = plan.HeightOffsetMetres + seaLevel;
            if (Math.Abs(gameOffset) < 0.01d) gameOffset = 0d;
            else
                Mod.Log.Warn("WorldEngine terrain: the map's sea level changed after planning; the game's height offset becomes "
                    + gameOffset.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " m instead of 0, and the game's water may not show.");
            Mod.Log.Info("WorldEngine terrain: height scale " + plan.HeightScaleMetres.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                + " m, game height offset " + gameOffset.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " m (was "
                + terrain.heightScaleOffset.y.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "), sea level "
                + seaLevel.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            Texture2D texture = new Texture2D(Size, Size, TextureFormat.R16, false, true)
            {
                name = "WorldEngine_Terrain_R16",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            try
            {
                texture.LoadRawTextureData(plan.HeightsR16);
                texture.Apply(false, false);
                terrain.SetTerrainProperties(new float2((float)plan.HeightScaleMetres, (float)gameOffset));
                terrain.ReplaceHeightmap(texture);
            }
            finally { UnityEngine.Object.Destroy(texture); }
        }
        /// <summary>
        /// Width in metres of the terrain the game shows around the playable area. A map that has a
        /// world heightmap reports its size; otherwise ReplaceWorldHeightmap uses the game's default
        /// world size (TerrainSystem.kDefaultWorldSize, four times the default map size in 1.6.4f1).
        /// Returns 0 when neither can be read, which plans no surroundings.
        /// </summary>
        public double SurroundingsSizeMetres()
        {
            TerrainSystem terrain = _world.GetOrCreateSystemManaged<TerrainSystem>();
            if (terrain.worldSize.x > terrain.playableArea.x && !float.IsInfinity(terrain.worldSize.x)) return terrain.worldSize.x;
            FieldInfo? field = typeof(TerrainSystem).GetField("kDefaultWorldSize", BindingFlags.NonPublic | BindingFlags.Static);
            return field?.GetValue(null) is float2 size && size.x > 0 && !float.IsInfinity(size.x) ? size.x : 0d;
        }

        /// <summary>
        /// Writes the planned world heightmap through TerrainSystem.ReplaceWorldHeightmap, after
        /// <see cref="Apply"/> has set the shared height scale and offset. The game requires the
        /// world heightmap to have the playable heightmap's resolution.
        /// </summary>
        public void ApplySurroundings(SurroundingsPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (plan.Resolution != Size || plan.HeightsR16.Length != Size * Size * 2)
                throw new InvalidOperationException("The surroundings write requires an exact 4096x4096 R16 heightmap.");
            TerrainSystem terrain = _world.GetOrCreateSystemManaged<TerrainSystem>();
            Texture2D texture = new Texture2D(Size, Size, TextureFormat.R16, false, true)
            {
                name = "WorldEngine_Surroundings_R16",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            try
            {
                texture.LoadRawTextureData(plan.HeightsR16);
                texture.Apply(false, false);
                terrain.ReplaceWorldHeightmap(texture);
            }
            finally
            {
                // In the editor the game copies the texture; outside it the game keeps it.
                if (!ReferenceEquals(terrain.worldHeightmap, texture)) UnityEngine.Object.Destroy(texture);
            }
            if (Math.Abs(terrain.worldSize.x - plan.SizeMetres) > 1d)
                Mod.Log.Warn("WorldEngine surroundings were planned " + plan.SizeMetres + " m wide but the game shows them " + terrain.worldSize.x + " m wide.");
        }

        private static void Require(TerrainHeightData data)
        {
            if (!data.isCreated || data.resolution.x != Size || data.resolution.z != Size || data.heights.Length != Size * Size)
                throw new InvalidOperationException("CS2 playable terrain CPU data is not the proven 4096x4096 shape.");
        }
    }
}
