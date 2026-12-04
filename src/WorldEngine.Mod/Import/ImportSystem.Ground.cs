using System;
using System.Globalization;
using UnityEngine.Rendering;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Ground Layer step of an Import: the plan's splatmap is copied into the game's terrain
    /// paint one strip per frame, in the tool phase like the editor's own brush, then the splatmap
    /// is read back, compared texel by texel, and the result goes into the log and the report.
    /// </summary>
    public sealed partial class ImportSystem
    {
        /// <summary>Frames to wait for the read-back before reporting it as timed out.</summary>
        private const int GroundReadbackFrames = 600;

        private GroundPaintWriter? _groundWriter;
        private bool _groundSetsListed;
        private GroundPlan? _paintPlan;
        private int _groundStrips;
        private int _groundQueued;
        private AsyncGPUReadbackRequest? _groundReadback;
        private int _groundReadbackWait;

        private bool ApplyGround(GroundPlan plan)
        {
            if (plan.PaintedTexels == 0) return true;
            _groundWriter ??= new GroundPaintWriter(World);
            if (!_groundSetsListed) { _groundSetsListed = true; foreach (string line in _groundWriter.DescribeTerrainSets()) ImportLog.Write(line); }
            if (!ReferenceEquals(_paintPlan, plan))
            {
                ForgetGround();
                // The set of terrain textures the paint was planned for, before the slots are read.
                ImportLog.Write(_groundWriter.UseTerrainSet(WorldEngine.Core.Ground.TerrainSets.PrefabName(plan.TerrainSet)));
                string slots = _groundWriter.Prepare(plan);
                _paintPlan = plan;
                _groundStrips = GroundPaintWriter.Strips(plan);
                ImportLog.Write("ground paint: " + slots + "; " + _groundStrips + " strip(s) of " + GroundPaintWriter.StripRows + " rows for "
                    + plan.PaintedTexels.ToString("N0", CultureInfo.InvariantCulture) + " painted texels of " + plan.TexelMetres.ToString("0.0#", CultureInfo.InvariantCulture) + " m");
                _report = _report!.WithNote(Layer.Ground, "Paint slots on this map: " + slots);
            }

            if (_runner.Busy) return false;
            _runner.ThrowIfFailed();
            if (_groundQueued < _groundStrips)
            {
                int strip = _groundQueued;
                GroundPaintWriter writer = _groundWriter;
                _runner.Queue(() => writer.WriteStrip(plan, strip));
                _groundQueued++;
                ShowProgress(PanelTexts.GroundStripProgress(_groundQueued, _groundStrips));
                // The read-back after the last strip counts as one more part of the step.
                ShowStepShare((double)(_groundQueued - 1) / (_groundStrips + 1));
                return false;
            }

            if (_groundReadback == null)
            {
                _groundReadback = _groundWriter.Finish(plan, out string? note);
                if (note != null)
                {
                    ImportLog.Write("ground paint: " + note);
                    _report = _report!.WithNote(Layer.Ground, note);
                }
                _groundReadbackWait = 0;
                ShowProgress(PanelTexts.ReadingGroundBackProgress);
                ShowStepShare((double)_groundStrips / (_groundStrips + 1));
                return false;
            }
            AsyncGPUReadbackRequest request = _groundReadback.Value;
            if (!request.done && ++_groundReadbackWait < GroundReadbackFrames) return false;
            foreach (string line in _groundWriter.Check(request, plan))
            {
                ImportLog.Write("ground paint " + line);
                _report = _report!.WithNote(Layer.Ground, line);
            }
            ForgetGround();
            return true;
        }

        /// <summary>Drops a paint in progress and frees its strip textures (Import ended, cancelled or abandoned).</summary>
        private void ForgetGround()
        {
            _groundWriter?.Release();
            _paintPlan = null;
            _groundStrips = 0;
            _groundQueued = 0;
            _groundReadback = null;
            _groundReadbackWait = 0;
        }
    }
}
