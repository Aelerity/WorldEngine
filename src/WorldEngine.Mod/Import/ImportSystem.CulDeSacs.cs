using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Cul-de-sacs Layer step of an Import: once every road pass and the junction controls are
    /// done and before the streets are named, places the planned turning circles on road ends.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private NodeObjectSystem? _culDeSacs;
        private bool _culDeSacsStarted;
        private int _culDeSacWait;

        /// <summary>Advances the Cul-de-sacs Layer by one frame; true when it is done.</summary>
        private bool ApplyCulDeSacs(CulDeSacsPlan plan)
        {
            _culDeSacs ??= World.GetOrCreateSystemManaged<NodeObjectSystem>();
            if (!_culDeSacsStarted)
            {
                if (_culDeSacWait++ < FramesAfterRoads) return false;
                try
                {
                    _culDeSacs.Begin(plan.CulDeSacs, NodeObjectKind.CulDeSac);
                    _culDeSacsStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine cul-de-sac apply failed: " + ex);
                    _culDeSacs.Abandon("the Cul-de-sacs Layer failed to start");
                    _report = _report!.WithLayerNotApplied(Layer.CulDeSacs, ex.Message);
                    return CulDeSacsDone();
                }
            }
            ShowProgress(_culDeSacs.Progress);
            if (_culDeSacs.IsBusy) return false;
            _report = _report!.WithCulDeSacsApplied(plan, _culDeSacs.NotApplied.Where(p => p.Key is PlannedCulDeSac).ToDictionary(p => (PlannedCulDeSac)p.Key, p => p.Value));
            ImportLog.Write("cul-de-sacs: " + _culDeSacs.Applied + " placed, " + _culDeSacs.NotApplied.Count + " not placed");
            return CulDeSacsDone();
        }

        /// <summary>On Cancel: a started pass stops between batches and reports the rest (true); one not begun is dropped.</summary>
        private bool StopCulDeSacs()
        {
            if (!_culDeSacsStarted || _culDeSacs == null) return false;
            _culDeSacs.RequestStop();
            return true;
        }

        private bool CulDeSacsDone()
        {
            _culDeSacsStarted = false;
            _culDeSacWait = 0;
            return true;
        }
    }
}
