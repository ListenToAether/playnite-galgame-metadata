using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GalgameMetadata.Shared;

namespace GalgameMetadata.Touchgal
{
    /// <summary>
    /// TouchGAL (https://www.touchgal.pro) protects its website with a Cloudflare challenge, so the
    /// plugin talks to the official developer API instead: https://developer.touchgal.com/api/v1.
    /// That API requires a personal bearer token which the user creates on the developer site.
    /// Envelope: { success, data, error: { code, message } }.
    /// </summary>
    public class TouchgalSource : ISiteSource
    {
        private const string ApiBase = "https://developer.touchgal.com/api/v1";
        // Official default token quota is 60 requests/minute: 1050 ms keeps us around ~57 req/min.
        private const int MinIntervalMs = 1050;

        public string Name { get { return "TouchGAL"; } }
        public string SiteKey { get { return "Touchgal"; } }
        public string HomeUrl { get { return "https://www.touchgal.pro/"; } }

        private static readonly string[] ImageHostsList = { "cloud.touchgaloss.com" };
        public IEnumerable<string> ImageHosts { get { return ImageHostsList; } }

        /// <summary>Personal API token fallback (kept for harness/direct assignment; FetchOptions.ApiToken wins).</summary>
        public string ApiToken { get; set; }

        public const string MissingTokenMessage =
            "TouchGAL needs a personal API token. Open https://developer.touchgal.com in a browser, " +
            "create a token, then paste it into this plugin's settings (Playnite > Settings > Extensions > TouchGAL).";

        private static string MissingTokenLocalized()
        {
            return L.T(
                "TouchGAL 需要个人 API 令牌才能使用。请登录 https://developer.touchgal.com 创建令牌，然后粘贴到 插件设置 → TouchGAL API 令牌 中。",
                "TouchGAL needs a personal API token. Sign in at https://developer.touchgal.com to create a token, then paste it into Plugin Settings -> TouchGAL API Token.");
        }

        private static string UnauthorizedLocalized()
        {
            return L.T(
                "TouchGAL 拒绝了当前 API 令牌（无效或已过期），请检查并重新填写 API 令牌。",
                "TouchGAL rejected the API token (invalid or expired). Please check your token in the plugin settings.");
        }

        public bool TryParseId(string url, out string id)
        {
            // Supports both /<8-char-id> (main site detail route) and /galgame|game|games/<8-char-id>.
            // Lookahead (?=[A-Za-z0-9]*\d) requires at least one digit so 8-letter routes like "sitemap" never match.
            return UrlUtil.TryMatchSiteUrl(
                url,
                new[] { "touchgal.com", "touchgal.ink", "touchgal.cc", "touchgal.pro" },
                @"^/(?:(?:galgame|game|games)/)?(?=[A-Za-z0-9]*\d)([A-Za-z0-9]{8})(?:/|$)",
                out id);
        }

        public string PageUrl(string id)
        {
            return "https://www.touchgal.pro/" + Uri.EscapeDataString(id);
        }

        private string EffectiveToken(FetchOptions options)
        {
            if (options != null && !string.IsNullOrWhiteSpace(options.ApiToken)) return options.ApiToken.Trim();
            return (ApiToken ?? string.Empty).Trim();
        }

        private Dictionary<string, string> Headers(FetchOptions options)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Accept", "application/json" },
                { "User-Agent", Http.DefaultUserAgent },
                { "Authorization", "Bearer " + EffectiveToken(options) }
            };
        }

        private static JsonValue Unwrap(string body, string what)
        {
            JsonValue json;
            if (!JsonValue.TryParse(body, out json) || json == null || !json.IsObject)
                throw new ScrapeException("TouchGAL returned an unreadable " + what + " payload.", ScrapeErrorKind.ParseError);

            if (J.Bool(json, "success") != true)
            {
                var code = J.Str(json, "error.code");
                var message = J.Str(json, "error.message");
                if (string.Equals(code, "NOT_FOUND", StringComparison.OrdinalIgnoreCase))
                    throw new ScrapeException(
                        L.T("TouchGAL 上未找到该游戏。", "TouchGAL game not found."), ScrapeErrorKind.NotFound);
                if (string.Equals(code, "UNAUTHORIZED", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(code, "FORBIDDEN", StringComparison.OrdinalIgnoreCase))
                    throw new ScrapeException(UnauthorizedLocalized(), ScrapeErrorKind.Unauthorized);
                throw new ScrapeException(string.Format("TouchGAL API error {0}: {1}", code, message), ScrapeErrorKind.BadData);
            }
            return J.Get(json, "data");
        }

        private async Task<JsonValue> GetApiDataAsync(string url, string what, FetchOptions options, CancellationToken cancel)
        {
            HttpResult response;
            try
            {
                response = await Http.GetAsync(url, Headers(options), MinIntervalMs, cancel).ConfigureAwait(false);
            }
            catch (ScrapeException netEx)
            {
                if (netEx.Kind != ScrapeErrorKind.Network && netEx.Kind != ScrapeErrorKind.Timeout) throw;
                throw new ScrapeException(
                    netEx.Message + " — " + L.T(
                        "无法连接 TouchGAL 开发者 API（developer.touchgal.com）。该服务位于 Cloudflare，部分网络环境可能无法直连；请检查网络连接，或在 Windows 中开启系统代理（插件会自动使用系统代理）后重试。",
                        "Cannot reach the TouchGAL developer API (developer.touchgal.com). It sits behind Cloudflare and may be unreachable on some networks. Check your connection, or enable a system proxy in Windows (used automatically) and retry."),
                    netEx.Kind, null, netEx);
            }
            if (!response.IsSuccess)
            {
                if (response.StatusCode == 401 || response.StatusCode == 403)
                {
                    var authEx = new ScrapeException(UnauthorizedLocalized(), ScrapeErrorKind.Unauthorized, response.StatusCode);
                    authEx.RetryAfter = response.RetryAfter;
                    throw authEx;
                }

                if (response.StatusCode == 404)
                {
                    throw new ScrapeException(
                        L.T("未找到该游戏，或该游戏为成人内容且当前未开启成人内容显示。",
                            "Game not found, or it is adult-only and NSFW content is not enabled in settings."),
                        ScrapeErrorKind.NotFound, response.StatusCode);
                }

                if (response.StatusCode == 429)
                {
                    var rateEx = new ScrapeException(
                        L.T("TouchGAL API 触发限流（429），请稍后再试。", "TouchGAL API rate limit exceeded (429). Please try again later."),
                        ScrapeErrorKind.RateLimited, 429);
                    rateEx.RetryAfter = response.RetryAfter;
                    throw rateEx;
                }

                throw Http.BuildHttpException(url, response.StatusCode, response.Body, response.RetryAfter);
            }

            return Unwrap(response.Body, what);
        }

        public async Task<List<SearchHit>> SearchAsync(string query, int limit, FetchOptions options, CancellationToken cancel)
        {
            if (EffectiveToken(options).Length == 0)
                throw new ScrapeException(MissingTokenLocalized(), ScrapeErrorKind.Unauthorized);

            var hits = new List<SearchHit>();
            query = (query ?? string.Empty).Trim();
            if (query.Length == 0) return hits;
            // Official API limit: maxSearchKeywordRunes = 100.
            if (query.Length > 100) query = query.Substring(0, 100);

            bool includeNsfw = options != null && options.IncludeNsfw;
            var url = ApiBase + "/games/search?keyword=" + Uri.EscapeDataString(query) +
                      "&page=1&limit=" + Math.Max(1, Math.Min(limit, 20)) +
                      "&allowNsfw=" + (includeNsfw ? "true" : "false");
            var data = await GetApiDataAsync(url, "search", options, cancel).ConfigureAwait(false);

            if (data == null || data.IsNull) return hits;

            foreach (var item in J.Arr(data, "items"))
            {
                var id = J.Str(item, "uniqueId");
                var title = J.Str(item, "name");
                if (string.IsNullOrEmpty(id)) continue;

                // Official GameSearchItem only exposes "name" and "uniqueId". Developer/CoverUrl are filled
                // from the detail page after a candidate is picked (Picker handles backfilling the sidebar).
                hits.Add(new SearchHit
                {
                    Id = id,
                    Title = title,
                    AltTitle = null,
                    Developer = null,
                    CoverUrl = null,
                    Url = PageUrl(id),
                    Raw = item
                });
            }
            return hits;
        }

        private async Task<JsonValue> GetDetailAsync(string id, FetchOptions options, CancellationToken cancel)
        {
            var url = ApiBase + "/games/" + Uri.EscapeDataString(id) + "?allowNsfw=" +
                      (options != null && options.IncludeNsfw ? "true" : "false");
            return await GetApiDataAsync(url, "game", options, cancel).ConfigureAwait(false);
        }

        public async Task<ScrapedGame> GetAsync(SearchHit hit, FetchOptions options, CancellationToken cancel)
        {
            if (hit == null || string.IsNullOrEmpty(hit.Id)) throw new ScrapeException("TouchGAL: no game id to load.");
            if (options == null) options = new FetchOptions();
            if (EffectiveToken(options).Length == 0)
                throw new ScrapeException(MissingTokenLocalized(), ScrapeErrorKind.Unauthorized);

            var data = await GetDetailAsync(hit.Id, options, cancel).ConfigureAwait(false);
            if (data == null || data.IsNull)
                throw new ScrapeException(
                    L.T("TouchGAL 上未找到该游戏。", "TouchGAL game not found."), ScrapeErrorKind.NotFound);

            var id = J.Str(data, "uniqueId") ?? hit.Id;
            var title = J.Str(data, "name");
            var original = PickOriginalTitle(title, J.Arr(data, "aliases"));

            var touchgalUrl = J.Str(data, "touchgalUrl");
            var page = !string.IsNullOrEmpty(touchgalUrl) && UrlUtil.IsSafeLinkUrl(touchgalUrl)
                ? touchgalUrl.Trim()
                : PageUrl(id);

            var game = new ScrapedGame
            {
                SourceName = Name,
                SourceId = id,
                SiteUrl = page,
                Name = options.PreferChineseTitle
                    ? Text.FirstNonEmpty(title, original, hit.Title)
                    : Text.FirstNonEmpty(original, title, hit.Title),
                OriginalName = original,
                ChineseName = title,
                Description = Text.CleanBlock(J.Str(data, "introduction")),
                // The API only ships one image and it is a portrait cover (e.g. 771x1080 AVIF),
                // so use it as the cover and leave the background empty instead of stretching it.
                CoverUrl = Text.FirstNonEmpty(J.Str(data, "coverUrl"), J.Str(data, "bannerUrl"))
            };

            int? year, month, day;
            // Only releaseDate is the game's release date; publishTime is when the site entry was posted (often years later).
            Text.ParseDate(J.Str(data, "releaseDate"), out year, out month, out day);
            game.Year = year;
            game.Month = month;
            game.Day = day;

            foreach (var alias in J.Arr(data, "aliases"))
            {
                var value = alias.AsTrimmedString;
                if (string.IsNullOrEmpty(value)) continue;
                if (Same(value, game.Name) || Same(value, game.OriginalName) || Same(value, game.ChineseName)) continue;
                if (!game.Aliases.Contains(value)) game.Aliases.Add(value);
            }

            foreach (var company in J.Arr(data, "companies"))
            {
                var name = J.Str(company, "name");
                if (string.IsNullOrEmpty(name)) continue;
                if (!game.Developers.Contains(name)) game.Developers.Add(name);
                // Do NOT merge company aliases into game.Aliases: they pollute title matching scores.
            }

            var tagCount = 0;
            foreach (var tag in J.Arr(data, "tags"))
            {
                if (options.MaxTags > 0 && tagCount >= options.MaxTags) break;
                var value = tag.AsTrimmedString;
                if (string.IsNullOrEmpty(value)) continue;
                if (game.Tags.Contains(value)) continue;
                game.Tags.Add(value);
                tagCount++;
            }

            foreach (var type in J.Arr(data, "type"))
            {
                var value = type.AsTrimmedString;
                if (string.IsNullOrEmpty(value)) continue;
                if (string.Equals(value, "galgame", StringComparison.OrdinalIgnoreCase)) continue;
                if (!game.Genres.Contains(value)) game.Genres.Add(value);
            }

            foreach (var platform in J.Arr(data, "platform"))
                PlatformMap.Add(game.Platforms, platform.AsTrimmedString);

            // Heuristic NSFW flagging: TouchGAL GameDetail has no explicit "nsfw" boolean, so look for R18 / 18禁 / 成人
            // tags or an "adult" entry in the type array.
            bool isAdult = HasAdultMarker(data);
            game.Nsfw = isAdult;
            if (isAdult) game.AgeRating = "18+";

            var score = J.Num(data, "rating.average");
            var votes = J.Int(data, "rating.count");
            if (score.HasValue && score.Value > 0 && (votes ?? 0) > 0)
            {
                var normalized = score.Value <= 10 ? score.Value * 10d : score.Value;
                game.CommunityScore = (int)Math.Round(Math.Max(0, Math.Min(100, normalized)));
                game.RawScore = score.Value;
            }

            game.AddLink("TouchGAL", game.SiteUrl, 12);
            return game;
        }

        private static string PickOriginalTitle(string title, IEnumerable<JsonValue> aliases)
        {
            // Prefer the first alias containing Japanese kana (hiragana/katakana U+3040..U+30FF) as the original title;
            // romaji or English aliases are not original titles. Fall back to the main title when none exists.
            if (aliases != null)
            {
                foreach (var alias in aliases)
                {
                    var value = alias == null ? null : alias.AsTrimmedString;
                    if (string.IsNullOrEmpty(value)) continue;
                    foreach (var c in value)
                    {
                        if (c >= '\u3040' && c <= '\u30ff') return value;
                    }
                }
            }
            return title;
        }

        private static bool HasAdultMarker(JsonValue data)
        {
            foreach (var tag in J.Arr(data, "tags"))
            {
                var value = tag.AsTrimmedString;
                if (string.IsNullOrEmpty(value)) continue;
                if (value.IndexOf("r18", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (value.IndexOf("18禁", StringComparison.Ordinal) >= 0) return true;
                if (value.IndexOf("成人", StringComparison.Ordinal) >= 0) return true;
            }

            foreach (var type in J.Arr(data, "type"))
            {
                var value = type.AsTrimmedString;
                if (string.Equals(value, "adult", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static bool Same(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
                   string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
