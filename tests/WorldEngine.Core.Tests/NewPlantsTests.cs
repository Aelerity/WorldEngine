using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The plants of the game's update of 2 December 2026 (names read from the game's Environment
    /// pack): each is sorted into a kind, and weighs next to nothing where it does not grow. Before,
    /// a name the tables did not know weighed 1 in every climate.
    /// </summary>
    internal static class NewPlantsTests
    {
        // Köppen-Geiger codes (Beck et al.): 1 Af tropical rainforest, 4 BWh hot desert, 8 Csa hot-summer Mediterranean, 26 Dfb warm-summer continental.
        private const int Tropical = 1, Desert = 4, Mediterranean = 8, Continental = 26;

        public static int Run()
        {
            int checks = 0;
            // The trial switches of 2026-12-03 change nothing until they are set.
            double before = TreeClimate.For(1, TreeRegion.Other).ConiferOdds;
            TreeClimate.Tuned = true;
            try { Check(TreeClimate.For(1, TreeRegion.Other).ConiferOdds < before / 5 && TreeClimate.For(27, TreeRegion.Europe).ConiferOdds == 2.5, "tuned: tropical hills keep to broadleaf and palm, other zones are as before"); checks++; }
            finally { TreeClimate.Tuned = false; }
            Check(TreeClimate.For(1, TreeRegion.Other).ConiferOdds == before, "untuned: as before"); checks++;
            Check(WorldEngine.Core.Import.MapTheme.For(38.54, -121.74) == "NA" && WorldEngine.Core.Import.MapTheme.For(22.2, -159.5) == "NA" && WorldEngine.Core.Import.MapTheme.For(-23.5, -46.6) == "NA", "the Americas and Hawaii take the North American theme"); checks++;
            Check(WorldEngine.Core.Import.MapTheme.For(46.55, 7.89) == "EU" && WorldEngine.Core.Import.MapTheme.For(-32.9, 151.7) == "EU" && WorldEngine.Core.Import.MapTheme.For(35.7, 139.7) == "EU", "everywhere else takes the European theme"); checks++;
            var (wx, wz) = WorldEngine.Core.Import.ClimatePlan.WindTowards(90);
            Check(Math.Abs(wx + 1) < 1e-9 && Math.Abs(wz) < 1e-9, "wind from the east blows to the west"); checks++;
            (wx, wz) = WorldEngine.Core.Import.ClimatePlan.WindTowards(0);
            Check(Math.Abs(wx) < 1e-9 && Math.Abs(wz + 1) < 1e-9, "wind from the north blows to the south"); checks++;
            using (var json = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"properties\":{\"parameter\":{\"WD10M\":{\"JAN\":63.0,\"ANN\":66.4}}},\"parameters\":{\"WD10M\":{\"units\":\"Degrees\"}}}")))
            { Check(WorldEngine.Core.Import.ClimateLayer.ReadWind(json) == 66.4, "wind: the yearly direction is read"); checks++; }
            using (var json = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"properties\":{\"parameter\":{\"WD10M\":{\"ANN\":-999.0}}}}")))
            { Check(WorldEngine.Core.Import.ClimateLayer.ReadWind(json) == null, "wind: the source's fill value is no direction"); checks++; }
            Check(WorldEngine.Core.Import.WaterLook.For("Af") == WorldEngine.Core.Import.WaterLook.Tropical && WorldEngine.Core.Import.WaterLook.For("ET") == WorldEngine.Core.Import.WaterLook.Cold
                && WorldEngine.Core.Import.WaterLook.For("Csa") == null && WorldEngine.Core.Import.WaterLook.For("Dfb") == null && WorldEngine.Core.Import.WaterLook.For("") == null,
                "water look: turquoise in the tropics, fjord water in polar and alpine climates, the map's own elsewhere"); checks++;
            Check(WorldEngine.Core.Import.WaterLook.ColourFor(WorldEngine.Core.Import.WaterLook.Tropical) is (float wr, float wg, float wb) && Math.Abs(wr - 0.2588f) < 1e-3 && Math.Abs(wg - 0.6784f) < 1e-3 && Math.Abs(wb - 0.7176f) < 1e-3
                && WorldEngine.Core.Import.WaterLook.ColourFor(WorldEngine.Core.Import.WaterLook.Cold) == null, "water look: the tropical copy carries the owner's colour, the cold look is stock"); checks++;
            Check(new[] { "blue", "river", "glacial" }.All(n => WorldEngine.Core.Import.WaterLook.TrialValues(n) is WorldEngine.Core.Import.WaterLookValues v && v.BasePrefab.EndsWith("WaterRenderSettings") && v.AbsorptionDistance > 0f)
                && WorldEngine.Core.Import.WaterLook.TrialValues(null) == null && WorldEngine.Core.Import.WaterLook.TrialValues("off") == null, "water look: the three looks on trial have values and nothing else is a trial");
            Check(WorldEngine.Core.Import.WaterLook.Choose("Af", true, 0, 0) == "tropical" && WorldEngine.Core.Import.WaterLook.Choose("Csa", true, 0.1, 0) == "blue"
                && WorldEngine.Core.Import.WaterLook.Choose("Csb", true, 0, 0) == null && WorldEngine.Core.Import.WaterLook.Choose("Cfa", true, 0.05, 0) == null,
                "water look: turquoise on tropical coasts, deep blue on hot-summer Mediterranean coasts, the map's own on other coasts");
            Check(WorldEngine.Core.Import.WaterLook.Choose("ET", false, 0.001, 0) == "glacial" && WorldEngine.Core.Import.WaterLook.Choose("ET", true, 0, 0) == "fjord",
                "water look: glacial inland and fjord by the sea in polar and alpine climates");
            Check(WorldEngine.Core.Import.WaterLook.Choose("Cfa", false, 0.07, 0.01) == "river" && WorldEngine.Core.Import.WaterLook.Choose("Csa", false, 0.002, 0) == null
                && WorldEngine.Core.Import.WaterLook.Choose("Dfb", false, 0.03, 0.2) == null && WorldEngine.Core.Import.WaterLook.Choose("", true, 0, 0) == null,
                "water look: murky only where large rivers are the main water and there is no sea");
            Check(WorldEngine.Core.Ground.GroundPaintTable.For(WorldEngine.Core.Ground.GroundClass.Town, WorldEngine.Core.Ground.TerrainSet.Arid) == null, "built-up land is not painted unless the trial sets a paint"); checks++;
            WorldEngine.Core.Ground.GroundPaintTable.AridTown = new WorldEngine.Core.Ground.GroundPaint(3, 150);
            try { Check(WorldEngine.Core.Ground.GroundPaintTable.For(WorldEngine.Core.Ground.GroundClass.Town, WorldEngine.Core.Ground.TerrainSet.Arid)!.Slot == 3
                && WorldEngine.Core.Ground.GroundPaintTable.For(WorldEngine.Core.Ground.GroundClass.Town, WorldEngine.Core.Ground.TerrainSet.Temperate) == null, "the trial paints built-up land on the arid set only"); checks++; }
            finally { WorldEngine.Core.Ground.GroundPaintTable.AridTown = null; }
            Check(Species("SaguaroCactusTree01", 9).Genus == TreeGenus.Cactus && Species("BarrelCactusBush01", 1).Genus == TreeGenus.Cactus
                && Species("PricklyPearBush01", 2).Genus == TreeGenus.Cactus, "cacti are cacti, tree or bush"); checks++;
            Check(Species("AgaveBush02", 1).Genus == TreeGenus.Succulent && Species("YuccaTree01", 6).Genus == TreeGenus.Succulent, "agave and yucca are succulents"); checks++;
            Check(Species("CoconutPalmTree01", 15).Class == TreeClass.Palm && Species("SylvesterPalmTree01", 12).Genus == TreeGenus.Palm, "palms are palms"); checks++;
            Check(Species("CherryBlossomTree02", 8).Class == TreeClass.Broadleaf && Species("CherryBlossomTree02", 8).Genus == TreeGenus.Cherry, "a cherry blossom is a park tree, not an orchard's"); checks++;
            Check(Species("OliveTree01", 7).Class == TreeClass.Fruit && Species("OliveTree01", 7).Genus == TreeGenus.Olive, "olives grow in orchards"); checks++;
            Check(Species("StonePineTree01", 18).Class == TreeClass.Conifer && Species("StonePineTree01", 18).Genus == TreeGenus.StonePine, "a stone pine is not a northern pine"); checks++;
            Check(Species("CypressTree01", 18).Genus == TreeGenus.Cypress && Species("SycamoreMapleTree01", 20).Genus == TreeGenus.Maple
                && Species("BambooTree01", 10).Genus == TreeGenus.Bamboo && Species("GumTree01", 25).Genus == TreeGenus.Eucalyptus
                && Species("FigTree01", 10).Genus == TreeGenus.Fig && Species("CabbageTree01", 8).Genus == TreeGenus.CabbageTree, "the other new trees have their kinds"); checks++;
            Check(Species("OakTree01", 20).Genus == TreeGenus.Oak && Species("PineTree01", 20).Genus == TreeGenus.Pine && Species("EuropeanSpruce01", 20).Genus == TreeGenus.Spruce
                && Species("NA_LondonPlaneTree01", 20).Genus == TreeGenus.Plane && Species("GreenBushWild01", 1).Genus == TreeGenus.Bush
                && Species("FlowerBushWild01", 1).Genus == TreeGenus.FlowerBush && Species("AppleTree01", 6).Class == TreeClass.Fruit, "the trees the game had keep their kinds"); checks++;

            TreeClimate cold = TreeClimate.For(Continental, TreeRegion.Europe), dry = TreeClimate.For(Desert, TreeRegion.NorthAmerica),
                med = TreeClimate.For(Mediterranean, TreeRegion.Europe), wet = TreeClimate.For(Tropical, TreeRegion.Other);
            foreach (string name in new[] { "SaguaroCactusTree01", "BarrelCactusBush01", "AgaveBush01", "YuccaTree01", "CoconutPalmTree01", "BambooTree01", "GumTree01", "FigTree01", "OliveTree01", "StonePineTree01" })
            {
                Check(cold.Weight(Species(name, 8)) <= 0.1 + 1e-9, name + " does not grow in a continental climate: " + cold.Weight(Species(name, 8))); checks++;
            }
            Check(dry.Weight(Species("SaguaroCactusTree01", 9)) >= 2 && dry.Weight(Species("AgaveBush01", 1)) >= 2, "cacti and agaves grow in the desert"); checks++;
            Check(med.Weight(Species("OliveTree01", 7)) >= 2 && med.Weight(Species("CypressTree01", 18)) >= 2 && med.Weight(Species("StonePineTree01", 18)) >= 2, "olive, cypress and stone pine grow around the Mediterranean"); checks++;
            // Davis (Csa, North America): the trees it had still make the place; the Mediterranean and desert plants are accents.
            TreeClimate davis = TreeClimate.For(Mediterranean, TreeRegion.NorthAmerica);
            double oak = davis.Weight(Species("OakTree01", 15)), plane = davis.Weight(Species("NA_LondonPlaneTree01", 7));
            foreach (string name in new[] { "Cypress01", "StonePine01", "FigTree01", "GumTree01", "CabbageTree01", "Bamboo01", "YuccaTree01", "SaguaroCactus01" })
            {
                Check(davis.Weight(Species(name, 12)) <= oak / 5 && davis.Weight(Species(name, 12)) <= plane / 3, name + " is an accent in Davis: " + davis.Weight(Species(name, 12)) + " against oak " + oak); checks++;
            }
            Check(davis.Weight(Species("Agave01", 2)) <= davis.Weight(Species("GreenBushWild01", 2)) / 5 && davis.Weight(Species("BarrelCactus01", 1)) <= 0.1, "agave and cactus bushes are rare in Davis"); checks++;
            Check(davis.Weight(Species("OliveTree01", 13)) < davis.Weight(Species("AppleTree01", 6)), "Davis orchards are not mostly olives"); checks++;
            Check(wet.Weight(Species("CoconutPalmTree01", 15)) >= 2 && wet.Weight(Species("BambooTree01", 10)) >= 1.5, "palms and bamboo grow in the tropics"); checks++;
            Check(cold.Weight(Species("CherryBlossomTree01", 8)) <= 0.1 && cold.Weight(Species("SycamoreMapleTree01", 20)) >= 1, "maple grows in temperate places; cherry blossom is planted where the map names a cherry, not by climate"); checks++;
            Check(cold.Weight(Species("OakTree01", 20)) > 20 * cold.Weight(Species("SaguaroCactusTree01", 9)), "an oak far outweighs a saguaro there"); checks++;
            // The game's terrain texture sets ("biomes") go by the same climates.
            Check(Ground.TerrainSets.For(cold) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(dry) == Ground.TerrainSet.Arid
                && Ground.TerrainSets.For(med) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(wet) == Ground.TerrainSet.Tropical
                && Ground.TerrainSets.For(TreeClimate.For(27, TreeRegion.Europe)) == Ground.TerrainSet.Alpine, "each climate gets its terrain set (Dfc, subarctic: alpine; Mediterranean keeps the temperate one)"); checks++;
            // Yosemite, 2026-12-03: a high mountain place in a continental climate gets the alpine set; a high plain, a low valley and other climates do not.
            Check(Ground.TerrainSets.For(cold, 1900, 1000) == Ground.TerrainSet.Alpine && Ground.TerrainSets.For(cold, 1045, 200) == Ground.TerrainSet.Temperate
                && Ground.TerrainSets.For(cold, 300, 900) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(med, 1900, 1000) == Ground.TerrainSet.Temperate
                && Ground.TerrainSets.For(dry, 1900, 1000) == Ground.TerrainSet.Arid, "mountain places in a continental climate get the alpine set"); checks++;
            // 2026-12-03: the Mediterranean set only around the Mediterranean Sea (Volos, Monaco, Barcelona), not for Davis or San Francisco.
            Check(Ground.TerrainSets.For(med, 39.36, 22.94, 50, 100) == Ground.TerrainSet.Mediterranean && Ground.TerrainSets.For(med, 43.73, 7.43, 100, 700) == Ground.TerrainSet.Mediterranean
                && Ground.TerrainSets.For(med, 41.39, 2.17, 50, 100) == Ground.TerrainSet.Mediterranean && Ground.TerrainSets.For(med, 38.54, -121.74, 20, 10) == Ground.TerrainSet.Temperate
                && Ground.TerrainSets.For(med, 37.79, -122.41, 50, 200) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(cold, 45.0, 10.0, 100, 100) == Ground.TerrainSet.Temperate,
                "the Mediterranean set is for Mediterranean climates around the Mediterranean Sea only"); checks++;
            Check(Ground.TerrainSets.PrefabName(Ground.TerrainSet.Temperate) == "DefaultTerrainRenderSettings" && Ground.TerrainSets.PrefabName(Ground.TerrainSet.Tropical) == "DefaultTropicTerrainRenderSettings",
                "the sets carry the game's prefab names"); checks++;
            Check(Ground.GroundPaintTable.For(Ground.GroundClass.DryGrass, Ground.TerrainSet.Arid) == null && Ground.GroundPaintTable.For(Ground.GroundClass.DryGrass, Ground.TerrainSet.Temperate) != null,
                "dry grassland is left to the arid set's own dry ground, and painted elsewhere"); checks++;
            Check(Ground.GroundPaintTable.For(Ground.GroundClass.FarmlandPloughed, Ground.TerrainSet.Alpine) == null && Ground.GroundPaintTable.For(Ground.GroundClass.FarmlandPloughed, Ground.TerrainSet.Temperate) != null,
                "ploughed fields are not painted with the alpine set's gravel"); checks++;
            Check(Ground.GroundPaintTable.For(Ground.GroundClass.Sand, Ground.TerrainSet.Tropical)!.Slot == Ground.GroundPaintTable.SandSlot, "sand is slot 4 in every set"); checks++;
            Console.WriteLine("New plants tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static TreeSpeciesInfo Species(string name, float height) => new TreeSpeciesInfo(name, height);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException("New plants: " + what);
        }
    }
}
