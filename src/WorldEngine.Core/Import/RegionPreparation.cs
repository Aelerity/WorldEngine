using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.National;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.USGS;

namespace WorldEngine.Core.Import
{
    /// <summary>Warm exact raw requests only. No parsing of map features, plans or game objects.
    /// The next Import still performs its usual freshness, coverage and integrity checks.</summary>
    public sealed class RegionPreparation : ISourceData
    {
        internal const int Limit = 96;
        private readonly DownloadedSourceData _source;
        private int _remaining = Limit;
        private int _ready;

        private RegionPreparation(DownloadedSourceData source) { _source = source; }

        public static async Task<int> WarmAsync(ImportRequest request, DownloadedSourceData source, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var worker = new RegionPreparation(source);
            await worker.Download(request, deadline.Token).ConfigureAwait(false);
            return worker._ready;
        }

        public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_remaining == 0) return SourceResponse.Failed(null, "Preparation limit reached");
            _remaining--;
            var response = await _source.PrepareOne(request, token).ConfigureAwait(false);
            if (response.Succeeded) _ready++;
            return response;
        }

        private async Task Download(ImportRequest request, CancellationToken token)
        {
            var context = MapCoordinateContext.CreateSquare(request.Centre, request.RealWorldWidthMetres, 0d, request.Scale);
            if (request.Includes(Layer.Roads) || request.Includes(Layer.Rail))
            {
                var plan = RoadsLayer.DownloadPlan(context);
                foreach (var slice in plan.Slices)
                    if (!(await FetchAsync(slice.Request, token).ConfigureAwait(false)).Succeeded) break;
            }

            // A short terrain/water run often ends before one elevation export can
            // finish. Prefer small independent vector tiles, which remain useful even
            // if the next transfer is canceled on map unload.
            if (request.Includes(Layer.Water)) await Water(context, token).ConfigureAwait(false);
            if (_remaining == 0) return;

            // Only prepare 3DEP when it is the first terrain source. The catalog can
            // exclude places inside the provider's nominal geographic bounds.
            if (request.Includes(Layer.Terrain))
            {
                var usgs = new Usgs3DepTerrainProvider();
                if (usgs.Descriptor.Coverage.Covers(context.AreaOfInterest) &&
                    !NationalTerrain.ForArea(context.AreaOfInterest, includePreviews: false).Any())
                {
                    var plan = usgs.PlanHighFidelity(context);
                    var response = await FetchAsync(plan.CatalogRequest, token).ConfigureAwait(false);
                    if (response.Succeeded)
                    {
                        using var stream = response.OpenRead();
                        var catalog = Usgs3DepTerrainProvider.ParseCatalog(stream);
                        if (catalog.DatasetIds.Count + catalog.Sources.Count + catalog.VerticalDatums.Count > 0)
                            foreach (var tile in plan.ElevationTiles)
                                if (!(await FetchAsync(tile.Request, token).ConfigureAwait(false)).Succeeded) break;
                    }
                }
            }
        }

        private async Task Water(MapCoordinateContext context, CancellationToken token)
        {
            if (_remaining == 0) return;
            var template = await WaterLayer.TileTemplate(this, token).ConfigureAwait(false);
            var range = WaterLayer.PlanTiles(context);
            for (int i = 0; i < range.Count && _remaining > 0; i++)
            {
                var tile = await FetchAsync(WaterLayer.TileRequest(range, i, template), token).ConfigureAwait(false);
                if (!tile.Succeeded && tile.StatusCode != System.Net.HttpStatusCode.NotFound) break;
            }
        }
    }
}
