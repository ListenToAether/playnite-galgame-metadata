using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GalgameMetadata.Shared
{
    /// <summary>Classifies scraping failures so callers can react appropriately instead of guessing.</summary>
    public enum ScrapeErrorKind
    {
        Unknown = 0,
        Network = 1,
        Timeout = 2,
        HttpError = 3,
        RateLimited = 4,
        Unauthorized = 5,
        NotFound = 6,
        ParseError = 7,
        BadData = 8
    }

    /// <summary>Raised when a site rejects the request or returns unusable data.</summary>
    public class ScrapeException : Exception
    {
        public ScrapeErrorKind Kind { get; set; }
        public int? StatusCode { get; set; }
        public string RetryAfter { get; set; }

        public ScrapeException(string message) : this(message, ScrapeErrorKind.Unknown, null, null) { }
        public ScrapeException(string message, Exception inner) : this(message, ScrapeErrorKind.Unknown, null, inner) { }

        public ScrapeException(string message, ScrapeErrorKind kind, int? statusCode = null, Exception inner = null)
            : base(message, inner)
        {
            Kind = kind;
            StatusCode = statusCode;
        }
    }

    public class ScrapedLink
    {
        public string Name { get; set; }
        public string Url { get; set; }

        public ScrapedLink() { }
        public ScrapedLink(string name, string url) { Name = name; Url = url; }
    }

    /// <summary>
    /// Site independent scraping result. The Playnite provider projects this into SDK models;
    /// keeping it free of Playnite types lets the same code run in the console test harness.
    /// </summary>
    public class ScrapedGame
    {
        public string SourceName { get; set; }
        public string SourceId { get; set; }
        public string SiteUrl { get; set; }

        public string Name { get; set; }
        public string OriginalName { get; set; }
        public string ChineseName { get; set; }
        public List<string> Aliases { get; set; }

        public string Description { get; set; }
        public List<string> Developers { get; set; }
        public List<string> Publishers { get; set; }
        public List<string> Tags { get; set; }
        public List<string> Genres { get; set; }
        public List<string> Platforms { get; set; }
        public List<string> Features { get; set; }

        public int? Year { get; set; }
        public int? Month { get; set; }
        public int? Day { get; set; }

        public string CoverUrl { get; set; }
        public string BannerUrl { get; set; }
        public List<string> Screenshots { get; set; }

        public int? CommunityScore { get; set; }
        public double? RawScore { get; set; }
        public bool Nsfw { get; set; }
        public string AgeRating { get; set; }
        public string Series { get; set; }

        public List<ScrapedLink> Links { get; set; }
        public List<ScrapedLink> AssociatedSourceLinks { get; set; }

        /// <summary>
        /// Adds a link unless the url is already present, and only accepts safe URL schemes
        /// (http/https and common game launchers), rejecting javascript:/file:/data: URLs.
        /// </summary>
        public void AddLink(string name, string url, int max)
        {
            if (!UrlUtil.IsSafeLinkUrl(url)) return;
            string cleanUrl = url.Trim();
            if (max > 0 && Links.Count >= max) return;
            foreach (var existing in Links)
            {
                if (existing != null && string.Equals(existing.Url, cleanUrl, StringComparison.OrdinalIgnoreCase)) return;
            }
            Links.Add(new ScrapedLink(string.IsNullOrWhiteSpace(name) ? cleanUrl : name.Trim(), cleanUrl));
        }

        public ScrapedGame()
        {
            Aliases = new List<string>();
            Developers = new List<string>();
            Publishers = new List<string>();
            Tags = new List<string>();
            Genres = new List<string>();
            Platforms = new List<string>();
            Features = new List<string>();
            Screenshots = new List<string>();
            Links = new List<ScrapedLink>();
            AssociatedSourceLinks = new List<ScrapedLink>();
        }
    }

    /// <summary>
    /// Per-host request gate that spaces request starts by minIntervalMs.
    /// Uses one queuing gate per host: cancelled callers leave the queue cleanly and never
    /// leak future "reservation" slots into other callers (the old bug).
    /// </summary>
    public static class Throttle
    {
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, DateTime> LastStart = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly object LastSync = new object();

        public static async Task WaitAsync(Uri uri, int minIntervalMs, CancellationToken cancel)
        {
            if (uri == null) return;
            if (minIntervalMs <= 0)
            {
                cancel.ThrowIfCancellationRequested();
                return;
            }

            var host = uri.Host;
            var gate = Gates.GetOrAdd(host, delegate { return new SemaphoreSlim(1, 1); });

            await gate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                DateTime last;
                lock (LastSync)
                {
                    if (!LastStart.TryGetValue(host, out last)) last = DateTime.MinValue;
                }

                var earliest = last == DateTime.MinValue ? DateTime.UtcNow : last.AddMilliseconds(minIntervalMs);
                var delay = earliest - DateTime.UtcNow;
                if (delay.TotalMilliseconds > 0)
                {
                    await Task.Delay(delay, cancel).ConfigureAwait(false);
                }

                cancel.ThrowIfCancellationRequested();
                lock (LastSync)
                {
                    LastStart[host] = DateTime.UtcNow;
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>Result of an HTTP GET where error bodies and status codes are needed.</summary>
    public class HttpResult
    {
        public int StatusCode { get; set; }
        public bool IsSuccess { get; set; }
        public string Body { get; set; }
        public string RetryAfter { get; set; }
    }

    /// <summary>Small HTTP client shared by all providers, with unified error wrapping and bounded retry/backoff.</summary>
    public static class Http
    {
        public const string DefaultUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private const int MaxTextBytes = 50 * 1024 * 1024;   // 50 MB safety cap for API payloads
        private const int MaxImageBytes = 40 * 1024 * 1024;  // 40 MB safety cap for a single image
        private const int MaxRetryAfterSeconds = 60;         // never sleep longer than 60s on Retry-After

        private static readonly HttpClient Client = CreateClient();
        private static readonly object InitSync = new object();
        private static bool _tlsConfigured;

        private static HttpClient CreateClient()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                ServicePointManager.Expect100Continue = false;
            }
            catch { }

            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true,
                UseCookies = true,
                CookieContainer = new CookieContainer(),
                MaxAutomaticRedirections = 8
            };
            var client = new HttpClient(handler);
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,ja;q=0.8,en;q=0.7");
            return client;
        }

        public static void EnsureTls()
        {
            lock (InitSync)
            {
                if (_tlsConfigured) return;
                _tlsConfigured = true;
                try
                {
                    // Only opt into TLS 1.2; do not enable obsolete TLS 1.1/1.0 on the host process.
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                }
                catch { }
            }
        }

        private sealed class RawResult
        {
            public int StatusCode;
            public bool IsSuccess;
            public byte[] Bytes;
            public string RetryAfter;
        }

        public static async Task<string> GetStringAsync(
            string url,
            IDictionary<string, string> headers = null,
            int minIntervalMs = 0,
            CancellationToken cancel = default(CancellationToken))
        {
            var result = await GetAsync(url, headers, minIntervalMs, cancel).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                throw BuildHttpException(url, result.StatusCode, result.Body, result.RetryAfter);
            }
            return result.Body;
        }

        public static async Task<JsonValue> GetJsonAsync(
            string url,
            IDictionary<string, string> headers = null,
            int minIntervalMs = 0,
            CancellationToken cancel = default(CancellationToken))
        {
            var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Accept", "application/json" }
            };
            if (headers != null)
                foreach (var kv in headers) h[kv.Key] = kv.Value;

            var body = await GetStringAsync(url, h, minIntervalMs, cancel).ConfigureAwait(false);
            JsonValue json;
            if (!JsonValue.TryParse(body, out json) || json == null || json.IsNull)
                throw new ScrapeException("Response was not valid JSON: " + Snippet(body), ScrapeErrorKind.ParseError);
            return json;
        }

        public static async Task<byte[]> GetBytesAsync(
            string url,
            IDictionary<string, string> headers = null,
            int minIntervalMs = 0,
            CancellationToken cancel = default(CancellationToken))
        {
            var raw = await SendWithRetryAsync(url, headers, minIntervalMs, cancel, true, MaxImageBytes).ConfigureAwait(false);
            if (!raw.IsSuccess)
            {
                throw BuildHttpException(url, raw.StatusCode, null, raw.RetryAfter);
            }
            return raw.Bytes;
        }

        /// <summary>GET that returns error bodies and status codes without throwing on non-2xx HTTP responses.</summary>
        public static async Task<HttpResult> GetAsync(
            string url,
            IDictionary<string, string> headers = null,
            int minIntervalMs = 0,
            CancellationToken cancel = default(CancellationToken))
        {
            var raw = await SendWithRetryAsync(url, headers, minIntervalMs, cancel, false, MaxTextBytes).ConfigureAwait(false);
            return new HttpResult
            {
                StatusCode = raw.StatusCode,
                IsSuccess = raw.IsSuccess,
                Body = DecodeText(raw.Bytes),
                RetryAfter = raw.RetryAfter
            };
        }

        public static ScrapeException BuildHttpException(string url, int statusCode, string body, string retryAfter)
        {
            string host = url;
            try { host = new Uri(url).Host; } catch { }
            ScrapeErrorKind kind;
            switch (statusCode)
            {
                case 401:
                case 403:
                    kind = ScrapeErrorKind.Unauthorized;
                    break;
                case 404:
                    kind = ScrapeErrorKind.NotFound;
                    break;
                case 429:
                    kind = ScrapeErrorKind.RateLimited;
                    break;
                default:
                    kind = ScrapeErrorKind.HttpError;
                    break;
            }
            var msg = string.Format("{0} returned HTTP {1}{2}",
                host, statusCode, kind == ScrapeErrorKind.RateLimited ? " (rate limited)" : string.Empty);
            if (!string.IsNullOrEmpty(body))
                msg += " (response: " + Snippet(body, 180) + ")";
            var ex = new ScrapeException(msg, kind, statusCode);
            ex.RetryAfter = retryAfter;
            return ex;
        }

        private static async Task<RawResult> SendWithRetryAsync(
            string url,
            IDictionary<string, string> headers,
            int minIntervalMs,
            CancellationToken cancel,
            bool readAsBytes,
            long maxBytes)
        {
            EnsureTls();
            Uri uri;
            try { uri = new Uri(url); }
            catch (Exception ex) { throw new ScrapeException("Invalid request URL.", ScrapeErrorKind.BadData, null, ex); }

            const int maxAttempts = 3;
            Exception lastTransient = null;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                await Throttle.WaitAsync(uri, minIntervalMs, cancel).ConfigureAwait(false);

                HttpResponseMessage response = null;
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                    {
                        if (headers != null)
                        {
                            foreach (var kv in headers)
                            {
                                if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                                try { request.Headers.TryAddWithoutValidation(kv.Key, kv.Value); } catch { }
                            }
                        }

                        response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancel).ConfigureAwait(false);
                    }

                    int statusCode = (int)response.StatusCode;
                    bool success = response.IsSuccessStatusCode;
                    string retryAfter = ReadRetryAfterHeader(response);

                    // Read Retry-After from response before deciding to back off on 429 / 5xx.
                    if (!success && attempt < maxAttempts - 1 && (statusCode == 429 || statusCode == 503))
                    {
                        double waitSec;
                        if (!TryParseSeconds(retryAfter, out waitSec))
                        {
                            waitSec = (statusCode == 429) ? 5.0 : 3.0 * (attempt + 1);
                        }
                        if (waitSec <= MaxRetryAfterSeconds)
                        {
                            response.Dispose();
                            response = null;
                            if (waitSec > 0)
                                await Task.Delay(TimeSpan.FromSeconds(waitSec), cancel).ConfigureAwait(false);
                            continue;
                        }
                        // Long Retry-After (e.g. daily quota exhausted): do not sleep or hammer, return it immediately.
                    }
                    else if (!success && attempt < maxAttempts - 1 && statusCode >= 500 && statusCode != 501 && statusCode != 505)
                    {
                        response.Dispose();
                        response = null;
                        await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), cancel).ConfigureAwait(false);
                        continue;
                    }

                    using (response)
                    {
                        var bytes = await ReadBoundedBytesAsync(response.Content, maxBytes, cancel).ConfigureAwait(false);
                        return new RawResult
                        {
                            StatusCode = statusCode,
                            IsSuccess = success,
                            Bytes = bytes,
                            RetryAfter = retryAfter
                        };
                    }
                }
                catch (OperationCanceledException ex)
                {
                    if (response != null) response.Dispose();
                    // True caller cancellation must always propagate unchanged.
                    if (cancel.IsCancellationRequested) throw;
                    // HttpClient.Timeout surfaces as TaskCanceledException: treat as a retryable timeout.
                    lastTransient = new ScrapeException(
                        "Request to " + uri.Host + " timed out.", ScrapeErrorKind.Timeout, null, ex);
                }
                catch (HttpRequestException ex)
                {
                    if (response != null) response.Dispose();
                    lastTransient = new ScrapeException(
                        "Network error contacting " + uri.Host + ": " + ex.Message, ScrapeErrorKind.Network, null, ex);
                }

                if (attempt < maxAttempts - 1)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5 * (attempt + 1)), cancel).ConfigureAwait(false);
                }
            }

            var lastEx = lastTransient as ScrapeException;
            if (lastEx != null) throw lastEx;
            throw new ScrapeException("Request failed after retries.", ScrapeErrorKind.Network, null, lastTransient);
        }

        private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, long maxBytes, CancellationToken cancel)
        {
            if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
                throw new ScrapeException("HTTP response is too large (exceeds " + (maxBytes / (1024 * 1024)) + " MB).", ScrapeErrorKind.BadData);

            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var ms = new MemoryStream())
            {
                var buffer = new byte[16384];
                long total = 0;
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length, cancel).ConfigureAwait(false);
                    if (read <= 0) break;
                    total += read;
                    if (total > maxBytes)
                        throw new ScrapeException("HTTP response exceeded the maximum size limit.", ScrapeErrorKind.BadData);
                    ms.Write(buffer, 0, read);
                }
                return ms.ToArray();
            }
        }

        private static string DecodeText(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return string.Empty;
            using (var ms = new MemoryStream(bytes))
            using (var reader = new StreamReader(ms, Encoding.UTF8, true))
            {
                return reader.ReadToEnd();
            }
        }

        private static string ReadRetryAfterHeader(HttpResponseMessage response)
        {
            if (response == null) return null;
            IEnumerable<string> values;
            if (response.Headers.TryGetValues("Retry-After", out values))
            {
                foreach (var v in values) if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            }
            return null;
        }

        private static bool TryParseSeconds(string retryAfter, out double seconds)
        {
            seconds = 0;
            if (string.IsNullOrWhiteSpace(retryAfter)) return false;
            double numeric;
            if (double.TryParse(retryAfter.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out numeric) && numeric >= 0)
            {
                seconds = numeric;
                return true;
            }
            DateTimeOffset when;
            if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out when))
            {
                seconds = (when.UtcDateTime - DateTime.UtcNow).TotalSeconds;
                if (seconds < 0) seconds = 0;
                return true;
            }
            return false;
        }

        private static string Snippet(string body)
        {
            return Snippet(body, 200);
        }

        private static string Snippet(string body, int maxLen)
        {
            if (string.IsNullOrEmpty(body)) return string.Empty;
            var text = body.Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length > maxLen) text = text.Substring(0, maxLen) + "...";
            return text.Length == 0 ? string.Empty : ": " + text;
        }
    }

    /// <summary>Title normalisation and fuzzy matching used to pick a search hit.</summary>
    public static class Text
    {
        private static readonly char[] StripChars = new[]
        {
            ' ', '\t', '\r', '\n', '\u3000', '!', '"', '#', '$', '%', '&', '\'', '(', ')', '*', '+', ',', '-', '.', '/',
            ':', ';', '<', '=', '>', '?', '@', '[', '\\', ']', '^', '_', '`', '{', '|', '}', '~',
            '\u00b7', '\u2022', '\u2026', '\u2018', '\u2019', '\u201c', '\u201d', '\u2013', '\u2014',
            '\uff01', '\uff02', '\uff03', '\uff04', '\uff05', '\uff06', '\uff07', '\uff08', '\uff09', '\uff0a',
            '\uff0b', '\uff0c', '\uff0d', '\uff0e', '\uff0f', '\uff1a', '\uff1b', '\uff1c', '\uff1d', '\uff1e',
            '\uff1f', '\uff20', '\uff3b', '\uff3c', '\uff3d', '\uff3e', '\uff3f', '\uff40', '\uff5b', '\uff5c',
            '\uff5d', '\uff5e', '\u3001', '\u3002', '\u300a', '\u300b', '\u3008', '\u3009', '\u3010', '\u3011',
            '\u3014', '\u3015', '\uff5f', '\uff60'
        };

        private static readonly HashSet<char> StripSet;
        private static readonly Dictionary<char, char> WidthMap = new Dictionary<char, char>();
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(3);

        static Text()
        {
            StripSet = new HashSet<char>(StripChars);
            for (char c = '\uff01'; c <= '\uff5e'; c++)
                WidthMap[c] = (char)(c - 0xFEE0);
            WidthMap['\u3000'] = ' ';
        }

        /// <summary>Lowercase, width folded, punctuation and whitespace removed.</summary>
        public static string Normalize(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var sb = new StringBuilder(value.Length);
            foreach (var raw in value)
            {
                char c = raw;
                char mapped;
                if (WidthMap.TryGetValue(c, out mapped)) c = mapped;
                if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                if (StripSet.Contains(c)) continue;
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Dice coefficient over character bigrams (true formula) plus conservative containment bonus.</summary>
        public static double Similarity(string a, string b)
        {
            var x = Normalize(a);
            var y = Normalize(b);
            if (x.Length == 0 || y.Length == 0) return 0;
            if (x == y) return 1.0;

            int xCount = x.Length - 1;
            int yCount = y.Length - 1;
            // With a single character after normalization there are no bigrams: do not invent matches.
            if (xCount == 0 || yCount == 0) return 0;

            var grams = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < xCount; i++)
            {
                var g = x.Substring(i, 2);
                int n;
                grams.TryGetValue(g, out n);
                grams[g] = n + 1;
            }
            int hits = 0;
            for (int i = 0; i < yCount; i++)
            {
                var g = y.Substring(i, 2);
                int n;
                if (grams.TryGetValue(g, out n) && n > 0)
                {
                    grams[g] = n - 1;
                    hits++;
                }
            }

            // True Dice denominator is (x bigram count + y bigram count).
            double dice = (2.0 * hits) / (double)(xCount + yCount);

            // Containment: only for strings of at least 2 normalized characters, and scaled by coverage
            // so short prefixes cannot masquerade as an exact (>=0.85) match.
            if (x.Length >= 2 && y.Length >= 2 &&
                (x.IndexOf(y, StringComparison.Ordinal) >= 0 || y.IndexOf(x, StringComparison.Ordinal) >= 0))
            {
                double ratio = (double)Math.Min(x.Length, y.Length) / Math.Max(x.Length, y.Length);
                double containmentScore = 0.50 + 0.30 * ratio;
                dice = Math.Max(dice, containmentScore);
            }

            return Math.Min(1.0, Math.Max(0.0, dice));
        }

        /// <summary>Picks the best matching item, or -1 when nothing is similar enough.</summary>
        public static int BestIndex<T>(IList<T> items, Func<T, IEnumerable<string>> names, string query, double threshold)
        {
            double ignored;
            return BestIndex(items, names, query, threshold, out ignored);
        }

        public static int BestIndex<T>(IList<T> items, Func<T, IEnumerable<string>> names, string query, double threshold, out double bestRawScore)
        {
            bestRawScore = 0;
            if (items == null || items.Count == 0) return -1;
            int best = -1;
            double bestScore = -1;
            for (int i = 0; i < items.Count; i++)
            {
                double score = 0;
                var candidateNames = names != null ? names(items[i]) : null;
                if (candidateNames == null) continue;
                foreach (var name in candidateNames)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    score = Math.Max(score, Similarity(name, query));
                }
                if (score > bestScore + 1e-9)
                {
                    bestScore = score;
                    best = i;
                    bestRawScore = score;
                }
            }
            return bestScore >= threshold ? best : -1;
        }

        public static string StripHtml(string html)
        {
            if (string.IsNullOrEmpty(html)) return null;
            try
            {
                var text = html;
                text = Regex.Replace(text, @"(?i)<br\s*/?>", "\n", RegexOptions.None, RegexTimeout);
                text = Regex.Replace(text, @"(?i)</p\s*>", "\n\n", RegexOptions.None, RegexTimeout);
                text = Regex.Replace(text, @"(?i)<li[^>]*>", "\n- ", RegexOptions.None, RegexTimeout);
                text = Regex.Replace(text, "<[^>]+>", string.Empty, RegexOptions.None, RegexTimeout);
                text = WebUtility.HtmlDecode(text);
                return CleanDescription(text);
            }
            catch (RegexMatchTimeoutException)
            {
                return CleanDescription(Regex.Replace(html, "<[^>]+>", string.Empty));
            }
        }

        /// <summary>Removes BBCode and Markdown link syntax while keeping readable text.</summary>
        public static string StripMarkup(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            try
            {
                var value = text;
                value = Regex.Replace(value, @"\[url=[^\]]*\]", string.Empty, RegexOptions.IgnoreCase, RegexTimeout);
                value = Regex.Replace(value, @"\[/url\]", string.Empty, RegexOptions.IgnoreCase, RegexTimeout);
                value = Regex.Replace(value, @"\[/?(?:b|i|u|s|quote|code|spoiler|spoilerbox|size|color|font|center|left|right|list|\*|img)[^\]\[]*\]",
                    string.Empty, RegexOptions.IgnoreCase, RegexTimeout);
                value = Regex.Replace(value, @"\[([^\]]+)\]\([^)]*\)", "$1", RegexOptions.None, RegexTimeout);
                value = Regex.Replace(value, @"\*\*|__|\\\r?\n", string.Empty, RegexOptions.None, RegexTimeout);
                value = Regex.Replace(value, @"(?m)^[ \t]*\\[ \t]*$", string.Empty, RegexOptions.None, RegexTimeout);
                return value;
            }
            catch (RegexMatchTimeoutException)
            {
                return text;
            }
        }

        public static string CleanDescription(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var sb = new StringBuilder();
            int blanks = 0;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                if (line.Trim().Length == 0)
                {
                    blanks++;
                    continue;
                }
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                    if (blanks > 0) sb.Append('\n');
                }
                sb.Append(line.TrimStart());
                blanks = 0;
            }
            var result = sb.ToString().Trim();
            return result.Length == 0 ? null : result;
        }

        public static string CleanBlock(string value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            bool looksLikeHtml;
            try
            {
                // Do not allow spaces after '<' so plain-text math like "a < p" is never mistaken for HTML.
                looksLikeHtml = Regex.IsMatch(value,
                    @"</?(?:br|p|div|span|li|ul|ol|a|b|i|u|em|strong|h[1-6])\b[^>]*>",
                    RegexOptions.IgnoreCase, RegexTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                looksLikeHtml = false;
            }
            return looksLikeHtml ? StripHtml(value) : CleanDescription(StripMarkup(value));
        }

        /// <summary>Turns plain text into HTML Playnite renders (escaping &lt;, &gt;, &amp; and converting line breaks).</summary>
        public static string ToHtml(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var value = text.Replace("\r\n", "\n").Replace('\r', '\n');
            var sb = new StringBuilder(value.Length + 32);
            foreach (var c in value)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '\n': sb.Append("<br>\n"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        public static string JoinParagraphs(IEnumerable<string> parts)
        {
            if (parts == null) return null;
            var list = parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
            return list.Count == 0 ? null : CleanDescription(string.Join("\n\n", list));
        }

        public static string FirstNonEmpty(params string[] values)
        {
            if (values == null) return null;
            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            }
            return null;
        }

        /// <summary>Parses "2016-07-01", "2016/7/1", "2016年7月1日", "2016-07", "2016" or ISO timestamps safely.</summary>
        public static void ParseDate(string value, out int? year, out int? month, out int? day)
        {
            year = null; month = null; day = null;
            if (string.IsNullOrWhiteSpace(value)) return;
            var s = value.Trim();
            int t = s.IndexOf('T');
            if (t > 0) s = s.Substring(0, t);
            s = s.Replace('年', '-').Replace('月', '-').Replace("日", string.Empty);
            s = s.Replace('/', '-').Replace('.', '-');
            var parts = s.Split(new[] { '-' }, StringSplitOptions.RemoveEmptyEntries);

            int y, m, d;
            if (parts.Length >= 1 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out y) && y > 1900 && y < 2200)
                year = y;
            else
                return; // no valid year -> do not emit orphan month/day

            if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out m) && m >= 1 && m <= 12)
                month = m;

            if (month.HasValue && parts.Length >= 3)
            {
                var dayPart = parts[2];
                int keep = 0;
                while (keep < dayPart.Length && char.IsDigit(dayPart[keep])) keep++;
                if (keep > 0 && int.TryParse(dayPart.Substring(0, keep), NumberStyles.Integer, CultureInfo.InvariantCulture, out d) &&
                    d >= 1 && d <= DateTime.DaysInMonth(year.Value, month.Value))
                {
                    day = d;
                }
            }
        }

        public static int? ScoreToHundred(double? value, double max)
        {
            if (!value.HasValue || max <= 0) return null;
            if (value.Value <= 0) return null;
            var scaled = value.Value / max * 100.0;
            if (scaled > 100) scaled = 100;
            if (scaled < 0) scaled = 0;
            return (int)Math.Round(scaled);
        }
    }

    /// <summary>Downloads remote images so Playnite never has to guess headers.</summary>
    public static class Images
    {
        public static async Task<byte[]> TryDownload(string url, string referer, CancellationToken cancel)
        {
            return await TryDownload(url, referer, cancel, 100).ConfigureAwait(false);
        }

        public static async Task<byte[]> TryDownload(string url, string referer, CancellationToken cancel, int minIntervalMs)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            try
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(referer)) headers["Referer"] = referer;
                // Per-image timeout of 25 seconds (linked with the caller's cancellation token).
                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    linkedCts.CancelAfter(TimeSpan.FromSeconds(25));
                    try
                    {
                        return await Http.GetBytesAsync(url.Trim(), headers, minIntervalMs, linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (cancel.IsCancellationRequested) throw;
                        // Per-image timeout only: treat missing image gracefully.
                        return null;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ScrapeException)
            {
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
