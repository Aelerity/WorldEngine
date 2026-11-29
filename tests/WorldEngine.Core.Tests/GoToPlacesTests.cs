using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Search;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #96: the finished screen's Go to box resolves coordinates, then the Import's road
    /// names, then the place search limited to the generated area; an unknown name moves nothing.
    /// </summary>
    internal static class GoToPlacesTests
    {
        private static int _checks;

        private static readonly ImportRequest Davis = new ImportRequest(38.5449, -121.7405, new[] { Layer.Roads }, 14336);

        public static int Run()
        {
            _checks = 0;
            Coordinates();
            StreetNames();
            SeveralStreetsMatch();
            UnknownNamesNeedTheSearch();
            SearchResultsOutsideTheAreaAreIgnored();
            TheSearchIsLimitedToTheArea().GetAwaiter().GetResult();
            Console.WriteLine("Go to places tests: PASS (" + _checks + ")");
            return _checks;
        }

        private static RoadSubmission Road(string name, double x, double z, int n) =>
            new RoadSubmission("road " + n, "osm:way:" + n, "piece:" + n, "Small Road", "a" + n, "b" + n,
                new RoadPoint(x - 100, z), new RoadPoint(x - 50, z), new RoadPoint(x + 50, z), new RoadPoint(x + 100, z), name);

        private static GoToPlaces Places() => new GoToPlaces(Davis, new RoadsPlan(new[]
        {
            Road("Russell Boulevard", 5000, 5000, 1),
            Road("Russell Boulevard", 200, 0, 2),
            Road("Main Street", 1000, 0, 3),
            Road("Main Avenue", -200, 100, 4),
            Road("Main Street Extension", 50, 100, 5),
            Road("St. Mary's Road", 0, 2000, 6),
            Road("", 0, 0, 7),
            Road("I 80 / US 40", 3000, 0, 8),
        }));

        /// <summary>Where on the map an answer sends the camera.</summary>
        private static Cs2HorizontalCoordinate At(GoToAnswer answer) => GoToTargets.ToMap(Davis, answer.Latitude, answer.Longitude);

        private static bool Near(GoToAnswer answer, double x, double z)
        {
            Cs2HorizontalCoordinate at = At(answer);
            return Math.Abs(at.X - x) < 0.5 && Math.Abs(at.Z - z) < 0.5;
        }

        private static void Coordinates()
        {
            GoToAnswer typed = Places().Resolve(" 38.55, -121.70 ");
            Check(typed.Found && typed.Kind == GoToAnswerKind.Coordinates && typed.Latitude == 38.55 && typed.Longitude == -121.70, "coordinates: \"lat, lon\" go there at once");
            Check(typed.Line.Length == 0, "coordinates: the camera line says where; nothing is chosen: " + typed.Line);
            Check(Places().Resolve("38.55 -121.70").Kind == GoToAnswerKind.Coordinates, "coordinates: separated by a space");
            Check(new GoToPlaces(Davis, null).Resolve("38.55, -121.70").Found, "coordinates: work without any planned road");
            GoToAnswer empty = Places().Resolve("   ");
            Check(!empty.Found && !empty.NeedsSearch && empty.Line == "Type a street, a landmark or coordinates (latitude, longitude).", "coordinates: an empty box says what to type: " + empty.Line);
        }

        private static void StreetNames()
        {
            GoToAnswer russell = Places().Resolve("russell boulevard");
            Check(russell.Found && russell.Kind == GoToAnswerKind.Street && russell.Name == "Russell Boulevard", "streets: a name in any case");
            Check(Near(russell, 200, 0), "streets: the piece of the street nearest the map centre, at its middle: " + At(russell).X + ", " + At(russell).Z);
            Check(russell.Line == "Russell Boulevard", "streets: the line names the street: " + russell.Line);
            Check(Places().Resolve("St Marys Road").Name == "St. Mary's Road", "streets: punctuation is ignored");
            Check(Places().Resolve("ST. MARY").Name == "St. Mary's Road", "streets: a unique prefix is enough");
            Check(Places().Resolve("russ").Name == "Russell Boulevard", "streets: a short unique prefix");
            Check(Places().Resolve("I-80").Name == "I 80 / US 40", "streets: a route number");
            GoToAnswer exact = Places().Resolve("main street");
            Check(exact.Name == "Main Street" && Near(exact, 1000, 0) && exact.Line == "Main Street",
                "streets: a whole name wins over longer names it begins: " + exact.Name + " / " + exact.Line);
        }

        private static void SeveralStreetsMatch()
        {
            GoToAnswer main = Places().Resolve("Main");
            Check(main.Found && main.Name == "Main Street Extension" && Near(main, 50, 100), "several: the street nearest the map centre: " + main.Name);
            Check(main.Line == "3 streets match \"Main\": Main Street Extension, the one nearest the map centre", "several: says which was chosen: " + main.Line);
        }

        private static void UnknownNamesNeedTheSearch()
        {
            GoToAnswer capitol = Places().Resolve("Capitol");
            Check(!capitol.Found && capitol.NeedsSearch && capitol.Query == "Capitol", "unknown: a name that is no street goes to the place search");
            Check(new GoToPlaces(Davis, null).Resolve("Main").NeedsSearch, "unknown: without planned roads every name goes to the place search");
            Check(Places().Resolve("95, 10").NeedsSearch, "unknown: numbers out of range are searched as a name");
        }

        private static PlaceSearchOutcome Outcome(params PlaceSearchResult[] results) => new PlaceSearchOutcome(results, results.Length == 0 ? "No place found for \"x\"." : string.Empty);

        private static void SearchResultsOutsideTheAreaAreIgnored()
        {
            GoToPlaces places = Places();
            var far = new PlaceSearchResult("Capitol, Washington, United States", "government", 38.8899, -77.0091);
            var inside = new PlaceSearchResult("Capitol, Davis, California", "attraction", 38.5450, -121.7400);
            GoToAnswer found = places.FromSearch("Capitol", Outcome(far, inside));
            Check(found.Found && found.Kind == GoToAnswerKind.Place && found.Latitude == 38.5450 && found.Longitude == -121.7400, "search: the first result inside the generated area");
            Check(found.Line == "Capitol, Davis, California", "search: the line names the place: " + found.Line);
            GoToAnswer outside = places.FromSearch("Capitol", Outcome(far));
            Check(!outside.Found && outside.Line == "No street or place named \"Capitol\" in the generated area; the camera did not move.",
                "search: a place only outside the area is unknown: " + outside.Line);
            Check(places.FromSearch("Capitol", Outcome()).Line == outside.Line, "search: nothing found says the same");
            GoToAnswer down = places.FromSearch("Capitol", new PlaceSearchOutcome(Array.Empty<PlaceSearchResult>(), PanelTexts.SearchUnavailable, unavailable: true));
            Check(!down.Found && down.Line == "No street named \"Capitol\" in the generated area, and the place search is unavailable right now; the camera did not move.",
                "search: an unavailable search says so: " + down.Line);
            Check(new[] { found.Line, outside.Line, down.Line, Places().Resolve("Main").Line, Places().Resolve("").Line }.All(t => t.All(c => c < 128)), "texts: ASCII");
        }

        private static async Task TheSearchIsLimitedToTheArea()
        {
            var source = new OneAnswer("[{\"display_name\":\"Far away\",\"type\":\"city\",\"lat\":\"10\",\"lon\":\"10\"},"
                + "{\"display_name\":\"Davis Amtrak Station\",\"type\":\"station\",\"lat\":\"38.5436\",\"lon\":\"-121.7378\"}]");
            GoToPlaces places = Places();
            GoToAnswer answer = await places.SearchAsync("Amtrak", source, CancellationToken.None);
            Check(source.Uri != null && source.Uri.Query.Contains("bounded=1") && source.Uri.Query.Contains("viewbox="), "search: Nominatim is asked within a box: " + source.Uri);
            string box = Uri.UnescapeDataString(source.Uri!.Query.Split('&').First(p => p.StartsWith("viewbox=")).Substring(8));
            double[] edges = box.Split(',').Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            // A 14336 m map at 1:1 spans about 0.0645 degrees of latitude either side of Davis.
            Check(edges.Length == 4 && Math.Abs(edges[0] - -121.8229) < 0.002 && Math.Abs(edges[2] - -121.6581) < 0.002
                && Math.Abs(edges[1] - 38.6094) < 0.002 && Math.Abs(edges[3] - 38.4804) < 0.002, "search: the box is the generated area (west, north, east, south): " + box);
            Check(answer.Found && answer.Name == "Davis Amtrak Station", "search: a result outside the box is still dropped: " + answer.Line);
            Check((await places.SearchAsync("38.5, -121.7", source, CancellationToken.None)).Kind == GoToAnswerKind.Coordinates, "search: coordinates need no search");
        }

        /// <summary>Answers every request with the same Nominatim JSON and keeps the last address asked.</summary>
        private sealed class OneAnswer : ISourceData
        {
            private readonly byte[] _json;
            public OneAnswer(string json) { _json = Encoding.UTF8.GetBytes(json); }
            public Uri? Uri { get; private set; }

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                using (var message = request.Build(null, 1)) Uri = message.RequestUri;
                return Task.FromResult(SourceResponse.Content(() => new MemoryStream(_json)));
            }
        }

        private static void Check(bool ok, string name)
        {
            _checks++;
            if (!ok) throw new InvalidOperationException("FAIL  " + name);
            Console.WriteLine("PASS  " + name);
        }
    }
}
