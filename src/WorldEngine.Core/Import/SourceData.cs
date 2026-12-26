using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Caching;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Health;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Where an Import gets its source data: "fetch this request". Production downloads through the
    /// cache (<see cref="DownloadedSourceData"/>); tests replay a recording (<see cref="RecordedSourceData"/>).
    /// </summary>
    public interface ISourceData
    {
        Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token);
    }

    /// <summary>The outcome of one fetch: readable content, or a failure with a reason.</summary>
    public sealed class SourceResponse
    {
        private readonly Func<Stream>? _open;

        private SourceResponse(Func<Stream>? open, HttpStatusCode? statusCode, string failure, string note = "")
        {
            _open = open; StatusCode = statusCode; Failure = failure; Note = note;
        }

        /// <summary>
        /// Set when the content is not the answer to this exact request but a saved answer for the same
        /// area from an earlier download, because the servers did not answer: says so, for the report.
        /// </summary>
        public string Note { get; }

        /// <summary>True when the content is an earlier download stood in for this request (<see cref="Note"/> says which).</summary>
        public bool IsStandIn => Note.Length > 0;

        public bool Succeeded => _open != null;
        public HttpStatusCode? StatusCode { get; }
        public string Failure { get; }

        public Stream OpenRead()
        {
            if (_open == null) throw new InvalidOperationException("A failed source response has no content: " + Failure);
            return _open();
        }

        public static SourceResponse Content(Func<Stream> open) =>
            new SourceResponse(open ?? throw new ArgumentNullException(nameof(open)), HttpStatusCode.OK, string.Empty);

        /// <summary>A saved earlier download standing in for this request; <paramref name="note"/> says which and why.</summary>
        public static SourceResponse StandIn(Func<Stream> open, string note) =>
            new SourceResponse(open ?? throw new ArgumentNullException(nameof(open)), HttpStatusCode.OK, string.Empty, string.IsNullOrWhiteSpace(note) ? "an earlier download" : note);

        public static SourceResponse Failed(HttpStatusCode? statusCode, string reason) =>
            new SourceResponse(null, statusCode, string.IsNullOrWhiteSpace(reason) ? "unknown failure" : reason);
    }

    /// <summary>
    /// Downloads from the real services into a content-addressed cache folder. The cache answers
    /// first: the exact request, or the same area and query asked with a centre a few centimetres
    /// off, or for OpenStreetMap roads a larger area around it (<see cref="SameAreaCache.Containing"/>); an answer from a service whose data changes (<see cref="Changes"/>) saved more than
    /// <see cref="RefreshAfter"/> ago is downloaded again, and stands in when that fails. Every
    /// download is bounded by its budget (<see cref="DownloadRequestSpec.Budget"/>, or
    /// <see cref="DownloadBudget.Default"/>), so no source can hold an Import indefinitely. When the
    /// servers do not answer, a saved answer for the same area from an earlier query version stands
    /// in (<see cref="SourceResponse.Note"/> says so). Running an Import against a fresh folder records that place.
    /// </summary>
    public sealed class DownloadedSourceData : ISourceData, IDisposable
    {
        public OverpassServer Server { get; set; } = OverpassServer.Automatic;
        public string CacheFolder => _cache.Root;
        public CacheRetention? Retention { get => _downloads.Retention; set => _downloads.Retention = value; }
        private readonly HttpClient _http;
        private readonly ContentAddressedCache _cache;
        private readonly DownloadManager _downloads;
        private readonly Action<string>? _log;

        public DownloadedSourceData(string cacheFolder) : this(cacheFolder, CreateNetwork())
        {
        }

        /// <param name="log">Receives one line per download attempt and per download (server, outcome, duration).</param>
        public DownloadedSourceData(string cacheFolder, Action<string>? log) : this(cacheFolder, CreateNetwork(), log)
        {
        }

        /// <summary>
        /// The real network: asks for gzip or deflate answers and unpacks them, so the large
        /// OpenStreetMap XML answers arrive several times faster; the cache keeps the unpacked answer.
        /// </summary>
        public static HttpMessageHandler CreateNetwork() =>
            new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate };

        /// <param name="network">Sends the HTTP requests the cache cannot answer; tests pass a fake network.</param>
        /// <param name="log">Receives one line per download attempt and per download (server, outcome, duration), or null.</param>
        /// <param name="defaultBudget">The budget of a request without its own; null for <see cref="DownloadBudget.Default"/>.</param>
        public DownloadedSourceData(string cacheFolder, HttpMessageHandler network, Action<string>? log = null, DownloadBudget? defaultBudget = null)
        {
            // A backstop only: every request is bounded more tightly by its download budget.
            _http = new HttpClient(network ?? throw new ArgumentNullException(nameof(network))) { Timeout = TimeSpan.FromMinutes(10) };
            _cache = new ContentAddressedCache(cacheFolder);
            _log = log;
            _downloads = new DownloadManager(_http, _cache, new InMemoryCredentialStore(),
                new ProviderHealthMonitor(SystemClock.Instance), SystemClock.Instance, SystemDelayScheduler.Instance)
            {
                DefaultBudget = defaultBudget ?? DownloadBudget.Default,
                AttemptFinished = log == null ? null : new Action<DownloadAttempt>(a => Log("download " + a.Describe()))
            };
        }

        internal async Task<SourceResponse?> FreshCopy(DownloadRequestSpec request, CancellationToken token)
        {
            var lookup = await _cache.TryGetAsync(request.Identity, token).ConfigureAwait(false);
            if (!lookup.Hit || lookup.Entry is not CacheEntry entry) return null;
            if (RefreshOldAnswers && Changes(request.Identity) && DateTime.UtcNow - File.GetLastWriteTimeUtc(entry.MetadataPath) > RefreshAfter)
                return null;
            return SourceResponse.Content(() => _cache.OpenRead(entry));
        }

        // Dedicated to the single speculative worker. Never refresh, substitute a
        // nearby answer or leave an in-flight transfer behind when the job is stopped.
        internal async Task<SourceResponse> PrepareOne(DownloadRequestSpec request, CancellationToken token)
        {
            var cached = await _cache.TryGetAsync(request.Identity, token).ConfigureAwait(false);
            if (cached.Hit) return SourceResponse.Content(() => _cache.OpenRead(cached.Entry!));
            if (OverpassEndpointPool.OutsideRegion(request, Server))
                return SourceResponse.Failed(null, "Outside regional coverage");
            var selected = OverpassEndpointPool.Select(request, Server);
            var result = await _downloads.AcquireUncached(selected, cached.Corrupted, token, singleAttempt: true).ConfigureAwait(false);
            if (!result.Success || result.CacheEntry == null)
                return SourceResponse.Failed(result.StatusCode, "Preparation unavailable");
            return SourceResponse.Content(() => _cache.OpenRead(result.CacheEntry));
        }

        public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
        {
            OverpassServer server = Server;
            bool outside = OverpassEndpointPool.OutsideRegion(request, server);
            request = OverpassEndpointPool.Select(request, server);
            var timer = Stopwatch.StartNew();
            string name = Name(request);
            CacheLookupResult exact = await _cache.TryGetAsync(request.Identity, token).ConfigureAwait(false);
            CachedRequest? sameArea = null;
            CacheEntry? same = exact.Hit ? exact.Entry : await SameAreaAsync(request, SameAreaCache.SameQuery, token, c => sameArea = c).ConfigureAwait(false);
            if (same != null)
            {
                DateTime saved = sameArea?.SavedUtc ?? File.GetLastWriteTimeUtc(same.MetadataPath);
                string from = "from the cache" + (exact.Hit ? string.Empty : ", same area and query");
                if (!RefreshOldAnswers || !Changes(request.Identity) || DateTime.UtcNow - saved <= RefreshAfter)
                {
                    Log("download " + name + ": " + from + " (" + DownloadAttempt.Megabytes(same.ContentLength) + ", " + DownloadAttempt.Seconds(timer.Elapsed) + ")");
                    return SourceResponse.Content(() => _cache.OpenRead(same));
                }
                if (outside)
                {
                    string note = "using a download saved " + saved.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        + " because the selected regional server does not cover this place. Choose a global server to refresh it.";
                    Log("download " + name + ": " + note);
                    return SourceResponse.StandIn(() => _cache.OpenRead(same), note);
                }
                return await RefreshAsync(request, name, same, saved, timer, token).ConfigureAwait(false);
            }

            // Ticket 180: the roads of a smaller area from an earlier download of a larger one around it
            // (a suggested scale downloads the 1:1 area; the Import at that scale asks for less), unless it is old.
            CachedRequest? larger = null;
            CacheEntry? containing = await LargerAreaAsync(request, token, c => larger = c).ConfigureAwait(false);
            if (containing != null && larger != null && (!RefreshOldAnswers || !Changes(request.Identity) || DateTime.UtcNow - larger.SavedUtc <= RefreshAfter))
            {
                Log("download " + name + ": from the cache, inside a larger area downloaded " + larger.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    + " (" + DownloadAttempt.Megabytes(containing.ContentLength) + ", " + DownloadAttempt.Seconds(timer.Elapsed) + ")");
                return SourceResponse.Content(() => _cache.OpenRead(containing));
            }

            if (outside)
                return SourceResponse.Failed(null, "Outside regional coverage. Choose a global Overpass server in Options.");
            AcquisitionResult result = await _downloads.AcquireAsync(request, token).ConfigureAwait(false);
            if (result.Success && result.CacheEntry != null)
            {
                CacheEntry entry = result.CacheEntry;
                Log("download " + name + ": " + (result.FromCache ? "from the cache" : "downloaded after " + result.TransportAttempts.ToString(CultureInfo.InvariantCulture) + " attempt(s)")
                    + " (" + DownloadAttempt.Megabytes(entry.ContentLength) + ", " + DownloadAttempt.Seconds(timer.Elapsed) + ")");
                return SourceResponse.Content(() => _cache.OpenRead(entry));
            }
            string failure = result.Failure?.Diagnostic ?? "download failed";

            // The servers did not answer: an earlier download of the same area, of any query version, stands in.
            CachedRequest? older = null;
            CacheEntry? standIn = await SameAreaAsync(request, SameAreaCache.AnyVersion, token, c => older = c).ConfigureAwait(false);
            if (standIn != null && older != null)
            {
                string note = "an earlier download of the same area (query " + SameAreaCache.QueryVersion(older.Canonical) + ", saved "
                    + older.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ") because the servers did not answer: " + failure;
                Log("download " + name + ": failed after " + DownloadAttempt.Seconds(timer.Elapsed) + "; using " + note);
                return SourceResponse.StandIn(() => _cache.OpenRead(standIn), note);
            }
            Log("download " + name + ": failed after " + DownloadAttempt.Seconds(timer.Elapsed) + ": " + failure);
            return SourceResponse.Failed(result.StatusCode, failure);
        }

        /// <summary>How old a cached answer from a service whose data changes may be before it is downloaded again.</summary>
        public static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(30);

        /// <summary>False keeps every cached answer however old (adding to a test recording must not replace what it holds).</summary>
        public bool RefreshOldAnswers { get; set; } = true;

        /// <summary>
        /// True for services whose answers change as people edit the map: OpenStreetMap (Overpass) and
        /// the OpenFreeMap tiles made from it. Elevation and land-cover rasters (3DEP, Copernicus,
        /// WorldCover 2021), the frozen USGS MRDS records and place search results are kept however old.
        /// </summary>
        public static bool Changes(ProviderRequestIdentity identity)
        {
            string provider = identity.Provider.ProviderId.Value;
            return provider.StartsWith("openstreetmap", StringComparison.Ordinal) || provider == "openfreemap";
        }

        // Requests whose refresh failed in this Import: their old answer is used without asking again.
        private readonly ConcurrentDictionary<string, string> _refreshFailed = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // A cached answer more than RefreshAfter old: download it again within the request's budget;
        // when that fails, the old answer stands in, saying when it was saved.
        private async Task<SourceResponse> RefreshAsync(DownloadRequestSpec request, string name, CacheEntry old, DateTime saved, Stopwatch timer, CancellationToken token)
        {
            string savedText = saved.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            if (!_refreshFailed.TryGetValue(request.Identity.RequestKey, out string? failure))
            {
                AcquisitionResult result = await _downloads.RefreshAsync(request, token).ConfigureAwait(false);
                if (result.Success && result.CacheEntry != null)
                {
                    CacheEntry entry = result.CacheEntry;
                    Log("download " + name + ": the cached copy (saved " + savedText + ") was more than " + RefreshAfter.TotalDays.ToString("0", CultureInfo.InvariantCulture)
                        + " days old; downloaded again after " + result.TransportAttempts.ToString(CultureInfo.InvariantCulture) + " attempt(s) ("
                        + DownloadAttempt.Megabytes(entry.ContentLength) + ", " + DownloadAttempt.Seconds(timer.Elapsed) + ")");
                    return SourceResponse.Content(() => _cache.OpenRead(entry));
                }
                failure = result.Failure?.Diagnostic ?? "download failed";
                _refreshFailed[request.Identity.RequestKey] = failure;
            }
            string note = "a download saved " + savedText + ", more than " + RefreshAfter.TotalDays.ToString("0", CultureInfo.InvariantCulture)
                + " days old, because the servers did not answer: " + failure;
            Log("download " + name + ": downloading again failed after " + DownloadAttempt.Seconds(timer.Elapsed) + "; using " + note);
            return SourceResponse.StandIn(() => _cache.OpenRead(old), note);
        }

        private async Task<CacheEntry?> SameAreaAsync(DownloadRequestSpec request, Func<IEnumerable<CachedRequest>, string, IEnumerable<CachedRequest>> match,
            CancellationToken token, Action<CachedRequest>? found = null)
        {
            if (request.Identity.StableResourceIdentity.IndexOf("bbox", StringComparison.Ordinal) < 0) return null;
            foreach (CachedRequest candidate in match(_cache.ListRequests(), request.Identity.CanonicalMetadata))
            {
                if (candidate.RequestKey == request.Identity.RequestKey) continue; // the exact request: the download manager reads it
                CacheLookupResult lookup = await _cache.TryGetByKeyAsync(candidate.RequestKey, token).ConfigureAwait(false);
                if (lookup.Hit && lookup.Entry != null) { found?.Invoke(candidate); return lookup.Entry; }
            }
            return null;
        }

        private async Task<CacheEntry?> LargerAreaAsync(DownloadRequestSpec request, CancellationToken token, Action<CachedRequest> found)
        {
            if (!request.Identity.StableResourceIdentity.StartsWith("overpass-bbox/", StringComparison.Ordinal)) return null;
            foreach (CachedRequest candidate in SameAreaCache.Containing(_cache.ListRequests(), request.Identity.CanonicalMetadata))
            {
                if (candidate.RequestKey == request.Identity.RequestKey) continue;
                CacheLookupResult lookup = await _cache.TryGetByKeyAsync(candidate.RequestKey, token).ConfigureAwait(false);
                if (lookup.Hit && lookup.Entry != null) { found(candidate); return lookup.Entry; }
            }
            return null;
        }

        private static string Name(DownloadRequestSpec request)
        {
            string resource = request.Identity.StableResourceIdentity;
            return request.Identity.Provider.ProviderId.Value + "/" + request.Identity.Provider.DatasetId.Value + " " + (resource.Length > 60 ? resource.Substring(0, 60) + "..." : resource);
        }

        private void Log(string line)
        {
            try { _log?.Invoke(line); } catch (Exception) { /* a failing log never fails a download */ }
        }

        public void Dispose()
        {
            _downloads.Dispose();
            _http.Dispose();
        }
    }
    /// <summary>
    /// Replays a recorded cache folder without touching the network. A request that was not recorded
    /// fails like a download with no answer.
    /// </summary>
    public sealed class RecordedSourceData : ISourceData
    {
        private readonly ContentAddressedCache _cache;
        private readonly bool _allowSameArea;

        public RecordedSourceData(string recordingFolder, bool allowSameArea = false)
        {
            if (!Directory.Exists(recordingFolder)) throw new DirectoryNotFoundException("No recording at " + recordingFolder);
            _cache = new ContentAddressedCache(recordingFolder) { TrackUsage = false };
            _allowSameArea = allowSameArea;
        }

        public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
        {
            CacheLookupResult lookup = await _cache.TryGetAsync(request.Identity, token).ConfigureAwait(false);
            if (!lookup.Hit && _allowSameArea && request.Identity.StableResourceIdentity.StartsWith("overpass-bbox/", StringComparison.Ordinal))
            {
                var requests = _cache.ListRequests();
                string metadata = request.Identity.CanonicalMetadata;
                foreach (CachedRequest candidate in SameAreaCache.SameQuery(requests, metadata))
                {
                    lookup = await _cache.TryGetByKeyAsync(candidate.RequestKey, token).ConfigureAwait(false);
                    if (lookup.Hit && lookup.Entry is CacheEntry alternate)
                        return SourceResponse.Content(() => _cache.OpenRead(alternate));
                }
                foreach (CachedRequest candidate in SameAreaCache.AnyVersion(requests, metadata))
                {
                    lookup = await _cache.TryGetByKeyAsync(candidate.RequestKey, token).ConfigureAwait(false);
                    if (lookup.Hit && lookup.Entry is CacheEntry alternate)
                        return SourceResponse.StandIn(() => _cache.OpenRead(alternate), "a cached answer for the same area");
                }
            }
            if (!lookup.Hit || lookup.Entry == null)
                return SourceResponse.Failed(null, "not in the recording: " + request.Identity.StableResourceIdentity);
            CacheEntry entry = lookup.Entry;
            return SourceResponse.Content(() => _cache.OpenRead(entry));
        }
    }
}
