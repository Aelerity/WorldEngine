using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using Game.UI;
using UnityEngine;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Search;

namespace WorldEngine.Mod.UI
{
    /// <summary>
    /// Panel place-name search. One search action sends one lookup through Core on a background
    /// task; results reach the panel through bindings. Coordinates entered by hand never depend
    /// on this system.
    /// </summary>
    public sealed partial class PlaceSearchSystem : UISystemBase
    {
        private ValueBinding<bool> _busy = null!;
        private ValueBinding<string> _results = null!;
        private ValueBinding<string> _message = null!;
        private DownloadedSourceData? _source;
        private Task<PlaceSearchOutcome>? _search;

        protected override void OnCreate()
        {
            base.OnCreate();
            // Kept for the system's lifetime so the one-request-per-second limit spans searches.
            _source = new DownloadedSourceData(Path.Combine(Application.persistentDataPath, "WorldEngine", "cache"), Network.WindowsHttpHandler.CreateOrManaged(null)) { Retention = Mod.Retention };
            var root = _source.CacheFolder;
            Task.Run(() => Mod.Retention.Measure(root));
            AddBinding(_busy = new ValueBinding<bool>(WorldEnginePanelSystem.BindingGroup, "placeSearchBusy", false));
            // One result per line: latitude TAB longitude TAB type TAB display name (invariant culture).
            AddBinding(_results = new ValueBinding<string>(WorldEnginePanelSystem.BindingGroup, "placeSearchResults", string.Empty));
            AddBinding(_message = new ValueBinding<string>(WorldEnginePanelSystem.BindingGroup, "placeSearchMessage", string.Empty));
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "placeSearch", StartSearch));
            // A result was picked: the list closes (in-game finding 7).
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "clearPlaceSearch", Clear));
        }

        /// <summary>A map is about to load: its search starts empty (spec #82, story 29); a search still running is dropped.</summary>
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            _dropRunning = _search != null;
            Clear();
        }

        private bool _dropRunning;

        private void Clear()
        {
            _results.Update(string.Empty);
            _message.Update(string.Empty);
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            if (_search == null || !_search.IsCompleted) return;
            Task<PlaceSearchOutcome> done = _search;
            _search = null;
            _busy.Update(false);
            if (_dropRunning)
            {
                _dropRunning = false;
                return;
            }
            if (done.Status != TaskStatus.RanToCompletion)
            {
                Mod.Log.Warn("WorldEngine place search failed: " + done.Exception?.GetBaseException().Message);
                _message.Update(PanelTexts.SearchUnavailable);
                return;
            }
            _results.Update(Format(done.Result));
            _message.Update(done.Result.Message);
        }

        protected override void OnDestroy()
        {
            _source?.Dispose();
            _source = null;
            base.OnDestroy();
        }

        private void StartSearch(string query)
        {
            // Coordinates typed in the search are the place at once, with nothing to pick (spec #82).
            if (PlaceSearch.TryCoordinates(query, out double latitude, out double longitude))
            {
                Clear();
                World.GetOrCreateSystemManaged<WorldEngine.Mod.Import.ImportSystem>().SetPlace(latitude.ToString("R", CultureInfo.InvariantCulture) + "|"
                    + longitude.ToString("R", CultureInfo.InvariantCulture) + "|");
                return;
            }
            if (_search != null || _source == null) return;
            DownloadedSourceData source = _source;
            _results.Update(string.Empty);
            _message.Update(PanelTexts.Searching);
            _busy.Update(true);
            _search = Task.Run(async () =>
            {
                using (Mod.Retention.Begin(source.CacheFolder))
                    return await PlaceSearch.SearchAsync(query, source, CancellationToken.None).ConfigureAwait(false);
            });
        }

        private static string Format(PlaceSearchOutcome outcome)
        {
            var text = new StringBuilder();
            foreach (PlaceSearchResult result in outcome.Results)
            {
                text.Append(result.Latitude.ToString("R", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(result.Longitude.ToString("R", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(Clean(result.Type)).Append('\t')
                    .Append(Clean(result.DisplayName)).Append('\n');
            }
            return text.ToString();
        }

        private static string Clean(string value) => (value ?? string.Empty).Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    }
}
