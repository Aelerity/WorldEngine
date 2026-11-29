using System;
using Game;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Runs one piece of Import work in the tool phase (<c>SystemUpdatePhase.ToolUpdate</c>) of the
    /// next frame, before the game's <c>ModificationSystem</c>.
    /// <para>
    /// Why (CS2 1.6.4f1, Game.dll read with ilspycmd on 2026-11-11): the main loop runs
    /// <c>ToolSystem</c> (tool phases), then <c>ModificationSystem</c> (Modification1..End, where
    /// <c>Game.Objects.SearchSystem</c> adds new static objects to the search tree that
    /// <c>Game.Rendering.PreCullingSystem</c> culls from), then <c>UIUpdateSystem</c>, and last
    /// <c>PrepareCleanUpSystem</c>, after which <c>CleanUpSystem</c> removes every
    /// <c>Created</c>/<c>Updated</c> tag. An entity created from a UI system therefore loses its
    /// tags before any Modification system sees it: the object exists but is never drawn. Work
    /// queued here runs before the Modification systems of the same frame, as the game's own
    /// tools and the reference mods' tools (ToolUpdate) do.
    /// </para>
    /// </summary>
    public sealed partial class BeforeModificationRunner : GameSystemBase
    {
        private Action? _work;
        private Exception? _error;

        /// <summary>True while queued work has not run yet.</summary>
        public bool Busy => _work != null;

        /// <summary>Queues work for the next tool phase; only one piece at a time.</summary>
        public void Queue(Action work)
        {
            if (_work != null) throw new InvalidOperationException("earlier Import work has not run yet");
            _error = null;
            _work = work ?? throw new ArgumentNullException(nameof(work));
        }

        /// <summary>Throws what the last queued work threw, once.</summary>
        public void ThrowIfFailed()
        {
            Exception? error = _error;
            _error = null;
            if (error != null) throw new InvalidOperationException(error.Message, error);
        }

        /// <summary>Drops queued work that has not run (Import abandoned).</summary>
        public void Clear()
        {
            _work = null;
            _error = null;
        }

        protected override void OnUpdate()
        {
            Action? work = _work;
            if (work == null) return;
            _work = null;
            try { work(); }
            catch (Exception ex) { _error = ex; }
        }
    }
}
