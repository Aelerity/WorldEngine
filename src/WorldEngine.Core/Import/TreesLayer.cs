using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The Trees Layer: trees where ESA WorldCover shows tree cover, plus OpenStreetMap parks and
    /// orchards, on a jittered grid at the requested density, thinned evenly to the density's cap,
    /// and kept clear of every <see cref="KeepClear"/> area (water today; road, path and rail
    /// corridors are added by the planner as those Layers come). One failed source leaves the
    /// other's trees and is reported.
    /// </summary>
    internal static class TreesLayer
    {
        /// <summary>Cells per side of the park and orchard grid, like the water mask.</summary>
        private const int GreeneryResolution = 2048;

        public static async Task<TreesPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source,
            IProgress<string>? progress, List<ReportEntry> report, IReadOnlyList<KeepClear> keepClear, CancellationToken token,
            TerrainPlan? terrain = null, List<string>? notes = null)
        {
            notes ??= new List<string>();
            WorldCover? cover = null;
            string coverFailure = string.Empty;
            try
            {
                cover = await WorldCover.ReadAsync(context, source, progress, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                coverFailure = ex.Message;
            }

            VectorTileGreenery? greenery = null;
            string greeneryFailure = string.Empty;
            try
            {
                WaterLayer.VectorTileSet tiles = await WaterLayer.DownloadTiles(context, source, progress, "Trees", "park and orchard", token).ConfigureAwait(false);
                progress?.Report("Trees: reading parks and orchards");
                greenery = new VectorTileGreenery(context, tiles.Zoom, GreeneryResolution);
                for (int k = 0; k < tiles.Count; k++)
                {
                    token.ThrowIfCancellationRequested();
                    greenery.AddTile(tiles.X(k), tiles.Y(k), tiles.Bytes(k));
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                greeneryFailure = ex.Message;
                greenery = null;
            }

            if (cover == null)
                report.Add(new ReportEntry(Outcome.Skipped, "Tree cover", "the ESA WorldCover download failed, so "
                    + (greenery == null ? "no trees were planned" : "only parks and orchards got trees") + " (" + coverFailure + ")"));
            if (greenery == null)
                report.Add(new ReportEntry(Outcome.Skipped, "Parks and orchards", "the OpenStreetMap park and orchard download failed, so "
                    + (cover == null ? "no trees were planned" : "only the tree cover got trees") + " (" + greeneryFailure + ")"));
            if (cover == null && greenery == null) return null;

            progress?.Report("Trees: scattering trees");
            TreeClimate zone = request.ForceClimateZone is int forced
                ? TreeClimate.For(forced, TreeClimate.RegionOf(context.CenterWgs84.LatitudeDegrees, context.CenterWgs84.LongitudeDegrees))
                : TreeClimate.ForMap(context);
            notes.Add("Climate: " + zone.Describe());
            // Dry places keep only part of the tree-cover spots, chosen by a hash of the spot's
            // position, so marginal satellite tree cover does not become forest. A dropped spot in a
            // park or orchard (watered, planted) still gets that park's or orchard's tree.
            double coverKeep = zone.TreeCoverKeep;
            int dryThinned = 0;
            Func<double, double, TreeOrigin?> ground = (x, z) =>
            {
                if (cover != null)
                {
                    Wgs84Coordinate p = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                    if (cover.ClassAt(p.LatitudeDegrees, p.LongitudeDegrees) == WorldCover.TreeCover)
                    {
                        if (coverKeep >= 1d || SpotUnit(x, z) < coverKeep) return TreeOrigin.TreeCover;
                        TreeOrigin? planted = greenery?.At(x, z);
                        if (planted == null) Interlocked.Increment(ref dryThinned);
                        return planted;
                    }
                }
                return greenery?.At(x, z);
            };
            TreeDensity density = request.TreeDensity;
            int cap = TreeScatter.Cap(density);
            bool warm = Math.Abs(context.CenterWgs84.LatitudeDegrees) <= TreesPlan.WarmLatitudeDegrees;
            ScatterResult result = TreeScatter.Scatter(context.GeometryProfile.Cs2WidthMeters, TreeScatter.Spacing(density), cap, ground, keepClear, warm, token);

            progress?.Report("Trees: choosing species");
            var climate = new ForestClimate(context.CenterWgs84.LatitudeDegrees, terrain, context.GeometryProfile.Cs2WidthMeters, zone);
            uint noiseSeed = RequestSeed(context);
            // What OpenStreetMap says about the trees here; without it (no answer, nothing mapped) the climate decides alone.
            MappedTrees? mapped = null;
            try
            {
                progress?.Report("Trees: reading mapped tree types");
                mapped = await MappedTrees.DownloadAsync(context, source, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                report.Add(new ReportEntry(Outcome.Approximated, "Tree types from the map", "the OpenStreetMap tree types could not be downloaded (" + ex.Message + "); every tree's kind comes from the climate"));
            }
            TreesPlan trees = result.Trees.WithClasses(SpeciesMix.Classes(result.Trees, noiseSeed, climate, token, mapped), noiseSeed, zone, mapped);
            if (mapped != null)
            {
                int byLeaf = 0, byGenus = 0;
                for (int i = 0; i < trees.Count; i++)
                {
                    if (trees.MappedGenus(i) != null) byGenus++;
                    else if (mapped.LeafAt(trees.X(i), trees.Z(i)) != MappedLeaf.Unknown) byLeaf++;
                }
                notes.Add("Tree types from OpenStreetMap: " + mapped.Summary() + ". Of " + Count(trees.Count) + " trees, " + Count(byGenus) + " take the genus the map names and "
                    + Count(byLeaf) + " the mapped leaf type (broadleaved or needle trees); the rest come from the climate");
            }
            if (trees.Count > 0) notes.Add("Species mix (tree cover and parks): " +MixText(trees, request.TreeSpecies ?? TreeSpeciesInfo.BaseGame, zone, token));
            if (dryThinned > 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Tree-cover spots in a dry climate", "the climate is arid (Köppen " + KoppenGeiger.Symbol(zone.Code)
                    + "), where satellite tree cover is mostly sparse, so only " + (coverKeep * 100).ToString("0", CultureInfo.InvariantCulture)
                    + "% of the tree-cover spots get a tree", dryThinned));
            Dictionary<TreeOrigin, int> counts = trees.CountByOrigin();
            Add(report, counts, TreeOrigin.TreeCover, "Trees in tree cover", "ESA WorldCover tree cover");
            Add(report, counts, TreeOrigin.Park, "Trees in parks", "scattered over " + Count(greenery?.Parks ?? 0) + " OpenStreetMap park(s)");
            Add(report, counts, TreeOrigin.Orchard, "Trees in orchards", "planted in " + Count(greenery?.Orchards ?? 0) + " OpenStreetMap orchard(s)");
            for (int k = 0; k < keepClear.Count; k++)
                if (result.KeptClear[k] > 0)
                    report.Add(new ReportEntry(Outcome.Skipped, "Tree spots on " + keepClear[k].What, "kept clear of " + keepClear[k].What, result.KeptClear[k]));
            if (result.Thinned > 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Trees over the density cap", "the " + density + " density places at most "
                    + Count(cap) + " trees; " + Count(result.Candidates) + " were planned and thinned evenly across the map to " + Count(trees.Count),
                    result.Thinned));
            if (trees.Count == 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Trees", "no tree cover, park or orchard within the map"));
            return trees;
        }

        /// <summary>Top species shown in the report's species mix.</summary>
        private const int MixShown = 6;

        /// <summary>
        /// "OakTree01 48%, PineTree01 9%, ... (of 16 species; bushes 8%); orchards: 67,570 fruit trees":
        /// each species' share of the tree-cover and park trees, counted with the list the Mod plants
        /// from; orchards always grow fruit trees and are counted apart.
        /// </summary>
        private static string MixText(TreesPlan trees, IReadOnlyList<TreeSpeciesInfo> species, TreeClimate zone, CancellationToken token)
        {
            var counts = new int[species.Count];
            int orchards = 0;
            Parallel.For(0, trees.Count, new ParallelOptions { CancellationToken = token }, () => new int[species.Count + 1],
                (i, _, local) => { if (trees.Origin(i) == TreeOrigin.Orchard) local[species.Count]++; else local[trees.Species(i, species)]++; return local; },
                local => { lock (counts) { for (int k = 0; k < counts.Length; k++) counts[k] += local[k]; orchards += local[species.Count]; } });
            double total = trees.Count - orchards;
            if (total == 0) return "orchards only: " + Count(orchards) + " fruit trees";
            string Share(double n) => (n / total * 100).ToString(n / total < 0.01 ? "0.0" : "0", CultureInfo.InvariantCulture) + "%";
            string text = string.Join(", ", Enumerable.Range(0, species.Count).Where(k => counts[k] > 0).OrderByDescending(k => counts[k]).ThenBy(k => k)
                .Take(MixShown).Select(k => species[k].Name + " " + Share(counts[k])));
            int bushes = Enumerable.Range(0, species.Count).Where(k => species[k].Class == TreeClass.Bush).Sum(k => counts[k]);
            text += " (of " + species.Count + " species; bushes " + Share(bushes) + ")";
            if (orchards > 0) text += "; orchards: " + Count(orchards) + " fruit trees";
            if (zone.Group == ClimateGroup.Tropical) text += "; the game has no tropical species, so broadleaf trees stand in";
            return text;
        }

        /// <summary>An even 0-to-1 value from a spot's position, for thinning that does not depend on anything else.</summary>
        private static double SpotUnit(double x, double z)
        {
            long bx = BitConverter.DoubleToInt64Bits(x), bz = BitConverter.DoubleToInt64Bits(z);
            uint h = TreeScatter.Mix((uint)bx ^ TreeScatter.Mix((uint)(bx >> 32) ^ TreeScatter.Mix((uint)bz ^ TreeScatter.Mix((uint)(bz >> 32) ^ 0x2545F491u))));
            return h / 4294967296d;
        }

        private static void Add(List<ReportEntry> report, Dictionary<TreeOrigin, int> counts, TreeOrigin origin, string feature, string reason)
        {
            if (counts.TryGetValue(origin, out int n) && n > 0) report.Add(new ReportEntry(Outcome.Built, feature, reason, n));
        }

        /// <summary>The species fields' seed: follows from where the map is, so the same request gives the same trees.</summary>
        private static uint RequestSeed(MapCoordinateContext context)
        {
            long lat = BitConverter.DoubleToInt64Bits(context.CenterWgs84.LatitudeDegrees), lon = BitConverter.DoubleToInt64Bits(context.CenterWgs84.LongitudeDegrees);
            return TreeScatter.Mix((uint)lat ^ TreeScatter.Mix((uint)(lat >> 32) ^ TreeScatter.Mix((uint)lon ^ TreeScatter.Mix((uint)(lon >> 32)))));
        }

        private static string Count(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
    }
}
