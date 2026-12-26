using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Core;

namespace WorldEngine.Core.Providers.Networking
{
    /// <summary>
    /// How long one download may hold its caller. <see cref="Answer"/> is the total time to get an
    /// answer started, over every server and retry; each try waits at most <see cref="Attempt"/>
    /// for a server to answer, so several servers get a try inside the budget. Once a server is
    /// sending, the answer may keep coming for <see cref="Body"/> as long as no gap between bytes is
    /// longer than <see cref="Stall"/>. So the longest a download can take is Answer plus Body.
    /// </summary>
    public sealed class DownloadBudget
    {
        /// <param name="maximumAttempt">The longest wait for an answer a later try may get: each try that got no answer in time doubles the next try's wait up to this; null keeps every wait at <paramref name="attempt"/>.</param>
        /// <param name="tries">The most tries over every server; null for the provider's retries plus one.</param>
        /// <param name="firstBackoff">
        /// Non-null: each server of a list is scheduled on its own. A busy server (429, 502-504, no
        /// answer in time, failed connection) is left alone for this long, then twice as long after
        /// each further failure (or as long as its Retry-After asks), while the other servers are
        /// asked; a server that rejects the request (400, 404, ...) is not asked again in this
        /// download. Null: the servers are asked in turn and a busy one waits about 2, 5, 10, 20 s.
        /// </param>
        public DownloadBudget(TimeSpan answer, TimeSpan attempt, TimeSpan stall, TimeSpan body, TimeSpan? maximumAttempt = null, int? tries = null, TimeSpan? firstBackoff = null)
        {
            if (answer <= TimeSpan.Zero || attempt <= TimeSpan.Zero || stall <= TimeSpan.Zero || body <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(answer), "Every part of a download budget must be positive.");
            if (maximumAttempt.HasValue && maximumAttempt.Value < attempt) throw new ArgumentOutOfRangeException(nameof(maximumAttempt));
            if (tries.HasValue && tries.Value < 1) throw new ArgumentOutOfRangeException(nameof(tries));
            if (firstBackoff.HasValue && firstBackoff.Value < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(firstBackoff));
            Answer = answer; Attempt = attempt; Stall = stall; Body = body;
            MaximumAttempt = maximumAttempt ?? attempt; Tries = tries; FirstBackoff = firstBackoff;
        }

        public TimeSpan Answer { get; }
        public TimeSpan Attempt { get; }
        public TimeSpan Stall { get; }
        public TimeSpan Body { get; }
        public TimeSpan MaximumAttempt { get; }
        public int? Tries { get; }
        public TimeSpan? FirstBackoff { get; }

        /// <summary>The budget of a download with no budget of its own: about two minutes to get an answer, three more to receive it.</summary>
        public static readonly DownloadBudget Default = new DownloadBudget(TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3));

        /// <summary>
        /// A budget of <paramref name="answer"/> to get an answer, shared out so that at least three
        /// servers get a try (each at most 25 s); the answer may then take twice the budget, at most three minutes.
        /// </summary>
        public static DownloadBudget Within(TimeSpan answer)
        {
            if (answer <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(answer));
            TimeSpan attempt = Min(TimeSpan.FromSeconds(25), TimeSpan.FromTicks(answer.Ticks * 2 / 7));
            return new DownloadBudget(answer, attempt, Min(TimeSpan.FromSeconds(30), attempt), Min(TimeSpan.FromMinutes(3), TimeSpan.FromTicks(answer.Ticks * 2)));
        }

        /// <summary>
        /// The budget for the busy public Overpass servers (ticket #115): <paramref name="answer"/> in
        /// all to get an answer, at most 8 tries, one at a time. The first try waits up to 45 s for
        /// an answer (Overpass computes before it answers), a try after one that got no answer up to
        /// 90 s (less in a short budget); a busy server is asked again after <paramref name="firstBackoff"/>,
        /// then twice as long each time, while the other servers are asked.
        /// </summary>
        public static DownloadBudget ForBusyServers(TimeSpan answer, TimeSpan firstBackoff)
        {
            if (answer <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(answer));
            TimeSpan attempt = Min(TimeSpan.FromSeconds(45), TimeSpan.FromTicks(answer.Ticks * 2 / 7));
            TimeSpan longest = Min(TimeSpan.FromSeconds(90), TimeSpan.FromTicks(answer.Ticks * 3 / 8));
            if (longest < attempt) longest = attempt;
            return new DownloadBudget(answer, attempt, Min(TimeSpan.FromSeconds(30), attempt), Min(TimeSpan.FromMinutes(3), TimeSpan.FromTicks(answer.Ticks * 2)),
                longest, 8, firstBackoff < TimeSpan.Zero ? TimeSpan.Zero : firstBackoff);
        }

        internal static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }

    public enum DownloadAttemptStage
    {
        /// <summary>The request went to the server; no answer yet.</summary>
        Waiting,
        /// <summary>The server is sending its answer.</summary>
        Receiving,
        /// <summary>This try failed; the download may try again.</summary>
        Failed,
        /// <summary>The answer arrived and is in the cache.</summary>
        Succeeded,
        /// <summary>Every server that may still answer is busy: waiting before asking <see cref="DownloadAttempt.Server"/> again (<see cref="DownloadAttempt.Outcome"/> is the wait, such as "5.0 s").</summary>
        Pausing
    }

    /// <summary>What one try of a download is doing, for the progress text and the log.</summary>
    public sealed class DownloadAttempt
    {
        public DownloadAttempt(ProviderRequestIdentity identity, int number, string server, DownloadAttemptStage stage, string outcome, TimeSpan elapsed, long bytes, TimeSpan answerLeft)
        {
            Identity = identity; Number = number; Server = server ?? string.Empty; Stage = stage; Outcome = outcome ?? string.Empty; Elapsed = elapsed; Bytes = bytes; AnswerLeft = answerLeft;
        }

        public ProviderRequestIdentity Identity { get; }
        public int Number { get; }
        /// <summary>The host name of the server tried.</summary>
        public string Server { get; }
        public DownloadAttemptStage Stage { get; }
        /// <summary>Why the try failed, or what arrived.</summary>
        public string Outcome { get; }
        /// <summary>How long this try has taken.</summary>
        public TimeSpan Elapsed { get; }
        public long Bytes { get; }
        /// <summary>What is left of the download's budget for getting an answer.</summary>
        public TimeSpan AnswerLeft { get; }

        public string Describe() =>
            Identity.Provider.ProviderId.Value + "/" + Identity.Provider.DatasetId.Value + " attempt " + Number.ToString(CultureInfo.InvariantCulture) + " " + Server + ": " + Outcome
            + " (" + Seconds(Elapsed) + ")";

        public static string Seconds(TimeSpan t) => t.TotalSeconds.ToString(t.TotalSeconds < 10 ? "0.#" : "0", CultureInfo.InvariantCulture) + " s";
        public static string Megabytes(long bytes) => (bytes / 1048576d).ToString(bytes < 10 * 1048576L ? "0.00" : "0.0", CultureInfo.InvariantCulture) + " MB";
    }

    /// <summary>The answer stopped arriving: no byte for longer than the budget's stall time.</summary>
    internal sealed class DownloadStalledException : Exception
    {
        public DownloadStalledException(string message) : base(message) { }
    }

    /// <summary>The connection failed while the answer was arriving.</summary>
    internal sealed class DownloadReadException : Exception
    {
        public DownloadReadException(string message, Exception inner) : base(message, inner) { }
    }

    internal static class Deadline
    {
        /// <summary>
        /// The task's result, or a <see cref="TimeoutException"/> after <paramref name="limit"/>
        /// even when the task ignores cancellation (a stalled connection on some runtimes): the
        /// task is then abandoned, and its result disposed if it ever arrives.
        /// </summary>
        public static async Task<T> Within<T>(Task<T> task, TimeSpan limit, CancellationTokenSource? cancelOnTimeout, CancellationToken token)
        {
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                Task delay = Task.Delay(limit, wait.Token);
                if (await Task.WhenAny(task, delay).ConfigureAwait(false) == task)
                {
                    wait.Cancel();
                    return await task.ConfigureAwait(false);
                }
            }
            try { cancelOnTimeout?.Cancel(); } catch (ObjectDisposedException) { }
            Abandon(task);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException();
        }

        public static void Abandon<T>(Task<T> task) =>
            task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion) (t.Result as IDisposable)?.Dispose();
                else _ = t.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// The body of an answer read with a guard on every read: a read that brings no byte within the
    /// stall time aborts the answer, even when the runtime's read ignores cancellation.
    /// </summary>
    internal sealed class GuardedStream : Stream
    {
        private readonly Stream _inner;
        private readonly TimeSpan _stall;
        private readonly Action _abort;
        private readonly Action<long> _received;
        private long _bytes;

        private const string Remark = "<remark";
        private readonly bool _checkRemarks;
        private int _matched;

        public GuardedStream(Stream inner, TimeSpan stall, Action abort, Action<long> received, bool checkRemarks = false)
        {
            _checkRemarks = checkRemarks;
            _inner = inner; _stall = stall; _abort = abort; _received = received;
        }

        public long BytesRead => _bytes;

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Task<int> read;
            try { read = _inner.ReadAsync(buffer, offset, count, cancellationToken); }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { throw new DownloadReadException(ex.Message, ex); }
            int n;
            try
            {
                n = await Deadline.Within(read, _stall, null, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _abort();
                throw new DownloadStalledException("the answer stopped for " + DownloadAttempt.Seconds(_stall) + " after " + DownloadAttempt.Megabytes(_bytes));
            }
            catch (OperationCanceledException) { _abort(); throw; }
            catch (Exception ex) { _abort(); throw new DownloadReadException(ex.Message, ex); }
            // Overpass can return HTTP 200 with partial geometry followed by
            // <remark>. Detect it even across reads, before the cache commits.
            if (_checkRemarks)
            {
                for (int i = offset; i < offset + n; i++)
                {
                    _matched = buffer[i] == Remark[_matched] ? _matched + 1 : buffer[i] == Remark[0] ? 1 : 0;
                    if (_matched == Remark.Length)
                        throw new DownloadReadException("incomplete map data", new InvalidDataException("The server returned a partial answer."));
                }
            }
            _bytes += n;
            _received(_bytes);
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _bytes; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}
