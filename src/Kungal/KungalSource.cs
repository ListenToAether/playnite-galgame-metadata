using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GalgameMetadata.Shared;

namespace GalgameMetadata.Kungal
{
    /// <summary>
    /// Kungal (https://www.kungal.com) publishes its catalogue through the NextMoe catalog API.
    /// Anonymous access works; official anonymous quota is 30 requests/minute and 1,000 requests/day.
    /// </summary>
    public class KungalSource : ISiteSource
    {
        private const string ApiBase = "https://api.nextmoe.dev/v2/catalog";

        // Official anonymous quota is 30 req/min and 1,000 req/day. 2100 ms spaces requests to ~28.5 req/min
        // with a safety margin so an anonymous IP / IPv6 /64 is not pushed into 429s or daily-quota exhaustion.
        private const int MinIntervalMs = 2100;

        // Verified against NextMoe docs (shaping.md: detail-only token) and a live detail request (HTTP 200):
        // "links" carries ready-to-open { source, url, is_identity, page_id } objects (detail endpoint only).
        private const string DetailIncludes = "titles,refs,links,intros,companies,ratings,tags,playtimes,releases,screenshots";

        public string Name { get { return "Kungal"; } }
        public string SiteKey { get { return "Kungal"; } }
        public string HomeUrl { get { return "https://www.kungal.com/"; } }

        private static readonly string[] ImageHostsList = { "image.kungal.iloveren.link" };
        public IEnumerable<string> ImageHosts { get { return ImageHostsList; } }

        public bool TryParseId(string url, out string id)
        {
            id = null;
            if (UrlUtil.TryMatchSiteUrl(url, new[] { "kungal.com" }, @"^/galgame/(\d+)(?:/|$)", out id))
                return true;
            if (UrlUtil.TryMatchSiteUrl(url, new[] { "nextmoe.dev", "nextmoe.com" },
                    @"^/(?:(?:v\d+)/)?(?:(?:catalog)/)?works/([A-Za-z0-9]+)(?:/|$)", out id))
                return true;
            return false;
        }

        public string PageUrl(string id)
        {
            return "https://www.kungal.com/galgame/" + id;
        }

        private static Dictionary<string, string> Headers()
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Accept", "application/json" },
                { "User-Agent", Http.DefaultUserAgent }
            };
        }

        public async Task<List<SearchHit>> SearchAsync(string query, int limit, FetchOptions options, CancellationToken cancel)
        {
            var url = ApiBase + "/works?q=" + Uri.EscapeDataString(query)
                      + "&nsfw=" + (options.IncludeNsfw ? "true" : "false")
                      + "&limit=" + Math.Max(1, limit)
                      + "&include=titles,companies"
                      + "&fields=medium,display_name,latin,localized,olang,content_rating,content_limit,release_date,cover,companies";

            var json = await Http.GetJsonAsync(url, Headers(), MinIntervalMs, cancel).ConfigureAwait(false);

            var hits = new List<SearchHit>();
            foreach (var item in J.Arr(json, "items"))
            {
                if (!options.IncludeNsfw)
                {
                    if (string.Equals(J.Str(item, "content_rating"), "r18", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(J.Str(item, "content_limit"), "nsfw", StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                var medium = J.Str(item, "medium");
                if (!string.IsNullOrEmpty(medium) &&
                    !string.Equals(medium, "galgame", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(medium, "doujin_game", StringComparison.OrdinalIgnoreCase))
                    continue;

                var id = J.Str(item, "id");
                if (string.IsNullOrEmpty(id)) continue;

                int? year, month, day;
                Text.ParseDate(J.Str(item, "release_date"), out year, out month, out day);

                var original = J.Str(item, "display_name");
                var chinese = J.Str(item, "localized.zh-Hans.value");
                var developer = FirstCompanyMulti(item, "developer", "brand", "circle", "publisher");

                hits.Add(new SearchHit
                {
                    Id = id,
                    Title = options.PreferChineseTitle
                        ? Text.FirstNonEmpty(chinese, original)
                        : Text.FirstNonEmpty(original, chinese),
                    AltTitle = options.PreferChineseTitle
                        ? Text.FirstNonEmpty(original, chinese)
                        : Text.FirstNonEmpty(chinese, original),
                    Developer = developer,
                    Year = year,
                    CoverUrl = J.Str(item, "cover.url"),
                    Url = PageUrl(id),
                    Raw = item
                });
            }
            return hits;
        }

        private static string FirstCompanyMulti(JsonValue work, params string[] roles)
        {
            foreach (var role in roles)
            {
                var name = FirstCompany(work, role);
                if (!string.IsNullOrEmpty(name)) return name;
            }
            return null;
        }

        private static string FirstCompany(JsonValue work, string role)
        {
            foreach (var company in J.Arr(work, "companies"))
            {
                if (!string.Equals(J.Str(company, "attribution_role"), role, StringComparison.OrdinalIgnoreCase)) continue;
                var name = J.Str(company, "display_name");
                if (!string.IsNullOrEmpty(name)) return name;
            }
            return null;
        }

        /// <summary>Loads a work, following merged-entity redirects (the API answers 404 + current_id).</summary>
        private async Task<JsonValue> GetWorkAsync(string id, FetchOptions options, CancellationToken cancel)
        {
            var current = id;
            for (var hop = 0; hop < 4; hop++)
            {
                var url = ApiBase + "/works/" + Uri.EscapeDataString(current) +
                          "?include=" + DetailIncludes +
                          "&nsfw=" + (options.IncludeNsfw ? "true" : "false") +
                          "&spoiler=none";
                var response = await Http.GetAsync(url, Headers(), MinIntervalMs, cancel).ConfigureAwait(false);

                if (response.IsSuccess)
                {
                    JsonValue json;
                    if (!JsonValue.TryParse(response.Body, out json) || json == null || !json.IsObject)
                        throw new ScrapeException("Kungal returned an unreadable work payload.", ScrapeErrorKind.ParseError);
                    return json;
                }

                if (response.StatusCode == 404)
                {
                    var moved = ParseMergedTarget(response.Body);
                    if (!string.IsNullOrEmpty(moved) && moved != current)
                    {
                        current = moved;
                        continue;
                    }
                }

                // Maps 404 -> NotFound, 429 -> RateLimited, 401/403 -> Unauthorized for upstream handling.
                throw Http.BuildHttpException(url, response.StatusCode, response.Body, response.RetryAfter);
            }
            throw new ScrapeException("Kungal kept redirecting to another work id.", ScrapeErrorKind.BadData);
        }

        private static string ParseMergedTarget(string body)
        {
            JsonValue json;
            if (!JsonValue.TryParse(body, out json)) return null;
            var code = J.Str(json, "code");
            if (!string.Equals(code, "ENTITY_MERGED", StringComparison.OrdinalIgnoreCase)) return null;
            return J.Str(json, "current_id") ?? J.Str(json, "current_work_id");
        }

        public async Task<ScrapedGame> GetAsync(SearchHit hit, FetchOptions options, CancellationToken cancel)
        {
            if (hit == null || string.IsNullOrEmpty(hit.Id)) throw new ScrapeException("Kungal: no work id to load.");

            var work = await GetWorkAsync(hit.Id, options, cancel).ConfigureAwait(false);
            var id = J.Str(work, "id") ?? hit.Id;

            var isAdult = string.Equals(J.Str(work, "content_rating"), "r18", StringComparison.OrdinalIgnoreCase);
            var contentLimit = J.Str(work, "content_limit");
            if (!options.IncludeNsfw &&
                (isAdult || string.Equals(contentLimit, "nsfw", StringComparison.OrdinalIgnoreCase)))
            {
                throw new ScrapeException(
                    L.T("该作品为成人向（R18）或受限展示作品，而当前设置未包含成人作品，已跳过以避免误写入。如需刮削请在插件设置中开启「包含成人作品」。",
                        "This work is adult-only (R18) or marked NSFW and adult content is disabled in settings, so it was skipped to avoid incorrect metadata. Enable \"Include adult content\" in plugin settings to scrape it."),
                    ScrapeErrorKind.BadData);
            }

            var original = J.Str(work, "display_name");
            var chinese = J.Str(work, "localized.zh-Hans.value");
            var english = J.Str(work, "localized.en.value");
            var latin = J.Str(work, "latin");

            var coverUrl = J.Str(work, "cover.url");
            var coverSexual = J.Str(work, "cover.sexual");
            if (!options.IncludeNsfw && string.Equals(coverSexual, "explicit", StringComparison.OrdinalIgnoreCase))
                coverUrl = null;

            var game = new ScrapedGame
            {
                SourceName = Name,
                SourceId = id,
                SiteUrl = PageUrl(id),
                OriginalName = original,
                ChineseName = chinese,
                Name = options.PreferChineseTitle
                    ? Text.FirstNonEmpty(chinese, original, english)
                    : Text.FirstNonEmpty(original, chinese, english),
                Description = PickIntro(work, options),
                CoverUrl = coverUrl,
                BannerUrl = J.Str(work, "banner.url")
            };

            int? year, month, day;
            Text.ParseDate(J.Str(work, "release_date"), out year, out month, out day);
            game.Year = year;
            game.Month = month;
            game.Day = day;

            game.Nsfw = isAdult;
            game.AgeRating = isAdult ? "18+" : null;

            foreach (var title in J.Arr(work, "titles"))
            {
                var value = J.Str(title, "title");
                if (string.IsNullOrEmpty(value)) continue;
                if (Same(value, game.Name) || Same(value, original) || Same(value, chinese)) continue;
                if (!game.Aliases.Contains(value)) game.Aliases.Add(value);
            }
            foreach (var extra in new[] { english, latin })
            {
                if (string.IsNullOrEmpty(extra)) continue;
                if (Same(extra, game.Name) || Same(extra, original)) continue;
                if (!game.Aliases.Contains(extra)) game.Aliases.Add(extra);
            }

            AddCompanies(game, work, options);

            var tags = 0;
            foreach (var tag in J.Arr(work, "tags"))
            {
                if (options.MaxTags > 0 && tags >= options.MaxTags) break;
                if (string.Equals(J.Str(tag, "tier"), "hidden", StringComparison.OrdinalIgnoreCase)) continue;
                if (J.Bool(tag, "is_sexual") == true && !options.IncludeNsfw) continue;
                var name = J.Str(tag, "display_name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                name = name.Trim();
                if (game.Tags.Contains(name)) continue;
                game.Tags.Add(name);
                tags++;
            }

            ApplyScore(game, work);
            AddLinks(game, work, id);
            AddScreenshots(game, work, options);

            foreach (var release in J.Arr(work, "releases"))
            {
                foreach (var platform in J.Arr(release, "platforms"))
                    PlatformMap.Add(game.Platforms, platform.AsTrimmedString);
                PlatformMap.Add(game.Platforms, J.Str(release, "platform"));
            }

            return game;
        }

        /// <summary>
        /// NextMoe exposes the full screenshot set (include=screenshots, typically 20+ 1920x1080 images,
        /// mostly mirrored from VNDB) - that is the CG gallery the picker window shows on the right.
        /// When NSFW is off, only "explicit" screenshots are dropped ("safe" and "suggestive" are kept),
        /// and BannerUrl is never allowed to point at an explicit or unclassified banner.
        /// </summary>
        private static void AddScreenshots(ScrapedGame game, JsonValue work, FetchOptions options)
        {
            foreach (var shot in J.Arr(work, "screenshots"))
            {
                var url = J.Str(shot, "url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                var sexual = J.Str(shot, "sexual");
                if (!options.IncludeNsfw && string.Equals(sexual, "explicit", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!game.Screenshots.Contains(url)) game.Screenshots.Add(url);
            }

            if (!options.IncludeNsfw)
            {
                var bannerSexual = J.Str(work, "banner.sexual");
                if (string.IsNullOrEmpty(bannerSexual) ||
                    string.Equals(bannerSexual, "explicit", StringComparison.OrdinalIgnoreCase))
                {
                    game.BannerUrl = null;
                }
            }

            if (string.IsNullOrEmpty(game.BannerUrl))
            {
                game.BannerUrl = game.Screenshots.Count > 0 ? game.Screenshots[0] : null;
            }
        }

        private static string PickIntro(JsonValue work, FetchOptions options)
        {
            var originalLang = J.Str(work, "olang");
            var supported = new[] { "zh-Hans", "zh-Hant", "ja", "en" };
            string matchedOriginal = null;
            if (!string.IsNullOrEmpty(originalLang))
            {
                foreach (var lang in supported)
                {
                    if (string.Equals(originalLang, lang, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedOriginal = lang;
                        break;
                    }
                }
            }

            List<string> languages;
            if (options.PreferChineseDescription)
            {
                languages = new List<string> { "zh-Hans", "zh-Hant" };
                if (matchedOriginal != null) languages.Add(matchedOriginal);
                languages.Add("ja");
                languages.Add("en");
            }
            else
            {
                languages = new List<string>();
                if (matchedOriginal != null) languages.Add(matchedOriginal);
                languages.Add("zh-Hans");
                languages.Add("ja");
                languages.Add("en");
            }

            var ordered = languages.Distinct().ToList();
            var intros = J.Arr(work, "intros").ToList();
            foreach (var language in ordered)
            {
                foreach (var intro in intros)
                {
                    if (!string.Equals(J.Str(intro, "lang"), language, StringComparison.OrdinalIgnoreCase)) continue;
                    var text = Text.CleanBlock(J.Str(intro, "value"));
                    if (!string.IsNullOrEmpty(text)) return text;
                }
            }
            return null;
        }

        private static void AddCompanies(ScrapedGame game, JsonValue work, FetchOptions options)
        {
            foreach (var company in J.Arr(work, "companies"))
            {
                var role = J.Str(company, "attribution_role");
                var original = J.Str(company, "display_name");
                var chinese = J.Str(company, "localized.zh-Hans.value");
                var name = options.PreferChineseTitle
                    ? Text.FirstNonEmpty(chinese, original)
                    : Text.FirstNonEmpty(original, chinese);
                if (string.IsNullOrEmpty(name)) continue;

                if (string.Equals(role, "developer", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(role, "brand", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(role, "circle", StringComparison.OrdinalIgnoreCase))
                {
                    if (!game.Developers.Contains(name)) game.Developers.Add(name);
                }
                else if (string.Equals(role, "publisher", StringComparison.OrdinalIgnoreCase))
                {
                    if (!game.Publishers.Contains(name)) game.Publishers.Add(name);
                }
            }
        }

        private static void ApplyScore(ScrapedGame game, JsonValue work)
        {
            var ratings = J.Arr(work, "ratings").ToList();
            var preference = new[] { "nextmoe", "vndb", "bangumi", "erogamescape", "howlongtobeat" };
            foreach (var source in preference)
            {
                foreach (var rating in ratings)
                {
                    if (!string.Equals(J.Str(rating, "source"), source, StringComparison.OrdinalIgnoreCase)) continue;
                    var score = J.Num(rating, "score");
                    if (!score.HasValue || score.Value <= 0) continue;
                    var max = string.Equals(source, "erogamescape", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(source, "howlongtobeat", StringComparison.OrdinalIgnoreCase)
                        ? 100.0
                        : 10.0;
                    var scaled = Text.ScoreToHundred(score.Value, max);
                    if (!scaled.HasValue) continue;
                    game.CommunityScore = scaled;
                    game.RawScore = score;
                    return;
                }
            }
        }

        private void AddLinks(ScrapedGame game, JsonValue work, string id)
        {
            const int maxLinks = 12;
            game.AddLink("Kungal", PageUrl(id), maxLinks);

            // Collect best candidate URL per source so we never emit duplicate entries
            // (e.g. two HowLongToBeat links or five store pages all labelled "Official Site").
            var bySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Official "links" block carries directly openable URLs ({ source, url, is_identity, page_id }).
            foreach (var link in J.Arr(work, "links"))
            {
                var source = J.Str(link, "source");
                var url = J.Str(link, "url");
                if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(url) || !UrlUtil.IsSafeLinkUrl(url)) continue;
                if (!IsWebPageUrl(url)) continue;
                if (string.Equals(source, "vndb", StringComparison.OrdinalIgnoreCase) &&
                    url.IndexOf("vndb.org/r", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Skip VNDB release links (r12345); only the work link is useful on the game page.
                    continue;
                }
                string existing;
                if (!bySource.TryGetValue(source, out existing) || IsPreferredLinkCandidate(source, url, existing))
                    bySource[source] = url.Trim();
            }

            // Supplement from "refs".
            foreach (var reference in J.Arr(work, "refs"))
            {
                var source = J.Str(reference, "source");
                var externalId = J.Str(reference, "external_id");
                if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(externalId)) continue;
                // VNDB refs also list every release (r12345); only the work entry is a useful link.
                if (string.Equals(source, "vndb", StringComparison.OrdinalIgnoreCase) &&
                    !externalId.StartsWith("v", StringComparison.OrdinalIgnoreCase)) continue;

                if (bySource.ContainsKey(source)) continue;

                var isWebRef = string.Equals(source, "web", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(source, "official_site", StringComparison.OrdinalIgnoreCase);
                string url;
                if (isWebRef)
                {
                    if (!externalId.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                        !externalId.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                    url = externalId.Trim();
                }
                else
                {
                    url = ExternalUrl(source, externalId);
                }

                if (!IsWebPageUrl(url)) continue;
                bySource[source] = url;
            }

            // Order per documented rule: Site -> VNDB -> Bangumi -> Steam -> Official site -> Stores -> Others.
            var orderedSources = new[] { "vndb", "bangumi", "steam", "official_site", "dlsite", "dmm", "erogamescape", "getchu", "howlongtobeat", "web" };
            foreach (var sourceKey in orderedSources)
            {
                string url;
                if (!bySource.TryGetValue(sourceKey, out url)) continue;
                var label = Label(sourceKey);
                game.AddLink(label, url, maxLinks);
                AddAssociatedLink(game, label, url);
            }

            // Remaining safe sources after the prioritized ones (deduped by source).
            foreach (var kv in bySource)
            {
                if (orderedSources.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) continue;
                game.AddLink(Label(kv.Key), kv.Value, maxLinks);
                AddAssociatedLink(game, Label(kv.Key), kv.Value);
            }
        }

        private static bool IsWebPageUrl(string url)
        {
            if (!UrlUtil.IsSafeLinkUrl(url)) return false;
            var clean = url.Trim();
            int q = clean.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) clean = clean.Substring(0, q);
            string[] badExtensions = { ".7z", ".zip", ".rar", ".exe", ".msi", ".torrent", ".tar", ".gz", ".bz2", ".apk" };
            foreach (var ext in badExtensions)
            {
                if (clean.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        private static bool IsPreferredLinkCandidate(string source, string newUrl, string currentUrl)
        {
            // Prefer a shorter root/official page over deep store pages when picking the single official site link.
            if (string.Equals(source, "official_site", StringComparison.OrdinalIgnoreCase))
            {
                return newUrl.Length < currentUrl.Length;
            }
            return false;
        }

        private static void AddAssociatedLink(ScrapedGame game, string label, string url)
        {
            foreach (var existing in game.AssociatedSourceLinks)
            {
                if (existing != null && string.Equals(existing.Url, url, StringComparison.OrdinalIgnoreCase)) return;
            }
            game.AssociatedSourceLinks.Add(new ScrapedLink(label, url));
        }

        private static string Label(string source)
        {
            switch (source.ToLowerInvariant())
            {
                case "vndb": return "VNDB";
                case "bangumi": return "Bangumi";
                case "steam": return "Steam";
                case "dlsite": return "DLsite";
                case "erogamescape": return "ErogameScape";
                case "getchu": return "Getchu";
                case "dmm": return "DMM";
                case "howlongtobeat": return "HowLongToBeat";
                case "web": return "Website";
                case "official_site": return "Official Site";
                default: return source;
            }
        }

        private static string ExternalUrl(string source, string externalId)
        {
            switch (source.ToLowerInvariant())
            {
                case "vndb":
                    return "https://vndb.org/" + externalId;
                case "bangumi":
                    return "https://bgm.tv/subject/" + externalId;
                case "steam":
                    return "https://store.steampowered.com/app/" + externalId;
                case "dlsite":
                    return "https://www.dlsite.com/maniax/work/=/product_id/" + externalId + ".html";
                case "erogamescape":
                    return "https://erogamescape.dyndns.org/~ap2/ero/toukei_kaiseki/game.php?game=" + externalId;
                case "getchu":
                    return "https://www.getchu.com/soft.phtml?id=" + externalId;
                default:
                    return null;
            }
        }

        private static bool Same(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
                   string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
