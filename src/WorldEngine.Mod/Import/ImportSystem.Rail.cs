using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Rail Layer step of an Import: hands the planned tracks to the game after the roads,
    /// through the same once-per-piece hand-over (RoadSubmissionSystem). Tram tracks on streets
    /// went with the roads already (RoadSubmission.TramTracks).
    /// </summary>
    public sealed partial class ImportSystem
    {
        private int _railWait;
        private bool _railStarted;

        /// <summary>Advances the Rail Layer by one frame; true when it is done. Placement errors switched off for it are back on at the end.</summary>
        private bool ApplyRail(RailPlan plan)
        {
            try
            {
                bool done = StepRail(plan);
                if (done) _roads?.RestorePlacementErrors();
                return done;
            }
            catch
            {
                _roads?.Abandon("the Rail Layer failed while being applied");
                throw;
            }
        }

        private bool StepRail(RailPlan plan)
        {
            RoadsPlan tracks = plan.Tracks;
            if (tracks.Submissions.Count == 0)
            {
                ImportLog.Write("rail: no track pieces planned; " + plan.StreetTramPieces + " road pieces carried tram tracks");
                return RailDone();
            }
            if (ImportExperiments.RailPermanent) return StepPermanentNetwork(tracks, Layer.Rail, "rail") && RailDone();
            _roads ??= World.GetOrCreateSystemManaged<RoadSubmissionSystem>();

            if (!_railStarted)
            {
                if (_roads.IsBusy || _railWait++ < FramesAfterTerrain) return false;
                // The track types the game has and the ones the plan uses, found or not: the log says which.
                var inspector = new RoadPrefabCapabilityInspector(World);
                var catalogue = _request?.RoadCatalogue;
                ImportLog.Write("rail: track types in the game: " + (catalogue == null ? "unknown" : string.Join(", ", catalogue.Tracks.Select(t =>
                    t.PrefabId + " (" + t.Kind.ToString().ToLowerInvariant() + ", " + (t.Tracks?.ToString() ?? "?") + (t.OneWay ? " one-way" : string.Empty) + (t.UpgradeOnly ? ", upgrade only" : string.Empty) + (t.BuildsOnGround ? string.Empty : ", elevated only") + ")"))));
                ImportLog.Write("rail: track types used: " + string.Join(", ", tracks.Submissions.GroupBy(s => s.PrefabId).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Key + " x" + g.Count() + (inspector.TryResolveTrackPrefab(g.Key, out _) ? string.Empty : " NOT FOUND"))));
                bool patch = RoadCullPatch.IsActive();
                bool watched = ImportLog.TryReadCullList(World, out int length, out int capacity, out string error);
                ImportLog.Write("rail start: " + tracks.Submissions.Count + " track pieces, " + plan.StreetTramPieces + " road pieces with tram tracks; road-cull patch "
                    + (patch ? "active" : "NOT active (" + RoadCullPatch.Status + ")") + "; cull list " + (watched ? length + "/" + capacity : "unreadable (" + error + ")"));
                if (!patch && !watched)
                {
                    _report = _report!.WithLayerNotApplied(Layer.Rail, "WorldEngine's road-cull patch is not active (" + RoadCullPatch.Status
                        + ") and the game's road-cull list cannot be watched (" + error + "); building tracks without either can crash the game");
                    return RailDone();
                }
                try
                {
                    _roads.Begin(tracks, patch, "rail", diagnosticTables: _diagnosticTables);
                    _railStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine rail apply failed: " + ex);
                    _report = _report!.WithLayerNotApplied(Layer.Rail, ex.Message);
                    return RailDone();
                }
            }

            ShowProgress(PanelTexts.RailProgress(_roads.Progress));
            ShowStepShare(_roads.Share);
            if (_roads.IsBusy) return false;
            _report = _report!.WithRoadsRefused(tracks, _roads.Refusals, _roads.Forced, Layer.Rail);
            ImportLog.Write("rail: " + RoadsReport.NotBuilt(_roads.Refusals).Count + " planned track pieces not built at all, " + _roads.Forced.Count + " parts forced, "
                + RoadsReport.OpenEnds(tracks, _roads.Refusals) + " track ends left open by refusals; bridges: " + tracks.BridgesPlanned + " planned, " + tracks.BridgesSkipped
                + " left out by the plan; tunnels: " + tracks.TunnelsPlanned + " planned, " + tracks.TunnelsSkipped + " left out by the plan; refusals: "
                + string.Join("; ", _roads.Refusals.GroupBy(r => r.Reason, StringComparer.Ordinal).OrderByDescending(g => g.Count()).Take(5).Select(g => g.Count() + " " + g.Key)));
            return RailDone();
        }

        /// <summary>On Cancel: tracks being handed over stop at the next batch boundary (true); tracks not yet begun are dropped (false).</summary>
        private bool StopRail()
        {
            if (!_railStarted || _roads == null) return false;
            _roads.RequestStop();
            return true;
        }

        private bool RailDone()
        {
            _railWait = 0;
            _railStarted = false;
            return true;
        }
    }
}
