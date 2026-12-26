using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Caching;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Health;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #113: a busy server (429, 502-504, no answer in time) is asked again after about 2, 5,
    /// 10 and 20 s, or as long as its Retry-After asks, within the download's budget; a definite
    /// failure (400, 404, 401) ends the download at once; a list of servers moves on without waiting.
    /// Over a fake network and a fake clock: the waits are recorded, not slept.
    /// </summary>
    internal static class RetryBackoffTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await ABusyElevationServerIsAskedAgainWithGrowingWaits();
            checks += await ABusyServerThatRecoversIsUsed();
            checks += await RetryAfterIsHonoured();
            checks += await ADefiniteFailureDoesNotWait();
            checks += await TheWaitsStayInsideTheBudget();
            checks += await AServerThatDoesNotAnswerInTimeBacksOffToo();
            checks += await AListOfServersMovesOnWithoutWaiting();
            checks += await BusyOverpassServersAreAskedAgainWithGrowingWaits();
            checks += await ABusyServersRetryAfterIsHonouredWhileTheOthersAreAsked();
            checks += await AMirrorThatRejectsTheQueryDoesNotEndTheDownload();
            checks += await ASlowServerGetsALongerWaitOnTheNextTry();
            checks += await RateLimitedFirstServerGetsARetry();
            checks += await AnErrorPageIsNotMapData();
            Console.WriteLine("Retry backoff tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> ABusyElevationServerIsAskedAgainWithGrowingWaits()
        {
            // The owner's Honolulu run: the USGS 3DEP catalog answered 504 five times in 3 s.
            var run = new Download(_ => Status(HttpStatusCode.GatewayTimeout));
            AcquisitionResult r = await run.Acquire(Spec(new Providers.USGS.Usgs3DepTerrainProvider().Descriptor,"https://elevation.nationalmap.gov/arcgis/rest/services/3DEPElevation/ImageServer/query"));
            double[] waits = run.Delay.Waits.Select(w => w.TotalSeconds).ToArray();
            Check(!r.Success && run.Network.Count == 5, "3DEP gets its five tries: " + run.Network.Count);
            Check(waits.Length == 4 && Within(waits[0], 2) && Within(waits[1], 5) && Within(waits[2], 10) && Within(waits[3], 20),
                "the waits grow about 2, 5, 10, 20 s: " + string.Join(", ", waits.Select(S)));
            Check(waits.Sum() <= 60, "terrain falls back within about a minute of waiting: " + S(waits.Sum()));
            Check(r.Failure!.Diagnostic.Contains("HTTP 504"), "the failure names the busy answer: " + r.Failure.Diagnostic);
            return 4;
        }

        private static async Task<int> ABusyServerThatRecoversIsUsed()
        {
            int n = 0;
            var run = new Download(_ => ++n == 1 ? Status(HttpStatusCode.ServiceUnavailable) : Ok());
            AcquisitionResult r = await run.Acquire(Spec(Policy(4)));
            Check(r.Success && r.TransportAttempts == 2 && run.Delay.Waits.Count == 1 && Within(run.Delay.Waits[0].TotalSeconds, 2),
                "a 503 then an answer: one wait of about 2 s, then the answer is used (" + string.Join(", ", run.Delay.Waits.Select(w => S(w.TotalSeconds))) + ")");
            return 1;
        }

        private static async Task<int> RetryAfterIsHonoured()
        {
            int n = 0;
            var run = new Download(_ => ++n == 1 ? Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(15)) : Ok());
            AcquisitionResult r = await run.Acquire(Spec(Policy(4)));
            Check(r.Success && run.Delay.Waits.Sum(w => w.TotalSeconds) >= 15, "a 503 with Retry-After 15 s waits 15 s: " + string.Join(", ", run.Delay.Waits.Select(w => S(w.TotalSeconds))));

            n = 0;
            var limited = new Download(_ => ++n == 1 ? Status((HttpStatusCode)429, TimeSpan.FromSeconds(9)) : Ok());
            r = await limited.Acquire(Spec(Policy(4)));
            Check(r.Success && limited.Delay.Waits.Sum(w => w.TotalSeconds) >= 9 && limited.Delay.Waits.Sum(w => w.TotalSeconds) < 18,
                "a 429 with Retry-After 9 s waits 9 s, once: " + string.Join(", ", limited.Delay.Waits.Select(w => S(w.TotalSeconds))));

            var tooLong = new Download(_ => Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromMinutes(10)));
            r = await tooLong.Acquire(Spec(Policy(4)));
            Check(!r.Success && tooLong.Network.Count == 1 && tooLong.Delay.Waits.Count == 0,
                "a Retry-After longer than the budget fails at once instead of waiting: " + tooLong.Network.Count + " tries");
            return 3;
        }

        private static async Task<int> ADefiniteFailureDoesNotWait()
        {
            foreach (HttpStatusCode code in new[] { HttpStatusCode.NotFound, HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
            {
                var run = new Download(_ => Status(code));
                AcquisitionResult r = await run.Acquire(Spec(Policy(4)));
                Check(!r.Success && run.Network.Count == 1 && run.Delay.Waits.Count == 0, "HTTP " + (int)code + " ends the download at once, without waiting");
            }
            return 4;
        }

        private static async Task<int> TheWaitsStayInsideTheBudget()
        {
            // 30 s to get an answer: about 2 + 5 + 10 s of waits fit, the 20 s wait does not, so the
            // download fails after the fourth try instead of sleeping out its budget.
            var run = new Download(_ => Status(HttpStatusCode.ServiceUnavailable));
            DownloadRequestSpec spec = Spec(Policy(8));
            spec.Budget = new DownloadBudget(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60));
            AcquisitionResult r = await run.Acquire(spec);
            Check(!r.Success && run.Network.Count == 4 && run.Delay.Waits.Count == 3 && run.Delay.Waits.Sum(w => w.TotalSeconds) < 30,
                "inside a 30 s budget: 4 tries, 3 waits (" + string.Join(", ", run.Delay.Waits.Select(w => S(w.TotalSeconds))) + ")");
            return 1;
        }

        private static async Task<int> AServerThatDoesNotAnswerInTimeBacksOffToo()
        {
            var run = new Download(_ => new TaskCompletionSource<HttpResponseMessage>().Task);
            DownloadRequestSpec spec = Spec(Policy(3));
            spec.Budget = new DownloadBudget(TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60));
            AcquisitionResult r = await run.Acquire(spec);
            double[] waits = run.Delay.Waits.Select(w => w.TotalSeconds).ToArray();
            Check(!r.Success && run.Network.Count == 4 && waits.Length == 3 && Within(waits[0], 2) && Within(waits[1], 5) && Within(waits[2], 10),
                "a server that does not answer in time is asked again after about 2, 5, 10 s: " + string.Join(", ", waits.Select(S)));
            return 1;
        }

        private static async Task<int> AListOfServersMovesOnWithoutWaiting()
        {
            // The Overpass servers (ticket #111): each try goes to the next server at once; only a
            // second try of a server that already failed waits.
            var servers = new[] { new Uri("https://one.example/api"), new Uri("https://two.example/api"), new Uri("https://three.example/api"), new Uri("https://four.example/api") };
            var run = new Download(_ => Status(HttpStatusCode.GatewayTimeout));
            AcquisitionResult r = await run.Acquire(new DownloadRequestSpec(Identity(Policy(3)), servers, s => new HttpRequestMessage(HttpMethod.Post, s)));
            Check(!r.Success && run.Network.Distinct().Count() == 4 && run.Network.Count == 4 && run.Delay.Waits.Count == 0,
                "four busy servers are each tried once without waiting: " + string.Join(", ", run.Network));

            var again = new Download(_ => Status(HttpStatusCode.GatewayTimeout));
            r = await again.Acquire(new DownloadRequestSpec(Identity(Policy(5)), servers, s => new HttpRequestMessage(HttpMethod.Post, s)));
            Check(again.Network.Count == 6 && again.Delay.Waits.Count == 2 && Within(again.Delay.Waits[0].TotalSeconds, 2),
                "a second round of the same servers waits before each try: " + string.Join(", ", again.Delay.Waits.Select(w => S(w.TotalSeconds))));
            return 2;
        }

        // Ticket #115: the road download on 2026-11-14 while every public Overpass server was at
        // capacity (overpass-api.de: HTTP 502 in 0.6 s). A busy server is left for about 5, 10, 20,
        // 40 s while the others are asked; one request at a time; at most 8 tries in about 4 minutes.

        private static readonly Uri[] OverpassServers =
        {
            new Uri("https://overpass-api.de/api/interpreter"),
            new Uri("https://overpass.private.coffee/api/interpreter"),
            new Uri("https://overpass.kumi.systems/api/interpreter"),
            new Uri("https://maps.mail.ru/osm/tools/overpass/api/interpreter")
        };

        private static DownloadRequestSpec RoadSpec(DownloadBudget budget)
        {
            var spec = new DownloadRequestSpec(Identity(new Providers.OSM.OpenStreetMapTransportProvider().Descriptor), OverpassServers, s => new HttpRequestMessage(HttpMethod.Post, s));
            spec.Budget = budget;
            return spec;
        }

        private static async Task<int> BusyOverpassServersAreAskedAgainWithGrowingWaits()
        {
            int inFlight = 0, most = 0;
            var asked = new List<(string Host, DateTimeOffset At)>();
            Download? run = null;
            run = new Download(async r =>
            {
                int now = Interlocked.Increment(ref inFlight);
                lock (asked) { most = Math.Max(most, now); asked.Add((r.RequestUri!.Host, run!.Clock.UtcNow)); }
                await Task.Yield();
                Interlocked.Decrement(ref inFlight);
                return await Status(HttpStatusCode.BadGateway);
            });
            AcquisitionResult r = await run.Acquire(RoadSpec(DownloadBudget.ForBusyServers(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(5))));
            Check(!r.Success && asked.Count == 8, "every server busy: 8 tries in all, not more: " + asked.Count);
            Check(most == 1, "never more than one request in flight: " + most);
            Check(asked.Take(4).Select(a => a.Host).Distinct().Count() == 4 && (asked[3].At - asked[0].At).TotalSeconds < 4,
                "the first round asks each server once, without waiting: " + string.Join(", ", asked.Select(a => a.Host)));
            var main = asked.Where(a => a.Host == "overpass-api.de").Select(a => a.At).ToArray();
            Check(main.Length >= 2 && (main[1] - main[0]).TotalSeconds >= 4 && (main.Length < 3 || (main[2] - main[1]).TotalSeconds >= 8),
                "overpass-api.de is asked again after about 5 s, then after about 10 s: " + string.Join(", ", main.Select(t => S((t - main[0]).TotalSeconds))));
            Check(run.Clock.UtcNow - asked[0].At < TimeSpan.FromMinutes(4), "the waits stay inside the 4 minutes");
            Check(r.Failure!.Diagnostic.Contains("HTTP 502"), "the failure names the busy answers: " + r.Failure.Diagnostic);
            return 6;
        }

        private static async Task<int> ABusyServersRetryAfterIsHonouredWhileTheOthersAreAsked()
        {
            var asked = new List<(string Host, DateTimeOffset At)>();
            Download? run = null;
            run = new Download(req =>
            {
                lock (asked) asked.Add((req.RequestUri!.Host, run!.Clock.UtcNow));
                return req.RequestUri!.Host switch
                {
                    "overpass-api.de" => Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(60)),
                    "overpass.private.coffee" => Status(HttpStatusCode.GatewayTimeout),
                    _ => Status(HttpStatusCode.BadRequest)
                };
            });
            AcquisitionResult r = await run.Acquire(RoadSpec(DownloadBudget.ForBusyServers(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(5))));
            var main = asked.Where(a => a.Host == "overpass-api.de").Select(a => a.At).ToArray();
            Check(main.Length >= 2 && (main[1] - main[0]).TotalSeconds >= 60, "overpass-api.de is left alone for the 60 s its Retry-After asks: "
                + string.Join(", ", asked.Select(a => a.Host + " " + S((a.At - asked[0].At).TotalSeconds))));
            Check(asked.Skip(1).TakeWhile(a => a.Host != "overpass-api.de").Count(a => a.Host == "overpass.private.coffee") >= 3, "the other busy server is asked meanwhile, after about 5, 10 and 20 s");
            return 2;
        }

        private static async Task<int> RateLimitedFirstServerGetsARetry()
        {
            var times = new List<DateTimeOffset>();
            Download? run = null;
            run = new Download(req =>
            {
                if (req.RequestUri!.Host != "overpass-api.de") return Status(HttpStatusCode.BadGateway);
                times.Add(run!.Clock.UtcNow);
                return times.Count == 1 ? Status((HttpStatusCode)429, TimeSpan.FromSeconds(30)) : Ok();
            });
            var answer = await run.Acquire(RoadSpec(DownloadBudget.ForBusyServers(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(5))));
            Check(answer.Success && times.Count == 2 && run.Network.Count <= 8, "fast mirror errors cannot consume every retry");
            Check(times[1] - times[0] >= TimeSpan.FromSeconds(30), "the leading server's cooldown is respected");
            return 2;
        }

        private static async Task<int> AnErrorPageIsNotMapData()
        {
            // 2026-12-03, Phoenix and Barcelona: overpass-api.de answered 502, then private.coffee and kumi.systems
            // answered 200 with an HTML page ("runtime error: open64 ... osm3s_osm_base"), which was kept as the map data.
            Task<HttpResponseMessage> Page() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body>Error: runtime error</body></html>", System.Text.Encoding.UTF8, "text/html") });
            int main = 0;
            var run = new Download(req => req.RequestUri!.Host == "overpass-api.de" ? (++main == 1 ? Status(HttpStatusCode.BadGateway) : Ok()) : Page());
            AcquisitionResult r = await run.Acquire(RoadSpec(DownloadBudget.ForBusyServers(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(5))));
            Check(r.Success && r.CacheEntry!.ContentLength == 2 && run.Network.Count(h => h != "overpass-api.de") >= 1,
                "an error page is a failed try and the real answer is the one kept: " + string.Join(", ", run.Network));

            var pages = new Download(_ => Page());
            AcquisitionResult none = await pages.Acquire(RoadSpec(DownloadBudget.ForBusyServers(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5))));
            Check(!none.Success && none.Failure!.Diagnostic.Contains("error page"), "only error pages: the download fails and says why: " + (none.Failure?.Diagnostic ?? "succeeded"));
            return 2;
        }

        private static async Task<int> AMirrorThatRejectsTheQueryDoesNotEndTheDownload()
        {
            // 2026-11-14: kumi.systems and maps.mail.ru answered HTTP 400 to the query overpass-api.de accepts.
            var run = new Download(req => req.RequestUri!.Host switch
            {
                "overpass.kumi.systems" => Status(HttpStatusCode.BadRequest),
                "maps.mail.ru" => Status(HttpStatusCode.BadRequest),
                _ => Status(HttpStatusCode.BadGateway)
            });
            AcquisitionResult r = await run.Acquire(RoadSpec(DownloadBudget.ForBusyServers(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(5))));
            Check(!r.Success && run.Network.Count(h => h == "overpass.kumi.systems") == 1 && run.Network.Count(h => h == "maps.mail.ru") == 1
                && run.Network.Count(h => h == "overpass-api.de") >= 2,
                "a server that rejects the query is not asked again, the busy ones are: " + string.Join(", ", run.Network));

            var answers = new Download(req => req.RequestUri!.Host switch
            {
                "overpass.kumi.systems" => Status(HttpStatusCode.BadRequest),
                "maps.mail.ru" => Ok(),
                _ => Status(HttpStatusCode.BadGateway)
            });
            r = await answers.Acquire(RoadSpec(DownloadBudget.ForBusyServers(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(5))));
            Check(r.Success && answers.Network.Last() == "maps.mail.ru", "after a rejection the next server's answer is used: " + string.Join(", ", answers.Network));
            return 2;
        }

        private static async Task<int> ASlowServerGetsALongerWaitOnTheNextTry()
        {
            // Overpass computes before it sends headers: a try that got no answer in time makes the next try wait longer, up to the cap.
            var waits = new List<string>();
            var run = new Download(_ => new TaskCompletionSource<HttpResponseMessage>().Task);
            DownloadRequestSpec spec = RoadSpec(new DownloadBudget(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60),
                maximumAttempt: TimeSpan.FromSeconds(0.4), tries: 8, firstBackoff: TimeSpan.Zero));
            spec.Watch = a => { if (a.Stage == DownloadAttemptStage.Failed) lock (waits) waits.Add(a.Outcome); };
            AcquisitionResult r = await run.Acquire(spec);
            Check(!r.Success && waits.Count >= 3 && waits[0].Contains("0.2 s") && waits[1].Contains("0.4 s") && waits[2].Contains("0.4 s"),
                "the wait for an answer grows from 0.2 s to its 0.4 s cap: " + string.Join(" | ", waits));
            return 1;
        }

        private static bool Within(double seconds, double nominal) => seconds >= nominal * 0.8 - 1e-9 && seconds <= nominal * 1.2 + 1e-9;
        private static string S(double seconds) => seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";

        private static RateLimitPolicy Policy(int retries) => new RateLimitPolicy(1, TimeSpan.Zero, retries, TimeSpan.FromSeconds(90), 1L << 20);

        private static ProviderDescriptor Descriptor(RateLimitPolicy policy) =>
            new ProviderDescriptor(new ProviderId("backoff-test"), new DatasetId("test-data"), "1", new[] { ProviderLayerKind.Elevation }, ProviderCoverage.Global, null,
                ProviderAuthorityTier.GlobalReference, 0, CredentialRequirement.None, policy,
                new Providers.Provenance.LicenseDescriptor("test", Providers.Provenance.LicenseClass.AttributionRequired, "https://example.test", "test"), new Dictionary<string, string>());

        private static ProviderRequestIdentity Identity(RateLimitPolicy policy) => Identity(Descriptor(policy));
        private static ProviderRequestIdentity Identity(ProviderDescriptor descriptor) =>
            new ProviderRequestIdentity(descriptor, "GET", "backoff/" + Guid.NewGuid().ToString("N"), new Dictionary<string, string> { { "format", "test" } });

        private static DownloadRequestSpec Spec(RateLimitPolicy policy) => Spec(Descriptor(policy), "https://data.example.test/tile");
        private static DownloadRequestSpec Spec(ProviderDescriptor descriptor, string uri) =>
            new DownloadRequestSpec(Identity(descriptor), _ => new HttpRequestMessage(HttpMethod.Get, uri));

        private static Task<HttpResponseMessage> Ok() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });

        private static Task<HttpResponseMessage> Status(HttpStatusCode code, TimeSpan? retryAfter = null)
        {
            var response = new HttpResponseMessage(code) { Content = new StringContent("busy") };
            if (retryAfter.HasValue) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter.Value);
            return Task.FromResult(response);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        /// <summary>One download through the downloader, over a fake network, clock and delay.</summary>
        private sealed class Download
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _answer;
            public Download(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) { _answer = answer; Delay = new RecordingDelay(Clock); }
            public FakeTime Clock { get; } = new FakeTime();
            public RecordingDelay Delay { get; }
            public List<string> Network { get; } = new List<string>();

            public async Task<AcquisitionResult> Acquire(DownloadRequestSpec spec)
            {
                string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "worldengine-backoff-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using (var http = new HttpClient(new Handler(r => { lock (Network) Network.Add(r.RequestUri!.Host); return _answer(r); })))
                    using (var downloads = new DownloadManager(http, new ContentAddressedCache(folder), new InMemoryCredentialStore(), new ProviderHealthMonitor(Clock), Clock, Delay))
                        return await downloads.AcquireAsync(spec, CancellationToken.None);
                }
                finally { try { if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true); } catch (System.IO.IOException) { } }
            }
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _answer;
            public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) { _answer = answer; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _answer(request);
        }

        private sealed class FakeTime : IClock
        {
            private DateTimeOffset _now = new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);
            public DateTimeOffset UtcNow { get { lock (this) return _now; } }
            public void Advance(TimeSpan by) { lock (this) _now += by; }
        }

        /// <summary>Records each wait and moves the fake clock on, instead of sleeping.</summary>
        private sealed class RecordingDelay : IDelayScheduler
        {
            private readonly FakeTime _clock;
            public RecordingDelay(FakeTime clock) { _clock = clock; }
            public List<TimeSpan> Waits { get; } = new List<TimeSpan>();
            public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (Waits) Waits.Add(delay);
                _clock.Advance(delay);
                return Task.CompletedTask;
            }
        }
    }
}
