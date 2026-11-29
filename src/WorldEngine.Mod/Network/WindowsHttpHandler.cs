using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Mod.Network
{
    /// <summary>
    /// Sends HTTP requests through Windows' own HTTP stack (WinHTTP), which speaks TLS 1.3 on
    /// Windows 11. The game's Mono/UnityTLS stack only speaks TLS 1.2, and overpass-api.de refuses
    /// TLS 1.2 handshakes (ticket-114). Each request runs synchronously on a pool thread; cancelling
    /// closes its WinHTTP handle, which ends a blocked call. The response body is streamed, as with
    /// <see cref="HttpCompletionOption.ResponseHeadersRead"/>. Never logs URLs.
    /// </summary>
    public sealed class WindowsHttpHandler : HttpMessageHandler
    {
        private IntPtr _session;

        /// <summary>The TLS versions the session accepts, for the log ("TLS 1.3 and 1.2" or "TLS 1.2").</summary>
        public string Protocols { get; }

        /// <exception cref="Win32Exception">WinHTTP could not open a session.</exception>
        /// <exception cref="DllNotFoundException">There is no winhttp.dll (not Windows).</exception>
        public WindowsHttpHandler()
        {
            _session = Native.WinHttpOpen(ClientIdentity.UserAgent, Native.AccessTypeAutomaticProxy, null, null, 0);
            // Before Windows 8.1 there is no automatic proxy; use the default configuration.
            if (_session == IntPtr.Zero) _session = Native.WinHttpOpen(ClientIdentity.UserAgent, Native.AccessTypeDefaultProxy, null, null, 0);
            if (_session == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            // Windows 10 rejects the TLS 1.3 flag; it then speaks TLS 1.2 only.
            if (SetOption(_session, Native.OptionSecureProtocols, Native.ProtocolTls13 | Native.ProtocolTls12)) Protocols = "TLS 1.3 and 1.2";
            else { SetOption(_session, Native.OptionSecureProtocols, Native.ProtocolTls12); Protocols = "TLS 1.2"; }
            SetOption(_session, Native.OptionDecompression, Native.DecompressGzip | Native.DecompressDeflate);
            // Generous: every download is bounded more tightly by its budget, which cancels the request.
            Native.WinHttpSetTimeouts(_session, 30000, 30000, 60000, 300000);
        }

        /// <summary>
        /// Windows' HTTP stack, or the managed one (<see cref="DownloadedSourceData.CreateNetwork"/>)
        /// when WinHTTP is unavailable; <paramref name="log"/> receives one line saying which.
        /// </summary>
        public static HttpMessageHandler CreateOrManaged(Action<string>? log)
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                try
                {
                    var handler = new WindowsHttpHandler();
                    log?.Invoke("network: Windows HTTP (" + handler.Protocols + ")");
                    return handler;
                }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is Win32Exception)
                {
                    log?.Invoke("network: managed HTTP (Windows HTTP unavailable: " + ex.Message + ")");
                }
            }
            else log?.Invoke("network: managed HTTP");
            return DownloadedSourceData.CreateNetwork();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri == null || !request.RequestUri.IsAbsoluteUri) throw new ArgumentException("The request needs an absolute URI.", nameof(request));
            byte[] body = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return await Task.Run(() => Send(request, body, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            IntPtr session = Interlocked.Exchange(ref _session, IntPtr.Zero);
            if (session != IntPtr.Zero) Native.WinHttpCloseHandle(session);
            base.Dispose(disposing);
        }

        private HttpResponseMessage Send(HttpRequestMessage request, byte[] body, CancellationToken token)
        {
            if (_session == IntPtr.Zero) throw new ObjectDisposedException(nameof(WindowsHttpHandler));
            Uri uri = request.RequestUri!;
            bool secure = uri.Scheme == Uri.UriSchemeHttps;
            var handles = new Handles();
            try
            {
                handles.Connect = Native.WinHttpConnect(_session, uri.IdnHost, (ushort)uri.Port, 0);
                if (handles.Connect == IntPtr.Zero) throw Failure("connect");
                handles.Request = Native.WinHttpOpenRequest(handles.Connect, request.Method.Method, uri.PathAndQuery, null, null, IntPtr.Zero, secure ? Native.FlagSecure : 0);
                if (handles.Request == IntPtr.Zero) throw Failure("open request");
                using (token.Register(handles.Close))
                {
                    string headers = RequestHeaders(request);
                    GCHandle pinned = GCHandle.Alloc(body, GCHandleType.Pinned);
                    try
                    {
                        if (!Native.WinHttpSendRequest(handles.Request, headers.Length == 0 ? null : headers, headers.Length == 0 ? 0 : -1,pinned.AddrOfPinnedObject(), body.Length, body.Length, IntPtr.Zero))
                            throw Failure("send", token);
                    }
                    finally { pinned.Free(); }
                    if (!Native.WinHttpReceiveResponse(handles.Request, IntPtr.Zero)) throw Failure("receive", token);
                    token.ThrowIfCancellationRequested();
                    int status = QueryStatus(handles.Request);
                    string raw = QueryRawHeaders(handles.Request);
                    var response = BuildResponse(status, raw, new ResponseStream(handles));
                    response.RequestMessage = request;
                    handles = null!;
                    return response;
                }
            }
            finally
            {
                handles?.Close();
            }
        }

        /// <summary>The request's headers as WinHTTP takes them, one "Name: value" per CRLF-ended line; WinHTTP sets Host, Content-Length and Accept-Encoding itself.</summary>
        internal static string RequestHeaders(HttpRequestMessage request)
        {
            var text = new StringBuilder();
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> all = request.Headers;
            if (request.Content != null) all = System.Linq.Enumerable.Concat(all, request.Content.Headers);
            foreach (KeyValuePair<string, IEnumerable<string>> header in all)
            {
                if (string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(header.Key, "Accept-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                string separator = string.Equals(header.Key, "User-Agent", StringComparison.OrdinalIgnoreCase) ? " " : ", ";
                text.Append(header.Key).Append(": ").Append(string.Join(separator, header.Value)).Append("\r\n");
            }
            return text.ToString();
        }

        /// <summary>
        /// A response from the status and WinHTTP's raw CRLF header block (status line first). A body
        /// WinHTTP unpacked keeps no Content-Encoding or Content-Length, which describe the packed body.
        /// </summary>
        internal static HttpResponseMessage BuildResponse(int status, string rawHeaders, Stream body)
        {
            var content = new StreamContent(body);
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
            string[] lines = (rawHeaders ?? string.Empty).Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length > 0 && lines[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = lines[0].Split(new[] { ' ' }, 3);
                string number = parts[0].Substring(5);
                if (Version.TryParse(number.Contains(".") ? number : number + ".0", out Version? version)) response.Version = version;
                if (parts.Length == 3) response.ReasonPhrase = parts[2];
            }
            bool unpacked = false;
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string name = lines[i].Substring(0, colon).Trim();
                string value = lines[i].Substring(colon + 1).Trim();
                if (string.Equals(name, "Content-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    if (value.IndexOf("gzip", StringComparison.OrdinalIgnoreCase) >= 0 || value.IndexOf("deflate", StringComparison.OrdinalIgnoreCase) >= 0) { unpacked = true; continue; }
                }
                if (!response.Headers.TryAddWithoutValidation(name, value)) content.Headers.TryAddWithoutValidation(name, value);
            }
            if (unpacked)
            {
                content.Headers.Remove("Content-Length");
                content.Headers.ContentLength = null;
            }
            return response;
        }

        private static int QueryStatus(IntPtr request)
        {
            int status = 0, size = 4, index = 0;
            if (!Native.WinHttpQueryHeaders(request, Native.QueryStatusCode | Native.QueryFlagNumber, null, ref status, ref size, ref index)) throw Failure("read the status");
            return status;
        }

        private static string QueryRawHeaders(IntPtr request)
        {
            int size = 0, index = 0;
            Native.WinHttpQueryHeaders(request, Native.QueryRawHeadersCrlf, null, IntPtr.Zero, ref size, ref index);
            if (size <= 0) return string.Empty;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                index = 0;
                if (!Native.WinHttpQueryHeaders(request, Native.QueryRawHeadersCrlf, null, buffer, ref size, ref index)) throw Failure("read the headers");
                return Marshal.PtrToStringUni(buffer, size / 2);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static Exception Failure(string step, CancellationToken token = default)
        {
            int code = Marshal.GetLastWin32Error();
            if (token.IsCancellationRequested) return new OperationCanceledException(token);
            return new HttpRequestException("Windows HTTP could not " + step + ": " + Describe(code), new Win32Exception(code));
        }

        /// <summary>A WinHTTP error code as text; the system message table does not hold the 12xxx codes.</summary>
        internal static string Describe(int code)
        {
            string name;
            switch (code)
            {
                case 12002: name = "timed out"; break;
                case 12007: name = "server name not resolved"; break;
                case 12017: name = "cancelled"; break;
                case 12029: name = "cannot connect"; break;
                case 12030: name = "connection ended"; break;
                case 12152: name = "invalid server response"; break;
                case 12175: name = "secure channel failure"; break;
                case 12038: case 12037: case 12045: case 12169: name = "certificate rejected"; break;
                default: name = new Win32Exception(code).Message; break;
            }
            return name + " (" + code.ToString(CultureInfo.InvariantCulture) + ")";
        }

        private static bool SetOption(IntPtr handle, int option, int value) => Native.WinHttpSetOption(handle, option, ref value, 4);

        /// <summary>The connection and request handles of one request, closed once whoever closes first.</summary>
        private sealed class Handles
        {
            public IntPtr Connect;
            public IntPtr Request;

            public void Close()
            {
                IntPtr request = Interlocked.Exchange(ref Request, IntPtr.Zero);
                if (request != IntPtr.Zero) Native.WinHttpCloseHandle(request);
                IntPtr connect = Interlocked.Exchange(ref Connect, IntPtr.Zero);
                if (connect != IntPtr.Zero) Native.WinHttpCloseHandle(connect);
            }
        }

        /// <summary>The response body, read from WinHTTP as it arrives; disposing it (or cancelling a read) closes the request.</summary>
        private sealed class ResponseStream : Stream
        {
            private readonly Handles _handles;
            private long _position;

            public ResponseStream(Handles handles) { _handles = handles; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                if (offset < 0 || count < 0 || offset + count > buffer.Length) throw new ArgumentOutOfRangeException(nameof(count));
                IntPtr request = _handles.Request;
                if (request == IntPtr.Zero) throw new ObjectDisposedException(nameof(ResponseStream));
                if (count == 0) return 0;
                GCHandle pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                try
                {
                    if (!Native.WinHttpReadData(request, pinned.AddrOfPinnedObject() + offset, count, out int read))
                    {
                        int code = Marshal.GetLastWin32Error();
                        throw new IOException("Windows HTTP could not read the answer: " + Describe(code), new Win32Exception(code));
                    }
                    _position += read;
                    return read;
                }
                finally { pinned.Free(); }
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (cancellationToken.Register(_handles.Close))
                {
                    try { return await Task.Run(() => Read(buffer, offset, count)).ConfigureAwait(false); }
                    catch (Exception) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
                }
            }

            protected override void Dispose(bool disposing)
            {
                _handles.Close();
                base.Dispose(disposing);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>winhttp.dll; signatures and constants from winhttp.h (Microsoft Learn, WinHTTP reference).</summary>
        private static class Native
        {
            public const int AccessTypeDefaultProxy = 0;
            public const int AccessTypeAutomaticProxy = 4;
            public const int FlagSecure = 0x00800000;
            public const int OptionSecureProtocols = 84;
            public const int OptionDecompression = 118;
            public const int ProtocolTls12 = 0x00000800;
            public const int ProtocolTls13 = 0x00002000;
            public const int DecompressGzip = 0x00000001;
            public const int DecompressDeflate = 0x00000002;
            public const int QueryStatusCode = 19;
            public const int QueryRawHeadersCrlf = 22;
            public const int QueryFlagNumber = 0x20000000;

            private const string Dll = "winhttp.dll";

            [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr WinHttpOpen(string? agent, int accessType, string? proxy, string? proxyBypass, int flags);

            [DllImport(Dll, SetLastError = true)]
            public static extern bool WinHttpCloseHandle(IntPtr handle);

            [DllImport(Dll, SetLastError = true)]
            public static extern bool WinHttpSetOption(IntPtr handle, int option, ref int buffer, int length);

            [DllImport(Dll, SetLastError = true)]
            public static extern bool WinHttpSetTimeouts(IntPtr handle, int resolve, int connect, int send, int receive);

            [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr WinHttpConnect(IntPtr session, string server, ushort port, int reserved);

            [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr WinHttpOpenRequest(IntPtr connect, string verb, string objectName, string? version, string? referrer, IntPtr acceptTypes, int flags);

            [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool WinHttpSendRequest(IntPtr request, string? headers, int headersLength, IntPtr optional, int optionalLength, int totalLength, IntPtr context);

            [DllImport(Dll, SetLastError = true)]
            public static extern bool WinHttpReceiveResponse(IntPtr request, IntPtr reserved);

            [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool WinHttpQueryHeaders(IntPtr request, int infoLevel, string? name, ref int buffer, ref int bufferLength, ref int index);

            [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool WinHttpQueryHeaders(IntPtr request, int infoLevel, string? name, IntPtr buffer, ref int bufferLength, ref int index);

            [DllImport(Dll, SetLastError = true)]
            public static extern bool WinHttpReadData(IntPtr request, IntPtr buffer, int toRead, out int read);
        }
    }
}
