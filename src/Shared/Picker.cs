using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Playnite.SDK;
using GalgameMetadata.Shared;

namespace GalgameMetadata.Playnite
{
    /// <summary>What the user picked in the manual selection window.</summary>
    public class ManualSelection
    {
        public ScrapedGame Game { get; set; }
        public string BackgroundUrl { get; set; }
    }

    /// <summary>
    /// Runs a blocking task on a worker thread while still pumping the UI dispatcher,
    /// which is required because the worker asks the UI thread to show a modal window.
    /// </summary>
    public static class PumpedRun
    {
        public static T Run<T>(Dispatcher dispatcher, Func<T> work)
        {
            if (dispatcher == null || !dispatcher.CheckAccess())
            {
                return Task.Run(work).GetAwaiter().GetResult();
            }

            T result = default(T);
            Exception error = null;
            var frame = new DispatcherFrame();
            var task = Task.Run(() =>
            {
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    try
                    {
                        dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => { frame.Continue = false; }));
                    }
                    catch
                    {
                        // Dispatcher is shutting down; PushFrame will unwind on its own or has already exited.
                    }
                }
            });

            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
            if (error != null) throw error;
            return result;
        }
    }

    /// <summary>Search plus manual confirmation.</summary>
    public static class InteractiveResolver
    {
        public static ScrapedGame Resolve(IPlayniteAPI api, ISiteSource source, string gameName,
            IEnumerable<string> existingUrls, FetchOptions options, CancellationToken cancel, ILogger log)
        {
            var dispatcher = api == null || api.MainView == null ? null : api.MainView.UIDispatcher;
            return ResolveCore(dispatcher, source, gameName, existingUrls, options, cancel, log);
        }

        internal static ScrapedGame ResolveCore(Dispatcher dispatcher, ISiteSource source, string gameName,
            IEnumerable<string> existingUrls, FetchOptions options, CancellationToken cancel, ILogger log)
        {
            if (options == null) options = new FetchOptions();
            var query = gameName == null ? string.Empty : gameName.Trim();

            // An existing link to the site preselects a candidate, but the user confirms in the picker.
            var hits = new List<SearchHit>();
            string linkId = null;
            if (existingUrls != null)
            {
                foreach (var url in existingUrls)
                {
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    string id;
                    if (source.TryParseId(url, out id) && !string.IsNullOrEmpty(id))
                    {
                        linkId = id;
                        break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(linkId))
            {
                hits.Add(new SearchHit
                {
                    Id = linkId,
                    Title = query.Length == 0 ? source.PageUrl(linkId) : query,
                    Url = source.PageUrl(linkId)
                });
            }

            Exception searchError = null;
            if (query.Length > 0)
            {
                try
                {
                    var found = source.SearchAsync(query, 15, options, cancel).GetAwaiter().GetResult();
                    if (found != null)
                    {
                        foreach (var hit in found)
                        {
                            if (hit == null || string.IsNullOrWhiteSpace(hit.Id)) continue;
                            if (hits.Exists(h => string.Equals(h.Id, hit.Id, StringComparison.Ordinal))) continue;
                            hits.Add(hit);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // True cancellation must close/abort cleanly rather than show a stale picker.
                    if (cancel.IsCancellationRequested) throw;
                    searchError = new ScrapeException(L.T("搜索请求超时。", "Search request timed out."), ScrapeErrorKind.Timeout);
                }
                catch (Exception ex)
                {
                    searchError = ex;
                }
            }

            if (hits.Count == 0)
            {
                if (searchError != null)
                    throw new ScrapeException(string.Format(L.T("{0} 搜索失败：{1}", "{0} search failed: {1}"), source.Name, searchError.Message), searchError);
                throw new ScrapeException(string.Format(L.T("{0} 没有搜索到“{1}”的结果。", "{0} found no results for \"{1}\"."), source.Name, query));
            }

            var preselectId = linkId;
            if (string.IsNullOrWhiteSpace(preselectId))
            {
                double bestScore;
                var best = Text.BestIndex(hits, h => new[] { h.Title, h.AltTitle }, query, 0.45, out bestScore);
                preselectId = best >= 0 ? hits[best].Id : hits[0].Id;
            }

            ManualSelection selection = null;
            var pickerFailed = false;
            try
            {
                selection = ManualPicker.Pick(dispatcher, source, query, hits, options, cancel, preselectId, log);
            }
            catch (Exception ex)
            {
                // If the window cannot be shown (no UI thread, closing Playnite, ...) fall back to automatic matching.
                if (cancel.IsCancellationRequested || ex is OperationCanceledException) throw;
                pickerFailed = true;
                if (log != null) log.Error(ex, string.Format("{0}: manual selection window failed, using automatic matching.", source.SiteKey));
            }

            if (pickerFailed)
            {
                return SourceResolver.ResolveAsync(source, query, existingUrls, options, cancel).GetAwaiter().GetResult();
            }

            if (selection == null || selection.Game == null)
            {
                // User skipped this source (or closed the window): give Playnite no data instead of guessing.
                return null;
            }

            var game = selection.Game;
            if (string.IsNullOrWhiteSpace(selection.BackgroundUrl))
            {
                game.BannerUrl = null;
                if (game.Screenshots != null) game.Screenshots.Clear();
            }
            else
            {
                game.BannerUrl = selection.BackgroundUrl;
            }

            if (log != null)
            {
                log.Info(string.Format("{0}: user picked \"{1}\" for \"{2}\".", source.SiteKey, game.Name, query));
            }
            return game;
        }
    }

    internal static class ManualPicker
    {
        internal static Action<SelectionWindow> OnWindowCreated { get; set; }

        public static ManualSelection Pick(Dispatcher dispatcher, ISiteSource source, string gameName,
            List<SearchHit> hits, FetchOptions options, CancellationToken cancel, string preselectId, ILogger log)
        {
            if (hits == null || hits.Count == 0) return null;

            ManualSelection selection = null;
            Action show = delegate
            {
                var window = new SelectionWindow(source, gameName, hits, options, cancel, preselectId, log);
                try
                {
                    if (Application.Current != null && Application.Current.MainWindow != null &&
                        !ReferenceEquals(Application.Current.MainWindow, window))
                    {
                        window.Owner = Application.Current.MainWindow;
                    }
                }
                catch { }

                var created = OnWindowCreated;
                if (created != null) created(window);
                var ok = window.ShowDialog();
                if (ok == true) selection = window.Selection;
            };

            if (dispatcher == null || dispatcher.CheckAccess()) show();
            else dispatcher.Invoke(show);
            return selection;
        }
    }

    internal class SelectionWindow : Window
    {
        private sealed class Candidate
        {
            public SearchHit Hit;
            public ScrapedGame Game;
            public bool Loading;
            public bool Loaded;
            public string SelectedBackground;
            public Image RowImage;
            public TextBlock RowMeta;
        }

        private readonly ISiteSource _source;
        private readonly string _gameName;
        private readonly List<SearchHit> _hits;
        private readonly FetchOptions _options;
        private readonly CancellationToken _cancel;
        private readonly ILogger _log;

        private readonly List<Candidate> _candidates = new List<Candidate>();
        private readonly ListBox _list = new ListBox();
        private readonly WrapPanel _backgrounds = new WrapPanel { Margin = new Thickness(0) };
        private readonly TextBlock _info = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            Foreground = Theme.Text
        };
        private readonly TextBlock _status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85,
            Foreground = Theme.TextDim,
            VerticalAlignment = VerticalAlignment.Center
        };
        private readonly Button _ok = new Button
        {
            Content = L.T("使用这个条目", "Use this entry"),
            Width = 130,
            Height = 30,
            IsEnabled = false,
            Margin = new Thickness(8, 0, 0, 0),
            Style = Theme.PrimaryButton
        };
        private readonly Button _retry = new Button
        {
            Content = L.T("重试", "Retry"),
            Width = 70,
            Height = 30,
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = L.T("重新加载当前选中条目的资料与背景图", "Reload details and backgrounds for the selected entry"),
            Style = Theme.Button
        };
        private readonly CheckBox _useBackground = new CheckBox
        {
            Content = L.T("下载背景图（可在右侧点选）", "Download background image (pick one on the right)"),
            IsChecked = true,
            Foreground = Theme.Text,
            VerticalAlignment = VerticalAlignment.Center,
            Style = Theme.DarkCheckBox
        };

        // Cache only downscaled thumbnails (bounded count and decoded pixel width), never full-res bitmaps.
        private readonly Dictionary<string, BitmapSource> _imageCache = new Dictionary<string, BitmapSource>();
        private static readonly SemaphoreSlim ImageGate = new SemaphoreSlim(3, 3);

        private readonly CancellationTokenSource _windowCts = new CancellationTokenSource();
        private readonly CancellationTokenSource _linkedCts;
        private readonly CancellationTokenRegistration _externalCancelReg;
        private bool _closed;
        private bool _formatWarningShown;
        private bool _useBackgroundUserTouched;

        private string _selectedBackground;
        private Border _selectedBorder;
        private int _current = -1;

        public ManualSelection Selection { get; private set; }

        public SelectionWindow(ISiteSource source, string gameName, List<SearchHit> hits,
            FetchOptions options, CancellationToken cancel, string preselectId, ILogger log)
        {
            _source = source;
            _gameName = gameName;
            _hits = hits ?? new List<SearchHit>();
            _options = options ?? new FetchOptions();
            _cancel = cancel;
            _log = log;
            _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancel, _windowCts.Token);

            Title = source.Name + L.T(" - 选择匹配的条目", " - choose the matching entry");
            Width = 1000;
            Height = 700;
            MinWidth = 760;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            Background = Theme.Window;
            ShowInTaskbar = false;
            UseLayoutRounding = true;

            var chrome = new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            };
            WindowChrome.SetWindowChrome(this, chrome);

            _useBackground.IsChecked = _options.DownloadScreenshots;

            Content = new Border
            {
                Background = Theme.Window,
                BorderBrush = Theme.Border,
                BorderThickness = new Thickness(1),
                Child = BuildContent(gameName)
            };

            Resources.Add(typeof(System.Windows.Controls.Primitives.ScrollBar), Theme.ScrollBar);

            foreach (var hit in _hits)
            {
                var candidate = new Candidate { Hit = hit };
                _candidates.Add(candidate);
                var item = BuildCandidateItem(candidate);
                candidate.RowMeta = FindRowMeta(item);
                _list.Items.Add(item);
            }

            var preselect = 0;
            if (!string.IsNullOrEmpty(preselectId))
            {
                var index = _hits.FindIndex(h => h != null && string.Equals(h.Id, preselectId, StringComparison.Ordinal));
                if (index >= 0) preselect = index;
            }
            _list.SelectedIndex = preselect;

            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    DialogResult = false;
                }
            };

            Closed += delegate
            {
                _closed = true;
                try { _windowCts.Cancel(); } catch { }
                try { _externalCancelReg.Dispose(); } catch { }
                _imageCache.Clear();
                try { _windowCts.Dispose(); } catch { }
                try { _linkedCts.Dispose(); } catch { }
            };

            _externalCancelReg = _cancel.Register(delegate
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!_closed) DialogResult = false;
                    }));
                }
                catch { }
            });

            // Initial selection change fires before Loaded; LoadCandidate handles in-flight requests safely.
            Loaded += delegate
            {
                if (_list.SelectedIndex < 0) _list.SelectedIndex = 0;
                LoadCandidate(_list.SelectedIndex);
            };
        }

        private TextBlock FindRowMeta(ListBoxItem item)
        {
            // Located via Tag for a direct reference without fragile visual tree walking.
            return item.Tag as TextBlock;
        }

        private FrameworkElement BuildContent(string gameName)
        {
            var root = new DockPanel();

            var header = new Border
            {
                Background = Theme.Header,
                Padding = new Thickness(16, 10, 8, 10),
                BorderBrush = Theme.Border,
                BorderThickness = new Thickness(0, 0, 0, 1)
            };
            header.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed) DragMove();
            };

            var headerGrid = new DockPanel();
            var close = new Button
            {
                Content = "✕",
                Width = 34,
                Height = 26,
                Style = Theme.CloseButton,
                ToolTip = L.T("关闭（不选这个来源）", "Close (skip this source)")
            };
            close.Click += delegate { DialogResult = false; };
            DockPanel.SetDock(close, Dock.Right);
            headerGrid.Children.Add(close);

            var headerPanel = new StackPanel();
            headerPanel.Children.Add(new TextBlock
            {
                Text = L.T("从 " + _source.Name + " 选择要使用的条目", "Choose the entry to use from " + _source.Name),
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Text
            });
            headerPanel.Children.Add(new TextBlock
            {
                Text = L.T("Playnite 里的游戏名：", "Game name in Playnite: ") + (gameName ?? "") + L.T("    数据源：", "    Data source: ") + _source.HomeUrl,
                Opacity = 0.7,
                Foreground = Theme.TextDim,
                Margin = new Thickness(0, 3, 0, 0)
            });
            headerGrid.Children.Add(headerPanel);
            header.Child = headerGrid;
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var footer = new Border
            {
                Background = Theme.Footer,
                Padding = new Thickness(16, 10, 16, 10),
                BorderBrush = Theme.Border,
                BorderThickness = new Thickness(0, 1, 0, 0)
            };
            var footerPanel = new DockPanel();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancelButton = new Button { Content = L.T("跳过这个来源", "Skip this source"), Width = 120, Height = 30, Style = Theme.Button };
            cancelButton.Click += delegate { DialogResult = false; };
            _ok.Click += delegate { Confirm(); };
            _retry.Click += delegate { RetryCurrent(); };
            _useBackground.Click += delegate { _useBackgroundUserTouched = true; };
            buttons.Children.Add(_useBackground);
            buttons.Children.Add(_retry);
            buttons.Children.Add(cancelButton);
            buttons.Children.Add(_ok);
            buttons.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(buttons, Dock.Right);
            footerPanel.Children.Add(buttons);
            footerPanel.Children.Add(_status);
            footer.Child = footerPanel;
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var split = new Grid();
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(390) });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _list.Background = Theme.List;
            _list.Foreground = Theme.Text;
            _list.BorderThickness = new Thickness(0, 0, 1, 0);
            _list.BorderBrush = Theme.Border;
            _list.ItemContainerStyle = Theme.ListItem;
            _list.SelectionChanged += delegate { LoadCandidate(_list.SelectedIndex); };
            Grid.SetColumn(_list, 0);
            split.Children.Add(_list);

            var right = new DockPanel { Margin = new Thickness(16, 12, 16, 12) };
            DockPanel.SetDock(_info, Dock.Top);
            right.Children.Add(_info);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _backgrounds
            };
            right.Children.Add(scroll);
            Grid.SetColumn(right, 1);
            split.Children.Add(right);

            root.Children.Add(split);
            return root;
        }

        private ListBoxItem BuildCandidateItem(Candidate candidate)
        {
            var hit = candidate.Hit;
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 6, 4, 6) };

            var image = new Image { Width = 62, Height = 88, Stretch = Stretch.UniformToFill };
            candidate.RowImage = image;
            var frame = new Border
            {
                Width = 62,
                Height = 88,
                Child = image,
                Margin = new Thickness(0, 0, 10, 0),
                Background = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22))
            };
            panel.Children.Add(frame);
            if (!string.IsNullOrWhiteSpace(hit.CoverUrl)) LoadImage(image, hit.CoverUrl, 124);

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Width = 272 };
            texts.Children.Add(new TextBlock
            {
                Text = Text.FirstNonEmpty(hit.Title, hit.AltTitle, L.T("(无标题)", "(untitled)")),
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 272
            });
            if (!string.IsNullOrWhiteSpace(hit.AltTitle) && !string.Equals(hit.AltTitle, hit.Title, StringComparison.Ordinal))
            {
                texts.Children.Add(new TextBlock
                {
                    Text = hit.AltTitle,
                    Opacity = 0.65,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 272
                });
            }
            var metaText = new TextBlock
            {
                Opacity = 0.65,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 272,
                Margin = new Thickness(0, 2, 0, 0)
            };
            metaText.Text = BuildCandidateMeta(candidate);
            candidate.RowMeta = metaText;
            texts.Children.Add(metaText);
            panel.Children.Add(texts);

            return new ListBoxItem
            {
                Content = panel,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Tag = metaText
            };
        }

        private string BuildCandidateMeta(Candidate candidate)
        {
            var hit = candidate.Hit;
            var meta = new List<string>();
            string developer = candidate.Game != null && candidate.Game.Developers.Count > 0
                ? candidate.Game.Developers[0]
                : hit.Developer;
            int? year = candidate.Game != null && candidate.Game.Year.HasValue ? candidate.Game.Year : hit.Year;

            if (!string.IsNullOrWhiteSpace(developer)) meta.Add(developer);
            if (year.HasValue) meta.Add(year.Value.ToString());
            var titleScore = Math.Max(Text.Similarity(_gameName, hit.Title),
                Text.Similarity(_gameName, Text.FirstNonEmpty(hit.AltTitle, hit.Title)));
            meta.Add(string.Format(L.T("匹配度 {0:0}%", "match {0:0}%"), titleScore * 100));
            return string.Join(" · ", meta.Where(m => !string.IsNullOrEmpty(m)).ToArray());
        }

        private void UpdateCandidateRow(Candidate candidate)
        {
            if (candidate == null || _closed) return;
            if (candidate.RowMeta != null) candidate.RowMeta.Text = BuildCandidateMeta(candidate);
            // Backfill cover thumbnail when search results did not include one (e.g. TouchGAL).
            if (candidate.RowImage != null && candidate.RowImage.Source == null &&
                candidate.Game != null && !string.IsNullOrWhiteSpace(candidate.Game.CoverUrl) &&
                string.IsNullOrWhiteSpace(candidate.Hit.CoverUrl))
            {
                LoadImage(candidate.RowImage, candidate.Game.CoverUrl, 124);
            }
        }

        private void RetryCurrent()
        {
            if (_closed || _current < 0 || _current >= _candidates.Count) return;
            var c = _candidates[_current];
            if (c.Loading) return;
            c.Loaded = false;
            LoadCandidate(_current);
        }

        private void LoadCandidate(int index)
        {
            if (_closed || index < 0 || index >= _candidates.Count) return;
            _current = index;
            _ok.IsEnabled = false; // Always disable until this specific candidate is fully loaded.

            var candidate = _candidates[index];
            if (candidate.Loaded)
            {
                FillBackgrounds(candidate);
                return;
            }
            if (candidate.Loading)
            {
                _status.Text = L.T("正在获取该条目的资料和背景图…", "Loading details and background images…");
                return;
            }

            candidate.Loading = true;
            _status.Text = L.T("正在获取该条目的资料和背景图…", "Loading details and background images…");
            var token = _linkedCts.Token;

            Task.Run(delegate
            {
                try
                {
                    var game = _source.GetAsync(candidate.Hit, _options, token).GetAwaiter().GetResult();
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        candidate.Loading = false;
                        if (_closed) return;
                        if (game == null)
                        {
                            if (_current == index)
                            {
                                _status.Text = L.T("没有取到资料，可点击「重试」。", "No data was returned. Click Retry to try again.");
                                _ok.IsEnabled = false;
                            }
                            return;
                        }
                        candidate.Loaded = true;
                        candidate.Game = game;
                        UpdateCandidateRow(candidate);
                        if (_current == index) FillBackgrounds(candidate);
                    }));
                }
                catch (Exception ex)
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            candidate.Loading = false;
                            if (_closed) return;
                            if (_current == index)
                            {
                                if (token.IsCancellationRequested || ex is OperationCanceledException)
                                {
                                    _status.Text = L.T("请求已取消或超时，可点击「重试」重新加载。", "Request cancelled or timed out. Click Retry to reload.");
                                }
                                else
                                {
                                    _status.Text = L.T("获取失败：", "Download failed: ") + ex.Message + L.T("（可点击「重试」）", " (click Retry to try again)");
                                }
                                _ok.IsEnabled = false;
                            }
                        }));
                    }
                    catch { }
                }
            });
        }

        private void FillBackgrounds(Candidate candidate)
        {
            var game = candidate.Game;
            _backgrounds.Children.Clear();
            _selectedBackground = null;
            _selectedBorder = null;
            _ok.IsEnabled = false;

            if (game == null)
            {
                _status.Text = L.T("没有取到资料，可点击「重试」。", "No data was returned. Click Retry.");
                return;
            }

            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(game.Name)) details.Add(game.Name);
            if (!string.IsNullOrWhiteSpace(game.OriginalName) && game.OriginalName != game.Name) details.Add(L.T("原名：", "Original title: ") + game.OriginalName);
            if (game.Developers != null && game.Developers.Count > 0) details.Add(L.T("开发商：", "Developer: ") + string.Join(L.T("、", ", "), game.Developers.Distinct().ToArray()));
            if (game.Publishers != null && game.Publishers.Count > 0) details.Add(L.T("发行商：", "Publisher: ") + string.Join(L.T("、", ", "), game.Publishers.Distinct().ToArray()));
            if (game.Year.HasValue)
            {
                details.Add(L.T("发售：", "Release: ") + (game.Month.HasValue
                    ? string.Format("{0}-{1:00}", game.Year.Value, game.Month.Value)
                    : game.Year.Value.ToString()));
            }
            if (game.Tags != null && game.Tags.Count > 0) details.Add(L.T("标签：", "Tags: ") + string.Join(L.T("、", ", "), game.Tags.Take(10).ToArray()));
            _info.Text = string.Join("\n", details.ToArray());

            var urls = new List<string>();
            if (UrlUtil.IsSafeLinkUrl(game.BannerUrl)) urls.Add(game.BannerUrl);
            if (game.Screenshots != null)
            {
                foreach (var shot in game.Screenshots)
                {
                    if (UrlUtil.IsSafeLinkUrl(shot) && !urls.Contains(shot)) urls.Add(shot);
                }
            }

            if (urls.Count == 0)
            {
                _status.Text = L.T("该条目没有提供背景图片，将只下载文字资料和封面。",
                    "This entry provides no background images; only text data and the cover will be downloaded.");
                if (!_useBackgroundUserTouched) _useBackground.IsChecked = false;
                candidate.SelectedBackground = null;
                _ok.IsEnabled = true;
                return;
            }

            if (!_useBackgroundUserTouched) _useBackground.IsChecked = _options.DownloadScreenshots;

            foreach (var url in urls)
            {
                _backgrounds.Children.Add(BuildThumbnail(url));
            }

            // Restore this candidate's previously chosen background if still available; else first image.
            string preferred = candidate.SelectedBackground;
            if (string.IsNullOrEmpty(preferred) || !urls.Contains(preferred)) preferred = urls[0];
            SelectBackgroundForUrl(preferred);

            _status.Text = string.Format(L.T("共 {0} 张背景图，点选一张后按“使用这个条目”。",
                "{0} background image(s) available - pick one, then press \"Use this entry\"."), urls.Count);
            _ok.IsEnabled = true;
        }

        private void SelectBackgroundForUrl(string url)
        {
            foreach (var child in _backgrounds.Children)
            {
                var border = child as Border;
                if (border != null && string.Equals(border.Tag as string, url, StringComparison.Ordinal))
                {
                    if (_selectedBorder != null) Highlight(_selectedBorder, false);
                    _selectedBorder = border;
                    _selectedBackground = url;
                    Highlight(border, true);
                    if (_current >= 0 && _current < _candidates.Count)
                        _candidates[_current].SelectedBackground = url;
                    return;
                }
            }
        }

        private FrameworkElement BuildThumbnail(string url)
        {
            var image = new Image { Width = 300, Height = 169, Stretch = Stretch.UniformToFill };
            var border = new Border
            {
                Width = 308,
                Height = 177,
                Margin = new Thickness(0, 0, 8, 8),
                BorderThickness = new Thickness(2),
                BorderBrush = Theme.Border,
                Background = Theme.Thumb,
                Child = image,
                Tag = url,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = url
            };
            border.MouseLeftButtonUp += delegate
            {
                SelectBackgroundForUrl(url);
            };
            LoadImage(image, url, 480);
            return border;
        }

        private static void Highlight(Border border, bool selected)
        {
            border.BorderBrush = selected ? Theme.Accent : Theme.Border;
            border.BorderThickness = new Thickness(selected ? 3 : 2);
        }

        private void LoadImage(Image target, string url, int decodePixelWidth)
        {
            if (_closed || target == null || string.IsNullOrEmpty(url)) return;
            // SSRF guard: reject loopback/private/link-local hosts and anything outside the source's image CDN allowlist.
            if (!UrlUtil.IsSafeDownloadUrl(url)) return;
            if (!UrlUtil.IsHostAllowed(url, _source.ImageHosts)) return;

            var key = decodePixelWidth.ToString() + "|" + url;
            BitmapSource cached;
            lock (_imageCache)
            {
                if (_imageCache.TryGetValue(key, out cached))
                {
                    target.Source = cached;
                    return;
                }
            }

            var token = _linkedCts.Token;
            Task.Run(delegate
            {
                bool entered = false;
                try
                {
                    ImageGate.Wait(token);
                    entered = true;
                    if (token.IsCancellationRequested) return;

                    var bytes = Images.TryDownload(url, _source.HomeUrl, token, 150).GetAwaiter().GetResult();
                    if (bytes == null || bytes.Length == 0 || token.IsCancellationRequested) return;

                    var bitmap = DecodeThumbnail(bytes, decodePixelWidth);
                    if (bitmap == null)
                    {
                        Dispatcher.BeginInvoke(new Action(ShowImageFormatWarning));
                        return;
                    }

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (_closed) return;
                        lock (_imageCache)
                        {
                            if (_imageCache.Count > 120) _imageCache.Clear();
                            _imageCache[key] = bitmap;
                        }
                        // Only attach to the Image if it is still in this window's visual tree; a rebuilt
                        // candidate list may have discarded the old thumbnail element by now.
                        if (target.IsDescendantOf(this)) target.Source = bitmap;
                    }));
                }
                catch (OperationCanceledException)
                {
                    // Window closed or cancelled: ignore silently.
                }
                catch (Exception)
                {
                    // A missing thumbnail is not worth interrupting the user.
                }
                finally
                {
                    if (entered) ImageGate.Release();
                }
            });
        }

        /// <summary>
        /// Decodes to a small thumbnail so cached bitmaps stay under a few hundred KB instead of ~8MB each
        /// (critical on 32-bit Playnite). Falls back to full decode + downscale for codecs needing it (AVIF).
        /// </summary>
        private static BitmapSource DecodeThumbnail(byte[] bytes, int targetWidth)
        {
            try
            {
                var bmp = new BitmapImage();
                using (var stream = new MemoryStream(bytes))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    bmp.DecodePixelWidth = targetWidth;
                    bmp.StreamSource = stream;
                    bmp.EndInit();
                }
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                // Fallback for WIC decoders that do not handle BitmapImage DecodePixelWidth.
            }

            try
            {
                byte[] pngBytes;
                using (var stream = new MemoryStream(bytes))
                {
                    var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    if (frame == null || frame.Width <= 0 || frame.Height <= 0) return null;
                    if ((double)frame.Width * frame.Height > 50000000.0) return null;
                    BitmapSource scaled = frame;
                    if (frame.Width > targetWidth)
                    {
                        double ratio = (double)targetWidth / frame.Width;
                        scaled = new TransformedBitmap(frame, new ScaleTransform(ratio, ratio));
                    }
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(scaled));
                    using (var ms = new MemoryStream())
                    {
                        encoder.Save(ms);
                        pngBytes = ms.ToArray();
                    }
                }
                var small = new BitmapImage();
                using (var ms2 = new MemoryStream(pngBytes))
                {
                    small.BeginInit();
                    small.CacheOption = BitmapCacheOption.OnLoad;
                    small.StreamSource = ms2;
                    small.EndInit();
                }
                small.Freeze();
                return small;
            }
            catch
            {
                return null;
            }
        }

        private void ShowImageFormatWarning()
        {
            if (_closed || _formatWarningShown) return;
            _formatWarningShown = true;
            if (!string.IsNullOrEmpty(_status.Text) && _status.Text.StartsWith("获取失败")) return;
            _status.Text = L.T(
                "部分图片为 AVIF 等格式，当前 Windows 缺少对应解码器（如 Microsoft Store 的「AV1 视频扩展」），无法预览或保存。",
                "Some images use AVIF or another format that Windows cannot decode (install the \"AV1 Video Extension\" from Microsoft Store), so they cannot be previewed or saved.");
        }

        private void Confirm()
        {
            var candidate = _current >= 0 && _current < _candidates.Count ? _candidates[_current] : null;
            // Guard against confirming while the displayed candidate is still loading or unloaded.
            if (candidate == null || candidate.Game == null || !candidate.Loaded || candidate.Loading) return;

            candidate.SelectedBackground = _selectedBackground;
            Selection = new ManualSelection
            {
                Game = candidate.Game,
                BackgroundUrl = _useBackground.IsChecked == true ? _selectedBackground : null
            };
            DialogResult = true;
        }
    }

    /// <summary>Dark palette + control templates for the manual selection window (no XAML).</summary>
    internal static class Theme
    {
        public static readonly Brush Window = Brush(0x1b, 0x1c, 0x1f);
        public static readonly Brush Header = Brush(0x24, 0x26, 0x2b);
        public static readonly Brush Footer = Brush(0x20, 0x22, 0x26);
        public static readonly Brush List = Brush(0x1e, 0x1f, 0x23);
        public static readonly Brush Thumb = Brush(0x26, 0x28, 0x2d);
        public static readonly Brush Border = Brush(0x3a, 0x3c, 0x42);
        public static readonly Brush Text = Brush(0xe8, 0xe8, 0xea);
        public static readonly Brush TextDim = Brush(0xa2, 0xa4, 0xac);
        public static readonly Brush Accent = Brush(0x3b, 0x9d, 0xff);
        public static readonly Brush ItemHover = Brush(0x2d, 0x2e, 0x33);
        public static readonly Brush ItemSelected = Brush(0x31, 0x3f, 0x59);

        public static readonly Style Button = CreateButton(
            Color.FromRgb(0x2f, 0x31, 0x38), Color.FromRgb(0x3a, 0x3d, 0x45),
            Color.FromRgb(0x46, 0x48, 0x50), Color.FromRgb(0xe8, 0xe8, 0xea));

        public static readonly Style PrimaryButton = CreateButton(
            Color.FromRgb(0x0e, 0x5c, 0x9e), Color.FromRgb(0x13, 0x72, 0xc4),
            Color.FromRgb(0x2f, 0x8b, 0xd8), Color.FromRgb(0xff, 0xff, 0xff));

        public static readonly Style CloseButton = CreateCloseButton();

        public static readonly Style DarkCheckBox = CreateCheckBox();

        public static readonly Style ListItem = CreateListItem();

        public static readonly Style ScrollBar = CreateScrollBar();

        private static Brush Brush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static Style CreateScrollBar()
        {
            const string markup =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'" +
                " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ScrollBar'>" +
                "<Setter Property='Width' Value='11'/>" +
                "<Setter Property='MinWidth' Value='11'/>" +
                "<Setter Property='Background' Value='Transparent'/>" +
                "<Setter Property='Template'><Setter.Value>" +
                "<ControlTemplate TargetType='ScrollBar'>" +
                "<Grid Background='Transparent'>" +
                "<Track x:Name='PART_Track' IsDirectionReversed='True'>" +
                "<Track.DecreaseRepeatButton>" +
                "<RepeatButton Command='ScrollBar.PageUpCommand' Opacity='0' Focusable='False' IsTabStop='False'/>" +
                "</Track.DecreaseRepeatButton>" +
                "<Track.Thumb>" +
                "<Thumb MinHeight='28'>" +
                "<Thumb.Template>" +
                "<ControlTemplate TargetType='Thumb'>" +
                "<Border Background='#4C4F57' CornerRadius='5' Margin='2,0,2,0'/>" +
                "</ControlTemplate>" +
                "</Thumb.Template>" +
                "</Thumb>" +
                "</Track.Thumb>" +
                "<Track.IncreaseRepeatButton>" +
                "<RepeatButton Command='ScrollBar.PageDownCommand' Opacity='0' Focusable='False' IsTabStop='False'/>" +
                "</Track.IncreaseRepeatButton>" +
                "</Track>" +
                "</Grid>" +
                "</ControlTemplate>" +
                "</Setter.Value></Setter>" +
                "</Style>";

            var style = (Style)System.Windows.Markup.XamlReader.Parse(markup);
            style.Seal();
            return style;
        }

        private static Style CreateButton(Color background, Color hover, Color border, Color foreground)
        {
            var style = new Style(typeof(System.Windows.Controls.Button));
            style.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(foreground)));
            style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(background)));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(border)));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 4, 12, 4)));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
            style.Setters.Add(new Setter(UIElement.SnapsToDevicePixelsProperty, true));

            var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
            var borderElement = new FrameworkElementFactory(typeof(System.Windows.Controls.Border), "bd");
            borderElement.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(3));
            borderElement.SetBinding(System.Windows.Controls.Border.BackgroundProperty, TemplateBinding("Background"));
            borderElement.SetBinding(System.Windows.Controls.Border.BorderBrushProperty, TemplateBinding("BorderBrush"));
            borderElement.SetBinding(System.Windows.Controls.Border.BorderThicknessProperty, TemplateBinding("BorderThickness"));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            borderElement.AppendChild(presenter);
            template.VisualTree = borderElement;

            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(System.Windows.Controls.Border.BackgroundProperty, new SolidColorBrush(hover), "bd"));
            template.Triggers.Add(hoverTrigger);

            var pressedTrigger = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
            pressedTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85, "bd"));
            template.Triggers.Add(pressedTrigger);

            var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.4, "bd"));
            template.Triggers.Add(disabledTrigger);

            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        private static Style CreateCloseButton()
        {
            var style = new Style(typeof(System.Windows.Controls.Button));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Text));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.FontSizeProperty, 13.0));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
            var template = CreateFlatTemplate();
            style.Setters.Add(new Setter(Control.TemplateProperty, template));

            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(System.Windows.Controls.Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0xc4, 0x2b, 0x1c)), "bd"));
            template.Triggers.Add(hoverTrigger);
            return style;
        }

        private static ControlTemplate CreateFlatTemplate()
        {
            var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
            var borderElement = new FrameworkElementFactory(typeof(System.Windows.Controls.Border), "bd");
            borderElement.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(3));
            borderElement.SetBinding(System.Windows.Controls.Border.BackgroundProperty, TemplateBinding("Background"));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            borderElement.AppendChild(presenter);
            template.VisualTree = borderElement;
            return template;
        }

        private static Style CreateCheckBox()
        {
            var style = new Style(typeof(System.Windows.Controls.CheckBox));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Text));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));

            var template = new ControlTemplate(typeof(System.Windows.Controls.CheckBox));
            var panel = new FrameworkElementFactory(typeof(StackPanel));
            panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

            var box = new FrameworkElementFactory(typeof(System.Windows.Controls.Border), "box");
            box.SetValue(FrameworkElement.WidthProperty, 14.0);
            box.SetValue(FrameworkElement.HeightProperty, 14.0);
            box.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(2));
            box.SetValue(System.Windows.Controls.Border.BorderThicknessProperty, new Thickness(1));
            box.SetValue(System.Windows.Controls.Border.BorderBrushProperty, Border);
            box.SetValue(System.Windows.Controls.Border.BackgroundProperty, Thumb);
            box.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 7, 0));
            box.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

            var mark = new FrameworkElementFactory(typeof(TextBlock), "mark");
            mark.SetValue(TextBlock.TextProperty, "✓");
            mark.SetValue(TextBlock.FontSizeProperty, 10.0);
            mark.SetValue(TextBlock.ForegroundProperty, Brushes.White);
            mark.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            mark.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            mark.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            box.AppendChild(mark);
            panel.AppendChild(box);

            var label = new FrameworkElementFactory(typeof(ContentPresenter));
            label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            panel.AppendChild(label);
            template.VisualTree = panel;

            var checkedTrigger = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            checkedTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "mark"));
            checkedTrigger.Setters.Add(new Setter(System.Windows.Controls.Border.BackgroundProperty, Accent, "box"));
            checkedTrigger.Setters.Add(new Setter(System.Windows.Controls.Border.BorderBrushProperty, Accent, "box"));
            template.Triggers.Add(checkedTrigger);

            var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5, "box"));
            template.Triggers.Add(disabledTrigger);

            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        private static Style CreateListItem()
        {
            var style = new Style(typeof(System.Windows.Controls.ListBoxItem));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Text));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));

            var template = new ControlTemplate(typeof(System.Windows.Controls.ListBoxItem));
            var borderElement = new FrameworkElementFactory(typeof(System.Windows.Controls.Border), "bd");
            borderElement.SetBinding(System.Windows.Controls.Border.BackgroundProperty, TemplateBinding("Background"));
            borderElement.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(4, 2, 4, 2));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            borderElement.AppendChild(presenter);
            template.VisualTree = borderElement;
            style.Setters.Add(new Setter(Control.TemplateProperty, template));

            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Control.BackgroundProperty, ItemHover));

            var selectedTrigger = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selectedTrigger.Setters.Add(new Setter(Control.BackgroundProperty, ItemSelected));
            template.Triggers.Add(selectedTrigger);
            template.Triggers.Add(hoverTrigger);

            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        private static Binding TemplateBinding(string property)
        {
            return new Binding(property) { RelativeSource = RelativeSource.TemplatedParent };
        }
    }
}
