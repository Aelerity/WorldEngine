using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// One tree species the game offers, as the Mod lists it: the prefab's name, its height and the
    /// <see cref="TreeClass"/> and <see cref="TreeGenus"/> read from them by <see cref="SpeciesNames"/>.
    /// </summary>
    public sealed class TreeSpeciesInfo
    {
        /// <param name="name">The prefab's name, for example "EU_AlderTree01".</param>
        /// <param name="heightMetres">The prefab's ObjectGeometryData height, or NaN when it has none.</param>
        public TreeSpeciesInfo(string name, float heightMetres)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            HeightMetres = heightMetres;
            Class = SpeciesNames.Classify(name, heightMetres);
            Genus = SpeciesNames.GenusOf(name, Class);
            Region = SpeciesNames.RegionOf(name);
        }

        public string Name { get; }
        public float HeightMetres { get; }
        public TreeClass Class { get; }
        public TreeGenus Genus { get; }

        /// <summary>The region the species is modelled on (its EU_ or NA_ prefix), or <see cref="TreeRegion.Other"/>.</summary>
        public TreeRegion Region { get; }

        /// <summary>
        /// The 16 species the base game offered in the Innsbruck and Davis runs (WorldEngine.log
        /// 2026-11-12), in the Mod's (name) order. Used for the report when the request carries no list.
        /// </summary>
        public static IReadOnlyList<TreeSpeciesInfo> BaseGame { get; } = new[]
        {
            "AppleTree01", "BirchTree01", "EU_AlderTree01", "EU_ChestnutTree01", "EU_PoplarTree01", "EuropeanSpruce01",
            "FlowerBushWild01", "FlowerBushWild02", "GreenBushWild01", "GreenBushWild02", "NA_HickoryTree01", "NA_LindenTree01",
            "NA_LondonPlaneTree01", "OakTree01", "PineTree01", "SpruceTree01"
        }.Select(n => new TreeSpeciesInfo(n, float.NaN)).ToArray();

        public override string ToString() => Name;
    }

    /// <summary>What kind of tree a species is, as far as the climate weights care.</summary>
    public enum TreeGenus : byte
    {
        Other,
        Oak,
        Birch,
        Alder,
        Chestnut,
        Poplar,
        Hickory,
        Linden,
        Plane,
        Spruce,
        Pine,
        FlowerBush,
        Bush
    }

    /// <summary>A part of the world the game's species and the Import's places are sorted into.</summary>
    public enum TreeRegion : byte
    {
        Other,
        Europe,
        NorthAmerica
    }

    /// <summary>
    /// The one name table for the game's tree prefabs. The prefab data says only how big a plant is
    /// (ObjectGeometryData.m_Size, metres): anything lower than <see cref="BushHeightMetres"/> is a
    /// bush. The game has no field for needle, broadleaf, fruit or palm (TreeData holds only
    /// m_WoodAmount), so those, the genus and the region come from the prefab name; a name the
    /// tables do not know is a broadleaf tree of genus <see cref="TreeGenus.Other"/> from no region.
    /// </summary>
    public static class SpeciesNames
    {
        /// <summary>Plants lower than this are bushes.</summary>
        public const float BushHeightMetres = 4f;

        /// <summary>Name parts per class, checked in order; the first match wins.</summary>
        private static readonly (string Part, TreeClass Class)[] Classes =
        {
            ("Bush", TreeClass.Bush), ("Shrub", TreeClass.Bush), ("Hedge", TreeClass.Bush),
            ("Palm", TreeClass.Palm),
            ("Spruce", TreeClass.Conifer), ("Pine", TreeClass.Conifer), ("Fir", TreeClass.Conifer), ("Larch", TreeClass.Conifer),
            ("Cedar", TreeClass.Conifer), ("Cypress", TreeClass.Conifer), ("Juniper", TreeClass.Conifer), ("Hemlock", TreeClass.Conifer),
            ("Sequoia", TreeClass.Conifer), ("Redwood", TreeClass.Conifer), ("Thuja", TreeClass.Conifer), ("Conifer", TreeClass.Conifer),
            ("Apple", TreeClass.Fruit), ("Cherry", TreeClass.Fruit), ("Pear", TreeClass.Fruit), ("Plum", TreeClass.Fruit),
            ("Peach", TreeClass.Fruit), ("Apricot", TreeClass.Fruit), ("Orange", TreeClass.Fruit), ("Lemon", TreeClass.Fruit),
            ("Olive", TreeClass.Fruit), ("Fruit", TreeClass.Fruit), ("Orchard", TreeClass.Fruit),
        };

        /// <summary>Name parts per genus, checked in order; the first match wins. Bushes are told apart only as flowering or green.</summary>
        private static readonly (string Part, TreeGenus Genus)[] Genera =
        {
            ("Oak", TreeGenus.Oak), ("Birch", TreeGenus.Birch), ("Alder", TreeGenus.Alder), ("Chestnut", TreeGenus.Chestnut),
            ("Poplar", TreeGenus.Poplar), ("Aspen", TreeGenus.Poplar), ("Hickory", TreeGenus.Hickory), ("Linden", TreeGenus.Linden),
            ("Lime", TreeGenus.Linden), ("Plane", TreeGenus.Plane), ("Sycamore", TreeGenus.Plane),
            ("Spruce", TreeGenus.Spruce), ("Fir", TreeGenus.Spruce), ("Pine", TreeGenus.Pine),
        };

        /// <param name="name">The prefab's name.</param>
        /// <param name="heightMetres">The prefab's ObjectGeometryData height, or NaN when it has none.</param>
        public static TreeClass Classify(string name, float heightMetres)
        {
            if (heightMetres < BushHeightMetres) return TreeClass.Bush;
            foreach ((string part, TreeClass kind) in Classes)
                if (Has(name, part)) return kind;
            return TreeClass.Broadleaf;
        }

        public static TreeGenus GenusOf(string name, TreeClass kind)
        {
            if (kind == TreeClass.Bush) return Has(name, "Flower") ? TreeGenus.FlowerBush : TreeGenus.Bush;
            foreach ((string part, TreeGenus genus) in Genera)
                if (Has(name, part)) return genus;
            return TreeGenus.Other;
        }

        /// <summary>EU_ or "European" names are modelled on Europe, NA_ or "American" names on North America.</summary>
        public static TreeRegion RegionOf(string name)
        {
            if (name.StartsWith("EU_", StringComparison.OrdinalIgnoreCase) || Has(name, "European")) return TreeRegion.Europe;
            if (name.StartsWith("NA_", StringComparison.OrdinalIgnoreCase) || Has(name, "American")) return TreeRegion.NorthAmerica;
            return TreeRegion.Other;
        }

        private static bool Has(string name, string part) => name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
