using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GalgameMetadata.Shared;

namespace GalgameMetadata.Shionlib
{
    /// <summary>
    /// Shionlib (https://shionlib.com, 书音的图书馆) exposes a public JSON API without authentication.
    /// Envelope: { code, message, data, requestId, timestamp } with code 0 meaning success.
    /// </summary>
    public class ShionlibSource : ISiteSource
    {
        private const string ApiBase = "https://shionlib.com/api";
        private const int MinIntervalMs = 250;

        private static string NotFoundMessage()
        {
            return L.T("Shionlib 上不存在该条目。", "Shionlib game not found.");
        }

        public string Name { get { return "Shionlib"; } }
        public string SiteKey { get { return "Shionlib"; } }
        public string HomeUrl { get { return "https://shionlib.com/"; } }

        private static readonly string[] ImageHostsList = { "images.yurari.moe", "imagesp.yurari.moe" };
        public IEnumerable<string> ImageHosts { get { return ImageHostsList; } }

        public bool TryParseId(string url, out string id)
        {
            return UrlUtil.TryMatchSiteUrl(url, new[] { "shionlib.com" }, @"^/(?:[a-z]{2}/)?game/(\d+)(?:/|$)", out id);
        }

        public string PageUrl(string id)
        {
            return "https://shionlib.com/zh/game/" + id;
        }

        private static Dictionary<string, string> Headers()
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Accept", "application/json" },
                { "User-Agent", Http.DefaultUserAgent }
            };
        }

        private static bool IsBusinessNotFound(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return false;
            JsonValue json;
            if (!JsonValue.TryParse(body, out json) || json == null || !json.IsObject) return false;
            return J.Int(json, "code") == 400101;
        }

        private static JsonValue Unwrap(string body, string what)
        {
            JsonValue json;
            if (!JsonValue.TryParse(body, out json) || json == null || !json.IsObject)
                throw new ScrapeException("Shionlib returned an unreadable " + what + " payload.", ScrapeErrorKind.ParseError);

            var code = J.Int(json, "code");
            var message = J.Str(json, "message");

            if (code.HasValue && code.Value != 0)
            {
                if (code.Value == 404 || code.Value == 400101) return null;
                throw new ScrapeException(string.Format("Shionlib API error {0}: {1}", code.Value, message), ScrapeErrorKind.BadData);
            }
            return J.Get(json, "data");
        }

        private static async Task<JsonValue> GetApiDataAsync(string url, string what, CancellationToken cancel)
        {
            var response = await Http.GetAsync(url, Headers(), MinIntervalMs, cancel).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                if (response.StatusCode == 404 || IsBusinessNotFound(response.Body))
                    throw new ScrapeException(NotFoundMessage(), ScrapeErrorKind.NotFound, response.StatusCode);

                if (response.StatusCode == 429)
                {
                    var rateEx = new ScrapeException(
                        L.T("Shionlib 请求过于频繁（HTTP 429），请稍后再试。", "Shionlib rate limit exceeded (HTTP 429). Please try again later."),
                        ScrapeErrorKind.RateLimited, response.StatusCode);
                    rateEx.RetryAfter = response.RetryAfter;
                    throw rateEx;
                }

                throw Http.BuildHttpException(url, response.StatusCode, response.Body, response.RetryAfter);
            }
            return Unwrap(response.Body, what);
        }

        public async Task<List<SearchHit>> SearchAsync(string query, int limit, FetchOptions options, CancellationToken cancel)
        {
            var hits = new List<SearchHit>();
            query = (query ?? string.Empty).Trim();
            if (query.Length == 0) return hits;
            if (query.Length > 100) query = query.Substring(0, 100);

            // resources=any is required for guests, otherwise Shionlib hides games without download resources.
            // Its "total" field becomes unreliable in that mode, which we never read (we only read items).
            var url = ApiBase + "/search?q=" + Uri.EscapeDataString(query) +
                      "&page=1&pageSize=" + Math.Max(1, Math.Min(limit, 50)) + "&resources=any";
            var data = await GetApiDataAsync(url, "search", cancel).ConfigureAwait(false);

            if (data == null || data.IsNull) return hits;

            foreach (var item in J.Arr(data, "games.items"))
            {
                var id = J.Str(item, "id");
                if (string.IsNullOrEmpty(id)) continue;

                int? year, month, day;
                Text.ParseDate(J.Str(item, "release_date"), out year, out month, out day);

                var japanese = J.Str(item, "title_jp");
                var chinese = J.Str(item, "title_zh");
                var english = J.Str(item, "title_en");
                var cover = FirstCover(item, options);

                hits.Add(new SearchHit
                {
                    Id = id,
                    Title = TitleFor(options, chinese, japanese, english),
                    AltTitle = AltTitleFor(options, chinese, japanese, english),
                    Developer = FirstDeveloper(item),
                    Year = year,
                    CoverUrl = cover,
                    Url = PageUrl(id),
                    Raw = item
                });
            }
            return hits;
        }

        private static string FirstCover(JsonValue item, FetchOptions options)
        {
            bool includeNsfw = options == null || options.IncludeNsfw;
            foreach (var cover in J.Arr(item, "covers"))
            {
                var url = J.Str(cover, "url");
                if (string.IsNullOrEmpty(url)) continue;
                if (!includeNsfw && ((J.Num(cover, "sexual") ?? 0) >= 1 || J.Bool(cover, "masked") == true)) continue;
                return url;
            }
            return null;
        }

        private static string FirstDeveloper(JsonValue item)
        {
            string fallback = null;
            foreach (var entry in J.Arr(item, "developers"))
            {
                var name = J.Str(entry, "developer.name");
                if (string.IsNullOrEmpty(name)) continue;
                var role = J.Str(entry, "role");
                if (string.Equals(role, "开发", StringComparison.Ordinal) ||
                    string.Equals(role, "developer", StringComparison.OrdinalIgnoreCase))
                    return name;
                if (fallback == null) fallback = name;
            }
            return fallback;
        }

        private static string TitleFor(FetchOptions options, string chinese, string japanese, string english)
        {
            return options.PreferChineseTitle
                ? Text.FirstNonEmpty(chinese, japanese, english)
                : Text.FirstNonEmpty(japanese, chinese, english);
        }

        private static string AltTitleFor(FetchOptions options, string chinese, string japanese, string english)
        {
            return options.PreferChineseTitle
                ? Text.FirstNonEmpty(japanese, english, chinese)
                : Text.FirstNonEmpty(chinese, english, japanese);
        }

        public async Task<ScrapedGame> GetAsync(SearchHit hit, FetchOptions options, CancellationToken cancel)
        {
            if (hit == null || string.IsNullOrEmpty(hit.Id)) throw new ScrapeException("Shionlib: no game id to load.");
            if (options == null) options = new FetchOptions();

            var headerUrl = ApiBase + "/game/" + Uri.EscapeDataString(hit.Id) + "/header";
            var header = await GetApiDataAsync(headerUrl, "game", cancel).ConfigureAwait(false);
            if (header == null || header.IsNull)
                throw new ScrapeException(NotFoundMessage(), ScrapeErrorKind.NotFound);

            var detailsUrl = ApiBase + "/game/" + Uri.EscapeDataString(hit.Id) + "/details";
            var details = await GetApiDataAsync(detailsUrl, "details", cancel).ConfigureAwait(false) ?? JsonValue.Null;

            var japanese = J.Str(header, "title_jp");
            var chinese = J.Str(header, "title_zh");
            var english = J.Str(header, "title_en");
            var id = J.Str(header, "id") ?? hit.Id;

            var game = new ScrapedGame
            {
                SourceName = Name,
                SourceId = id,
                SiteUrl = PageUrl(id),
                OriginalName = japanese,
                ChineseName = chinese,
                Name = TitleFor(options, chinese, japanese, english),
                Description = PickIntro(details, options),
                CoverUrl = BestCover(header, options)
            };

            int? year, month, day;
            Text.ParseDate(J.Str(header, "release_date"), out year, out month, out day);
            game.Year = year;
            game.Month = month;
            game.Day = day;

            foreach (var alias in J.Arr(header, "aliases"))
            {
                var value = alias.AsTrimmedString;
                if (string.IsNullOrEmpty(value)) continue;
                if (Same(value, game.Name) || Same(value, japanese) || Same(value, chinese) || Same(value, english)) continue;
                if (!game.Aliases.Contains(value)) game.Aliases.Add(value);
            }

            foreach (var entry in J.Arr(header, "developers"))
            {
                var name = J.Str(entry, "developer.name");
                if (string.IsNullOrEmpty(name)) continue;
                string role = J.Str(entry, "role");
                if (string.Equals(role, "发行", StringComparison.Ordinal) ||
                    string.Equals(role, "本地化", StringComparison.Ordinal) ||
                    string.Equals(role, "publisher", StringComparison.OrdinalIgnoreCase))
                {
                    if (!game.Publishers.Contains(name)) game.Publishers.Add(name);
                }
                else
                {
                    // role == "开发", "developer", null or empty -> developer
                    if (!game.Developers.Contains(name)) game.Developers.Add(name);
                }
            }


            var tags = 0;
            foreach (var entry in J.Arr(details, "tags"))
            {
                if (options.MaxTags > 0 && tags >= options.MaxTags) break;
                var name = J.Str(entry, "tag.name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                name = name.Trim();
                if (game.Tags.Contains(name)) continue;
                game.Tags.Add(name);
                tags++;
            }

            foreach (var image in J.Arr(details, "images"))
            {
                // sexual is 0..2: 0 = safe, 1/2 = suggestive/explicit. Only un-rated (null) or 0 pass when NSFW is off.
                if (!options.IncludeNsfw && (J.Num(image, "sexual") ?? 0) >= 1) continue;
                var url = J.Str(image, "url");
                if (string.IsNullOrEmpty(url)) continue;
                if (!game.Screenshots.Contains(url)) game.Screenshots.Add(url);
            }
            game.BannerUrl = game.Screenshots.Count > 0 ? game.Screenshots[0] : null;

            var isAdult = J.Bool(details, "nsfw") == true || HasMaskedCover(header);
            game.Nsfw = isAdult;
            if (isAdult) game.AgeRating = "18+";

            // Design note on IncludeNsfw == false: unlike Hikarinagi/Kungal which reject adult entries outright,
            // Shionlib serves guest-safe text metadata and already blurs NSFW covers for anonymous users.
            // We therefore keep text metadata (title, description, tags, companies) while filtering covers
            // and screenshots to strictly safe images (or null) above.

            AddLinks(game, header, details);

            foreach (var platform in J.Arr(header, "platform"))
                PlatformMap.Add(game.Platforms, platform.AsTrimmedString);

            var type = J.Str(header, "type");
            if (!string.IsNullOrEmpty(type) && !Same(type, "ADV")) game.Genres.Add(type);

            return game;
        }

        private static bool HasMaskedCover(JsonValue header)
        {
            foreach (var cover in J.Arr(header, "covers"))
            {
                if (J.Bool(cover, "masked") == true) return true;
            }
            return false;
        }

        private static string PickIntro(JsonValue details, FetchOptions options)
        {
            var order = options.PreferChineseDescription
                ? new[] { "intro_zh", "intro_jp", "intro_en" }
                : new[] { "intro_jp", "intro_zh", "intro_en" };

            foreach (var key in order)
            {
                var text = Text.CleanBlock(J.Str(details, key));
                if (!string.IsNullOrEmpty(text)) return text;
            }
            return null;
        }

        private static string BestCover(JsonValue header, FetchOptions options)
        {
            bool includeNsfw = options != null && options.IncludeNsfw;

            if (!includeNsfw)
            {
                // NSFW disabled: only return unmasked, safe (sexual == 0 or unrated) covers.
                // If every cover is sexual >= 1 (or masked), return null rather than a blurred or unblurred R18 image.
                foreach (var cover in J.Arr(header, "covers"))
                {
                    var url = J.Str(cover, "url");
                    if (string.IsNullOrEmpty(url)) continue;
                    if ((J.Num(cover, "sexual") ?? 0) >= 1) continue;
                    if (J.Bool(cover, "masked") == true) continue;
                    if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                    return url;
                }
                return null;
            }

            string masked = null;
            foreach (var cover in J.Arr(header, "covers"))
            {
                var url = J.Str(cover, "url");
                if (string.IsNullOrEmpty(url)) continue;
                if (J.Bool(cover, "masked") == true)
                {
                    if (masked == null) masked = url;
                    continue;
                }
                return url;
            }
            // R18 covers come back blurred for guests; the query string holds the blur parameters.
            if (masked != null)
            {
                var index = masked.IndexOf('?');
                var clean = index > 0 ? masked.Substring(0, index) : masked;
                if (clean.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return clean;
            }
            return null;
        }

        private void AddLinks(ScrapedGame game, JsonValue header, JsonValue details)
        {
            const int MaxLinks = 12;
            game.AddLink("Shionlib", game.SiteUrl, MaxLinks);

            var vndb = (J.Str(header, "v_id") ?? string.Empty).Trim();
            if (vndb.Length > 0 && vndb != "0")
                game.AddLink("VNDB", "https://vndb.org/v" + vndb.TrimStart('v', 'V'), MaxLinks);

            var bangumi = (J.Str(header, "b_id") ?? string.Empty).Trim();
            if (bangumi.Length > 0 && bangumi != "0")
                game.AddLink("Bangumi", "https://bgm.tv/subject/" + bangumi, MaxLinks);

            var hikarinagi = J.Str(header, "h_id");
            if (!string.IsNullOrEmpty(hikarinagi) && hikarinagi != "0")
                game.AddLink("Hikarinagi", "https://www.hikarinagi.org/galgames/" + hikarinagi, MaxLinks);

            foreach (var link in J.Arr(details, "link"))
            {
                var url = J.Str(link, "url");
                if (string.IsNullOrEmpty(url)) continue;
                var label = Text.FirstNonEmpty(J.Str(link, "label"), J.Str(link, "name"), "Website");
                game.AddLink(label, url, MaxLinks);
            }
        }

        private static bool Same(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
                   string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
