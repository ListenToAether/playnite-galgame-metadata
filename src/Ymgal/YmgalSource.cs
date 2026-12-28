using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GalgameMetadata.Shared;

namespace GalgameMetadata.Ymgal
{
    /// <summary>
    /// Ymgal (月幕Galgame) public archive API.
    /// Auth: OAuth client credentials, then a bearer token valid for about an hour.
    /// Docs used by the community clients (ReinaManager): /open/archive/search-game and /open/archive.
    /// </summary>
    public class YmgalSource : ISiteSource
    {
        private const string BaseUrl = "https://www.ymgal.games";
        private const string TokenUrl =
            BaseUrl + "/oauth/token?grant_type=client_credentials&client_id=ymgal&client_secret=luna0327&scope=public";
        private const int MinIntervalMs = 550;

        private static readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
        private static readonly object TokenSync = new object();
        private static string _token;
        private static DateTime _tokenExpiry = DateTime.MinValue;

        public string Name { get { return "Ymgal"; } }
        public string SiteKey { get { return "Ymgal"; } }
        public string HomeUrl { get { return BaseUrl + "/"; } }

        private static readonly string[] ImageHostsList = { "cdn.ymgal.games" };
        public IEnumerable<string> ImageHosts { get { return ImageHostsList; } }

        public bool TryParseId(string url, out string id)
        {
            id = null;
            if (UrlUtil.TryMatchSiteUrl(url, new[] { "ymgal.games" }, @"^/ga/?(\d+)(?:/|$)", out id))
                return true;

            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

            var h = uri.Host.ToLowerInvariant();
            if (h != "ymgal.games" && !h.EndsWith(".ymgal.games", StringComparison.Ordinal)) return false;

            var gid = UrlUtil.GetQueryParam(url, "gid");
            if (string.IsNullOrEmpty(gid) || !Regex.IsMatch(gid, @"^\d+$")) return false;

            id = gid;
            return true;
        }

        public string PageUrl(string id)
        {
            return BaseUrl + "/ga" + id;
        }

        private async Task<string> GetTokenAsync(CancellationToken cancel)
        {
            await _tokenLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                // Double-check inside the semaphore so concurrent callers share one token request.
                lock (TokenSync)
                {
                    if (!string.IsNullOrEmpty(_token) && DateTime.UtcNow < _tokenExpiry) return _token;
                }

                // Never put TokenUrl (which carries client_secret in its query) into exception messages.
                var response = await Http.GetAsync(TokenUrl, null, MinIntervalMs, cancel).ConfigureAwait(false);
                if (!response.IsSuccess)
                {
                    var httpEx = Http.BuildHttpException(BaseUrl + "/oauth/token", response.StatusCode, response.Body, response.RetryAfter);
                    if (httpEx.Kind == ScrapeErrorKind.HttpError) httpEx.Kind = ScrapeErrorKind.Unauthorized;
                    throw httpEx;
                }

                JsonValue json;
                if (!JsonValue.TryParse(response.Body, out json) || json == null || json.IsNull)
                {
                    throw new ScrapeException(
                        L.T("月幕令牌接口返回了无法解析的数据。", "Ymgal token endpoint returned unreadable JSON."),
                        ScrapeErrorKind.ParseError);
                }

                var token = J.Str(json, "access_token");
                if (string.IsNullOrEmpty(token))
                {
                    throw new ScrapeException(
                        L.T("月幕未返回访问令牌，鉴权失败。", "Ymgal did not return an access token."),
                        ScrapeErrorKind.Unauthorized);
                }

                var lifetime = J.Int(json, "expires_in") ?? 3600;
                lock (TokenSync)
                {
                    _token = token;
                    _tokenExpiry = DateTime.UtcNow.AddSeconds(Math.Max(60, lifetime - 120));
                }
                return token;
            }
            finally
            {
                _tokenLock.Release();
            }
        }

        private static void InvalidateToken()
        {
            lock (TokenSync)
            {
                _token = null;
                _tokenExpiry = DateTime.MinValue;
            }
        }

        private async Task<JsonValue> ApiGetAsync(string url, CancellationToken cancel)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                var token = await GetTokenAsync(cancel).ConfigureAwait(false);
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "Authorization", "Bearer " + token },
                    { "version", "1" },
                    { "Accept", "application/json;charset=utf-8" }
                };

                var response = await Http.GetAsync(url, headers, MinIntervalMs, cancel).ConfigureAwait(false);

                // Ymgal signals an expired/rejected token with real HTTP 401/403: refresh token and retry.
                if (response.StatusCode == 401 || response.StatusCode == 403)
                {
                    InvalidateToken();
                    continue;
                }

                // 429 is rate limiting, not a token problem: never clear a valid token or hammer retries.
                if (response.StatusCode == 429)
                {
                    var rateEx = new ScrapeException(
                        L.T("月幕 API 请求过于频繁（429 限流），请稍后再试。", "Ymgal API rate limit exceeded (429). Please try again later."),
                        ScrapeErrorKind.RateLimited, 429);
                    rateEx.RetryAfter = response.RetryAfter;
                    throw rateEx;
                }

                if (!response.IsSuccess)
                {
                    throw Http.BuildHttpException(url, response.StatusCode, response.Body, response.RetryAfter);
                }

                JsonValue json;
                if (!JsonValue.TryParse(response.Body, out json) || json == null || json.IsNull)
                {
                    throw new ScrapeException(
                        L.T("月幕 API 返回了无效的 JSON 数据。", "Ymgal API returned invalid JSON data."),
                        ScrapeErrorKind.ParseError);
                }

                var code = J.Int(json, "code");
                if ((code.HasValue && code.Value == 0) || (!code.HasValue && J.Has(json, "data")))
                    return json;

                if (code.HasValue && code.Value == 429)
                {
                    throw new ScrapeException(
                        L.T("月幕 API 触发限流（业务码 429），并非令牌失效，请稍后再试。", "Ymgal API rate limit reached (business code 429), not a token error. Please try again later."),
                        ScrapeErrorKind.RateLimited, 429);
                }

                if (code.HasValue && (code.Value == 401 || code.Value == 403))
                {
                    // Compatibility fallback for gateways returning HTTP 200 with an auth error body.
                    InvalidateToken();
                    continue;
                }

                var message = J.Str(json, "msg");
                var codeText = code.HasValue ? code.Value.ToString() : "unknown";
                throw new ScrapeException(
                    string.Format("Ymgal API error (code={0}): {1}", codeText, string.IsNullOrEmpty(message) ? "unknown error" : message),
                    ScrapeErrorKind.BadData, code);
            }

            throw new ScrapeException(
                L.T("月幕访问令牌多次被服务器拒绝，请稍后重试。", "Ymgal access token was rejected repeatedly by the server."),
                ScrapeErrorKind.Unauthorized);
        }

        public async Task<List<SearchHit>> SearchAsync(string query, int limit, FetchOptions options, CancellationToken cancel)
        {
            var keyword = (query ?? string.Empty).Trim();
            if (keyword.Length == 0) return new List<SearchHit>();
            // Official keyword length must be < 96 characters; clamp to 90 for a safe margin.
            if (keyword.Length > 90) keyword = keyword.Substring(0, 90);
            var pageSize = Math.Max(1, Math.Min(limit, 20));

            var url = BaseUrl + "/open/archive/search-game?mode=list&keyword=" + Uri.EscapeDataString(keyword) +
                      "&pageNum=1&pageSize=" + pageSize;
            var json = await ApiGetAsync(url, cancel).ConfigureAwait(false);

            var hits = new List<SearchHit>();
            foreach (var item in J.Arr(json, "data.result"))
            {
                if (!options.IncludeNsfw && J.Bool(item, "restricted") == true) continue;

                var id = J.Str(item, "id");
                if (string.IsNullOrEmpty(id)) continue;

                int? year, month, day;
                Text.ParseDate(J.Str(item, "releaseDate"), out year, out month, out day);
                var chinese = J.Str(item, "chineseName");
                var original = J.Str(item, "name");
                hits.Add(new SearchHit
                {
                    Id = id,
                    Title = options.PreferChineseTitle ? Text.FirstNonEmpty(chinese, original) : Text.FirstNonEmpty(original, chinese),
                    AltTitle = options.PreferChineseTitle ? Text.FirstNonEmpty(original, chinese) : Text.FirstNonEmpty(chinese, original),
                    Developer = J.Str(item, "orgName"),
                    Year = year,
                    CoverUrl = J.Str(item, "mainImg"),
                    Url = PageUrl(id)
                });
            }
            return hits;
        }

        public async Task<ScrapedGame> GetAsync(SearchHit hit, FetchOptions options, CancellationToken cancel)
        {
            if (hit == null || string.IsNullOrEmpty(hit.Id)) throw new ScrapeException("Ymgal: no game id to load.");

            var json = await ApiGetAsync(BaseUrl + "/open/archive?gid=" + Uri.EscapeDataString(hit.Id), cancel)
                .ConfigureAwait(false);
            var node = J.Get(json, "data.game");
            if (node.IsNull)
                throw new ScrapeException(L.T("月幕未找到该编号对应的作品。", "Ymgal returned no game for id ") + hit.Id, ScrapeErrorKind.NotFound);

            var isRestricted = J.Bool(node, "restricted") ?? false;
            if (isRestricted && !options.IncludeNsfw)
            {
                throw new ScrapeException(
                    L.T("该作品为成人向（R18）作品，而当前设置未包含成人作品，已跳过以避免误写入。如需刮削请在插件设置中开启「包含成人作品」。",
                        "This work is adult-only (R18) and adult content is disabled in settings, so it was skipped to avoid incorrect metadata. Enable \"Include adult content\" in plugin settings to scrape it."),
                    ScrapeErrorKind.BadData);
            }

            var gid = J.Str(node, "gid") ?? hit.Id;
            var original = J.Str(node, "name");
            var chinese = J.Str(node, "chineseName");

            var game = new ScrapedGame
            {
                SourceName = Name,
                SourceId = gid,
                SiteUrl = PageUrl(gid),
                OriginalName = original,
                ChineseName = chinese,
                Name = options.PreferChineseTitle
                    ? Text.FirstNonEmpty(chinese, original)
                    : Text.FirstNonEmpty(original, chinese),
                Description = Text.CleanBlock(J.Str(node, "introduction")),
                CoverUrl = J.Str(node, "mainImg"),
                Nsfw = isRestricted
            };
            game.AgeRating = isRestricted ? "18+" : null;

            int? month, day, year;
            Text.ParseDate(J.Str(node, "releaseDate"), out year, out month, out day);
            game.Year = year;
            game.Month = month;
            game.Day = day;

            var typeDesc = J.Str(node, "typeDesc");
            if (!string.IsNullOrEmpty(typeDesc)) game.Genres.Add(typeDesc);

            foreach (var alias in J.Arr(node, "extensionName"))
            {
                var value = J.Str(alias, "name");
                if (string.IsNullOrEmpty(value)) continue;
                if (Same(value, game.Name) || Same(value, game.OriginalName) || Same(value, game.ChineseName)) continue;
                if (!game.Aliases.Contains(value)) game.Aliases.Add(value);
            }

            await AddDeveloperAsync(game, J.Str(node, "developerId"), options, cancel).ConfigureAwait(false);
            AddPublishers(game, J.Arr(node, "moreEntry"));
            AddStaffTags(game, node, options);

            game.AddLink("Ymgal", game.SiteUrl, 12);
            foreach (var site in J.Arr(node, "website"))
            {
                var url = J.Str(site, "link");
                if (string.IsNullOrEmpty(url)) continue;
                var title = J.Str(site, "title");
                game.AddLink(string.IsNullOrEmpty(title) ? "Website" : title, url, 12);
            }

            foreach (var release in J.Arr(node, "releases"))
                PlatformMap.Add(game.Platforms, J.Str(release, "platform"));

            return game;
        }

        private async Task AddDeveloperAsync(ScrapedGame game, string developerId, FetchOptions options, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(developerId)) return;
            try
            {
                var json = await ApiGetAsync(BaseUrl + "/open/archive?orgId=" + Uri.EscapeDataString(developerId), cancel)
                    .ConfigureAwait(false);
                var org = J.Get(json, "data.org");
                var name = J.Str(org, "name");
                var chineseName = J.Str(org, "chineseName");
                var display = options.PreferChineseTitle
                    ? Text.FirstNonEmpty(chineseName, name)
                    : Text.FirstNonEmpty(name, chineseName);
                if (!string.IsNullOrEmpty(display) && !game.Developers.Contains(display)) game.Developers.Add(display);
            }
            catch (OperationCanceledException)
            {
                // Never swallow caller cancellation.
                throw;
            }
            catch (ScrapeException ex)
            {
                cancel.ThrowIfCancellationRequested();
                // Rate-limit and credential failures must surface instead of being silently ignored.
                if (ex.Kind == ScrapeErrorKind.RateLimited || ex.Kind == ScrapeErrorKind.Unauthorized) throw;
                // Other developer lookup failures are nice-to-have only.
            }
        }

        /// <summary>
        /// Ymgal has no tag list; person credits live on the STAFF card. We keep person names only
        /// (never the job label text), skipping only the "其他" bucket which holds English production
        /// notes, and order credits by role weight so script/art/music/songs/directing are kept first.
        /// </summary>
        private static void AddStaffTags(ScrapedGame game, JsonValue gameNode, FetchOptions options)
        {
            var max = options.MaxTags <= 0 ? int.MaxValue : options.MaxTags;
            if (game.Tags.Count >= max) return;

            var brands = new List<string>();
            brands.AddRange(game.Developers);
            brands.AddRange(game.Publishers);

            var entries = new List<KeyValuePair<int, string>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in J.Arr(gameNode, "staff"))
            {
                var person = (J.Str(item, "empName") ?? string.Empty).Trim();
                if (person.Length == 0 || string.Equals(person, "None", StringComparison.OrdinalIgnoreCase)) continue;

                var job = (J.Str(item, "jobName") ?? string.Empty).Trim();
                if (string.Equals(job, "其他", StringComparison.Ordinal)) continue;

                var rank = JobRank(job);

                // Only the person's name is kept: the job only affects priority, not tag text.
                if (!seen.Add(person)) continue;
                if (TagFilter.IsJunk(person, game, brands)) continue;

                entries.Add(new KeyValuePair<int, string>(rank, person));
            }

            // Main credits first (script/art/design/music/songs/direction) so a low tag limit keeps them.
            entries.Sort((a, b) => a.Key.CompareTo(b.Key));
            foreach (var entry in entries)
            {
                game.Tags.Add(entry.Value);
                if (game.Tags.Count >= max) break;
            }
        }

        private static int JobRank(string job)
        {
            if (string.IsNullOrEmpty(job)) return 10;
            if (ContainsAny(job, "脚本", "剧本", "シナリオ")) return 0;
            if (ContainsAny(job, "原画")) return 1;
            if ((job.IndexOf("人物", StringComparison.OrdinalIgnoreCase) >= 0 &&
                 ContainsAny(job, "设计", "设定", "設計", "設定")) ||
                ContainsAny(job, "キャラ"))
                return 2;
            if (ContainsAny(job, "音乐", "音楽")) return 3;
            if (ContainsAny(job, "歌曲", "歌")) return 4;
            if (ContainsAny(job, "监督", "監督", "导演")) return 5;
            return 10;
        }

        private static bool ContainsAny(string text, params string[] needles)
        {
            foreach (var needle in needles)
            {
                if (!string.IsNullOrEmpty(needle) && text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static void AddPublishers(ScrapedGame game, IEnumerable<JsonValue> moreEntries)
        {
            foreach (var entry in moreEntries)
            {
                if (!string.Equals(J.Str(entry, "key"), "发行商", StringComparison.Ordinal)) continue;
                var value = J.Str(entry, "value");
                if (string.IsNullOrEmpty(value)) continue;
                foreach (var part in value.Split(new[] { '、', ',', '，', '/', '／' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var publisher = part.Trim();
                    if (publisher.Length > 0 && !game.Publishers.Contains(publisher)) game.Publishers.Add(publisher);
                }
            }
        }

        private static bool Same(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
                   string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
