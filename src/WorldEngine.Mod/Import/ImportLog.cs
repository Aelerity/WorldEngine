using System;
using System.Globalization;
using System.IO;
using System.Text;
using Game.Simulation;
using Unity.Entities;
using UnityEngine;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// Progress lines of an Import, for diagnosing a crash. Each line goes to the mod's log
    /// (Colossal.Logging writes and flushes every line before returning, checked in 1.6.4f1) and
    /// is appended to <c>&lt;game data&gt;/WorldEngine/import-progress.log</c>, which, unlike the
    /// game's WorldEngine.log, is not emptied when the game starts again.
    /// </summary>
    internal static class ImportLog
    {
        /// <summary>The progress file grows across sessions until it passes this size; then it starts again.</summary>
        private const long MaxBytes = 4 * 1024 * 1024;

        private static readonly string ProgressPath = Path.Combine(Application.persistentDataPath, "WorldEngine", "import-progress.log");
        private static bool _fileFailed;
        private const int MaximumRefusals = 1000;
        private static int _fileRefusals;

        /// <summary>The progress file, which Report a problem reads (ticket #87).</summary>
        public static string ProgressFile => ProgressPath;
        // Planning writes from worker threads (parallel downloads) while the game thread writes too.
        private static readonly object FileLock = new object();

        /// <summary>Starts a new Import's section of the progress file, emptying the file first when it is large.</summary>
        public static void StartImport()
        {
            try
            {
                if (File.Exists(ProgressPath) && new FileInfo(ProgressPath).Length > MaxBytes) File.Delete(ProgressPath);
            }
            catch (Exception) { /* the next append reports a failing file */ }
        }

        public static void Write(string line)
        {
            Mod.Log.Info("WorldEngine " + line);
            if (_fileFailed) return;
            try
            {
                lock (FileLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(ProgressPath)!);
                    File.AppendAllText(ProgressPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + line + "\n", new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                // Another program reading the file can refuse one write; the next line is tried again.
                // Only a file that keeps failing is given up, so the warning is not repeated every line.
                if (ex is IOException && ++_fileRefusals <= MaximumRefusals) return;
                _fileFailed = true;
                Mod.Log.Warn("WorldEngine could not write " + ProgressPath + ": " + ex.Message);
            }
        }

        /// <summary>
        /// The game's road lane-section cull list as "length/capacity", read through the public
        /// TerrainSystem.GetRoads(), which completes the job that fills it; nothing is written.
        /// </summary>
        public static string CullList(World world) =>
            TryReadCullList(world, out int length, out int capacity, out string error)
                ? length.ToString(CultureInfo.InvariantCulture) + "/" + capacity.ToString(CultureInfo.InvariantCulture)
                : "unreadable (" + error + ")";

        /// <summary>Reads the cull list's length and capacity; false, with the error, when it cannot be read.</summary>
        public static bool TryReadCullList(World world, out int length, out int capacity, out string error)
        {
            try
            {
                var roads = world.GetOrCreateSystemManaged<TerrainSystem>().GetRoads();
                length = roads.Length;
                capacity = roads.Capacity;
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                length = capacity = -1;
                error = ex.Message;
                return false;
            }
        }
    }
}
