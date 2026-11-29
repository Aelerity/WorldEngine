using Game.UI;

namespace WorldEngine.Mod.UI
{
    /// <summary>
    /// UI host for the WorldEngine panel. Its bindings live under <see cref="BindingGroup"/>: the panel
    /// itself (ImportSystem, one JSON view decided by Core's PanelModel) and place search (PlaceSearchSystem).
    /// </summary>
    public sealed partial class WorldEnginePanelSystem : UISystemBase
    {
        public const string BindingGroup = "worldEngine";
    }
}
