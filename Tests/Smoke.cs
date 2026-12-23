using System.Net;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Legado.UI3.Core;

namespace Legado.UI3;

public sealed partial class MainWindow
{
    private async Task RunSelfTestIfRequestedAsync()
    {
        if (!File.Exists(Path.Combine(store.Root, ".smoke-test"))) return;
        var report = new List<string>();
        void Check(bool success, string name)
        {
            if (!success) throw new InvalidOperationException(name);
            report.Add("PASS " + name);
        }
        try
        {
            await initialization;
            Check(true, "WinUI and both WebView2 hosts initialized");
            await TestStarterProfilesAsync(Check);
            foreach (var route in new[] { "search", "explore", "sources", "addons", "settings", "shelf" }) SelectPage(route);
            await Task.Delay(200);
            Check(true, "all navigation pages constructed");
            SelectPage("settings");
            var settingsPage = (FrameworkElement)page.Content;
            await WaitForAsync(() => Task.FromResult(settingsPage.IsLoaded));
            var findSetting = VisualChildren<TextBox>(settingsPage).Single(box => box.PlaceholderText == "搜索设置");
            var sectionList = VisualChildren<ListView>(settingsPage).Single(list =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(list) == "设置分区");
            findSetting.Text = "反馈";
            await WaitForAsync(() => Task.FromResult(sectionList.Items.Cast<ListViewItem>().Count(item => item.Visibility == Visibility.Visible) == 1));
            Check(sectionList.Items.Cast<ListViewItem>().Single(item => item.Visibility == Visibility.Visible).Content is "关于与更新",
                "searching settings for feedback shows the update section");
            findSetting.Text = "";
            await WaitForAsync(() => Task.FromResult(sectionList.Items.Cast<ListViewItem>().All(item => item.Visibility == Visibility.Visible)));
            Check(sectionList.Items.Cast<ListViewItem>().All(item => item.Visibility == Visibility.Visible),
                "clearing settings search restores continuous scrolling through all sections");
            SelectPage("shelf");
            await TestFeedbackReportAsync(Check);
            await TestUpdateDownloadAsync(Check);
            SelectPage("addons");
            await OpenAddonAsync(new JsonObject
            {
                ["name"] = "扩展验证", ["type"] = "html",
                ["html"] = "<script>parent.postMessage({moread:'toast',text:'扩展桥接通过'}, '*');</script>"
            });
            await WaitForAsync(() => Task.FromResult(notice.Message == "扩展桥接通过"));
            Check(true, "legacy HTML extension runs in its isolated panel");
            SelectPage("shelf");
            if (Environment.GetEnvironmentVariable("LEGADO_UI3_CHECK_GITHUB") == "1")
            {
                using var network = new Network();
                const string file = "RoutineMiku/MoRead-Windows";
                const string revision = "ade98202cf77ed05b43788789fa21c2d057d6c13";
                const string fixture = "test/ud-test/data.json";
                var fromFilePage = await network.DownloadSourceAsync($"https://github.com/{file}/blob/{revision}/{fixture}", CancellationToken.None);
                var fromRaw = await network.DownloadSourceAsync($"https://raw.githubusercontent.com/{file}/{revision}/{fixture}", CancellationToken.None);
                var candidates = SourceImport.Preview(fromFilePage, []);
                Check(fromFilePage == fromRaw && candidates.Count == 1 && candidates[0].Valid &&
                      candidates[0].Url == "https://novel.example.com", "actual GitHub file page and Raw both produce a valid source preview");
            }

            var raw = """{"bookSourceName":"样例 A","bookSourceUrl":"https://example.org/","enabled":false,"searchUrl":"/search?q={{key}}"}""";
            var variant = raw.Replace("样例 A", "样例 B", StringComparison.Ordinal);
            var rows = SourceImport.Preview("[" + raw + "," + variant + "," + raw + ",42]", store.Sources.Objects());
            Check(rows.Count == 4 && rows[0].Selected && rows[1].Selected && !rows[2].Selected && !rows[3].Valid, "preview, invalid and duplicate classification");
            Check(await store.ApplySourcesAsync(rows, false) == (2, 0), "two rules on one site imported");
            var updated = SourceImport.Preview(raw.Replace("false", "true"), store.Sources.Objects());
            updated[0].Selected = true;
            var sourceId = store.Sources[0].S("id");
            Check(await store.ApplySourcesAsync(updated, true) == (0, 1) && store.Sources[0].S("id") == sourceId && !store.Sources[0].B("enabled"), "update retains ID and enabled state");

            SelectPage("sources");
            ToggleSourceSelection();
            Check(sourceList!.SelectedItems.Count == 0, "entering bulk mode does not select the source displayed in details");
            sourceList!.SelectAll();
            Check(sourceList.SelectedItems.Count == 2, "native multi-selection selects filtered sources");
            sourceQuery = "样例 A";
            RefreshSources();
            Check(sourceList.SelectedItems.Count == 0 && sourceList.Items.Count == 1, "filter clears hidden selections");
            sourceQuery = "";
            TestSearchBookIdentity(Check);
            var readFixture = Path.Combine(store.Root, "长篇示例.txt");
            var body = string.Join("\n", Enumerable.Range(1, 110).Select(i => string.Concat(Enumerable.Repeat(
                $"{i:000} 页上的文字需要留在原来的顺序。Legado·UI3正在测试一段比较长的正文，让读者可以翻页和继续看下一章。", i == 45 ? 10 : 1))));
            await File.WriteAllTextAsync(readFixture, "第一章 山路\n" + body + "\n第二章 灯火\n" + body);
            var localBook = await local.ImportAsync(readFixture);
            Check(localBook.I("total") == 2, "TXT imported and split into chapters");
            if (Environment.GetEnvironmentVariable("LEGADO_UI3_EPUB_FIXTURE") is { Length: > 0 } epub)
            {
                var ebook = await local.ImportAsync(epub);
                Check(ebook.I("total") > 0, "upstream EPUB parsed with the native ZIP / WebView2 parser");
            }
            await TestBookshelfLayoutAsync(localBook, Check);
            await TestBookshelfReturnAsync(localBook, Check);

            var readingWindowSize = AppWindow.Size;
            var readingWindowPosition = AppWindow.Position;
            await OpenReaderAsync(localBook);
            await Task.Delay(250);
            Check(readingToken.Length > 0 && (await readerWeb!.ExecuteScriptAsync("document.querySelectorAll('.chapter p').length")).Trim() == "110", "native reader opens TXT in scroll mode");
            Check(AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { HasTitleBar: false, HasBorder: true } &&
                root.RowDefinitions[0].Height.Value == 0 && AppWindow.Size.Equals(readingWindowSize) &&
                AppWindow.Position.Equals(readingWindowPosition), "entering the reader hides the Windows title bar without changing the window bounds");
            SetReaderBars(false);
            ShowNotice("验证通知栏布局");
            root.UpdateLayout();
            Check(root.RowDefinitions[1].ActualHeight > 0, "an open notification still has room to display");
            notice.IsOpen = false;
            root.UpdateLayout();
            var readerTopEdge = readerWeb!.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point()).Y;
            Check(root.RowDefinitions[1].ActualHeight == 0 && readerTopEdge == 0,
                $"closed notification leaves the reading surface at the top edge (row {root.RowDefinitions[1].ActualHeight}, reader {readerTopEdge})");
            SetReaderBars(true);
            Check(await readerWeb!.ExecuteScriptAsync("""
                (() => {
                    const view = document.getElementById('viewport');
                    const style = getComputedStyle(view);
                    return view.scrollHeight > view.clientHeight && style.overflowY === 'auto' &&
                        style.scrollbarWidth === 'none' && view.offsetWidth === view.clientWidth;
                })()
                """) == "true", "scroll mode hides the scrollbar without disabling scrolling");
            SetFullScreen(true);
            Check(AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen, "fullscreen remains available by request");
            SetFullScreen(false);
            Check(AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { HasTitleBar: false },
                "returning to windowed reading keeps the title bar hidden");
            var initialFont = store.Settings.S("fontFamily", "serif");
            store.Settings["fontFamily"] = "jetbrains";
            await RefreshReaderAppearanceAsync(false);
            await WaitForAsync(async () => await readerWeb!.ExecuteScriptAsync("""
                getComputedStyle(document.querySelector('#book')).fontFamily.includes('JetBrains Mono') &&
                [...document.fonts].some(face => face.family.includes('JetBrains Mono') && face.status === 'loaded')
                """) == "true");
            Check(true, "reader loads the bundled JetBrains Mono font without a system installation");
            store.Settings["fontFamily"] = initialFont;
            await RefreshReaderAppearanceAsync(false);
            await readerWeb!.ExecuteScriptAsync("reader.highlight(0,60)");
            await Task.Delay(360);
            Check(readingPercent > .3 && readingPercent < .8, "scroll position tracked");
            var readingGeometry = await ReaderGeometryAsync();
            SetReaderBars(false);
            root.UpdateLayout();
            Check(await ReaderGeometryAsync() == readingGeometry, "hiding floating tools leaves the reading viewport in place");
            SetReaderBars(true);
            root.UpdateLayout();
            Check(await ReaderGeometryAsync() == readingGeometry, "showing floating tools preserves the reading position");
            var readingViewport = readerWeb.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
            var readingVersion = readingToken;
            ToggleDirectory();
            await Task.Delay(280);
            Check(readerSplit!.IsPaneOpen && await ReaderGeometryAsync() == readingGeometry,
                "opening the chapter drawer preserves viewport dimensions and scroll offset");
            ToggleReaderSettings();
            await Task.Delay(280);
            Check(readerSplit.IsPaneOpen && ReferenceEquals(readerSplit.Pane, readerSettingsPane) &&
                await ReaderGeometryAsync() == readingGeometry &&
                readerWeb.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point()).Equals(readingViewport),
                "switching to the typography and narration drawer leaves the text in place");
            HandleReaderEscape();
            await Task.Delay(280);
            Check(!readerSplit.IsPaneOpen && await ReaderGeometryAsync() == readingGeometry && readingToken == readingVersion,
                "closing a reader drawer preserves the original reading session and position");
            await AddBookmarkAsync();
            var saved = readingPercent;
            await CloseReaderAsync();
            Check(AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { HasTitleBar: true } &&
                root.RowDefinitions[0].Height.Value == 39, "leaving the reader restores the Windows title bar");
            await OpenReaderAsync(localBook);
            await Task.Delay(320);
            Check(Math.Abs(saved - readingPercent) < .08, "scroll position restored");
            await TestReaderResumeAsync(localBook, Check);
            await TestDirectoryReviewAsync(localBook, Check);
            await readerWeb.ExecuteScriptAsync("const v=document.getElementById('viewport'); v.scrollTop=v.scrollHeight;");
            await WaitForAsync(async () => await readerWeb.ExecuteScriptAsync("!!document.querySelector('.chapter[data-ci=\"1\"]')") == "true");
            Check(true, "scroll mode appends next chapter");

            store.Settings["pageMode"] = "paged";
            await ReadChapterAsync(0);
            await Task.Delay(230);
            var firstPage = readerPosition?.Text;
            await StepReaderAsync(1);
            await Task.Delay(150);
            Check(firstPage is not null && firstPage.Contains("页") && readerPosition?.Text != firstPage, "paged reader advances through real pages");
            var preservedPage = readerPosition?.Text;
            var savedAppTheme = store.Settings.S("appTheme", "system");
            store.Settings["appTheme"] = "dark";
            ApplyAppTheme();
            await WaitForAsync(async () => await readerWeb.ExecuteScriptAsync("document.documentElement.style.getPropertyValue('--paper')") == "\"#202020\"");
            Check(readerPosition?.Text == preservedPage, "night colors follow the app without moving the current page");
            store.Settings["theme"] = "sepia";
            await RefreshReaderThemeAsync();
            store.Settings["appTheme"] = "light";
            ApplyAppTheme();
            await Task.Delay(100);
            Check(await readerWeb.ExecuteScriptAsync("document.documentElement.style.getPropertyValue('--paper')") == "\"#f5efdf\"", "manual reading color remains independent of app theme");
            store.Settings["theme"] = "auto";
            await RefreshReaderThemeAsync();
            Check(await readerWeb.ExecuteScriptAsync("document.documentElement.style.getPropertyValue('--paper')") == "\"#fafafa\"", "automatic reading color returns to paper in light mode");
            store.Settings["appTheme"] = savedAppTheme;
            ApplyAppTheme();
            await CloseReaderAsync();

            var server = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            server.Start();
            using var cancelServer = new CancellationTokenSource();
            var baseUrl = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port;
            var webVisits = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
            var serverTask = ServeSmokePagesAsync(server, cancelServer.Token, webVisits);
            try
            {
                await TestNetworkVoicesAsync(baseUrl, Check);
                await TestNarrationControlsAsync(localBook, baseUrl, Check);
                var source = SourceImport.Normalize(new JsonObject
                {
                    ["name"] = "测试在线源", ["url"] = baseUrl, ["searchUrl"] = "/search?q={{key}}",
                    ["ruleSearch"] = new JsonObject { ["bookList"] = ".result", ["name"] = "a@text", ["bookUrl"] = "a@href" },
                    ["ruleToc"] = new JsonObject { ["chapterList"] = "#list a", ["chapterName"] = "@text", ["chapterUrl"] = "@href" },
                    ["ruleContent"] = new JsonObject { ["content"] = "article" },
                });
                store.Sources.Add(source);
                await TestExploreAsync(source, Check);
                var result = await engine.RunAsync("search", new() { ["source"] = source.DeepClone(), ["key"] = "纸上旅程" });
                Check(result.Objects().Any(h => h.S("name") == "纸上旅程"), "source engine searches through native network bridge");
                var scripted = source.Copy();
                scripted["searchUrl"] = "@js: java.ajax(baseUrl + '/script-url')";
                var scriptResult = await engine.RunAsync("search", new() { ["source"] = scripted, ["key"] = "纸上旅程" });
                Check(scriptResult.Objects().Any(), "book source JavaScript keeps its synchronous HTTP helpers");
                await DetectOneAsync(source, "纸上旅程", deep: false);
                Check(source.S("quality") == "ok", "detection writes a usable source result");
                await TestSourceDiagnosticsAsync(source, Check);
                var book = await BuildOnlineBookAsync(result.Objects().First());
                Check(book.I("total") >= 3, "source engine obtains the online table of contents");
                await TestSearchDetailsAsync(result.Objects().First(), Check);
                await TestShelfUpdatesAsync(book, Check);
                var beforePreview = book.Copy();
                var alternateHit = result.Objects().First();
                var trial = await PreviewSourceAsync(book, alternateHit, "第2章 夜里的灯火");
                Check(trial.Index == 1 && trial.Excerpt.Contains("样例章节正文") && JsonNode.DeepEquals(book, beforePreview) &&
                    store.Progress[book.S("id")] is null, "source trial reads the matching chapter without applying the switch");
                var chapterMissing = false;
                try { await PreviewSourceAsync(book, alternateHit, "第128章 归途"); }
                catch (IOException missing) { chapterMissing = missing.Message.Contains("找不到对应章节", StringComparison.Ordinal); }
                Check(chapterMissing && JsonNode.DeepEquals(book, beforePreview), "source trial reports missing chapters instead of guessing by progress");
                await TestSourceSwitchDialogAsync(book, source, Check);
                store.Books.Add(book);
                await OpenReaderAsync(book, 0);
                await Task.Delay(150);
                var displayed = System.Text.Json.JsonSerializer.Deserialize<string>(await readerWeb.ExecuteScriptAsync("document.querySelector('#book').innerText"));
                Check(readingToken.Length > 0 && displayed?.Contains("样例章节正文") == true, "online chapter rendered");
                await CloseReaderAsync();
                var caches = Directory.GetFiles(Path.Combine(store.Root, "cache")).Length;
                await store.DeleteSourcesAsync([source.S("id"), sourceId]);
                Check(store.Sources.Count == 1 && store.Books.Contains(book) && store.Progress[book.S("id")] is not null && Directory.GetFiles(Path.Combine(store.Root, "cache")).Length == caches, "bulk delete preserves books, progress and chapter cache");
                await OpenReaderAsync(book, 0);
                Check(readingToken.Length > 0, "cached online chapter reads after deleting its source");
                await CloseReaderAsync();
                SelectPage("search");
                var visible = await OpenWebPageAsync(new Uri(baseUrl + "/book"));
                await WaitForAsync(async () => await visible.ExecuteScriptAsync("!!document.getElementById('list')") == "true");
                var inspected = await engine.RunAsync("inspectWeb", new()
                {
                    ["html"] = System.Text.Json.JsonSerializer.Deserialize<string>(await visible.ExecuteScriptAsync("document.documentElement.outerHTML")),
                    ["url"] = baseUrl + "/book"
                });
                Check(inspected?["toc"]?["chapters"] is JsonArray { Count: >= 3 }, "normal web navigation and page capture can identify a book");
                await TestWebPaginationAsync(baseUrl, Check);
                await TestBrowserOnlyBookAsync(baseUrl, Check);
                var webUrl = new Uri(baseUrl + "/web-chapter/68");
                await visible.ExecuteScriptAsync("document.cookie='web_fixture=1; Path=/'");
                visible.CoreWebView2.Navigate(webUrl.AbsoluteUri);
                await WaitForAsync(async () => await visible.ExecuteScriptAsync("document.body?.innerText.includes('网页正常加载的章节正文')") == "true");
                var captured = (await engine.RunAsync("inspectWeb", new()
                {
                    ["html"] = System.Text.Json.JsonSerializer.Deserialize<string>(await visible.ExecuteScriptAsync("document.documentElement.outerHTML")),
                    ["url"] = webUrl.AbsoluteUri
                }))!.AsObject();
                var webBook = await BuildOnlineBookAsync(new() { ["kind"] = "web", ["name"] = "动态章节测试", ["bookUrl"] = webUrl.AbsoluteUri }, captured);
                store.Books.Add(webBook);
                var previousMode = store.Settings.S("pageMode");
                var previousAutoAppend = store.Settings.B("autoCacheNext", true);
                store.Settings["pageMode"] = "scroll";
                store.Settings["autoCacheNext"] = false;
                await store.SaveAsync();
                SelectPage("shelf");
                await OpenReaderAsync(webBook);
                async Task CheckDynamicChapterAsync(int number)
                {
                    var text = await readerWeb!.ExecuteScriptAsync("document.querySelector('#book').innerText");
                    Check(ReferenceEquals(readerBook, webBook) && readingToken.Length > 0 &&
                        text.Contains($"第{number}章 动态章节测试") && text.Contains("网页正常加载的章节正文") &&
                        !text.Contains("需要订阅") && !text.Contains("不可见测试正文") && !text.Contains("字体大小面板"), $"dynamic chapter {number} renders only visible story text in the native reader");
                }
                await CheckDynamicChapterAsync(68);
                Check(readerPrevious!.IsEnabled && readerNext!.IsEnabled, "dynamic chapter discovers both adjacent chapters without an imported directory");
                var firstVisits = webVisits.GetValueOrDefault(68);
                await StepReaderAsync(-1);
                await CheckDynamicChapterAsync(67);
                await StepReaderAsync(1);
                await CheckDynamicChapterAsync(68);
                Check(firstVisits > 0 && webVisits.GetValueOrDefault(68) == firstVisits,
                    "revisiting an already rendered chapter uses the open book's memory cache");

                var cacheIdentity = webBook.S("id") + "\n" + webBook.S("sourceId") + "\n" + webUrl.AbsoluteUri;
                var cacheKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(cacheIdentity)));
                var cachePath = Path.Combine(store.Root, "cache", cacheKey + ".json");
                Check(!File.Exists(cachePath), "web access prompts are not cached as chapter content");
                await File.WriteAllTextAsync(cachePath, """["此章为VIP章节，需要订阅后才能继续阅读"]""");
                webBook["chapters"]!.AsArray().Objects().Single(ch => ch.S("url") == webUrl.AbsoluteUri).Remove("browserRendered");
                await CloseReaderAsync();
                await OpenReaderAsync(webBook);
                await CheckDynamicChapterAsync(68);
                Check(webVisits.GetValueOrDefault(68) > firstVisits, "reopening a book starts a fresh webpage reading session");
                var voices = HttpVoice.Parse(baseUrl + "/dynamic-tts.wav?text={{speakText}}").Voices;
                await voiceLibrary.SaveAsync(voices);
                var tts = store.Settings["tts"]!.AsObject();
                tts["voiceURI"] = voices.Single().Id;
                var dynamicIndex = readingIndex;
                try
                {
                    await ReadChapterAsync(dynamicIndex, 1);
                    await ToggleSpeechAsync();
                    var firstSpeech = speech;
                    await WaitForAsync(() => Task.FromResult(speech?.Player.PlaybackSession.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing));
                    Check(true, "native narration plays the already rendered dynamic chapter");
                    await WaitForAsync(async () => readingIndex == dynamicIndex + 1 && speech is not null &&
                        ReferenceEquals(speech, firstSpeech) && await readerWeb!.ExecuteScriptAsync("""
                            document.querySelector('.speaking')?.closest('.chapter').querySelector('h1').textContent.startsWith('第69章')
                            """) == "true");
                    Check(true, "finishing narration continues speaking the next dynamic chapter automatically");
                }
                finally { StopSpeech(); tts["voiceURI"] = ""; }

                await CloseReaderAsync();
                await OpenReaderAsync(webBook, dynamicIndex);
                var nextVisits = webVisits.GetValueOrDefault(69);
                store.Settings["autoCacheNext"] = true;
                await readerWeb!.ExecuteScriptAsync("""
                    requestAnimationFrame(() => {
                        const viewport = document.getElementById('viewport');
                        viewport.scrollTop = Math.max(0, viewport.scrollHeight - viewport.clientHeight * 2.85);
                        window.testEarlyPrefetch = viewport.scrollTop + viewport.clientHeight * 2.25 < viewport.scrollHeight;
                        window.testViewportWidth = viewport.clientWidth;
                        window.testDynamicOffset = document.querySelector('.chapter h1').getBoundingClientRect().top;
                        reader.report();
                    });
                    void 0;
                    """);
                ToggleDirectory();
                await WaitForAsync(async () => await readerWeb.ExecuteScriptAsync("""
                    [...document.querySelectorAll('.chapter h1')].map(h => h.textContent).join('|').includes('第68章 动态章节测试|第69章 动态章节测试')
                    """) == "true");
                Check(await readerWeb.ExecuteScriptAsync("""
                    window.testEarlyPrefetch && document.getElementById('viewport').clientWidth === window.testViewportWidth &&
                    Math.abs(document.querySelector('.chapter h1').getBoundingClientRect().top - window.testDynamicOffset) <= 2
                    """) == "true" && webVisits.GetValueOrDefault(69) == nextVisits + 1 && readerSplit!.IsPaneOpen,
                    "a slow webpage chapter appends under the open drawer without shifting the visible text");
                HandleReaderEscape();
                store.Settings["autoCacheNext"] = false;
                await readerWeb.ExecuteScriptAsync("""
                    (async () => {
                        const frame = () => new Promise(resolve => requestAnimationFrame(resolve));
                        const viewport = document.getElementById('viewport');
                        const sections = () => [...document.querySelectorAll('.chapter')];
                        await frame(); await frame();
                        const sample = reader.chapterText(Number(sections()[0].dataset.ci));
                        const first = Number(sections()[0].dataset.ci);
                        for (let ci = first + 2; ci <= first + 3; ci++) reader.append({ci, title:'测试续章', paras:sample});
                        const active = sections()[3];
                        viewport.scrollTop = active.offsetTop + 120;
                        await frame(); await frame();
                        const anchor = active.querySelector('p');
                        const before = anchor.getBoundingClientRect().top;
                        reader.append({ci:first + 4, title:'触发旧章回收', paras:sample});
                        await frame(); await frame();
                        const trim = anchor.getBoundingClientRect().top - before;
                        const next = sections()[3];
                        viewport.scrollTop = next.offsetTop - 120;
                        await frame(); await frame();
                        const nearNext = next.getBoundingClientRect().top;
                        viewport.style.height = (viewport.clientHeight - 24) + 'px';
                        await frame(); await frame();
                        const resize = next.getBoundingClientRect().top - nearNext;
                        viewport.style.height = '';
                        await frame(); await frame();
                        window.testScrollShift = {trim, resize, removedOldChapter: Number(sections()[0].dataset.ci) === first + 1};
                    })()
                    """);
                await WaitForAsync(async () => await readerWeb.ExecuteScriptAsync("!!window.testScrollShift") == "true");
                var scrolling = JsonNode.Parse(await readerWeb.ExecuteScriptAsync("window.testScrollShift"));
                Check(scrolling.B("removedOldChapter") && Math.Abs(scrolling.D("trim")) <= 2 && Math.Abs(scrolling.D("resize")) <= 2,
                    $"continuous reading preserves the visible text when trimming old chapters and resizing near a boundary (trim={scrolling.D("trim")}, resize={scrolling.D("resize")})");
                await ReadChapterAsync(dynamicIndex + 1);
                await CheckDynamicChapterAsync(69);
                Check(webVisits.GetValueOrDefault(69) == nextVisits + 1, "manual chapter navigation reuses the prefetched text");
                await CloseReaderAsync();
                await OpenReaderAsync(webBook, dynamicIndex);
                nextVisits = webVisits.GetValueOrDefault(69);
                store.Settings["autoCacheNext"] = true;
                var background = AppendChapterAsync(dynamicIndex + 1);
                await WaitForAsync(() => Task.FromResult(webVisits.GetValueOrDefault(69) > nextVisits));
                Check(appending, "slow next chapter is still preloading when the reader can request it manually");
                store.Settings["autoCacheNext"] = false;
                await ReadChapterAsync(dynamicIndex + 1);
                await background;
                await CheckDynamicChapterAsync(69);
                Check(webVisits.GetValueOrDefault(69) == nextVisits + 1, "manual chapter navigation joins the in-flight preload without another request");
                await StepReaderAsync(1);
                var error = (StackPanel)readerError!;
                Check(error.Visibility == Microsoft.UI.Xaml.Visibility.Visible && readingToken == "" &&
                    error.Children.OfType<TextBlock>().Any(text => text.Text == "网页需要登录、订阅或验证") &&
                    error.Children.OfType<ScrollViewer>().Any(scroll => scroll.Content is StackPanel actions &&
                        actions.Children.OfType<Button>().Any(button => button.Content is "打开原网页")),
                    "protected dynamic chapter keeps the website access prompt and offers the original page");
                await CloseReaderAsync();
                store.Books.Remove(webBook);
                store.Settings["pageMode"] = previousMode;
                store.Settings["autoCacheNext"] = previousAutoAppend;
                Navigate("search");
            }
            finally { cancelServer.Cancel(); server.Stop(); await serverTask; }

            var zip = Path.Combine(store.Root, "backup-test.zip");
            var backupVoice = HttpVoice.Parse("""
                {"name":"备份测试音色","url":"https://voice.example.test/speech","method":"POST","body":{"text":"{{speakText}}"},
                 "headers":{"Authorization":"Bearer synthetic-backup-credential"},"contentType":"audio/mpeg"}
                """).Voices.Single();
            await voiceLibrary.MergeAsync([backupVoice]);
            store.Settings["tts"]!["voiceURI"] = backupVoice.Id;
            await Backup.ExportAsync(store, zip, true);
            var preview = await Backup.ReadAsync(zip);
            var restored = new AppStore(Path.Combine(store.Root, "recovered"));
            await Backup.ApplyAsync(restored, preview, true);
            Check(restored.Books.Count == store.Books.Count && File.Exists(restored.DataPath(localBook.S("localFile"))) &&
                  restored.State["bookmarks"]!.AsArray().Count == 1 && restored.State["stats"] is null, "full ZIP round trip keeps books, files and bookmarks");
            var persisted = new AppStore(restored.Root);
            var restoredVoice = persisted.Voices.Load().Single(voice => voice.Id == backupVoice.Id);
            Check(persisted.Settings["tts"].S("voiceURI") == backupVoice.Id &&
                restoredVoice.Headers["Authorization"] == backupVoice.Headers["Authorization"] && JsonNode.DeepEquals(restoredVoice.Body, backupVoice.Body),
                "local ZIP restores network voice settings, request credentials and active selection");
            var existingVoice = backupVoice with { Name = "本机音色" };
            await restored.Voices.MergeAsync([existingVoice]);
            restored.Settings["tts"]!["voiceURI"] = existingVoice.Id;
            await Backup.ApplyAsync(restored, preview, false);
            Check(restored.Voices.Load().Any(voice => voice.Id == existingVoice.Id) && restored.Settings["tts"].S("voiceURI") == backupVoice.Id,
                "merging a backup preserves other local voices and restores the saved selection");
            var broken = new AppStore(Path.Combine(store.Root, "restore-write-failure"));
            await broken.Voices.MergeAsync([existingVoice]);
            Directory.CreateDirectory(Path.Combine(broken.Root, "data.json.tmp"));
            var restoreFailed = false;
            try { await Backup.ApplyAsync(broken, new BackupPreview(AppStore.Defaults(), []) { Voices = [backupVoice] }, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { restoreFailed = true; }
            Check(restoreFailed && broken.Voices.Load().Single().Id == existingVoice.Id, "a failed data save restores the previous voice library");
            var old = Backup.ParseJson("""{"app":"moread","data":{"stats":{"yesterday":{"sec":12}},"history":[{"ci":1}],"books":[],"progress":{"book":{"ci":2}}}}""");
            Check(old.State["stats"] is null && !old.State.ContainsKey("history") && old.State["progress"]?["book"].I("ci") == 2,
                "legacy reading history and stats are discarded while progress is preserved");
            var legacyZip = Path.Combine(store.Root, "legacy.zip");
            using (var oldZip = System.IO.Compression.ZipFile.Open(legacyZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                var legacy = AppStore.Defaults();
                var entry = localBook.Copy();
                entry["localFile"] = entry.S("localFile").Replace('/', '\\');
                legacy["books"]!.AsArray().Add(entry);
                legacy["stats"] = new JsonObject { ["data"] = 1 };
                var mapping = new JsonObject { [entry.S("id")] = new JsonObject { ["path"] = "files/book.txt", ["localFile"] = entry.S("localFile") } };
                using (var writer = new StreamWriter(oldZip.CreateEntry("moread.json").Open()))
                    writer.Write(new JsonObject { ["app"] = "moread", ["schema"] = 2, ["data"] = legacy, ["fileMap"] = mapping }.ToJsonString());
                using var input = File.OpenRead(readFixture);
                using var output = oldZip.CreateEntry("files/book.txt").Open();
                input.CopyTo(output);
            }
            var oldStore = new AppStore(Path.Combine(store.Root, "old-backup-recovered"));
            await Backup.ApplyAsync(oldStore, await Backup.ReadAsync(legacyZip), false);
            Check(oldStore.Books.Count == 1 && File.Exists(oldStore.BookPath(oldStore.Books[0].S("localFile"))) && oldStore.State["stats"] is null, "old Electron fileMap restores local books without statistics");
            restored.Settings["tts"]!["voiceURI"] = existingVoice.Id;
            restored.Settings["webdav"]!["includeVoices"] = true;
            await Backup.ApplyAsync(restored, old, true);
            Check(restored.Settings["tts"].S("voiceURI") == existingVoice.Id && restored.Voices.Load().Any(voice => voice.Id == existingVoice.Id) &&
                restored.Settings["webdav"].B("includeVoices"), "a backup without voices preserves the local library, selection and cloud preference");

            if (Environment.GetEnvironmentVariable("LEGADO_UI3_MOCK_DAV") is { Length: > 0 } davUrl)
            {
                var cloud = new JsonObject { ["url"] = davUrl, ["user"] = "tester@example.com", ["pass"] = "app-pass-123", ["dir"] = "smoke" };
                using var dav = new WebDav(cloud);
                await dav.TestAsync();
                await dav.UploadAsync("smoke.zip", zip);
                var entries = await dav.ListAsync();
                var downloaded = Path.Combine(store.Root, "download-test.zip");
                await dav.DownloadAsync("smoke.zip", downloaded);
                await dav.UploadSourcesAsync(store.Sources.Objects());
                var downloadedSources = await dav.DownloadSourcesAsync();
                await dav.DeleteAsync("smoke.zip");
                Check(entries.Any(e => e.Name == "smoke.zip") && (await Backup.ReadAsync(downloaded)).State["books"]!.AsArray().Count == store.Books.Count &&
                    SourceImport.Preview(downloadedSources, []).Count == 1, "WebDAV mock supports upload, list, restore and source sync");
                var originalCloud = store.Settings["webdav"]!.DeepClone();
                store.Settings["webdav"] = cloud;
                try
                {
                    async Task<BackupPreview> ReadUploadedBackupAsync()
                    {
                        var latest = (await dav.ListAsync()).Where(entry => entry.Name.StartsWith("legado-ui3-", StringComparison.Ordinal))
                            .OrderByDescending(entry => entry.Name, StringComparer.Ordinal).First();
                        await dav.DownloadAsync(latest.Name, downloaded);
                        var uploaded = await Backup.ReadAsync(downloaded);
                        await dav.DeleteAsync(latest.Name);
                        return uploaded;
                    }
                    await CloudBackupAsync(false);
                    var without = await ReadUploadedBackupAsync();
                    using (var archive = ZipFile.OpenRead(downloaded))
                    using (var manifest = new StreamReader(archive.GetEntry("legado-ui3.json")!.Open()))
                    {
                        var manifestText = await manifest.ReadToEndAsync();
                        Check(without.Voices is null && !manifestText.Contains("synthetic-backup-credential") && !manifestText.Contains(backupVoice.Id),
                            "WebDAV excludes both the voice profile and active selection by default");
                    }
                    cloud["includeVoices"] = true;
                    await CloudBackupAsync(false);
                    var with = await ReadUploadedBackupAsync();
                    Check(with.Voices?.Any(voice => voice.Id == backupVoice.Id) == true && with.State["settings"]?["tts"].S("voiceURI") == backupVoice.Id,
                        "WebDAV includes the network voice and current selection when enabled");
                }
                finally { store.Settings["webdav"] = originalCloud; }
            }

            var large = Enumerable.Range(0, 3200).Select(i => new JsonObject
            {
                ["bookSourceName"] = "书源 " + i, ["bookSourceUrl"] = $"https://example.org/{i}", ["searchUrl"] = "/search?q={{key}}",
                ["quality"] = i == 0 ? "dead" : "", ["enabled"] = i != 1
            });
            var batch = SourceImport.Preview(J.Array(large).ToJsonString(), store.Sources.Objects());
            SourceImport.Apply(batch, store.Sources, false);
            var numeric = SearchSources();
            store.Settings["searchLimit"] = 0;
            store.Settings["switchLimit"] = "0";
            var unlimited = SearchSources();
            var eligible = store.Sources.Objects().Count(s => s.B("enabled", true) && s.S("searchUrl") != "");
            Check(numeric.Length == 40 && unlimited.Length == eligible && eligible > 3000 &&
                  unlimited.Any(s => s.S("quality") == "dead") && unlimited.All(s => s.B("enabled", true)), "all-source search removes the cap but respects disabled sources");
            Check(SearchSources(new JsonObject()).Length == eligible, "all-source source switching also removes the cap");
            SelectPage("settings");
            await WaitForAsync(() => Task.FromResult(VisualChildren<ComboBox>((Microsoft.UI.Xaml.DependencyObject)page.Content)
                .Count(c => c.SelectedItem is string name && name == "全部") == 2));
            var settingsScroll = VisualChildren<ScrollViewer>((Microsoft.UI.Xaml.DependencyObject)page.Content).Single(scroll =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(scroll) == "设置内容");
            Check(settingsScroll.ExtentHeight > settingsScroll.ViewportHeight &&
                VisualChildren<Microsoft.UI.Xaml.Controls.TextBlock>(settingsScroll).Any(t => t.Text == "云端同步"),
                "settings are expanded together in one scrollable page");
            SelectPage("sources");
            ToggleSourceSelection();
            sourceList!.SelectAll();
            Check(sourceList.SelectedItems.Count == 3201, "virtualized native list supports 3,201 selected rows");
            var originalSize = AppWindow.Size;
            AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 630));
            store.Settings["appTheme"] = "dark";
            ApplyAppTheme();
            await Task.Delay(350);
            Check(root.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Dark && navigation.DisplayMode != NavigationViewDisplayMode.Expanded &&
                sourceList.ActualWidth > 280, "native layout adapts to a narrow window and dark theme");
            Check(navigation.OpenPaneLength == 136 && navigation.CompactPaneLength == 54, "navigation uses the slim book-dashboard rail");
            Check(!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported() ||
                new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast ||
                AppWindow.TitleBar.ButtonForegroundColor == Microsoft.UI.Colors.White, "dark theme keeps caption buttons readable");
            store.Settings["appTheme"] = "system";
            ApplyAppTheme();
            AppWindow.Resize(originalSize);
            await store.SaveAsync();
            await File.WriteAllLinesAsync(Path.Combine(store.Root, "smoke-result.txt"), report);
            if (Environment.GetEnvironmentVariable("LEGADO_UI3_KEEP_TEST_UI") == "1")
            {
                ToggleSourceSelection();
                SelectPage("shelf");
                return;
            }
            Close();
        }
        catch (Exception e)
        {
            report.Add("FAIL " + e);
            await File.WriteAllLinesAsync(Path.Combine(store.Root, "smoke-result.txt"), report);
            Close();
        }
    }

    private async Task TestWebPaginationAsync(string baseUrl, Action<bool, string> check)
    {
        var catalog = new Uri(baseUrl + "/paged-book/catalog?page=1");
        var view = await OpenWebPageAsync(catalog);
        await WaitForAsync(async () => await view.ExecuteScriptAsync("!!document.querySelector('#paged-directory')") == "true");
        var visible = await engine.RunAsync("inspectWeb", new()
        {
            ["url"] = catalog.AbsoluteUri,
            ["html"] = System.Text.Json.JsonSerializer.Deserialize<string>(await view.ExecuteScriptAsync("document.documentElement.outerHTML"))
        });
        var hit = new JsonObject { ["kind"] = "web", ["name"] = "远岸来信", ["bookUrl"] = catalog.AbsoluteUri };
        var inspected = await BuildOnlineBookAsync(hit, (JsonObject)visible!);
        var direct = await BuildOnlineBookAsync(hit);
        var chapter = new JsonObject { ["url"] = baseUrl + "/paged-book/chapters/1.html", ["title"] = "第1章 河岸" };
        var oldCache = inspected.S("id") + "\n" + inspected.S("sourceId") + "\n" + chapter.S("url");
        var oldKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(oldCache)));
        await File.WriteAllTextAsync(Path.Combine(store.Root, "cache", oldKey + ".json"), """["字号：特大","旧缓存含网页控件"]""");
        var text = (await LoadOnlineChapterAsync(inspected, chapter)).Select(p => p?.GetValue<string>()).ToArray();
        string[] Expected() => Enumerable.Range(1, 10).Select(i => "第" + i + "章 河岸").ToArray();
        check(inspected["chapters"].Objects().Select(row => row.S("title")).SequenceEqual(Expected()) &&
            direct["chapters"].Objects().Select(row => row.S("title")).SequenceEqual(Expected()),
            $"both web identification paths follow a catalog dropdown and next link, dedupe overlaps and retain a two-row final page (visible {inspected.I("total")}, network {direct.I("total")})");
        check(text.SequenceEqual(new[] { WebStoryText(1), WebStoryText(2) }),
            "static chapter pagination keeps both pages of story text and discards styling controls, banners, hidden text, and stale cached output");

        var subset = J.Array(inspected["chapters"].Objects().Skip(3).Take(4));
        inspected["chapters"] = subset;
        inspected["total"] = subset.Count;
        var bookId = inspected.S("id");
        store.Books.Add(inspected);
        store.Progress[bookId] = NewProgress(1, "第5章 河岸", .43);
        try
        {
            check(CanRefreshShelfToc(inspected), "an existing webpage book with a recognized directory can refresh its catalog");
            await CheckShelfBookAsync(inspected);
            check(inspected.I("total") == 10 && store.Progress[bookId].I("ci") == 4 && store.Progress[bookId].D("pct") == .43,
                "refreshing a saved webpage book fills earlier and later catalog pages while retaining its reading position");
        }
        finally
        {
            store.Progress.Remove(bookId);
            store.Books.Remove(inspected);
        }

        var rendered = await GetRenderedChapterAsync(new Uri(baseUrl + "/paged-rendered/1.html"), "#chaptercontent");
        check(rendered["paras"] is JsonArray lines && lines.Select(line => line?.GetValue<string>())
                .SequenceEqual(new[] { WebStoryText(1), WebStoryText(2) }) &&
            rendered["next"].S("url").EndsWith("/paged-rendered/2.html", StringComparison.Ordinal),
            "rendered chapter stitches the visible pages and preserves the separate next chapter");
        ResetRenderedChapters();
    }

    private async Task TestBrowserOnlyBookAsync(string baseUrl, Action<bool, string> check)
    {
        var tls = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tls.Start();
        using var cancel = new CancellationTokenSource();
        async Task RejectTlsAsync()
        {
            try
            {
                while (true)
                {
                    using var connection = await tls.AcceptTcpClientAsync(cancel.Token);
                    await using var wire = connection.GetStream();
                    if (await wire.ReadAsync(new byte[4096], cancel.Token) > 0)
                        await wire.WriteAsync("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cancel.Token);
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (System.Net.Sockets.SocketException) when (cancel.IsCancellationRequested) { }
        }
        var rejecting = RejectTlsAsync();
        JsonObject? book = null;
        try
        {
            var uri = new Uri(baseUrl + $"/browser-only/{((IPEndPoint)tls.LocalEndpoint).Port}/catalog/1");
            var view = await OpenWebPageAsync(uri);
            await WaitForAsync(async () => await view.ExecuteScriptAsync("!!document.querySelector('#browser-book')") == "true");
            var captured = System.Text.Json.JsonSerializer.Deserialize<string>(await view.ExecuteScriptAsync("document.documentElement.outerHTML"));
            var direct = await engine.RunAsync("inspectWeb", new() { ["url"] = uri.AbsoluteUri, ["html"] = captured });
            check(direct?["toc"].B("partial") == true && direct?["toc"]?["chapters"] is JsonArray { Count: 4 },
                "the native path reproduces a partial directory when follow-up URLs fail the TLS handshake");
            var (url, inspected) = await InspectWebDocumentAsync(view);
            book = await BuildOnlineBookAsync(new() { ["kind"] = "web", ["name"] = "测试", ["bookUrl"] = url.AbsoluteUri }, inspected);
            var chapters = book["chapters"].Objects().ToArray();
            check(book.S("name") == "石桥来信" && !book.B("webTocPartial") && chapters.Length == 10 &&
                chapters.Select((chapter, i) => chapter.S("title").StartsWith(i == 1 ? "第 二章" : $"第{i + 1}章", StringComparison.Ordinal)).All(match => match) &&
                chapters[1].S("url") == chapters[2].S("url"),
                "browser directory recognition collects every range, uses the actual book name and preserves distinct labels sharing an address");
            var nativeFailed = false;
            try { await LoadOnlineChapterAsync(book, chapters[0]); }
            catch (IOException e) { nativeFailed = e.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase); }
            check(nativeFailed, "the chapter fails with an SSL error on the native path");
            await AddPreviewToShelfAsync(book);
            await OpenReaderAsync(book, 0);
            check(readingToken != "" && book["chapters"]![0].B("browserRendered") &&
                await readerWeb!.ExecuteScriptAsync("document.querySelector('.chapter p').textContent.startsWith('林澈撑着旧伞')") == "true",
                "opening the saved book recovers through its browser session and renders chapter text");
        }
        finally
        {
            if (readerBook is not null) await CloseReaderAsync();
            if (book is not null)
            {
                store.Progress.Remove(book.S("id"));
                store.Books.Remove(book);
            }
            cancel.Cancel();
            tls.Stop();
            await rejecting;
        }
    }

    private static string BrowserOnlyBookPage(string path)
    {
        var parts = path.Split('/');
        var root = $"/browser-only/{parts[2]}";
        if (parts[3] == "chapter")
            return $"<title>第1章 石桥</title><h1>第1章 石桥</h1><div id='htmlContent' class='txtnav'><p>{WebStoryText(1)}</p></div>";
        var page = int.Parse(parts[4]);
        var start = (page - 1) * 4 + 1;
        var rows = string.Concat(Enumerable.Range(start, page == 3 ? 2 : 4).Select(number =>
            $"""<li><a href='{root}/chapter/{(number == 2 ? 3 : number)}'>{(number == 2 ? "第 二章" : $"第{number}章")} 石桥</a></li>"""));
        var latest = string.Concat(Enumerable.Range(31, 4).Select(number =>
            $"<li><a href='{root}/chapter/{number}'>第{number}章 最新</a></li>"));
        var pager = string.Concat(Enumerable.Range(1, 3).Select(number =>
            $"<option value='{root}/catalog/{number}'>{(number - 1) * 4 + 1} - {number * 4}章</option>"));
        return $"""
            <meta property="og:novel:book_name" content="石桥来信"><h1 class="logo">测试站</h1><h1>石桥来信</h1>
            <div id="browser-book"><h2>《石桥来信》最新章节</h2><div class="section-box"><ul class="list">{latest}</ul></div>
            <h2>《石桥来信》正文</h2><div class="section-box"><ul class="list">{rows}</ul></div></div>
            <select id="indexselect">{pager}</select>
            """;
    }

    private static string WebStoryText(int page) => string.Concat(Enumerable.Repeat(
        page == 1 ? "林澈撑着旧伞走到河边，等一只渡船从雾里出现。" : "船夫放下木桨靠上岸边，把一封旧信交给了林澈。", 12));

    private static string PagedWebDirectory(string path)
    {
        var (first, count, pager) = path.EndsWith("page=3") ? (9, 2, """<nav class="pagination"><a href="?page=1">1</a></nav>""") :
            path.EndsWith("page=2") ? (4, 5, """<nav class="pagination"><a rel="next" href="?page=3">下一页</a></nav>""") :
            (1, 4, """<select id="catalog-page"><option value="?page=1" selected>第1页</option><option value="?page=2">第2页</option></select>""");
        var chapters = string.Concat(Enumerable.Range(first, count)
            .Select(i => $"<a href='/paged-book/chapters/{i}.html'>第{i}章 河岸</a>"));
        return $"<title>远岸来信</title><h1>远岸来信</h1><div id='paged-directory'>{chapters}</div>{pager}";
    }

    private static string PagedWebChapter(string path)
    {
        var page = path.EndsWith("1_2.html") ? 2 : 1;
        var nav = page == 1 ? """<a rel="next" href="1_2.html">下一页</a>""" : """<a rel="next" href="2.html">下一章</a>""";
        return $$"""
            <title>第1章 河岸（{{page}}/2）</title><h1>第1章 河岸</h1>
            <article id="chaptercontent">
                <div class="reader-toolbar">字体大小 宋体 24px 背景颜色</div>
                <div class="recommendations">这是一段推荐书单文字，不属于章节正文。</div>
                <p hidden>隐藏的推广文字不应被朗读。</p><p style="display:none">这里也不是正文。</p>
                <p><span style="font-size:28px;color:crimson;font-family:serif">{{WebStoryText(page)}}</span></p>
                <p>字号：特大</p>
                <nav class="pagination">第{{page}}/2页{{nav}}</nav>
                <aside>广告与站点推荐。</aside>
            </article>
            """;
    }

    private static string PagedRenderedChapter(string path)
    {
        var page = path.EndsWith("1_2.html") ? 2 : 1;
        var next = page == 1 ? """<a rel="next" href="1_2.html">下一页</a>""" : """<a rel="next" href="2.html">下一章</a>""";
        return $$"""
            <title>第1章 河岸（{{page}}/2）</title><h1>第1章 河岸（{{page}}/2）</h1>
            <nav>{{next}}</nav><article id="chaptercontent"><div role="status">正文加载中</div></article>
            <script>
            setTimeout(() => {
                document.querySelector('article').innerHTML =
                    '<div class="reader-toolbar">字体设置 24px</div><p style="opacity:0">不可见文字</p>' +
                    '<p><span style="font-size:28px">{{WebStoryText(page)}}</span></p><footer>站点页脚</footer>';
            }, 100);
            </script>
            """;
    }

    private static async Task WaitForAsync(Func<Task<bool>> check)
    {
        for (int attempt = 0; attempt < 50; attempt++) { if (await check()) return; await Task.Delay(100); }
        throw new InvalidOperationException("Reader state did not change");
    }

    private static IEnumerable<T> VisualChildren<T>(Microsoft.UI.Xaml.DependencyObject root) where T : Microsoft.UI.Xaml.DependencyObject
    {
        if (root is T match) yield return match;
        for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in VisualChildren<T>(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private async Task TestExploreAsync(JsonObject source, Action<bool, string> check)
    {
        var windowSize = AppWindow.Size;
        source["exploreUrl"] = "点击榜::/rank?page={{page}}&&单页::/rank?page=1";
        source["ruleExplore"] = new JsonObject { ["bookList"] = ".rank", ["name"] = "a@text", ["bookUrl"] = "a@href", ["coverUrl"] = "img@src" };
        var switched = source.Copy();
        switched["id"] = "browse-alt";
        switched["name"] = "Z 另一个源";
        switched["group"] = "模拟榜单分组";
        var slowServer = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        slowServer.Start();
        var slowAddress = "http://127.0.0.1:" + ((IPEndPoint)slowServer.LocalEndpoint).Port;
        const int categoryCount = 1645;
        switched["exploreUrl"] = J.Array(Enumerable.Range(0, categoryCount).Select(index => new JsonObject
        {
            ["title"] = index switch { 0 => "人气排行", 1 => "慢速分类", _ => $"分类 {index:D4}" },
            ["url"] = index switch { 0 => "/rank?other=1", 1 => slowAddress + "/books", _ => $"/rank?page=2&category={index}" }
        }));
        var slow = source.Copy();
        slow["id"] = "browse-slow";
        slow["name"] = "Z 慢速源";
        slow["exploreUrl"] = $"<js>java.ajax('{slowAddress}/categories')</js>";
        store.Sources.Add(slow);
        store.Sources.Add(switched);
        GridView? BookGrid() => VisualChildren<GridView>((DependencyObject)page.Content).FirstOrDefault();
        Task WaitForBookAsync(string name) => WaitForAsync(() =>
            Task.FromResult(BookGrid()?.Items.OfType<ExploreBookRow>().Any(row => row.Name == name) == true));
        async Task<(Flyout Picker, ListView List)> OpenPickerAsync(DropDownButton? selector = null)
        {
            var button = selector ?? VisualChildren<DropDownButton>((DependencyObject)page.Content).First();
            var picker = (Flyout)button.Flyout;
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnOpened(object? _, object args) => opened.TrySetResult();
            picker.Opened += OnOpened;
            try
            {
                picker.ShowAt(button);
                await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { picker.Opened -= OnOpened; }
            return (picker, VisualChildren<ListView>(picker.Content).Single());
        }

        async Task ChooseAsync(string name, DropDownButton? selector = null)
        {
            var (picker, list) = await OpenPickerAsync(selector);
            var choice = list.Items.OfType<ExploreOption>().Single(item => item.Name == name);
            list.ScrollIntoView(choice);
            await WaitForAsync(() => Task.FromResult(list.ContainerFromItem(choice) is ListViewItem));
            var container = (ListViewItem)list.ContainerFromItem(choice);
            var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(container);
            var invoke = (Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnClosed(object? _, object args) => closed.TrySetResult();
            picker.Closed += OnClosed;
            try
            {
                invoke.Invoke();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { picker.Closed -= OnClosed; }
        }
        try
        {
            var categories = (await engine.RunAsync("exploreCategories", new() { ["source"] = source.DeepClone() })).Objects().ToArray();
            check(categories.Length == 2 && categories[0].S("title") == "点击榜" && categories[0].B("paged"), "Legado discovery categories and pagination recognized");
            var page2 = (await engine.RunAsync("exploreBooks", new() { ["source"] = source.DeepClone(), ["url"] = categories[0].S("url"), ["page"] = 2 })).Objects().ToArray();
            check(page2.Select(b => b.S("name")).SequenceEqual(new[] { "第二页首位", "第二页次位" }) && page2[0].S("coverUrl").EndsWith("/cover.jpg"),
                "ranking retains source order, resolves its cover, and requests page 2");
            var script = source.Copy();
            script["exploreUrl"] = """<js>const rows=[{title:'动态榜单',url:'/rank?page={{page}}'}]; JSON.stringify(rows)</js>""";
            check((await engine.RunAsync("exploreCategories", new() { ["source"] = script })).Objects().Single().S("title") == "动态榜单",
                "dynamic discovery categories use the existing rule engine");
            lastExploreSource = source.S("id");
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1264, 852));
            SelectPage("explore");
            await WaitForBookAsync("点击首位");
            var grid = BookGrid()!;
            var layout = (FrameworkElement)page.Content;
            var sourceButton = VisualChildren<DropDownButton>(layout).First();
            var category = VisualChildren<DropDownButton>(layout).Single(button =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button).StartsWith("选择分类或榜单", StringComparison.Ordinal));
            var refresh = VisualChildren<Button>(layout).Single(button => button.Content is "刷新");
            double Middle(FrameworkElement control) => control.TransformToVisual(layout).TransformPoint(new(0, control.ActualHeight / 2)).Y;
            check(Math.Abs(Middle(sourceButton) - Middle(category)) < 1 && Math.Abs(Middle(refresh) - Middle(category)) < 1,
                "browse refresh aligns vertically with both selectors");
            async Task CheckColumnsAsync(int width, int columns)
            {
                AppWindow.Resize(new Windows.Graphics.SizeInt32(width, 852));
                await WaitForAsync(() =>
                {
                    if (grid.ItemsPanelRoot is not ItemsWrapGrid panel || panel.MaximumRowsOrColumns != columns ||
                        grid.ContainerFromIndex(0) is not FrameworkElement first || grid.ContainerFromIndex(columns) is not FrameworkElement wrapped)
                        return Task.FromResult(false);
                    double ItemTop(FrameworkElement item) => item.TransformToVisual(grid).TransformPoint(default).Y;
                    var last = grid.ContainerFromIndex(columns - 1) as FrameworkElement;
                    return Task.FromResult(last is not null && Math.Abs(ItemTop(last) - ItemTop(first)) < 1 && ItemTop(wrapped) > ItemTop(first));
                });
                check(true, $"browse shows {columns} card columns at {width}px window width");
            }
            await CheckColumnsAsync(1264, 3);
            await CheckColumnsAsync(850, 2);
            await CheckColumnsAsync(650, 1);
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1264, 852));
            check(grid.Items.OfType<ExploreBookRow>().Select(row => row.Rank).SequenceEqual(new[] { 1, 2, 3, 4 }),
                "browse cards preserve ranking order");
            await ChooseAsync("单页", category);
            await WaitForAsync(() => Task.FromResult(grid.Items.OfType<ExploreBookRow>().Any(row => row.RankLabel == "")));
            check(grid.Items.OfType<ExploreBookRow>().All(row => row.RankLabel == ""), "ordinary discovery categories omit rank labels");
            var activeShortcut = VisualChildren<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(layout)
                .Single(button => button.Tag is ExploreOption { Name: "单页" });
            check(activeShortcut.IsChecked == true, "the classification picker updates the matching browse shortcut");
            var firstCard = grid.Items[0];
            grid.ScrollIntoView(firstCard);
            await WaitForAsync(() => Task.FromResult(grid.ContainerFromItem(firstCard) is GridViewItem));
            var cardPeer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement((GridViewItem)grid.ContainerFromItem(firstCard));
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)cardPeer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
            ContentDialog? preview = null;
            await WaitForAsync(() => Task.FromResult((preview = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                .Where(popup => popup.Child is not null).SelectMany(popup => VisualChildren<ContentDialog>(popup.Child))
                .FirstOrDefault(dialog => dialog.PrimaryButtonText == "加入书架")) is not null));
            preview!.Hide();
            check(true, "browse card opens the book preview");
            await ChooseAsync("Z 另一个源");
            await WaitForBookAsync("另一榜单");
            check(VisualChildren<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(layout)
                .Count(button => button.Tag is ExploreOption) == 7, "large browse lists render only seven permanent shortcuts");
            check(true, "native browse page can switch to another source and display its ranking");
            var (categoryPicker, categoryList) = await OpenPickerAsync(category);
            try
            {
                await WaitForAsync(() => Task.FromResult(categoryList.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: >= 0 }));
                var panel = (ItemsStackPanel)categoryList.ItemsPanelRoot;
                var scroll = VisualChildren<ScrollViewer>(categoryList).First();
                scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
                await WaitForAsync(() => Task.FromResult(panel.LastVisibleIndex == categoryCount - 1));
                check(categoryList.Items.Count == categoryCount && VisualChildren<ListViewItem>(categoryList).Count() < 100,
                    $"browse can scroll through {categoryCount} categories with recycled rows");
                var filter = VisualChildren<TextBox>(categoryPicker.Content).Single();
                filter.Text = "1644";
                await WaitForAsync(() => Task.FromResult(categoryList.Items.Count == 1 && categoryList.Items[0] is ExploreOption { Name: "分类 1644" }));
                check(true, "browse filters long category lists by name");
            }
            finally
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnClosed(object? _, object args) => closed.TrySetResult();
                categoryPicker.Closed += OnClosed;
                try
                {
                    categoryPicker.Hide();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally { categoryPicker.Closed -= OnClosed; }
            }
            await ChooseAsync("慢速分类", category);
            using var slowCategoryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var slowCategoryRequest = await slowServer.AcceptTcpClientAsync(slowCategoryTimeout.Token);
            await ChooseAsync("分类 1644", category);
            await WaitForBookAsync("第二页首位");
            check(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(category).EndsWith("分类 1644", StringComparison.Ordinal),
                "selecting the last category cancels a stalled list and shows its own books");
            await ChooseAsync("Z 慢速源");
            using var waiting = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stalled = await slowServer.AcceptTcpClientAsync(waiting.Token);
            await ChooseAsync("Z 另一个源");
            await WaitForBookAsync("另一榜单");
            check(true, "switching sources cancels the previous synchronous network request");

            var extraSources = Enumerable.Range(1, 1642).Select(i => new JsonObject
            {
                ["id"] = $"browse-fixture-{i}", ["name"] = $"书源 {i:D4}", ["exploreUrl"] = "/rank?page=1"
            }).ToArray();
            foreach (var extra in extraSources) store.Sources.Add(extra);
            try
            {
                SelectPage("explore");
                await WaitForBookAsync("另一榜单");
                var (picker, list) = await OpenPickerAsync();
                var count = list.Items.Count;
                await WaitForAsync(() => Task.FromResult(list.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: >= 0 }));
                var panel = (ItemsStackPanel)list.ItemsPanelRoot;
                var scroll = VisualChildren<ScrollViewer>(list).First();
                foreach (var position in new[] { .25, .5, 1, 0 })
                {
                    scroll.ChangeView(null, scroll.ScrollableHeight * position, null, disableAnimation: true);
                    await WaitForAsync(() => Task.FromResult(panel.FirstVisibleIndex >= 0 &&
                        Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight * position) < 2 &&
                        (position != 0 || panel.FirstVisibleIndex == 0) && (position != 1 || panel.LastVisibleIndex == count - 1)));
                    check(VisualChildren<ListViewItem>(list).Count() < 100, $"browse picker recycles rows at {position:P0} of {count} sources");
                }
                var filter = VisualChildren<TextBox>(picker.Content).Single();
                filter.Text = "模拟榜单分组";
                await WaitForAsync(() => Task.FromResult(list.Items.Count == 1));
                check(count >= 1645 && list.SelectedItem is ExploreOption { Name: "Z 另一个源" },
                    $"browse picker filters {count} sources by group and retains the active source");
                picker.Hide();
            }
            finally { foreach (var extra in extraSources) store.Sources.Remove(extra); }
        }
        finally { AppWindow.Resize(windowSize); slowServer.Stop(); SelectPage("shelf"); store.Sources.Remove(slow); store.Sources.Remove(switched); }
    }

    private async Task TestBookshelfLayoutAsync(JsonObject book, Action<bool, string> check)
    {
        var size = AppWindow.Size;
        var savedView = store.Settings["shelfList"]?.DeepClone();
        var savedSelection = shelfSelected;
        var alternate = book.Copy();
        alternate["id"] = "shelf-layout-test";
        alternate["name"] = "我的赊刀人生";
        store.Books.Add(alternate);
        store.Progress[book.S("id")] = NewProgress(0, "第一章 山路", .5);
        try
        {
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1440, 900));
            store.Settings["shelfList"] = false;
            shelfSelected = "";
            SelectPage("shelf");
            var shelf = (Microsoft.UI.Xaml.DependencyObject)page.Content;
            var grid = VisualChildren<GridView>(shelf).Single();
            await WaitForAsync(() => Task.FromResult(grid.IsLoaded && grid.ActualWidth > 0));
            var details = VisualChildren<ContentControl>(shelf).Single(element =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(element) == "书籍详情面板");
            check(grid.SelectedItem is BookRow initial && ReferenceEquals(initial.Data, book) && details.Content is not null,
                "wide bookshelf defaults to the most recently read book in the detail pane");
            grid.SelectedItem = grid.Items.OfType<BookRow>().Single(row => ReferenceEquals(row.Data, alternate));
            check(readerBook is null && details.Tag is BookRow active && ReferenceEquals(active.Data, alternate),
                "selecting a cover updates its detail pane without opening the reader");
            var toggle = VisualChildren<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(shelf).Single(element =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(element) == "紧凑列表");
            var sort = VisualChildren<ComboBox>(shelf).Single(box =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(box) == "书架排序");
            var filter = VisualChildren<Button>(shelf).Single(button => button.Content is "筛选");
            double Middle(FrameworkElement control) => control.TransformToVisual(root).TransformPoint(new(0, control.ActualHeight / 2)).Y;
            bool Aligned() => Math.Abs(Middle(sort) - Middle(toggle)) < 1 && Math.Abs(Middle(sort) - Middle(filter)) < 1;
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1280, 868));
            await Task.Delay(350);
            var tabs = VisualChildren<SelectorBar>(shelf).Single();
            check(Math.Abs(Middle(tabs) - Middle(sort)) < 1, "wide shelf tabs align with sorting controls");
            check(Aligned(), "shelf sort, filters and view controls share a vertical center");
            var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(toggle);
            ((Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Toggle)).Toggle();
            var list = VisualChildren<ListView>(shelf).Single();
            await WaitForAsync(() => Task.FromResult(store.Settings.B("shelfList") && list.ActualWidth > 0));
            check(grid.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed && list.SelectedItem is BookRow row && ReferenceEquals(row.Data, alternate),
                "compact list switch retains the selected book and detail pane");
            AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 640));
            await WaitForAsync(() => Task.FromResult(VisualChildren<Button>(shelf).Any(button => button.Content is "详情" && button.ActualWidth > 0)));
            var detailsButton = VisualChildren<Button>(shelf).Single(button => button.Content is "详情");
            await Task.Delay(350);
            check(Aligned(), "shelf sort stays centered when the navigation rail contracts");
            AppWindow.Resize(new Windows.Graphics.SizeInt32(610, 660));
            await Task.Delay(350);
            var heading = VisualChildren<TextBlock>(shelf).Single(text => text.Text == "我的书架");
            check(heading.TransformToVisual(root).TransformPoint(default).X >= navigation.CompactPaneLength,
                "the compact navigation button stays clear of the shelf heading");
            check(Aligned() && sort.ActualWidth >= 110, "narrow shelf toolbar keeps the sort label visible and centered");
            var quickRead = ((Grid)detailsButton.Parent).Children.OfType<Button>().Single(button => button.Content is "开始阅读");
            check(quickRead.Visibility == Microsoft.UI.Xaml.Visibility.Visible && quickRead.ActualWidth > 0,
                "narrow bookshelf provides a compact details and read strip");
            var search = VisualChildren<TextBox>(shelf).Single(box =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(box) == "搜索书架");
            search.Text = alternate.S("name");
            await WaitForAsync(() => Task.FromResult(list.Items.Count == 1));
            check(list.Items.Count == 1 && list.SelectedItem is BookRow match && ReferenceEquals(match.Data, alternate),
                "inline shelf search filters the collection and keeps the match selected");
        }
        finally
        {
            store.Progress.Remove(book.S("id"));
            store.Books.Remove(alternate);
            if (savedView is null) store.Settings.Remove("shelfList");
            else store.Settings["shelfList"] = savedView;
            shelfSelected = savedSelection;
            shelfQuery = "";
            AppWindow.Resize(size);
            SelectPage("shelf");
        }
    }

    private async Task TestBookshelfReturnAsync(JsonObject book, Action<bool, string> check)
    {
        var size = AppWindow.Size;
        var storedMode = store.Settings["shelfList"]?.DeepClone();
        var storedSort = store.Settings["shelfSort"]?.DeepClone();
        var storedName = book.S("name");
        var selected = shelfSelected;
        const string prefix = "书架定位测试 ";
        var fixtures = Enumerable.Range(0, 80).Where(i => i != 30).Select(i => new JsonObject
        {
            ["id"] = "shelf-return-" + i, ["name"] = prefix + i.ToString("000"), ["kind"] = "local", ["total"] = 2
        }).ToArray();
        foreach (var fixture in fixtures) store.Books.Add(fixture);
        book["name"] = prefix + "030";
        store.Settings["shelfSort"] = "name";
        try
        {
            foreach (var compact in new[] { true, false })
            {
                AppWindow.Resize(new Windows.Graphics.SizeInt32(1440, 900));
                store.Settings["shelfList"] = compact;
                SelectPage("shelf");
                var shelf = (FrameworkElement)page.Content;
                ListViewBase view = compact ? VisualChildren<ListView>(shelf).Single() : VisualChildren<GridView>(shelf).Single();
                await WaitForAsync(() => Task.FromResult(ShelfScrollViewer(view)?.ScrollableHeight > 500));
                var row = view.Items.OfType<BookRow>().Single(row => ReferenceEquals(row.Data, book));
                view.SelectedItem = row;
                view.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
                var scroll = ShelfScrollViewer(view)!;
                await WaitForAsync(() => Task.FromResult(scroll.VerticalOffset > 500 && view.ContainerFromItem(row) is not null));
                var offset = scroll.VerticalOffset;
                await OpenReaderAsync(book, 0);
                if (!compact) AppWindow.Resize(new Windows.Graphics.SizeInt32(850, 740));
                await CloseReaderAsync();
                await WaitForAsync(() => Task.FromResult(view.ContainerFromItem(row) is FrameworkElement &&
                    (compact ? Math.Abs(scroll.VerticalOffset - offset) < 1 : view.ActualWidth is > 0 and < 850)));
                var container = (FrameworkElement)view.ContainerFromItem(row);
                var top = container.TransformToVisual(scroll).TransformPoint(default).Y;
                check(ReferenceEquals(page.Content, shelf) && ReferenceEquals(view.SelectedItem, row) &&
                    row.ReadLabel == "继续阅读" && top >= -1 && top + container.ActualHeight <= scroll.ViewportHeight + 1,
                    compact ? "returning from reading restores compact shelf offset, selection and updated progress" :
                    "returning after a window resize keeps the selected book visible in the cover grid");
                if (compact) check(container.FocusState != FocusState.Unfocused, "returning to the compact shelf gives focus back to the book row");
            }
        }
        finally
        {
            foreach (var fixture in fixtures) store.Books.Remove(fixture);
            book["name"] = storedName;
            if (storedMode is null) store.Settings.Remove("shelfList");
            else store.Settings["shelfList"] = storedMode;
            store.Settings["shelfSort"] = storedSort;
            store.Progress.Remove(book.S("id"));
            shelfSelected = selected;
            AppWindow.Resize(size);
            SelectPage("shelf");
        }
    }

    private async Task TestReaderResumeAsync(JsonObject book, Action<bool, string> check)
    {
        var size = AppWindow.Size;
        var font = store.Settings.I("fontSize", 22);
        var snapshot = JsonNode.Parse(await readerWeb!.ExecuteScriptAsync("""
            (() => {
                const view = document.getElementById('viewport');
                const node = document.querySelector('.chapter[data-ci="0"] p[data-index="44"]').firstChild;
                const range = document.createRange();
                range.setStart(node, 210); range.setEnd(node, 211);
                view.scrollTop += range.getBoundingClientRect().top - view.getBoundingClientRect().top - 2;
                window.resumeAnchor = reader.position().anchor;
                return window.resumeAnchor;
            })()
            """));
        check(snapshot.I("block") == 45 && snapshot.I("offset") > 100, "reading position identifies a line within a long paragraph");
        async Task<bool> SameLineAsync(bool paged = false) => await readerWeb.ExecuteScriptAsync($$"""
            (() => {
                const a = window.resumeAnchor;
                const section = document.querySelector('.chapter[data-ci="0"]');
                const text = section.children[a.block].firstChild;
                const range = document.createRange();
                range.setStart(text, a.offset); range.setEnd(text, a.offset + 1);
                const rect = range.getBoundingClientRect();
                const view = document.getElementById('viewport').getBoundingClientRect();
                return {{(paged ? "rect.left >= view.left && rect.right <= view.right" :
                    "Math.abs(rect.top - view.top - a.inset) <= 2")}};
            })()
            """) == "true";
        store.Settings["fontSize"] = font + 8;
        await RefreshReaderAppearanceAsync(false);
        check(await SameLineAsync(), "changing the font size keeps the same line at the top of the reader");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(690, size.Height - 80));
        await WaitForAsync(async () => await readerWeb.ExecuteScriptAsync("document.getElementById('viewport').clientWidth < 735") == "true");
        await WaitForAsync(() => SameLineAsync());
        check(true, "narrowing the reading window preserves the line after text rewraps");

        await CloseReaderAsync();
        var progress = store.Progress[book.S("id")] as JsonObject;
        check(JsonNode.DeepEquals(progress?["anchor"], snapshot), "closing the book saves the paragraph and character position");
        AppWindow.Resize(size);
        store.Settings["fontSize"] = font;
        await OpenReaderAsync(book);
        await WaitForAsync(() => SameLineAsync());
        check(true, "reopening the book at a different size and font restores the saved line");
        store.Settings["pageMode"] = "paged";
        await RefreshReaderAppearanceAsync(true);
        check(await SameLineAsync(paged: true), "switching to paged reading keeps the saved text on the current page");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(720, size.Height - 130));
        await WaitForAsync(async () => await readerWeb.ExecuteScriptAsync("document.getElementById('viewport').clientWidth < 745") == "true");
        await WaitForAsync(() => SameLineAsync(paged: true));
        check(true, "reflowing pages keeps the same text on screen");
        store.Settings["pageMode"] = "scroll";
        AppWindow.Resize(size);
        await RefreshReaderAppearanceAsync(true);
        await WaitForAsync(async () => await readerWeb.ExecuteScriptAsync("document.getElementById('viewport').clientWidth > 745") == "true");
        await WaitForAsync(() => SameLineAsync());
        check(true, "switching back to scroll mode retains the saved line");

        await CloseReaderAsync();
        store.Progress[book.S("id")] = NewProgress(0, "第一章 山路", .36);
        await OpenReaderAsync(book);
        check(Math.Abs(readingPercent - .36) < .01 && store.Progress[book.S("id")]?["anchor"] is JsonObject,
            $"legacy percent-only progress restores and acquires a paragraph position (percent {readingPercent}, anchor {readingAnchor is not null}, viewport {await ReaderGeometryAsync()})");
    }

    private void TestSearchBookIdentity(Action<bool, string> check)
    {
        JsonObject Hit(string author, int source) => new()
        {
            ["name"] = "同名测试书", ["author"] = author, ["sourceId"] = $"source-{source}",
            ["bookUrl"] = $"https://source-{source}.example.test/book"
        };
        try
        {
            var original = Hit("林遥", 1);
            var unrelated = Hit("周遥", 2);
            foreach (var hit in new[] { original, unrelated, Hit("作者：林遥", 3), Hit("", 4), Hit("佚名", 5) }) AddSearchHit(hit);
            check(searchResults.Count == 4 && searchResults[0].Hits.Count == 2 && searchResults[1].Hits.Count == 1 &&
                !IsSwitchCandidate(original, unrelated), "search and source switching keep same-title books by different authors apart");
        }
        finally { searchResults.Clear(); searchByBook.Clear(); }
    }

    private static void InvokeSearchShelfButton(Button button)
    {
        var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(button);
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
    }

    private async Task TestSourceDiagnosticsAsync(JsonObject sample, Action<bool, string> check)
    {
        const string keyword = "纸上旅程";
        var size = AppWindow.Size;
        JsonObject Fixture(string name, string path)
        {
            var source = sample.Copy();
            source["id"] = J.Id("test-source");
            source["name"] = "诊断样例 " + name;
            source["searchUrl"] = path + "?q={{key}}";
            foreach (var key in new[] { "detection", "qAt", "qScore", "qNote", "quality", "lastError" }) source.Remove(key);
            store.Sources.Add(source);
            return source;
        }
        var searchBroken = Fixture("搜索失败", "/diagnostic-search-error");
        var tocBroken = Fixture("目录失败", "/diagnostic-toc-search");
        var contentBroken = Fixture("正文失败", "/diagnostic-content-search");
        var noHits = Fixture("无结果", "/diagnostic-no-results");
        var pending = Fixture("待检测", "/search");
        var healthy = Fixture("通过", "/search");
        var outside = Fixture("范围外", "/diagnostic-search-error");
        outside["name"] = "其他组失败";
        string Stage(JsonObject source, string stage) => SourceRow.DetectionStage(source, stage).S("state");
        try
        {
            foreach (var source in new[] { searchBroken, tocBroken, contentBroken, noHits, healthy, outside })
                await DetectOneAsync(source, keyword, deep: true);
            check(Stage(searchBroken, "search") == "failed" && Stage(searchBroken, "toc") == "skipped" &&
                Stage(tocBroken, "search") == "passed" && Stage(tocBroken, "toc") == "failed" &&
                Stage(contentBroken, "toc") == "passed" && Stage(contentBroken, "content") == "failed",
                "source diagnostics distinguish search, directory and chapter-content failures");
            check(Stage(noHits, "search") == "noResult" && !SourceRow.DetectionFailed(noHits) && !SourceRow.NeedsDetection(noHits) &&
                Stage(healthy, "content") == "passed",
                "a search with zero matches is separate from failures and untested sources");
            await store.SaveAsync();
            var persisted = new AppStore(store.Root).Sources.Objects().Single(source => source.S("id") == contentBroken.S("id"));
            check(Stage(persisted, "content") == "failed" && persisted.D("qAt") > 0 &&
                persisted["detection"].S("keyword") == keyword, "source diagnostics survive reopening the data store");

            AppWindow.Resize(new Windows.Graphics.SizeInt32(1320, 850));
            SelectPage("sources");
            var view = (FrameworkElement)page.Content;
            T Named<T>(string name) where T : FrameworkElement => VisualChildren<T>(view).Single(control =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(control) == name);
            var filter = Named<TextBox>("搜索书源名称、网址或分组");
            await WaitForAsync(() => Task.FromResult(filter.IsLoaded && filter.ActualWidth > 0));
            filter.Text = "诊断样例";
            await WaitForAsync(() => Task.FromResult(sourceQuery == "诊断样例" && sourceList!.Items.Count == 6));
            async Task ShowFilterAsync(string label, SourceView expected)
            {
                Microsoft.UI.Xaml.Controls.Primitives.ToggleButton? button = null;
                await WaitForAsync(() => Task.FromResult((button = VisualChildren<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(view)
                    .FirstOrDefault(control => control.IsLoaded && control.ActualWidth > 0 &&
                        Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(control) == label)) is not null));
                var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(button!);
                ((Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Toggle)).Toggle();
                await WaitForAsync(() => Task.FromResult(sourceView == expected));
            }
            await ShowFilterAsync("未检测书源", SourceView.Untested);
            check(sourceList!.Items.Count == 1 && (sourceList.Items[0] as SourceRow)?.Id == pending.S("id"),
                "the untested shortcut shows only sources that have never been checked");
            await ShowFilterAsync("失败书源", SourceView.Failed);
            check(sourceList.Items.Count == 3, "the failed shortcut respects the active filters and excludes zero matches");
            var selected = sourceList.Items.OfType<SourceRow>().Single(row => row.Id == contentBroken.S("id"));
            check(selected.DetectionLabel == "正文失败" && selected.FailureVisibility == Visibility.Visible,
                "the source list identifies which detection stage failed");
            sourceList.SelectedItem = selected;
            var panel = Named<Border>("书源检测详情");
            await WaitForAsync(() => Task.FromResult(Grid.GetColumn(panel) == 1 &&
                VisualChildren<TextBlock>(panel).Any(text => text.Text == "正文页需要站点验证")));
            check(true, "the wide list selection displays the failed stage in the right pane");

            AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 640));
            var close = Named<Button>("关闭检测详情");
            await WaitForAsync(() => Task.FromResult(Grid.GetColumn(panel) == 0 && close.ActualWidth > 0 && close.Visibility == Visibility.Visible));
            InvokeSearchShelfButton(close);
            await WaitForAsync(() => Task.FromResult(panel.Visibility == Visibility.Collapsed));
            check(ReferenceEquals(sourceList.SelectedItem, selected) && sourceList.Items.Count == 3,
                "closing the narrow details sheet preserves the filter and selected source");
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1320, 850));
            var unchanged = new[] { noHits, pending, healthy, outside }.Select(source => source["detection"]?.DeepClone()).ToArray();
            var failureTimes = new[] { searchBroken, tocBroken, contentBroken }.Select(source => source.D("qAt")).ToArray();
            searchBroken["searchUrl"] = "/search?q={{key}}";
            InvokeSearchShelfButton(VisualChildren<Button>(view).Single(button => button.Content is "重测失败"));
            ContentDialog? dialog = null;
            await WaitForAsync(() => Task.FromResult((dialog = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                .Where(popup => popup.Child is not null).SelectMany(popup => VisualChildren<ContentDialog>(popup.Child))
                .FirstOrDefault(item => item.Title is "重测 3 个失败书源")) is not null));
            await WaitForAsync(() => Task.FromResult(VisualChildren<Button>(dialog!).Any(button => button.Content is "开始重测" && button.IsEnabled)));
            InvokeSearchShelfButton(VisualChildren<Button>(dialog!).Single(button => button.Content is "开始重测"));
            await WaitForAsync(() => Task.FromResult(notice.Message == "检测完成，共 3 个书源" && sourceList.Items.Count == 2));
            check(new[] { searchBroken, tocBroken, contentBroken }.Select(source => source.D("qAt")).Zip(failureTimes).All(pair => pair.First > pair.Second) &&
                Stage(searchBroken, "content") == "passed" &&
                new[] { noHits, pending, healthy, outside }.Select(source => source["detection"]).Zip(unchanged)
                    .All(pair => JsonNode.DeepEquals(pair.First, pair.Second)), "batch retesting updates only the filtered failures and removes recovered sources from the failed view");
        }
        finally
        {
            foreach (var source in new[] { searchBroken, tocBroken, contentBroken, noHits, pending, healthy, outside }) store.Sources.Remove(source);
            sourceQuery = "";
            sourceView = SourceView.All;
            AppWindow.Resize(size);
            SelectPage("shelf");
            await store.SaveAsync();
        }
    }

    private async Task TestSearchDetailsAsync(JsonObject hit, Action<bool, string> check)
    {
        var size = AppWindow.Size;
        JsonObject? added = null;
        var server = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1440, 900));
            SelectPage("search");
            var search = (FrameworkElement)page.Content;
            T Named<T>(string name) where T : FrameworkElement => VisualChildren<T>(search).Single(control =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(control) == name);
            var results = Named<ListView>("搜索结果");
            var sources = Named<ListView>("可选来源");
            var chapters = Named<ListView>("来源目录");
            var panel = Named<Border>("搜索书籍详情");
            var close = Named<Button>("关闭搜索详情");
            var fast = hit.Copy();
            fast["author"] = "自动化测试作者";
            var slow = fast.Copy();
            slow["sourceName"] = "等待取消的目录";
            slow["bookUrl"] = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/book";
            AddSearchHit(slow);
            results.SelectedIndex = 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var request = await server.AcceptTcpClientAsync(timeout.Token);
            Button? trial = null;
            await WaitForAsync(() => Task.FromResult((trial = VisualChildren<Button>(panel)
                .FirstOrDefault(button => button.Content is "试读" && button.ActualWidth > 0)) is not null));
            AddSearchHit(fast);
            check(sources.Items.Count == 2 && sources.SelectedIndex == 0 && !trial!.IsEnabled,
                "streaming search adds new sources without replacing the active source selection");
            var tabs = VisualChildren<SelectorBar>(panel).Single();
            tabs.SelectedItem = tabs.Items[1];
            await WaitForAsync(() => Task.FromResult(sources.Visibility == Visibility.Visible && sources.ActualHeight > 0));
            check(chapters.Visibility == Visibility.Collapsed, "the source tab gives the available sources their own scrolling area");
            sources.SelectedIndex = 1;
            await WaitForAsync(() => Task.FromResult(trial!.IsEnabled && chapters.Items.Cast<string>().Contains("第二章 灯火")));
            check(chapters.Visibility == Visibility.Visible && sources.Visibility == Visibility.Collapsed &&
                tabs.SelectedItem == tabs.Items[0], "selecting a different source returns to the chapter directory");
            check(Grid.GetColumn(panel) == 1 && panel.Visibility == Visibility.Visible && results.Items.Count == 1,
                "wide search shows the selected source directory next to the retained results after cancelling a slow source");

            chapters.SelectedIndex = 1;
            InvokeSearchShelfButton(trial!);
            await WaitForAsync(() => Task.FromResult(readerBook is not null && readerBack?.Content is "返回搜索" && readingIndex == 1 && readingToken.Length > 0 && !readerBusy));
            await CloseReaderAsync();
            check(ReferenceEquals(page.Content, search) && results.SelectedIndex == 0 && sources.SelectedIndex == 1,
                "trial reading opens the selected chapter and returns to the same search state");
            InvokeSearchShelfButton(VisualChildren<Button>(panel).Single(button => button.Content is "加入书架"));
            await WaitForAsync(() => Task.FromResult(notice.Message.StartsWith("已加入《") &&
                (added = store.Books.Objects().SingleOrDefault(book => book.S("bookUrl") == hit.S("bookUrl"))) is not null));
            check(added!.I("total") == 5 && ReferenceEquals(page.Content, search),
                "adding a book from search uses the selected source and keeps search open");

            AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 640));
            await WaitForAsync(() => Task.FromResult(Grid.GetColumn(panel) == 0 && close.ActualWidth > 0 && close.Visibility == Visibility.Visible));
            InvokeSearchShelfButton(close);
            await WaitForAsync(() => Task.FromResult(panel.Visibility == Visibility.Collapsed));
            check(results.SelectedIndex == 0 && results.Items.Count == 1,
                "closing narrow search details keeps the results and selected book");
        }
        finally
        {
            if (readerBook is not null) await CloseReaderAsync();
            if (added is not null) { store.Books.Remove(added); await store.SaveAsync(); }
            server.Stop();
            AppWindow.Resize(size);
            searchResults.Clear();
            searchByBook.Clear();
            SelectPage("shelf");
        }
    }

    private async Task TestShelfUpdatesAsync(JsonObject book, Action<bool, string> check)
    {
        var size = AppWindow.Size;
        var previousSelection = shelfSelected;
        JsonObject WithShortToc(string id, int count)
        {
            var copy = book.Copy();
            copy["id"] = id;
            copy["name"] = id;
            copy["chapters"] = new JsonArray(book["chapters"].Objects().Take(count).Select(chapter => chapter.DeepClone()).ToArray());
            copy["total"] = count;
            store.Books.Add(copy);
            return copy;
        }
        var first = WithShortToc("目录检查甲", 2);
        var second = WithShortToc("目录检查乙", 4);
        var unselected = WithShortToc("目录检查丙", 2);
        store.Progress[first.S("id")] = NewProgress(1, "第二章 灯火", .42);
        try
        {
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1440, 900));
            shelfSelected = first.S("id");
            SelectPage("shelf");
            var shelf = (FrameworkElement)page.Content;
            Button? update = null;
            await WaitForAsync(() => Task.FromResult((update = VisualChildren<Button>(shelf).FirstOrDefault(button =>
                button.Content is "更新目录" && button.ActualWidth > 0)) is not null));
            InvokeSearchShelfButton(update!);
            await WaitForAsync(() => Task.FromResult(first.I("tocAdded") == 3 && update!.IsEnabled));
            var status = ShelfUpdateText(first);
            check(status.Contains("新增 3 章") && status.Contains("第五章 归途") &&
                store.Progress[first.S("id")].I("ci") == 1 && store.Progress[first.S("id")].D("pct") == .42,
                "refreshing shelf details counts genuinely appended chapters and retains reading position");

            InvokeSearchShelfButton(VisualChildren<Button>(shelf).Single(button => button.Content is "批量检查更新"));
            ContentDialog? dialog = null;
            await WaitForAsync(() => Task.FromResult((dialog = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                .Where(popup => popup.Child is not null).SelectMany(popup => VisualChildren<ContentDialog>(popup.Child))
                .FirstOrDefault(item => item.Title is "批量检查更新")) is not null));
            var picker = (ListView)dialog!.Content;
            foreach (var row in picker.Items.OfType<BookRow>().Where(row => ReferenceEquals(row.Data, first) || ReferenceEquals(row.Data, second)))
                picker.SelectedItems.Add(row);
            await WaitForAsync(() => Task.FromResult(VisualChildren<Button>(dialog).Any(button => button.Content is "检查所选" && button.IsEnabled)));
            InvokeSearchShelfButton(VisualChildren<Button>(dialog).Single(button => button.Content is "检查所选"));
            await WaitForAsync(() => Task.FromResult(notice.Message == "已检查 2 本，1 本有新章"));
            check(first.I("tocAdded") == 0 && second.I("tocAdded") == 1 && unselected["tocCheckedAt"] is null,
                "batch check refreshes only the selected online books and distinguishes unchanged directories");
        }
        finally
        {
            foreach (var copy in new[] { first, second, unselected }) store.Books.Remove(copy);
            store.Progress.Remove(first.S("id"));
            shelfSelected = previousSelection;
            AppWindow.Resize(size);
            SelectPage("shelf");
            await store.SaveAsync();
        }
    }

    private async Task TestStarterProfilesAsync(Action<bool, string> check)
    {
        var profilePath = Path.Combine(store.Root, "starter-fixture.json");
        var source = SourceImport.Normalize(new() { ["name"] = "预置样例", ["url"] = "https://example.invalid" });
        var voice = HttpVoice.Parse("http://localhost:65530/synthetic?text={{speakText}}").Voices.Single();
        var voices = System.Text.Json.JsonSerializer.SerializeToNode(new[] { voice })!;
        var bundle = new JsonObject
        {
            ["sources"] = new JsonArray(source.DeepClone()),
            ["voices"] = voices,
            ["voiceURI"] = voice.Id
        };
        await File.WriteAllTextAsync(profilePath, bundle.ToJsonString());

        var first = new AppStore(Path.Combine(store.Root, "first-install"), profilePath);
        var reopened = new AppStore(first.Root, profilePath);
        check(JsonNode.DeepEquals(reopened.Sources.Single(), source) &&
              reopened.Voices.Load().Single().Id == voice.Id &&
              reopened.Settings["tts"].S("voiceURI") == voice.Id,
            "a new installation persists its supplied sources, voices and selection");

        reopened.Sources[0]!["enabled"] = false;
        reopened.Settings["tts"]!["voiceURI"] = "";
        var custom = HttpVoice.Parse("http://localhost:65530/existing?text={{speakText}}").Voices.Single();
        await reopened.Voices.SaveAsync([custom]);
        await reopened.SaveAsync();
        var existing = new AppStore(first.Root, profilePath);
        check(existing.Sources.Count == 1 && !existing.Sources[0].B("enabled", true) &&
              existing.Voices.Load().Single().Id == custom.Id && existing.Settings["tts"].S("voiceURI") == "",
            "starter profiles do not modify an existing source, voice library or selection");

        existing.Sources.Clear();
        await existing.SaveAsync();
        check(new AppStore(first.Root, profilePath).Sources.Count == 0,
            "deleted starter sources do not return after restart");

        var voiceOnly = Path.Combine(store.Root, "only-existing-voices");
        Directory.CreateDirectory(voiceOnly);
        await new HttpVoiceLibrary(voiceOnly).SaveAsync([custom]);
        var merged = new AppStore(voiceOnly, profilePath);
        check(merged.Sources.Count == 1 && merged.Voices.Load().Single().Id == custom.Id &&
              merged.Settings["tts"].S("voiceURI") == "",
            "starter sources can initialize without replacing a standalone voice library");

        var oldSource = source.Copy();
        oldSource["ruleSearch"] = new JsonObject { ["name"] = "我的规则" };
        oldSource["enabled"] = false;
        var another = SourceImport.Normalize(new() { ["name"] = "新增样例", ["url"] = "https://example.invalid" });
        bundle["sources"] = new JsonArray(source.DeepClone(), another.DeepClone(), another.DeepClone());
        bundle["voices"] = System.Text.Json.JsonSerializer.SerializeToNode(new[] { custom with { ContentType = "audio/wav" }, voice, voice });
        await File.WriteAllTextAsync(profilePath, bundle.ToJsonString());
        existing.Sources.Add(oldSource);
        existing.Books.Add(new JsonObject { ["id"] = "existing-book", ["name"] = "现有书架", ["sourceId"] = oldSource.S("id") });
        existing.Progress["existing-book"] = NewProgress(2, "第三章", .42);
        existing.State["bookmarks"]!.AsArray().Add(new JsonObject { ["bookId"] = "existing-book", ["ci"] = 2 });
        existing.Settings["tts"]!["voiceURI"] = custom.Id;
        await existing.SaveAsync();
        var before = existing.State.Copy();
        check(await existing.AddStarterProfilesAsync() == (1, 1), "supplement adds one missing source and voice and skips all duplicates");
        var supplemented = new AppStore(existing.Root, profilePath);
        var after = supplemented.State.Copy();
        check(supplemented.Sources.Count == 2 && JsonNode.DeepEquals(supplemented.Sources[0], oldSource) &&
              supplemented.Voices.Load() is [var kept, var added] && kept.Id == custom.Id &&
              kept.ContentType == custom.ContentType && added.Id == voice.Id,
            "supplement preserves source rules and enabled state and keeps the original voice configuration");
        before.Remove("sources");
        after.Remove("sources");
        check(JsonNode.DeepEquals(before, after), "supplement leaves the bookshelf, progress, bookmarks and active voice unchanged");
        var savedState = await File.ReadAllTextAsync(Path.Combine(existing.Root, "data.json"));
        var savedVoices = await File.ReadAllTextAsync(existing.Voices.FilePath);
        check(await existing.AddStarterProfilesAsync() == (0, 0) &&
              await File.ReadAllTextAsync(Path.Combine(existing.Root, "data.json")) == savedState &&
              await File.ReadAllTextAsync(existing.Voices.FilePath) == savedVoices,
            "repeating supplement is a no-op");

        var failed = new AppStore(Path.Combine(store.Root, "preset-write-failure"), Path.Combine(store.Root, "none.json"));
        await failed.SaveAsync();
        Directory.CreateDirectory(Path.Combine(failed.Root, "data.json.tmp"));
        failed = new AppStore(failed.Root, profilePath);
        var rejected = false;
        try { await failed.AddStarterProfilesAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { rejected = true; }
        check(rejected && failed.Sources.Count == 0 && failed.Voices.Load().Count == 0,
            "supplement rolls back newly saved voices when source persistence fails");
    }

    private async Task TestDirectoryReviewAsync(JsonObject book, Action<bool, string> check)
    {
        var id = book.S("id");
        ShowDirectory();
        var pane = readerSplit!.Pane;
        await WaitForAsync(() => Task.FromResult(VisualChildren<TextBox>(pane).Any(box => box.PlaceholderText == "搜索章名或章号")));
        var query = VisualChildren<TextBox>(pane).Single(box => box.PlaceholderText == "搜索章名或章号");
        var toc = VisualChildren<ListView>(pane).Single(list => list.Items.OfType<DirectoryChapter>().Any());
        bool OnlyChapter(int index) => toc.Items.Count == 1 && toc.Items[0] is DirectoryChapter row && row.Index == index;
        query.Text = "2";
        await WaitForAsync(() => Task.FromResult(OnlyChapter(1)));
        query.Text = "山路";
        await WaitForAsync(() => Task.FromResult(OnlyChapter(0)));
        check(true, "directory filters by chapter title and Arabic numbers in Chinese chapter titles");
        readerSplit.IsPaneOpen = false;

        await CaptureReadingPositionAsync();
        await FlushReadingProgressAsync();
        var saved = store.Progress[id]!.AsObject().Copy();
        await ReviewChapterAsync(readerChapters[1]);
        await FlushReadingProgressAsync();
        check(readingIndex == 1 && reviewOrigin is not null && JsonNode.DeepEquals(store.Progress[id], saved),
            "temporary chapter review leaves saved progress intact");
        await ReturnFromReviewAsync();
        await WaitForAsync(() => Task.FromResult(JsonNode.DeepEquals(readingAnchor, saved["anchor"])));
        check(readingIndex == 0 && reviewOrigin is null, "return from review restores the original chapter and paragraph anchor");

        await ReviewChapterAsync(readerChapters[1]);
        await CloseReaderAsync();
        check(JsonNode.DeepEquals(store.Progress[id], saved), "closing during review keeps the original saved position");
        await OpenReaderAsync(book);
        await ReviewChapterAsync(readerChapters[1]);
        await ContinueFromReviewAsync();
        check(reviewOrigin is null && store.Progress[id].I("ci") == 1, "continuing from review explicitly saves the new chapter");
        await ReadChapterAsync(0, saved.D("pct"), saved["anchor"] as JsonObject);
    }

    private async Task TestSourceSwitchDialogAsync(JsonObject book, JsonObject source, Action<bool, string> check)
    {
        var alternate = source.Copy();
        alternate["id"] = "switch-preview-test";
        alternate["name"] = "测试候选书源";
        store.Sources.Add(alternate);
        IEnumerable<ContentDialog> Dialogs() => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
            .Where(popup => popup.Child is not null).SelectMany(popup => VisualChildren<ContentDialog>(popup.Child));
        async Task<ContentDialog> FindDialogAsync(string title, string buttonText)
        {
            ContentDialog? dialog = null;
            await WaitForAsync(() => Task.FromResult((dialog = Dialogs().FirstOrDefault(item =>
                Equals(item.Title, title) && VisualChildren<Button>(item).Any(button => Equals(button.Content, buttonText)))) is not null));
            return dialog!;
        }
        static void Invoke(ContentDialog dialog, string caption)
        {
            var button = VisualChildren<Button>(dialog).Single(control => Equals(control.Content, caption));
            var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(button);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        }
        async Task OpenTrialAsync()
        {
            var picker = await FindDialogAsync("换源", "试读当前章");
            var list = VisualChildren<ListView>((UIElement)picker.Content).Single();
            SwitchHit? hit = null;
            await WaitForAsync(() => Task.FromResult((hit = list.Items.OfType<SwitchHit>().FirstOrDefault(item =>
                item.Data.S("sourceId") == alternate.S("id"))) is not null));
            list.SelectedItem = hit;
            Invoke(picker, "试读当前章");
        }
        try
        {
            var missing = book.Copy();
            missing["chapters"]![0]!["title"] = "第128章 归途";
            var attempt = SwitchSourceAsync(missing);
            await OpenTrialAsync();
            await WaitForAsync(() => Task.FromResult(Dialogs().Any(dialog => dialog.Content is UIElement content &&
                VisualChildren<TextBlock>(content).Any(block => block.Text.Contains("找不到对应章节", StringComparison.Ordinal)))));
            (await FindDialogAsync("换源", "试读当前章")).Hide();
            await attempt;
            check(missing.S("sourceId") == source.S("id"), "missing chapter stays in the source picker with an explanation");

            var editable = book.Copy();
            var change = SwitchSourceAsync(editable);
            await OpenTrialAsync();
            var trial = await FindDialogAsync("换源试读", "确认换源");
            check(editable.S("sourceId") == source.S("id"), "source stays unchanged while the matching chapter is on screen");
            Invoke(trial, "确认换源");
            await change;
            check(editable.S("sourceId") == alternate.S("id"), "source changes only after confirming the trial");
        }
        finally
        {
            foreach (var dialog in Dialogs().ToArray()) dialog.Hide();
            store.Sources.Remove(alternate);
        }
    }

    private async Task<string> ReaderGeometryAsync() => await readerWeb!.ExecuteScriptAsync("""
        (() => {
            const viewport = document.getElementById('viewport');
            const block = document.querySelector('.chapter h1').getBoundingClientRect();
            return [viewport.clientWidth, viewport.clientHeight, viewport.scrollTop, block.x, block.y];
        })()
        """);

    private async Task TestFeedbackReportAsync(Action<bool, string> check)
    {
        var folder = Path.Combine(store.Root, "feedback-fixture");
        Directory.CreateDirectory(folder);
        var fakeSecret = "https://example.invalid/secret-book?token=synthetic-secret";
        var fakePath = @"C:\Users\synthetic-user\private-book.epub";
        var stamp = $"{DateTimeOffset.Now:O}";
        check(FeedbackReport.Create(folder).Contains("运行日志暂无记录"), "feedback report handles missing logs");
        await File.WriteAllTextAsync(Path.Combine(folder, FeedbackReport.RuntimeLog),
            $"{stamp} System.IO.IOException: old entry\n" + new string('x', 65536) +
            $"\n{stamp} System.Net.Http.HttpRequestException: {fakeSecret}\n" +
            $"   at Reader.Read() in {fakePath}:line 1\n" +
            $"{stamp} System.Net.Http.HttpRequestException: {fakeSecret}\n" +
            $"{stamp} Private.Book.TitleException: {fakePath}\n");
        await File.WriteAllTextAsync(Path.Combine(folder, FeedbackReport.StartupLog),
            $"{stamp} System.IO.FileNotFoundException: {fakePath}\n");
        var report = FeedbackReport.Create(folder);
        check(report.Contains("网络请求 2 次") && report.Contains("其他错误 1 次") &&
            report.Contains("启动错误：文件缺失 1 次") && !report.Contains("文件或数据读写"),
            "feedback parses only the recent tail and reports both log sources");
        check(!report.Contains(fakeSecret) && !report.Contains(fakePath) && !report.Contains("Private.Book") &&
            !report.Contains("Reader.Read"), "feedback contains no raw log fields");
        var issue = FeedbackReport.Draft(false, report);
        var suggestion = FeedbackReport.Draft(true);
        check(issue.AbsolutePath.EndsWith("/issues/new") && Uri.UnescapeDataString(issue.Query).Contains(report) &&
            !Uri.UnescapeDataString(suggestion.Query).Contains("## 环境"), "only the bug draft carries diagnostics");
    }

    private async Task TestUpdateDownloadAsync(Action<bool, string> check)
    {
        var package = "portable archive"u8.ToArray();
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(package));
        var newer = new Version(Updates.CurrentVersion.Major, Updates.CurrentVersion.Minor, Updates.CurrentVersion.Build + 1);
        var name = $"Legado.UI3-v{newer}-win-x64.zip";
        var metadata = JsonNode.Parse($$"""
            {"tag_name":"v{{newer}}","assets":[{"name":"{{name}}","size":{{package.Length}},
            "digest":"sha256:{{digest}}","browser_download_url":"{{Updates.ReleasePage}}/download/v{{newer}}/{{name}}"}]}
            """);
        var release = Updates.Parse(metadata);
        check(release.Version == newer && release.Version > Updates.CurrentVersion && release.Size == package.Length,
            "update metadata accepts the official Windows x64 ZIP and compares versions");
        metadata!["assets"]![0]!["browser_download_url"] = "https://example.test/update.zip";
        var rejected = false;
        try { Updates.Parse(metadata); } catch (InvalidDataException) { rejected = true; }
        check(rejected, "update metadata rejects an asset outside the official repository");
        var hosts = new List<string>();
        using var client = new HttpClient(new UpdateTestHandler(uri =>
        {
            hosts.Add(uri.Host);
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(uri.Host == "github.com" ? package : new byte[package.Length]) };
        }));
        var path = Path.Combine(store.Root, release.FileName);
        await Updates.DownloadAsync(release, path, new Progress<string>(), CancellationToken.None, client);
        check(hosts.SequenceEqual(new[] { "gh-proxy.org", "ghfast.top", "github.com" }) &&
            (await File.ReadAllBytesAsync(path)).SequenceEqual(package) && !Directory.EnumerateFiles(store.Root, "*.part").Any(),
            "update download skips corrupted mirrors, verifies the GitHub fallback and removes temporary files");

        var fixtureRoot = Path.Combine(store.Root, "update-fixture");
        Directory.CreateDirectory(fixtureRoot);
        var marker = Path.Combine(fixtureRoot, "updates", "active.txt");
        async Task<string> StageFixtureAsync(bool traversal)
        {
            using var contents = new MemoryStream();
            using (var zip = new ZipArchive(contents, ZipArchiveMode.Create, leaveOpen: true))
            {
                zip.CreateEntryFromFile(Environment.ProcessPath!, "Legado.UI3.exe");
                foreach (var file in new[] { "App.xbf", "Legado.UI3.pri", "Legado.UI3.dll", "Assets/Legado.UI3.ico" })
                    zip.CreateEntry(file);
                if (traversal) zip.CreateEntry("../../escaped.txt");
            }
            var bytes = contents.ToArray();
            using var fixtureClient = new HttpClient(new UpdateTestHandler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
            var fixture = release with { Version = Updates.CurrentVersion, Size = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
            return await UpdateInstall.StageAsync(fixtureRoot, fixture, new Progress<string>(), CancellationToken.None, fixtureClient);
        }
        var staged = await StageFixtureAsync(traversal: false);
        check(File.Exists(staged) && !File.Exists(marker) && !Directory.EnumerateFiles(Path.GetDirectoryName(marker)!, "*.zip").Any(),
            "update staging verifies and extracts the package without activating it");
        UpdateInstall.Activate(fixtureRoot, staged);
        var active = await File.ReadAllTextAsync(marker);
        rejected = false;
        try { await StageFixtureAsync(traversal: true); } catch (IOException) { rejected = true; }
        check(rejected && await File.ReadAllTextAsync(marker) == active && !File.Exists(Path.Combine(fixtureRoot, "escaped.txt")),
            "a traversal package is rejected and leaves the last active version intact");
    }

    private sealed class UpdateTestHandler(Func<Uri, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handle(request.RequestUri!));
    }

    private async Task TestNetworkVoicesAsync(string baseUrl, Action<bool, string> check)
    {
        const string spoken = "朗读 & 试听😀";
        var edge = HttpVoice.EdgePresets(baseUrl + "/api/rap/");
        using var yunxi = edge[0].BuildRequest(spoken, 1, 1);
        using var xiaoxiao = edge[1].BuildRequest(spoken, 1.5, 1);
        var edgeText = "text=" + Uri.EscapeDataString(spoken);
        check(HttpVoice.EdgePresets(baseUrl).Select(voice => voice.Id).SequenceEqual(edge.Select(voice => voice.Id)) &&
            edge.All(voice => voice.HasRate && !voice.HasPitch) && yunxi.RequestUri?.AbsolutePath == "/api/rap" &&
            yunxi.Method == HttpMethod.Post && yunxi.Content!.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded" &&
            await yunxi.Content.ReadAsStringAsync() == edgeText + "&rate=25&voice=zh-CN-YunxiNeural" &&
            await xiaoxiao.Content!.ReadAsStringAsync() == edgeText + "&rate=75&voice=zh-CN-XiaoxiaoNeural",
            "Edge TTS presets normalize the service address and send the expected voice, rate and form text");
        var (direct, rejected) = HttpVoice.Parse(baseUrl + "/tts.wav?text={{speakText}}");
        check(direct.Count == 1 && rejected.Count == 0, "direct network voice URL imports");
        var legacy = new JsonObject
        {
            ["name"] = "Legado 表单",
            ["url"] = baseUrl + "/tts.wav,{\"method\":\"POST\",\"body\":\"tex={{java.encodeURI(java.encodeURI(speakText))}}&spd={{String((speakSpeed+5)/10+4)}}\"}",
            ["contentType"] = "audio/wav"
        };
        var invalid = new JsonObject { ["name"] = "不支持的脚本", ["url"] = "@js:loadSomething(speakText)" };
        var (batch, skipped) = HttpVoice.Parse(J.Array([legacy, invalid]).ToJsonString());
        using var post = batch.Single().BuildRequest(spoken, 1, 1);
        var expected = "tex=" + Uri.EscapeDataString(Uri.EscapeDataString(spoken)) + "&spd=6.5";
        check(await post.Content!.ReadAsStringAsync() == expected && skipped.Count == 1 && post.Method == HttpMethod.Post,
            "Legado POST templates encode text and reject JavaScript");
        var native = new JsonObject
        {
            ["name"] = "JSON 接口", ["url"] = baseUrl + "/tts.wav", ["method"] = "POST",
            ["body"] = new JsonObject { ["input"] = "{{speakText}}", ["speed"] = "{{rate}}" }
        };
        using var json = HttpVoice.Parse(native.ToJsonString()).Voices.Single().BuildRequest("引号\"\n换行", 1.25, 1);
        var rendered = JsonNode.Parse(await json.Content!.ReadAsStringAsync());
        check(rendered.S("input") == "引号\"\n换行" && rendered.D("speed") == 1.25, "JSON voice safely escapes text and preserves numeric rates");
        await voiceLibrary.SaveAsync(direct);
        var preferences = store.Settings["tts"]!.AsObject();
        preferences["voiceURI"] = direct[0].Id;
        try
        {
            var selected = SelectedHttpVoice()!;
            var audio = await selected.SynthesizeAsync(spoken, 1, 1, CancellationToken.None);
            check(audio.Mime == "audio/wav" && audio.Bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8), "selected voice receives audio over HTTP");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var playback = new SpeechPlayback();
            playback.SetTimeout(TimeSpan.FromSeconds(12));
            playback.Player.Volume = 0;
            await SpeakAsync(null, selected, playback, spoken);
            check(true, "custom network audio plays through the native reader");
            bool redirected = false;
            try { await (selected with { Url = baseUrl + "/tts-redirect?text={{speakText}}" }).SynthesizeAsync(spoken, 1, 1, timeout.Token); }
            catch (IOException e) when (e.Message.Contains("307")) { redirected = true; }
            check(redirected, "network voice does not follow redirects with reading text");
        }
        finally { preferences["voiceURI"] = ""; }
        await TestVoicePickerAsync(direct.Single(), check);
        var retired = AppStore.Prepare(JsonNode.Parse("""{"version":3,"settings":{"theme":"paper"}}""")!.AsObject());
        var manual = AppStore.Prepare(JsonNode.Parse("""{"version":4,"settings":{"theme":"paper"}}""")!.AsObject());
        check(retired["settings"].S("theme") == "auto" && manual["settings"].S("theme") == "paper",
            "upgrading default paper switches to automatic while new manual choices persist");
    }

    private async Task TestNarrationControlsAsync(JsonObject book, string baseUrl, Action<bool, string> check)
    {
        var mode = store.Settings.S("pageMode");
        var preferences = store.Settings["tts"]!.AsObject();
        var voiceId = preferences.S("voiceURI");
        var savedVoices = voiceLibrary.Load();
        var network = HttpVoice.Parse(baseUrl + "/reader-tts.wav?text={{speakText}}").Voices.Single();
        await voiceLibrary.SaveAsync([network]);
        store.Settings["pageMode"] = "scroll";
        try
        {
            await OpenReaderAsync(book, 0);
            foreach (var voice in new[] { "", network.Id })
            {
                var system = voice.Length == 0;
                var name = system ? "system" : "network";
                preferences["voiceURI"] = voice;
                await ReadChapterAsync(0);
                await readerWeb!.ExecuteScriptAsync("""
                    (() => {
                        const paragraph = document.querySelector('p[data-index="44"]');
                        paragraph.scrollIntoView({ block:'center' });
                        const bounds = paragraph.getBoundingClientRect();
                        paragraph.dispatchEvent(new MouseEvent('contextmenu', {
                            bubbles:true, cancelable:true, clientX:bounds.left + 8, clientY:innerHeight / 2
                        }));
                    })()
                    """);
                MenuFlyoutItem? item = null;
                await WaitForAsync(() => Task.FromResult((item = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                    .Where(popup => popup.Child is not null).SelectMany(popup => VisualChildren<MenuFlyoutItem>(popup.Child))
                    .FirstOrDefault(action => action.Text == "从这段开始")) is not null));
                var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(item!);
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                await WaitForAsync(() => Task.FromResult(speech is not null &&
                    speech.Player.PlaybackSession.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing &&
                    speech.Player.PlaybackSession.Position >= TimeSpan.FromMilliseconds(125)));
                var current = speech!;
                current.Player.Volume = 0;
                var clip = current.Player.Source;
                check(await readerWeb.ExecuteScriptAsync("document.querySelector('.speaking')?.dataset.index") == "\"44\"",
                    $"{name} narration starts at the paragraph chosen in the reader context menu");

                InvokeSearchShelfButton(readerSpeech!);
                await WaitForAsync(() => Task.FromResult(current.IsPaused &&
                    current.Player.PlaybackSession.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Paused));
                var pausedAt = current.Player.PlaybackSession.Position;
                await readerWeb.ExecuteScriptAsync("""document.querySelector('p[data-index="75"]').scrollIntoView()""");
                await Task.Delay(280);
                check(readerSpeech!.Content is "继续朗读" && readerSpeechToggle!.Content is "继续朗读" &&
                    ReferenceEquals(current, speech) && ReferenceEquals(clip, current.Player.Source) &&
                    (current.Player.PlaybackSession.Position - pausedAt).Duration() < TimeSpan.FromMilliseconds(45),
                    $"{name} narration pauses without losing its audio position when the reader scrolls");

                InvokeSearchShelfButton(readerSpeech);
                await WaitForAsync(() => Task.FromResult(current.Player.PlaybackSession.Position > pausedAt + TimeSpan.FromMilliseconds(100)));
                check(ReferenceEquals(current, speech) && ReferenceEquals(clip, current.Player.Source) &&
                    readerSpeech.Content is "暂停朗读" &&
                    await readerWeb.ExecuteScriptAsync("document.querySelector('.speaking')?.dataset.index") == "\"44\"",
                    $"{name} narration resumes the same audio and paragraph");

                await ToggleSpeechAsync();
                await ReadChapterAsync(1);
                check(speech is null && readerSpeech.Content is "朗读" && readerSpeechStopMenu?.IsEnabled == false &&
                    readerSpeechStop?.IsEnabled == false,
                    $"manual chapter changes stop {name} narration even while paused");
            }
        }
        finally
        {
            if (readerBook is not null) await CloseReaderAsync();
            preferences["voiceURI"] = voiceId;
            store.Settings["pageMode"] = mode;
            await voiceLibrary.SaveAsync(savedVoices);
        }
    }

    private async Task TestVoicePickerAsync(HttpVoice sample, Action<bool, string> check)
    {
        var voices = Enumerable.Range(1, 84).Select(i => sample with { Name = $"测试音色 {i:D3}" }).ToArray();
        await voiceLibrary.SaveAsync(voices);
        var preferences = store.Settings["tts"]!.AsObject();
        SelectPage("settings");
        DropDownButton? button = null;
        await WaitForAsync(() => Task.FromResult((button = VisualChildren<DropDownButton>((Microsoft.UI.Xaml.DependencyObject)page.Content)
            .FirstOrDefault(item => item.IsLoaded &&
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(item).StartsWith("选择音色", StringComparison.Ordinal))) is not null));
        var picker = (Flyout)button!.Flyout;
        var remove = VisualChildren<Button>((Microsoft.UI.Xaml.DependencyObject)page.Content)
            .Single(item => item.Content is "批量删除音色");
        check(remove.Visibility == Microsoft.UI.Xaml.Visibility.Visible, "batch voice deletion is available while using the system default");
        static void Invoke(Control control)
        {
            var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(control);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        }
        async Task<ContentDialog> ConfirmDeleteAsync()
        {
            Invoke(remove);
            ContentDialog? dialog = null;
            await WaitForAsync(() => Task.FromResult((dialog = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                .Where(popup => popup.Child is not null).SelectMany(popup => VisualChildren<ContentDialog>(popup.Child))
                .FirstOrDefault(item => item.Title is "批量删除音色" && VisualChildren<Button>(item).Any(child => child.Content is "删除"))) is not null));
            return dialog!;
        }
        void SelectVoices(ContentDialog dialog, params HttpVoice[] selected)
        {
            var list = (ListView)dialog.Content;
            foreach (var voice in selected)
                list.SelectedItems.Add(list.Items.Cast<HttpVoice>().Single(item => item.Id == voice.Id));
        }
        try
        {
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            picker.Opened += (_, _) => opened.TrySetResult();
            picker.ShowAt(button);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var list = VisualChildren<ListView>(picker.Content).Single();
            await WaitForAsync(() => Task.FromResult(list.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: >= 0 }));
            var panel = (ItemsStackPanel)list.ItemsPanelRoot;
            var scroll = VisualChildren<ScrollViewer>(list).First();
            scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
            await WaitForAsync(() => Task.FromResult(panel.LastVisibleIndex == list.Items.Count - 1));
            check(list.Items.Count >= 85 && VisualChildren<ListViewItem>(list).Count() < list.Items.Count && preferences.S("voiceURI") == "",
                "voice picker scrolls to the last of 84 imported voices without selecting or instantiating the full list");
            var filter = VisualChildren<TextBox>(picker.Content).Single();
            filter.Text = "测试音色 084";
            await WaitForAsync(() => Task.FromResult(list.Items.Count == 1 && list.ContainerFromIndex(0) is ListViewItem));
            check(list.Items[0] is SpeechVoiceOption choice && choice.Id == voices[^1].Id && preferences.S("voiceURI") == "",
                "voice filtering preserves the saved selection until the user chooses a row");
            Invoke((ListViewItem)list.ContainerFromIndex(0));
            await WaitForAsync(() => Task.FromResult(!picker.IsOpen && preferences.S("voiceURI") == voices[^1].Id &&
                remove.Visibility == Microsoft.UI.Xaml.Visibility.Visible));
            check(((Microsoft.UI.Xaml.Controls.TextBlock)button.Content).Text.Contains("测试音色 084"), "chosen network voice is saved and shown on the button");
            var dialog = await ConfirmDeleteAsync();
            check(dialog.Content is ListView { SelectionMode: ListViewSelectionMode.Multiple } batch &&
                batch.Items.Count == voices.Length && batch.Items.OfType<HttpVoice>().Count() == voices.Length && !dialog.IsPrimaryButtonEnabled,
                "batch deletion lists imported voices only and requires a selection");
            SelectVoices(dialog, voices[0], voices[^1]);
            dialog.Hide();
            await WaitForAsync(() => Task.FromResult(remove.IsEnabled));
            check(voiceLibrary.Load().Count == voices.Length && preferences.S("voiceURI") == voices[^1].Id,
                "canceling voice deletion preserves the current voice and library");
            dialog = await ConfirmDeleteAsync();
            SelectVoices(dialog, voices[0], voices[1]);
            await WaitForAsync(() => Task.FromResult(VisualChildren<Button>(dialog).Any(child => child.Content is "删除 2 个音色" && child.IsEnabled)));
            Invoke(VisualChildren<Button>(dialog).Single(child => child.Content is "删除 2 个音色"));
            await WaitForAsync(() => Task.FromResult(remove.IsEnabled && voiceLibrary.Load().Count == voices.Length - 2));
            check(voiceLibrary.Load().Select(voice => voice.Id).SequenceEqual(voices[2..].Select(voice => voice.Id)) &&
                preferences.S("voiceURI") == voices[^1].Id, "batch deletion removes only selected voices and retains the active voice when unchecked");
            dialog = await ConfirmDeleteAsync();
            SelectVoices(dialog, voices[2], voices[^1]);
            await WaitForAsync(() => Task.FromResult(VisualChildren<Button>(dialog).Any(child => child.Content is "删除 2 个音色" && child.IsEnabled)));
            Invoke(VisualChildren<Button>(dialog).Single(child => child.Content is "删除 2 个音色"));
            await WaitForAsync(() => Task.FromResult(remove.IsEnabled && voiceLibrary.Load().Count == voices.Length - 4));
            var persisted = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(store.Root, "data.json")));
            check(voiceLibrary.Load().Select(voice => voice.Id).SequenceEqual(voices[3..^1].Select(voice => voice.Id)) &&
                preferences.S("voiceURI") == "" && persisted?["settings"]?["tts"].S("voiceURI") == "" &&
                ((Microsoft.UI.Xaml.Controls.TextBlock)button.Content).Text == "系统默认",
                "batch deleting the active voice persists the removals and restores the system default");
        }
        finally
        {
            picker.Hide();
            SelectPage("shelf");
            preferences["voiceURI"] = "";
            await voiceLibrary.SaveAsync([sample]);
        }
    }

    private static async Task ServeSmokePagesAsync(System.Net.Sockets.TcpListener server, CancellationToken token,
        System.Collections.Concurrent.ConcurrentDictionary<int, int> webVisits)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await server.AcceptTcpClientAsync(token);
                await using var wire = client.GetStream();
                using var request = new StreamReader(wire, Encoding.ASCII, leaveOpen: true);
                var line = await request.ReadLineAsync(token) ?? "";
                bool nativeRequest = false;
                while (await request.ReadLineAsync(token) is { Length: > 0 } header)
                    nativeRequest |= header.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase) && header.Contains("Legado.UI3");
                var path = line.Split(' ').ElementAtOrDefault(1) ?? "/";
                if (nativeRequest && path.StartsWith("/browser-only/") && int.TryParse(path.Split('/')[2], out var tlsPort))
                {
                    await wire.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 302 Found\r\nLocation: https://127.0.0.1:{tlsPort}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
                    continue;
                }
                if (path.StartsWith("/diagnostic-search-error?"))
                {
                    await wire.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                    continue;
                }
                if (path.StartsWith("/tts-redirect?"))
                {
                    await wire.WriteAsync("HTTP/1.1 307 Temporary Redirect\r\nLocation: /tts.wav\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                    continue;
                }
                var pauseFixture = path.StartsWith("/reader-tts.wav?text=");
                if (pauseFixture || path == "/tts.wav?text=" + Uri.EscapeDataString("朗读 & 试听😀") ||
                    path.StartsWith("/dynamic-tts.wav?text=" + Uri.EscapeDataString("网页正常加载的章节正文")))
                {
                    using var wave = new MemoryStream();
                    using (var writer = new BinaryWriter(wave, Encoding.ASCII, leaveOpen: true))
                    {
                        int frames = pauseFixture ? 48000 : 3200;
                        writer.Write("RIFF"u8); writer.Write(36 + frames * 2); writer.Write("WAVEfmt "u8); writer.Write(16);
                        writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
                        writer.Write("data"u8); writer.Write(frames * 2); writer.Write(new byte[frames * 2]);
                    }
                    await wire.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: {wave.Length}\r\nConnection: close\r\n\r\n"), token);
                    await wire.WriteAsync(wave.ToArray(), token);
                    continue;
                }
                var chapterNumber = path.StartsWith("/web-chapter/") && int.TryParse(path[13..], out var number) ? number : 0;
                if (chapterNumber > 0) webVisits.AddOrUpdate(chapterNumber, 1, (_, count) => count + 1);
                var page = chapterNumber > 0 ? $$"""
                    <h1>第{{chapterNumber}}章 动态章节测试</h1>
                    <nav hidden><a href="/web-chapter/{{chapterNumber - 1}}" rel="prev">上一章</a><a href="/web-chapter/{{chapterNumber + 1}}" rel="next">下一章</a></nav>
                    <article id="reading"><div role="status">正文加载中...</div></article>
                    <div hidden><h3>此章为VIP章节，需要订阅后才能继续阅读</h3></div>
                    <script>
                    const reading = document.querySelector('#reading');
                    if ({{chapterNumber}} < 70 && document.cookie.includes('web_fixture=1')) {
                        setTimeout(() => {
                            reading.innerHTML = '<p style="opacity:0">不可见测试正文</p>' +
                                '<div class="reader-toolbar"><span>字体大小面板</span>宋体 20px</div>' +
                                '<p>网页正常加载的章节正文。这是公开样例，用于验证书架打开网页后的正文显示。</p>'.repeat(40);
                        }, {{chapterNumber}} === 69 ? 450 : 0);
                    } else {
                        reading.hidden = true;
                        reading.nextElementSibling.hidden = false;
                    }
                    </script>
                    """ :
                    path.StartsWith("/paged-book/catalog") ? PagedWebDirectory(path) :
                    path.StartsWith("/paged-book/chapters/") ? PagedWebChapter(path) :
                    path.StartsWith("/paged-rendered/") ? PagedRenderedChapter(path) :
                    path.StartsWith("/browser-only/") ? BrowserOnlyBookPage(path) :
                    path.StartsWith("/rank?") ? "<div class='rank'><a href='/book'>" + (path.Contains("other=1") ? "另一榜单" : path.Contains("page=2") ? "第二页首位" : "点击首位") +
                    "</a><img src='/cover.jpg'></div><div class='rank'><a href='/book-two'>" + (path.Contains("page=2") ? "第二页次位" : "点击次位") + "</a></div>" +
                    (path.Contains("page=1") ? "<div class='rank'><a href='/book-three'>点击第三位</a></div><div class='rank'><a href='/book-four'>点击第四位</a></div>" : "") :
                    path.StartsWith("/diagnostic-no-results?") ? "<p>没有匹配书籍</p>" :
                    path.StartsWith("/diagnostic-toc-search?") ? "<div class='result'><a href='/diagnostic-empty-toc'>纸上旅程</a></div>" :
                    path.StartsWith("/diagnostic-content-search?") ? "<div class='result'><a href='/diagnostic-content-book'>纸上旅程</a></div>" :
                    path == "/diagnostic-empty-toc" ? "<h1>纸上旅程</h1>" :
                    path == "/diagnostic-content-book" ? "<h1>纸上旅程</h1><div id='list'>" +
                        string.Concat(Enumerable.Range(1, 5).Select(i => $"<a href='/diagnostic-blocked/{i}'>第{i}章 山路</a>")) + "</div>" :
                    path.StartsWith("/diagnostic-blocked/") ? "<title>安全验证</title><p>请完成人机验证</p>" :
                    path.StartsWith("/search") ? "<div class='result'><a href='/book'>纸上旅程</a></div>" :
                    path.StartsWith("/chapter") ? "<article><p>" + string.Concat(Enumerable.Repeat("样例章节正文按原来的顺序显示。", 80)) + "</p></article>" :
                    "<h1>纸上旅程</h1><div id='list'><a href='/chapter/1'>第一章 山路</a><a href='/chapter/2'>第二章 灯火</a>" +
                    "<a href='/chapter/3'>第三章 清晨</a><a href='/chapter/4'>第四章 垂柳</a><a href='/chapter/5'>第五章 归途</a></div>";
                var host = ((IPEndPoint)server.LocalEndpoint).Port;
                var body = path == "/script-url" ? $"http://127.0.0.1:{host}/search?q=%E7%BA%B8" : "<html><meta charset='utf-8'><body>" + page + "</body></html>";
                var bytes = Encoding.UTF8.GetBytes(body);
                try
                {
                    await wire.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), token);
                    await wire.WriteAsync(bytes, token);
                }
                catch (IOException e) when (e.InnerException is System.Net.Sockets.SocketException socket &&
                    socket.SocketErrorCode is System.Net.Sockets.SocketError.ConnectionAborted or System.Net.Sockets.SocketError.ConnectionReset)
                {
                    // Navigating away can cancel pending page assets.
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (System.Net.Sockets.SocketException) when (token.IsCancellationRequested) { }
    }
}
