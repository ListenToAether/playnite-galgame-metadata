using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GalgameMetadata.Shared;
using GalgameMetadata.Playnite;
using GalgameMetadata.Hikarinagi;
using GalgameMetadata.Kungal;

namespace GalgameMetadata.UiSmoke
{
    internal class FakeSource : ISiteSource
    {
        public string Name { get { return "Fake"; } }
        public string SiteKey { get { return "Fake"; } }
        public string HomeUrl { get { return "https://example.com/"; } }
        public bool TryParseId(string url, out string id) { id = null; return false; }
        public string PageUrl(string id) { return "https://example.com/game/" + id; }

        public string ImageBaseUrl = null;
        public int DelayMs = 0;

        public Task<List<SearchHit>> SearchAsync(string query, int limit, FetchOptions options, CancellationToken cancel)
        {
            return Task.FromResult(new List<SearchHit>());
        }

        public async Task<ScrapedGame> GetAsync(SearchHit hit, FetchOptions options, CancellationToken cancel)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs, cancel).ConfigureAwait(false);
            string baseUrl = ImageBaseUrl ?? "http://127.0.0.1:1";
            var game = new ScrapedGame
            {
                Name = hit != null && hit.Id == "2" ? "第二部作品" : "测试游戏",
                OriginalName = "テストゲーム",
                Year = 2016,
                Month = 7,
                Day = 29
            };
            game.Developers.Add(hit != null && hit.Id == "2" ? "开发社二" : "测试社");
            game.Publishers.Add("测试发行商");
            game.Tags.Add("测试标签一");
            game.Tags.Add("测试标签二");
            if (hit != null && hit.Id != "plain-nobg")
            {
                string prefix = hit != null ? hit.Id : "0";
                game.BannerUrl = baseUrl + "/" + prefix + "-bg1.png";
                game.Screenshots.Add(baseUrl + "/" + prefix + "-bg2.png");
                game.Screenshots.Add(baseUrl + "/" + prefix + "-bg3.png");
            }
            return game;
        }
    }

    internal static class UiSmoke
    {
        private static bool _hidden;
        private static byte[] _pngBytes;

        [STAThread]
        private static int Main(string[] args)
        {
            bool online = args != null && args.Any(a => string.Equals(a, "--online", StringComparison.OrdinalIgnoreCase));
            _hidden = args != null && args.Any(a => string.Equals(a, "--hidden", StringComparison.OrdinalIgnoreCase));
            _pngBytes = CreateTinyPng();

            int failed = 0;
            try
            {
                // 1. SettingsView basic render in zh.
                L.Ui = "zh";
                var settings = new PluginSettings { UiLanguage = "zh" };
                var plain = new SettingsView(settings, "Ymgal", "https://www.ymgal.games/", false, null);
                plain.Measure(new Size(700, 900));
                plain.Arrange(new Rect(0, 0, 700, 900));
                var plainTexts = new List<string>();
                Collect(plain, plainTexts);
                AssertTrue(plainTexts.Any(t => t.Contains("下载封面图片")), "SettingsView did not render Chinese labels.");
                Console.WriteLine("[PASS] SettingsView zh rendering");

                // 2. PluginSettings edit lifecycle: Cancel must revert without saving; EndEdit must save.
                int saveCount = 0;
                typeof(PluginSettings).GetMethod("SetSaveAction", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(settings, new object[] { new Action(delegate { saveCount++; }) });
                settings.MaxTags = 15;
                settings.BeginEdit();
                settings.MaxTags = 77;
                settings.TouchgalApiToken = "unsaved-token";
                settings.CancelEdit();
                AssertTrue(settings.MaxTags == 15 && string.IsNullOrEmpty(settings.TouchgalApiToken) && saveCount == 0,
                    "CancelEdit did not revert in-memory values or triggered an unwanted save.");
                settings.BeginEdit();
                settings.MaxTags = 20;
                settings.EndEdit();
                AssertTrue(settings.MaxTags == 20 && saveCount == 1, "EndEdit did not persist settings exactly once.");
                Console.WriteLine("[PASS] PluginSettings BeginEdit/EndEdit/CancelEdit lifecycle");

                // 3. Local loopback image server for deterministic offline picker tests.
                using (var server = new LoopbackImageServer())
                {
                    server.Start();
                    RunOfflineWindowTests(server.BaseUrl);
                    Console.WriteLine("[PASS] SelectionWindow offline flow tests (selection memory, loading guard, settings)");
                }

                // 4. English window assertions.
                L.Ui = "en";
                try
                {
                    var englishWindow = new SelectionWindow(new FakeSource(), "test game",
                        new List<SearchHit> { new SearchHit { Id = "with-bg", Title = "test", AltTitle = "orig" } },
                        new FetchOptions(), CancellationToken.None, "with-bg", null);
                    englishWindow.Measure(new Size(1000, 700));
                    englishWindow.Arrange(new Rect(0, 0, 1000, 700));
                    var englishTexts = new List<string>();
                    Collect(englishWindow.Content, englishTexts);
                    AssertTrue(englishTexts.Any(t => t.Contains("Use this entry")) &&
                               englishTexts.Any(t => t.Contains("Skip this source")) &&
                               !englishTexts.Any(t => t.Contains("使用这个条目")),
                        "English SelectionWindow labels are not in English.");
                    Console.WriteLine("[PASS] English window label assertions");
                }
                finally
                {
                    L.Ui = "zh";
                }

                // 5. ToHtml encoding & line break conversion.
                var html = Text.ToHtml("第一段\r\n第二段\n\n第三段 & <test>");
                if (html != "第一段<br>\n第二段<br>\n<br>\n第三段 &amp; &lt;test&gt;")
                    throw new InvalidOperationException("ToHtml output is wrong: " + html);
                Console.WriteLine("[PASS] ToHtml escaping and newline conversion");

                TestPumping();
                Console.WriteLine("[PASS] PumpedRun cross-thread dispatcher pumping");

                if (online)
                {
                    RunOnlinePickerTests();
                }
                else
                {
                    Console.WriteLine("Online picker tests skipped (pass --online to include live site window tests).");
                }

                Console.WriteLine("UI smoke OK (all assertions passed)");
            }
            catch (Exception ex)
            {
                failed = 1;
                Console.WriteLine("UI smoke FAILED: " + ex.GetType().Name + ": " + ex.Message);
            }
            return failed;
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static void RunOfflineWindowTests(string baseUrl)
        {
            var source = new FakeSource { ImageBaseUrl = baseUrl };
            var hits = new List<SearchHit>
            {
                new SearchHit { Id = "1", Title = "测试游戏一", AltTitle = "タイトル1", Developer = "测试社一", Year = 2016 },
                new SearchHit { Id = "2", Title = "测试游戏二", Developer = "测试社二", Year = 2017 }
            };
            string expectedBg2 = baseUrl + "/1-bg2.png";

            // Test A: choose second background, switch to candidate 2 (must lock _ok while loading), switch back (must remember).
            source.DelayMs = 150;
            var window = new SelectionWindow(source, "测试游戏", hits, new FetchOptions { DownloadScreenshots = true },
                CancellationToken.None, "1", null);
            PrepareWindowForRun(window);
            var okBtn = (Button)typeof(SelectionWindow).GetField("_ok", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
            var listBox = (ListBox)typeof(SelectionWindow).GetField("_list", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
            var useBgBox = (CheckBox)typeof(SelectionWindow).GetField("_useBackground", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
            var selectBgMethod = typeof(SelectionWindow).GetMethod("SelectBackgroundForUrl", BindingFlags.NonPublic | BindingFlags.Instance);
            var confirmMethod = typeof(SelectionWindow).GetMethod("Confirm", BindingFlags.NonPublic | BindingFlags.Instance);

            int phase = 0;
            bool sawDisabledWhileLoadingSecond = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            int ticks = 0;
            timer.Tick += delegate
            {
                ticks++;
                if (ticks > 200) // 20s safety timeout
                {
                    timer.Stop();
                    window.DialogResult = false;
                    return;
                }
                if (phase == 0 && okBtn.IsEnabled)
                {
                    AssertTrue(useBgBox.IsChecked == true, "DownloadScreenshots=true should default _useBackground to checked.");
                    selectBgMethod.Invoke(window, new object[] { expectedBg2 });
                    listBox.SelectedIndex = 1; // Switch to candidate 2 (loads async after 150ms).
                    sawDisabledWhileLoadingSecond = !okBtn.IsEnabled;
                    confirmMethod.Invoke(window, null); // Must NOT confirm while candidate 2 is still loading.
                    AssertTrue(window.Selection == null, "Confirm() allowed selection while candidate 2 was still loading.");
                    phase = 1;
                }
                else if (phase == 1)
                {
                    if (!okBtn.IsEnabled) sawDisabledWhileLoadingSecond = true;
                    if (okBtn.IsEnabled)
                    {
                        // Candidate 2 loaded; switch back to candidate 1 which had bg2 selected.
                        listBox.SelectedIndex = 0;
                        var remembered = (string)typeof(SelectionWindow).GetField("_selectedBackground", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
                        AssertTrue(sawDisabledWhileLoadingSecond, "OK button was not disabled immediately when switching to an unloaded candidate.");
                        AssertTrue(string.Equals(remembered, expectedBg2, StringComparison.Ordinal),
                            "Previously selected background was not remembered per candidate: " + remembered);
                        confirmMethod.Invoke(window, null);
                        timer.Stop();
                    }
                }
            };
            timer.Start();
            bool result = window.ShowDialog() == true;
            AssertTrue(result && window.Selection != null && window.Selection.Game != null, "Window did not produce a confirmed selection.");
            AssertTrue(window.Selection.Game.Name == "测试游戏", "Wrong game confirmed.");
            AssertTrue(string.Equals(window.Selection.BackgroundUrl, expectedBg2, StringComparison.Ordinal),
                "Confirmed background URL mismatch: " + window.Selection.BackgroundUrl);

            // Test B: DownloadScreenshots=false must default checkbox off and emit BackgroundUrl=null.
            var window2 = new SelectionWindow(source, "测试游戏", hits, new FetchOptions { DownloadScreenshots = false },
                CancellationToken.None, "2", null);
            PrepareWindowForRun(window2);
            var okBtn2 = (Button)typeof(SelectionWindow).GetField("_ok", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window2);
            var useBg2 = (CheckBox)typeof(SelectionWindow).GetField("_useBackground", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window2);
            var timer2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            int ticks2 = 0;
            timer2.Tick += delegate
            {
                ticks2++;
                if (okBtn2.IsEnabled)
                {
                    timer2.Stop();
                    AssertTrue(useBg2.IsChecked == false, "DownloadScreenshots=false must default background checkbox to unchecked.");
                    confirmMethod.Invoke(window2, null);
                }
                else if (ticks2 > 200)
                {
                    timer2.Stop();
                    window2.DialogResult = false;
                }
            };
            timer2.Start();
            bool r2 = window2.ShowDialog() == true;
            AssertTrue(r2 && window2.Selection != null && window2.Selection.BackgroundUrl == null,
                "When background download is disabled, confirmed selection must carry BackgroundUrl=null.");

            source.DelayMs = 0;
        }

        private static void PrepareWindowForRun(Window window)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000; // Off-screen position, never overlaps the user's desktop.
            window.Top = -20000;
            if (_hidden) window.Opacity = 0;
            window.ShowInTaskbar = false;
        }

        private static void TestPumping()
        {
            var host = new Window
            {
                Title = "smoke-host",
                Width = 200,
                Height = 120,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Opacity = 0
            };
            host.Content = new TextBlock { Text = "host" };
            var dispatcher = Dispatcher.CurrentDispatcher;
            Exception pumpError = null;
            string pumpResult = null;

            host.Loaded += delegate
            {
                try
                {
                    pumpResult = PumpedRun.Run(dispatcher, delegate
                    {
                        string picked = "none";
                        dispatcher.Invoke(new Action(delegate
                        {
                            var popup = new Window { Title = "popup", Width = 200, Height = 100, Left = -20000, Top = -20000, WindowStyle = WindowStyle.None, ShowInTaskbar = false, Opacity = 0 };
                            popup.Show();
                            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                            timer.Tick += delegate
                            {
                                timer.Stop();
                                popup.Close();
                            };
                            timer.Start();
                            picked = "closed";
                        }));
                        return "pumped:" + picked;
                    });
                }
                catch (Exception ex)
                {
                    pumpError = ex;
                }
                finally
                {
                    host.Close();
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            };

            host.Show();
            Dispatcher.Run();
            if (pumpError != null) throw pumpError;
            AssertTrue(pumpResult == "pumped:closed", "PumpedRun did not pump dispatcher to completion: " + pumpResult);
        }

        private static void RunOnlinePickerTests()
        {
            var failures = new List<string>();
            // Pump messages on a hidden host window while running the live site tests.
            var host = new Window { Title = "online-smoke", Width = 100, Height = 100, Left = -20000, Top = -20000, WindowStyle = WindowStyle.None, Opacity = 0, ShowInTaskbar = false };
            var dispatcher = Dispatcher.CurrentDispatcher;
            host.Loaded += delegate
            {
                Task.Run(delegate
                {
                    foreach (var source in new ISiteSource[] { new HikarinagiSource(), new KungalSource() })
                    {
                        try
                        {
                            var report = RealPickerTest(dispatcher, source, source.Name);
                            Console.WriteLine("real picker [" + source.Name + "]: " + report);
                        }
                        catch (Exception ex)
                        {
                            lock (failures) failures.Add("real picker [" + source.SiteKey + "]: " + ex.Message);
                        }
                    }
                    foreach (var source in new ISiteSource[] { new HikarinagiSource(), new KungalSource() })
                    {
                        try
                        {
                            var report = LinkPreselectTest(dispatcher, source);
                            Console.WriteLine("link preselect [" + source.Name + "]: " + report);
                        }
                        catch (Exception ex)
                        {
                            lock (failures) failures.Add("link preselect [" + source.SiteKey + "]: " + ex.Message);
                        }
                    }
                    dispatcher.BeginInvoke(new Action(delegate
                    {
                        host.Close();
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                    }));
                });
            };
            host.Show();
            Dispatcher.Run();
            if (failures.Count > 0) throw new InvalidOperationException("Online picker tests failed: " + string.Join("; ", failures));
            Console.WriteLine("[PASS] Online picker tests");
        }

        private static string RealPickerTest(Dispatcher dispatcher, ISiteSource sourceArg, string label)
        {
            var options = new FetchOptions();
            var cancel = CancellationToken.None;
            var hits = sourceArg.SearchAsync("千恋＊万花", 5, options, cancel).GetAwaiter().GetResult();
            if (hits == null || hits.Count == 0) throw new InvalidOperationException("no search hits for 千恋＊万花");

            ManualSelection selection = null;
            Exception failure = null;
            var thumbCount = 0;
            dispatcher.Invoke(new Action(delegate
            {
                try
                {
                    var window = new SelectionWindow(sourceArg, "千恋＊万花", hits, options, cancel, hits[0].Id, null);
                    PrepareWindowForRun(window);
                    var ok = (Button)typeof(SelectionWindow).GetField("_ok", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
                    var confirm = typeof(SelectionWindow).GetMethod("Confirm", BindingFlags.NonPublic | BindingFlags.Instance);
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                    var ticks = 0;
                    timer.Tick += delegate
                    {
                        ticks++;
                        if (ok.IsEnabled)
                        {
                            timer.Stop();
                            Capture(window, sourceArg.SiteKey);
                            confirm.Invoke(window, null);
                        }
                        else if (ticks > 150)
                        {
                            timer.Stop();
                            window.DialogResult = false;
                        }
                    };
                    timer.Start();
                    window.ShowDialog();
                    selection = window.Selection;
                    var panel = (WrapPanel)typeof(SelectionWindow).GetField("_backgrounds", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
                    thumbCount = panel.Children.Count;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }));

            if (failure != null) throw failure;
            if (selection == null || selection.Game == null) throw new InvalidOperationException("window cancelled or timed out without confirmation");
            return string.Format("game={0} | background={1} | tags={2} | links={3} | screenshots={4} | thumbs={5}",
                selection.Game.Name,
                selection.BackgroundUrl == null ? "(none)" : selection.BackgroundUrl,
                selection.Game.Tags.Count,
                selection.Game.Links.Count,
                selection.Game.Screenshots.Count,
                thumbCount);
        }

        private static string LinkPreselectTest(Dispatcher dispatcher, ISiteSource source)
        {
            var options = new FetchOptions();
            var cancel = CancellationToken.None;
            var hits = source.SearchAsync("千恋＊万花", 5, options, cancel).GetAwaiter().GetResult();
            if (hits == null || hits.Count == 0) throw new InvalidOperationException("no search hits for link preselect test");

            var id = hits[0].Id;
            var url = source.PageUrl(id);
            var windowShown = false;
            ManualPicker.OnWindowCreated = delegate(SelectionWindow w)
            {
                PrepareWindowForRun(w);
                windowShown = true;
                var confirm = typeof(SelectionWindow).GetMethod("Confirm", BindingFlags.NonPublic | BindingFlags.Instance);
                var okField = typeof(SelectionWindow).GetField("_ok", BindingFlags.NonPublic | BindingFlags.Instance);
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                var ticks = 0;
                timer.Tick += delegate
                {
                    ticks++;
                    var ok = (Button)okField.GetValue(w);
                    if (ok.IsEnabled && ticks >= 6)
                    {
                        timer.Stop();
                        Capture(w, "link-" + source.SiteKey);
                        confirm.Invoke(w, null);
                    }
                    else if (ticks > 150)
                    {
                        timer.Stop();
                        w.DialogResult = false;
                    }
                };
                timer.Start();
            };

            ScrapedGame picked;
            try
            {
                picked = InteractiveResolver.ResolveCore(dispatcher, source, "千恋＊万花", new[] { url }, options, cancel, null);
            }
            finally
            {
                ManualPicker.OnWindowCreated = null;
            }

            if (!windowShown) throw new InvalidOperationException("window did not open even though a link existed");
            if (picked == null) throw new InvalidOperationException("window opened but nothing was confirmed");
            return string.Format("windowShown={0} | linkId={1} | matched={2} | siteUrl={3}",
                windowShown, id, picked.Name, picked.SiteUrl);
        }

        private static void Capture(Window window, string tag)
        {
            if (_hidden) return; // Do not write screenshot files in hidden test runs.
            try
            {
                var width = (int)window.ActualWidth;
                var height = (int)window.ActualHeight;
                if (width <= 0 || height <= 0) return;
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "picker-dark-" + tag + ".png");
                using (var stream = File.Create(path))
                {
                    encoder.Save(stream);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("screenshot warning: " + ex.Message);
            }
        }

        private static void Collect(object node, List<string> texts)
        {
            var element = node as FrameworkElement;
            if (element == null) return;

            var text = element as TextBlock;
            if (text != null && !string.IsNullOrWhiteSpace(text.Text)) texts.Add(text.Text);

            var check = element as CheckBox;
            if (check != null && check.Content is string) texts.Add("[勾选] " + check.Content);

            var button = element as Button;
            if (button != null && button.Content is string) texts.Add("[按钮] " + button.Content);

            var cc = element as ContentControl;
            if (cc != null && cc.Content != null) Collect(cc.Content, texts);

            var panel = element as Panel;
            if (panel != null)
            {
                foreach (UIElement child in panel.Children) Collect(child, texts);
            }

            var border = element as Border;
            if (border != null && border.Child != null) Collect(border.Child, texts);

            var scroll = element as ScrollViewer;
            if (scroll != null && scroll.Content != null) Collect(scroll.Content, texts);

            var list = element as ListBox;
            if (list != null)
            {
                foreach (var entry in list.Items) Collect(entry, texts);
            }

            var listItem = element as ListBoxItem;
            if (listItem != null && listItem.Content != null) Collect(listItem.Content, texts);
        }

        private static byte[] CreateTinyPng()
        {
            using (var ms = new MemoryStream())
            {
                var bmp = new WriteableBitmap(8, 8, 96, 96, PixelFormats.Bgra32, null);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                encoder.Save(ms);
                return ms.ToArray();
            }
        }

        /// <summary>Tiny loopback HTTP server returning valid PNG bytes so offline image loading is tested for real.</summary>
        private sealed class LoopbackImageServer : IDisposable
        {
            private TcpListener _listener;
            private Thread _thread;
            private volatile bool _running;
            public string BaseUrl { get; private set; }

            public void Start()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start(16);
                int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                BaseUrl = "http://127.0.0.1:" + port;
                _running = true;
                _thread = new Thread(ServeLoop) { IsBackground = true };
                _thread.Start();
            }

            private void ServeLoop()
            {
                while (_running)
                {
                    TcpClient client = null;
                    try
                    {
                        client = _listener.AcceptTcpClient();
                        using (client)
                        using (var ns = client.GetStream())
                        {
                            var sb = new StringBuilder();
                            var buf = new byte[1];
                            while (sb.Length < 16384)
                            {
                                int n = ns.Read(buf, 0, 1);
                                if (n <= 0) break;
                                sb.Append((char)buf[0]);
                                if (sb.Length >= 4 && sb[sb.Length - 4] == '\r' && sb[sb.Length - 3] == '\n' &&
                                    sb[sb.Length - 2] == '\r' && sb[sb.Length - 1] == '\n') break;
                            }
                            byte[] body = _pngBytes;
                            string header = "HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
                            byte[] hb = Encoding.ASCII.GetBytes(header);
                            ns.Write(hb, 0, hb.Length);
                            ns.Write(body, 0, body.Length);
                        }
                    }
                    catch
                    {
                        if (!_running) break;
                    }
                }
            }

            public void Dispose()
            {
                _running = false;
                try { _listener.Stop(); } catch { }
            }
        }
    }
}
