using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GalgameMetadata.Shared
{
    /// <summary>One search result as returned by a site, before the detail request.</summary>
    public class SearchHit
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string AltTitle { get; set; }
        public string Developer { get; set; }
        public int? Year { get; set; }
        public string CoverUrl { get; set; }
        public string Url { get; set; }
        public JsonValue Raw { get; set; }
    }

    /// <summary>User settings translated into scraper options.</summary>
    public class FetchOptions
    {
        public bool PreferChineseTitle { get; set; }
        public bool PreferChineseDescription { get; set; }
        public bool IncludeNsfw { get; set; }
        public int MaxTags { get; set; }
        public bool DownloadCover { get; set; }
        public bool DownloadScreenshots { get; set; }
        public bool AcceptBestGuess { get; set; }
        /// <summary>Per-request API token (used by TouchGAL), avoiding shared singleton mutation races.</summary>
        public string ApiToken { get; set; }

        public FetchOptions()
        {
            MaxTags = 0;
            DownloadCover = true;
            DownloadScreenshots = true;
            IncludeNsfw = true;
        }
    }

    public interface ISiteSource
    {
        string Name { get; }
        string SiteKey { get; }
        string HomeUrl { get; }

        /// <summary>Known image CDN hosts (subdomain-inclusive) used to gate image downloads and block SSRF.</summary>
        IEnumerable<string> ImageHosts { get; }

        bool TryParseId(string url, out string id);
        string PageUrl(string id);
        Task<List<SearchHit>> SearchAsync(string query, int limit, FetchOptions options, CancellationToken cancel);
        Task<ScrapedGame> GetAsync(SearchHit hit, FetchOptions options, CancellationToken cancel);
    }

    /// <summary>Turns "this Playnite game" into "a scraped game from this site".</summary>
    public static class SourceResolver
    {
        private const double DirectAcceptScore = 0.88;
        private const double DetailConfirmScore = 0.85;
        private const double PreselectScore = 0.62;

        public static async Task<ScrapedGame> ResolveAsync(
            ISiteSource source,
            string gameName,
            IEnumerable<string> existingUrls,
            FetchOptions options,
            CancellationToken cancel)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (options == null) options = new FetchOptions();
            cancel.ThrowIfCancellationRequested();

            Exception lastLinkError = null;
            var linkIds = new List<string>();
            if (existingUrls != null)
            {
                foreach (var url in existingUrls)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    string id;
                    if (!source.TryParseId(url, out id) || string.IsNullOrEmpty(id)) continue;
                    if (linkIds.Contains(id)) continue;
                    linkIds.Add(id);

                    try
                    {
                        var game = await source.GetAsync(
                            new SearchHit { Id = id, Title = gameName, Url = source.PageUrl(id) },
                            options, cancel).ConfigureAwait(false);
                        if (game != null) return game;
                    }
                    catch (OperationCanceledException)
                    {
                        if (cancel.IsCancellationRequested) throw;
                        lastLinkError = new ScrapeException("Request timed out while loading linked game.", ScrapeErrorKind.Timeout);
                    }
                    catch (ScrapeException ex)
                    {
                        // Rate limits and auth failures must never trigger fallback request storms.
                        if (ex.Kind == ScrapeErrorKind.RateLimited || ex.Kind == ScrapeErrorKind.Unauthorized)
                            throw;
                        // NotFound (dead link), network glitch or transient server error: try next link or name search.
                        lastLinkError = ex;
                    }
                    catch (Exception ex)
                    {
                        lastLinkError = ex;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(gameName))
            {
                if (lastLinkError != null) throw new ScrapeException(lastLinkError.Message, lastLinkError);
                throw new ScrapeException("This game has no name to search with.", ScrapeErrorKind.BadData);
            }

            var query = gameName.Trim();
            List<SearchHit> hits;
            try
            {
                hits = await source.SearchAsync(query, 15, options, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancel.IsCancellationRequested) throw;
                if (lastLinkError != null)
                    throw new ScrapeException(lastLinkError.Message + " (fallback name search also timed out).", lastLinkError);
                throw;
            }
            catch (ScrapeException searchEx)
            {
                if (lastLinkError != null)
                    throw new ScrapeException(lastLinkError.Message + " | Name search also failed: " + searchEx.Message, searchEx.Kind, searchEx.StatusCode, searchEx);
                throw;
            }

            if (hits == null || hits.Count == 0)
            {
                if (lastLinkError != null)
                    throw new ScrapeException(string.Format("{0}: {1}; and no search results for \"{2}\".", source.Name, lastLinkError.Message, query), lastLinkError);
                throw new ScrapeException(string.Format("{0} found no results for \"{1}\".", source.Name, query), ScrapeErrorKind.NotFound);
            }

            double bestSim;
            int bestIdx = Text.BestIndex(hits, h => new[] { h.Title, h.AltTitle }, query, PreselectScore, out bestSim);
            if (bestIdx >= 0 && bestSim >= DirectAcceptScore)
            {
                return await GetDetailOrWrapAsync(source, hits[bestIdx], options, cancel).ConfigureAwait(false);
            }

            // Confirm candidates against their full title set (including aliases) from detail pages.
            var toInspect = new List<int>();
            if (bestIdx >= 0) toInspect.Add(bestIdx);
            for (int i = 0; i < hits.Count && toInspect.Count < 3; i++)
            {
                if (!toInspect.Contains(i)) toInspect.Add(i);
            }

            ScrapedGame bestCandidate = null;
            double bestDetailScore = -1;
            int bestCandidateOrder = int.MaxValue;
            Exception lastDetailError = null;
            bool anyDetailLoaded = false;

            foreach (int i in toInspect)
            {
                cancel.ThrowIfCancellationRequested();
                ScrapedGame candidate;
                try
                {
                    candidate = await source.GetAsync(hits[i], options, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    if (cancel.IsCancellationRequested) throw;
                    lastDetailError = ex;
                    continue;
                }
                catch (ScrapeException ex)
                {
                    // If the site is rate limiting or rejecting credentials, stop immediately.
                    if (ex.Kind == ScrapeErrorKind.RateLimited || ex.Kind == ScrapeErrorKind.Unauthorized)
                        throw;
                    lastDetailError = ex;
                    continue;
                }

                if (candidate == null) continue;
                anyDetailLoaded = true;
                double score = TitleScore(candidate, query);
                if (score > bestDetailScore + 1e-9)
                {
                    bestDetailScore = score;
                    bestCandidate = candidate;
                    bestCandidateOrder = i;
                }
            }

            if (anyDetailLoaded && bestCandidate != null)
            {
                if (bestDetailScore >= DetailConfirmScore)
                    return bestCandidate;
                if (options.AcceptBestGuess)
                    return bestCandidate;
            }

            if (!anyDetailLoaded && lastDetailError != null)
            {
                throw new ScrapeException(
                    string.Format("{0}: failed to load details for candidate \"{1}\": {2}", source.Name, hits[0].Title, lastDetailError.Message),
                    lastDetailError);
            }

            // Very strong low-title fallback: only when query and the ONLY candidate's full title set are identical-ish,
            // which is already handled by bestDetailScore >= DetailConfirmScore above. Otherwise refuse to guess.
            throw new ScrapeException(string.Format(
                "{0} found no confident match for \"{1}\". Closest result: \"{2}\" (match {3:P0}). Enable \"Accept the closest result\" or add the site's page URL to the game's links to use it.",
                source.Name, query, hits[0].Title, Math.Max(0, bestDetailScore)), ScrapeErrorKind.NotFound);
        }

        private static async Task<ScrapedGame> GetDetailOrWrapAsync(ISiteSource source, SearchHit hit, FetchOptions options, CancellationToken cancel)
        {
            try
            {
                return await source.GetAsync(hit, options, cancel).ConfigureAwait(false);
            }
            catch (ScrapeException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ScrapeException(ex.Message, ex);
            }
        }

        private static double TitleScore(ScrapedGame game, string query)
        {
            if (game == null) return 0;
            double score = 0;
            var titles = new List<string> { game.Name, game.OriginalName, game.ChineseName };
            if (game.Aliases != null) titles.AddRange(game.Aliases);
            foreach (var title in titles)
            {
                if (string.IsNullOrWhiteSpace(title)) continue;
                score = Math.Max(score, Text.Similarity(title, query));
            }
            return score;
        }
    }

    /// <summary>Maps site specific platform codes onto normalized Playnite platform names.</summary>
    public static class PlatformMap
    {
        private static readonly Dictionary<string, string> CodeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "win", "PC (Windows)" }, { "windows", "PC (Windows)" }, { "pc", "PC (Windows)" }, { "win32", "PC (Windows)" }, { "w", "PC (Windows)" }, { "pc windows", "PC (Windows)" }, { "pc (windows)", "PC (Windows)" }, { "pc_windows", "PC (Windows)" },
            { "and", "Android" }, { "android", "Android" }, { "andriod", "Android" }, { "apk", "Android" }, { "安卓", "Android" },
            { "ios", "iOS" }, { "iphone", "iOS" }, { "ipad", "iOS" }, { "ipa", "iOS" },
            { "mac", "Macintosh" }, { "macos", "Macintosh" }, { "osx", "Macintosh" }, { "macintosh", "Macintosh" },
            { "linux", "PC (Linux)" }, { "lin", "PC (Linux)" }, { "pc linux", "PC (Linux)" }, { "pc (linux)", "PC (Linux)" }, { "pc_linux", "PC (Linux)" },
            { "dos", "PC (DOS)" }, { "ms-dos", "PC (DOS)" }, { "pc dos", "PC (DOS)" }, { "pc (dos)", "PC (DOS)" }, { "pc_dos", "PC (DOS)" },
            { "ps", "Sony PlayStation" }, { "ps1", "Sony PlayStation" }, { "psx", "Sony PlayStation" }, { "playstation", "Sony PlayStation" }, { "sony playstation", "Sony PlayStation" }, { "sony_playstation", "Sony PlayStation" },
            { "ps2", "Sony PlayStation 2" }, { "playstation 2", "Sony PlayStation 2" }, { "sony playstation 2", "Sony PlayStation 2" }, { "sony_playstation2", "Sony PlayStation 2" },
            { "ps3", "Sony PlayStation 3" }, { "playstation 3", "Sony PlayStation 3" }, { "sony playstation 3", "Sony PlayStation 3" }, { "sony_playstation3", "Sony PlayStation 3" },
            { "ps4", "Sony PlayStation 4" }, { "playstation 4", "Sony PlayStation 4" }, { "sony playstation 4", "Sony PlayStation 4" }, { "sony_playstation4", "Sony PlayStation 4" },
            { "ps5", "Sony PlayStation 5" }, { "playstation 5", "Sony PlayStation 5" }, { "sony playstation 5", "Sony PlayStation 5" }, { "sony_playstation5", "Sony PlayStation 5" },
            { "psp", "Sony PlayStation Portable" }, { "playstation portable", "Sony PlayStation Portable" }, { "sony playstation portable", "Sony PlayStation Portable" }, { "sony psp", "Sony PlayStation Portable" },
            { "psv", "Sony PlayStation Vita" }, { "psvita", "Sony PlayStation Vita" }, { "ps vita", "Sony PlayStation Vita" }, { "vita", "Sony PlayStation Vita" }, { "playstation vita", "Sony PlayStation Vita" }, { "sony playstation vita", "Sony PlayStation Vita" }, { "sony_vita", "Sony PlayStation Vita" },
            { "sw", "Nintendo Switch" }, { "swi", "Nintendo Switch" }, { "switch", "Nintendo Switch" }, { "ns", "Nintendo Switch" }, { "nintendo switch", "Nintendo Switch" }, { "nintendo_switch", "Nintendo Switch" },
            { "sw2", "Nintendo Switch 2" }, { "switch 2", "Nintendo Switch 2" }, { "nintendo switch 2", "Nintendo Switch 2" }, { "nintendo_switch2", "Nintendo Switch 2" },
            { "3ds", "Nintendo 3DS" }, { "n3d", "Nintendo 3DS" }, { "n3ds", "Nintendo 3DS" }, { "nintendo 3ds", "Nintendo 3DS" },
            { "ds", "Nintendo DS" }, { "nds", "Nintendo DS" }, { "nintendo ds", "Nintendo DS" },
            { "gba", "Nintendo Game Boy Advance" }, { "game boy advance", "Nintendo Game Boy Advance" }, { "gameboy advance", "Nintendo Game Boy Advance" },
            { "gbc", "Nintendo Game Boy Color" }, { "game boy color", "Nintendo Game Boy Color" },
            { "gb", "Nintendo Game Boy" }, { "game boy", "Nintendo Game Boy" }, { "gameboy", "Nintendo Game Boy" },
            { "ngc", "Nintendo GameCube" }, { "gc", "Nintendo GameCube" }, { "gamecube", "Nintendo GameCube" }, { "game cube", "Nintendo GameCube" },
            { "wii", "Nintendo Wii" }, { "nintendo wii", "Nintendo Wii" },
            { "wiiu", "Nintendo Wii U" }, { "wii u", "Nintendo Wii U" }, { "wiu", "Nintendo Wii U" }, { "nintendo wii u", "Nintendo Wii U" },
            { "nes", "Nintendo Entertainment System" }, { "nintendo_nes", "Nintendo Entertainment System" },
            { "dc", "Sega Dreamcast" }, { "drc", "Sega Dreamcast" }, { "dreamcast", "Sega Dreamcast" },
            { "xbox", "Microsoft Xbox" }, { "xbox360", "Xbox 360" }, { "xb3", "Xbox 360" }, { "xb360", "Xbox 360" }, { "xbox 360", "Xbox 360" },
            { "xbo", "Xbox One" }, { "xb1", "Xbox One" }, { "xbox one", "Xbox One" },
            { "xxs", "Xbox Series X|S" }, { "xbox series", "Xbox Series X|S" }
        };

        private static readonly Dictionary<string, string> SpecIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "PC (Windows)", "pc_windows" },
            { "PC (Linux)", "pc_linux" },
            { "PC (DOS)", "pc_dos" },
            { "Macintosh", "macintosh" },
            { "Sony PlayStation", "sony_playstation" },
            { "Sony PlayStation 2", "sony_playstation2" },
            { "Sony PlayStation 3", "sony_playstation3" },
            { "Sony PlayStation 4", "sony_playstation4" },
            { "Sony PlayStation 5", "sony_playstation5" },
            { "Sony PlayStation Portable", "sony_psp" },
            { "Sony PlayStation Vita", "sony_vita" },
            { "Nintendo Switch", "nintendo_switch" },
            { "Nintendo Switch 2", "nintendo_switch2" },
            { "Nintendo 3DS", "nintendo_3ds" },
            { "Nintendo DS", "nintendo_ds" },
            { "Nintendo Game Boy Advance", "nintendo_gameboyadvance" },
            { "Nintendo Game Boy Color", "nintendo_gameboycolor" },
            { "Nintendo Game Boy", "nintendo_gameboy" },
            { "Nintendo GameCube", "nintendo_gamecube" },
            { "Nintendo Wii", "nintendo_wii" },
            { "Nintendo Wii U", "nintendo_wiiu" },
            { "Nintendo Entertainment System", "nintendo_nes" },
            { "Sega Dreamcast", "sega_dreamcast" },
            { "Microsoft Xbox", "xbox" },
            { "Xbox 360", "xbox360" },
            { "Xbox One", "xbox_one" },
            { "Xbox Series X|S", "xbox_series" }
        };

        public static string Map(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string mapped;
            return CodeMap.TryGetValue(raw.Trim(), out mapped) ? mapped : null;
        }

        /// <summary>
        /// Returns Playnite's built-in specification id (e.g. "pc_windows", "sony_psp") for a normalized
        /// platform name, or null when the platform has no built-in spec entry (e.g. Android / iOS, which
        /// should instead be emitted as a MetadataNameProperty).
        /// </summary>
        public static string SpecIdFor(string normalizedPlatform)
        {
            if (string.IsNullOrWhiteSpace(normalizedPlatform)) return null;
            string id;
            return SpecIdMap.TryGetValue(normalizedPlatform.Trim(), out id) ? id : null;
        }

        public static void Add(List<string> target, string raw)
        {
            if (target == null) return;
            var mapped = Map(raw);
            if (mapped == null) return;
            foreach (var existing in target)
            {
                if (string.Equals(existing, mapped, StringComparison.OrdinalIgnoreCase)) return;
            }
            target.Add(mapped);
        }
    }

    public static class TagFilter
    {
        private static readonly HashSet<string> Blacklist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "galgame", "gal", "game", "游戏", "pc", "pc游戏", "steam", "adv", "avg", "r18", "18+", "成人",
            "汉化", "汉化版", "中文", "日文", "英文", "小游戏", "独立游戏", "同人"
        };

        private static readonly Regex YearOnly =
            new Regex(@"^\d{4}(\s*年(\s*\d{1,2}\s*月)?)?$",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

        public static bool IsJunk(string tag, ScrapedGame game, IEnumerable<string> brandNames)
        {
            if (string.IsNullOrWhiteSpace(tag)) return true;
            tag = tag.Trim();
            if (tag.Length < 2) return true;
            if (Blacklist.Contains(tag)) return true;
            if (YearOnly.IsMatch(tag)) return true;

            if (brandNames != null)
            {
                foreach (var brand in brandNames)
                {
                    if (string.Equals(brand, tag, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }

            if (game != null)
            {
                if (game.Developers != null)
                    foreach (var name in game.Developers) if (string.Equals(name, tag, StringComparison.OrdinalIgnoreCase)) return true;
                if (game.Publishers != null)
                    foreach (var name in game.Publishers) if (string.Equals(name, tag, StringComparison.OrdinalIgnoreCase)) return true;
                if (game.Aliases != null)
                    foreach (var name in game.Aliases) if (string.Equals(name, tag, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(game.Name, tag, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(game.OriginalName, tag, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }
    }

    public static class UrlUtil
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

        public static string Match(string url, string pattern)
        {
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(pattern)) return null;
            var m = Regex.Match(url, pattern, RegexOptions.IgnoreCase, RegexTimeout);
            if (!m.Success) return null;
            var value = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        /// <summary>
        /// Strictly matches a site's own page URL by verifying the URI scheme (http/https), the exact host
        /// (or subdomain of it) against an allowlist, and a regex against the URL path only (so query strings
        /// and third-party redirect wrappers can never hijack an ID).
        /// </summary>
        public static bool TryMatchSiteUrl(string url, string[] hosts, string pathRegex, out string id)
        {
            id = null;
            if (string.IsNullOrWhiteSpace(url) || hosts == null || hosts.Length == 0 || string.IsNullOrEmpty(pathRegex)) return false;

            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

            string host = uri.Host;
            bool hostOk = false;
            foreach (var allowed in hosts)
            {
                if (string.IsNullOrWhiteSpace(allowed)) continue;
                string a = allowed.Trim().ToLowerInvariant();
                string h = host.ToLowerInvariant();
                if (h == a || h.EndsWith("." + a, StringComparison.Ordinal))
                {
                    hostOk = true;
                    break;
                }
            }
            if (!hostOk) return false;

            string path = uri.AbsolutePath;
            if (string.IsNullOrEmpty(path)) return false;
            Match m;
            try
            {
                m = Regex.Match(path, pathRegex, RegexOptions.IgnoreCase, RegexTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
            if (!m.Success) return false;
            var value = m.Groups.Count > 1 ? m.Groups[1].Value : m.Groups[0].Value;
            if (string.IsNullOrWhiteSpace(value)) return false;
            id = value.Trim();
            return id.Length > 0;
        }

        /// <summary>Safely extracts a query string parameter value from a valid http(s) URL.</summary>
        public static string GetQueryParam(string url, string name)
        {
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrEmpty(name)) return null;
            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return null;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return null;
            string q = uri.Query;
            if (string.IsNullOrEmpty(q) || q.Length <= 1) return null;
            foreach (var pair in q.Substring(1).Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string key = pair.Substring(0, eq).Trim();
                if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) continue;
                string val = pair.Substring(eq + 1).Replace('+', ' ');
                try { return Uri.UnescapeDataString(val).Trim(); } catch { return val.Trim(); }
            }
            return null;
        }

        /// <summary>Allows only http/https links so scraped links can never launch scripts or local files.</summary>
        public static bool IsSafeLinkUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri u;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)) return false;
            return string.Equals(u.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(u.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns true when the host is a literal loopback, private, link-local, CGNAT, multicast or
        /// reserved address that must never be fetched by an automated downloader (SSRF guard).
        /// </summary>
        public static bool IsUnsafeDownloadHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return true;
            IPAddress ip;
            if (!IPAddress.TryParse(host.Trim(), out ip)) return false; // non-literal hostnames are gated by ImageHosts allowlist

            if (IPAddress.IsLoopback(ip)) return true;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                int a = b[0], c = b[1], d = b[2];
                if (a == 0) return true;                                  // 0.0.0.0/8
                if (a == 10) return true;                                 // 10.0.0.0/8
                if (a == 100 && c >= 64 && c <= 127) return true;         // 100.64.0.0/10 CGNAT
                if (a == 127) return true;                                // 127.0.0.0/8
                if (a == 169 && c == 254) return true;                    // 169.254.0.0/16 link-local
                if (a == 172 && c >= 16 && c <= 31) return true;          // 172.16.0.0/12
                if (a == 192 && c == 0 && d == 0) return true;            // 192.0.0.0/24
                if (a == 192 && c == 168) return true;                    // 192.168.0.0/16
                if (a == 198 && (c == 18 || c == 19)) return true;        // 198.18.0.0/15 benchmark
                if (a >= 224) return true;                                // multicast 224/4 + reserved 240/4
                return false;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal) return true;                      // fe80::/10
                if (ip.IsIPv6SiteLocal) return true;                      // fec0::/10
                var b6 = ip.GetAddressBytes();
                if ((b6[0] & 0xfe) == 0xfc) return true;                  // fc00::/7 unique-local
                return false;
            }

            return true;
        }

        /// <summary>
        /// True when a URL is safe to download programmatically: http/https scheme and a host that is
        /// not a literal loopback/private/link-local/reserved address. Hostnames still need a further
        /// per-source ImageHosts allowlist check (see IsHostAllowed).
        /// </summary>
        public static bool IsSafeDownloadUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri u;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)) return false;
            if (!string.Equals(u.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(u.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            return !IsUnsafeDownloadHost(u.Host);
        }

        /// <summary>
        /// True when the URL host equals an allowed host or one of its subdomains.
        /// </summary>
        public static bool IsHostAllowed(string url, IEnumerable<string> allowedHosts)
        {
            if (string.IsNullOrWhiteSpace(url) || allowedHosts == null) return false;
            Uri u;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)) return false;
            string host = u.Host.ToLowerInvariant();
            foreach (var allowed in allowedHosts)
            {
                if (string.IsNullOrWhiteSpace(allowed)) continue;
                string a = allowed.Trim().ToLowerInvariant();
                if (host == a || host.EndsWith("." + a, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        public static string Absolute(string baseUrl, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string p = path.Trim();
            if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return p;
            Uri baseUri, combined;
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out baseUri) &&
                Uri.TryCreate(baseUri, p, out combined)) return combined.AbsoluteUri;
            if (string.IsNullOrEmpty(baseUrl)) return p;
            if (!baseUrl.EndsWith("/")) baseUrl += "/";
            return baseUrl + p.TrimStart('/');
        }

        public static string FileNameFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return "image.png";
            string name = url;
            try
            {
                Uri u;
                if (Uri.TryCreate(url, UriKind.Absolute, out u))
                    name = u.Segments != null && u.Segments.Length > 0 ? u.Segments[u.Segments.Length - 1] : "image";
            }
            catch { }
            try { name = Uri.UnescapeDataString(name); } catch { }
            foreach (var c in System.IO.Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            name = name.Trim();
            if (name.Length > 120) name = name.Substring(name.Length - 120);
            return string.IsNullOrEmpty(name) ? "image.png" : name;
        }
    }
}
