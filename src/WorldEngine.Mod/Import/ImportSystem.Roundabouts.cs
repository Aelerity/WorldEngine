using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Roundabouts Layer step of an Import: once every road pass and the junction controls are
    /// done, places the game's roundabouts on the planned junctions (the same node-object pass as cul-de-sacs).
    /// </summary>
    public sealed partial class ImportSystem
    {
        private NodeObjectSystem? _roundabouts;
        private bool _roundaboutsStarted;
        private int _roundaboutWait;

        /// <summary>Advances the Roundabouts Layer by one frame; true when it is done.</summary>
        private bool ApplyRoundabouts(RoundaboutsPlan plan)
        {
            _roundabouts ??= World.GetOrCreateSystemManaged<NodeObjectSystem>();
            if (!_roundaboutsStarted)
            {
                if (_roundaboutWait++ < FramesAfterRoads) return false;
                try
                {
                    _roundabouts.Begin(plan.Roundabouts, NodeObjectKind.Roundabout);
                    _roundaboutsStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine roundabout apply failed: " + ex);
                    _roundabouts.Abandon("the Roundabouts Layer failed to start");
                    _report = _report!.WithLayerNotApplied(Layer.Roundabouts, ex.Message);
                    return RoundaboutsDone();
                }
            }
            ShowProgress(_roundabouts.Progress);
            if (_roundabouts.IsBusy) return false;
            _report = _report!.WithRoundaboutsApplied(plan, _roundabouts.NotApplied.Where(p => p.Key is PlannedRoundabout).ToDictionary(p => (PlannedRoundabout)p.Key, p => p.Value));
            ImportLog.Write("roundabouts: " + _roundabouts.Applied + " placed, " + _roundabouts.NotApplied.Count + " not placed");
            return RoundaboutsDone();
        }

        /// <summary>On Cancel: a started pass stops between batches and reports the rest (true); one not begun is dropped.</summary>
        private bool StopRoundabouts()
        {
            if (!_roundaboutsStarted || _roundabouts == null) return false;
            _roundabouts.RequestStop();
            return true;
        }

        private bool RoundaboutsDone()
        {
            _roundaboutsStarted = false;
            _roundaboutWait = 0;
            return true;
        }
    }
}
