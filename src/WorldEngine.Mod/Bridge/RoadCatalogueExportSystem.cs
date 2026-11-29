using System;
using System.IO;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using UnityEngine;
using WorldEngine.Core.Roads;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Writes the road catalogue (the game's own road types) to
    /// &lt;CS2 data folder&gt;/WorldEngine/road-catalogue.txt each time the Map Editor loads.
    /// To refresh the test fixture, copy that file over
    /// tests/WorldEngine.Core.Tests/Fixtures/road-catalogue.txt.
    /// </summary>
    public sealed partial class RoadCatalogueExportSystem : GameSystemBase
    {
        public const string FileName = "road-catalogue.txt";

        public static string CataloguePath => Path.Combine(Application.persistentDataPath, "WorldEngine", FileName);

        protected override void OnCreate()
        {
            base.OnCreate();
            // Loading events still arrive while the system does not update.
            Enabled = false;
        }

        protected override void OnUpdate()
        {
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            if (mode != GameMode.Editor) return;
            try
            {
                var inspector = new RoadPrefabCapabilityInspector(World);
                RoadCatalogue catalogue = inspector.BuildCatalogue();
                string path = CataloguePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temporary = path + ".tmp";
                // The vanilla upgrade prefabs follow as comments (ticket #74).
                var text = new StringBuilder(catalogue.ToText());
                foreach (string line in inspector.UpgradePrefabLines()) text.Append(line).Append('\n');
                File.WriteAllText(temporary, text.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(temporary, path);
                Mod.Log.Info("Road catalogue written: " + catalogue.Types.Count + " road types, " + catalogue.Paths.Count + " path types, game " + catalogue.GameVersion);
            }
            catch (Exception ex)
            {
                Mod.Log.Error("Road catalogue export failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }
}
