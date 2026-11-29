using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
namespace WorldEngine.Core.Providers.Core
{
    internal static class HashUtil{public static string Hex(byte[] bytes){const string h="0123456789ABCDEF";var c=new char[bytes.Length*2];for(int i=0;i<bytes.Length;i++){c[i*2]=h[bytes[i]>>4];c[i*2+1]=h[bytes[i]&15];}return new string(c);}public static string Sha256(string text){using(var sha=SHA256.Create())return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));}}
    public sealed class ProviderRequestIdentity
    {
        private readonly KeyValuePair<string,string>[] _options;public ProviderRequestIdentity(ProviderDescriptor provider,string method,string stableResourceIdentity,IReadOnlyDictionary<string,string>? semanticOptions=null){Provider=provider??throw new ArgumentNullException(nameof(provider));if(string.IsNullOrWhiteSpace(method))throw new ArgumentException("Method required.",nameof(method));if(string.IsNullOrWhiteSpace(stableResourceIdentity))throw new ArgumentException("Resource identity required.",nameof(stableResourceIdentity));Method=method.Trim().ToUpperInvariant();StableResourceIdentity=stableResourceIdentity.Trim();_options=(semanticOptions??new Dictionary<string,string>()).OrderBy(k=>k.Key,StringComparer.Ordinal).ToArray();CanonicalMetadata=Build();RequestKey=HashUtil.Sha256(CanonicalMetadata);}public ProviderDescriptor Provider{get;}public string Method{get;}public string StableResourceIdentity{get;}public IReadOnlyList<KeyValuePair<string,string>> SemanticOptions=>_options;public string CanonicalMetadata{get;}public string RequestKey{get;}
        private string Build(){var b=new StringBuilder("request.schema=worldengine.raw-request.v1\n");b.Append("provider=").Append(Provider.ProviderId.Value).Append('\n').Append("dataset=").Append(Provider.DatasetId.Value).Append('\n').Append("datasetVersion=").Append(Escape(Provider.DatasetVersion)).Append('\n').Append("method=").Append(Method).Append('\n').Append("resource=").Append(Escape(StableResourceIdentity)).Append('\n');foreach(var kv in _options)b.Append("option=").Append(Escape(kv.Key)).Append('=').Append(Escape(kv.Value??string.Empty)).Append('\n');return b.ToString();}private static string Escape(string value)=>value.Replace("\\","\\\\").Replace("\r","\\r").Replace("\n","\\n").Replace("=","\\=");
    }
}
