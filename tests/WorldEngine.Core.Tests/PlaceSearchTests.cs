using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Caching;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Health;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Search;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Place-name search through its one entry point, replaying recorded Nominatim responses
    /// (small JSON files under PlaceSearch/) through the real download machinery.
    /// </summary>
    internal static class PlaceSearchTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await SeveralResultsAreReturnedFromOneRequest();
            checks += await NoMatchGivesAShortMessage();
            checks += await MalformedResponseGivesAShortMessage();
            checks += await NetworkFailureGivesAShortMessage();
            checks += await BlankQuerySendsNothing();
            Console.WriteLine("Place search tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> SeveralResultsAreReturnedFromOneRequest()
        {
            using (var replay = new ReplayedNominatim(_ => Recorded("springfield.json")))
            {
                PlaceSearchOutcome outcome = await PlaceSearch.SearchAsync("Springfield", replay, CancellationToken.None);

                Check(replay.Requests.Count == 1, "one search sends exactly one request (sent " + replay.Requests.Count + ")");
                Check(outcome.Results.Count == 5, "all five recorded Springfields are returned (got " + outcome.Results.Count + ")");
                PlaceSearchResult first = outcome.Results[0];
                Check(first.DisplayName == "Springfield, Sangamon County, Illinois, United States", "the first result is Springfield, Illinois: " + first.DisplayName);
                Check(first.Type == "administrative", "the result carries its type: " + first.Type);
                Check(Math.Abs(first.Latitude - 39.7990175) < 1e-9 && Math.Abs(first.Longitude - -89.6439575) < 1e-9,
                    "the result carries its coordinates: " + first.Latitude + ", " + first.Longitude);
                Check(outcome.Results.Select(r => r.DisplayName).Distinct().Count() == 5, "the results can be told apart by their names");

                Uri uri = replay.Requests[0].Uri;
                Check(uri.Host == "nominatim.openstreetmap.org" && uri.Scheme == "https", "the request goes to Nominatim over HTTPS: " + uri);
                Check(uri.Query.Contains("q=Springfield"), "the request carries the query: " + uri.Query);
                string agent = replay.Requests[0].UserAgent;
                Check(agent.StartsWith("WorldEngine", StringComparison.Ordinal), "the request identifies the mod: " + agent);
                Check(agent.IndexOf('@') < 0 && agent.IndexOf("http", StringComparison.OrdinalIgnoreCase) < 0,
                    "the User-Agent carries no email address or personal link: " + agent);
                return 10;
            }
        }

        private static async Task<int> NoMatchGivesAShortMessage()
        {
            using (var replay = new ReplayedNominatim(_ => Recorded("no-results.json")))
            {
                PlaceSearchOutcome outcome = await PlaceSearch.SearchAsync("Qwzxvbnmplk Nowhereville", replay, CancellationToken.None);
                Check(outcome.Results.Count == 0, "an unknown place returns no results");
                CheckShortMessage(outcome, "no place", "an empty result");
                return 2;
            }
        }

        private static async Task<int> MalformedResponseGivesAShortMessage()
        {
            using (var replay = new ReplayedNominatim(_ => Recorded("malformed.json")))
            {
                PlaceSearchOutcome outcome = await PlaceSearch.SearchAsync("Springfield", replay, CancellationToken.None);
                Check(outcome.Results.Count == 0, "a malformed response returns no results");
                CheckShortMessage(outcome, "could not", "a malformed response");
                return 2;
            }
        }

        private static async Task<int> NetworkFailureGivesAShortMessage()
        {
            using (var replay = new ReplayedNominatim(_ => throw new HttpRequestException("network unreachable")))
            {
                PlaceSearchOutcome outcome = await PlaceSearch.SearchAsync("Springfield", replay, CancellationToken.None);
                Check(replay.Requests.Count == 1, "a failed search is not retried (sent " + replay.Requests.Count + ")");
                Check(outcome.Results.Count == 0, "a network failure returns no results");
                CheckShortMessage(outcome, "coordinates", "a network failure");
                return 3;
            }
        }

        private static async Task<int> BlankQuerySendsNothing()
        {
            using (var replay = new ReplayedNominatim(_ => Recorded("springfield.json")))
            {
                PlaceSearchOutcome outcome = await PlaceSearch.SearchAsync("   ", replay, CancellationToken.None);
                Check(replay.Requests.Count == 0, "a blank query sends no request");
                CheckShortMessage(outcome, "type", "a blank query");
                return 2;
            }
        }

        private static void CheckShortMessage(PlaceSearchOutcome outcome, string expectedWord, string what)
        {
            string message = outcome.Message;
            Check(!string.IsNullOrWhiteSpace(message) && message.Length <= 120
                && message.IndexOf(expectedWord, StringComparison.OrdinalIgnoreCase) >= 0,
                what + " gives a short message mentioning '" + expectedWord + "': " + message);
        }

        private static HttpResponseMessage Recorded(string file)
        {
            string path = Path.Combine(AppContext.BaseDirectory, "PlaceSearch", file);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(path)) };
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class SentRequest
        {
            public SentRequest(Uri uri, string userAgent) { Uri = uri; UserAgent = userAgent; }
            public Uri Uri { get; }
            public string UserAgent { get; }
        }

        /// <summary>
        /// Production-shaped source data (download manager plus a fresh cache folder) whose HTTP
        /// transport answers from a recorded response instead of the network.
        /// </summary>
        private sealed class ReplayedNominatim : ISourceData, IDisposable
        {
            private readonly string _cacheFolder = Path.Combine(Path.GetTempPath(), "worldengine-placesearch-" + Guid.NewGuid().ToString("N"));
            private readonly HttpClient _http;
            private readonly ContentAddressedCache _cache;
            private readonly DownloadManager _downloads;

            public ReplayedNominatim(Func<HttpRequestMessage, HttpResponseMessage> answer)
            {
                _http = new HttpClient(new Handler(this, answer));
                _cache = new ContentAddressedCache(_cacheFolder);
                _downloads = new DownloadManager(_http, _cache, new InMemoryCredentialStore(),
                    new ProviderHealthMonitor(SystemClock.Instance), SystemClock.Instance, SystemDelayScheduler.Instance);
            }

            public List<SentRequest> Requests { get; } = new List<SentRequest>();

            public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                AcquisitionResult result = await _downloads.AcquireAsync(request, token).ConfigureAwait(false);
                if (result.Success && result.CacheEntry != null)
                {
                    CacheEntry entry = result.CacheEntry;
                    return SourceResponse.Content(() => _cache.OpenRead(entry));
                }
                return SourceResponse.Failed(result.StatusCode, result.Failure?.Diagnostic ?? "download failed");
            }

            public void Dispose()
            {
                _downloads.Dispose();
                _http.Dispose();
                try { Directory.Delete(_cacheFolder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            private sealed class Handler : HttpMessageHandler
            {
                private readonly ReplayedNominatim _owner;
                private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;
                public Handler(ReplayedNominatim owner, Func<HttpRequestMessage, HttpResponseMessage> answer) { _owner = owner; _answer = answer; }

                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
                {
                    string agent = request.Headers.TryGetValues("User-Agent", out IEnumerable<string>? values) ? string.Join(" ", values) : string.Empty;
                    lock (_owner.Requests) _owner.Requests.Add(new SentRequest(request.RequestUri!, agent));
                    return Task.FromResult(_answer(request));
                }
            }
        }
    }
}
