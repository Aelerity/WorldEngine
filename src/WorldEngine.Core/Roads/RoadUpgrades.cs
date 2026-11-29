using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Roads
{
    /// <summary>
    /// The vanilla road upgrades WorldEngine sets on built roads, as the game's road-upgrade tool
    /// sets them (ticket #74). Side upgrades go on one side of a road, the others on the whole road.
    /// </summary>
    /// <remarks>
    /// The game's upgrade assets (Locale.cok, 1.6.4f1): Bikelane / Bikelane - BothSides,
    /// Wide Sidewalk, Grass, Trees, Lighting, Sound Barrier, Bicycle Traffic Restriction, Public
    /// Transport Lane, Tram Track, Traffic Lights, All-way Stop, Forbid Left / Right Turn, Forbid
    /// Straight, Crosswalk. Grass and Trees put a strip on the side the tool points at, or in the
    /// median when it points within a sixth of the road's width of its centre
    /// (NetToolSystem.AddControlPoints). There is no upgrade that removes a sidewalk or parking.
    /// The Mod maps each value to the game's composition flags (Bridge/RoadUpgradeFlags.cs).
    /// </remarks>
    [Flags]
    public enum RoadUpgrades
    {
        None = 0,

        /// <summary>A bicycle lane on the side (CompositionFlags.Side.SecondaryLane).</summary>
        BikeLane = 1,

        /// <summary>A wider sidewalk (Side.WideSidewalk).</summary>
        WideSidewalk = 2,

        /// <summary>A grass strip along the kerb (Side.PrimaryBeautification).</summary>
        GrassStrip = 4,

        /// <summary>Street trees along the kerb (Side.SecondaryBeautification).</summary>
        Trees = 8,

        /// <summary>Grass in the median (General.PrimaryMiddleBeautification).</summary>
        GrassMedian = 16,

        /// <summary>Trees in the median (General.SecondaryMiddleBeautification).</summary>
        TreeMedian = 32,

        /// <summary>Street lights for a road type without its own (General.Lighting).</summary>
        Lighting = 64
    }

    /// <summary>Names and groups of <see cref="RoadUpgrades"/>.</summary>
    public static class RoadUpgradeKinds
    {
        /// <summary>The upgrades that go on one side of a road.</summary>
        public const RoadUpgrades SideUpgrades = RoadUpgrades.BikeLane | RoadUpgrades.WideSidewalk | RoadUpgrades.GrassStrip | RoadUpgrades.Trees;

        /// <summary>The upgrades that go on the whole road (its median or its lights).</summary>
        public const RoadUpgrades WholeRoadUpgrades = RoadUpgrades.GrassMedian | RoadUpgrades.TreeMedian | RoadUpgrades.Lighting;

        /// <summary>One side of a road holds at most one of these (they take the same strip of it).</summary>
        public const RoadUpgrades KerbStrip = RoadUpgrades.WideSidewalk | RoadUpgrades.GrassStrip | RoadUpgrades.Trees;

        /// <summary>Each single upgrade, in report order.</summary>
        public static readonly IReadOnlyList<RoadUpgrades> All = Array.AsReadOnly(new[]
        {
            RoadUpgrades.BikeLane, RoadUpgrades.WideSidewalk, RoadUpgrades.GrassStrip, RoadUpgrades.Trees,
            RoadUpgrades.GrassMedian, RoadUpgrades.TreeMedian, RoadUpgrades.Lighting
        });

        /// <summary>"bike lane", "street trees", ... for the report.</summary>
        public static string Name(RoadUpgrades single)
        {
            switch (single)
            {
                case RoadUpgrades.BikeLane: return "bike lane";
                case RoadUpgrades.WideSidewalk: return "wide sidewalk";
                case RoadUpgrades.GrassStrip: return "grass strip";
                case RoadUpgrades.Trees: return "street trees";
                case RoadUpgrades.GrassMedian: return "grass median";
                case RoadUpgrades.TreeMedian: return "tree median";
                case RoadUpgrades.Lighting: return "street lighting";
                default: return single.ToString();
            }
        }

        /// <summary>The catalogue's token for a single upgrade ("bikeLane").</summary>
        public static string Token(RoadUpgrades single)
        {
            string s = single.ToString();
            return char.ToLowerInvariant(s[0]) + s.Substring(1);
        }

        /// <summary>The single upgrades in a set.</summary>
        public static IEnumerable<RoadUpgrades> Each(RoadUpgrades set) => All.Where(u => (set & u) != 0);

        /// <summary>"bike lane, street trees", or "none".</summary>
        public static string Names(RoadUpgrades set) => set == RoadUpgrades.None ? "none" : string.Join(", ", Each(set).Select(Name));
    }

    /// <summary>
    /// What a road's own OpenStreetMap tags ask for, before mapped street trees and the road type are
    /// considered. Sides are relative to the way's drawing direction (OpenStreetMap's left and right).
    /// </summary>
    public sealed class RoadUpgradeChoice
    {
        public RoadUpgradeChoice(RoadUpgrades left, RoadUpgrades right, RoadUpgrades whole, IEnumerable<string> notVanilla)
        {
            Left = left; Right = right; Whole = whole;
            NotVanilla = (notVanilla ?? Array.Empty<string>()).ToArray();
        }

        public RoadUpgrades Left { get; }
        public RoadUpgrades Right { get; }
        public RoadUpgrades Whole { get; }

        /// <summary>Mapped features the vanilla game has no upgrade for (each a short phrase, such as "no sidewalk").</summary>
        public IReadOnlyList<string> NotVanilla { get; }
    }

    /// <summary>
    /// The one table from OpenStreetMap road tags to the game's road upgrades. Right-hand traffic
    /// is assumed for the side of a one-way road's untagged cycle lane.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>cycleway, cycleway:both, cycleway:left, cycleway:right = lane | track (also
    /// opposite_lane / opposite_track) -> a bike lane on that side; a side tag overrides :both,
    /// which overrides the plain tag. Plain cycleway on a two-way road: both sides; on a one-way
    /// road: the traffic's right (opposite_*: its left). shared_lane, share_busway, no: none.</item>
    /// <item>sidewalk:width, sidewalk:both:width, sidewalk:left|right:width at least
    /// <see cref="WideSidewalkMetres"/> -> a wide sidewalk on that side (where a sidewalk is mapped).</item>
    /// <item>sidewalk = no | none, sidewalk:both = no -> "no sidewalk": no vanilla upgrade.</item>
    /// <item>lit = yes | 24/7 | automatic | ... -> street lighting; lit = no -> "no street lights": no vanilla upgrade.</item>
    /// <item>parking:left|right|both (and the older parking:lane:*) = no | no_parking | no_stopping ->
    /// "no kerbside parking": no vanilla upgrade.</item>
    /// <item>Street trees and tree medians come from trees mapped along the road (natural=tree,
    /// natural=tree_row; Import/StreetTrees.cs), medians from the divided-road merge, not from these tags.</item>
    /// </list>
    /// </remarks>
    public static class RoadUpgradeTable
    {
        /// <summary>A sidewalk mapped at least this wide (metres) gets the game's wide sidewalk.</summary>
        public const double WideSidewalkMetres = 3d;

        private static readonly HashSet<string> CycleLanes = new HashSet<string>(StringComparer.Ordinal) { "lane", "track", "opposite_lane", "opposite_track" };

        public static RoadUpgradeChoice Choose(IReadOnlyDictionary<string, string> tags)
        {
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            string Tag(string key) => tags.TryGetValue(key, out string? v) ? v.Trim() : string.Empty;
            string oneway = Tag("oneway");
            bool oneWay = oneway == "yes" || oneway == "1" || oneway == "true" || oneway == "-1" || Tag("junction") == "roundabout";
            bool reversed = oneway == "-1";
            RoadUpgrades left = 0, right = 0, whole = 0;
            var notVanilla = new List<string>();

            // Bike lanes.
            string plain = Tag("cycleway"), both = Tag("cycleway:both");
            bool plainLeft = false, plainRight = false;
            if (CycleLanes.Contains(plain))
            {
                if (!oneWay) { plainLeft = true; plainRight = true; }
                else
                {
                    // With the traffic on its right, or against it (opposite_*) on its left.
                    bool trafficRight = !plain.StartsWith("opposite", StringComparison.Ordinal);
                    bool wayRight = trafficRight != reversed;
                    plainLeft = !wayRight; plainRight = wayRight;
                }
            }
            bool? Side(string side, bool fromPlain)
            {
                string v = Tag("cycleway:" + side);
                if (v.Length != 0) return CycleLanes.Contains(v);
                if (both.Length != 0) return CycleLanes.Contains(both);
                return fromPlain;
            }
            if (Side("left", plainLeft) == true) left |= RoadUpgrades.BikeLane;
            if (Side("right", plainRight) == true) right |= RoadUpgrades.BikeLane;

            // Wide sidewalks, where a sidewalk is mapped that wide.
            string sidewalk = Tag("sidewalk");
            double? Width(string side) => Metres(Tag("sidewalk:" + side + ":width")) ?? Metres(Tag("sidewalk:both:width")) ?? Metres(Tag("sidewalk:width"));
            bool HasSidewalk(string side)
            {
                string v = Tag("sidewalk:" + side);
                if (v.Length != 0) return v == "yes" || v == "separate";
                string b = Tag("sidewalk:both");
                if (b.Length != 0) return b == "yes" || b == "separate";
                return sidewalk == "both" || sidewalk == side || sidewalk == "yes" || sidewalk.Length == 0;
            }
            if (HasSidewalk("left") && Width("left") >= WideSidewalkMetres) left |= RoadUpgrades.WideSidewalk;
            if (HasSidewalk("right") && Width("right") >= WideSidewalkMetres) right |= RoadUpgrades.WideSidewalk;
            if (sidewalk == "no" || sidewalk == "none" || Tag("sidewalk:both") == "no") notVanilla.Add("no sidewalk");

            // Lights.
            string lit = Tag("lit");
            if (lit.Length != 0 && lit != "no" && lit != "disused") whole |= RoadUpgrades.Lighting;
            if (lit == "no") notVanilla.Add("no street lights");

            // Kerbside parking banned.
            foreach (string key in new[] { "parking:both", "parking:left", "parking:right", "parking:lane:both", "parking:lane:left", "parking:lane:right" })
            {
                string v = Tag(key);
                if (v == "no" || v == "no_parking" || v == "no_stopping") { notVanilla.Add("no kerbside parking"); break; }
            }
            return new RoadUpgradeChoice(left, right, whole, notVanilla);
        }

        // "3", "3.5 m", "3,5": metres; feet and other units are not read.
        private static double? Metres(string value)
        {
            if (value.Length == 0) return null;
            string v = value.Replace(',', '.').Trim();
            if (v.EndsWith("m", StringComparison.Ordinal)) v = v.Substring(0, v.Length - 1).Trim();
            return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double m) && m > 0 && m < 100 ? m : (double?)null;
        }
    }
}
