using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Core;
namespace WorldEngine.Core.Providers.Credentials
{
    public sealed class CredentialRequirement
    {
        private CredentialRequirement(bool required, CredentialReference? reference){Required=required;Reference=reference;} public bool Required{get;} public CredentialReference? Reference{get;}
        public static CredentialRequirement None { get; } = new CredentialRequirement(false,null);
        public static CredentialRequirement RequiredCredential(CredentialReference reference)=>new CredentialRequirement(true,reference??throw new ArgumentNullException(nameof(reference)));
        public string ToCanonicalMetadata()=>Required?"required:"+Reference!.Value:"none";
    }
    public interface ICredentialStore { Task<string?> GetSecretAsync(CredentialReference reference,CancellationToken cancellationToken); Task<bool> ContainsAsync(CredentialReference reference,CancellationToken cancellationToken); }
    public sealed class InMemoryCredentialStore:ICredentialStore
    {
        private readonly ConcurrentDictionary<string,string> _secrets=new ConcurrentDictionary<string,string>(StringComparer.Ordinal);
        public void Set(CredentialReference reference,string secret){if(reference==null)throw new ArgumentNullException(nameof(reference));if(secret==null)throw new ArgumentNullException(nameof(secret));_secrets[reference.Value]=secret;}
        public Task<string?> GetSecretAsync(CredentialReference reference,CancellationToken cancellationToken){cancellationToken.ThrowIfCancellationRequested();_secrets.TryGetValue(reference.Value,out var v);return Task.FromResult<string?>(v);}
        public Task<bool> ContainsAsync(CredentialReference reference,CancellationToken cancellationToken){cancellationToken.ThrowIfCancellationRequested();return Task.FromResult(_secrets.ContainsKey(reference.Value));}
    }
}
