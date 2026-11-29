using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Colossal.UI.Binding;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Trees;
using WorldEngine.Mod.Bridge;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Trees Layer step of an Import, and the player's tree density. Trees are planted across
    /// frames in batches so the game stays responsive.
    /// </summary>
    public sealed partial class ImportSystem
    {
        /// <summary>Trees created per frame.</summary>
        private const int TreesPerFrame = 4000;

        private TreeDensity _treeDensity = PanelDefaults.TreeDensity;
        private TreeWriter? _treeWriter;
        private TreesPlan? _plantingPlan;
        private List<TreeSpecies> _treeSpecies = new List<TreeSpecies>();
        private TreeSpeciesInfo[] _treeInfos = new TreeSpeciesInfo[0];
        private int _treesPlanted;
        private int _treesQueued;

        /// <summary>Trees logged by the self-check after planting.</summary>
        private const int TreeSamples = 5;
        private readonly List<Unity.Entities.Entity> _treeSamples = new List<Unity.Entities.Entity>();

        private void CreateTreeBindings()
        {
            // Tree density setting: "Low", "Medium" or "High".
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "setTreeDensity", SetTreeDensity));
        }

        /// <summary>
        /// The species the Trees Layer will plant (the same list <see cref="ApplyTrees"/> finds, as
        /// FindSpecies sorts by name and the warm-climate rule is the plan's), for the report's mix.
        /// Null when the game offers none: the plan then reports the base game's species.
        /// </summary>
        private IReadOnlyList<TreeSpeciesInfo>? ReadTreeSpecies(double latitude)
        {
            _treeWriter ??= new TreeWriter(World);
            List<TreeSpecies> species = _treeWriter.FindSpecies(Math.Abs(latitude) <= TreesPlan.WarmLatitudeDegrees);
            return species.Count == 0 ? null : species.Select(s => s.Info).ToArray();
        }

        private void SetTreeDensity(string value)
        {
            if (!Enum.TryParse(value, out TreeDensity density) || !Enum.IsDefined(typeof(TreeDensity), density)) return;
            _treeDensity = density;
        }

        /// <summary>
        /// Plants the next batch of trees; true when every tree is planted. Each batch is planted
        /// by the <see cref="BeforeModificationRunner"/> at the start of the next frame, before the
        /// game's Modification systems, so the trees are added to the search tree and drawn.
        /// </summary>
        private bool ApplyTrees(TreesPlan plan)
        {
            if (plan.Count == 0) return true;
            _treeWriter ??= new TreeWriter(World);
            if (!ReferenceEquals(_plantingPlan, plan))
            {
                _plantingPlan = plan;
                _treesPlanted = 0;
                _treesQueued = 0;
                _treeSamples.Clear();
                _treeSpecies = _treeWriter.FindSpecies(plan.WarmClimate);
                if (_treeSpecies.Count == 0) throw new InvalidOperationException("the game has no tree prefabs suited to a forest");
                _treeInfos = _treeSpecies.Select(s => s.Info).ToArray();
                Mod.Log.Info("WorldEngine trees: " + plan.Count + " to plant from " + _treeSpecies.Count + " species: "
                    + string.Join(", ", _treeSpecies.Select(s => s.Name + " (" + s.Class + ", " + s.Info.Genus + ", " + s.HeightMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m"
                        + (plan.Climate != null ? ", weight " + plan.Climate.Weight(s.Info).ToString("0.##", CultureInfo.InvariantCulture) : "") + ")"))
                    + "; climate " + (plan.Climate?.Describe() ?? "none"));
            }

            if (_runner.Busy) return false;
            _runner.ThrowIfFailed();
            _treesPlanted = _treesQueued;
            if (_treesPlanted >= plan.Count)
            {
                // The batch planted this frame has been through the game's Modification systems.
                ImportLog.Write(_treeWriter.Check(_treeSamples, _existingTrees, out _));
                _plantingPlan = null;
                _treeSpecies = new List<TreeSpecies>();
                _treeInfos = new TreeSpeciesInfo[0];
                _treeSamples.Clear();
                return true;
            }

            int start = _treesPlanted, end = Math.Min(plan.Count, _treesPlanted + TreesPerFrame);
            TreeWriter writer = _treeWriter;
            List<TreeSpecies> species = _treeSpecies;
            TreeSpeciesInfo[] infos = _treeInfos;
            int sampleEvery = Math.Max(1, (plan.Count + TreeSamples - 1) / TreeSamples);
            _runner.Queue(() => writer.Plant(plan, start, end, species, infos, sampleEvery, _treeSamples));
            _treesQueued = end;
            ShowProgress(PanelTexts.PlantingTreesProgress(end, plan.Count));
            ShowStepShare((double)start / plan.Count);
            return false;
        }
    }
}
