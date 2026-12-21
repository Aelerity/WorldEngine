using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Roads;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The automatic place check (ticket #92, the suggestion of ticket 180 before it): once a place is
    /// chosen, downloads the roads of its 1:1 area on a background task and asks Core for the
    /// recommended Scale. Core's <see cref="PlaceCheckSchedule"/> says when a check starts and when it
    /// is cancelled (another place, an Import starting). Generate never waits for it, and the Scale
    /// changes only when Use is pressed. The download goes to the same cache as the Imports', so the
    /// Import that follows reads its roads from it. Makes no planning decisions.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private readonly PlaceCheckSchedule _checkSchedule = new PlaceCheckSchedule();
        private Task<PlaceCheck>? _check;
        private CancellationTokenSource? _checkCancel;
        private double _checkMapSize;

        private void CreatePlaceCheckBindings()
        {
            // Use: the Scale becomes the suggestion of the place shown.
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "useSuggestion", () =>
            {
                if (_step == Step.Idle) _panel.ScalePercent = PanelModel.ScaleAfterUse(_panel);
            }));
        }

        /// <summary>Cancelled checks still running, with their cancellation sources, disposed once they end.</summary>
        private readonly System.Collections.Generic.List<(Task Task, CancellationTokenSource Cancel)> _cancelledChecks = new System.Collections.Generic.List<(Task, CancellationTokenSource)>();

        /// <summary>Starts, cancels and ends the place check; called every frame.</summary>
        private void StepPlaceCheck()
        {
            for (int i = _cancelledChecks.Count - 1; i >= 0; i--)
            {
                if (!_cancelledChecks[i].Task.IsCompleted) continue;
                _cancelledChecks[i].Cancel.Dispose();
                _cancelledChecks.RemoveAt(i);
            }
            float mapSize = PlayableWidth();
            string place = PlaceCheck.Key(_panel.Latitude, _panel.Longitude, _detailLevel, mapSize);
            switch (_checkSchedule.Next(place, _step == Step.Idle && _panel.End == ImportEnd.None, DateTime.UtcNow))
            {
                case PlaceCheckStep.Cancel:
                    CancelPlaceCheck();
                    break;
                case PlaceCheckStep.Start:
                    StartPlaceCheck(place, mapSize);
                    break;
            }
            if (_check == null || !_check.IsCompleted) return;
            if (_check.Status == TaskStatus.RanToCompletion)
            {
                PlaceCheck check = _check.Result;
                if (check.Scale != null)
                    ImportLog.Write("Place check: " + check.Scale.ReportLine(_checkMapSize) + " ("
                        + Math.Round(check.Scale.Scale * 100d).ToString(CultureInfo.InvariantCulture) + "%)");
                else ImportLog.Write("Place check: " + PanelTexts.CheckFailed(check.Failure));
                EndPlaceCheck(check);
                return;
            }
            string why = _check.IsCanceled ? "cancelled" : _check.Exception?.GetBaseException().Message ?? PanelTexts.UnknownError;
            ImportLog.Write("Place check: " + PanelTexts.CheckFailed(why));
            EndPlaceCheck(new PlaceCheck(place, null, _check.IsCanceled ? string.Empty : why));
        }

        private void StartPlaceCheck(string place, float mapSize)
        {
            // Coordinates still being typed, or no map: nothing to check, and nothing to say.
            if (mapSize <= 0
                || !double.TryParse(_panel.Latitude.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double latitude)
                || !double.TryParse(_panel.Longitude.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double longitude)
                || latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180)
            {
                EndPlaceCheck(new PlaceCheck(place, null, string.Empty));
                return;
            }
            RoadCatalogue? catalogue = ReadRoadCatalogue();
            if (catalogue == null)
            {
                EndPlaceCheck(new PlaceCheck(place, null, PanelTexts.NoRoadCatalogue));
                return;
            }
            var request = new ImportRequest(latitude, longitude, new[] { Layer.Roads }, mapSize) { RoadCatalogue = catalogue, DetailLevel = _detailLevel, Log = ImportLog.Write };
            ImportLog.Write("Place check: centre " + latitude.ToString("0.######", CultureInfo.InvariantCulture) + ", " + longitude.ToString("0.######", CultureInfo.InvariantCulture)
                + "; map " + mapSize.ToString("0", CultureInfo.InvariantCulture) + " m; Detail level " + _detailLevel);
            _checkMapSize = mapSize;
            _checkCancel = new CancellationTokenSource();
            CancellationToken token = _checkCancel.Token;
            string cacheFolder = _cacheFolder;
            _check = Task.Run(async () =>
            {
                using (Mod.Retention.Begin(cacheFolder))
                using (var source = new DownloadedSourceData(cacheFolder, Network.WindowsHttpHandler.CreateOrManaged(ImportLog.Write), ImportLog.Write) { Server = Mod.Settings.Server })
                    return await PlaceCheck.RunAsync(place, request, source, token).ConfigureAwait(false);
            }, token);
            _panel.Checking = true;
        }

        private void EndPlaceCheck(PlaceCheck check)
        {
            _check = null;
            _checkCancel?.Dispose();
            _checkCancel = null;
            _panel.Checking = false;
            _panel.PlaceCheck = check;
            _checkSchedule.Finished();
        }

        /// <summary>Cancels the running check, if any, and drops the shown result; its task ends on its own and its source is disposed then.</summary>
        private void CancelPlaceCheck()
        {
            if (_checkCancel != null)
            {
                _checkCancel.Cancel();
                if (_check != null && !_check.IsCompleted) _cancelledChecks.Add((_check, _checkCancel));
                else _checkCancel.Dispose();
            }
            _checkCancel = null;
            _check = null;
            _panel.Checking = false;
            _panel.PlaceCheck = null;
        }
    }
}
