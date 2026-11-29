using System;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>The Road names Layer step of an Import: names the streets once the roads are built.</summary>
    public sealed partial class ImportSystem
    {
        private RoadNamingSystem? _naming;
        private bool _namingStarted;

        /// <summary>Before anything is applied: the roads already on the map keep the game's street names (ticket-129).</summary>
        private void RememberRoadsBeforeImport()
        {
            _naming ??= World.GetOrCreateSystemManaged<RoadNamingSystem>();
            try { _naming.RememberRoadsBeforeImport(); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not read the roads on the map before the Import: " + ex); }
        }

        /// <summary>Advances the Road names Layer by one frame; true when it is done. Never fails a road.</summary>
        private bool ApplyRoadNames(RoadNamesPlan plan)
        {
            _naming ??= World.GetOrCreateSystemManaged<RoadNamingSystem>();

            if (!_namingStarted)
            {
                try
                {
                    _naming.Begin(plan);
                    _namingStarted = true;
                    ShowProgress(PanelTexts.NamingStreetsProgress);
                    return false;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine road names apply failed: " + ex);
                    _report = _report!.WithRoadNames(plan.Roads, Array.Empty<GameStreet>(), ex.Message);
                    return true;
                }
            }

            if (_naming.IsBusy) return false;
            _namingStarted = false;
            // Roads the game refused are reported as not built rather than not found.
            _report = _report!.WithRoadNames(plan.Roads, _naming.Streets, _naming.Failure, _roads?.Refusals);
            return true;
        }
    }
}
