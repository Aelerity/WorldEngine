using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Import
{
    /// <summary>Elapsed time spent planning Layers, and wall time with a source fetch in flight.</summary>
    public sealed class ImportPlanningTiming
    {
        internal ImportPlanningTiming(TimeSpan download, IReadOnlyDictionary<Layer, TimeSpan> planning)
        {
            Download = download;
            Planning = planning;
        }

        public TimeSpan Download { get; }
        public IReadOnlyDictionary<Layer, TimeSpan> Planning { get; }

        internal sealed class Recorder : ISourceData
        {
            private readonly ISourceData _source;
            internal ISourceData Source => _source;
            private readonly Stopwatch _download = new Stopwatch();
            private readonly Dictionary<Layer, TimeSpan> _planning = new Dictionary<Layer, TimeSpan>();
            private int _active;
            // Water, land cover, parks and the road fallback reread the same tiles.
            // Keep only openers within one live plan, never streams or tile bytes.
            private readonly Dictionary<string, SourceResponse> _tiles = new Dictionary<string, SourceResponse>();

            internal Recorder(ISourceData source) { _source = source; }

            public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                bool tile = _source is DownloadedSourceData && request.Identity.Provider.ProviderId.Value == "openfreemap"
                    && request.Identity.StableResourceIdentity.StartsWith("planet/", StringComparison.Ordinal);
                string key = request.Identity.RequestKey;
                lock (_download)
                {
                    if (tile && _tiles.TryGetValue(key, out var known)) return known;
                    if (_active++ == 0) _download.Start();
                }
                try
                {
                    var response = await _source.FetchAsync(request, token).ConfigureAwait(false);
                    // A definitive 404 is an empty tile. A transient failure must be retried.
                    if (tile && !response.IsStandIn && (response.Succeeded || response.StatusCode == System.Net.HttpStatusCode.NotFound))
                        lock (_download) _tiles[key] = response;
                    return response;
                }
                finally { lock (_download) if (--_active == 0) _download.Stop(); }
            }

            internal void Planned(Layer layer, TimeSpan time)
            {
                lock (_download) _planning[layer] = (_planning.TryGetValue(layer, out TimeSpan earlier) ? earlier : TimeSpan.Zero) + time;
            }

            internal ImportPlanningTiming Snapshot()
            {
                lock (_download) return new ImportPlanningTiming(_download.Elapsed,
                    new System.Collections.ObjectModel.ReadOnlyDictionary<Layer, TimeSpan>(new Dictionary<Layer, TimeSpan>(_planning)));
            }
        }
    }
}
