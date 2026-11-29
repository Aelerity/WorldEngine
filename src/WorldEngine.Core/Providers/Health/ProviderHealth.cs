using System;
using System.Collections.Concurrent;
using WorldEngine.Core.Providers.Core;
namespace WorldEngine.Core.Providers.Health
{
    public interface IClock { DateTimeOffset UtcNow { get; } }
    public sealed class SystemClock : IClock { public static SystemClock Instance { get; } = new SystemClock(); private SystemClock(){} public DateTimeOffset UtcNow => DateTimeOffset.UtcNow; }
    public enum ProviderHealthState { Unknown, Healthy, Degraded, Cooldown, Unavailable }
    public enum ProviderFailureSignal { Timeout, TransientHttp, RateLimited, Authentication, PermanentHttp }
    public sealed class ProviderHealthSnapshot { public ProviderHealthSnapshot(ProviderHealthState state,int consecutiveFailures,DateTimeOffset? cooldownUntil){State=state;ConsecutiveFailures=consecutiveFailures;CooldownUntil=cooldownUntil;} public ProviderHealthState State{get;} public int ConsecutiveFailures{get;} public DateTimeOffset? CooldownUntil{get;} }
    internal sealed class ProviderHealthEntry { public ProviderHealthState State; public int ConsecutiveFailures; public DateTimeOffset? CooldownUntil; }
    public sealed class ProviderHealthMonitor
    {
        private readonly IClock _clock; private readonly ConcurrentDictionary<string,ProviderHealthEntry> _entries = new ConcurrentDictionary<string,ProviderHealthEntry>(StringComparer.Ordinal);
        public ProviderHealthMonitor(IClock clock){_clock=clock??throw new ArgumentNullException(nameof(clock));}
        public ProviderHealthSnapshot Get(ProviderId id){ if(id==null)throw new ArgumentNullException(nameof(id)); if(!_entries.TryGetValue(id.Value,out var e))return new ProviderHealthSnapshot(ProviderHealthState.Unknown,0,null); lock(e){Refresh(e);return new ProviderHealthSnapshot(e.State,e.ConsecutiveFailures,e.CooldownUntil);} }
        public void ReportSuccess(ProviderId id){var e=Entry(id);lock(e){e.State=ProviderHealthState.Healthy;e.ConsecutiveFailures=0;e.CooldownUntil=null;}}
        public void ReportFailure(ProviderId id,ProviderFailureSignal signal,TimeSpan? retryAfter=null){var e=Entry(id);lock(e){e.ConsecutiveFailures++; if(signal==ProviderFailureSignal.Authentication||signal==ProviderFailureSignal.PermanentHttp){e.State=ProviderHealthState.Unavailable;e.CooldownUntil=null;return;} if(signal==ProviderFailureSignal.RateLimited||retryAfter.HasValue){var d=retryAfter.GetValueOrDefault(TimeSpan.FromSeconds(30));if(d<TimeSpan.Zero)d=TimeSpan.Zero;e.State=ProviderHealthState.Cooldown;e.CooldownUntil=_clock.UtcNow+d;return;} e.State=e.ConsecutiveFailures>=3?ProviderHealthState.Cooldown:ProviderHealthState.Degraded;if(e.State==ProviderHealthState.Cooldown)e.CooldownUntil=_clock.UtcNow+TimeSpan.FromSeconds(30);}}
        private ProviderHealthEntry Entry(ProviderId id){if(id==null)throw new ArgumentNullException(nameof(id));return _entries.GetOrAdd(id.Value,_=>new ProviderHealthEntry{State=ProviderHealthState.Unknown});}
        private void Refresh(ProviderHealthEntry e){if(e.State==ProviderHealthState.Cooldown&&e.CooldownUntil.HasValue&&_clock.UtcNow>=e.CooldownUntil.Value){e.State=e.ConsecutiveFailures>0?ProviderHealthState.Degraded:ProviderHealthState.Unknown;e.CooldownUntil=null;}}
    }
}
