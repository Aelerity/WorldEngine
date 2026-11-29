using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using Game.SceneFlow;
using UnityEngine;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// Report a problem on the finished screen (ticket #87). Core decides the zip's files, takes the
    /// user name out of them and words the new GitHub issue; this only gathers the inputs, writes the
    /// zip beside the Import reports and opens its folder and the issue. Nothing is uploaded. Only what
    /// needs the game (its version, the mods, the panel's settings) is gathered on the game's thread;
    /// reading the log and the report, cleaning them and writing the zip run on a background task,
    /// and the panel says "Creating the report..." meanwhile.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private Task<ProblemReport>? _problemReportPreparing;
        private Task<string>? _problemReportWriting;
        private string _problemReportFolder = string.Empty;
        private void CreateProblemReportBindings()
        {
            // Report a problem lists the zip's files; Create report writes it and opens its folder and the issue; Cancel closes the list.
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "reportProblem", PrepareProblemReport));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "createProblemReport", CreateProblemReport));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "cancelProblemReport", ForgetProblemReport));
        }

        /// <summary>Back to the Report a problem button, with no report kept; a task still running ends on its own and is ignored.</summary>
        private void ForgetProblemReport()
        {
            _problemReportPreparing = null;
            _problemReportWriting = null;
            _panel.ProblemReportStep = ProblemReportStep.None;
            _panel.ProblemReport = null;
            _panel.ProblemReportDetail = string.Empty;
        }

        /// <summary>
        /// Starts making the report from the saved Import report, the progress log, the settings, the
        /// versions and the mods; <see cref="StepProblemReport"/> lists its files once it is made.
        /// </summary>
        private void PrepareProblemReport()
        {
            if (_step != Step.Idle || _panel.End == ImportEnd.None || _problemReportPreparing != null || _problemReportWriting != null) return;
            ProblemReportInput input;
            string saved = _panel.ReportPath;
            bool fromFile = _panel.ReportFolder.Length > 0;
            WorldEngine.Core.Import.ImportReport? shown = _panel.Report;
            string logPath = ImportLog.ProgressFile;
            try
            {
                // The game's thread: what only the game can say, and a copy of the panel's settings.
                input = new ProblemReportInput
                {
                    Settings = _panel.Snapshot(),
                    GameVersion = global::Game.Version.current.fullVersion,
                    EnabledMods = EnabledMods(),
                    UserNames = UserNames(),
                    Created = DateTime.Now,
                };
            }
            catch (Exception ex)
            {
                ProblemReportFailed("could not make the problem report", ex);
                return;
            }
            _panel.ProblemReport = null;
            _panel.ProblemReportDetail = string.Empty;
            _panel.ProblemReportStep = ProblemReportStep.Preparing;
            _problemReportPreparing = Task.Run(() =>
            {
                // A background task: the files (the log up to 4 MB), the user name taken out, the issue address.
                if (fromFile && File.Exists(saved))
                {
                    input.ReportText = ReadShared(saved);
                    string json = Path.ChangeExtension(saved, ".json");
                    if (File.Exists(json)) input.ReportJson = ReadShared(json);
                }
                else if (shown != null)
                {
                    input.ReportText = shown.ToText();
                    input.ReportJson = shown.ToJson();
                }
                input.LogText = File.Exists(logPath) ? ReadShared(logPath) : string.Empty;
                return ProblemReport.Create(input);
            });
        }

        /// <summary>Starts writing the zip beside the Import reports; <see cref="StepProblemReport"/> then opens that folder and the pre-filled issue.</summary>
        private void CreateProblemReport()
        {
            ProblemReport? report = _panel.ProblemReport;
            if (_panel.ProblemReportStep != ProblemReportStep.Confirming || report == null || _problemReportWriting != null) return;
            string folder = _reportFolder, path = Path.Combine(folder, report.ZipName);
            _problemReportFolder = folder;
            _panel.ProblemReportStep = ProblemReportStep.Creating;
            _problemReportWriting = Task.Run(() =>
            {
                Directory.CreateDirectory(folder);
                using (FileStream file = File.Create(path)) report.WriteZip(file);
                return path;
            });
        }

        /// <summary>Ends a finished background step of Report a problem; called every frame. Opening the folder and the browser stays on the game's thread.</summary>
        private void StepProblemReport()
        {
            if (_problemReportPreparing != null && _problemReportPreparing.IsCompleted)
            {
                Task<ProblemReport> done = _problemReportPreparing;
                _problemReportPreparing = null;
                if (done.Status != TaskStatus.RanToCompletion)
                {
                    ProblemReportFailed("could not make the problem report", done.Exception?.GetBaseException());
                    return;
                }
                _panel.ProblemReport = done.Result;
                _panel.ProblemReportStep = ProblemReportStep.Confirming;
                _panel.ProblemReportDetail = string.Empty;
            }
            if (_problemReportWriting != null && _problemReportWriting.IsCompleted)
            {
                Task<string> done = _problemReportWriting;
                _problemReportWriting = null;
                ProblemReport? report = _panel.ProblemReport;
                if (done.Status != TaskStatus.RanToCompletion || report == null)
                {
                    ProblemReportFailed("could not write the problem report", done.Exception?.GetBaseException());
                    return;
                }
                Mod.Log.Info("WorldEngine wrote the problem report " + done.Result);
                _panel.ProblemReportStep = ProblemReportStep.Created;
                _panel.ProblemReportDetail = done.Result;
                string folder = _problemReportFolder;
                Open(() => new Uri(folder).AbsoluteUri, "the report folder");
                Open(() => report.IssueAddress, "the new GitHub issue");
            }
        }

        private void ProblemReportFailed(string what, Exception? ex)
        {
            Mod.Log.Warn("WorldEngine " + what + ": " + ex);
            _panel.ProblemReport = null;
            _panel.ProblemReportStep = ProblemReportStep.Failed;
            _panel.ProblemReportDetail = ex?.Message ?? PanelTexts.UnknownError;
        }

        /// <summary>Opens a folder or an address with Unity's Application.OpenURL, as Open report folder does; making the address may fail too.</summary>
        private static void Open(Func<string> url, string what)
        {
            try
            {
                Application.OpenURL(url());
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not open " + what + ": " + ex.Message);
            }
        }

        /// <summary>A text file read while the game may still hold it open.</summary>
        private static string ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            return reader.ReadToEnd();
        }

        /// <summary>
        /// The mods the game loaded (those enabled in the playset), as "assembly-name version", read
        /// the way Road Builder is found (GameManager.modManager, ModInfo.isLoaded, asset.assembly);
        /// null when the game does not say.
        /// </summary>
        private static IReadOnlyList<string>? EnabledMods()
        {
            try
            {
                var mods = GameManager.instance?.modManager;
                if (mods == null) return null;
                var names = new List<string>();
                foreach (var mod in mods)
                {
                    if (!mod.isLoaded || mod.asset.assembly is not Assembly assembly) continue;
                    AssemblyName name = assembly.GetName();
                    names.Add(name.Name + " " + name.Version);
                }
                return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not list the enabled mods: " + ex.Message);
                return null;
            }
        }

        /// <summary>The Windows user name and the profile folder's name, taken out of every path in the report.</summary>
        private static IReadOnlyList<string> UserNames()
        {
            var names = new List<string>();
            void Add(string? name)
            {
                if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name!, StringComparer.OrdinalIgnoreCase)) names.Add(name!);
            }
            try { Add(Environment.UserName); } catch (Exception) { /* no name from the environment */ }
            try { Add(Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/'))); } catch (Exception) { /* no profile folder */ }
            return names;
        }
    }
}
