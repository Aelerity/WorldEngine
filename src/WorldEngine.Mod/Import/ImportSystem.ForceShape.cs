using Colossal.UI.Binding;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The player's choice whether roads the game calls an invalid shape are forced
    /// (ImportRequest.ForceInvalidShape; docs/adr/0003-force-invalid-shape.md). On by default.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private bool _forceInvalidShape = PanelDefaults.ForceInvalidShape;

        private void CreateForceShapeBindings()
        {
            // No payload: each trigger flips the setting; ignored while an Import runs.
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "toggleForceInvalidShape", ToggleForceInvalidShape));
        }

        private void ToggleForceInvalidShape()
        {
            if (_step != Step.Idle) return;
            _forceInvalidShape = !_forceInvalidShape;
        }
    }
}
