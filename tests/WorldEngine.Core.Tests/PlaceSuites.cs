using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Which place-level suites ran and which were skipped for a missing recording, so that a run
    /// without recordings cannot pass unnoticed. The runner prints the summary at the end; with
    /// WORLDENGINE_REQUIRE_RECORDINGS=1 any skipped suite fails the run.
    /// </summary>
    internal static class PlaceSuites
    {
        private static readonly List<string> _ran = new List<string>();
        private static readonly List<string> _skipped = new List<string>();

        public static bool RecordingsRequired => Environment.GetEnvironmentVariable("WORLDENGINE_REQUIRE_RECORDINGS") == "1";

        public static IReadOnlyList<string> Skipped => _skipped;

        /// <summary>Records that a place-level suite ran; returns its check count.</summary>
        public static int Ran(string suite, int checks)
        {
            lock (_ran) if (!_ran.Contains(suite)) _ran.Add(suite);
            return checks;
        }

        /// <summary>
        /// Records and prints that a place-level suite was skipped; returns 0 checks. A suite whose
        /// recording exists but lacks the data it needs (for example roads) calls this itself.
        /// </summary>
        public static int Skip(string suite, TestPlace place, string what = "recording", string? recordingLayer = null)
        {
            string recordArgs = place.Name + (recordingLayer == null ? string.Empty : " " + recordingLayer);
            Console.WriteLine("SKIP " + suite + ": no " + what + " at " + TestPlaces.RecordingFolder(place, recordingLayer)
                + ". Record it with: dotnet run --project tests/WorldEngine.Core.Tests -c Release -- record " + recordArgs);
            lock (_ran) _ran.Remove(suite);
            lock (_skipped) if (!_skipped.Contains(suite)) _skipped.Add(suite);
            return 0;
        }

        /// <summary>Prints the summary; false when recordings are required and a suite was skipped.</summary>
        public static bool Report()
        {
            Console.WriteLine("Place-level suites ran (" + _ran.Count + "): " + (_ran.Count == 0 ? "none" : string.Join(", ", _ran)));
            Console.WriteLine("Place-level suites skipped (" + _skipped.Count + "): " + (_skipped.Count == 0 ? "none" : string.Join(", ", _skipped)));
            if (_skipped.Count == 0 || !RecordingsRequired) return true;
            Console.Error.WriteLine("WORLDENGINE_REQUIRE_RECORDINGS=1 and " + _skipped.Count + " place-level suites were skipped: FAIL");
            return false;
        }
    }
}
