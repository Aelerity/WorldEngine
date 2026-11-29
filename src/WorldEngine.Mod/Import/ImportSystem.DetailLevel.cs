using System;
using Colossal.UI.Binding;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod.Import
{
    /// <summary>The player's road Detail level, chosen in the panel and passed in the Import request.</summary>
    public sealed partial class ImportSystem
    {
        private DetailLevel _detailLevel = PanelDefaults.DetailLevel;

        private void CreateDetailLevelBindings()
        {
            // Detail level setting: "MainRoads", "Streets" or "Everything".
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "setDetailLevel", SetDetailLevel));
        }

        private void SetDetailLevel(string value)
        {
            if (!Enum.TryParse(value, out DetailLevel level) || !Enum.IsDefined(typeof(DetailLevel), level)) return;
            _detailLevel = level;
        }
    }
}
