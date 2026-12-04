using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Geodesy;

namespace WorldEngine.Core.Trees
{
    /// <summary>The climate groups the species weights are written for.</summary>
    public enum ClimateGroup : byte
    {
        Tropical,
        Arid,
        Mediterranean,
        TemperateOceanic,
        TemperateContinental,
        BorealAlpine,
        Polar
    }

    /// <summary>
    /// The climate of an Import's place as far as the trees care: its Köppen-Geiger zone (the
    /// commonest zone over the map, from <see cref="KoppenGeiger"/>), the climate group or blend of
    /// two groups that zone stands for, and the region (Europe, North America, other) from a box
    /// table. Holds the one species weight table: each species' weight is its genus' weight in
    /// the climate group times a region factor (a species made for the place's region, by its EU_
    /// or NA_ prefix, counts double; one made for the other region counts 0.4). Weights choose
    /// among species of a class; the class itself still comes from <see cref="ForestClimate"/>
    /// (conifers by latitude, height and slope), whose lean is multiplied by the group's conifer
    /// odds. Arid places also get more bushes and only <see cref="TreeCoverKeep"/> of the tree-cover spots.
    /// </summary>
    public sealed class TreeClimate
    {
        /// <summary>Columns of <see cref="Genera"/> and the per-group rows below, in <see cref="ClimateGroup"/> order.</summary>
        private static readonly string[] GroupNames =
            { "tropical", "arid", "Mediterranean", "temperate oceanic", "temperate continental", "boreal or alpine", "polar" };

        /// <summary>
        /// Genus weights per group: Tropical, Arid, Mediterranean, Oceanic, Continental, Boreal/alpine, Polar.
        /// Until the game's update of 2 December 2026 it had no tropical species; tropical places still use the broadleaf set beside the palms, bamboo and figs.
        /// </summary>
        private static readonly Dictionary<TreeGenus, double[]> Genera = new Dictionary<TreeGenus, double[]>
        {
            //                                 Trop  Arid  Med   Ocean Cont  Boreal Polar
            [TreeGenus.Oak] = new[]          { 1.0,  1.5,  3.0,  2.0,  1.5,  0.1,  0.02 },
            [TreeGenus.Birch] = new[]        { 0.1,  0.05, 0.05, 1.0,  1.2,  3.0,  3.0 },
            [TreeGenus.Alder] = new[]        { 0.4,  0.2,  0.5,  1.0,  0.6,  0.8,  1.0 },
            [TreeGenus.Chestnut] = new[]     { 0.8,  0.2,  0.6,  1.0,  0.6,  0.05, 0.02 },
            [TreeGenus.Poplar] = new[]       { 0.8,  0.8,  0.6,  1.0,  1.0,  0.8,  0.1 },
            [TreeGenus.Hickory] = new[]      { 0.6,  0.2,  0.1,  0.3,  1.0,  0.05, 0.02 },
            [TreeGenus.Linden] = new[]       { 1.0,  0.2,  0.2,  0.8,  1.5,  0.2,  0.02 },
            [TreeGenus.Plane] = new[]        { 1.2,  0.3,  0.8,  0.6,  0.3,  0.05, 0.02 },
            [TreeGenus.Spruce] = new[]       { 0.05, 0.1,  0.05, 0.6,  1.5,  3.0,  1.0 },
            [TreeGenus.Pine] = new[]         { 1.0,  1.5,  1.5,  1.0,  1.0,  1.5,  0.5 },
            [TreeGenus.FlowerBush] = new[]   { 1.5,  0.5,  1.0,  1.0,  1.0,  0.6,  0.5 },
            [TreeGenus.Bush] = new[]         { 1.5,  1.0,  1.0,  1.0,  1.0,  1.0,  1.0 },
            // The plants of the game's update of 2 December 2026. Weights from where each grows (an assumption written
            // down here, not data): without a row a species weighs 1 everywhere, and saguaros stood in Innsbruck's forest.
            // Lowered the same day for Mediterranean climates: Davis filled with cypress, stone pine, olive and agave, and the
            // owner judged the trees do not fit it. They are accents there now, and stronger only in their own region.
            [TreeGenus.Palm] = new[]         { 3.0,  1.0,  0.8,  0.02, 0.01, 0.01, 0.01 },
            [TreeGenus.Cactus] = new[]       { 0.05, 3.0,  0.03, 0.01, 0.01, 0.01, 0.01 },
            [TreeGenus.Succulent] = new[]    { 0.5,  2.5,  0.08, 0.02, 0.01, 0.01, 0.01 },
            [TreeGenus.Bamboo] = new[]       { 2.0,  0.02, 0.03, 0.1,  0.05, 0.01, 0.01 },
            [TreeGenus.Eucalyptus] = new[]   { 1.5,  1.0,  0.4,  0.1,  0.02, 0.01, 0.01 },
            [TreeGenus.Fig] = new[]          { 2.0,  0.3,  0.5,  0.1,  0.02, 0.01, 0.01 },
            [TreeGenus.CabbageTree] = new[]  { 1.0,  0.1,  0.05, 0.1,  0.02, 0.01, 0.01 },
            [TreeGenus.Olive] = new[]        { 0.1,  0.6,  1.5,  0.1,  0.02, 0.01, 0.01 },
            // (Cherry blossom: next to nothing by climate. In stands it made pink patches across Davis; it is planted where the map names a cherry.)
            [TreeGenus.Cherry] = new[]       { 0.01, 0.01, 0.02, 0.04, 0.04, 0.02, 0.01 },
            [TreeGenus.Cypress] = new[]      { 0.2,  0.6,  1.0,  0.2,  0.05, 0.02, 0.01 },
            [TreeGenus.StonePine] = new[]    { 0.2,  0.8,  1.0,  0.2,  0.05, 0.01, 0.01 },
            [TreeGenus.Maple] = new[]        { 0.05, 0.05, 0.4,  1.5,  1.5,  0.5,  0.02 },
        };

        /// <summary>Odds multiplier on <see cref="ForestClimate.ConiferLean"/> per group.</summary>
        private static readonly double[] ConiferOddsByGroup = { 0.3, 1.2, 0.9, 0.8, 1.3, 2.5, 1.5 };

        /// <summary>Share of tree-cover and park trees that are bushes, per group (2.5% in temperate forest).</summary>
        private static readonly double[] BushShareByGroup = { 0.04, 0.30, 0.08, 0.025, 0.025, 0.04, 0.30 };

        /// <summary>Share of ESA WorldCover tree-cover spots kept, per group: dry places keep half, so marginal cover does not become forest.</summary>
        private static readonly double[] TreeCoverKeepByGroup = { 1, 0.5, 1, 1, 1, 1, 1 };

        /// <summary>A species made for the place's region weighs this much more.</summary>
        public const double OwnRegionFactor = 2.0;

        /// <summary>A species made for the other region weighs this much.</summary>
        public const double OtherRegionFactor = 0.4;

        /// <summary>Region boxes: south, north, west, east (degrees), checked in order.</summary>
        private static readonly (double South, double North, double West, double East, TreeRegion Region)[] RegionBoxes =
        {
            (34, 72, -25, 45, TreeRegion.Europe),
            (7, 84, -170, -50, TreeRegion.NorthAmerica),
            (51, 72, -180, -170, TreeRegion.NorthAmerica), // western Aleutians and the Bering coast
        };

        private readonly (ClimateGroup Group, double Share)[] _blend;

        /// <summary>
        /// Biome tuning under trial (experiments.txt "biomes=tuned", 2026-12-03; off until the owner has seen it):
        /// tropical high ground stays broadleaf and palm (pine led the Seychelles' hills at 15% of all trees), and a
        /// tundra zone below <see cref="AlpineTundraLatitude"/> degrees is mountain ground, so it gets the boreal and
        /// alpine weights and bush share (Zermatt: 30% bushes and 16% birch in its forest).
        /// </summary>
        public static bool Tuned;

        /// <summary>Tundra nearer the equator than this is alpine, not arctic.</summary>
        public const double AlpineTundraLatitude = 55d;

        /// <summary>Odds multiplier on the conifer lean in the tropics when <see cref="Tuned"/>.</summary>
        public const double TunedTropicalConiferOdds = 0.02;

        private TreeClimate(int code, TreeRegion region, string source, double latitudeDegrees = double.NaN)
        {
            Code = Math.Max(0, code);
            Region = region;
            Source = source;
            _blend = BlendOf(code);
            if (Tuned && _blend.Length == 1 && _blend[0].Group == ClimateGroup.Polar && Math.Abs(latitudeDegrees) < AlpineTundraLatitude)
                _blend = new[] { (ClimateGroup.BorealAlpine, 1d) };
            Group = _blend[0].Group;
            ConiferOdds = Tuned ? _blend.Sum(b => b.Share * (b.Group == ClimateGroup.Tropical ? TunedTropicalConiferOdds : ConiferOddsByGroup[(int)b.Group])) : Mix(ConiferOddsByGroup);
            BushShare = Mix(BushShareByGroup);
            TreeCoverKeep = Mix(TreeCoverKeepByGroup);
        }

        /// <summary>The Köppen-Geiger code (1 to 30) the climate stands for; 0 when only latitude was known.</summary>
        public int Code { get; }

        /// <summary>The main climate group.</summary>
        public ClimateGroup Group { get; }

        public TreeRegion Region { get; }

        /// <summary>Where the zone came from, for the report.</summary>
        public string Source { get; }

        /// <summary>Odds multiplier on the conifer lean.</summary>
        public double ConiferOdds { get; }

        /// <summary>Share of tree-cover and park trees that are bushes.</summary>
        public double BushShare { get; }

        /// <summary>Share of tree-cover spots that keep their tree.</summary>
        public double TreeCoverKeep { get; }

        /// <summary>The weight of a species in this climate, before normalising within its class. Always above 0.</summary>
        public double Weight(TreeSpeciesInfo species)
        {
            if (species == null) throw new ArgumentNullException(nameof(species));
            double w = 0;
            if (Genera.TryGetValue(species.Genus, out double[]? row))
                foreach ((ClimateGroup group, double share) in _blend) w += share * row[(int)group];
            else w = 1d;
            if (species.Region != TreeRegion.Other && Region != TreeRegion.Other)
                w *= species.Region == Region ? OwnRegionFactor : OtherRegionFactor;
            return Math.Max(w, 0.01);
        }

        /// <summary>"Köppen Dfb (cold, no dry season, warm summer): temperate continental, Europe".</summary>
        public string Describe()
        {
            string zone = Code > 0 ? "Köppen " + KoppenGeiger.Symbol(Code) + " (" + KoppenGeiger.Description(Code) + ")" : "no climate zone on land nearby";
            string groups = string.Join(" with ", _blend.Select(b => GroupNames[(int)b.Group] + (_blend.Length > 1 ? " " + (b.Share * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "")));
            string region = Region == TreeRegion.Europe ? "Europe" : Region == TreeRegion.NorthAmerica ? "North America" : "outside Europe and North America";
            return zone + ": " + groups + ", " + region + " (" + Source + ")";
        }

        /// <summary>
        /// The climate of a map: the commonest Köppen-Geiger zone on land over a 9 x 9 grid of
        /// points across the playable area (ties go to the zone nearest the centre); over open sea
        /// the nearest land within one degree; with no land at all, a zone from latitude alone.
        /// </summary>
        public static TreeClimate ForMap(MapCoordinateContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            Wgs84Coordinate centre = context.CenterWgs84;
            TreeRegion region = RegionOf(centre.LatitudeDegrees, centre.LongitudeDegrees);
            double width = context.GeometryProfile.Cs2WidthMeters;
            var counts = new int[KoppenGeiger.MaxCode + 1];
            var nearest = new double[KoppenGeiger.MaxCode + 1];
            const int n = 9;
            for (int r = 0; r < n; r++)
                for (int c = 0; c < n; c++)
                {
                    double x = ((c + 0.5) / n - 0.5) * width, z = ((r + 0.5) / n - 0.5) * width;
                    Wgs84Coordinate p = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                    int code = KoppenGeiger.CodeAt(p.LatitudeDegrees, p.LongitudeDegrees);
                    if (code == 0) continue;
                    double d = x * x + z * z;
                    if (counts[code]++ == 0 || d < nearest[code]) nearest[code] = d;
                }
            int best = 0;
            for (int code = 1; code <= KoppenGeiger.MaxCode; code++)
                if (counts[code] > counts[best] || (counts[code] == counts[best] && counts[code] > 0 && nearest[code] < nearest[best])) best = code;
            if (best > 0) return new TreeClimate(best, region, "Beck et al. 2023 Köppen-Geiger map, 1991-2020", centre.LatitudeDegrees);

            int coast = NearestLand(centre.LatitudeDegrees, centre.LongitudeDegrees);
            if (coast > 0) return new TreeClimate(coast, region, "Beck et al. 2023 Köppen-Geiger map, nearest land to the map");
            return new TreeClimate(-(int)FromLatitude(centre.LatitudeDegrees) - 1, region, "latitude alone: no land within one degree");
        }

        /// <summary>A climate for a given Köppen-Geiger code and region (tests and fallbacks).</summary>
        public static TreeClimate For(int koppenCode, TreeRegion region)
        {
            if (koppenCode < 1 || koppenCode > KoppenGeiger.MaxCode) throw new ArgumentOutOfRangeException(nameof(koppenCode));
            return new TreeClimate(koppenCode, region, "zone forced by the request");
        }

        /// <summary>The region of a point, by the box table.</summary>
        public static TreeRegion RegionOf(double latitudeDegrees, double longitudeDegrees)
        {
            foreach (var box in RegionBoxes)
                if (latitudeDegrees >= box.South && latitudeDegrees <= box.North && longitudeDegrees >= box.West && longitudeDegrees <= box.East)
                    return box.Region;
            return TreeRegion.Other;
        }

        /// <summary>
        /// Groups per Köppen-Geiger code; two groups where a zone lies between them (Csb is
        /// Mediterranean with oceanic summers, Cfa humid subtropical between oceanic and continental).
        /// A negative code is a group from latitude alone (-1 - group).
        /// </summary>
        private static (ClimateGroup, double)[] BlendOf(int code)
        {
            if (code < 0) return new[] { ((ClimateGroup)(-code - 1), 1d) };
            switch (code)
            {
                case 1: case 2: case 3: return One(ClimateGroup.Tropical);
                case 4: case 5: case 6: case 7: return One(ClimateGroup.Arid);
                case 8: return One(ClimateGroup.Mediterranean);
                case 9: case 10: return Two(ClimateGroup.Mediterranean, ClimateGroup.TemperateOceanic, 0.6);
                case 11: return Two(ClimateGroup.TemperateContinental, ClimateGroup.Tropical, 0.5);
                case 12: case 13: case 15: return One(ClimateGroup.TemperateOceanic);
                case 14: return Two(ClimateGroup.TemperateOceanic, ClimateGroup.TemperateContinental, 0.5);
                case 16: return Two(ClimateGroup.TemperateOceanic, ClimateGroup.BorealAlpine, 0.5);
                case 17: case 18: case 21: case 22: case 25: case 26: return One(ClimateGroup.TemperateContinental);
                case 19: case 20: case 23: case 24: case 27: case 28: return One(ClimateGroup.BorealAlpine);
                default: return One(ClimateGroup.Polar);
            }

            static (ClimateGroup, double)[] One(ClimateGroup g) => new[] { (g, 1d) };
            static (ClimateGroup, double)[] Two(ClimateGroup a, ClimateGroup b, double shareA) => new[] { (a, shareA), (b, 1d - shareA) };
        }

        /// <summary>The documented fallback with no land nearby: tropical within 23.5 degrees, then Mediterranean to 40, oceanic to 55, boreal to 66, polar beyond.</summary>
        private static ClimateGroup FromLatitude(double latitudeDegrees)
        {
            double lat = Math.Abs(latitudeDegrees);
            return lat <= 23.5 ? ClimateGroup.Tropical : lat <= 40 ? ClimateGroup.Mediterranean : lat <= 55 ? ClimateGroup.TemperateOceanic
                : lat <= 66 ? ClimateGroup.BorealAlpine : ClimateGroup.Polar;
        }

        /// <summary>The zone of the nearest land cell, ring by ring out to one degree; 0 when there is none.</summary>
        private static int NearestLand(double latitude, double longitude)
        {
            for (int ring = 1; ring <= 10; ring++)
            {
                double d = ring * 0.1;
                for (int k = -ring; k <= ring; k++)
                    foreach ((double dLat, double dLon) in new[] { (d, k * 0.1), (-d, k * 0.1), (k * 0.1, d), (k * 0.1, -d) })
                    {
                        int code = KoppenGeiger.CodeAt(latitude + dLat, longitude + dLon);
                        if (code > 0) return code;
                    }
            }
            return 0;
        }

        private double Mix(double[] byGroup) => _blend.Sum(b => b.Share * byGroup[(int)b.Group]);
    }
}
