using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using GalgameMetadata.Shared;

namespace GalgameMetadata.Playnite
{
    /// <summary>
    /// Settings shared by all five metadata plugins. Implements IEditableObject properly:
    /// edits only change in-memory values; BeginEdit snapshots, EndEdit persists via the host callback,
    /// and CancelEdit restores the snapshot (so Playnite's Cancel / close-window actually reverts).
    /// </summary>
    public class PluginSettings : ISettings
    {
        public string UiLanguage { get; set; }
        public string TitleLanguage { get; set; }
        public string DescriptionLanguage { get; set; }
        public bool IncludeNsfwResults { get; set; }
        public bool DownloadCover { get; set; }
        public bool DownloadScreenshots { get; set; }
        public int MaxTags { get; set; }
        public bool AcceptBestGuess { get; set; }
        public bool AskManualSelection { get; set; }
        public string TouchgalApiToken { get; set; }

        // Private fields are ignored by Playnite's JSON serializer (which serializes public members only).
        private PluginSettings _snapshot;
        private Action _saveAction;

        public PluginSettings()
        {
            UiLanguage = "zh";
            TitleLanguage = "chinese";
            DescriptionLanguage = "chinese";
            IncludeNsfwResults = true;
            DownloadCover = true;
            DownloadScreenshots = true;
            MaxTags = 0;
            AcceptBestGuess = false;
            AskManualSelection = true;
            TouchgalApiToken = null;
        }

        internal void SetSaveAction(Action saveAction)
        {
            _saveAction = saveAction;
        }

        public bool VerifySettings(out List<string> issues)
        {
            issues = new List<string>();
            NormalizeValues();
            return true;
        }

        public void BeginEdit()
        {
            _snapshot = CopyValuesToNew();
        }

        public void EndEdit()
        {
            _snapshot = null;
            NormalizeValues();
            L.Ui = UiLanguage;
            InvokeSave();
        }

        public void CancelEdit()
        {
            if (_snapshot != null)
            {
                CopyValuesFrom(_snapshot);
                _snapshot = null;
            }
            L.Ui = UiLanguage;
        }

        private void InvokeSave()
        {
            if (_saveAction == null) return;
            try
            {
                _saveAction();
            }
            catch
            {
                // Saving is best-effort; Playnite may also persist settings itself.
            }
        }

        private void NormalizeValues()
        {
            if (!string.Equals(UiLanguage, "en", StringComparison.OrdinalIgnoreCase)) UiLanguage = "zh";
            else UiLanguage = "en";
            if (!string.Equals(TitleLanguage, "original", StringComparison.OrdinalIgnoreCase)) TitleLanguage = "chinese";
            else TitleLanguage = "original";
            if (!string.Equals(DescriptionLanguage, "original", StringComparison.OrdinalIgnoreCase)) DescriptionLanguage = "chinese";
            else DescriptionLanguage = "original";
            if (MaxTags < 0) MaxTags = 0;
            if (MaxTags > 100) MaxTags = 100;
        }

        private PluginSettings CopyValuesToNew()
        {
            var copy = new PluginSettings();
            copy.CopyValuesFrom(this);
            return copy;
        }

        private void CopyValuesFrom(PluginSettings other)
        {
            UiLanguage = other.UiLanguage;
            TitleLanguage = other.TitleLanguage;
            DescriptionLanguage = other.DescriptionLanguage;
            IncludeNsfwResults = other.IncludeNsfwResults;
            DownloadCover = other.DownloadCover;
            DownloadScreenshots = other.DownloadScreenshots;
            MaxTags = other.MaxTags;
            AcceptBestGuess = other.AcceptBestGuess;
            AskManualSelection = other.AskManualSelection;
            TouchgalApiToken = other.TouchgalApiToken;
        }

        public FetchOptions ToFetchOptions()
        {
            return new FetchOptions
            {
                PreferChineseTitle = !string.Equals(TitleLanguage, "original", StringComparison.OrdinalIgnoreCase),
                PreferChineseDescription = !string.Equals(DescriptionLanguage, "original", StringComparison.OrdinalIgnoreCase),
                IncludeNsfw = IncludeNsfwResults,
                MaxTags = MaxTags,
                DownloadCover = DownloadCover,
                DownloadScreenshots = DownloadScreenshots,
                AcceptBestGuess = AcceptBestGuess,
                ApiToken = TouchgalApiToken
            };
        }
    }

    /// <summary>Settings UI built in code, so no XAML/BAML build step is required.</summary>
    public class SettingsView : UserControl
    {
        private readonly Action _save;
        private PluginSettings _settings;
        private string _siteName;
        private string _siteUrl;
        private bool _showApiToken;

        public SettingsView(PluginSettings settings, string siteName, string siteUrl)
            : this(settings, siteName, siteUrl, false, null)
        {
        }

        public SettingsView(PluginSettings settings, string siteName, string siteUrl, bool showApiToken)
            : this(settings, siteName, siteUrl, showApiToken, null)
        {
        }

        public SettingsView(PluginSettings settings, string siteName, string siteUrl, bool showApiToken, Action save)
        {
            _save = save;
            if (settings == null) settings = new PluginSettings();
            L.Ui = settings.UiLanguage;
            Build(settings, siteName, siteUrl, showApiToken);
        }

        private void Build(PluginSettings settings, string siteName, string siteUrl, bool showApiToken)
        {
            _settings = settings;
            _siteName = siteName;
            _siteUrl = siteUrl;
            _showApiToken = showApiToken;

            var panel = new StackPanel { Margin = new Thickness(14) };

            panel.Children.Add(new TextBlock
            {
                Text = siteName + L.T(" 元数据设置", " metadata settings"),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });
            panel.Children.Add(new TextBlock
            {
                Text = L.T("数据来源：", "Data source: ") + siteUrl,
                Opacity = 0.7,
                Margin = new Thickness(0, 0, 0, 12)
            });

            panel.Children.Add(ComboRow(L.T("界面语言", "Language"), settings.UiLanguage, new[]
            {
                new KeyValuePair<string, string>("zh", "中文"),
                new KeyValuePair<string, string>("en", "English")
            }, value =>
            {
                settings.UiLanguage = value;
                L.Ui = value;
                // Rebuild once the combo box finished raising its own event. Save happens in EndEdit().
                Dispatcher.BeginInvoke((Action)Rebuild);
            }));

            panel.Children.Add(ComboRow(L.T("标题语言", "Title language"), settings.TitleLanguage, new[]
            {
                new KeyValuePair<string, string>("chinese", L.T("有中文时用中文", "Use Chinese when available")),
                new KeyValuePair<string, string>("original", L.T("使用原标题", "Use original title"))
            }, value => { settings.TitleLanguage = value; }));

            panel.Children.Add(ComboRow(L.T("简介语言", "Description language"), settings.DescriptionLanguage, new[]
            {
                new KeyValuePair<string, string>("chinese", L.T("有中文时用中文", "Use Chinese when available")),
                new KeyValuePair<string, string>("original", L.T("使用原文", "Use original text"))
            }, value => { settings.DescriptionLanguage = value; }));

            panel.Children.Add(CheckRow(L.T("在搜索结果中包含成人（R18）作品", "Include adult (R18) works in search results"), settings.IncludeNsfwResults,
                value => { settings.IncludeNsfwResults = value; }));

            panel.Children.Add(CheckRow(L.T("下载封面图片", "Download cover image"), settings.DownloadCover,
                value => { settings.DownloadCover = value; }));

            panel.Children.Add(CheckRow(L.T("下载背景图片", "Download background image"), settings.DownloadScreenshots,
                value => { settings.DownloadScreenshots = value; }));

            panel.Children.Add(CheckRow(L.T("没有精确匹配时接受最相近的结果", "Accept the closest result when nothing matches exactly"), settings.AcceptBestGuess,
                value => { settings.AcceptBestGuess = value; }));

            panel.Children.Add(CheckRow(L.T("每次刮削时手动确认匹配结果并选择背景图", "Confirm the match and pick a background image on every download"), settings.AskManualSelection,
                value => { settings.AskManualSelection = value; }));

            panel.Children.Add(new TextBlock
            {
                Text = L.T("开启后，每次下载元数据都会先弹出窗口：左边确认是哪一个条目，右边从该站点的背景图里点选一张。",
                    "When enabled, every metadata download first opens a window: confirm the entry on the left and pick a background image on the right."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7,
                Margin = new Thickness(0, 4, 0, 0)
            });

            panel.Children.Add(new TextBlock
            {
                Text = L.T("最大标签数量（0 = 不限制，最大 100）", "Maximum number of tags (0 = unlimited, max 100)"),
                Margin = new Thickness(0, 10, 0, 2)
            });
            var tags = new TextBox
            {
                Text = settings.MaxTags.ToString(),
                Width = 60,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            tags.TextChanged += delegate
            {
                int parsed;
                if (int.TryParse(tags.Text, out parsed) && parsed >= 0 && parsed <= 100) settings.MaxTags = parsed;
            };
            panel.Children.Add(tags);

            if (showApiToken)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = L.T("TouchGAL API 令牌", "TouchGAL API token"),
                    Margin = new Thickness(0, 14, 0, 2)
                });
                var token = new PasswordBox
                {
                    Width = 320,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Password = settings.TouchgalApiToken ?? string.Empty
                };
                token.PasswordChanged += delegate { settings.TouchgalApiToken = token.Password; };
                panel.Children.Add(token);
                panel.Children.Add(new TextBlock
                {
                    Text = L.T(
                        "令牌以掩码显示，仅在点击「确定/保存」后写入本地设置，点击「取消」不会修改已保存的令牌。请登录 https://developer.touchgal.com 创建 API 令牌并粘贴到这里。",
                        "The token is masked and only written to local settings when you confirm/save; Cancel discards changes. Sign in at https://developer.touchgal.com to create a token."),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7,
                    Margin = new Thickness(0, 6, 0, 0)
                });
            }

            panel.Children.Add(new TextBlock
            {
                Text = L.T(
                    "默认用游戏名在该站搜索。建议把该游戏的站点页面链接加到 Playnite 游戏的“链接”里，这样之后刮削会按 ID 精确匹配（例如 https://www.ymgal.games/ga22374）。",
                    "The game name is used to search this site. Adding the site page of a game to the game's Links in Playnite makes later downloads match by ID (for example https://www.ymgal.games/ga22374)."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7,
                Margin = new Thickness(0, 14, 0, 0)
            });

            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = panel
            };
        }

        private void Rebuild()
        {
            Content = null;
            Build(_settings, _siteName, _siteUrl, _showApiToken);
        }

        private static FrameworkElement CheckRow(string text, bool value, Action<bool> setter)
        {
            var box = new CheckBox
            {
                Content = text,
                IsChecked = value,
                Margin = new Thickness(0, 8, 0, 0)
            };
            box.Checked += delegate { setter(true); };
            box.Unchecked += delegate { setter(false); };
            return box;
        }

        private static FrameworkElement ComboRow(string label, string value,
            IEnumerable<KeyValuePair<string, string>> options, Action<string> setter)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 2) });

            var combo = new ComboBox { Width = 280, HorizontalAlignment = HorizontalAlignment.Left };
            var items = options.ToList();
            foreach (var option in items) combo.Items.Add(option.Value);
            var index = items.FindIndex(o => string.Equals(o.Key, value, StringComparison.OrdinalIgnoreCase));
            combo.SelectedIndex = index < 0 ? 0 : index;
            combo.SelectionChanged += delegate
            {
                var selected = combo.SelectedIndex;
                if (selected >= 0 && selected < items.Count) setter(items[selected].Key);
            };
            panel.Children.Add(combo);
            return panel;
        }
    }

    /// <summary>Fields every site provider can return.</summary>
    public static class FieldMap
    {
        public static readonly List<MetadataField> All = new List<MetadataField>
        {
            MetadataField.Name,
            MetadataField.Genres,
            MetadataField.ReleaseDate,
            MetadataField.Developers,
            MetadataField.Publishers,
            MetadataField.Tags,
            MetadataField.Description,
            MetadataField.Links,
            MetadataField.CommunityScore,
            MetadataField.CoverImage,
            MetadataField.BackgroundImage,
            MetadataField.AgeRating,
            MetadataField.Platform,
            MetadataField.Features,
            MetadataField.Series
        };
    }

    /// <summary>Base class with the Playnite boilerplate shared by all five plugins.</summary>
    public abstract class SiteMetadataPlugin : MetadataPlugin
    {
        protected readonly IPlayniteAPI Api;
        protected readonly ISiteSource Source;
        protected readonly PluginSettings Settings;
        protected readonly ILogger Log;

        protected SiteMetadataPlugin(IPlayniteAPI api, ISiteSource source) : base(api)
        {
            Api = api;
            Source = source;
            Log = LogManager.GetLogger("GalgameMetadata");
            Settings = LoadPluginSettings<PluginSettings>() ?? new PluginSettings();
            Settings.SetSaveAction(delegate { SavePluginSettings(Settings); });
            List<string> issues;
            Settings.VerifySettings(out issues);
            L.Ui = Settings.UiLanguage;
            Properties = new MetadataPluginProperties { HasSettings = true };
        }

        public override string Name
        {
            get { return Source.Name; }
        }

        public override List<MetadataField> SupportedFields
        {
            get { return FieldMap.All; }
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return Settings;
        }

        public override UserControl GetSettingsView(bool firstRunView)
        {
            return new SettingsView(Settings, Source.Name, Source.HomeUrl, ShowApiToken, delegate { SavePluginSettings(Settings); });
        }

        protected virtual bool ShowApiToken
        {
            get { return false; }
        }

        public override OnDemandMetadataProvider GetMetadataProvider(MetadataRequestOptions options)
        {
            return new SiteProvider(Source, Settings, options, Api, Log);
        }
    }

    /// <summary>Resolves one Playnite game against one site and exposes the fields Playnite asks for.</summary>
    public class SiteProvider : OnDemandMetadataProvider
    {
        private readonly ISiteSource _source;
        private readonly PluginSettings _settings;
        private readonly MetadataRequestOptions _options;
        private readonly IPlayniteAPI _api;
        private readonly ILogger _log;
        private readonly object _loadSync = new object();

        private ScrapedGame _game;
        private Exception _error;
        private bool _loaded;

        public SiteProvider(ISiteSource source, PluginSettings settings, MetadataRequestOptions options,
            IPlayniteAPI api, ILogger log)
        {
            _source = source;
            _settings = settings;
            _options = options;
            _api = api;
            _log = log;
        }

        public override List<MetadataField> AvailableFields
        {
            get { return FieldMap.All; }
        }

        private ScrapedGame Load(CancellationToken cancel)
        {
            lock (_loadSync)
            {
                if (_loaded) return _game;
                _loaded = true;

                var name = _options.GameData == null ? null : _options.GameData.Name;
                List<string> urls = null;
                if (_options.GameData != null && _options.GameData.Links != null)
                    urls = _options.GameData.Links.Where(l => l != null).Select(l => l.Url).ToList();

                try
                {
                    L.Ui = _settings.UiLanguage;
                    var options = _settings.ToFetchOptions();
                    var interactive = _settings.AskManualSelection && !_options.IsBackgroundDownload && _api != null;
                    if (interactive)
                    {
                        var api = _api;
                        var source = _source;
                        var log = _log;
                        var dispatcher = api.MainView == null ? null : api.MainView.UIDispatcher;
                        _log.Info(string.Format("{0}: asking the user to pick a result for \"{1}\" (onUiThread={2}).",
                            _source.SiteKey, name, dispatcher != null && dispatcher.CheckAccess()));
                        _game = PumpedRun.Run(dispatcher,
                            () => InteractiveResolver.Resolve(api, source, name, urls, options, cancel, log));
                    }
                    else
                    {
                        _game = Task.Run(() => SourceResolver.ResolveAsync(_source, name, urls, options, cancel), cancel)
                            .GetAwaiter().GetResult();
                    }

                    if (_game != null)
                    {
                        _log.Info(string.Format("{0}: matched \"{1}\" to {2} ({3}).",
                            _source.SiteKey, name, _game.Name, _game.SiteUrl));
                    }
                    else
                    {
                        _log.Info(string.Format("{0}: user skipped this source for \"{1}\".", _source.SiteKey, name));
                    }
                }
                catch (OperationCanceledException ex)
                {
                    _error = ex;
                    if (cancel.IsCancellationRequested)
                    {
                        // User explicitly cancelled: never show a scary error notification.
                        _log.Info(string.Format("{0}: download cancelled by user for \"{1}\".", _source.SiteKey, name));
                        return null;
                    }
                    // OperationCanceledException without caller cancellation = HTTP client timeout.
                    var timeoutEx = new ScrapeException(L.T(
                        _source.Name + " 请求超时，请检查网络连接后重试。",
                        _source.Name + " request timed out. Please check your connection and try again."), ScrapeErrorKind.Timeout, null, ex);
                    _error = timeoutEx;
                    _log.Error(ex, string.Format("{0}: request timed out for \"{1}\".", _source.SiteKey, name));
                    ReportError(timeoutEx.Message);
                    return null;
                }
                catch (Exception ex)
                {
                    _error = ex;
                    _log.Error(ex, string.Format("{0}: download failed for \"{1}\".", _source.SiteKey, name));
                    ReportError(ex.Message);
                    return null;
                }

                return _game;
            }
        }

        private void ReportError(string message)
        {
            if (_options == null || _options.IsBackgroundDownload || _api == null) return;
            try
            {
                var msg = string.IsNullOrWhiteSpace(message) ? L.T("下载元数据失败。", "Failed to download metadata.") : message.Trim();
                if (msg.Length > 320) msg = msg.Substring(0, 320) + "...";
                _api.Notifications.Add(new NotificationMessage(
                    _source.SiteKey + "-error",
                    _source.Name + ": " + msg,
                    NotificationType.Error));
            }
            catch
            {
                // Notifications are best effort only.
            }
        }

        private static IEnumerable<MetadataProperty> Names(IEnumerable<string> values)
        {
            if (values == null) return null;
            var list = new List<MetadataProperty>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in values)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var value = raw.Trim();
                if (value.Length == 0 || !seen.Add(value)) continue;
                list.Add(new MetadataNameProperty(value));
            }
            return list.Count == 0 ? null : list;
        }

        private IEnumerable<MetadataProperty> Limited(IEnumerable<string> values)
        {
            var max = _settings.MaxTags;
            var list = values == null ? new List<string>() : values.ToList();
            if (max > 0 && list.Count > max) list = list.Take(max).ToList();
            return Names(list);
        }

        private MetadataFile Image(string url, bool enabled, CancellationToken cancel)
        {
            if (!enabled || string.IsNullOrWhiteSpace(url)) return null;
            // SSRF guard: never fetch loopback/private/link-local/reserved hosts, and only fetch from
            // this source's known image CDN allowlist.
            if (!UrlUtil.IsSafeDownloadUrl(url)) return null;
            if (!UrlUtil.IsHostAllowed(url, _source.ImageHosts)) return null;

            byte[] bytes = null;
            try
            {
                bytes = Images.TryDownload(url, _source.HomeUrl, cancel).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                // Fall back to letting Playnite fetch the URL on its own.
            }

            var fileName = UrlUtil.FileNameFromUrl(url);
            if (bytes != null && bytes.Length > 0)
            {
                // Classic formats supported natively by Playnite: pass bytes through without re-encoding
                // (avoids turning a small JPEG into a multi-megabyte PNG and saves CPU/memory).
                if (IsClassicImage(bytes))
                {
                    var normalizedName = EnsureImageExtension(fileName, bytes);
                    return new MetadataFile(normalizedName, bytes, url);
                }

                // Formats Playnite cannot decode by itself (e.g. AVIF): convert via WIC if a codec is installed.
                var png = ImageUtil.ToPng(bytes);
                if (png != null && png.Length > 0)
                {
                    var pngName = Path.ChangeExtension(string.IsNullOrEmpty(fileName) ? "image.png" : fileName, ".png");
                    return new MetadataFile(pngName, png, url);
                }

                if (_log != null)
                {
                    _log.Warn(string.Format("Skipping image in an unsupported format: {0}", url));
                }
                return null;
            }

            // Download failed: do not hand an AVIF URL back to Playnite on systems that may lack the AV1 codec
            // (would render as an empty frame). Other URLs get Playnite's own fetcher as a fallback.
            if (fileName.EndsWith(".avif", StringComparison.OrdinalIgnoreCase))
                return null;

            return new MetadataFile(url);
        }

        private static string EnsureImageExtension(string fileName, byte[] data)
        {
            string ext = null;
            if (data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) ext = ".png";
            else if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xD8) ext = ".jpg";
            else if (data.Length >= 3 && data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46) ext = ".gif";
            else if (data.Length >= 2 && data[0] == 0x42 && data[1] == 0x4D) ext = ".bmp";
            if (ext == null) return fileName;
            return Path.ChangeExtension(string.IsNullOrEmpty(fileName) ? ("image" + ext) : fileName, ext);
        }

        private static bool IsClassicImage(byte[] data)
        {
            if (data == null || data.Length < 4) return false;
            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return true;
            if (data[0] == 0xFF && data[1] == 0xD8) return true;
            if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46) return true;
            if (data[0] == 0x42 && data[1] == 0x4D) return true;
            return false;
        }

        public override string GetName(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            return game == null ? null : Text.FirstNonEmpty(game.Name, game.ChineseName, game.OriginalName);
        }

        public override IEnumerable<MetadataProperty> GetGenres(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            return game == null ? null : Names(game.Genres);
        }

        public override ReleaseDate? GetReleaseDate(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            if (game == null || !game.Year.HasValue) return null;
            int y = game.Year.Value;
            if (y <= 1900 || y >= 2200) return null;
            if (game.Month.HasValue && game.Month.Value >= 1 && game.Month.Value <= 12)
            {
                int m = game.Month.Value;
                if (game.Day.HasValue && game.Day.Value >= 1 && game.Day.Value <= DateTime.DaysInMonth(y, m))
                    return new ReleaseDate(y, m, game.Day.Value);
                return new ReleaseDate(y, m);
            }
            return new ReleaseDate(y);
        }

        public override IEnumerable<MetadataProperty> GetDevelopers(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            return game == null ? null : Names(game.Developers);
        }

        public override IEnumerable<MetadataProperty> GetPublishers(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            return game == null ? null : Names(game.Publishers);
        }

        public override IEnumerable<MetadataProperty> GetTags(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            return game == null ? null : Limited(game.Tags);
        }

        public override string GetDescription(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            return game == null ? null : Text.ToHtml(game.Description);
        }

        public override int? GetCommunityScore(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            return game == null ? null : game.CommunityScore;
        }

        public override MetadataFile GetCoverImage(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            if (game == null) return null;
            return Image(game.CoverUrl, _settings.DownloadCover, args.CancelToken);
        }

        public override MetadataFile GetBackgroundImage(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            if (game == null) return null;
            var url = !string.IsNullOrWhiteSpace(game.BannerUrl)
                ? game.BannerUrl
                : (game.Screenshots != null && game.Screenshots.Count > 0 ? game.Screenshots[0] : null);
            return Image(url, _settings.DownloadScreenshots, args.CancelToken);
        }

        public override IEnumerable<Link> GetLinks(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            if (game == null || game.Links == null) return null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<Link>();
            foreach (var link in game.Links)
            {
                if (link == null || string.IsNullOrWhiteSpace(link.Url)) continue;
                if (!UrlUtil.IsSafeLinkUrl(link.Url)) continue;
                if (!seen.Add(link.Url)) continue;
                list.Add(new Link(string.IsNullOrWhiteSpace(link.Name) ? _source.Name : link.Name, link.Url));
            }
            return list.Count == 0 ? null : list;
        }

        public override IEnumerable<MetadataProperty> GetAgeRatings(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            if (game == null || string.IsNullOrWhiteSpace(game.AgeRating)) return null;
            return Names(new[] { game.AgeRating });
        }

        public override IEnumerable<MetadataProperty> GetPlatforms(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            if (game == null || game.Platforms == null) return null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<MetadataProperty>();
            foreach (var raw in game.Platforms)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string name = raw.Trim();
                string specId = PlatformMap.SpecIdFor(name);
                if (specId != null)
                {
                    if (seen.Add("id:" + specId)) list.Add(new MetadataSpecProperty(specId));
                }
                else
                {
                    if (seen.Add("name:" + name)) list.Add(new MetadataNameProperty(name));
                }
            }
            return list.Count == 0 ? null : list;
        }

        public override IEnumerable<MetadataProperty> GetFeatures(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            return game == null ? null : Names(game.Features);
        }

        public override IEnumerable<MetadataProperty> GetSeries(GetMetadataFieldArgs args)
        {
            var game = Load(args.CancelToken);
            if (game == null || string.IsNullOrWhiteSpace(game.Series)) return null;
            return Names(new[] { game.Series });
        }

        public override void Dispose()
        {
            _game = null;
            _error = null;
            base.Dispose();
        }
    }

    internal static class ImageUtil
    {
        /// <summary>Converts arbitrary image bytes (including AVIF via WIC) to PNG bytes, or null if undecodable.</summary>
        public static byte[] ToPng(byte[] data)
        {
            if (data == null || data.Length == 0) return null;
            try
            {
                using (var stream = new MemoryStream(data))
                {
                    // OnLoad decodes fully while the stream is open (required by WIC AVIF decoders).
                    var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    if (frame == null || frame.Width <= 0 || frame.Height <= 0) return null;
                    if ((double)frame.Width * frame.Height > 50000000.0) return null; // guard against image bombs
                    BitmapSource converted = frame;
                    if (frame.Format != PixelFormats.Bgra32 && frame.Format != PixelFormats.Pbgra32)
                    {
                        converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                    }

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(converted));
                    using (var output = new MemoryStream())
                    {
                        encoder.Save(output);
                        return output.ToArray();
                    }
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
