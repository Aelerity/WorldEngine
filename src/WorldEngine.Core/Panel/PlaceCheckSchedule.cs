using System;

namespace WorldEngine.Core.Panel
{
    /// <summary>What the Mod does with the place check this frame.</summary>
    public enum PlaceCheckStep
    {
        Wait,
        /// <summary>Cancel the running check and drop the shown result: the place changed, or an Import started.</summary>
        Cancel,
        /// <summary>Start a check of the current place off the main thread.</summary>
        Start,
    }

    /// <summary>
    /// When the automatic place check (ticket #92) starts and is cancelled. A place is checked once
    /// it stayed the same for <see cref="Settle"/>, so typed coordinates are not checked keystroke by
    /// keystroke; another place cancels the running check at once. The check runs only while a place
    /// is being chosen: an Import starting cancels it, and it starts again when the panel is back to
    /// choosing. Generate never waits for it.
    /// </summary>
    public sealed class PlaceCheckSchedule
    {
        /// <summary>How long a place must stay the same before it is checked.</summary>
        public static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

        private enum State { NotStarted, Running, Finished }

        private string? _place;
        private DateTime _since;
        private State _state;

        /// <summary>Called every frame with the <see cref="Import.PlaceCheck.Key"/> shown and whether a place is being chosen.</summary>
        public PlaceCheckStep Next(string place, bool choosing, DateTime now)
        {
            if (place != _place)
            {
                _place = place;
                _since = now;
                _state = State.NotStarted;
                return PlaceCheckStep.Cancel;
            }
            if (!choosing)
            {
                if (_state != State.Running) return PlaceCheckStep.Wait;
                _state = State.NotStarted;
                return PlaceCheckStep.Cancel;
            }
            if (_state != State.NotStarted || now - _since < Settle) return PlaceCheckStep.Wait;
            _state = State.Running;
            return PlaceCheckStep.Start;
        }

        /// <summary>The started check ended with a result, which stays until the place changes.</summary>
        public void Finished()
        {
            if (_state == State.Running) _state = State.Finished;
        }

        /// <summary>Forgets the place (a map is loading), so it is checked again.</summary>
        public void Forget() => _place = null;
    }
}
