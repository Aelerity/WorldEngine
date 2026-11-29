using System;
using WorldEngine.Core.Import;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Traffic control Layer step of an Import: once every road pass (ground, bridges, tunnels)
    /// is done and before the streets are named, sets each planned junction's control.
    /// </summary>
    public sealed partial class ImportSystem
    {
        // Frames to wait after the last road was applied, so the game has settled its junctions.
        private const int FramesAfterRoads = 4;

        private TrafficControlSystem? _traffic;
        private bool _trafficStarted;
        private int _trafficWait;

        /// <summary>Advances the Traffic control Layer by one frame; true when it is done.</summary>
        private bool ApplyTrafficControl(TrafficControlPlan plan, RoadsPlan? roads)
        {
            _traffic ??= World.GetOrCreateSystemManaged<TrafficControlSystem>();
            if (!_trafficStarted)
            {
                if (_trafficWait++ < FramesAfterRoads) return false;
                try
                {
                    _traffic.Begin(plan, roads);
                    _trafficStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine traffic control apply failed: " + ex);
                    _traffic.Abandon("the Traffic control Layer failed to start");
                    _report = _report!.WithLayerNotApplied(Layer.TrafficControl, ex.Message);
                    return TrafficDone();
                }
            }
            ShowProgress(_traffic.Progress);
            if (_traffic.IsBusy) return false;
            _report = _report!.WithTrafficControlApplied(plan, _traffic.NotApplied, _traffic.BansNotApplied, _traffic.CrosswalksNotApplied);
            ImportLog.Write("traffic control: " + _traffic.Applied + " junctions set, " + _traffic.NotApplied.Count + " not applied; "
                + _traffic.BansApplied + " turn bans set, " + _traffic.BansNotApplied.Count + " not applied; "
                + _traffic.CrosswalksApplied + " crosswalks as mapped, " + _traffic.CrosswalksNotApplied.Count + " not applied ("
                + plan.Crosswalks.Count(CrosswalkChange.Keep) + " kept, " + plan.Crosswalks.Count(CrosswalkChange.Remove) + " removed, "
                + plan.Crosswalks.Count(CrosswalkChange.Add) + " mid-block added planned; " + plan.Crosswalks.NotMappedApproaches + " approaches not mapped)");
            return TrafficDone();
        }

        /// <summary>On Cancel: a started pass stops between batches and reports the rest (true); one not begun is dropped.</summary>
        private bool StopTrafficControl()
        {
            if (!_trafficStarted || _traffic == null) return false;
            _traffic.RequestStop();
            return true;
        }

        private bool TrafficDone()
        {
            _trafficStarted = false;
            _trafficWait = 0;
            return true;
        }
    }
}
