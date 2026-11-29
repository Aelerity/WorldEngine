using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The places the panel's Go to row offers after an Import: the map centre, the planned lakes
    /// and rivers, and road ends the game's refusals left open; and latitude/longitude to map position.
    /// </summary>
    internal static class GoToTargetsTests
    {
        private static int _checks;

        public static async Task<int> Run()
        {
            _checks = 0;
            AnyLatitudeLongitudeLandsWhereTheLayersPutIt();
            OpenRoadEndsAreTargets();
            await DavisOffersItsCentreLakesAndCreek();
            Console.WriteLine("Go-to target tests: PASS (" + _checks + ")");
            return _checks;
        }

        private static void AnyLatitudeLongitudeLandsWhereTheLayersPutIt()
        {
            var request = new ImportRequest(38.5449, -121.7405, new[] { Layer.Terrain }, 14336d);
            Cs2HorizontalCoordinate centre = GoToTargets.ToMap(request, 38.5449, -121.7405);
            Check(Math.Abs(centre.X) < 1e-6 && Math.Abs(centre.Z) < 1e-6, "the Import centre is the map centre");
            // 0.01 degree north is about 1110 m; east at 38.5 degrees about 870 m.
            Cs2HorizontalCoordinate north = GoToTargets.ToMap(request, 38.5549, -121.7405);
            Check(Math.Abs(north.X) < 1 && north.Z > 1100 && north.Z < 1120, "0.01 degrees north is about 1110 m north: " + north.Z);
            Cs2HorizontalCoordinate east = GoToTargets.ToMap(request, 38.5449, -121.7305);
            Check(east.X > 860 && east.X < 880 && Math.Abs(east.Z) < 5, "0.01 degrees east is about 870 m east: " + east.X);
            var doubled = new ImportRequest(38.5449, -121.7405, new[] { Layer.Terrain }, 14336d, 2d);
            Check(Math.Abs(GoToTargets.ToMap(doubled, 38.5549, -121.7405).Z - 2 * north.Z) < 1, "at 200% the same place is twice as far from the centre");
        }

        private static void OpenRoadEndsAreTargets()
        {
            var request = new ImportRequest(38.5449, -121.7405, new[] { Layer.Roads }, 14336d);
            RoadSubmission S(string feature, string a, string b, double ax, double bx, string name = "") =>
                new RoadSubmission(feature, "osm:way:" + feature, feature + "-0", "Small Road", a, b,
                    new RoadPoint(ax, 0), new RoadPoint(ax + (bx - ax) / 3, 0), new RoadPoint(ax + 2 * (bx - ax) / 3, 0), new RoadPoint(bx, 0), name);
            RoadSubmission first = S("Road 1", "a", "j", 0, 100, "First Street"), second = S("Road 2", "j", "b", 100, 200);
            var roads = new RoadsPlan(new[] { first, second });
            IReadOnlyList<GoToTarget> none = GoToTargets.WithOpenRoadEnds(Array.Empty<GoToTarget>(), request, roads, Array.Empty<RoadRefusal>());
            Check(none.Count == 0, "no refusal leaves no open end");
            IReadOnlyList<GoToTarget> open = GoToTargets.WithOpenRoadEnds(Array.Empty<GoToTarget>(), request, roads, new[] { new RoadRefusal(second, "the game refused it") });
            Check(open.Count == 1 && Math.Abs(open[0].X - 100) < 1e-9 && Math.Abs(open[0].Z) < 1e-9, "the junction where the refused road should continue is a target");
            Check(open[0].Name == "Open road end on First Street", "named after the road that stops there: " + open[0].Name);
            Check(Math.Abs(GoToTargets.ToMap(request, open[0].Latitude, open[0].Longitude).X - 100) < 0.01, "its latitude and longitude lead back to it");
        }

        private static async Task DavisOffersItsCentreLakesAndCreek()
        {
            ISourceData? source = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (source == null) return;
            TestPlace place = TestPlaces.Davis;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            IReadOnlyList<GoToTarget> targets = result.Plan.GoToTargets;
            Check(targets.Count > 0 && targets[0].Name == "Map centre" && targets[0].X == 0 && targets[0].Z == 0
                && Math.Abs(targets[0].Latitude - place.Latitude) < 1e-9, "the first target is the map centre");
            WaterPlan water = result.Plan.Water!;
            foreach (string name in new[] { "Lake at 38.5577, -121.7830", "Lake at 38.5520, -121.7899", "River Putah Creek" })
            {
                GoToTarget? target = targets.FirstOrDefault(t => t.Name == name);
                Check(target != null, name + " is a target: " + string.Join(", ", targets.Select(t => t.Name)));
                Check(water.IsWaterAt(target!.X, target.Z), name + " target lies on its planned water");
                Cs2HorizontalCoordinate back = GoToTargets.ToMap(request, target.Latitude, target.Longitude);
                Check(Math.Abs(back.X - target.X) < 0.05 && Math.Abs(back.Z - target.Z) < 0.05, name + " target's latitude and longitude lead back to it");
            }
            Check(targets.Count(t => t.Name.StartsWith("Lake", StringComparison.Ordinal) || t.Name.StartsWith("River", StringComparison.Ordinal)) <= GoToTargets.WaterTargets,
                "only the first few water bodies are offered");
        }

        private static void Check(bool condition, string what)
        {
            _checks++;
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
