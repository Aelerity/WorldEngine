using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Mod.Network;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket-114: the Mod's WinHTTP handler (TLS 1.3 through Windows' own stack). Offline checks of
    /// how it turns WinHTTP's raw header block into a response and the request into header lines;
    /// <see cref="Live"/> (argument "winhttp-live", not part of the full run) asks overpass-api.de once.
    /// </summary>
    internal static class WindowsHttpTests
    {
        public static Task<int> Run()
        {
            int checks = 0;
            checks += StatusLineAndHeadersAreParsed();
            checks += AnUnpackedBodyLosesItsPackedLength();
            checks += RequestHeadersLeaveOutWhatWinHttpSets();
            checks += WinHttpErrorsAreNamed();
            Console.WriteLine("Windows HTTP tests: PASS (" + checks + " checks)");
            return Task.FromResult(checks);
        }

        private static int StatusLineAndHeadersAreParsed()
        {
            string raw = "HTTP/1.1 429 Too Many Requests\r\nRetry-After: 12\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: 5\r\nX-Odd:  spaced \r\n\r\n";
            using HttpResponseMessage r = WindowsHttpHandler.BuildResponse(429, raw, new MemoryStream(Encoding.ASCII.GetBytes("hello")));
            Check((int)r.StatusCode == 429, "status");
            Check(r.ReasonPhrase == "Too Many Requests", "reason " + r.ReasonPhrase);
            Check(r.Version == new Version(1, 1), "version " + r.Version);
            Check(r.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(12), "retry-after");
            Check(r.Content.Headers.ContentType?.MediaType == "text/plain", "content type");
            Check(r.Content.Headers.ContentLength == 5, "content length");
            Check(r.Headers.GetValues("X-Odd").Single() == "spaced", "trimmed value");
            Check(r.Content.ReadAsStringAsync().Result == "hello", "body");
            return 8;
        }

        private static int AnUnpackedBodyLosesItsPackedLength()
        {
            string raw = "HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: 1234\r\nContent-Type: application/xml\r\n\r\n";
            using HttpResponseMessage r = WindowsHttpHandler.BuildResponse(200, raw, new MemoryStream(new byte[5000]));
            Check(r.StatusCode == HttpStatusCode.OK, "status");
            Check(r.Content.Headers.ContentLength != 1234, "packed length dropped");
            Check(!r.Content.Headers.ContentEncoding.Any(), "encoding dropped");
            Check(r.Content.Headers.ContentType?.MediaType == "application/xml", "type kept");
            return 4;
        }

        private static int RequestHeadersLeaveOutWhatWinHttpSets()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/api/interpreter");
            request.Headers.TryAddWithoutValidation("Accept", "application/xml");
            request.Headers.TryAddWithoutValidation("User-Agent", ClientIdentity.UserAgent);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-99");
            request.Content = new StringContent("data=x", Encoding.UTF8, "application/x-www-form-urlencoded");
            string text = WindowsHttpHandler.RequestHeaders(request);
            Check(text.Contains("Accept: application/xml\r\n"), "accept");
            Check(text.Contains("User-Agent: " + ClientIdentity.UserAgent + "\r\n"), "user agent kept whole: " + text);
            Check(text.Contains("Range: bytes=0-99\r\n"), "range");
            Check(text.Contains("Content-Type: application/x-www-form-urlencoded; charset=utf-8\r\n"), "content type");
            Check(!text.Contains("Accept-Encoding") && !text.Contains("Content-Length") && !text.Contains("Host:"), "WinHTTP's own headers left out");
            Check(text.EndsWith("\r\n"), "CRLF ended");
            return 6;
        }

        private static int WinHttpErrorsAreNamed()
        {
            Check(WindowsHttpHandler.Describe(12175) == "secure channel failure (12175)", "12175");
            Check(WindowsHttpHandler.Describe(12002) == "timed out (12002)", "12002");
            return 2;
        }

        /// <summary>One GET of overpass-api.de/api/status through WinHTTP with the generic User-Agent; prints the status.</summary>
        /// <param name="post">Instead POST a one-node query to /api/interpreter (request body and gzip path).</param>
        public static async Task<int> Live(bool post = false)
        {
            string? line = null;
            using var handler = WindowsHttpHandler.CreateOrManaged(s => line = s);
            Console.WriteLine(line);
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
            var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, "https://overpass-api.de/api/" + (post ? "interpreter" : "status"));
            request.Headers.TryAddWithoutValidation("User-Agent", ClientIdentity.UserAgent);
            if (post) request.Content = new StringContent("data=" + Uri.EscapeDataString("[out:xml];node(1);out;"), Encoding.UTF8, "application/x-www-form-urlencoded");
            var timer = Stopwatch.StartNew();
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
            string body = await response.Content.ReadAsStringAsync();
            Console.WriteLine("overpass-api.de" + request.RequestUri!.AbsolutePath + ": HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase + " in " + timer.Elapsed.TotalSeconds.ToString("0.0") + " s, HTTP/" + response.Version + ", " + body.Length + " chars");
            Console.WriteLine(body.Split('\n').FirstOrDefault()?.Trim());
            return response.StatusCode == HttpStatusCode.OK ? 0 : 1;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException("Windows HTTP: " + what);
        }
    }
}
