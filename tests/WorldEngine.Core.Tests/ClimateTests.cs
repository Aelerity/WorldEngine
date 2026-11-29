using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    internal static class ClimateTests
    {
        private static readonly (TestPlace Place, string Koppen)[] Benchmarks =
        {
            (TestPlaces.Honolulu, "Aw"), (TestPlaces.Davis, "Csa"), (TestPlaces.Sacramento, "Csa"),
            (TestPlaces.SanFrancisco, "Csb"), (TestPlaces.NewYork, "Cfa"), (TestPlaces.Chongqing, "Cfa"),
            (TestPlaces.Monaco, "Csa"), (TestPlaces.Yosemite, "Dsb"), (TestPlaces.Innsbruck, "Dfb"),
            (TestPlaces.Amsterdam, "Cfb")
        };

        internal static ImportRequest Request(TestPlace place) =>
            new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Climate }, place.MapSizeMetres);

        internal static async Task<int> Run()
        {
            int checks = MappingChecks();
            string json = MonthlySeries();
            using var testCache = new TestCache();
            using var downloaded = new DownloadedSourceData(testCache.Path, new PowerHandler(json));
            foreach ((TestPlace place, string koppen) in Benchmarks)
            {
                var request = Request(place);
                ImportResult result = await Plan(request, downloaded);
                ImportResult replay = await Plan(request, new RecordedSourceData(testCache.Path));
                ClimatePlan climate = CheckPlan(replay, request, koppen);
                Check(result.Report.ToText() == replay.Report.ToText(), place.Name + " replays the same Import report offline");
                ClimateMonth february = climate.Months[1];
                Check(february.TemperatureCelsius == 16.5 && Math.Abs(february.PrecipitationMillimetres - (2d * 848 / 30)) < 1e-9,
                    "February means use all 30 years and their eight leap days");
                Check(climate.Months[0].YearMidpoint == 0.5d / 12 && climate.Months[11].YearMidpoint == 11.5d / 12,
                    "monthly targets sit at the editor calendar midpoints");
                checks += 8;
                Console.WriteLine("  " + place.Name + " " + koppen + ": centre and climate report verified using synthetic monthly data");
            }

            foreach (var level in Enum.GetValues<DetailLevel>())
            {
                var selected = Request(TestPlaces.Davis);
                selected.DetailLevel = level;
                Check((await Plan(selected, new StubSource(json))).Plan.Climate != null, "Climate can be planned at " + level);
                var uncheckedRequest = new ImportRequest(selected.Centre.LatitudeDegrees, selected.Centre.LongitudeDegrees,
                    Array.Empty<Layer>(), selected.MapSizeMetres) { DetailLevel = level };
                var unused = new StubSource(json);
                ImportResult uncheckedResult = await Plan(uncheckedRequest, unused);
                Check(uncheckedResult.Plan.Climate == null && uncheckedResult.Report.Layers.Count == 0 && unused.Requests == 0,
                    "unchecked Climate sends no requests and is absent from the report at " + level);
                checks += 2;
            }

            var davis = Request(TestPlaces.Davis);
            var outage = await Plan(davis, new StubSource(null));
            Check(outage.Plan.Climate == null && outage.Report.ToText().Contains("NASA POWER normals unavailable: test outage")
                && outage.Report.ToText().Contains("Csa"), "source failure preserves the Köppen result and reports the cause");
            foreach (string invalid in new[] { MonthlySeries(missing: true), MonthlySeries(fill: true), json.Replace("mm/day", "in/day"), "{\"properties\":" })
            {
                ImportResult failure = await Plan(davis, new StubSource(invalid));
                Check(failure.Plan.Climate == null && failure.Report.Layers.Single().Skipped == 1
                    && failure.Report.ToText().Contains("NASA POWER"), "invalid or incomplete NASA data skips Climate");
                checks++;
            }
            Console.WriteLine("Climate fixture checks: PASS (" + ++checks + ")");

            foreach ((TestPlace place, string koppen) in Benchmarks)
            {
                string suite = TestPlaces.SuiteName(place);
                string folder = TestPlaces.RecordingFolder(place, "climate");
                if (Directory.Exists(Path.Combine(folder, "requests")))
                {
                    var request = Request(place);
                    ImportResult result = await Plan(request, new RecordedSourceData(folder));
                    if (!result.Report.Layers.Single().Entries.Single().Reason.Contains("not in the recording:"))
                    {
                        ClimatePlan climate = CheckPlan(result, request, koppen);
                        Check(climate.Months.Sum(month => month.PrecipitationMillimetres) > 0d, place.Name + " has precipitation");
                        Check(climate.Months[6].TemperatureCelsius > climate.Months[0].TemperatureCelsius, place.Name + " is warmer in July");
                        int mappingChecks = CheckMapping(place, climate);
                        Console.WriteLine("  " + place.Name + " " + koppen + ": " + climate.Summary());
                        checks += PlaceSuites.Ran(suite, 7 + mappingChecks);
                        continue;
                    }
                }
                PlaceSuites.Skip(suite, place, "NASA POWER monthly recording", "climate");
            }
            return checks;
        }

        private static Task<ImportResult> Plan(ImportRequest request, ISourceData source) =>
            ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);

        private static ClimatePlan CheckPlan(ImportResult result, ImportRequest request, string koppen)
        {
            ClimatePlan climate = result.Plan.Climate ?? throw new Exception("Climate plan missing: " + result.Report.ToText());
            Check(climate.Centre == request.Centre, "climate uses the exact import centre");
            Check(climate.KoppenClass == koppen, "expected " + koppen + " at " + request.Centre + ", got " + climate.KoppenClass);
            Check(climate.Months.Select(m => m.Month).SequenceEqual(Enumerable.Range(1, 12)), "normals are in calendar order");
            LayerReport report = result.Report.Layers.Single();
            Check(report.Layer == Layer.Climate && report.Built == 0 && report.Approximated == 1 && report.Skipped == 0
                && report.Entries.Single().Reason.StartsWith(ClimatePlan.ApproximationReason, StringComparison.Ordinal),
                "the plan reports the climate representation approximation");
            Check(report.Entries.Single().Reason.Contains("NASA POWER 1991"), "the report identifies the source and period");
            return climate;
        }

        private static readonly ClimateWeather WetReference = new ClimateWeather(50, 55, 75, 80);

        private static int MappingChecks()
        {
            Check(ImportPlan.ApplyOrder.Last() == Layer.Climate, "Climate applies after every other Layer");
            var extremes = Enumerable.Range(1, 12).Select(i => new ClimateMonth(i, i == 1 ? -80 : 12 + i,
                i == 1 ? 0 : i == 2 ? ClimateWeather.ReferenceRainMillimetres : 5000)).ToArray();
            var north = new ClimatePlan(new Wgs84Coordinate(37, 145), "Cfb", extremes).Seasons(WetReference);
            var south = new ClimatePlan(new Wgs84Coordinate(-37, 145), "Cfb", extremes).Seasons(WetReference);
            Check(north[0].Start == south[0].Start && north[0].DayCelsius == south[0].DayCelsius
                && south[0].TemplatePosition == north[6].TemplatePosition && Math.Abs(south[6].TemplatePosition - north[0].TemplatePosition) < 1e-12,
                "southern locations rotate stock season identities six months while keeping the calendar normals fixed");
            Check(north[0].NightCelsius == -70 && north[0].Weather.RainChance == 0
                && north[0].Weather.CloudAmount == WetReference.CloudAmount / 4, "extreme and dry values respect editor bounds");
            Check(north[1].Weather.RainAmount == WetReference.RainAmount && north[1].Weather.CloudChance == WetReference.CloudChance
                && north[2].Weather.RainAmount == 100 && north[2].Weather.CloudAmount == 100, "reference and extreme precipitation calibrate and clamp");

            ClimateWeather calibration = ClimateWeather.Calibrate(new[]
            {
                new[] { new ClimateWeather(10, 10, 20, 20), new ClimateWeather(60, 80, 85, 75) },
                new[] { new ClimateWeather(40, 30, 65, 50) },
                new[] { new ClimateWeather(101, 40, 40, 40) }
            });
            Check(calibration.RainChance == 50 && calibration.RainAmount == 55 && calibration.CloudChance == 75 && calibration.CloudAmount == 62.5,
                "wet stock seasons contribute one vote per valid prefab");

            var pending = new ReportEntry(Outcome.Approximated, ClimatePlan.ReportFeature, ClimatePlan.ApproximationReason);
            var report = new ImportReport(new[] { new LayerReport(Layer.Climate, new[] { pending }) });
            LayerReport skipped = report.WithFeatureOutcome(Layer.Climate,
                new ReportEntry(Outcome.Skipped, pending.Feature, "Missing private setter.")).Layers.Single();
            Check(skipped.Approximated == 0 && skipped.Skipped == 1 && skipped.Entries.Single().Reason == "Missing private setter.",
                "a write failure replaces the planned outcome with one explicit skip");
            return 6;
        }

        private static int CheckMapping(TestPlace place, ClimatePlan plan)
        {
            IReadOnlyList<ClimateSeason> seasons = plan.Seasons(WetReference);
            Check(seasons.Select(s => s.Start).SequenceEqual(Enumerable.Range(0, 12).Select(i => i / 12d)),
                place.Name + " spans the calendar with twelve start positions");
            Check(seasons.Zip(plan.Months).All(pair => pair.First.DayCelsius > pair.First.NightCelsius
                && pair.First.TemperatureDeviation > 0d
                && Math.Abs((pair.First.DayCelsius + pair.First.NightCelsius) / 2d - pair.Second.TemperatureCelsius) < 1e-9),
                place.Name + " preserves the monthly mean with distinct night and day estimates");
            var wettestLast = seasons.OrderBy(s => plan.Months[s.Month - 1].PrecipitationMillimetres).Select(s => s.Weather).ToArray();
            Check(wettestLast.Zip(wettestLast.Skip(1)).All(pair =>
                WithinOrder(pair.First.RainChance, pair.Second.RainChance) && WithinOrder(pair.First.RainAmount, pair.Second.RainAmount)
                && WithinOrder(pair.First.CloudChance, pair.Second.CloudChance) && WithinOrder(pair.First.CloudAmount, pair.Second.CloudAmount)),
                place.Name + " weather controls increase with precipitation and stay within editor bounds");

            var winter = new[] { seasons[11], seasons[0], seasons[1] };
            if (place == TestPlaces.Honolulu)
                Check(seasons.All(s => s.NightCelsius > 18d)
                    && winter.Average(s => s.Weather.RainChance) > 1.4d * seasons.Skip(5).Take(3).Average(s => s.Weather.RainChance),
                    "Honolulu is warm year-round with a wetter winter");
            else if (place == TestPlaces.Innsbruck || place == TestPlaces.Yosemite)
                Check(winter.All(s => s.NightCelsius < 0d) && seasons[6].DayCelsius > 15d,
                    place.Name + " has freezing winter nights and a warmer summer");
            else if (place == TestPlaces.Amsterdam)
                Check(seasons.All(s => s.NightCelsius > -1d && s.DayCelsius < 24d && s.Weather.RainChance > WetReference.RainChance / 2d),
                    "Amsterdam is mild and wet every month");
            else
                return 3;
            return 4;

            static bool WithinOrder(double first, double second) => first >= 0d && first <= second && second <= 100d;
        }

        private static string MonthlySeries(bool missing = false, bool fill = false)
        {
            // Deliberately synthetic transport fixture. Provider recordings are replayed separately above.
            var temperature = new Dictionary<int, double>();
            var rain = new Dictionary<int, double>();
            for (int year = 2020; year >= 1991; year--)
            {
                for (int month = 12; month >= 1; month--)
                {
                    int key = year * 100 + month;
                    if (missing && key == 199101) continue;
                    temperature.Add(key, fill && key == 199101 ? -999d : month + year - 1991);
                    rain.Add(key, month);
                }
            }
            temperature.Add(202013, -999d); // Annual aggregates are outside the monthly sample.
            return JsonSerializer.Serialize(new
            {
                properties = new { parameter = new { T2M = temperature, PRECTOTCORR = rain } },
                parameters = new { T2M = new { units = "C" }, PRECTOTCORR = new { units = "mm/day" } }
            });
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Climate check failed: " + what);
        }

        private sealed class StubSource : ISourceData
        {
            private readonly string? _json;
            public int Requests { get; private set; }
            public StubSource(string? json) => _json = json;
            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                Requests++;
                return Task.FromResult(_json == null ? SourceResponse.Failed(null, "test outage")
                    : SourceResponse.Content(() => new MemoryStream(Encoding.UTF8.GetBytes(_json))));
            }
        }

        private sealed class PowerHandler : HttpMessageHandler
        {
            private readonly string _json;
            public PowerHandler(string json) => _json = json;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Check(request.RequestUri!.GetLeftPart(UriPartial.Path) == "https://power.larc.nasa.gov/api/temporal/monthly/point"
                    && request.RequestUri.Query.Contains("start=1991&end=2020"), "fixed NASA POWER monthly request");
                Check(request.Headers.UserAgent.ToString() == ClientIdentity.UserAgent && request.Headers.Authorization == null
                    && request.Headers.Referrer == null, "request carries the generic client identity");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_json, Encoding.UTF8, "application/json") });
            }
        }

        private sealed class TestCache : IDisposable
        {
            private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("worldengine-climate-");
            public string Path => _directory.FullName;
            public void Dispose() => _directory.Delete(recursive: true);
        }
    }
}
