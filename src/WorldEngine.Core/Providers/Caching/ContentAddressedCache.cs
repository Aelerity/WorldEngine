using System.Runtime.InteropServices;
using System;using System.Globalization;using System.IO;using System.Security.Cryptography;using System.Text;using System.Threading;using System.Threading.Tasks;using WorldEngine.Core.Providers.Core;
namespace WorldEngine.Core.Providers.Caching
{
    public sealed class CacheEntry{public CacheEntry(string requestKey,string contentSha256,long contentLength,string blobPath,string metadataPath){RequestKey=requestKey;ContentSha256=contentSha256;ContentLength=contentLength;BlobPath=blobPath;MetadataPath=metadataPath;}public string RequestKey{get;}public string ContentSha256{get;}public long ContentLength{get;}public string BlobPath{get;}public string MetadataPath{get;}}
    public sealed class CacheLookupResult{private CacheLookupResult(bool hit,bool corrupted,CacheEntry? entry){Hit=hit;Corrupted=corrupted;Entry=entry;}public bool Hit{get;}public bool Corrupted{get;}public CacheEntry? Entry{get;}public static CacheLookupResult Miss(bool corrupted=false)=>new CacheLookupResult(false,corrupted,null);public static CacheLookupResult Found(CacheEntry e)=>new CacheLookupResult(true,false,e);}
    public sealed class CachedRequest{public CachedRequest(string requestKey,string canonical,DateTime savedUtc,long contentLength){RequestKey=requestKey;Canonical=canonical;SavedUtc=savedUtc;ContentLength=contentLength;}public string RequestKey{get;}public string Canonical{get;}public DateTime SavedUtc{get;}public long ContentLength{get;}}
    public sealed class ResponseTooLargeException:Exception{public ResponseTooLargeException(long max):base("Response exceeded configured maximum size of "+max.ToString(CultureInfo.InvariantCulture)+" bytes."){} }
    public sealed partial class ContentAddressedCache
    {
        private readonly string _root,_blobRoot,_requestRoot,_tempRoot;public ContentAddressedCache(string root){if(string.IsNullOrWhiteSpace(root))throw new ArgumentException("Cache root required.",nameof(root));_root=Path.GetFullPath(root);_blobRoot=Path.Combine(_root,"blobs");_requestRoot=Path.Combine(_root,"requests");_tempRoot=Path.Combine(_root,"tmp");Directory.CreateDirectory(_blobRoot);Directory.CreateDirectory(_requestRoot);Directory.CreateDirectory(_tempRoot);}public string Root=>_root;
        public Task<CacheLookupResult> TryGetAsync(ProviderRequestIdentity identity,CancellationToken ct)=>TryGetByKeyAsync(identity.RequestKey,ct);
        /// <summary>Every request the cache holds an answer for: its key, its canonical request text and when it was saved. Unreadable entries are left out.</summary>
        public System.Collections.Generic.List<CachedRequest> ListRequests(){var list=new System.Collections.Generic.List<CachedRequest>();if(!Directory.Exists(_requestRoot))return list;foreach(var mp in Directory.GetFiles(_requestRoot,"*.meta",SearchOption.TopDirectoryOnly)){try{var m=CacheMetadata.Parse(File.ReadAllText(mp,Encoding.UTF8));list.Add(new CachedRequest(m.RequestKey,m.Canonical,File.GetLastWriteTimeUtc(mp),m.ContentLength));}catch(Exception){}}return list;}
        public async Task<CacheLookupResult> TryGetByKeyAsync(string requestKey, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string mp = MetaPath(requestKey);
            CacheMetadata metadata;
            try
            {
                metadata = CacheMetadata.Parse(await ReadText(mp, ct).ConfigureAwait(false));
                if (metadata.RequestKey != requestKey || !IsKey(metadata.ContentSha256))
                    throw new FormatException("Invalid cache key.");
            }
            catch (FileNotFoundException) { return CacheLookupResult.Miss(); }
            catch (DirectoryNotFoundException) { return CacheLookupResult.Miss(); }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException)
            {
                // A writer may already have replaced this record. Leave index cleanup
                // to the idle scan or the next successful refresh.
                return CacheLookupResult.Miss(true);
            }
            catch (Exception ex) when (IsFileError(ex)) { return CacheLookupResult.Miss(); }

            string bp = BlobPath(metadata.ContentSha256);
            try
            {
                if (!await VerifyWhenFree(bp, metadata.ContentSha256, metadata.ContentLength, ct).ConfigureAwait(false))
                {
                    Delete(bp);
                    return CacheLookupResult.Miss(true);
                }
            }
            catch (FileNotFoundException) { return CacheLookupResult.Miss(true); }
            catch (DirectoryNotFoundException) { return CacheLookupResult.Miss(true); }
            catch (Exception ex) when (IsFileError(ex)) { return CacheLookupResult.Miss(); }
            return CacheLookupResult.Found(new CacheEntry(requestKey, metadata.ContentSha256, metadata.ContentLength, bp, mp));
        }

        public async Task<CacheEntry> StoreAsync(ProviderRequestIdentity identity, Stream source, long maxBytes, CancellationToken ct)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            string tmp = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N") + ".part");
            string index = tmp + ".meta.part";
            long length = 0;
            string hash;
            try
            {
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                using (var sha = SHA256.Create())
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        length += read;
                        if (length > maxBytes) throw new ResponseTooLargeException(maxBytes);
                        sha.TransformBlock(buffer, 0, read, null, 0);
                        await output.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    hash = HashUtil.Hex(sha.Hash!);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
                string blob = BlobPath(hash);
                Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
                if (!MoveUnlessThere(tmp, blob))
                {
                    Delete(tmp);
                    if (!await VerifyWhenFree(blob, hash, length, ct, retryMissing: true).ConfigureAwait(false))
                    {
                        Delete(blob);
                        throw new IOException("Existing content-addressed blob failed integrity validation.");
                    }
                }
                var metadata = new CacheMetadata(identity.RequestKey, hash, length, identity.CanonicalMetadata);
                string record = MetaPath(identity.RequestKey);
                await WriteText(index, metadata.Serialize(), ct).ConfigureAwait(false);
                await PublishRecord(index, record, ct).ConfigureAwait(false);
                return new CacheEntry(identity.RequestKey, hash, length, blob, record);
            }
            catch
            {
                Delete(tmp);
                Delete(index);
                throw;
            }
        }

        // ReplaceFile can remove the old name before installing the new file (Win32
        // errors 1176/1177). Use one same-volume rename, even for the first save.
        // netstandard2.0 has no File.Move(source, destination, overwrite: true).
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool MoveFileExW(string source, string destination, int flags);

        private static async Task PublishRecord(string index, string record, CancellationToken ct)
        {
            const int retries = 8;
            for (int attempt = 0; ; attempt++)
            {
                if (TryPublishRecord(index, record)) return;
                if (attempt == retries) break;
                await Task.Delay(BusyWaitMilliseconds, ct).ConfigureAwait(false);
            }

            // Keep the old index. The caller can still use its new verified blob.
            Delete(index);
        }

        private static bool TryPublishRecord(string index, string record)
        {
            if (Path.DirectorySeparatorChar == '\\')
            {
                const int replaceExisting = 1;
                if (MoveFileExW(Win32Path(index), Win32Path(record), replaceExisting)) return true;
                int error = Marshal.GetLastWin32Error();
                // Access denied (including delete-pending), sharing or lock violation.
                if (error == 5 || error == 32 || error == 33) return false;
                throw new IOException("Cache record rename failed (Win32 " + error + ").");
            }

            if (MoveUnlessThere(index, record)) return true;
            try { File.Replace(index, record, null); return true; }
            catch (Exception ex) when (IsFileError(ex)) { return false; }
        }

        // The cache root is absolute. Match managed file operations beyond MAX_PATH,
        // including on shares, even if the host has not opted into long paths.
        private static string Win32Path(string path)
        {
            if (path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
            return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
        }

        private static bool IsFileError(Exception ex) => ex is IOException || ex is UnauthorizedAccessException;

        // Unity Mono under Wine can report File.Exists for an absent destination. A move is
        // atomic and refuses to overwrite. Only accept a collision after opening the winner.
        private static bool MoveUnlessThere(string tmp, string target)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, target); return true; }
                catch (Exception ex) when (IsFileError(ex))
                {
                    if (Readable(target)) return false;
                    if (attempt >= BusyRetries) throw;
                    Thread.Sleep(BusyWaitMilliseconds);
                }
            }
        }

        private static bool Readable(string path)
        {
            try
            {
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return true;
            }
            catch (Exception ex) when (IsFileError(ex)) { return false; }
        }

        private const int BusyRetries=40,BusyWaitMilliseconds=10;
        private static async Task<bool> VerifyWhenFree(string path, string expected, long length,
            CancellationToken ct, bool retryMissing = false)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return await Verify(path, expected, length, ct).ConfigureAwait(false); }
                catch (FileNotFoundException) when (!retryMissing) { throw; }
                catch (DirectoryNotFoundException) when (!retryMissing) { throw; }
                catch (Exception ex) when (IsFileError(ex) && attempt < BusyRetries)
                {
                    await Task.Delay(BusyWaitMilliseconds, ct).ConfigureAwait(false);
                }
            }
        }

        internal bool TrackUsage { get; set; } = true;

        // Different tile requests can share one blob. Mono can deny a read while
        // another thread is touching its timestamp. Serialize only touch + open,
        // including across cache instances, never the reads or verification.
        private static readonly object OpenGate = new object();

        public Stream OpenRead(CacheEntry e)
        {
            lock (OpenGate)
            {
                // The request metadata timestamp is the freshness clock. Only touch the shared blob.
                try { if (TrackUsage) File.SetLastWriteTimeUtc(e.BlobPath, DateTime.UtcNow); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return new FileStream(e.BlobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        }

        private static bool IsKey(string key) => key.Length == 64 && Array.TrueForAll(key.ToCharArray(), Uri.IsHexDigit);

        public int CountBlobFiles()=>Directory.Exists(_blobRoot)?Directory.GetFiles(_blobRoot,"*.blob",SearchOption.AllDirectories).Length:0;public int CountRequestEntries()=>Directory.Exists(_requestRoot)?Directory.GetFiles(_requestRoot,"*.meta",SearchOption.TopDirectoryOnly).Length:0;public void Clear(){if(Directory.Exists(_root))Directory.Delete(_root,true);Directory.CreateDirectory(_blobRoot);Directory.CreateDirectory(_requestRoot);Directory.CreateDirectory(_tempRoot);}
        private string BlobPath(string hash)=>Path.Combine(_blobRoot,hash.Substring(0,2),hash+".blob");private string MetaPath(string key)=>Path.Combine(_requestRoot,key+".meta");
        private static async Task<bool> Verify(string path,string expected,long length,CancellationToken ct){using(var s=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,81920,true))using(var sha=SHA256.Create()){if(s.Length!=length)return false;var b=new byte[81920];int r;while((r=await s.ReadAsync(b,0,b.Length,ct).ConfigureAwait(false))>0)sha.TransformBlock(b,0,r,null,0);sha.TransformFinalBlock(Array.Empty<byte>(),0,0);return StringComparer.Ordinal.Equals(HashUtil.Hex(sha.Hash!),expected);}}
        private static Task<string> ReadText(string path, CancellationToken ct) => Task.Run(() =>
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(file, Encoding.UTF8);
            return reader.ReadToEnd();
        }, ct);

        private static Task WriteText(string path,string text,CancellationToken ct){ct.ThrowIfCancellationRequested();return Task.Run(()=>File.WriteAllText(path,text,new UTF8Encoding(false)),ct);}private static void Delete(string path){try{File.Delete(path);}catch{}}
        private sealed class CacheMetadata{public CacheMetadata(string requestKey,string hash,long len,string canonical){RequestKey=requestKey;ContentSha256=hash;ContentLength=len;Canonical=canonical;}public string RequestKey{get;}public string ContentSha256{get;}public long ContentLength{get;}public string Canonical{get;}public string Serialize()=>"schema=worldengine.raw-cache-entry.v1\nrequestKey="+RequestKey+"\ncontentSha256="+ContentSha256+"\ncontentLength="+ContentLength.ToString(CultureInfo.InvariantCulture)+"\nrequestMetadataBase64="+Convert.ToBase64String(Encoding.UTF8.GetBytes(Canonical))+"\n";public static CacheMetadata Parse(string text){string? schema=null,key=null,hash=null,canonical=null;long? len=null;foreach(var raw in text.Split(new[]{'\n'},StringSplitOptions.RemoveEmptyEntries)){int i=raw.IndexOf('=');if(i<=0)continue;var k=raw.Substring(0,i);var v=raw.Substring(i+1).TrimEnd('\r');if(k=="schema")schema=v;else if(k=="requestKey")key=v;else if(k=="contentSha256")hash=v;else if(k=="contentLength")len=long.Parse(v,CultureInfo.InvariantCulture);else if(k=="requestMetadataBase64")canonical=Encoding.UTF8.GetString(Convert.FromBase64String(v));}if(schema!="worldengine.raw-cache-entry.v1"||key==null||hash==null||len==null||canonical==null)throw new FormatException("Invalid cache metadata.");return new CacheMetadata(key,hash,len.Value,canonical);}}
    }
}
