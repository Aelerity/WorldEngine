using System;using System.Collections.Concurrent;using System.Globalization;using System.IO;using System.Net;using System.Net.Http;using System.Threading;using System.Threading.Tasks;using WorldEngine.Core.Providers.Provenance;using WorldEngine.Core.Providers.Caching;using WorldEngine.Core.Providers.Core;using WorldEngine.Core.Providers.Credentials;using WorldEngine.Core.Providers.Health;using WorldEngine.Core.Providers.RateLimiting;
namespace WorldEngine.Core.Providers.Networking
{
    public enum AcquisitionFailureKind{None,NoProvider,OutsideCoverage,CredentialMissing,AuthenticationRejected,RateLimited,Timeout,Cancelled,TransientNetwork,PermanentHttp,ResponseTooLarge,CacheCorruption,ContentIntegrity}
    public sealed class AcquisitionFailure{public AcquisitionFailure(AcquisitionFailureKind kind,string diagnostic){Kind=kind;Diagnostic=diagnostic??string.Empty;}public AcquisitionFailureKind Kind{get;}public string Diagnostic{get;}public bool FallbackSafe=>Kind==AcquisitionFailureKind.Timeout||Kind==AcquisitionFailureKind.TransientNetwork||Kind==AcquisitionFailureKind.RateLimited||Kind==AcquisitionFailureKind.CredentialMissing;}
    public sealed class DownloadRequestSpec
    {
        private readonly Func<string?,int,HttpRequestMessage> _factory;public DownloadRequestSpec(ProviderRequestIdentity identity,Func<string?,HttpRequestMessage> factory,bool allowInsecureTransportForTests=false):this(identity,(secret,attempt)=>factory(secret),allowInsecureTransportForTests){}public DownloadRequestSpec(ProviderRequestIdentity identity,Func<string?,int,HttpRequestMessage> factory,bool allowInsecureTransportForTests=false){Identity=identity??throw new ArgumentNullException(nameof(identity));_factory=factory??throw new ArgumentNullException(nameof(factory));AllowInsecureTransportForTests=allowInsecureTransportForTests;}public ProviderRequestIdentity Identity{get;}public bool AllowInsecureTransportForTests{get;}
        /// <summary>How long this download may take; null for <see cref="DownloadBudget.Default"/> (or the downloader's own default).</summary>
        public DownloadBudget? Budget{get;set;}
        /// <summary>Told what each try is doing (server, waiting, receiving, failed), for a progress text.</summary>
        public Action<DownloadAttempt>? Watch{get;set;}
        /// <summary>
        /// A request that any of several servers can answer (the public Overpass servers). The
        /// downloader picks the order: the server that last answered first, servers not yet tried
        /// in the listed order, then the ones that failed, longest ago first; each try goes to the next.
        /// </summary>
        public DownloadRequestSpec(ProviderRequestIdentity identity,System.Collections.Generic.IReadOnlyList<Uri> servers,Func<Uri,HttpRequestMessage> factory):this(identity,(secret,attempt)=>factory(servers[(attempt-1)%servers.Count])){if(servers==null||servers.Count==0)throw new ArgumentException("At least one server is required.",nameof(servers));Servers=servers;_toServer=factory;}
        private readonly Func<Uri,HttpRequestMessage>? _toServer;
        /// <summary>The servers that can answer this request, or empty when the factory picks the address itself.</summary>
        public System.Collections.Generic.IReadOnlyList<Uri> Servers{get;}=Array.Empty<Uri>();
        internal DownloadRequestSpec WithServer(Uri server) =>
            new DownloadRequestSpec(Identity, new[] { server }, _toServer ?? throw new InvalidOperationException())
            { Budget = Budget, Watch = Watch };

        internal HttpRequestMessage Build(string? secret,int attempt,Uri? server=null){if(attempt<1)throw new ArgumentOutOfRangeException(nameof(attempt));var m=(server!=null&&_toServer!=null?_toServer(server):_factory(secret,attempt))??throw new InvalidOperationException("Request factory returned null.");if(m.RequestUri==null){m.Dispose();throw new InvalidOperationException("Request URI required.");}if(!AllowInsecureTransportForTests&&!string.Equals(m.RequestUri.Scheme,Uri.UriSchemeHttps,StringComparison.OrdinalIgnoreCase)){m.Dispose();throw new InvalidOperationException("Production provider requests require HTTPS.");}return m;}public override string ToString()=>Identity.CanonicalMetadata;
    }
    public sealed class AcquisitionResult
    {
        private AcquisitionResult(bool success,ProviderRequestIdentity identity,CacheEntry? entry,bool fromCache,bool recovered,int attempts,HttpStatusCode? status,AcquisitionFailure? failure){Success=success;Identity=identity;CacheEntry=entry;FromCache=fromCache;RecoveredFromCorruptCache=recovered;TransportAttempts=attempts;StatusCode=status;Failure=failure;}public bool Success{get;}public ProviderRequestIdentity Identity{get;}public CacheEntry? CacheEntry{get;}public bool FromCache{get;}public bool RecoveredFromCorruptCache{get;}public int TransportAttempts{get;}public HttpStatusCode? StatusCode{get;}public AcquisitionFailure? Failure{get;}
        public static AcquisitionResult Cached(ProviderRequestIdentity i,CacheEntry e)=>new AcquisitionResult(true,i,e,true,false,0,HttpStatusCode.OK,null);public static AcquisitionResult Downloaded(ProviderRequestIdentity i,CacheEntry e,int a,HttpStatusCode s,bool recovered)=>new AcquisitionResult(true,i,e,false,recovered,a,s,null);public static AcquisitionResult Failed(ProviderRequestIdentity i,int a,HttpStatusCode? s,AcquisitionFailure f,bool recovered=false)=>new AcquisitionResult(false,i,null,false,recovered,a,s,f);
        public SourceProvenanceRecord ToProvenanceRecord(string sourceVersionMetadata=""){if(!Success||CacheEntry==null)throw new InvalidOperationException("Successful content required.");return new SourceProvenanceRecord(Identity.Provider.ProviderId.Value,Identity.Provider.DatasetId.Value,Identity.Provider.DatasetVersion,Identity.StableResourceIdentity,Identity.RequestKey,CacheEntry.ContentSha256,Identity.Provider.License,sourceVersionMetadata);}
    }
    public sealed class DownloadManager:IDisposable
    {
        private readonly HttpClient _http;private readonly ContentAddressedCache _cache;private readonly ICredentialStore _credentials;private readonly ProviderHealthMonitor _health;private readonly IClock _clock;private readonly IDelayScheduler _delay;private readonly ConcurrentDictionary<string,ProviderRateLimiter> _limiters=new ConcurrentDictionary<string,ProviderRateLimiter>(StringComparer.Ordinal);private readonly ConcurrentDictionary<string,Lazy<Task<AcquisitionResult>>> _inflight=new ConcurrentDictionary<string,Lazy<Task<AcquisitionResult>>>(StringComparer.Ordinal);private bool _disposed;
        public DownloadManager(HttpClient http,ContentAddressedCache cache,ICredentialStore credentials,ProviderHealthMonitor health,IClock clock,IDelayScheduler delay){_http=http;_cache=cache;_credentials=credentials;_health=health;_clock=clock;_delay=delay;}
        internal CacheRetention? Retention { get; set; }
        public async Task<AcquisitionResult> AcquireAsync(DownloadRequestSpec request,CancellationToken callerToken){if(_disposed)throw new ObjectDisposedException(nameof(DownloadManager));if(callerToken.IsCancellationRequested)throw new OperationCanceledException(callerToken);var lookup=await _cache.TryGetAsync(request.Identity,callerToken).ConfigureAwait(false);if(lookup.Hit)return AcquisitionResult.Cached(request.Identity,lookup.Entry!);var lazy=_inflight.GetOrAdd(request.Identity.RequestKey,_=>new Lazy<Task<AcquisitionResult>>(()=>AcquireUncached(request,lookup.Corrupted,CancellationToken.None),LazyThreadSafetyMode.ExecutionAndPublication));try{return await AwaitWithCancellation(lazy.Value,callerToken).ConfigureAwait(false);}finally{if(lazy.IsValueCreated&&lazy.Value.IsCompleted)_inflight.TryRemove(request.Identity.RequestKey,out _);}}
        /// <summary>
        /// Downloads the request again even when the cache holds an answer, and saves the new answer
        /// over the old one; on failure the cache is left as it was. Within the request's budget.
        /// </summary>
        public async Task<AcquisitionResult> RefreshAsync(DownloadRequestSpec request,CancellationToken callerToken){if(_disposed)throw new ObjectDisposedException(nameof(DownloadManager));
if(callerToken.IsCancellationRequested)throw new OperationCanceledException(callerToken);
var lazy=_inflight.GetOrAdd(request.Identity.RequestKey,_=>new Lazy<Task<AcquisitionResult>>(()=>AcquireUncached(request,false,CancellationToken.None),LazyThreadSafetyMode.ExecutionAndPublication));
try{return await AwaitWithCancellation(lazy.Value,callerToken).ConfigureAwait(false);
}finally{if(lazy.IsValueCreated&&lazy.Value.IsCompleted)_inflight.TryRemove(request.Identity.RequestKey,out _);
}}
        /// <summary>The budget of a request that has none of its own.</summary>
        public DownloadBudget DefaultBudget{get;set;}=DownloadBudget.Default;
        /// <summary>Told the outcome of every try of every download (server, outcome, duration), for the Import log.</summary>
        public Action<DownloadAttempt>? AttemptFinished{get;set;}

        // Tries the servers in turn until one answers, the provider's retries are spent, or the
        // budget for an answer is spent. Each try waits at most the budget's attempt time (and the
        // provider's request timeout) for an answer; an answer that stops arriving fails its try.
        internal async Task<AcquisitionResult> AcquireUncached(DownloadRequestSpec request,bool recovered,CancellationToken ct,bool singleAttempt=false)
        {
            // The caller can stop waiting before a shared download finishes. Protect
            // the writer through both blob and index publication in that case.
            using var writer = Retention?.Begin(_cache.Root);
            var p=request.Identity.Provider;
            string? secret=null;
            if(p.CredentialRequirement.Required)
            {
                secret=await _credentials.GetSecretAsync(p.CredentialRequirement.Reference!,ct).ConfigureAwait(false);
                if(secret==null)return AcquisitionResult.Failed(request.Identity,0,null,new AcquisitionFailure(AcquisitionFailureKind.CredentialMissing,"Required credential unavailable for "+p.CredentialRequirement.Reference!.Value),recovered);
            }
            var limiter=_limiters.GetOrAdd(p.ProviderId.Value,_=>new ProviderRateLimiter(p.RateLimitPolicy,_clock,_delay));
            DownloadBudget budget=request.Budget??DefaultBudget;
            if(!singleAttempt && budget.FirstBackoff.HasValue)return await AcquireScheduled(request,secret,limiter,budget,recovered,ct).ConfigureAwait(false);
            var clock=new Spent();
            int max=singleAttempt ? 1 : p.RateLimitPolicy.MaximumRetries+1;
            var tries=new System.Collections.Generic.List<string>();
            AcquisitionResult? last=null;
            Uri[] order=Rank(request.Servers);
            int backoffs=0;
            for(int attempt=1;attempt<=max;attempt++)
            {
                TimeSpan left=budget.Answer-clock.Elapsed;
                if(left<=TimeSpan.Zero)break;
                Uri? server=order.Length==0?null:order[(attempt-1)%order.Length];
                Try t=await TryOnce(request,secret,attempt,server,limiter,budget,left,clock,recovered,ct,budget.Attempt,false).ConfigureAwait(false);
                if(t.Outcome.Length>0&&!string.IsNullOrEmpty(t.Server))tries.Add(t.Server+" "+t.Outcome);
                if(t.Final)return t.Result!;
                last=t.Result;
                if(attempt>=max)break;
                if(t.Busy)
                {
                    // A busy server (429, 502-504, no answer in time) usually clears within tens of
                    // seconds: wait longer before each new try of the same server, as long as its
                    // Retry-After asks. The next server of a list is a different server: no wait.
                    if(order.Length>1&&attempt<order.Length)continue;
                    TimeSpan pause=Backoff(backoffs++);
                    if(t.RetryAfter>pause)pause=t.RetryAfter;
                    // A wait that would use up the budget cannot end in an answer: fail now.
                    if(pause>=budget.Answer-clock.Elapsed)break;
                    await clock.Pause(_delay,pause,ct).ConfigureAwait(false);
                }
                else if(t.Delay>TimeSpan.Zero)
                {
                    TimeSpan pause=DownloadBudget.Min(t.Delay,budget.Answer-clock.Elapsed);
                    if(pause>TimeSpan.Zero)await clock.Pause(_delay,pause,ct).ConfigureAwait(false);
                }
            }
            return Exhausted(request,budget,clock,tries,last,recovered);
        }

        private static AcquisitionResult Exhausted(DownloadRequestSpec request,DownloadBudget budget,Spent clock,System.Collections.Generic.List<string> tries,AcquisitionResult? last,bool recovered)
        {
            string summary=tries.Count==0?string.Empty:" (tried: "+string.Join("; ",tries)+")";
            if(last==null||clock.Elapsed>=budget.Answer||last.Failure!.Kind==AcquisitionFailureKind.Timeout)
                return AcquisitionResult.Failed(request.Identity,last?.TransportAttempts??0,last?.StatusCode,new AcquisitionFailure(AcquisitionFailureKind.Timeout,
                    "no server answered within "+DownloadAttempt.Seconds(budget.Answer)+summary),recovered);
            return AcquisitionResult.Failed(request.Identity,last.TransportAttempts,last.StatusCode,new AcquisitionFailure(last.Failure!.Kind,last.Failure.Diagnostic+summary),recovered);
        }

        // Ticket #115, for busy servers (the public Overpass servers): each server is scheduled on its
        // own. The next try goes to the server that may be asked soonest (listed order on a tie); a
        // server that failed is left alone for the budget's first backoff, doubling with each further
        // failure (or as long as its Retry-After asks); one that rejected the request is not asked
        // again. When every server is resting, the download waits for the first to be ready, unless
        // that wait would use up the budget. A try that got no answer in time doubles the next try's
        // wait for an answer, up to the budget's maximum. At most the budget's tries, one at a time.
        private async Task<AcquisitionResult> AcquireScheduled(DownloadRequestSpec request,string? secret,ProviderRateLimiter limiter,DownloadBudget budget,bool recovered,CancellationToken ct)
        {
            var clock=new Spent();
            int max=budget.Tries??request.Identity.Provider.RateLimitPolicy.MaximumRetries+1;
            Uri[] ranked=Rank(request.Servers);
            Uri?[] order=ranked.Length==0?new Uri?[]{null}:ranked;
            var ready=new TimeSpan[order.Length];var failures=new int[order.Length];var rejected=new bool[order.Length];
            bool firstRateLimited=false;
            TimeSpan wait=budget.Attempt;
            var tries=new System.Collections.Generic.List<string>();
            AcquisitionResult? last=null;
            for(int attempt=1;attempt<=max;attempt++)
            {
                int pick=-1;
                for(int i=0;i<order.Length;i++)if(!rejected[i]&&(pick<0||ready[i]<ready[pick]))pick=i;
                if(pick<0)break;
                // Fast mirror errors can exhaust every try during the leading server's
                // 429 cooldown. Give it one retry within the same time and attempt limits.
                if(attempt==max && firstRateLimited && failures[0]==1 && failures[pick]>0
                    && ready[0]+budget.Attempt<=budget.Answer)pick=0;
                TimeSpan rest=ready[pick]-clock.Elapsed;
                if(rest>TimeSpan.Zero)
                {
                    if(rest>=budget.Answer-clock.Elapsed)break;
                    string host=order[pick]?.Host??string.Empty;
                    var note=new DownloadAttempt(request.Identity,attempt,host,DownloadAttemptStage.Pausing,DownloadAttempt.Seconds(rest),TimeSpan.Zero,0,budget.Answer-clock.Elapsed);
                    try{request.Watch?.Invoke(note);}catch(Exception){}
                    await clock.Pause(_delay,rest,ct).ConfigureAwait(false);
                }
                TimeSpan left=budget.Answer-clock.Elapsed;
                if(left<=TimeSpan.Zero)break;
                Try t=await TryOnce(request,secret,attempt,order[pick],limiter,budget,left,clock,recovered,ct,wait,true).ConfigureAwait(false);
                if(t.Outcome.Length>0&&!string.IsNullOrEmpty(t.Server))tries.Add(t.Server+" "+t.Outcome);
                if(t.Final&&!(t.Rejected&&order.Length>1))return t.Result!;
                last=t.Result;
                if(t.Rejected){rejected[pick]=true;continue;}
                if(attempt==1)firstRateLimited=t.Result?.StatusCode==(HttpStatusCode)429;
                if(t.NoAnswer)wait=DownloadBudget.Min(budget.MaximumAttempt,wait+wait);
                TimeSpan back=Doubling(budget.FirstBackoff!.Value,failures[pick]++);
                if(t.RetryAfter>back)back=t.RetryAfter;
                ready[pick]=clock.Elapsed+back;
            }
            return Exhausted(request,budget,clock,tries,last,recovered);
        }

        /// <summary><paramref name="first"/> doubled for each earlier failure (at most 16 times as long), 20 % shorter or longer at random.</summary>
        internal static TimeSpan Doubling(TimeSpan first,int previous)
        {
            double jitter;
            lock(Jitter)jitter=0.8+0.4*Jitter.NextDouble();
            return TimeSpan.FromTicks((long)(first.Ticks*(double)(1<<Math.Min(previous,4))*jitter));
        }

        private struct Try
        {
            public bool Final;public AcquisitionResult? Result;public TimeSpan Delay;public string Server;public string Outcome;
            /// <summary>The server refused this request (400, 404, 401, ...): asking it again will not help.</summary>
            public bool Rejected;
            /// <summary>The server sent no answer within the try's wait.</summary>
            public bool NoAnswer;
            /// <summary>The server was busy or slow (429, 502-504, no answer in time): back off before asking it again.</summary>
            public bool Busy;
            /// <summary>How long the server asked to be left alone (Retry-After), or zero.</summary>
            public TimeSpan RetryAfter;
        }

        /// <summary>
        /// The wait before the next try of a busy server: about 2, 5, 10, then 20 s for every further
        /// try, each 20 % shorter or longer at random so that several clients do not return together.
        /// </summary>
        internal static TimeSpan Backoff(int previous)
        {
            double seconds=previous<BackoffSeconds.Length?BackoffSeconds[previous]:BackoffSeconds[BackoffSeconds.Length-1];
            double jitter;
            lock(Jitter)jitter=0.8+0.4*Jitter.NextDouble();
            return TimeSpan.FromSeconds(seconds*jitter);
        }
        private static readonly double[] BackoffSeconds={2,5,10,20};
        private static readonly Random Jitter=new Random();

        // The time a download has used against its budget: the time it really took, with each pause
        // counted at its asked length (a test's scheduler returns at once and stands in for the wait).
        private sealed class Spent
        {
            private readonly System.Diagnostics.Stopwatch _watch=System.Diagnostics.Stopwatch.StartNew();
            private TimeSpan _skew;
            public TimeSpan Elapsed=>_watch.Elapsed+_skew;
            public async Task Pause(IDelayScheduler delay,TimeSpan pause,CancellationToken ct)
            {
                TimeSpan before=_watch.Elapsed;
                await delay.DelayAsync(pause,ct).ConfigureAwait(false);
                _skew+=pause-(_watch.Elapsed-before);
            }
        }

        // How each server did in this downloader's lifetime (one Import in the game): host -> last outcome.
        private readonly ConcurrentDictionary<string,ServerRecord> _servers=new ConcurrentDictionary<string,ServerRecord>(StringComparer.OrdinalIgnoreCase);
        private sealed class ServerRecord{public ServerRecord(bool answered,DateTime utc){Answered=answered;Utc=utc;}public bool Answered{get;}public DateTime Utc{get;}}

        // The order to try a request's servers in: the ones whose last try answered (latest first),
        // then the ones not yet tried (as listed), then the ones whose last try failed (longest ago
        // first). So a server that cannot be reached or is overloaded does not eat the next download's budget.
        private Uri[] Rank(System.Collections.Generic.IReadOnlyList<Uri> servers)
        {
            var listed=new System.Collections.Generic.List<(Uri Server,int Index,int Group,DateTime Utc)>(servers.Count);
            for(int i=0;i<servers.Count;i++)
            {
                if(!_servers.TryGetValue(servers[i].Host,out ServerRecord? r)){listed.Add((servers[i],i,1,DateTime.MinValue));continue;}
                listed.Add(r.Answered?(servers[i],i,0,new DateTime(DateTime.MaxValue.Ticks-r.Utc.Ticks,DateTimeKind.Utc)):(servers[i],i,2,r.Utc));
            }
            listed.Sort((a,b)=>a.Group!=b.Group?a.Group.CompareTo(b.Group):a.Utc!=b.Utc?a.Utc.CompareTo(b.Utc):a.Index.CompareTo(b.Index));
            var order=new Uri[listed.Count];
            for(int i=0;i<order.Length;i++)order[i]=listed[i].Server;
            return order;
        }

        /// <summary>
        /// The cause of a failed connection with its inner exceptions (type, status, message), which
        /// the outer "An error occurred while sending the request" hides. An address in a message
        /// keeps only its scheme and host, so no query (or key) reaches the log.
        /// </summary>
        internal static string Describe(Exception ex)
        {
            var parts=new System.Collections.Generic.List<string>();
            var seen=new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            for(Exception? e=ex;e!=null&&parts.Count<6;e=e.InnerException)
            {
                string message=Redact(e.Message??string.Empty).Trim();
                string type=e.GetType().Name;
                if(e is WebException w)type+="("+w.Status+")";
                else if(e is System.Net.Sockets.SocketException s)type+="("+s.SocketErrorCode+")";
                if(e==ex){parts.Add(message);seen.Add(message);continue;}
                parts.Add(seen.Add(message)?type+": "+message:type);
            }
            string text=string.Join(" <- ",parts);
            return text.Length<=500?text:text.Substring(0,500)+"...";
        }
        private static readonly System.Text.RegularExpressions.Regex Address=new System.Text.RegularExpressions.Regex(@"(https?://[^/\s?#]+)[^\s]*",System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        private static string Redact(string message)=>Address.Replace(message,"$1");

        private async Task<Try> TryOnce(DownloadRequestSpec request,string? secret,int attempt,Uri? chosen,ProviderRateLimiter limiter,DownloadBudget budget,TimeSpan left,Spent clock,bool recovered,CancellationToken ct,TimeSpan attemptWait,bool scheduled)
        {
            var p=request.Identity.Provider;
            var timer=System.Diagnostics.Stopwatch.StartNew();
            string server=string.Empty;
            bool asked=false;
            long bytes=0;
            void Tell(DownloadAttemptStage stage,string outcome)
            {
                if(asked&&server.Length>0&&(stage==DownloadAttemptStage.Failed||stage==DownloadAttemptStage.Succeeded))_servers[server]=new ServerRecord(stage==DownloadAttemptStage.Succeeded,_clock.UtcNow.UtcDateTime);
                var a=new DownloadAttempt(request.Identity,attempt,server,stage,outcome,timer.Elapsed,bytes,budget.Answer-clock.Elapsed);
                try{request.Watch?.Invoke(a);}catch(Exception){}
                if(stage==DownloadAttemptStage.Failed||stage==DownloadAttemptStage.Succeeded){try{AttemptFinished?.Invoke(a);}catch(Exception){}}
            }
            Try Retry(AcquisitionFailureKind kind,string outcome,HttpStatusCode? status=null,TimeSpan delay=default,bool? busy=null,TimeSpan retryAfter=default)
            {
                Tell(DownloadAttemptStage.Failed,outcome);
                return new Try{Result=AcquisitionResult.Failed(request.Identity,attempt,status,new AcquisitionFailure(kind,outcome),recovered),Delay=delay,Server=server,Outcome=outcome,
                    Busy=busy??kind==AcquisitionFailureKind.Timeout,RetryAfter=retryAfter,NoAnswer=outcome.StartsWith("no answer within",StringComparison.Ordinal)};
            }
            Try Final(AcquisitionResult result,string outcome,DownloadAttemptStage stage,bool rejected=false)
            {
                Tell(stage,outcome);
                return new Try{Final=true,Result=result,Server=server,Outcome=stage==DownloadAttemptStage.Failed?outcome:string.Empty,Rejected=rejected};
            }

            using(var attemptCts=CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // Waiting for a turn (one request at a time, a server's Retry-After) is part of the budget.
                attemptCts.CancelAfter(left);
                IDisposable lease;
                try{lease=await limiter.EnterAsync(attemptCts.Token).ConfigureAwait(false);}
                catch(OperationCanceledException)when(!ct.IsCancellationRequested)
                {
                    return Retry(AcquisitionFailureKind.Timeout,"no turn to ask the server within the budget");
                }
                using(lease)
                using(var msg=request.Build(secret,attempt,chosen))
                {
                    server=msg.RequestUri!.Host;
                    TimeSpan wait=DownloadBudget.Min(DownloadBudget.Min(attemptWait,p.RateLimitPolicy.RequestTimeout),budget.Answer-clock.Elapsed);
                    if(wait<=TimeSpan.Zero)return Retry(AcquisitionFailureKind.Timeout,"no time left in the budget");
                    asked=true;
                    Tell(DownloadAttemptStage.Waiting,"waiting for an answer");
                    HttpResponseMessage response;
                    try
                    {
                        response=await Deadline.Within(_http.SendAsync(msg,HttpCompletionOption.ResponseHeadersRead,attemptCts.Token),wait,attemptCts,ct).ConfigureAwait(false);
                    }
                    catch(TimeoutException)
                    {
                        _health.ReportFailure(p.ProviderId,ProviderFailureSignal.Timeout);
                        return Retry(AcquisitionFailureKind.Timeout,"no answer within "+DownloadAttempt.Seconds(wait));
                    }
                    catch(OperationCanceledException)when(!ct.IsCancellationRequested)
                    {
                        _health.ReportFailure(p.ProviderId,ProviderFailureSignal.Timeout);
                        return Retry(AcquisitionFailureKind.Timeout,"no answer within "+DownloadAttempt.Seconds(wait));
                    }
                    catch(HttpRequestException ex)
                    {
                        _health.ReportFailure(p.ProviderId,ProviderFailureSignal.TransientHttp);
                        return Retry(AcquisitionFailureKind.TransientNetwork,"connection failed: "+Describe(ex));
                    }
                    catch(ObjectDisposedException)
                    {
                        // The owner closed the connection while this request was still asking (a place check or a
                        // Go to search abandoned for a newer one): the request ends as cancelled, not as a fault
                        // nobody is left to see, which the game would show as a critical error.
                        throw new OperationCanceledException("The download was abandoned: its connection was closed.");
                    }
                    using(response)
                    {
                        var status=response.StatusCode;
                        if(status==HttpStatusCode.OK||(status==HttpStatusCode.PartialContent&&msg.Headers.Contains("Range")))
                        {
                            // A public Overpass server whose database is down answers 200 with an HTML error page:
                            // that is a failed try (the next server is asked), never data to keep in the cache.
                            if(request.Servers.Count>0&&string.Equals(response.Content.Headers.ContentType?.MediaType,"text/html",StringComparison.OrdinalIgnoreCase))
                            {
                                _health.ReportFailure(p.ProviderId,ProviderFailureSignal.TransientHttp);
                                return Retry(AcquisitionFailureKind.TransientNetwork,"the server answered with an error page instead of map data",status,TimeSpan.FromMilliseconds(250*attempt));
                            }
                            if(response.Content.Headers.ContentLength.HasValue&&response.Content.Headers.ContentLength.Value>p.RateLimitPolicy.MaximumResponseBytes)
                                return Final(AcquisitionResult.Failed(request.Identity,attempt,status,new AcquisitionFailure(AcquisitionFailureKind.ResponseTooLarge,"Response exceeds configured maximum size."),recovered),"answer too large",DownloadAttemptStage.Failed);
                            using(var bodyCts=CancellationTokenSource.CreateLinkedTokenSource(ct))
                            {
                                bodyCts.CancelAfter(budget.Body);
                                DateTime lastTold=DateTime.MinValue;
                                try
                                {
                                    Stream raw=await Deadline.Within(response.Content.ReadAsStreamAsync(),budget.Stall,bodyCts,bodyCts.Token).ConfigureAwait(false);
                                    using(var stream=new GuardedStream(raw,budget.Stall,()=>{try{bodyCts.Cancel();}catch(ObjectDisposedException){}response.Dispose();},
                                        n=>{bytes=n;if(DateTime.UtcNow-lastTold>=TimeSpan.FromSeconds(1)){lastTold=DateTime.UtcNow;Tell(DownloadAttemptStage.Receiving,"receiving");}},
                                        checkRemarks: p.DatasetId.Value == "osm-transport"))
                                    {
                                        var entry=await _cache.StoreAsync(request.Identity,stream,p.RateLimitPolicy.MaximumResponseBytes,bodyCts.Token).ConfigureAwait(false);
                                        _health.ReportSuccess(p.ProviderId);
                                        bytes=entry.ContentLength;
                                        return Final(AcquisitionResult.Downloaded(request.Identity,entry,attempt,status,recovered),DownloadAttempt.Megabytes(entry.ContentLength)+" received",DownloadAttemptStage.Succeeded);
                                    }
                                }
                                catch(ResponseTooLargeException)
                                {
                                    return Final(AcquisitionResult.Failed(request.Identity,attempt,status,new AcquisitionFailure(AcquisitionFailureKind.ResponseTooLarge,"Response exceeds configured maximum size."),recovered),"answer too large",DownloadAttemptStage.Failed);
                                }
                                catch(DownloadStalledException ex)
                                {
                                    _health.ReportFailure(p.ProviderId,ProviderFailureSignal.Timeout);
                                    return Retry(AcquisitionFailureKind.Timeout,ex.Message,status);
                                }
                                catch(DownloadReadException ex)
                                {
                                    _health.ReportFailure(p.ProviderId,ProviderFailureSignal.TransientHttp);
                                    return Retry(AcquisitionFailureKind.TransientNetwork,"the connection failed after "+DownloadAttempt.Megabytes(bytes)+": "+Describe(ex),status);
                                }
                                catch(TimeoutException)
                                {
                                    _health.ReportFailure(p.ProviderId,ProviderFailureSignal.Timeout);
                                    return Retry(AcquisitionFailureKind.Timeout,"the answer did not start arriving within "+DownloadAttempt.Seconds(budget.Stall),status);
                                }
                                catch(OperationCanceledException)when(!ct.IsCancellationRequested)
                                {
                                    _health.ReportFailure(p.ProviderId,ProviderFailureSignal.Timeout);
                                    return Retry(AcquisitionFailureKind.Timeout,"the answer took longer than "+DownloadAttempt.Seconds(budget.Body)+" ("+DownloadAttempt.Megabytes(bytes)+" received)",status);
                                }
                                catch(IOException)
                                {
                                    return Final(AcquisitionResult.Failed(request.Identity,attempt,status,new AcquisitionFailure(AcquisitionFailureKind.ContentIntegrity,"Content cache integrity commit failed."),recovered),"cache write failed",DownloadAttemptStage.Failed);
                                }
                            }
                        }
                        string code="HTTP "+((int)status).ToString(CultureInfo.InvariantCulture);
                        if(status==HttpStatusCode.Unauthorized||status==HttpStatusCode.Forbidden)
                        {
                            _health.ReportFailure(p.ProviderId,ProviderFailureSignal.Authentication);
                            return Final(AcquisitionResult.Failed(request.Identity,attempt,status,new AcquisitionFailure(AcquisitionFailureKind.AuthenticationRejected,"Provider rejected authentication."),recovered),code,DownloadAttemptStage.Failed,true);
                        }
                        if((int)status==429)
                        {
                            var retry=RetryAfter(response);
                            // Scheduled servers: the Retry-After holds back this server only, not the provider's other servers.
                            if(!scheduled)limiter.ApplyRetryAfter(retry);
                            _health.ReportFailure(p.ProviderId,ProviderFailureSignal.RateLimited,retry);
                            return Retry(AcquisitionFailureKind.RateLimited,code+" (busy; asked to wait "+DownloadAttempt.Seconds(retry)+")",status,busy:true,retryAfter:retry);
                        }
                        if((int)status>=502&&(int)status<=504)
                        {
                            // Bad gateway, unavailable, gateway timeout: the server is overloaded.
                            _health.ReportFailure(p.ProviderId,ProviderFailureSignal.TransientHttp);
                            TimeSpan hold=response.Headers.RetryAfter==null?TimeSpan.Zero:RetryAfter(response);
                            return Retry(AcquisitionFailureKind.TransientNetwork,hold>TimeSpan.Zero?code+" (asked to wait "+DownloadAttempt.Seconds(hold)+")":code,status,busy:true,retryAfter:hold);
                        }
                        if((int)status>=500&&(int)status<=599)
                        {
                            _health.ReportFailure(p.ProviderId,ProviderFailureSignal.TransientHttp);
                            return Retry(AcquisitionFailureKind.TransientNetwork,code,status,TimeSpan.FromMilliseconds(250*attempt));
                        }
                        _health.ReportFailure(p.ProviderId,ProviderFailureSignal.PermanentHttp);
                        // What the server said (an Overpass 400 names the cause), for the log.
                        string said=await Excerpt(response,ct).ConfigureAwait(false);
                        if(said.Length>0)code+=" ("+said+")";
                        return Final(AcquisitionResult.Failed(request.Identity,attempt,status,new AcquisitionFailure(AcquisitionFailureKind.PermanentHttp,"Non-retryable HTTP status "+((int)status).ToString(CultureInfo.InvariantCulture)+"."),recovered),code,DownloadAttemptStage.Failed,true);
                    }
                }
            }
        }
        // The start of an error answer's text without markup: at most 4 KB read, 2 s, 160 characters; empty when there is none.
        private static async Task<string> Excerpt(HttpResponseMessage r,CancellationToken ct)
        {
            if(r.Content==null)return string.Empty;
            try
            {
                var buffer=new byte[4096];int n=0;
                using(var cts=CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    Stream s=await Deadline.Within(r.Content.ReadAsStreamAsync(),TimeSpan.FromSeconds(2),cts,cts.Token).ConfigureAwait(false);
                    while(n<buffer.Length){int k=await Deadline.Within(s.ReadAsync(buffer,n,buffer.Length-n,cts.Token),TimeSpan.FromSeconds(2),cts,cts.Token).ConfigureAwait(false);if(k<=0)break;n+=k;}
                }
                string text=System.Text.Encoding.UTF8.GetString(buffer,0,n);
                text=System.Text.RegularExpressions.Regex.Replace(text,@"<(script|style|head)[^>]*>.*?</\1>"," ",System.Text.RegularExpressions.RegexOptions.Singleline|System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                text=System.Text.RegularExpressions.Regex.Replace(text,@"<[^>]*>"," ");
                text=WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(text,@"\s+"," ")).Trim();
                text=Redact(text);
                return text.Length<=160?text:text.Substring(0,160)+"...";
            }
            catch(OperationCanceledException)when(!ct.IsCancellationRequested){return string.Empty;}
            catch(TimeoutException){return string.Empty;}
            catch(Exception ex)when(!(ex is OperationCanceledException)){return string.Empty;}
        }
        private TimeSpan RetryAfter(HttpResponseMessage r){if(r.Headers.RetryAfter==null)return TimeSpan.FromSeconds(30);if(r.Headers.RetryAfter.Delta.HasValue)return r.Headers.RetryAfter.Delta.Value<TimeSpan.Zero?TimeSpan.Zero:r.Headers.RetryAfter.Delta.Value;if(r.Headers.RetryAfter.Date.HasValue){var d=r.Headers.RetryAfter.Date.Value-_clock.UtcNow;return d<TimeSpan.Zero?TimeSpan.Zero:d;}return TimeSpan.FromSeconds(30);}
        private static async Task<T> AwaitWithCancellation<T>(Task<T> task,CancellationToken ct){if(!ct.CanBeCanceled)return await task.ConfigureAwait(false);var signal=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);using(ct.Register(()=>signal.TrySetResult(true))){if(task!=await Task.WhenAny(task,signal.Task).ConfigureAwait(false))throw new OperationCanceledException(ct);}return await task.ConfigureAwait(false);}
        public void Dispose(){if(_disposed)return;_disposed=true;foreach(var l in _limiters.Values)l.Dispose();}
    }
}
