using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The frame protocol between the Mod's road tool and the game's tool output (ticket #83, after
    /// the crash of build ae0c469a in ApplyObjectsSystem's job writing a ToolOutputBarrier command
    /// buffer). In one game frame (Game.dll 1.6.4f1: SystemOrder, ToolSystem.OnUpdate,
    /// ToolOutputSystem, SafeCommandBufferSystem) the tool updates in ToolUpdate, ToolOutputSystem
    /// then runs the ApplyTool phase (ApplyNetSystem, ApplyObjectsSystem) or the ClearTool phase
    /// (ToolClearSystem) as the tool's applyMode says, and ToolOutputBarrier completes their jobs and
    /// plays their command buffers back; no ToolOutputBarrier buffer can be created again before the
    /// next frame's AllowBarrier. ModificationSystem and the frame's clean-up follow. An apply or a
    /// clear is therefore over at the end of the frame it was asked in (<see cref="GameFrames"/> = 1);
    /// the Mod waits one frame more (<see cref="SettleFrames"/>) and until no live temporary edge is
    /// left before it emits or destroys anything again, and asks one output at a time.
    /// </summary>
    public sealed class ToolOutputGuard
    {
        /// <summary>What the Mod asked the game's tool output to do.</summary>
        public enum Output { Apply, Clear }

        /// <summary>Frames the game needs: the asking frame ends with the output played back.</summary>
        public const int GameFrames = 1;

        /// <summary>Frames from an output to the next definitions or destruction: the game's, plus one.</summary>
        public const int SettleFrames = GameFrames + 1;

        private readonly List<int> _waits = new List<int>();
        private int _applies, _clears, _long, _timedOut;

        public bool Pending { get; private set; }

        /// <summary>The output pending (or last finished).</summary>
        public Output Kind { get; private set; }

        /// <summary>Frames since the pending output was asked.</summary>
        public int FramesWaited { get; private set; }

        /// <summary>Frames the last output took to settle; whether that was longer than <see cref="SettleFrames"/>; whether it timed out.</summary>
        public int LastWait { get; private set; }
        public bool LastWaitLong => LastWait > SettleFrames;
        public bool LastTimedOut { get; private set; }

        /// <summary>
        /// The frame the Mod sets applyMode to Apply or Clear and the game's ToolOutputSystem reads it
        /// (this tool is the one it reads). Never while an output is unfinished.
        /// </summary>
        public void Requested(Output kind)
        {
            if (Pending) throw new InvalidOperationException("the game's " + Kind + " has not finished yet");
            Pending = true;
            Kind = kind;
            FramesWaited = 0;
            if (kind == Output.Apply) _applies++; else _clears++;
        }

        /// <summary>
        /// Called once in each later frame, before anything is emitted or destroyed: true once
        /// <see cref="SettleFrames"/> have passed and no live temporary edge is left (or
        /// <paramref name="timeoutFrames"/> have passed). True at once when nothing is pending.
        /// </summary>
        public bool Settled(bool previewLeft, int timeoutFrames)
        {
            if (!Pending) return true;
            FramesWaited++;
            if (FramesWaited < SettleFrames) return false;
            bool timedOut = previewLeft && FramesWaited >= timeoutFrames;
            if (previewLeft && !timedOut) return false;
            Pending = false;
            LastWait = FramesWaited;
            LastTimedOut = timedOut;
            _waits.Add(FramesWaited);
            if (LastWaitLong) _long++;
            if (timedOut) _timedOut++;
            return true;
        }

        /// <summary>
        /// Drops the counts, for a new Layer. An output still pending stays pending: a Layer that
        /// ended in the frame it asked one waits for it before its successor emits anything.
        /// </summary>
        public void Clear()
        {
            _waits.Clear();
            _applies = 0; _clears = 0; _long = 0; _timedOut = 0;
            LastWait = 0; LastTimedOut = false;
        }

        public string Summary(string layer)
        {
            string line = layer + " tool output guard: " + _applies + " applies, " + _clears + " clears";
            if (_waits.Count == 0) return line;
            List<int> sorted = _waits.OrderBy(w => w).ToList();
            return line + "; frames from each to the next batch: " + sorted[0] + " to " + sorted[sorted.Count - 1] + " (median " + sorted[(sorted.Count - 1) / 2] + "); "
                + _long + " waited longer than the " + SettleFrames + " the game's order needs, " + _timedOut + " timed out";
        }
    }
}
