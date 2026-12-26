using System;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// Commands another mod can send: a new map with a tile's own Layers, and downloading the next
    /// tile's data while this one is built.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private RegionTile? _menuTile;
        private RegionTile? _pendingTile;
        private CancellationTokenSource? _preparationStop;
        private Task? _preparation;

        private void NewRegionMap(string json)
        {
            var tile = RegionTile.Parse(json);
            if (tile != null && tile.Matches(_panel)) RequestNewMap(tile);
            else Mod.Log.Warn(tile == null ? "A tile request could not be read."
                : "A tile request was refused: it is not for the place and scale in the panel.");
        }

        private void PrefetchRegionTile(string json)
        {
            if (string.IsNullOrEmpty(json)) { StopPreparation(); return; }
            if (!_editorMap || _step == Step.Idle || _request == null || _cancel?.IsCancellationRequested != false ||
                _preparationStop != null || _pendingTile != null) return;
            var tile = RegionTile.Parse(json);
            if (tile != null && !tile.Matches(_panel)) _pendingTile = tile;
        }

        // Only run alongside application, after the current plan has finished its
        // downloads. Even a canceled worker must unwind before another can start.
        private void StartPendingPreparation()
        {
            if (_pendingTile == null || _preparation?.IsCompleted == false || _cancel!.IsCancellationRequested) return;
            var request = _pendingTile.Request(_request!.MapSizeMetres);
            _pendingTile = null;
            _preparationStop = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            _preparation = PrepareRegion(request, _preparationStop.Token);
        }

        private async Task PrepareRegion(ImportRequest request, CancellationToken token)
        {
            try
            {
                int ready = await WithDownloads(source => RegionPreparation.WarmAsync(request, source, token), token)
                    .ConfigureAwait(false);
                if (!token.IsCancellationRequested) ImportLog.Write("Next region tile: " + ready + " requests ready");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) ImportLog.Write("Next region tile preparation stopped: " + ex.GetType().Name);
            }
        }

        private void StopPreparation()
        {
            _pendingTile = null;
            _preparationStop?.Cancel();
            _preparationStop?.Dispose();
            _preparationStop = null;
        }
    }
}
