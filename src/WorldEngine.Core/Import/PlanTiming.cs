using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Ticket #89: a timing line per planning sub-step ("plan Roads / clean-up: 1.2 s"), so a run's log
    /// shows where planning time goes. The log is the request's, set for the plan by
    /// <see cref="ImportPlanner"/> and carried along its awaits and tasks; without it a step costs nothing.
    /// </summary>
    internal static class PlanTiming
    {
        private static readonly AsyncLocal<Action<string>?> Current = new AsyncLocal<Action<string>?>();

        /// <summary>Where the timing lines go for the plan running on this flow (null: nowhere).</summary>
        public static Action<string>? Log { get => Current.Value; set => Current.Value = value; }

        /// <summary>Times a sub-step of a Layer's planning until disposed.</summary>
        public static Step Time(string layer, string step) => new Step(Current.Value, layer, step);

        public readonly struct Step : IDisposable
        {
            private readonly Action<string>? _log;
            private readonly string _what;
            private readonly long _start;

            internal Step(Action<string>? log, string layer, string step)
            {
                _log = log;
                _what = log == null ? string.Empty : "plan " + layer + " / " + step;
                _start = log == null ? 0 : Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                if (_log == null) return;
                double seconds = (Stopwatch.GetTimestamp() - _start) / (double)Stopwatch.Frequency;
                _log(_what + ": " + seconds.ToString("0.00", CultureInfo.InvariantCulture) + " s");
            }
        }
    }
}
