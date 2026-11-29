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
            private readonly Stopwatch _download = new Stopwatch();
            private readonly Dictionary<Layer, TimeSpan> _planning = new Dictionary<Layer, TimeSpan>();
            private int _active;

            internal Recorder(ISourceData source) { _source = source; }

            public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                lock (_download) if (_active++ == 0) _download.Start();
                try { return await _source.FetchAsync(request, token).ConfigureAwait(false); }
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
