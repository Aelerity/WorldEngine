using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// Switches for trying a change on one machine without a new build: a text file
    /// "experiments.txt" in the mod's data folder with one "name=value" a line, read when an Import
    /// starts. No file, no line or an unreadable value means the normal behaviour. Not an option for
    /// players: the panel does not show it and the documents do not mention it.
    /// <para>vsync=keep leaves the game's frame pacing alone during an Import (see
    /// <see cref="ImportSystem.StartFramePacing"/>). batch=N hands roads, paths and tracks to the game
    /// N pieces a batch instead of Core's size (16 to 512).</para>
    /// </summary>
    public static class ImportExperiments
    {
        public const string FileName = "experiments.txt";

        public static bool KeepVSync { get; private set; }

        /// <summary>Pieces a batch, or 0 for Core's size.</summary>
        public static int BatchSize { get; private set; }

        /// <summary>unchanged=alone: the unchanged retry previews every piece on its own from its first round.</summary>
        public static bool UnchangedAlone { get; private set; }

        /// <summary>unchanged=near: as alone, and later rounds retry only the pieces meeting a piece the round before built.</summary>
        public static bool UnchangedNear { get; private set; }

        /// <summary>Reads the file; returns what it set, for the log.</summary>
        public static string Read(string folder)
        {
            KeepVSync = false; BatchSize = 0; UnchangedAlone = false; UnchangedNear = false;
            // contacts=relieve: issue #81's relief of road surfaces running into a road they do not join (off by default).
            bool relieve = false;
            Environment.SetEnvironmentVariable("WORLDENGINE_RELIEVE_CONTACTS", null);
            var set = new List<string>();
            try
            {
                string path = Path.Combine(folder, FileName);
                if (!File.Exists(path)) return "none";
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    int equals = line.IndexOf('=');
                    if (line.Length == 0 || line[0] == '#' || equals <= 0) continue;
                    string name = line.Substring(0, equals).Trim().ToLowerInvariant(), value = line.Substring(equals + 1).Trim().ToLowerInvariant();
                    if (name == "vsync" && value == "keep") { KeepVSync = true; set.Add("vsync=keep"); }
                    else if (name == "unchanged" && value == "alone") { UnchangedAlone = true; set.Add("unchanged=alone"); }
                    else if (name == "unchanged" && value == "near") { UnchangedAlone = true; UnchangedNear = true; set.Add("unchanged=near"); }
                    else if (name == "contacts" && value == "relieve") { relieve = true; set.Add("contacts=relieve"); }
                    else if (name == "batch" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int size) && size >= 16 && size <= 512)
                    {
                        BatchSize = size; set.Add("batch=" + size.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            catch (Exception ex)
            {
                KeepVSync = false; BatchSize = 0; UnchangedAlone = false; UnchangedNear = false;
                return "unreadable (" + ex.Message + ")";
            }
            if (relieve) Environment.SetEnvironmentVariable("WORLDENGINE_RELIEVE_CONTACTS", "1");
            return set.Count == 0 ? "none" : string.Join(", ", set);
        }
    }

    public sealed partial class ImportSystem
    {
        private bool _pacingChanged;
        private int _vSyncBefore, _frameRateBefore;

        /// <summary>
        /// An Import's speed is frames: every batch of pieces takes a fixed number of them (the
        /// game previews a batch in one frame and applies it in the next). With the game's VSync on,
        /// a frame cannot be shorter than the display's refresh (16.7 ms at 60 Hz: Queenstown's
        /// roads ran at exactly that, 2026-11-30), so while an Import runs the frames are not held
        /// back: Unity's vSyncCount is 0 and its targetFrameRate unlimited (UnityEngine.QualitySettings
        /// and Application). Both are put back when the Import ends, however it ends.
        /// </summary>
        private void StartFramePacing()
        {
            string experiments = ImportExperiments.Read(Path.Combine(Application.persistentDataPath, "WorldEngine"));
            _pacingChanged = false;
            if (ImportExperiments.KeepVSync)
            {
                ImportLog.Write("Frame pacing: left as the game has it (vSyncCount " + QualitySettings.vSyncCount + ", targetFrameRate " + Application.targetFrameRate + "); experiments: " + experiments);
                return;
            }
            _vSyncBefore = QualitySettings.vSyncCount;
            _frameRateBefore = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            _pacingChanged = true;
            ImportLog.Write("Frame pacing: frames not held back while the Import runs (vSyncCount " + _vSyncBefore + " to 0, targetFrameRate " + _frameRateBefore
                + " to unlimited); experiments: " + experiments);
        }

        private void RestoreFramePacing()
        {
            if (!_pacingChanged) return;
            _pacingChanged = false;
            // If the game set its own values again meanwhile, it shows here.
            ImportLog.Write("Frame pacing: put back (vSyncCount " + QualitySettings.vSyncCount + " to " + _vSyncBefore + ", targetFrameRate " + Application.targetFrameRate + " to " + _frameRateBefore + ")");
            QualitySettings.vSyncCount = _vSyncBefore;
            Application.targetFrameRate = _frameRateBefore;
        }
    }
}
