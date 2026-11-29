using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>Where the roads of an Import came from.</summary>
    public enum RoadSource
    {
        /// <summary>OpenStreetMap through the Overpass servers: every tag, lanes included.</summary>
        OpenStreetMap,

        /// <summary>
        /// The OpenFreeMap vector tiles (OpenMapTiles schema) of OpenStreetMap: road class, one-way,
        /// bridge/tunnel and layer, names; no lane counts. Used when Overpass does not answer.
        /// </summary>
        MapTiles
    }

    /// <summary>The road data the Roads Layer plans from, or why there is none.</summary>
    internal sealed class AcquiredRoads
    {
        private AcquiredRoads(TransportDataset? dataset, RoadSource source, string note, string failure, string overpassFailure)
        {
            Dataset = dataset; Source = source; Note = note; Failure = failure; OverpassFailure = overpassFailure;
        }

        public TransportDataset? Dataset { get; }
        public RoadSource Source { get; }

        /// <summary>
        /// The railways read from the map tiles (a reader of their own, so tracks never make road
        /// junctions), for the Rail Layer; null for OpenStreetMap, whose <see cref="Dataset"/> carries them.
        /// </summary>
        public TransportDataset? TileRailways { get; internal set; }

        /// <summary>The Roads Layer note naming the source; empty when no source answered.</summary>
        public string Note { get; }

        /// <summary>Why there are no roads, when <see cref="Dataset"/> is null.</summary>
        public string Failure { get; }

        /// <summary>Why the OpenStreetMap download failed, when it was tried and failed; empty otherwise.</summary>
        public string OverpassFailure { get; }

        public static AcquiredRoads From(TransportDataset dataset, RoadSource source, string note, string overpassFailure = "") => new AcquiredRoads(dataset, source, note, string.Empty, overpassFailure ?? string.Empty);
        public static AcquiredRoads None(string failure, string overpassFailure = "") => new AcquiredRoads(null, RoadSource.OpenStreetMap, string.Empty, failure, overpassFailure ?? string.Empty);
    }

    /// <summary>
    /// The order of road sources: OpenStreetMap (Overpass) first, as it is the richer source, within
    /// a total budget (<see cref="ImportRequest.RoadDownloadBudget"/>) over every server and retry,
    /// a busy server asked again after a growing pause (<see cref="ImportRequest.RoadRetryPause"/>,
    /// <see cref="DownloadBudget.ForBusyServers"/>); then the map tiles. Roads from tiles are reported approximated. The
    /// progress text names the server being asked and the seconds left. A cancel ends any wait at
    /// once. <see cref="ImportRequest.ForceRoadSource"/> picks one source with no fallback.
    /// </summary>
    internal static class RoadSources
    {
        /// <summary>The start of the Roads Layer note when the roads came from tiles because Overpass failed.</summary>
        public const string TilesFallbackNote = "Roads from map tiles: the detailed road source was unavailable";

        public const string OpenStreetMapNote = "Roads from OpenStreetMap (Overpass)";

        /// <summary>The reason added to every road entry when the roads came from tiles.</summary>
        public const string TilesReason = "from map tiles: lane counts and some bridge and tunnel details are approximate";

        /// <summary>The reason added to every path entry when the paths came from tiles.</summary>
        public const string TilesPathReason = "from map tiles: sidewalk, crossing and cycle-route tags are not in the tiles, and shapes are simplified";

        /// <summary>The reason added to every track entry when the tracks came from tiles.</summary>
        public const string TilesRailReason = "from map tiles: only the railway kind, service, bridge or tunnel and layer are in the tiles, and shapes are simplified";

        /// <summary>Downloads and reads the OpenStreetMap roads within a budget, telling each try to the watcher; throws <see cref="RoadsLayer.RoadDownloadException"/> when the download fails.</summary>
        public delegate Task<RoadsLayer.OsmDownload> Overpass(DownloadBudget budget, Action<DownloadAttempt> watch, CancellationToken token);

        public static async Task<AcquiredRoads> AcquireAsync(ImportRequest request, MapCoordinateContext context, ISourceData source,
            Overpass overpass, IProgress<string>? progress, CancellationToken token)
        {
            if (request.ForceRoadSource == RoadSource.MapTiles)
                return await FromTiles(request, context, source, null, progress, token).ConfigureAwait(false);

            var clock = Stopwatch.StartNew();
            (RoadsLayer.OsmDownload? download, string failure) = await TryOverpass(overpass, request.RoadDownloadBudget, request.RoadRetryPause, clock, progress, token).ConfigureAwait(false);
            if (download != null)
                return AcquiredRoads.From(download.Dataset, RoadSource.OpenStreetMap, download.StandIn.Length == 0 ? OpenStreetMapNote : OpenStreetMapNote + ", from " + download.StandIn);
            if (request.ForceRoadSource == RoadSource.OpenStreetMap) return AcquiredRoads.None(failure + ", so no roads were built", failure);

            progress?.Report("Roads: OpenStreetMap roads are unavailable; reading the roads from the map tiles");
            return await FromTiles(request, context, source, failure, progress, token).ConfigureAwait(false);
        }
        /// <summary>
        /// The Roads report for roads from tiles: every road built as planned becomes approximated,
        /// and every approximated road says it came from tiles. Summary entries are left alone.
        /// </summary>
        public static void MarkFromTiles(List<ReportEntry> report, int from, string prefix = "road ", string reason = TilesReason)
        {
            for (int i = from; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (!e.Feature.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (e.Outcome == Outcome.Built) report[i] = new ReportEntry(Outcome.Approximated, e.Feature, reason, e.Count);
                else if (e.Outcome == Outcome.Approximated) report[i] = new ReportEntry(Outcome.Approximated, e.Feature, e.Reason + "; " + reason, e.Count);
            }
        }

        private static async Task<(RoadsLayer.OsmDownload? Download, string Failure)> TryOverpass(Overpass overpass, TimeSpan total, TimeSpan firstBackoff, Stopwatch clock,
            IProgress<string>? progress, CancellationToken token)
        {
            string within = "no OpenStreetMap road server answered within " + DownloadAttempt.Seconds(total);
            DownloadBudget budget = DownloadBudget.ForBusyServers(total, firstBackoff);
            DownloadAttempt? latest = null;
            using (var guard = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                // However the source behaves, the download ends within its budget for an answer plus the time to receive it.
                guard.CancelAfter(budget.Answer + budget.Body + TimeSpan.FromSeconds(5));
                Task<RoadsLayer.OsmDownload> task;
                try { task = overpass(budget, a => latest = a, guard.Token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { return (null, "the OpenStreetMap road data could not be read: " + ex.Message); }
                while (!task.IsCompleted)
                {
                    Show(latest, total, clock, progress);
                    try { await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(1), guard.Token)).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    token.ThrowIfCancellationRequested();
                    if (guard.IsCancellationRequested && !task.IsCompleted)
                    {
                        _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                        return (null, within);
                    }
                }
                try
                {
                    return (await task.ConfigureAwait(false), string.Empty);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) { return (null, within); }
                catch (RoadsLayer.RoadDownloadException ex) { return (null, ex.Message); }
                catch (Exception ex) { return (null, "the OpenStreetMap road data could not be read: " + ex.Message); }
            }
        }

        // The progress text while the road servers are asked: which server, and how long the budget lasts.
        private static void Show(DownloadAttempt? a, TimeSpan total, Stopwatch clock, IProgress<string>? progress)
        {
            if (progress == null || a == null) return;
            int left = Math.Max(0, (int)Math.Ceiling((total - clock.Elapsed).TotalSeconds));
            string seconds = left.ToString(CultureInfo.InvariantCulture) + " s left of " + DownloadAttempt.Seconds(total);
            switch (a.Stage)
            {
                case DownloadAttemptStage.Receiving:
                    progress.Report("Roads: receiving OpenStreetMap roads from " + a.Server + " (" + DownloadAttempt.Megabytes(a.Bytes) + ")");
                    break;
                case DownloadAttemptStage.Pausing:
                    progress.Report("Roads: the OpenStreetMap road servers are busy; asking " + a.Server + " again in " + a.Outcome + ", " + seconds);
                    break;
                case DownloadAttemptStage.Failed:
                    progress.Report("Roads: " + a.Server + " failed (" + a.Outcome + "); trying the next road server, " + seconds);
                    break;
                default:
                    progress.Report("Roads: asking the OpenStreetMap road server " + a.Server + " (try " + a.Number.ToString(CultureInfo.InvariantCulture) + "), " + seconds);
                    break;
            }
        }
        private static async Task<AcquiredRoads> FromTiles(ImportRequest request, MapCoordinateContext context, ISourceData source, string? overpassFailure,
            IProgress<string>? progress, CancellationToken token)
        {
            WaterLayer.VectorTileSet tiles;
            try
            {
                tiles = await WaterLayer.DownloadTiles(context, source, progress, "Roads", "road", token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                string tilesFailure = "the map tile download failed (" + ex.Message + ")";
                return AcquiredRoads.None(overpassFailure == null
                    ? tilesFailure + ", so no roads were built"
                    : overpassFailure + ", and " + tilesFailure + ", so no roads were built", overpassFailure ?? string.Empty);
            }

            progress?.Report("Roads: reading the roads from the map tiles");
            var reader = new VectorTileRoads(tiles.Zoom, request.Centre.LatitudeDegrees);
            for (int k = 0; k < tiles.Count; k++)
            {
                token.ThrowIfCancellationRequested();
                reader.AddTile(tiles.X(k), tiles.Y(k), tiles.Bytes(k));
            }
            TransportDataset dataset = reader.ToDataset();
            token.ThrowIfCancellationRequested();
            // The railways from the same tiles (ticket #86).
            var rails = new VectorTileRoads(tiles.Zoom, request.Centre.LatitudeDegrees, rail: true);
            for (int k = 0; k < tiles.Count; k++) rails.AddTile(tiles.X(k), tiles.Y(k), tiles.Bytes(k));
            TransportDataset railways = rails.ToDataset();
            token.ThrowIfCancellationRequested();

            string note = (overpassFailure == null
                    ? "Roads from map tiles (chosen for this Import instead of the detailed road source)"
                    : TilesFallbackNote + " (" + overpassFailure + ")")
                + ": the roads come from OpenFreeMap vector tiles of OpenStreetMap, which carry no lane counts and only a bridge or tunnel flag and layer, so every road is reported approximated";
            if (tiles.Zoom < 14)
                note += "; at this map size the tiles (zoom " + tiles.Zoom.ToString(CultureInfo.InvariantCulture) + ") leave out smaller roads";
            AcquiredRoads acquired = AcquiredRoads.From(dataset, RoadSource.MapTiles, note, overpassFailure ?? string.Empty);
            acquired.TileRailways = railways;
            return acquired;
        }
    }
}
