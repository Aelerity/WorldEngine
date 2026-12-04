using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.IO.AssetDatabase;
using Colossal.Mathematics;
using Game.Prefabs;
using Game.Prefabs.Terrain;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using WorldEngine.Core.Ground;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Writes a <see cref="GroundPlan"/> into the game's terrain paint exactly, texel by texel, then
    /// reads the paint back to say what the game holds.
    /// <para>
    /// How the game stores paint (CS2 1.6.4f1, Game.dll read with ilspycmd, 2026-11-12):
    /// <c>Game.Rendering.TerrainMaterialSystem</c> keeps <c>m_UserSplatmap</c>, a 4096x4096
    /// <c>R8G8_UNorm</c> RenderTexture over the playable area (public getter <c>UserSplatmap</c>,
    /// which returns <c>Texture2D.blackTexture</c> until the texture is created), and
    /// <c>m_UserSplatmapWorld</c>, 1024x1024 over the world. Both are saved with the map by
    /// <c>Serialize</c> (an AsyncGPUReadback of the raw bytes) and restored by
    /// <c>DeserializeUserSplatmap</c>, which builds a <c>Texture2D</c> of the saved
    /// <c>GraphicsFormat</c>, fills its raw bytes and calls <c>Graphics.CopyTexture(texture2D, target)</c>.
    /// This writer does the same with the plan's bytes, in strips over several frames, so the paint
    /// is exactly the planned one: no brush, no stamp edges. The editor has no splatmap import
    /// (<c>TerrainPanelSystem.ShowImportUserSplatmapPanel</c> is empty in 1.6.4f1).
    /// </para>
    /// <para>
    /// The textures are created on the first brush stroke (<c>TerrainMaterialSystem.ApplyBrush</c>);
    /// on a map never painted, this writer makes one stroke with an all-zero brush texture first,
    /// through the editor's own brush prefab and a slot tool, to have the game create them.
    /// Afterwards it marks the playable area changed (<c>TerrainSystem.OnAreaChanged</c>, as
    /// ApplyBrush does) and asks for the combined splatmap to be redrawn (<c>ForceUpdateWholeSplatmap</c>).
    /// </para>
    /// <para>
    /// Byte layout: R = slot 1 | slot 2 &lt;&lt; 4, G = slot 3 | slot 4 &lt;&lt; 4, row 0 south
    /// (the layout of the game's <c>GenerateTemporaryGridPackedBA</c>; confirmed on Davis and
    /// Innsbruck by the brush writer's read-back of 2026-11-12: 100% of planned texels held paint,
    /// north-south mirrored matches 0 to 11%).
    /// </para>
    /// </summary>
    public sealed class GroundPaintWriter
    {
        /// <summary>Splatmap rows copied per strip (one strip per frame).</summary>
        public const int StripRows = 512;

        private readonly EntityManager _manager;
        private readonly PrefabSystem _prefabs;
        private readonly TerrainMaterialSystem _materials;
        private readonly TerrainSystem _terrain;
        private readonly List<Texture2D> _textures = new List<Texture2D>();
        private readonly string[] _looks = new string[GroundPlan.Slots + 1];

        public GroundPaintWriter(World world)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            _manager = world.EntityManager;
            _prefabs = world.GetOrCreateSystemManaged<PrefabSystem>();
            _materials = world.GetOrCreateSystemManaged<TerrainMaterialSystem>();
            _terrain = world.GetOrCreateSystemManaged<TerrainSystem>();
        }

        /// <summary>
        /// Reads which texture each slot shows on this map, makes sure the game's splatmaps exist and
        /// match the plan, and returns a description of the slots. Throws when the splatmap cannot be
        /// written (wrong size or format, no texture after the creating stroke).
        /// </summary>
        public string Prepare(GroundPlan plan)
        {
            for (int slot = 1; slot <= GroundPlan.Slots; slot++) _looks[slot] = "unknown texture";
            ReadLooks();
            float2 size = _terrain.playableArea;
            if (!(size.x > 0) || math.abs(size.x - (float)plan.MapSizeMetres) > 1f)
                throw new InvalidOperationException("the map is " + size.x.ToString("0", CultureInfo.InvariantCulture) + " m wide, the plan " + plan.MapSizeMetres.ToString("0", CultureInfo.InvariantCulture) + " m");
            if (!(_materials.UserSplatmap is RenderTexture)) CreateSplatmaps();
            if (!(_materials.UserSplatmap is RenderTexture target))
                throw new InvalidOperationException("the game did not create its splatmap");
            if (target.width != plan.Texels || target.height != plan.Texels || target.graphicsFormat != GraphicsFormat.R8G8_UNorm)
                throw new InvalidOperationException("the game's splatmap is " + target.width + " x " + target.height + " " + target.graphicsFormat
                    + ", the plan " + plan.Texels + " x " + plan.Texels + " R8G8_UNorm");
            var text = new List<string>();
            for (int slot = 1; slot <= GroundPlan.Slots; slot++) text.Add("slot " + slot + " = " + _looks[slot]);
            return string.Join("; ", text);
        }

        /// <summary>The texture of a slot on this map, as read by <see cref="Prepare"/>.</summary>
        public string Look(int slot) => _looks[slot];

        /// <summary>Strips the plan is written in.</summary>
        public static int Strips(GroundPlan plan) => (plan.Texels + StripRows - 1) / StripRows;

        /// <summary>Copies one strip of the plan into the game's splatmap. Main thread.</summary>
        public void WriteStrip(GroundPlan plan, int strip)
        {
            if (!(_materials.UserSplatmap is RenderTexture target)) throw new InvalidOperationException("the game's splatmap is gone");
            int texels = plan.Texels, y0 = strip * StripRows, rows = Math.Min(StripRows, texels - y0);
            Texture2D texture = NewTexture("WorldEngine ground paint", texels, rows);
            NativeArray<byte> raw = texture.GetRawTextureData<byte>();
            NativeArray<byte>.Copy(plan.PackedTexels, y0 * texels * 2, raw, 0, rows * texels * 2);
            texture.Apply(false, true);
            Graphics.CopyTexture(texture, 0, 0, 0, 0, texels, rows, target, 0, 0, 0, y0);
        }

        /// <summary>
        /// Writes the plan's paint, averaged, into the playable area's part of the world splatmap (as
        /// the brush paints both), marks the area changed and asks the game to redraw the paint;
        /// then starts reading the playable splatmap back. Returns a note when the world splatmap was not written.
        /// </summary>
        public AsyncGPUReadbackRequest Finish(GroundPlan plan, out string? note)
        {
            try { note = WriteWorld(plan); }
            catch (Exception ex) { note = "the world splatmap around the map was not written: " + ex.Message; }
            float2 offset = _terrain.playableOffset, size = _terrain.playableArea;
            _terrain.OnAreaChanged(new Bounds2(offset, offset + size));
            _materials.ForceUpdateWholeSplatmap();
            return AsyncGPUReadback.Request(_materials.UserSplatmap);
        }

        private string? WriteWorld(GroundPlan plan)
        {
            if (!(_materials.UserSplatmapWorld is RenderTexture world)) return "the game has no world splatmap; only the playable splatmap was written";
            float2 worldSize = _terrain.worldSize, worldOffset = _terrain.worldOffset, offset = _terrain.playableOffset, size = _terrain.playableArea;
            double x0 = (offset.x - worldOffset.x) / worldSize.x * world.width, y0 = (offset.y - worldOffset.y) / worldSize.y * world.height;
            double w = size.x / worldSize.x * world.width, h = size.y / worldSize.y * world.height;
            int ix = (int)Math.Round(x0), iy = (int)Math.Round(y0), iw = (int)Math.Round(w), ih = (int)Math.Round(h);
            if (Math.Abs(x0 - ix) > 0.01 || Math.Abs(y0 - iy) > 0.01 || Math.Abs(w - iw) > 0.01 || iw != ih || iw < 1 || plan.Texels % iw != 0
                || ix < 0 || iy < 0 || ix + iw > world.width || iy + ih > world.height || world.graphicsFormat != GraphicsFormat.R8G8_UNorm)
                return "the world splatmap does not line up with the playable area (" + w.ToString("0.##", CultureInfo.InvariantCulture) + " texels at "
                    + x0.ToString("0.##", CultureInfo.InvariantCulture) + ", " + y0.ToString("0.##", CultureInfo.InvariantCulture) + "); only the playable splatmap was written";
            int block = plan.Texels / iw, texels = plan.Texels;
            var bytes = new byte[iw * ih * 2];
            byte[] packed = plan.PackedTexels;
            var sums = new int[4];
            for (int y = 0; y < ih; y++)
                for (int x = 0; x < iw; x++)
                {
                    Array.Clear(sums, 0, 4);
                    for (int by = 0; by < block; by++)
                    {
                        int row = (y * block + by) * texels;
                        for (int bx = 0; bx < block; bx++)
                        {
                            int i = (row + x * block + bx) * 2;
                            sums[0] += packed[i] & 15; sums[1] += packed[i] >> 4; sums[2] += packed[i + 1] & 15; sums[3] += packed[i + 1] >> 4;
                        }
                    }
                    int count = block * block, j = (y * iw + x) * 2;
                    bytes[j] = (byte)(Average(sums[0], count) | Average(sums[1], count) << 4);
                    bytes[j + 1] = (byte)(Average(sums[2], count) | Average(sums[3], count) << 4);
                }
            Texture2D texture = NewTexture("WorldEngine ground paint (world)", iw, ih);
            NativeArray<byte> raw = texture.GetRawTextureData<byte>();
            NativeArray<byte>.Copy(bytes, raw, bytes.Length);
            texture.Apply(false, true);
            Graphics.CopyTexture(texture, 0, 0, 0, 0, iw, ih, world, 0, 0, ix, iy);
            return null;
        }

        private Texture2D NewTexture(string name, int width, int height)
        {
            var texture = new Texture2D(width, height, GraphicsFormat.R8G8_UNorm, TextureCreationFlags.DontInitializePixels | TextureCreationFlags.DontUploadUponCreate)
            {
                name = name,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            _textures.Add(texture);
            return texture;
        }

        private static int Average(int sum, int count) => Math.Min(15, (sum + count / 2) / count);

        /// <summary>One line per slot: what was planned and what the game's splatmap holds, texel by texel.</summary>
        public List<string> Check(AsyncGPUReadbackRequest request, GroundPlan plan)
        {
            if (!request.done || request.hasError)
                return new List<string> { "Read-back: the game's splatmap could not be read back (" + (request.hasError ? "error" : "timed out") + "); what the slots hold is unknown" };
            if (request.width != plan.Texels || request.height != plan.Texels)
                return new List<string> { "Read-back: the splatmap read back is " + request.width + " x " + request.height + ", the plan " + plan.Texels + " x " + plan.Texels };
            NativeArray<byte> data = request.GetData<byte>();
            if (data.Length < plan.PackedTexels.Length)
                return new List<string> { "Read-back: " + data.Length + " bytes for a " + request.width + " x " + request.height + " splatmap, expected two per texel" };
            var held = new byte[plan.PackedTexels.Length];
            NativeArray<byte>.Copy(data, held, held.Length);
            double texelKm2 = plan.TexelMetres * plan.TexelMetres / 1e6;
            return GroundPaintCheck.Lines(GroundPaintCheck.Compare(plan.PackedTexels, held, plan.Texels), texelKm2, Look);
        }

        /// <summary>Frees the strip textures; call once the GPU has used them (after the read-back).</summary>
        public void Release()
        {
            foreach (Texture2D texture in _textures) if (texture != null) UnityEngine.Object.Destroy(texture);
            _textures.Clear();
        }

        /// <summary>
        /// Every set of terrain textures the game has (TerrainRenderSettingsPrefab; from game 1.7.0 five: the default
        /// temperate one and alpine, arid, Mediterranean and tropic), with the textures of its ground and its four paint
        /// slots, and which one this map shows. One line each, for the log.
        /// </summary>
        /// <summary>The game's terrain sets by prefab name, as found in its data (resources.assets, 1.7.0f1).</summary>
        public static readonly string[] TerrainSetNames =
        {
            "DefaultTerrainRenderSettings", "DefaultAlpineTerrainRenderSettings", "DefaultAridTerrainRenderSettings",
            "DefaultMediterraneanTerrainRenderSettings", "DefaultTropicTerrainRenderSettings"
        };

        /// <summary>
        /// Switches the map to one of the game's sets of terrain textures, as the editor's Environment panel does:
        /// <c>TerrainMaterialSystem.currentTerrainRenderSettings</c> (its setter stores the prefab and calls
        /// <c>ApplyRenderSettings</c>; game 1.7.0f1, read from Game.dll 2026-12-02). Returns what happened, for the log.
        /// </summary>
        public string UseTerrainSet(string prefabName)
        {
            try
            {
                if (!_prefabs.TryGetPrefab(new PrefabID(nameof(TerrainRenderSettingsPrefab), prefabName), out PrefabBase prefab) || !(prefab is TerrainRenderSettingsPrefab)
                    || !_prefabs.TryGetEntity(prefab, out Entity entity) || entity == Entity.Null)
                    return "terrain textures: the game has no set '" + prefabName + "' (a game before 1.7.0?); the map keeps its own";
                if (_materials.currentTerrainRenderSettings == entity) return "terrain textures: the map already shows '" + prefabName + "'";
                _materials.currentTerrainRenderSettings = entity;
                return "terrain textures: the map now shows '" + prefabName + "'";
            }
            catch (Exception ex) { return "terrain textures: could not switch to '" + prefabName + "' (" + ex.Message + "); the map keeps its own"; }
        }

        public List<string> DescribeTerrainSets()
        {
            var lines = new List<string>();
            try
            {
                Entity current = _materials.currentTerrainRenderSettings;
                // By name (read from the game's data, 1.7.0f1): a query for prefab entities with TerrainRenderSettingsData finds none.
                foreach (string name in TerrainSetNames)
                {
                    if (!_prefabs.TryGetPrefab(new PrefabID(nameof(TerrainRenderSettingsPrefab), name), out PrefabBase prefab) || !(prefab is TerrainRenderSettingsPrefab set))
                    {
                        lines.Add("terrain set '" + name + "': the game has no such set");
                        continue;
                    }
                    string Name(AssetReference<TextureAsset> texture)
                    {
                        try { TextureAsset? asset = texture; return asset == null ? "none" : asset.name; }
                        catch (Exception ex) { return "unreadable (" + ex.Message + ")"; }
                    }
                    bool isCurrent = _prefabs.TryGetEntity(set, out Entity entity) && entity == current;
                    lines.Add("terrain set '" + set.name + "'" + (isCurrent ? " (this map's)" : string.Empty) + ": grass " + Name(set.m_GrassDiffuse) + ", dirt " + Name(set.m_DirtDiffuse)
                        + ", rock " + Name(set.m_RockDiffuse) + "; slots 1-4 " + Name(set.m_Extra1Diffuse) + ", " + Name(set.m_Extra2Diffuse) + ", " + Name(set.m_Extra3Diffuse) + ", " + Name(set.m_Extra4Diffuse));
                }
            }
            catch (Exception ex) { lines.Add("terrain sets could not be listed: " + ex.Message); }
            return lines;
        }

        private void ReadLooks()
        {
            try
            {
                Entity settings = _materials.currentTerrainRenderSettings;
                if (settings == Entity.Null || !_prefabs.TryGetPrefab(settings, out PrefabBase prefab) || !(prefab is TerrainRenderSettingsPrefab render)) return;
                AssetReference<TextureAsset>[] slots = { null!, render.m_Extra1Diffuse, render.m_Extra2Diffuse, render.m_Extra3Diffuse, render.m_Extra4Diffuse };
                for (int slot = 1; slot <= GroundPlan.Slots; slot++)
                {
                    try
                    {
                        TextureAsset? texture = slots[slot];
                        if (texture != null) _looks[slot] = "'" + texture.name + "' (render settings '" + render.name + "')";
                    }
                    catch (Exception ex) { _looks[slot] = "unreadable texture (" + ex.Message + ")"; }
                }
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine ground paint: could not read the map's terrain render settings: " + ex.Message); }
        }

        /// <summary>
        /// Has the game create its splatmaps: one stroke of the editor's brush with an all-zero brush
        /// texture (paints nothing) in a corner of the map, through any slot tool.
        /// </summary>
        private void CreateSplatmaps()
        {
            Entity brushEntity = Entity.Null, tool = Entity.Null;
            BrushPrefab? brushPrefab = null;
            EntityQuery brushes = _manager.CreateEntityQuery(ComponentType.ReadOnly<BrushData>(), ComponentType.ReadOnly<PrefabData>());
            try
            {
                using (NativeArray<Entity> entities = brushes.ToEntityArray(Allocator.Temp))
                    foreach (Entity entity in entities)
                        if (_prefabs.TryGetPrefab(entity, out PrefabBase prefab) && prefab is BrushPrefab found) { brushEntity = entity; brushPrefab = found; break; }
            }
            finally { brushes.Dispose(); }
            EntityQuery tools = _manager.CreateEntityQuery(ComponentType.ReadOnly<TerraformingData>(), ComponentType.ReadOnly<PrefabData>());
            try
            {
                using (NativeArray<Entity> entities = tools.ToEntityArray(Allocator.Temp))
                    foreach (Entity entity in entities)
                    {
                        if (_manager.GetComponentData<TerraformingData>(entity).m_Target != TerraformingTarget.Material) continue;
                        if (!_prefabs.TryGetPrefab(entity, out PrefabBase prefab) || !(prefab is TerraformingPrefab)) continue;
                        if (!prefab.TryGet(out TerrainMaterialProperties properties)) continue;
                        TerrainMaterialType type = properties.m_Type;
                        if (type != TerrainMaterialType.Extra1 && type != TerrainMaterialType.Extra2 && type != TerrainMaterialType.Extra3 && type != TerrainMaterialType.Extra4) continue;
                        tool = entity;
                        break;
                    }
            }
            finally { tools.Dispose(); }
            if (brushPrefab == null || tool == Entity.Null) throw new InvalidOperationException("the map has no paint yet and the game has no terrain brush or material tool to create it with");

            var empty = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { name = "WorldEngine empty brush", hideFlags = HideFlags.HideAndDontSave };
            _textures.Add(empty);
            empty.SetPixels32(new Color32[16]);
            empty.Apply(false, true);
            float2 offset = _terrain.playableOffset;
            var brush = new Brush
            {
                m_Tool = tool,
                m_Position = new float3(offset.x + 8f, 0f, offset.y + 8f),
                m_Angle = 0f,
                m_Size = 8f,
                m_Strength = 1f,
                m_Opacity = 1f
            };
            brush.m_Target = brush.m_Position;
            brush.m_Start = brush.m_Position;
            Texture2D original = brushPrefab.m_Texture;
            brushPrefab.m_Texture = empty;
            try { _materials.ApplyBrush(brush, brushEntity); }
            finally { brushPrefab.m_Texture = original; }
        }
    }
}
