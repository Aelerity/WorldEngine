using System;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The frame protocol between the Mod's road tool and the game's tool output (ticket #83, the
    /// crash of build ae0c469a): an apply or a clear runs in the frame it is asked (ToolOutputSystem,
    /// then ToolOutputBarrier plays back), so nothing is emitted or destroyed before the frame after
    /// it, plus one; one output at a time.
    /// </summary>
    internal static class ToolOutputGuardTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += NothingAskedNeverWaits();
            checks += TheNextBatchWaitsTheGamesFrameAndOneMore();
            checks += ALivePreviewKeepsItWaiting();
            checks += ATimeoutReleasesIt();
            checks += AnOutputIsNeverAskedWhileOneIsUnfinished();
            checks += TheSummaryCountsTheWaits();
            Console.WriteLine("Tool output guard tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int NothingAskedNeverWaits()
        {
            var guard = new ToolOutputGuard();
            Check(!guard.Pending, "a new guard has nothing pending");
            Check(guard.Settled(previewLeft: false, timeoutFrames: 300), "with nothing asked the next batch may go");
            Check(guard.Settled(previewLeft: true, timeoutFrames: 300), "a preview of its own does not hold it when nothing was asked");
            return 3;
        }

        private static int TheNextBatchWaitsTheGamesFrameAndOneMore()
        {
            Check(ToolOutputGuard.SettleFrames == ToolOutputGuard.GameFrames + 1 && ToolOutputGuard.GameFrames == 1, "the game finishes in the asking frame; one frame more");
            foreach (ToolOutputGuard.Output kind in new[] { ToolOutputGuard.Output.Apply, ToolOutputGuard.Output.Clear })
            {
                var guard = new ToolOutputGuard();
                guard.Requested(kind);
                Check(guard.Pending, kind + " is pending once asked");
                Check(!guard.Settled(false, 300), kind + ": the frame after it is not enough");
                Check(guard.Settled(false, 300), kind + ": the second frame after it is");
                Check(guard.LastWait == 2 && !guard.LastWaitLong, kind + ": two frames, not a long wait");
            }
            return 9;
        }

        private static int ALivePreviewKeepsItWaiting()
        {
            var guard = new ToolOutputGuard();
            guard.Requested(ToolOutputGuard.Output.Apply);
            for (int i = 0; i < 4; i++) Check(!guard.Settled(previewLeft: true, timeoutFrames: 300), "temporary edges left: still waiting");
            Check(guard.FramesWaited == 4, "frames waited so far");
            Check(guard.Settled(previewLeft: false, timeoutFrames: 300), "the preview gone: the next batch may go");
            Check(guard.LastWait == 5 && guard.LastWaitLong && guard.LastTimedOut == false, "five frames, a long wait");
            return 7;
        }

        private static int ATimeoutReleasesIt()
        {
            var guard = new ToolOutputGuard();
            guard.Requested(ToolOutputGuard.Output.Apply);
            int frames = 0;
            while (!guard.Settled(previewLeft: true, timeoutFrames: 10)) frames++;
            Check(frames == 9 && guard.LastWait == 10 && guard.LastTimedOut, "released after the timeout");
            guard.Requested(ToolOutputGuard.Output.Clear);
            Check(!guard.Settled(previewLeft: true, timeoutFrames: 1), "never before the game's frame and one more, timeout or not");
            Check(guard.Settled(previewLeft: true, timeoutFrames: 1), "then the timeout counts");
            return 3;
        }

        private static int AnOutputIsNeverAskedWhileOneIsUnfinished()
        {
            var guard = new ToolOutputGuard();
            guard.Requested(ToolOutputGuard.Output.Apply);
            bool threw = false;
            try { guard.Requested(ToolOutputGuard.Output.Clear); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "a clear asked while the apply is unfinished is refused");
            guard.Settled(false, 300);
            guard.Settled(false, 300);
            guard.Requested(ToolOutputGuard.Output.Clear);
            Check(guard.Pending, "after it settled the next output may be asked");
            guard.Clear();
            Check(guard.Pending && !guard.Settled(false, 300), "a new Layer still waits for the clear its predecessor asked");
            return 3;
        }

        private static int TheSummaryCountsTheWaits()
        {
            var guard = new ToolOutputGuard();
            guard.Requested(ToolOutputGuard.Output.Apply); guard.Settled(false, 300); guard.Settled(false, 300);
            guard.Requested(ToolOutputGuard.Output.Apply); guard.Settled(true, 300); guard.Settled(true, 300); guard.Settled(false, 300);
            guard.Requested(ToolOutputGuard.Output.Clear); guard.Settled(false, 300); guard.Settled(false, 300);
            string line = guard.Summary("roads");
            Check(line == "roads tool output guard: 2 applies, 1 clears; frames from each to the next batch: 2 to 3 (median 2); 1 waited longer than the 2 the game's order needs, 0 timed out", line);
            guard.Clear();
            Check(guard.Summary("roads") == "roads tool output guard: 0 applies, 0 clears", guard.Summary("roads"));
            return 2;
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Tool output guard: " + message);
        }
    }
}
