using System;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// River mouths and the sea, on a small hand-made map: too fine for a place-level test to show
    /// which cells joined.
    /// </summary>
    internal static class SeaShapingTests
    {
        public static int Run()
        {
            // 6 x 6 cells, ocean down the west column. Row 2 is a river running east from the ocean:
            // low for three cells, then 20 m high. Row 4 holds a low river that never touches the ocean.
            const int n = 6;
            var classes = new WaterClass[n * n];
            var heights = new float[n * n];
            for (int i = 0; i < heights.Length; i++) heights[i] = 30f;
            for (int row = 0; row < n; row++) { classes[row * n] = WaterClass.Ocean; heights[row * n] = 0f; }
            for (int column = 1; column < n; column++)
            {
                classes[2 * n + column] = WaterClass.River;
                heights[2 * n + column] = column <= 3 ? 4f : 20f;
            }
            for (int column = 3; column < n; column++) { classes[4 * n + column] = WaterClass.River; heights[4 * n + column] = 2f; }

            bool[] sea = SeaShaping.MarkSea(classes, n, cell => heights[cell]);

            Check(sea[2 * n + 1] && sea[2 * n + 2] && sea[2 * n + 3], "the low river mouth joins the sea instead of being dammed");
            Check(!sea[2 * n + 4] && !sea[2 * n + 5], "the river upstream, 20 m high, stays a river");
            Check(!sea[4 * n + 3] && !sea[4 * n + 5], "a low river that does not reach the sea is not sea");
            Check(!sea[1 * n + 1], "dry land beside the ocean is not sea");

            bool[] withoutHeights = SeaShaping.MarkSea(classes, n, null);
            Check(withoutHeights[2 * n] && !withoutHeights[2 * n + 1], "without heights only the ocean is sea");
            Console.WriteLine("Sea shaping tests: PASS (5 checks)");
            return 5;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
