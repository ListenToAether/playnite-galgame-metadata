using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GalgameMetadata.Shared;
using GalgameMetadata.Ymgal;
using GalgameMetadata.Kungal;
using GalgameMetadata.Hikarinagi;
using GalgameMetadata.Shionlib;
using GalgameMetadata.Touchgal;
using GalgameMetadata.Playnite;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

namespace GalgameMetadata.Tests
{
    /// <summary>
    /// Self-contained regression test suite. Default run is 100% offline and deterministic.
    /// Pass --online to also run live API integration checks. Returns non-zero on any failure.
    /// </summary>
    public static class RegressionTests
    {
        private static int _passed = 0;
        private static int _failed = 0;

        public static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            bool online = args != null && args.Any(a => string.Equals(a, "--online", StringComparison.OrdinalIgnoreCase));

            RunGroup("Text.Similarity & matching math", TestSimilarity);
            RunGroup("MiniJson strictness & depth safety", TestMiniJson);
            RunGroup("Throttle cancellation slot hygiene", TestThrottle);
            RunGroup("Date parsing & calendar safety", TestDates);
            RunGroup("URL utilities & scheme safety", TestUrlUtil);
            RunGroup("Strict TryParseId across all 5 real sources", TestAllSourcesTryParseId);
            RunGroup("PlatformMap vocabulary & Playnite spec ids", TestPlatformMap);
            RunGroup("SourceResolver matching & fallback rules", TestSourceResolver);
            RunGroup("PluginSettings snapshot edit lifecycle", TestPluginSettingsLifecycle);
            RunGroup("SiteProvider field safety & timeout notifications", TestSiteProviderSafety);
            RunGroup("Null/invalid hit handling in Sources", TestSourceGuards);

            if (online)
            {
                RunGroup("Online live API integration across sources", TestOnlineIntegration);
            }
            else
            {
                Console.WriteLine("\n(Offline mode. Pass --online to include live API integration tests.)");
            }

            Console.WriteLine(string.Format("\n==== SUMMARY: {0} assertion groups passed, {1} failed ====", _passed, _failed));
            return _failed == 0 ? 0 : 1;
        }

        private static void RunGroup(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine("[PASS] " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine("[FAIL] " + name + " -> " + ex.Message);
            }
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        // ---------------- 1. Similarity ----------------
        private static void TestSimilarity()
        {
            double s1 = Text.Similarity("abc", "ab");
            Check(s1 < 0.85 && s1 > 0.5, "\"abc\" vs \"ab\" similarity must be ~0.667, got " + s1);
            double s2 = Text.Similarity("aaaa", "aaa");
            Check(s2 < 0.85, "\"aaaa\" vs \"aaa\" must not be ~1.0, got " + s2);
            Check(Text.Similarity("A", "AB") == 0, "Single-char containment must be 0, got " + Text.Similarity("A", "AB"));
            Check(Text.Similarity("千恋＊万花", "千恋万花") == 1.0, "Width/punctuation normalization should make titles equal.");
            Check(Math.Abs(Text.Similarity("abcdef", "abcxyz") - 0.4) < 0.001, "True Dice for abcdef/abcxyz must be 0.4.");

            var list = new List<SearchHit>
            {
                new SearchHit { Id = "long", Title = "千恋万花" },
                new SearchHit { Id = "exact", Title = "千恋" }
            };
            int idx = Text.BestIndex(list, h => new[] { h.Title }, "千恋", 0.5);
            Check(idx == 1, "BestIndex must prefer exact title over longer containment title, got index " + idx);
        }

        // ---------------- 2. MiniJson ----------------
        private static void TestMiniJson()
        {
            // Must not crash the current process with StackOverflow!
            string deep = new string('[', 100000) + new string(']', 100000);
            JsonValue dummy;
            Check(!JsonValue.TryParse(deep, out dummy), "100k-deep JSON must fail cleanly via MaxDepth.");

            string[] invalid = { "{not valid json", "[1, 2", "{\"a\":1,}", "01", "{\"a\":tru}", "true false", "\"unclosed", "[1,]", "{}" + "x" };
            foreach (var bad in invalid)
            {
                JsonValue v;
                Check(!JsonValue.TryParse(bad, out v), "Invalid JSON must be rejected: " + bad);
            }

            JsonValue good;
            Check(JsonValue.TryParse("{\"2024\":\"ok\",\"arr\":[{\"name\":\"first\"}],\"esc\":\"\\u4e2d\\nX\"}", out good), "Valid JSON failed to parse.");
            Check(J.Str(good, "2024") == "ok", "Numeric string key on an object must be accessible via J.Get.");
            Check(J.Str(good, "arr.0.name") == "first", "Array index path must work.");
            Check(good["esc"].StringValue == ("中" + (char)10 + "X"), "Escape decoding wrong: [" + good["esc"].StringValue + "]");

            // Huge number overflow protection
            JsonValue big;
            JsonValue.TryParse("{\"n\":1e30}", out big);
            Check(J.Int(big, "n") == null, "AsInt must return null for numbers exceeding int range.");
        }

        // ---------------- 3. Throttle ----------------
        private static void TestThrottle()
        {
            var uri = new Uri("https://regression-throttle-test.example.com/a");
            using (var cts = new CancellationTokenSource())
            {
                var tasks = new List<Task>();
                for (int i = 0; i < 12; i++) tasks.Add(Throttle.WaitAsync(uri, 150, cts.Token));
                cts.Cancel();
                try { Task.WaitAll(tasks.ToArray(), 3000); } catch { }

                var sw = Stopwatch.StartNew();
                Throttle.WaitAsync(uri, 150, CancellationToken.None).GetAwaiter().GetResult();
                sw.Stop();
                Check(sw.ElapsedMilliseconds < 300, "Cancelled throttle calls leaked wait slots; next caller waited " + sw.ElapsedMilliseconds + "ms.");
            }
        }

        // ---------------- 4. Dates ----------------
        private static void TestDates()
        {
            int? y, m, d;
            Text.ParseDate("2024-02-31", out y, out m, out d);
            Check(y == 2024 && m == 2 && d == null, "Invalid Feb 31 must have Day=null while keeping valid Y/M.");
            Text.ParseDate("2024-02-29", out y, out m, out d);
            Check(y == 2024 && m == 2 && d == 29, "Leap day 2024-02-29 must be valid.");
            Text.ParseDate("2023-02-29", out y, out m, out d);
            Check(y == 2023 && m == 2 && d == null, "2023 is not a leap year.");
            Text.ParseDate("2016年7月15日", out y, out m, out d);
            Check(y == 2016 && m == 7 && d == 15, "Chinese date format must parse correctly.");
            Text.ParseDate("2024-05-01T16:00:00Z", out y, out m, out d);
            Check(y == 2024 && m == 5 && d == 1, "ISO timestamp date part must parse.");
        }

        // ---------------- 5. UrlUtil ----------------
        private static void TestUrlUtil()
        {
            Check(!UrlUtil.IsSafeLinkUrl("javascript:alert(1)"), "javascript: link must be rejected.");
            Check(!UrlUtil.IsSafeLinkUrl("file:///C:/Windows/system.ini"), "file: link must be rejected.");
            Check(!UrlUtil.IsSafeLinkUrl("data:text/html,hi"), "data: link must be rejected.");
            Check(UrlUtil.IsSafeLinkUrl("https://vndb.org/v4"), "https link should be accepted.");

            var g = new ScrapedGame();
            g.AddLink("bad", "javascript:alert(1)", 5);
            g.AddLink("dup", "https://a.com/x", 5);
            g.AddLink("dup2", "https://A.com/X", 5);
            Check(g.Links.Count == 1, "AddLink must reject unsafe schemes and dedupe case-insensitively.");

            string id;
            Check(UrlUtil.TryMatchSiteUrl("https://www.kungal.com/galgame/15", new[] { "kungal.com" }, @"^/galgame/(\d+)(?:/|$)", out id) && id == "15", "TryMatchSiteUrl failed valid URL.");
            Check(!UrlUtil.TryMatchSiteUrl("https://evil.com/?u=https://kungal.com/galgame/15", new[] { "kungal.com" }, @"^/galgame/(\d+)(?:/|$)", out id), "Query-wrapped foreign URL must not match.");
        }

        // ---------------- 6. TryParseId on real sources ----------------
        private static void TestAllSourcesTryParseId()
        {
            var ymgal = new YmgalSource();
            string id;
            Check(ymgal.TryParseId("https://www.ymgal.games/ga22374", out id) && id == "22374", "Ymgal ga URL failed.");
            Check(ymgal.TryParseId("https://www.ymgal.games/ga/22374", out id) && id == "22374", "Ymgal ga/ URL failed.");
            Check(ymgal.TryParseId("https://www.ymgal.games/open/archive?gid=22374", out id) && id == "22374", "Ymgal own-domain gid param failed.");
            Check(!ymgal.TryParseId("https://store.steampowered.com/app/1/?gid=22374", out id), "Steam ?gid= must NOT match Ymgal.");
            Check(!ymgal.TryParseId("https://example.com/?gid=999", out id), "Foreign ?gid= must NOT match Ymgal.");
            Check(!ymgal.TryParseId("https://www.notymgal.games/ga22374", out id), "notymgal.games must NOT match.");

            var kungal = new KungalSource();
            Check(kungal.TryParseId("https://www.kungal.com/galgame/15", out id) && id == "15", "Kungal URL failed.");
            Check(kungal.TryParseId("https://api.nextmoe.dev/v2/catalog/works/123", out id) && id == "123", "NextMoe API URL failed.");
            Check(!kungal.TryParseId("https://www.notkungal.com/galgame/15", out id), "notkungal.com must NOT match.");
            Check(!kungal.TryParseId("https://example.com/out?u=https://kungal.com/galgame/15", out id), "Redirect wrapper must NOT match Kungal.");

            var hikari = new HikarinagiSource();
            Check(hikari.TryParseId("https://www.hikarinagi.org/galgames/780", out id) && id == "780", "Hikarinagi URL failed.");
            Check(!hikari.TryParseId("https://example.com/?next=hikarinagi.org/galgames/780", out id), "Hikarinagi query hijack must fail.");

            var shion = new ShionlibSource();
            Check(shion.TryParseId("https://shionlib.com/zh/game/708", out id) && id == "708", "Shionlib zh URL failed.");
            Check(shion.TryParseId("https://shionlib.com/game/708", out id) && id == "708", "Shionlib bare URL failed.");
            Check(!shion.TryParseId("https://shionlib.com/zh/game/123abc", out id), "Shionlib must reject /game/123abc truncation.");

            var touch = new TouchgalSource();
            Check(touch.TryParseId("https://www.touchgal.ink/a555829b", out id) && id == "a555829b", "TouchGAL root /uniqueId URL failed.");
            Check(touch.TryParseId("https://www.touchgal.pro/a555829b", out id) && id == "a555829b", "TouchGAL new domain .pro failed.");
            Check(touch.TryParseId("https://www.touchgal.com/galgame/a555829b", out id) && id == "a555829b", "TouchGAL /galgame/ URL failed.");
            Check(!touch.TryParseId("https://www.touchgal.ink/sitemap", out id), "8-letter pure-alpha route 'sitemap' must NOT match uniqueId.");
        }

        // ---------------- 7. PlatformMap ----------------
        private static void TestPlatformMap()
        {
            Check(PlatformMap.Map("psp") == "Sony PlayStation Portable", "psp must map to PSP, not PS1.");
            Check(PlatformMap.Map("swi") == "Nintendo Switch", "swi must map to Nintendo Switch.");
            Check(PlatformMap.Map("lin") == "PC (Linux)", "lin must map to PC (Linux).");
            Check(PlatformMap.Map("mac") == "Macintosh", "mac must map to Macintosh.");
            Check(PlatformMap.Map("apk") == "Android", "apk must map to Android.");
            Check(PlatformMap.Map("ipa") == "iOS", "ipa must map to iOS.");
            Check(PlatformMap.Map("PS Vita") == "Sony PlayStation Vita", "PS Vita alias failed.");
            Check(PlatformMap.Map("web") == null, "web must not be a platform.");

            Check(PlatformMap.SpecIdFor("Sony PlayStation Portable") == "sony_psp", "PSP specId mismatch.");
            Check(PlatformMap.SpecIdFor("Macintosh") == "macintosh", "Macintosh specId mismatch.");
            Check(PlatformMap.SpecIdFor("PC (Linux)") == "pc_linux", "Linux specId mismatch.");
            Check(PlatformMap.SpecIdFor("Android") == null, "Android must not have a Playnite spec id (uses name property).");
        }

        // ---------------- Fake sources for resolver tests ----------------
        private sealed class StubSource : ISiteSource
        {
            public string Name { get { return "Stub"; } }
            public string SiteKey { get { return "stub"; } }
            public string HomeUrl { get { return "https://stub.example.com/"; } }
            public Func<List<SearchHit>> OnSearch;
            public Func<string, ScrapedGame> OnGet;
            public Func<string, Exception> ThrowOnGetId;
            public bool SearchCalled;
            public int GetCalls;

            public bool TryParseId(string url, out string id)
            {
                if (url.StartsWith("https://stub.example.com/g/"))
                {
                    id = url.Substring("https://stub.example.com/g/".Length).TrimEnd('/');
                    return true;
                }
                id = null; return false;
            }
            public string PageUrl(string id) { return "https://stub.example.com/g/" + id; }
            public Task<List<SearchHit>> SearchAsync(string query, int limit, FetchOptions options, CancellationToken cancel)
            {
                SearchCalled = true;
                cancel.ThrowIfCancellationRequested();
                return Task.FromResult(OnSearch != null ? OnSearch() : new List<SearchHit>());
            }
            public Task<ScrapedGame> GetAsync(SearchHit hit, FetchOptions options, CancellationToken cancel)
            {
                GetCalls++;
                cancel.ThrowIfCancellationRequested();
                if (ThrowOnGetId != null)
                {
                    var ex = ThrowOnGetId(hit.Id);
                    if (ex != null) return Task.FromException<ScrapedGame>(ex);
                }
                return Task.FromResult(OnGet(hit.Id));
            }
        }

        private static void TestSourceResolver()
        {
            // Case A: single low-score candidate must NOT be accepted when AcceptBestGuess=false.
            var src = new StubSource
            {
                OnSearch = () => new List<SearchHit> { new SearchHit { Id = "1", Title = "ab" } },
                OnGet = id => new ScrapedGame { Name = "ab", OriginalName = "ab", SiteUrl = "https://stub.example.com/g/1" }
            };
            bool threw = false;
            try
            {
                SourceResolver.ResolveAsync(src, "abcdefgh", null, new FetchOptions { AcceptBestGuess = false }, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (ScrapeException) { threw = true; }
            Check(threw, "Single low-score candidate was wrongly accepted despite AcceptBestGuess=false.");

            // Case B: Chinese alias in detail Aliases confirms localized title match.
            var src2 = new StubSource
            {
                OnSearch = () => new List<SearchHit> { new SearchHit { Id = "10", Title = "サノバウィッチ", AltTitle = null } },
                OnGet = id => new ScrapedGame { Name = "サノバウィッチ", OriginalName = "サノバウィッチ", Aliases = new List<string> { "魔女的夜宴" }, SiteUrl = "https://stub.example.com/g/10" }
            };
            var res2 = SourceResolver.ResolveAsync(src2, "魔女的夜宴", null, new FetchOptions(), CancellationToken.None).GetAwaiter().GetResult();
            Check(res2 != null && res2.SiteUrl.Contains("/10"), "Alias-based confirmation failed for localized query.");

            // Case C: stale link NotFound falls back to search; RateLimited never triggers search fallback.
            var src3 = new StubSource
            {
                OnSearch = () => new List<SearchHit> { new SearchHit { Id = "new-id", Title = "正确游戏" } },
                OnGet = id => new ScrapedGame { Name = "正确游戏", OriginalName = "正确游戏", SiteUrl = "https://stub.example.com/g/" + id },
                ThrowOnGetId = id => id == "old-dead"
                    ? new ScrapeException("gone", ScrapeErrorKind.NotFound, 404)
                    : (id == "limited-id" ? new ScrapeException("rate limited", ScrapeErrorKind.RateLimited, 429) : null)
            };
            var r3 = SourceResolver.ResolveAsync(src3, "正确游戏", new[] { "https://stub.example.com/g/old-dead" }, new FetchOptions(), CancellationToken.None).GetAwaiter().GetResult();
            Check(r3.SourceId == null || r3.SiteUrl.EndsWith("new-id"), "NotFound link should fall back to name search.");

            src3.SearchCalled = false;
            bool rlThrew = false;
            try
            {
                SourceResolver.ResolveAsync(src3, "正确游戏", new[] { "https://stub.example.com/g/limited-id" }, new FetchOptions(), CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (ScrapeException ex) { rlThrew = ex.Kind == ScrapeErrorKind.RateLimited; }
            Check(rlThrew && !src3.SearchCalled, "RateLimited must abort immediately without triggering fallback search requests.");

            // Case D: user cancellation propagates OperationCanceledException.
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                bool cancelThrew = false;
                try
                {
                    SourceResolver.ResolveAsync(src, "x", null, new FetchOptions(), cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) { cancelThrew = true; }
                Check(cancelThrew, "Pre-cancelled token did not throw OperationCanceledException.");
            }
        }

        // ---------------- 9. Settings lifecycle ----------------
        private static void TestPluginSettingsLifecycle()
        {
            var s = new PluginSettings { MaxTags = 10, UiLanguage = "zh", TouchgalApiToken = "orig" };
            int saved = 0;
            typeof(PluginSettings).GetMethod("SetSaveAction", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(s, new object[] { new Action(delegate { saved++; }) });

            s.BeginEdit();
            s.MaxTags = 55;
            s.UiLanguage = "en";
            s.TouchgalApiToken = "changed-but-cancelled";
            s.CancelEdit();
            Check(s.MaxTags == 10 && s.UiLanguage == "zh" && s.TouchgalApiToken == "orig" && saved == 0, "CancelEdit failed to restore snapshot.");
            Check(L.Ui == "zh", "CancelEdit did not restore global L.Ui.");

            s.BeginEdit();
            s.MaxTags = 25;
            s.EndEdit();
            Check(s.MaxTags == 25 && saved == 1, "EndEdit failed to invoke save callback.");

            // Public properties count must stay 10 (private fields not exposed to serialization).
            int pubProps = s.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Length;
            Check(pubProps == 10, "PluginSettings public serializable property count should be 10, got " + pubProps);
        }

        // ---------------- 10. SiteProvider safety ----------------
        private sealed class CollectingLogger : ILogger
        {
            public readonly List<string> Errors = new List<string>();
            public void Info(string m) { } public void Info(Exception e, string m) { }
            public void Debug(string m) { } public void Debug(Exception e, string m) { }
            public void Warn(string m) { } public void Warn(Exception e, string m) { }
            public void Error(string m) { Errors.Add(m); } public void Error(Exception e, string m) { Errors.Add(m + ": " + e.Message); }
            public void Trace(string m) { } public void Trace(Exception e, string m) { }
        }


        private static void TestSiteProviderSafety()
        {
            // Failed load must return null for all fields (never empty collections that overwrite user data).
            var failSource = new StubSource { OnSearch = delegate { throw new ScrapeException("Simulated network failure", ScrapeErrorKind.Network); } };
            var settings = new PluginSettings { AskManualSelection = false };
            var reqOpts = new MetadataRequestOptions(new Game { Name = "Test Game" }, false);
            var logger = new CollectingLogger();
            var provider = new SiteProvider(failSource, settings, reqOpts, null, logger);
            var fa = new GetMetadataFieldArgs();
            var name = provider.GetName(fa);
            Check(name == null, "Failed load must return null Name.");
            Check(provider.GetTags(fa) == null, "Failed load must return null Tags (not empty collection).");
            Check(provider.GetLinks(fa) == null, "Failed load must return null Links.");
            Check(provider.GetPlatforms(fa) == null, "Failed load must return null Platforms.");
            Check(logger.Errors.Count > 0, "Failed load should be logged via logger.Error.");
            provider.Dispose();

            // 2. Invalid date guard: GetReleaseDate must never throw on dirty dates even if Source emitted partial invalid fields.
            var dateSource = new StubSource
            {
                OnSearch = () => new List<SearchHit> { new SearchHit { Id = "1", Title = "Date Test Game" } },
                OnGet = id => new ScrapedGame
                {
                    Name = "Date Test Game", SiteUrl = "https://stub.example.com/g/1",
                    Year = 2024, Month = 2, Day = 31 // dirty day from bad site data
                }
            };
            var p2 = new SiteProvider(dateSource, settings, new MetadataRequestOptions(new Game { Name = "Date Test Game" }, false), null, logger);
            var fa2 = new GetMetadataFieldArgs();
            var rd = p2.GetReleaseDate(fa2);
            Check(rd.HasValue && rd.Value.Year == 2024 && rd.Value.Month == 2 && !rd.Value.Day.HasValue, "GetReleaseDate must clamp dirty day to null instead of throwing.");
            p2.Dispose();

            // 3. Platform projection check via SiteProvider.GetPlatforms
            var platSource = new StubSource
            {
                OnSearch = () => new List<SearchHit> { new SearchHit { Id = "1", Title = "Plat Test Game" } },
                OnGet = id => new ScrapedGame
                {
                    Name = "Plat Test Game", SiteUrl = "https://stub.example.com/g/1",
                    Platforms = new List<string> { "PC (Windows)", "Sony PlayStation Portable", "Macintosh", "PC (Linux)", "Android", "iOS" }
                }
            };
            var p3 = new SiteProvider(platSource, settings, new MetadataRequestOptions(new Game { Name = "Plat Test Game" }, false), null, logger);
            var platforms = p3.GetPlatforms(fa2).ToList();
            var specIds = platforms.OfType<MetadataSpecProperty>().Select(x => x.Id).ToList();
            var nameProps = platforms.OfType<MetadataNameProperty>().Select(x => x.Name).ToList();
            Check(specIds.Contains("pc_windows") && specIds.Contains("sony_psp") && specIds.Contains("macintosh") && specIds.Contains("pc_linux"),
                "Expected built-in spec ids in GetPlatforms, got: " + string.Join(",", specIds));
            Check(nameProps.Contains("Android") && nameProps.Contains("iOS"),
                "Android/iOS must be emitted as MetadataNameProperty, got: " + string.Join(",", nameProps));
            p3.Dispose();
        }

        private static void TestSourceGuards()
        {
            ISiteSource[] sources = { new YmgalSource(), new KungalSource(), new HikarinagiSource(), new ShionlibSource(), new TouchgalSource() };
            foreach (var s in sources)
            {
                bool threw = false;
                try
                {
                    s.GetAsync(null, new FetchOptions(), CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (ScrapeException) { threw = true; }
                catch (Exception) { threw = false; }
                Check(threw, s.SiteKey + ": GetAsync(null hit) must throw ScrapeException, not NRE.");
            }
        }

        // ---------------- Online integration ----------------
        private static string TryReadLocalPlayniteToken()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("TOUCHGAL_API_TOKEN");
                if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
                string roam = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string path = Path.Combine(roam, "Playnite", "ExtensionsData", "af145bc3-1883-4933-a1d7-d5124de2cccd", "config.json");
                if (!File.Exists(path)) return null;
                JsonValue root;
                if (!JsonValue.TryParse(File.ReadAllText(path), out root)) return null;
                return J.Str(root, "TouchgalApiToken");
            }
            catch { return null; }
        }

        private static void TestOnlineIntegration()
        {
            string token = TryReadLocalPlayniteToken();
            var touch = new TouchgalSource { ApiToken = token };
            ISiteSource[] sources = { new YmgalSource(), new KungalSource(), new HikarinagiSource(), new ShionlibSource(), touch };
            var vndbPattern = new Regex(@"^https://vndb\.org/\d+$", RegexOptions.IgnoreCase);
            bool checkedVndbHttp = false;

            foreach (var source in sources)
            {
                if (source is TouchgalSource && string.IsNullOrWhiteSpace(token))
                {
                    Console.WriteLine("  [SKIP] Touchgal online: no local API token configured.");
                    continue;
                }
                var options = new FetchOptions
                {
                    PreferChineseTitle = true,
                    PreferChineseDescription = true,
                    IncludeNsfw = true,
                    MaxTags = 10,
                    ApiToken = token,
                    AcceptBestGuess = false
                };
                Console.WriteLine("  -> Testing " + source.SiteKey + " ...");
                try
                {
                    var hits = source.SearchAsync("千恋＊万花", 5, options, CancellationToken.None).GetAwaiter().GetResult();
                    Check(hits != null && hits.Count > 0, source.SiteKey + " online search returned 0 hits.");
                    var game = source.GetAsync(hits[0], options, CancellationToken.None).GetAwaiter().GetResult();
                    Check(game != null && !string.IsNullOrWhiteSpace(game.Name), source.SiteKey + " online detail Name is empty.");
                    Check(game.Links.Count <= 12, source.SiteKey + " Links.Count exceeds 12: " + game.Links.Count);
                    foreach (var l in game.Links)
                    {
                        Check(UrlUtil.IsSafeLinkUrl(l.Url), source.SiteKey + " produced unsafe link URL: " + l.Url);
                        Check(!vndbPattern.IsMatch(l.Url), source.SiteKey + " produced BROKEN VNDB link missing 'v' prefix: " + l.Url);
                        Check(!l.Url.Trim().ToLowerInvariant().EndsWith(".7z") && !l.Url.Trim().ToLowerInvariant().EndsWith(".zip"),
                            source.SiteKey + " included an archive download link instead of a webpage: " + l.Url);
                    }

                    if (source is KungalSource)
                    {
                        int steamIdx = game.Links.FindIndex(l => l.Name == "Steam");
                        int vndbIdx = game.Links.FindIndex(l => l.Name == "VNDB");
                        if (steamIdx >= 0 && vndbIdx >= 0)
                            Check(vndbIdx < steamIdx, "Kungal link order violated: VNDB should come before Steam.");
                    }

                    Console.WriteLine("     OK: matched " + game.Name + " (" + game.SiteUrl + "), links=" + game.Links.Count + ", devs=" + string.Join(",", game.Developers) + ", pubs=" + string.Join(",", game.Publishers));

                    if (!checkedVndbHttp)
                    {
                        var vLink = game.Links.FirstOrDefault(l => l.Url.StartsWith("https://vndb.org/v", StringComparison.OrdinalIgnoreCase));
                        if (vLink != null)
                        {
                            var r = Http.GetAsync(vLink.Url, null, 0, CancellationToken.None).GetAwaiter().GetResult();
                            Check(r.IsSuccess, "Generated VNDB link did not return HTTP 2xx: " + vLink.Url + " -> HTTP " + r.StatusCode);
                            Console.WriteLine("     OK: Verified VNDB link HTTP 200: " + vLink.Url);
                            checkedVndbHttp = true;
                        }
                    }
                }
                catch (ScrapeException ex)
                {
                    if (ex.Kind != ScrapeErrorKind.Network && ex.Kind != ScrapeErrorKind.Timeout) throw;
                    // Environment-level network block (e.g. SNI reset to a specific domain): report as environmental skip,
                    // never count code assertion failures as passing. Only applies to Network/Timeout errors.
                    Console.WriteLine("  [WARN] " + source.SiteKey + " network unreachable from current environment (network block / timeout), skipped live assertion: " + ex.Message);
                }
            }

            // Real end-to-end automatic matching without interactive confirmation (never mismatch to another work).
            foreach (var source in new ISiteSource[] { new YmgalSource(), new KungalSource(), new HikarinagiSource(), new ShionlibSource() })
            {
                var autoGame = SourceResolver.ResolveAsync(source, "CLANNAD", null,
                    new FetchOptions { IncludeNsfw = true, PreferChineseTitle = true, AcceptBestGuess = false }, CancellationToken.None).GetAwaiter().GetResult();
                Check(autoGame != null, source.SiteKey + " ResolveAsync(CLANNAD) returned null.");
                double sim = Math.Max(Text.Similarity(autoGame.Name, "CLANNAD"),
                    Math.Max(Text.Similarity(autoGame.OriginalName, "CLANNAD"), Text.Similarity(autoGame.ChineseName, "CLANNAD")));
                if (autoGame.Aliases != null)
                    foreach (var a in autoGame.Aliases) sim = Math.Max(sim, Text.Similarity(a, "CLANNAD"));
                Check(sim >= 0.85, source.SiteKey + " ResolveAsync(CLANNAD) matched a different work: " + autoGame.Name + " (sim=" + sim + ")");
                Console.WriteLine("  -> Auto-resolve CLANNAD on " + source.SiteKey + " OK: " + autoGame.Name + " (sim=" + sim.ToString("0.00") + ")");
            }
        }
    }
}
