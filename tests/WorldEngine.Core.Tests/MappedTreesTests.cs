using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using WorldEngine.Core.Import;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// <see cref="MappedTrees"/>: the leaf type of a mapped wood, the tree of a mapped orchard and the genus of a
    /// mapped tree decide what is planted there; where the map says nothing the climate still does.
    /// </summary>
    internal static class MappedTreesTests
    {
        // One degree is 1000 m here: a wood of needle trees (x 0..400, z 0..400), an olive orchard (x 600..900, z 0..300),
        // an almond orchard (x 600..900, z 500..800), an oak at (-500, -500), a wood with no leaf type, and a pine tree row.
        private const string Xml = @"<osm>
<node id=""1"" lat=""0.0"" lon=""0.0""/><node id=""2"" lat=""0.0"" lon=""0.4""/><node id=""3"" lat=""0.4"" lon=""0.4""/><node id=""4"" lat=""0.4"" lon=""0.0""/>
<node id=""5"" lat=""0.0"" lon=""0.6""/><node id=""6"" lat=""0.0"" lon=""0.9""/><node id=""7"" lat=""0.3"" lon=""0.9""/><node id=""8"" lat=""0.3"" lon=""0.6""/>
<node id=""9"" lat=""0.5"" lon=""0.6""/><node id=""10"" lat=""0.5"" lon=""0.9""/><node id=""11"" lat=""0.8"" lon=""0.9""/><node id=""12"" lat=""0.8"" lon=""0.6""/>
<node id=""13"" lat=""-0.5"" lon=""-0.5""><tag k=""natural"" v=""tree""/><tag k=""species"" v=""Quercus lobata""/></node>
<node id=""14"" lat=""-0.9"" lon=""0.0""/><node id=""15"" lat=""-0.9"" lon=""0.3""/><node id=""16"" lat=""-0.7"" lon=""0.3""/><node id=""17"" lat=""-0.7"" lon=""0.0""/>
<node id=""18"" lat=""0.9"" lon=""-0.9""/><node id=""19"" lat=""0.9"" lon=""-0.6""/>
<node id=""20"" lat=""-0.2"" lon=""-0.9""><tag k=""natural"" v=""tree""/><tag k=""species"" v=""Prunus serrulata""/></node>
<node id=""21"" lat=""0.3"" lon=""-0.9""><tag k=""natural"" v=""tree""/><tag k=""species"" v=""Prunus dulcis""/></node>
<way id=""100""><nd ref=""1""/><nd ref=""2""/><nd ref=""3""/><nd ref=""4""/><nd ref=""1""/><tag k=""natural"" v=""wood""/><tag k=""leaf_type"" v=""needleleaved""/></way>
<way id=""101""><nd ref=""5""/><nd ref=""6""/><nd ref=""7""/><nd ref=""8""/><nd ref=""5""/><tag k=""landuse"" v=""orchard""/><tag k=""trees"" v=""olive_trees""/></way>
<way id=""102""><nd ref=""9""/><nd ref=""10""/><nd ref=""11""/><nd ref=""12""/><nd ref=""9""/><tag k=""landuse"" v=""orchard""/><tag k=""produce"" v=""almond""/></way>
<way id=""103""><nd ref=""14""/><nd ref=""15""/><nd ref=""16""/><nd ref=""17""/><nd ref=""14""/><tag k=""natural"" v=""wood""/></way>
<way id=""104""><nd ref=""18""/><nd ref=""19""/><tag k=""natural"" v=""tree_row""/><tag k=""genus"" v=""Pinus""/></way>
</osm>";

        public static int Run()
        {
            int checks = 0;
            MappedTrees mapped;
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(Xml)))
                mapped = MappedTrees.FromXml(stream, 4000, (lat, lon) => new RoadPoint(lon * 1000, lat * 1000), CancellationToken.None);
            Check(mapped.Woods == 1 && mapped.Orchards == 2 && mapped.Trees == 3, "one wood with a leaf type, two orchards, two trees and a tree row are read: " + mapped.Summary()); checks++;
            Check(mapped.LeafAt(200, 200) == MappedLeaf.Conifer && mapped.LeafAt(-200, 200) == MappedLeaf.Unknown, "the wood is of needle trees; outside it nothing is known"); checks++;
            Check(mapped.LeafAt(150, -800) == MappedLeaf.Unknown && mapped.GenusAt(150, -800) == null, "a wood without a leaf type says nothing"); checks++;
            Check(mapped.GenusAt(750, 150) == TreeGenus.Olive && mapped.GenusAt(750, 650) == TreeGenus.Other, "the olive orchard is olive, the almond orchard another fruit tree"); checks++;
            Check(mapped.GenusAt(-500, -500) == TreeGenus.Oak && mapped.GenusAt(-500, -500 + 2 * MappedTrees.TreeReachMetres) == null, "the oak speaks for the trees near it only"); checks++;
            Check(mapped.GenusAt(-750, 900) == TreeGenus.Pine && mapped.LeafAt(-750, 900) == MappedLeaf.Conifer, "a row of pines is pine, and so of needle trees"); checks++;

            // The kinds planted: in the needle wood nearly all conifers, whatever the climate would say.
            var climate = new ForestClimate(38.5, null, 4000, TreeClimate.For(8, TreeRegion.NorthAmerica));
            int conifers = 0, total = 400;
            for (int i = 0; i < total; i++)
                if (SpeciesMix.ClassOf(TreeOrigin.TreeCover, 200, 200, unchecked((uint)i * 2654435761u), 7u, climate, MappedLeaf.Conifer) == TreeClass.Conifer) conifers++;
            Check(conifers > total * 0.8, "a wood mapped as needle trees is planted with conifers: " + conifers + " of " + total); checks++;
            int inPark = 0;
            for (int i = 0; i < total; i++)
                if (SpeciesMix.ClassOf(TreeOrigin.Park, 200, 200, unchecked((uint)i * 2654435761u), 7u, climate, MappedLeaf.Broadleaf) == TreeClass.Conifer) inPark++;
            Check(inPark < total * 0.2, "trees mapped as broadleaved are planted so: " + inPark + " conifers of " + total); checks++;

            // The species: olives in the olive orchard, the apple tree in the almond orchard, an oak by the mapped oak.
            TreeSpeciesInfo[] game = new[] { "AppleTree01", "OliveTree01", "OakTree01", "BirchTree01", "PineTree01", "CherryBlossom01", "GreenBushWild01" }
                .Select(n => new TreeSpeciesInfo(n, n.Contains("Bush") ? 2f : 12f)).ToArray();
            float[] x = { 750, 750, -500, -200 }, z = { 150, 650, -500, 200 };
            var origins = new[] { TreeOrigin.Orchard, TreeOrigin.Orchard, TreeOrigin.Park, TreeOrigin.TreeCover };
            var plain = new TreesPlan(x, z, new uint[] { 11, 22, 33, 44 }, origins, false);
            TreesPlan plan = plain.WithClasses(new[] { TreeClass.Fruit, TreeClass.Fruit, TreeClass.Broadleaf, TreeClass.Broadleaf }, 7u, TreeClimate.For(8, TreeRegion.NorthAmerica), mapped);
            Check(game[plan.Species(0, game)].Name == "OliveTree01", "the olive orchard gets olive trees: " + game[plan.Species(0, game)].Name); checks++;
            Check(game[plan.Species(1, game)].Name == "AppleTree01", "the almond orchard gets the game's other fruit tree: " + game[plan.Species(1, game)].Name); checks++;
            Check(game[plan.Species(2, game)].Name == "OakTree01", "the tree by the mapped oak is an oak: " + game[plan.Species(2, game)].Name); checks++;
            Check(plan.MappedGenus(3) == null && game[plan.Species(3, game)].Class == TreeClass.Broadleaf, "a tree the map says nothing about is chosen as before"); checks++;
            Check(mapped.GenusAt(-900, -200) == TreeGenus.Cherry && mapped.GenusAt(-900, 300) == null, "a Japanese cherry is a cherry; an almond (Prunus too) is not"); checks++;

            // Davis (2026-12-02): cherry blossom, weighing next to nothing in the climate, still led stands here and there,
            // pink clumps seen from across the map. A species that rare is planted only where the map names it.
            TreeClimate davis = TreeClimate.For(8, TreeRegion.NorthAmerica);
            TreeSpeciesInfo[] all = new[] { "OakTree01", "NA_LondonPlaneTree01", "NA_LindenTree01", "CherryBlossom01", "CherryBlossom02", "Bamboo01", "PineTree01", "SpruceTree01", "GreenBushWild01", "BarrelCactus01" }
                .Select(n => new TreeSpeciesInfo(n, n.Contains("Bush") || n.Contains("Cactus") ? 2f : 12f)).ToArray();
            const int many = 60000;
            var mx = new float[many + 1]; var mz = new float[many + 1]; var seeds = new uint[many + 1]; var kinds = new TreeClass[many + 1]; var from = new TreeOrigin[many + 1];
            for (int i = 0; i < many; i++)
            {
                uint h = TreeScatter.Mix((uint)i * 2654435761u + 17u);
                mx[i] = 1000f + (h & 0xFFF) * 0.7f; mz[i] = 1000f + ((h >> 12) & 0xFFF) * 0.7f; seeds[i] = h;
                kinds[i] = i % 10 == 0 ? TreeClass.Bush : i % 10 == 1 ? TreeClass.Conifer : TreeClass.Broadleaf; from[i] = TreeOrigin.TreeCover;
            }
            mx[many] = -900; mz[many] = -200; seeds[many] = 99; kinds[many] = TreeClass.Broadleaf; from[many] = TreeOrigin.Park;
            TreesPlan wide = new TreesPlan(mx, mz, seeds, from, false).WithClasses(kinds, 7u, davis, mapped);
            var planted = new int[all.Length];
            for (int i = 0; i < many; i++) planted[wide.Species(i, all)]++;
            string Rare() => string.Join(", ", Enumerable.Range(0, all.Length).Where(i => planted[i] > 0).Select(i => all[i].Name + " " + planted[i]));
            Check(planted[3] + planted[4] + planted[5] + planted[7] + planted[9] == 0, "no cherry blossom, bamboo, spruce or cactus is planted in Davis by climate: " + Rare()); checks++;
            Check(planted[0] > planted[1] && planted[1] > planted[2] && planted[2] > 0 && planted[6] > 0 && planted[8] > 0, "the oaks, planes, lindens, pines and bushes are planted as before: " + Rare()); checks++;
            Check(all[wide.Species(many, all)].Genus == TreeGenus.Cherry, "the tree by the mapped Japanese cherry is a cherry blossom: " + all[wide.Species(many, all)].Name); checks++;
            Console.WriteLine("Mapped trees tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException("Mapped trees: " + what);
        }
    }
}
