using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace FlickrSlideshow.Core
{
    /// <summary>
    /// Logs every HTTP request/response (URL, headers, status, timing, text bodies, remote IP) to the
    /// VS Output window (Debug) and to a log file. Only active in DEBUG builds via <see cref="CreateHttpClient"/>.
    /// Log file: %TEMP%\FlickrSlideshow\http-trace-yyyyMMdd-HHmmss.log
    /// </summary>
    public sealed class HttpTraceHandler : DelegatingHandler
    {
        private const int MaxBodyChars = 4000;
        private static readonly object FileLock = new();
        private static readonly string LogPath = Path.Combine(
            Path.GetTempPath(), "FlickrSlideshow", $"http-trace-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        private static long _nextId;

        public static string LogFilePath => LogPath;

        private HttpTraceHandler(HttpMessageHandler inner) : base(inner) { }

        /// <summary>Creates a traced client in DEBUG builds and a plain client in Release builds.</summary>
        public static HttpClient CreateHttpClient(TimeSpan? timeout = null)
        {
            HttpClient client;
#if DEBUG
            var socketsHandler = new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                ConnectCallback = async (context, ct) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
                        Write($"CONNECT {context.DnsEndPoint.Host}:{context.DnsEndPoint.Port} -> {socket.RemoteEndPoint}");
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        Write($"CONNECT FAILED {context.DnsEndPoint.Host}:{context.DnsEndPoint.Port}: {ex.GetType().Name}: {ex.Message}");
                        throw;
                    }
                }
            };
            client = new HttpClient(new HttpTraceHandler(socketsHandler));
            Write($"=== HTTP trace started; log file: {LogPath} ===");
#else
            client = new HttpClient();
#endif
            if (timeout.HasValue)
                client.Timeout = timeout.Value;
            return client;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            long id = Interlocked.Increment(ref _nextId);
            var sb = new StringBuilder();
            sb.AppendLine($"--- #{id} REQUEST {DateTime.Now:HH:mm:ss.fff} ---");
            sb.AppendLine($"{request.Method} {Redact(request.RequestUri?.ToString())} HTTP/{request.Version}");
            AppendHeaders(sb, request.Headers);
            if (request.Content != null)
                AppendHeaders(sb, request.Content.Headers);
            Write(sb.ToString());

            var stopwatch = Stopwatch.StartNew();
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Write($"--- #{id} FAILED after {stopwatch.ElapsedMilliseconds} ms: {ex.GetType().Name}: {ex.Message}" +
                      (ex.InnerException != null ? $" (inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message})" : ""));
                throw;
            }

            sb.Clear();
            sb.AppendLine($"--- #{id} RESPONSE after {stopwatch.ElapsedMilliseconds} ms ---");
            sb.AppendLine($"HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}");
            AppendHeaders(sb, response.Headers);
            AppendHeaders(sb, response.Content.Headers);

            var contentType = response.Content.Headers.ContentType?.MediaType;
            bool smallUntyped = contentType == null && response.Content.Headers.ContentLength is > 0 and <= 1024;
            if (IsTextual(contentType) || smallUntyped)
            {
                try
                {
                    // Buffer so the caller can still read the body afterwards
                    await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
                    var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (body.Length > MaxBodyChars)
                        body = body[..MaxBodyChars] + $"... [truncated, {body.Length} chars total]";
                    sb.AppendLine();
                    sb.AppendLine(Redact(body));
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"(could not read body: {ex.Message})");
                }
            }
            else
            {
                sb.AppendLine("(binary body not logged)");
            }

            Write(sb.ToString());
            return response;
        }

        private static bool IsTextual(string? mediaType) =>
            mediaType != null &&
            (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase));

        private static void AppendHeaders(StringBuilder sb, HttpHeaders headers)
        {
            foreach (var header in headers)
                sb.AppendLine($"{header.Key}: {string.Join(", ", header.Value)}");
        }

        private static string Redact(string? text) =>
            text == null ? "" : Regex.Replace(text, @"(api_key=)[^&\s""]+", "$1[redacted]", RegexOptions.IgnoreCase);

        private static void Write(string message)
        {
            Debug.WriteLine(message);
            try
            {
                lock (FileLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                    File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
                }
            }
            catch
            {
                // tracing must never break the app
            }
        }
    }
}
