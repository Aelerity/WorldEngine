using System;
using System.Collections.Generic;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    internal static class BridgeProfileTests
    {
        public static int Run()
        {
            var graph = new Dictionary<string, List<(string To, double Length, double Grade)>>(StringComparer.Ordinal);
            void Link(string a, string b, double length)
            {
                if (!graph.TryGetValue(a, out var from)) graph.Add(a, from = new List<(string, double, double)>());
                if (!graph.TryGetValue(b, out var to)) graph.Add(b, to = new List<(string, double, double)>());
                from.Add((b, length, 0.1));
                to.Add((a, length, 0.1));
            }
            Link("a", "junction", 1);
            Link("b", "junction", 1);
            Link("c", "junction", Math.BitIncrement(1));
            Link("junction", "far", 100);
            Link("d", "spur", 5);
            var nearest = Bridges.NearestAbutments(graph, new[] { "c", "a", "b", "d" });
            Check(nearest["junction"] == (2, 1d, 3, 1d), "equidistant abutments keep their input order");
            Check(nearest["far"] == (1, 101d, 2, 101d), "a longer path that rounds to a tie still uses the first abutment");
            Check(nearest["spur"].First == 4 && nearest["spur"].Second == 0, "only reachable abutments are considered");
            return 3;
        }

        private static void Check(bool correct, string message)
        {
            if (!correct) throw new Exception("Check failed: " + message);
        }
    }
}
