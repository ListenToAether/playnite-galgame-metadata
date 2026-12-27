using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GalgameMetadata.Shared;
using GalgameMetadata.Ymgal;
using GalgameMetadata.Kungal;
using GalgameMetadata.Hikarinagi;
using GalgameMetadata.Shionlib;
using GalgameMetadata.Touchgal;

namespace GalgameMetadata.Harness
{
    /// <summary>
    /// Console harness: runs the real scraping code outside Playnite.
    /// Usage:
    ///   Harness.exe [query] [siteKey]
    ///   Harness.exe --query "千恋＊万花" --only Kungal --token &lt;touchgal-token&gt; [--nsfw off]
    /// TouchGAL token resolution: --token > env TOUCHGAL_API_TOKEN > local Playnite TouchGAL plugin config.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string query = "千恋＊万花";
            string only = null;
            string token = null;
            bool includeNsfw = true;
            var positional = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--query", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) { query = args[++i]; }
                else if (string.Equals(a, "--only", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) { only = args[++i]; }
                else if (string.Equals(a, "--token", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) { token = args[++i]; }
                else if (string.Equals(a, "--nsfw", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    includeNsfw = !string.Equals(args[++i], "off", StringComparison.OrdinalIgnoreCase) &&
                                  !string.Equals(args[i], "false", StringComparison.OrdinalIgnoreCase);
                else if (!a.StartsWith("--")) positional.Add(a);
            }
            if (positional.Count > 0) query = positional[0];
            if (positional.Count > 1 && only == null) only = positional[1];

            if (string.IsNullOrWhiteSpace(token))
                token = Environment.GetEnvironmentVariable("TOUCHGAL_API_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
                token = TryReadLocalPlayniteToken("af145bc3-1883-4933-a1d7-d5124de2cccd", "TouchgalApiToken");

            var touchgal = new TouchgalSource { ApiToken = token };
            var sources = new List<ISiteSource>
            {
                new YmgalSource(),
                new KungalSource(),
                new HikarinagiSource(),
                new ShionlibSource(),
                touchgal
            };

            var options = new FetchOptions
            {
                PreferChineseTitle = true,
                PreferChineseDescription = true,
                IncludeNsfw = includeNsfw,
                MaxTags = 15,
                DownloadCover = false,
                DownloadScreenshots = false,
                AcceptBestGuess = false,
                ApiToken = token
            };

            var matchedSources = 0;
            var failures = 0;
            var skipped = 0;

            foreach (var source in sources)
            {
                if (!string.IsNullOrEmpty(only) && !string.Equals(only, source.SiteKey, StringComparison.OrdinalIgnoreCase)) continue;
                matchedSources++;
                Console.WriteLine();
                Console.WriteLine("=== " + source.Name + " ===");

                if (string.Equals(source.SiteKey, "Touchgal", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrWhiteSpace(token))
                {
                    if (!string.IsNullOrEmpty(only))
                    {
                        Console.WriteLine("FAILED: TouchGAL needs an API token. Pass --token <token> or set TOUCHGAL_API_TOKEN, or configure it in Playnite settings first.");
                        failures++;
                        continue;
                    }
                    Console.WriteLine("SKIPPED: TouchGAL (no API token configured; pass --token or set TOUCHGAL_API_TOKEN to test it).");
                    skipped++;
                    continue;
                }

                try
                {
                    var started = DateTime.UtcNow;
                    var hits = source.SearchAsync(query, 5, options, CancellationToken.None).GetAwaiter().GetResult();
                    if (hits == null) hits = new List<SearchHit>();
                    Console.WriteLine(string.Format("search hits: {0} in {1} ms", hits.Count, (int)(DateTime.UtcNow - started).TotalMilliseconds));
                    for (var i = 0; i < hits.Count && i < 5; i++)
                    {
                        Console.WriteLine(string.Format("  [{0}] id={1} title={2} alt={3} dev={4} year={5}",
                            i, hits[i].Id, hits[i].Title, hits[i].AltTitle, hits[i].Developer, hits[i].Year));
                    }
                    if (hits.Count == 0)
                    {
                        Console.WriteLine("FAILED: search returned 0 hits.");
                        failures++;
                        continue;
                    }

                    var detailStart = DateTime.UtcNow;
                    var game = source.GetAsync(hits[0], options, CancellationToken.None).GetAwaiter().GetResult();
                    if (game == null || string.IsNullOrWhiteSpace(game.Name) || string.IsNullOrWhiteSpace(game.SiteUrl))
                    {
                        Console.WriteLine("FAILED: detail returned null or missing Name/SiteUrl.");
                        failures++;
                        continue;
                    }
                    PrintGame(game, (int)(DateTime.UtcNow - detailStart).TotalMilliseconds);
                    Console.WriteLine("RESULT: OK");
                }
                catch (Exception ex)
                {
                    failures++;
                    Console.WriteLine("FAILED: " + ex.GetType().Name + ": " + ex.Message);
                    if (ex.InnerException != null) Console.WriteLine("  inner: " + ex.InnerException.Message);
                }
            }

            Console.WriteLine();
            if (matchedSources == 0)
            {
                Console.WriteLine("No source matched the --only filter '" + only + "'. Valid SiteKeys: Ymgal, Kungal, Hikarinagi, Shionlib, Touchgal.");
                return 2;
            }
            Console.WriteLine(string.Format("{0} source(s) passed, {1} skipped, {2} failed", matchedSources - skipped - failures, skipped, failures));
            return failures == 0 ? 0 : 1;
        }

        private static string TryReadLocalPlayniteToken(string pluginId, string propertyName)
        {
            try
            {
                string roam = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string path = Path.Combine(roam, "Playnite", "ExtensionsData", pluginId, "config.json");
                if (!File.Exists(path)) return null;
                JsonValue root;
                if (!JsonValue.TryParse(File.ReadAllText(path), out root)) return null;
                return J.Str(root, propertyName);
            }
            catch
            {
                return null;
            }
        }

        private static void PrintGame(ScrapedGame g, int ms)
        {
            Console.WriteLine(string.Format("detail in {0} ms", ms));
            Console.WriteLine("  name        : " + g.Name);
            Console.WriteLine("  original    : " + g.OriginalName);
            Console.WriteLine("  chinese     : " + g.ChineseName);
            Console.WriteLine("  aliases     : " + string.Join(" | ", g.Aliases));
            Console.WriteLine("  release     : " + g.Year + "-" + g.Month + "-" + g.Day);
            Console.WriteLine("  developers  : " + string.Join(" | ", g.Developers));
            Console.WriteLine("  publishers  : " + string.Join(" | ", g.Publishers));
            Console.WriteLine("  genres      : " + string.Join(" | ", g.Genres));
            Console.WriteLine("  platforms   : " + string.Join(" | ", g.Platforms));
            Console.WriteLine("  features    : " + string.Join(" | ", g.Features));
            Console.WriteLine("  score       : " + g.CommunityScore + " (raw " + g.RawScore + ")");
            Console.WriteLine("  age         : " + g.AgeRating + "  nsfw=" + g.Nsfw);
            Console.WriteLine("  tags (" + g.Tags.Count + ")   : " + string.Join(" | ", g.Tags));
            Console.WriteLine("  cover       : " + g.CoverUrl);
            Console.WriteLine("  banner      : " + g.BannerUrl);
            Console.WriteLine("  shots (" + g.Screenshots.Count + ")   : " + (g.Screenshots.Count > 0 ? g.Screenshots[0] : "-"));
            Console.WriteLine("  site        : " + g.SiteUrl);
            Console.WriteLine("  links       : " + string.Join(" | ", g.Links.ConvertAll(l => l.Name + "=" + l.Url)));
            var desc = g.Description ?? string.Empty;
            Console.WriteLine("  description : " + (desc.Length > 220 ? desc.Substring(0, 220) + "..." : desc).Replace("\r", " ").Replace("\n", " "));
        }
    }
}
