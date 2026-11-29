using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Health;

namespace WorldEngine.Core.Providers.RateLimiting
{
    public interface IDelayScheduler { Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken); }
    public sealed class SystemDelayScheduler : IDelayScheduler { public static SystemDelayScheduler Instance { get; } = new SystemDelayScheduler(); private SystemDelayScheduler() { } public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken); }
    public sealed class RateLimitPolicy
    {
        public RateLimitPolicy(int maximumConcurrentRequests, TimeSpan minimumRequestSpacing, int maximumRetries, TimeSpan requestTimeout, long maximumResponseBytes)
        {
            if (maximumConcurrentRequests <= 0) throw new ArgumentOutOfRangeException(nameof(maximumConcurrentRequests)); if (minimumRequestSpacing < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(minimumRequestSpacing)); if (maximumRetries < 0 || maximumRetries > 20) throw new ArgumentOutOfRangeException(nameof(maximumRetries)); if (requestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(requestTimeout)); if (maximumResponseBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumResponseBytes));
            MaximumConcurrentRequests = maximumConcurrentRequests; MinimumRequestSpacing = minimumRequestSpacing; MaximumRetries = maximumRetries; RequestTimeout = requestTimeout; MaximumResponseBytes = maximumResponseBytes;
        }
        public int MaximumConcurrentRequests { get; } public TimeSpan MinimumRequestSpacing { get; } public int MaximumRetries { get; } public TimeSpan RequestTimeout { get; } public long MaximumResponseBytes { get; }
        public string ToCanonicalMetadata() => MaximumConcurrentRequests.ToString(CultureInfo.InvariantCulture) + "," + MinimumRequestSpacing.Ticks.ToString(CultureInfo.InvariantCulture) + "," + MaximumRetries.ToString(CultureInfo.InvariantCulture) + "," + RequestTimeout.Ticks.ToString(CultureInfo.InvariantCulture) + "," + MaximumResponseBytes.ToString(CultureInfo.InvariantCulture);
    }
    public sealed class ProviderRateLimiter : IDisposable
    {
        private readonly SemaphoreSlim _concurrency; private readonly SemaphoreSlim _spacingGate = new SemaphoreSlim(1,1); private readonly IClock _clock; private readonly IDelayScheduler _delay; private readonly TimeSpan _minimumSpacing; private DateTimeOffset? _lastStart; private DateTimeOffset? _externalCooldownUntil;
        public ProviderRateLimiter(RateLimitPolicy policy, IClock clock, IDelayScheduler delay) { _concurrency = new SemaphoreSlim(policy.MaximumConcurrentRequests, policy.MaximumConcurrentRequests); _minimumSpacing = policy.MinimumRequestSpacing; _clock = clock; _delay = delay; }
        public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
        {
            await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await _spacingGate.WaitAsync(cancellationToken).ConfigureAwait(false); try { var now = _clock.UtcNow; var due = now; if (_lastStart.HasValue && _lastStart.Value + _minimumSpacing > due) due = _lastStart.Value + _minimumSpacing; if (_externalCooldownUntil.HasValue && _externalCooldownUntil.Value > due) due = _externalCooldownUntil.Value; if (due > now) await _delay.DelayAsync(due-now, cancellationToken).ConfigureAwait(false); _lastStart = _clock.UtcNow; if (_externalCooldownUntil.HasValue && _clock.UtcNow >= _externalCooldownUntil.Value) _externalCooldownUntil = null; } finally { _spacingGate.Release(); } return new Releaser(_concurrency); }
            catch { _concurrency.Release(); throw; }
        }
        public void ApplyRetryAfter(TimeSpan delay) { if (delay < TimeSpan.Zero) delay = TimeSpan.Zero; var until = _clock.UtcNow + delay; _spacingGate.Wait(); try { if (!_externalCooldownUntil.HasValue || until > _externalCooldownUntil.Value) _externalCooldownUntil = until; } finally { _spacingGate.Release(); } }
        /// <summary>
        /// Nothing to free. A request abandoned by a cancelled place check or Go to search can still hold
        /// or wait for a slot when its download manager is disposed; were the semaphores disposed here it
        /// would end in an ObjectDisposedException nobody observes, which the game shows as a critical error.
        /// </summary>
        public void Dispose() { }
        private sealed class Releaser : IDisposable { private SemaphoreSlim? _s; public Releaser(SemaphoreSlim s) { _s=s; } public void Dispose() { var s = Interlocked.Exchange(ref _s,null); s?.Release(); } }
    }
}
