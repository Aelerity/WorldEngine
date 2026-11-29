using System;
using System.Globalization;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Natural resources step of an Import: the planned cells are written in one
    /// frame the way the editor's resource texture import writes them, read back at once, and read
    /// back again once the game has had time to run its own resource passes; the map tiles' totals
    /// (which also count the trees as forest) go into the log and the report. If the game refuses
    /// the write, the Layer is reported not applied with the reason and the Import ends normally.
    /// </summary>
    public sealed partial class ImportSystem
    {
        /// <summary>Frames to let the game's resource passes run before the second read-back.</summary>
        private const int ResourceSettleFrames = 240;

        private NaturalResourceWriter? _resourceWriter;
        private NaturalResourcesPlan? _writtenResources;
        private int _resourceFrames;

        /// <summary>The game's resource cells per side for the request; the base game's 256 when it cannot be read (the write then reports why).</summary>
        private int GameResourceCells()
        {
            _resourceWriter ??= new NaturalResourceWriter(World);
            int cells = _resourceWriter.CellsPerSide();
            return cells > 0 ? cells : 256;
        }

        private bool ApplyNaturalResources(NaturalResourcesPlan plan)
        {
            _resourceWriter ??= new NaturalResourceWriter(World);
            if (!ReferenceEquals(_writtenResources, plan))
            {
                string? refusal = _resourceWriter.Refusal(plan);
                if (refusal != null)
                {
                    ImportLog.Write("natural resources: not written: " + refusal);
                    throw new InvalidOperationException("the resource cells were not written: " + refusal);
                }
                // Written in the tool phase, before the Modification systems: the map tiles are
                // recomputed only while their Updated tag lasts (see NaturalResourceWriter).
                if (_runner.Busy) return false;
                _runner.ThrowIfFailed();
                ShowProgress(PanelTexts.WritingResourcesProgress);
                NaturalResourceWriter writer = _resourceWriter;
                _runner.Queue(() => writer.Write(plan));
                _writtenResources = plan;
                _resourceFrames = 0;
                return false;
            }
            if (_resourceFrames == 0)
            {
                if (_runner.Busy) return false;
                _runner.ThrowIfFailed();
                _resourceFrames = 1;
                foreach (string line in _resourceWriter.Check(plan))
                {
                    ImportLog.Write("natural resources just after writing: " + line);
                    _report = _report!.WithNote(Layer.NaturalResources, "Just after writing: " + line);
                }
                return false;
            }
            if (++_resourceFrames < ResourceSettleFrames)
            {
                ShowProgress(PanelTexts.ResourcesTakenUpProgress);
                return false;
            }
            string after = "After " + ResourceSettleFrames.ToString(CultureInfo.InvariantCulture) + " frames: ";
            foreach (string line in _resourceWriter.Check(plan))
            {
                ImportLog.Write("natural resources " + after + line);
                _report = _report!.WithNote(Layer.NaturalResources, after + line);
            }
            string totals = _resourceWriter.MapTileTotals();
            ImportLog.Write("natural resources " + totals + "; forest planned from " + plan.ForestTrees + " trees in " + plan.ForestCells + " cells");
            _report = _report!.WithNote(Layer.NaturalResources, totals);
            ForgetNaturalResources();
            return true;
        }

        /// <summary>Drops a resource write in progress (Import ended, cancelled or abandoned); written cells stay.</summary>
        private void ForgetNaturalResources()
        {
            _writtenResources = null;
            _resourceFrames = 0;
        }
    }
}
