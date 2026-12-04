using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Tree species through the plan seam on recorded Innsbruck (the owner, 2026-11-12: "you see squares
    /// of trees"): species regions have no straight edges at any pitch, bushes stay a scattered
    /// minority, conifers grow higher up, orchards get fruit trees, ages are mostly mature, and the
    /// same request gives the same species. The species list is the one the game offered in the
    /// Innsbruck run (WorldEngine.log 2026-11-12 09:28), classified as the Mod classifies it.
    /// </summary>
    internal static class TreeSpeciesPlaceTests
    {
        /// <summary>The 16 species of the 2026-11-12 Innsbruck run, in the Mod's (name) order, weighed by Innsbruck's climate.</summary>
        internal static readonly IReadOnlyList<Trees.TreeSpeciesInfo> InnsbruckSpecies = Trees.TreeSpeciesInfo.BaseGame;

        /// <summary>Side of the cells whose majority species the edge test compares, in CS2 metres.</summary>
        private const int Cell = 50;

        public static async Task<int> Run()
        {
            ImportResult? result = await TreesPlaceTests.Plan(TestPlaces.Innsbruck, TreeDensity.Medium, Layer.Terrain, Layer.Water, Layer.Trees);
            if (result == null) return 0;
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("Innsbruck has no tree plan: " + TreesPlaceTests.Reasons(result));
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("Innsbruck has no terrain: " + TreesPlaceTests.Reasons(result));
            var species = new int[trees.Count];
            for (int i = 0; i < trees.Count; i++)
            {
                species[i] = trees.Species(i, InnsbruckSpecies);
                if (species[i] < 0 || species[i] >= InnsbruckSpecies.Count) throw new Exception("Check failed: species index within the list: " + species[i]);
            }

            Check(!trees.WarmClimate, "Innsbruck is not warm enough for palms");
            int checks = 2;
            checks += NoSpeciesBoundaryFollowsAGrid(trees, species);
            checks += SpeciesFormRegions(trees, species);
            checks += BushesStayAScatteredMinority(trees, species);
            checks += ConifersGrowHigherUp(trees, species, terrain);
            checks += AgesAreMostlyMature(trees);
            checks += await TheSameRequestGivesTheSameSpecies(trees, species);
            checks += await DavisOrchardsGetFruitTrees();
            checks += ClassesMissingFromTheGameFallBack(trees);
            Console.WriteLine("Tree species place tests: PASS (" + checks + " checks)");
            return checks;
        }

        /// <summary>
        /// Majority species per 50 m cell; along every row and column of cells, a switch of majority
        /// between neighbours is counted at its boundary. For a pitch P (a multiple of the cell),
        /// boundaries fall into P / 50 phases; a square patch grid of pitch P puts nearly every
        /// switch on one phase. Without a grid, every phase switches at the overall rate (the
        /// baseline a random shuffle of the boundaries would give).
        /// </summary>
        private static int NoSpeciesBoundaryFollowsAGrid(TreesPlan trees, int[] species)
        {
            Dictionary<(int, int), int> majority = Majorities(trees, species);
            var switches = new List<(int Boundary, bool Switched)>();
            foreach (KeyValuePair<(int, int), int> cell in majority)
            {
                (int cx, int cz) = cell.Key;
                if (majority.TryGetValue((cx + 1, cz), out int east)) switches.Add((cx + 1, east != cell.Value));
                if (majority.TryGetValue((cx, cz + 1), out int north)) switches.Add((cz + 1, north != cell.Value));
            }
            double overall = switches.Count(s => s.Switched) / (double)switches.Count;
            Check(switches.Count > 50000 && overall > 0.02, "enough neighbouring cells to judge: " + switches.Count + ", switch rate " + overall.ToString("0.000"));
            double worst = 0;
            int worstPitch = 0;
            for (int pitch = 2 * Cell; pitch <= 1000; pitch += Cell)
            {
                int phases = pitch / Cell;
                var at = new int[phases];
                var switched = new int[phases];
                foreach ((int boundary, bool s) in switches)
                {
                    int phase = ((boundary % phases) + phases) % phases;
                    at[phase]++;
                    if (s) switched[phase]++;
                }
                for (int p = 0; p < phases; p++)
                {
                    double ratio = switched[p] / (double)at[p] / overall;
                    if (ratio > worst) { worst = ratio; worstPitch = pitch; }
                }
            }
            Console.WriteLine("  Innsbruck species boundaries: " + switches.Count + " neighbour pairs, switch rate " + overall.ToString("0.000")
                + ", worst phase " + worst.ToString("0.00") + "x the rate (pitch " + worstPitch + " m)");
            Check(worst < 1.25, "no pitch puts the species boundaries on straight grid lines: worst phase switches "
                + worst.ToString("0.00") + "x the overall rate at a pitch of " + worstPitch + " m");
            return 2;
        }

        /// <summary>Species still form stands: in 300 m windows placed off any grid, one species leads clearly.</summary>
        private static int SpeciesFormRegions(TreesPlan trees, int[] species)
        {
            var windows = new Dictionary<(int, int), int[]>();
            const double size = 300, offset = 137;
            for (int i = 0; i < trees.Count; i++)
            {
                var key = ((int)Math.Floor((trees.X(i) + offset) / size), (int)Math.Floor((trees.Z(i) - offset) / size));
                if (!windows.TryGetValue(key, out int[]? counts)) windows[key] = counts = new int[InnsbruckSpecies.Count];
                counts[species[i]]++;
            }
            List<int[]> full = windows.Values.Where(c => c.Sum() >= 150).ToList();
            double lead = full.Average(c => c.Max() / (double)c.Sum());
            int distinct = full.Select(c => Array.IndexOf(c, c.Max())).Distinct().Count();
            Console.WriteLine("  Innsbruck 300 m windows: leading species share " + lead.ToString("0.00") + ", " + distinct + " different leaders");
            Check(full.Count > 200 && lead > 0.4, "species grow in stands: the leading species averages " + lead.ToString("0.00") + " of a 300 m window");
            Check(distinct >= 8, "different stands have different species: " + distinct + " leaders");
            // Every species appears but those the climate makes rare (under 8% of the heaviest of their class): they stand only where the map names them.
            double Weight(int s) => trees.Climate?.Weight(InnsbruckSpecies[s]) ?? 1d;
            bool Rare(int s) => Weight(s) < 0.08 * Enumerable.Range(0, InnsbruckSpecies.Count).Where(o => (InnsbruckSpecies[o].Class == TreeClass.Bush) == (InnsbruckSpecies[s].Class == TreeClass.Bush)
                && (InnsbruckSpecies[o].Class == TreeClass.Conifer) == (InnsbruckSpecies[s].Class == TreeClass.Conifer) && (InnsbruckSpecies[o].Class == TreeClass.Fruit) == (InnsbruckSpecies[s].Class == TreeClass.Fruit)).Max(Weight);
            var seen = new HashSet<int>(species);
            string missing = string.Join(", ", Enumerable.Range(0, InnsbruckSpecies.Count).Where(s => !seen.Contains(s) && !Rare(s)).Select(s => InnsbruckSpecies[s].Name + " (" + Weight(s).ToString("0.##") + ")"));
            string rarePlanted = string.Join(", ", Enumerable.Range(0, InnsbruckSpecies.Count).Where(s => seen.Contains(s) && Rare(s) && InnsbruckSpecies[s].Class != TreeClass.Palm).Select(s => InnsbruckSpecies[s].Name + " (" + Weight(s).ToString("0.##") + ")"));
            Console.WriteLine("  Innsbruck species left out as rare: " + string.Join(", ", Enumerable.Range(0, InnsbruckSpecies.Count).Where(Rare).Select(s => InnsbruckSpecies[s].Name)));
            Check(missing.Length == 0, "every species of the list that is not rare in the climate appears; missing: " + missing);
            Check(rarePlanted.Length == 0, "no species rare in the climate is planted: " + rarePlanted);
            return 3;
        }

        private static int BushesStayAScatteredMinority(TreesPlan trees, int[] species)
        {
            int forest = 0, bushes = 0;
            var windows = new Dictionary<(int, int), (int Trees, int Bushes)>();
            for (int i = 0; i < trees.Count; i++)
            {
                bool bush = InnsbruckSpecies[species[i]].Class == TreeClass.Bush;
                if (trees.Origin(i) == TreeOrigin.TreeCover) { forest++; if (bush) bushes++; }
                var key = ((int)Math.Floor(trees.X(i) / 200), (int)Math.Floor(trees.Z(i) / 200));
                windows.TryGetValue(key, out var w);
                windows[key] = (w.Trees + 1, w.Bushes + (bush ? 1 : 0));
            }
            double share = bushes / (double)forest;
            double worst = windows.Values.Where(w => w.Trees >= 20).Max(w => w.Bushes / (double)w.Trees);
            Console.WriteLine("  Innsbruck bushes: " + (share * 100).ToString("0.0") + "% of forest trees, worst 200 m window " + (worst * 100).ToString("0") + "%");
            Check(share > 0.005 && share < 0.06, "bushes are a small scattered share of the forest: " + (share * 100).ToString("0.0") + "%");
            Check(worst < 0.5, "bushes are never the majority of a 200 m window: worst " + (worst * 100).ToString("0") + "%");
            return 2;
        }

        private static int ConifersGrowHigherUp(TreesPlan trees, int[] species, TerrainPlan terrain)
        {
            var forest = Enumerable.Range(0, trees.Count).Where(i => trees.Origin(i) == TreeOrigin.TreeCover)
                .Select(i => (Height: terrain.HeightAt(trees.X(i), trees.Z(i)), Conifer: InnsbruckSpecies[species[i]].Class == TreeClass.Conifer))
                .OrderBy(t => t.Height).ToList();
            int third = forest.Count / 3;
            double low = forest.Take(third).Count(t => t.Conifer) / (double)third;
            double middle = forest.Skip(third).Take(third).Count(t => t.Conifer) / (double)third;
            double high = forest.Skip(2 * third).Count(t => t.Conifer) / (double)(forest.Count - 2 * third);
            Console.WriteLine("  Innsbruck conifer share by height third: " + low.ToString("0.00") + ", " + middle.ToString("0.00") + ", " + high.ToString("0.00"));
            Check(low < middle && middle < high && high > low + 0.25, "conifers take a larger share higher up: " + low.ToString("0.00") + " < " + middle.ToString("0.00") + " < " + high.ToString("0.00"));
            Check(low > 0.05 && high < 0.98, "every height has some of both: lowest third " + low.ToString("0.00") + ", highest " + high.ToString("0.00"));
            return 2;
        }

        private static int AgesAreMostlyMature(TreesPlan trees)
        {
            // ObjectUtils.InitializeTreeState: below 0.1 child, below 0.25 teen, below 0.6 adult, below 0.95 elderly, else dead.
            int young = 0, adult = 0, old = 0, other = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                float age = trees.Age(i);
                if (age >= 0.1f && age < 0.25f) young++;
                else if (age >= 0.25f && age < 0.6f) adult++;
                else if (age >= 0.6f && age < 0.9f) old++;
                else other++;
            }
            double n = trees.Count;
            Console.WriteLine("  Innsbruck ages: " + (young / n * 100).ToString("0") + "% young, " + (adult / n * 100).ToString("0") + "% adult, " + (old / n * 100).ToString("0") + "% old");
            Check(other == 0, "no tree is planted as a seedling or dead: " + other);
            Check(adult / n > 0.6 && young / n > 0.08 && young / n < 0.25 && old / n > 0.05, "most trees are mature, some young, some old");
            return 2;
        }

        private static async Task<int> TheSameRequestGivesTheSameSpecies(TreesPlan first, int[] species)
        {
            ImportResult? again = await TreesPlaceTests.Plan(TestPlaces.Innsbruck, TreeDensity.Medium, Layer.Terrain, Layer.Water, Layer.Trees);
            TreesPlan second = again!.Plan.Trees!;
            bool same = second.Count == first.Count;
            for (int i = 0; same && i < first.Count; i++)
                same = second.Species(i, InnsbruckSpecies) == species[i] && second.Class(i) == first.Class(i) && second.Age(i) == first.Age(i);
            Check(same, "planning Innsbruck twice gives every tree the same species, class and age");
            return 1;
        }

        private static async Task<int> DavisOrchardsGetFruitTrees()
        {
            ImportResult? result = await TreesPlaceTests.Plan(TestPlaces.Davis, TreeDensity.Medium, Layer.Water, Layer.Trees);
            if (result == null) return 0;
            TreesPlan trees = result.Plan.Trees!;
            int orchard = 0, fruit = 0, park = 0, parkBroadleaf = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                TreeClass kind = InnsbruckSpecies[trees.Species(i, InnsbruckSpecies)].Class;
                if (trees.Origin(i) == TreeOrigin.Orchard) { orchard++; if (kind == TreeClass.Fruit) fruit++; }
                if (trees.Origin(i) == TreeOrigin.Park) { park++; if (kind == TreeClass.Broadleaf) parkBroadleaf++; }
            }
            Check(orchard > 5000 && fruit / (double)orchard > 0.9, "orchards are planted with fruit trees: " + fruit + " of " + orchard);
            Check(park > 500 && parkBroadleaf / (double)park > 0.6, "parks are mostly broadleaf: " + parkBroadleaf + " of " + park);
            return 2;
        }

        private static int ClassesMissingFromTheGameFallBack(TreesPlan trees)
        {
            // A game with only two broadleaf species and a bush: every tree still gets a species of the list,
            // conifer and fruit trees become broadleaf, and the bush stays a minority.
            var few = new[] { TreeClass.Broadleaf, TreeClass.Bush, TreeClass.Broadleaf };
            int bushes = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                int s = trees.Species(i, few);
                if (s < 0 || s >= few.Length) throw new Exception("Check failed: fallback species within the list: " + s);
                if (few[s] == TreeClass.Bush) bushes++;
            }
            Check(bushes < trees.Count * 0.06, "a missing class never turns into bushes: " + bushes + " of " + trees.Count);
            int onlyBushes = trees.Species(0, new[] { TreeClass.Bush });
            Check(onlyBushes == 0, "a list of only bushes still gives a species");
            return 2;
        }

        private static Dictionary<(int, int), int> Majorities(TreesPlan trees, int[] species)
        {
            var counts = new Dictionary<(int, int), int[]>();
            for (int i = 0; i < trees.Count; i++)
            {
                var key = ((int)Math.Floor(trees.X(i) / Cell), (int)Math.Floor(trees.Z(i) / Cell));
                if (!counts.TryGetValue(key, out int[]? c)) counts[key] = c = new int[InnsbruckSpecies.Count];
                c[species[i]]++;
            }
            var majority = new Dictionary<(int, int), int>();
            foreach (KeyValuePair<(int, int), int[]> cell in counts)
            {
                int[] c = cell.Value;
                if (c.Sum() < 6) continue;
                int best = c.Max();
                if (c.Count(v => v == best) == 1) majority[cell.Key] = Array.IndexOf(c, best);
            }
            return majority;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
