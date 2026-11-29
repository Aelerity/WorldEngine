using System;
using WorldEngine.Core.Import;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Road upgrades Layer step of an Import: once every network pass is done and before the
    /// streets are named, puts the planned bike lanes, street trees and medians on the built roads.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private RoadUpgradeSystem? _upgrades;
        private bool _upgradesStarted;
        private int _upgradesWait;

        /// <summary>Advances the Road upgrades Layer by one frame; true when it is done.</summary>
        private bool ApplyRoadUpgrades(RoadUpgradesPlan plan, RoadsPlan? roads)
        {
            _upgrades ??= World.GetOrCreateSystemManaged<RoadUpgradeSystem>();
            if (!_upgradesStarted)
            {
                if (_upgradesWait++ < FramesAfterRoads) return false;
                try
                {
                    _upgrades.Begin(plan, roads);
                    _upgradesStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine road upgrades apply failed: " + ex);
                    _upgrades.Abandon("the Road upgrades Layer failed to start");
                    _report = _report!.WithLayerNotApplied(Layer.RoadUpgrades, ex.Message);
                    return RoadUpgradesDone();
                }
            }
            ShowProgress(_upgrades.Progress);
            if (_upgrades.IsBusy) return false;
            _report = _report!.WithRoadUpgradesApplied(plan, _upgrades.NotHeld);
            ImportLog.Write("road upgrades: " + _upgrades.Held + " road edges hold their upgrades, " + _upgrades.NotHeld.Count + " pieces not fully held");
            return RoadUpgradesDone();
        }

        /// <summary>On Cancel: a started pass stops between batches and reports the rest (true); one not begun is dropped.</summary>
        private bool StopRoadUpgrades()
        {
            if (!_upgradesStarted || _upgrades == null) return false;
            _upgrades.RequestStop();
            return true;
        }

        private bool RoadUpgradesDone()
        {
            _upgradesStarted = false;
            _upgradesWait = 0;
            return true;
        }
    }
}
