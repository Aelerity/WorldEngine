using System.Reflection;
using Game.UI.Editor;
using Unity.Entities;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// The Map Name in the editor's Map panel (Game.UI.Editor.MapPanelSystem.m_MapNameLocalization). The game counts a
    /// map as playable only when it has one, and players miss the field, so a finished Import fills in the place.
    /// </summary>
    internal static class EditorMapName
    {
        /// <summary>Fills the name in when it is empty in every language. Returns false when the player's name was kept.</summary>
        internal static bool SetIfEmpty(World world, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var panel = world.GetExistingSystemManaged<MapPanelSystem>();
            FieldInfo? field = typeof(MapPanelSystem).GetField("m_MapNameLocalization", BindingFlags.Instance | BindingFlags.NonPublic);
            if (panel == null || !(field?.GetValue(panel) is LocalizationField names) || names.localization.Count == 0) return false;
            foreach (LocalizationField.LocalizationFieldEntry entry in names.localization)
                if (!string.IsNullOrWhiteSpace(entry.text)) return false;
            // The first entry is the game's fallback language, the one it requires.
            names.SetEntry(0, names.localization[0].localeId, name);
            return true;
        }
    }
}
