using System;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Paths Layer step of an Import (ticket #54): hands the planned walking and cycling paths
    /// to the game after the roads, through the roads' own submission system. Path ends on a road
    /// share the road's node; a path end on a road between its ends splits the built road there.
    /// The log lists the path prefabs found and each batch's joins, so one run shows whether paths
    /// build and join the roads.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private RoadSubmissionSystem? _paths;
        private bool _pathsStarted;

        private bool ApplyPaths(PathsPlan plan)
        {
            try
            {
                bool done = StepPaths(plan);
                if (done) _paths?.RestorePlacementErrors();
                return done;
            }
            catch
            {
                _paths?.Abandon("the Paths Layer failed while being applied");
                throw;
            }
        }

        private bool StepPaths(PathsPlan plan)
        {
            RoadsPlan network = plan.Network;
            if (network.Submissions.Count == 0) return PathsDone();
            if (ImportExperiments.PathsPermanent) return StepPermanentNetwork(network, Layer.Paths, "paths") && PathsDone();
            _paths ??= World.GetOrCreateSystemManaged<RoadSubmissionSystem>();
            if (_paths.IsBusy && !_pathsStarted) return false; // the roads are still finishing

            if (!_pathsStarted)
            {
                bool patch = RoadCullPatch.IsActive();
                bool watched = ImportLog.TryReadCullList(World, out int length, out int capacity, out string error);
                RoadCatalogue? catalogue = _request?.RoadCatalogue;
                string found = catalogue == null ? "none (no catalogue)" : string.Join(", ", catalogue.Paths.Select(t => t.PrefabId + " ("
                    + t.WidthMeters.ToString("0.#", CultureInfo.InvariantCulture) + " m, walk " + Count(t.PedestrianLanes) + ", bike " + Count(t.BikeForwardLanes) + "/" + Count(t.BikeBackwardLanes)
                    + (t.BuildsOnGround ? string.Empty : ", elevated only") + ")"));
                string byPrefab = string.Join(", ", network.Submissions.GroupBy(s => s.PrefabId).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Count() + " " + g.Key));
                ImportLog.Write("paths start: " + network.Submissions.Count + " pieces (" + byPrefab + "), " + plan.Attachments.Count + " joins on a road between its ends; path bridges "
                    + network.BridgesPlanned + " planned / " + network.BridgesSkipped + " left out (" + network.Submissions.Count(s => s.Level > 0) + " raised pieces), path tunnels "
                    + network.TunnelsPlanned + " planned / " + network.TunnelsSkipped + " left out (" + network.Submissions.Count(s => s.Level < 0) + " lowered pieces); path prefabs found: " + found
                    + "; road-cull patch " + (patch ? "active" : "NOT active (" + RoadCullPatch.Status + ")") + "; cull list " + (watched ? length + "/" + capacity : "unreadable (" + error + ")"));
                if (!patch && !watched)
                {
                    _report = _report!.WithLayerNotApplied(Layer.Paths, "WorldEngine's road-cull patch is not active (" + RoadCullPatch.Status
                        + ") and the game's road-cull list cannot be watched (" + error + "); building paths without either can crash the game");
                    return PathsDone();
                }
                try
                {
                    _paths.Begin(network, patch, "paths", plan.Attachments, diagnosticTables: _diagnosticTables);
                    _pathsStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine paths apply failed: " + ex);
                    _report = _report!.WithLayerNotApplied(Layer.Paths, ex.Message);
                    return PathsDone();
                }
            }

            ShowProgress(_paths.Progress);
            ShowStepShare(_paths.Share);
            if (_paths.IsBusy) return false;
            _report = _report!.WithRoadsRefused(network, _paths.Refusals, _paths.Forced, Layer.Paths);
            ImportLog.Write("paths: " + RoadsReport.NotBuilt(_paths.Refusals).Count + " planned pieces not built at all, " + _paths.Forced.Count + " parts forced, "
                + RoadsReport.OpenEnds(network, _paths.Refusals) + " path ends left open by refusals; refusals by reason: "
                + string.Join("; ", _paths.Refusals.GroupBy(r => r.Reason).OrderByDescending(g => g.Count()).Take(8).Select(g => g.Count() + " " + g.Key)));
            return PathsDone();
        }

        private bool StopPaths()
        {
            if (!_pathsStarted || _paths == null) return false;
            _paths.RequestStop();
            return true;
        }

        private bool PathsDone()
        {
            _pathsStarted = false;
            return true;
        }

        private static string Count(int? n) => n.HasValue ? n.Value.ToString(CultureInfo.InvariantCulture) : "?";
    }
}
