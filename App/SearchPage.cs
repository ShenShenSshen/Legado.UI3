using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Legado.UI3.Core;
using Windows.System;

namespace Legado.UI3;

public sealed partial class MainWindow
{
    private readonly ObservableCollection<SearchResult> searchResults = [];
    private readonly Dictionary<(string Name, string Author, string Source, string Url), SearchResult> searchByBook = [];
    private string searchKeyword = "";
    private bool startSearchOnOpen;
    private bool focusSearchOnOpen;
    private CancellationTokenSource? currentSearch;

    private FrameworkElement SearchPage()
    {
        var mode = Ui.Combo(["书源", "网页"], store.Settings.S("searchMode") == "web" ? 1 : 0);
        var webEngine = Ui.Combo(["必应", "百度", "搜狗", "360"], Math.Clamp(store.Settings.I("searchEngine"), 0, 3));
        var query = new TextBox { Text = searchKeyword, PlaceholderText = "书名或作者" };
        var status = Ui.Text("", 13, true);
        var run = new Button { Content = "搜索", Style = (Style)Application.Current.Resources["LegadoPrimaryButtonStyle"] };
        var stop = Button("停止", () => currentSearch?.Cancel());
        stop.Visibility = Visibility.Collapsed;
        var list = new ListView
        {
            ItemsSource = searchResults, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = Ui.Template("""
                <Grid Padding="8,10" ColumnSpacing="12">
                  <Grid.ColumnDefinitions><ColumnDefinition Width="52"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                  <Border Background="{Binding CoverTint}" CornerRadius="5" Height="74">
                    <Grid>
                      <Border Margin="4,0,0,0" BorderBrush="#45FFFFFF" BorderThickness="1,0,0,0"/>
                      <TextBlock Text="{Binding Name}" Margin="9,9,5,4" FontFamily="SimSun" FontSize="12" Foreground="#FFFFF5DF"
                                 TextWrapping="Wrap" MaxLines="3" TextTrimming="CharacterEllipsis" AutomationProperties.AccessibilityView="Raw"/>
                      <Image Source="{Binding Cover}" Stretch="UniformToFill"/>
                    </Grid>
                  </Border>
                  <StackPanel Grid.Column="1" Spacing="4" VerticalAlignment="Center">
                    <TextBlock Text="{Binding Name}" FontWeight="SemiBold" TextTrimming="CharacterEllipsis"/>
                    <TextBlock Text="{Binding Detail}" Foreground="{ThemeResource TextFillColorSecondaryBrush}" FontSize="13" TextWrapping="Wrap" MaxLines="2" TextTrimming="CharacterEllipsis"/>
                  </StackPanel>
                </Grid>
                """)
        };
        AutomationProperties.SetName(list, "搜索结果");
        list.ContainerContentChanging += (_, e) =>
        {
            if (e.InRecycleQueue || e.Item is not SearchResult result) return;
            if (result.Hits[0].S("kind") != "web") { e.ItemContainer.ContextFlyout = null; return; }
            var menu = new MenuFlyout();
            AddMenuAction(menu, "打开网页", () => OpenWebPageAsync(Network.WebUri(result.Hits[0].S("bookUrl"))));
            e.ItemContainer.ContextFlyout = menu;
        };

        void UpdateMode()
        {
            webEngine.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            query.PlaceholderText = mode.SelectedIndex == 1 ? "书名、作者或网页链接" : "书名或作者";
        }
        mode.SelectionChanged += (_, _) =>
        {
            currentSearch?.Cancel();
            searchResults.Clear();
            searchByBook.Clear();
            status.Text = "";
            store.Settings["searchMode"] = mode.SelectedIndex == 1 ? "web" : "src";
            SaveSoon();
            UpdateMode();
        };
        webEngine.SelectionChanged += (_, _) => { store.Settings["searchEngine"] = webEngine.SelectedIndex; SaveSoon(); };
        UpdateMode();
        async Task SearchNow()
        {
            searchKeyword = query.Text.Trim();
            if (searchKeyword == "") { query.Focus(FocusState.Programmatic); return; }
            currentSearch?.Cancel();
            using var cancellation = new CancellationTokenSource();
            currentSearch = cancellation;
            var token = cancellation.Token;
            stop.Visibility = Visibility.Visible;
            status.Text = "正在搜索…";
            searchResults.Clear();
            searchByBook.Clear();
            try
            {
                await initialization;
                var keyword = searchKeyword;
                if (mode.SelectedIndex == 1)
                {
                    if (keyword.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) keyword = "https://" + keyword;
                    if (Uri.TryCreate(keyword, UriKind.Absolute, out var target) && target.Scheme is "http" or "https")
                    {
                        await OpenWebPageAsync(Network.WebUri(target.AbsoluteUri));
                        return;
                    }
                    else
                    {
                        var prefix = new[] { "https://www.bing.com/search?q=", "https://www.baidu.com/s?wd=", "https://www.sogou.com/web?query=", "https://www.so.com/s?q=" }[Math.Clamp(webEngine.SelectedIndex, 0, 3)];
                        var groups = await engine.RunAsync("webSearch", new() { ["url"] = prefix + Uri.EscapeDataString(keyword), ["key"] = keyword }, token);
                        token.ThrowIfCancellationRequested();
                        foreach (var group in groups.Objects())
                            foreach (var site in group["sites"].Objects())
                                AddSearchHit(new() { ["name"] = group.S("name"), ["author"] = group.S("author"), ["bookUrl"] = site.S("url"), ["sourceName"] = site.S("label"), ["kind"] = "web" });
                    }
                }
                else
                {
                    var targets = SearchSources();
                    if (targets.Length == 0) { status.Text = "请先在「书源」中导入并启用可用书源"; return; }
                    int completed = 0;
                    var failures = await SearchAcrossAsync(targets, keyword, token, AddSearchHit, () => status.Text = $"已检索 {++completed} / {targets.Length} 个书源");
                    if (searchResults.Count == 0 && failures.Count == targets.Length)
                    {
                        status.Text = "书源请求失败：" + failures[0];
                        return;
                    }
                }
                status.Text = searchResults.Count == 0 ? "没有找到书籍" : $"{searchResults.Count} 本书";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { if (currentSearch == cancellation) status.Text = "已停止搜索"; }
            catch (Exception e) { if (!token.IsCancellationRequested) status.Text = e.Message; }
            finally { if (currentSearch == cancellation) { currentSearch = null; stop.Visibility = Visibility.Collapsed; } }
        }
        run.Click += (_, _) => _ = RunAsync(SearchNow);
        query.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; _ = RunAsync(SearchNow); } };
        if (startSearchOnOpen)
        {
            startSearchOnOpen = false;
            query.Loaded += (_, _) => _ = RunAsync(SearchNow);
        }
        if (focusSearchOnOpen)
        {
            focusSearchOnOpen = false;
            query.Loaded += (_, _) => query.Focus(FocusState.Programmatic);
        }
        var filter = Ui.Columns("Auto,Auto,*,Auto", mode, webEngine, query, Ui.Row(run, stop));
        query.VerticalAlignment = VerticalAlignment.Center;
        run.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(mode, "搜索范围");
        AutomationProperties.SetName(webEngine, "网页搜索引擎");
        var controls = Ui.Stack(filter, status);
        controls.Spacing = 6;
        status.Visibility = Visibility.Collapsed;
        status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        var layout = PageLayout(PageHeader("搜索"), controls, SearchDetails(list));
        layout.Unloaded += (_, _) => currentSearch?.Cancel();
        return layout;
    }

    private Grid SearchDetails(ListView results)
    {
        var title = Ui.Text("", 22);
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        title.MaxLines = 2;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var author = Ui.Text("", 13, true);
        var cover = new Image { Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
        var coverText = Ui.Text("", 17);
        coverText.FontFamily = new("SimSun");
        coverText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.FloralWhite);
        coverText.Margin = new(14, 15, 8, 6);
        coverText.VerticalAlignment = VerticalAlignment.Top;
        coverText.MaxLines = 4;
        coverText.TextTrimming = TextTrimming.CharacterEllipsis;
        var jacket = new Border
        {
            Width = 86, Height = 122, CornerRadius = new(6),
            Child = new Grid { Children = { coverText, cover } }
        };
        AutomationProperties.SetAccessibilityView(jacket, AccessibilityView.Raw);
        var close = new Button { Content = "关闭", VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(close, "关闭搜索详情");
        var origin = Ui.Text("", 13, true);
        origin.MaxLines = 1;
        origin.TextTrimming = TextTrimming.CharacterEllipsis;
        var choices = new ObservableCollection<SearchSourceChoice>();
        var sourceList = new ListView
        {
            ItemsSource = choices, SelectionMode = ListViewSelectionMode.Single, Visibility = Visibility.Collapsed,
            ItemTemplate = Ui.Template("""<TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis" Padding="0,2"/>""")
        };
        AutomationProperties.SetName(sourceList, "可选来源");
        var intro = Ui.Text("", 13, true);
        intro.MaxLines = 3;
        intro.TextTrimming = TextTrimming.CharacterEllipsis;
        var message = Ui.Text("", 13, true);
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var chapters = new ListView { SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(chapters, "来源目录");
        JsonObject? loadedBook = null;
        CancellationTokenSource? loading = null;
        SearchResult? active = null;
        bool wide = false, showing = false;
        var retry = new Button { Content = "重试" };
        retry.Visibility = Visibility.Collapsed;
        var webpage = ActionButton("打开网页", async () =>
        {
            if (sourceList.SelectedItem is SearchSourceChoice source)
                await OpenWebPageAsync(Network.WebUri(source.Hit.S("bookUrl")));
        });
        webpage.Visibility = Visibility.Collapsed;
        var trial = ActionButton("试读", async () =>
        {
            if (loadedBook is { } book) await OpenReaderAsync(book, Math.Max(0, chapters.SelectedIndex), 0, fromSearch: true);
        }, true);
        var add = ActionButton("加入书架", async () =>
        {
            if (loadedBook is { } book) await AddPreviewToShelfAsync(book);
        });
        trial.IsEnabled = add.IsEnabled = false;
        var directoryTab = new SelectorBarItem { Text = "章节目录" };
        var sourcesTab = new SelectorBarItem { Text = "可用来源" };
        var tabs = new SelectorBar { Items = { directoryTab, sourcesTab }, SelectedItem = directoryTab };
        tabs.SelectionChanged += (_, _) =>
        {
            var directory = tabs.SelectedItem == directoryTab;
            chapters.Visibility = directory ? Visibility.Visible : Visibility.Collapsed;
            sourceList.Visibility = directory ? Visibility.Collapsed : Visibility.Visible;
        };
        var metadata = Ui.Stack(title, author, origin, Ui.AdaptiveCommands(trial, add, webpage, retry));
        metadata.Spacing = 6;
        metadata.VerticalAlignment = VerticalAlignment.Center;
        var detailHeading = Ui.Columns("Auto,*,Auto", jacket, metadata, close);
        var lists = new Grid { Children = { chapters, sourceList } };
        var details = Ui.Rows("Auto,Auto,Auto,Auto,*", detailHeading, intro, tabs, message, lists);
        details.RowSpacing = 8;
        var panel = Ui.Panel(details);
        panel.Padding = new Thickness(14);
        var cardBackground = panel.Background;
        panel.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(panel, "搜索书籍详情");
        var layout = Ui.Columns("*,Auto", results, panel);
        layout.ColumnSpacing = 0;

        void Arrange()
        {
            wide = layout.ActualWidth >= 780;
            close.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumn(panel, wide ? 1 : 0);
            Grid.SetColumnSpan(panel, wide ? 1 : 2);
            panel.Width = wide ? Math.Clamp(layout.ActualWidth * .65, 440, layout.ActualWidth - 300) : double.NaN;
            panel.Background = wide ? cardBackground : Ui.Brush("SolidBackgroundFillColorBaseBrush");
            panel.Margin = wide ? new Thickness(12, 0, 0, 0) : new Thickness(0);
            panel.HorizontalAlignment = HorizontalAlignment.Stretch;
            panel.VerticalAlignment = wide ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
            panel.Height = wide ? double.NaN : Math.Max(120, Math.Min(490, layout.ActualHeight - 8));
            panel.Visibility = active is not null && (wide || showing) ? Visibility.Visible : Visibility.Collapsed;
        }
        void ShowDetail(bool show)
        {
            showing = show;
            Arrange();
            if (!show) results.Focus(FocusState.Programmatic);
        }
        void SyncSources(object? sender, PropertyChangedEventArgs args)
        {
            if (!ReferenceEquals(active, sender) || active is null) return;
            for (int i = choices.Count; i < active.Hits.Count; i++) choices.Add(new(active.Hits[i]));
            sourcesTab.Text = $"可用来源  {choices.Count}";
        }
        void SelectResult(SearchResult? result)
        {
            if (ReferenceEquals(active, result)) { if (result is not null) ShowDetail(true); return; }
            if (active is not null) active.PropertyChanged -= SyncSources;
            active = result;
            loading?.Cancel();
            loadedBook = null;
            sourceList.SelectedIndex = -1;
            choices.Clear();
            if (result is not null)
            {
                tabs.SelectedItem = directoryTab;
                jacket.Background = result.CoverTint;
                coverText.Text = title.Text = result.Name;
                author.Text = result.Hits[0].S("author", "作者未知");
                cover.Source = result.Cover is { } address ? new BitmapImage(new Uri(address)) { DecodePixelWidth = 172 } : null;
                cover.Visibility = cover.Source is null ? Visibility.Collapsed : Visibility.Visible;
                result.PropertyChanged += SyncSources;
                SyncSources(result, new(nameof(SearchResult.Detail)));
                sourceList.SelectedIndex = 0;
            }
            ShowDetail(result is not null);
        }
        async Task LoadSourceAsync(SearchSourceChoice source)
        {
            tabs.SelectedItem = directoryTab;
            loading?.Cancel();
            using var operation = new CancellationTokenSource();
            loading = operation;
            var token = operation.Token;
            loadedBook = null;
            chapters.ItemsSource = null;
            trial.IsEnabled = add.IsEnabled = false;
            origin.Text = source.Name;
            directoryTab.Text = "章节目录";
            intro.Text = source.Hit.S("intro").Trim();
            intro.Visibility = intro.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            message.Text = "正在载入目录…";
            retry.Visibility = Visibility.Collapsed;
            webpage.Visibility = source.Hit.S("kind") == "web" ? Visibility.Visible : Visibility.Collapsed;
            try
            {
                await initialization.WaitAsync(token);
                var book = await BuildOnlineBookAsync(source.Hit, cancellation: token);
                if (token.IsCancellationRequested || !ReferenceEquals(sourceList.SelectedItem, source)) return;
                loadedBook = book;
                intro.Text = book.S("intro").Trim();
                intro.Visibility = intro.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                var contents = book["chapters"].Objects().Select(chapter => chapter.S("title")).ToArray();
                chapters.ItemsSource = contents;
                chapters.SelectedIndex = contents.Length == 0 ? -1 : 0;
                directoryTab.Text = $"章节目录  {contents.Length}";
                message.Text = contents.Length == 0 ? "暂时无法获取目录" :
                    book.B("webTocPartial") ? "部分目录页未能加载" : "";
                trial.IsEnabled = contents.Length > 0;
                add.IsEnabled = true;
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                message.Text = "目录加载失败：" + error.Message;
                retry.Visibility = Visibility.Visible;
            }
            finally { if (ReferenceEquals(loading, operation)) loading = null; }
        }

        results.SelectionChanged += (_, _) => SelectResult(results.SelectedItem as SearchResult);
        results.ItemClick += (_, e) => SelectResult(e.ClickedItem as SearchResult);
        close.Click += (_, _) => ShowDetail(false);
        retry.Click += (_, _) => { if (sourceList.SelectedItem is SearchSourceChoice source) _ = LoadSourceAsync(source); };
        sourceList.SelectionChanged += (_, _) =>
        {
            if (sourceList.SelectedItem is SearchSourceChoice source) _ = LoadSourceAsync(source);
        };
        layout.SizeChanged += (_, _) => Arrange();
        layout.Unloaded += (_, _) =>
        {
            if (active is not null) active.PropertyChanged -= SyncSources;
            loading?.Cancel();
        };
        return layout;
    }

    private void AddSearchHit(JsonObject hit)
    {
        var author = BookAuthor(hit);
        var key = (BookIdentityText(hit.S("name")), author, author == "" ? hit.S("sourceId") : "", author == "" ? hit.S("bookUrl") : "");
        if (searchByBook.TryGetValue(key, out var match)) match.Add(hit);
        else
        {
            var result = new SearchResult(hit);
            searchByBook.Add(key, result);
            searchResults.Add(result);
        }
    }

    private static string BookIdentityText(string text) => text.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
    private static string BookAuthor(JsonObject book)
    {
        var author = BookIdentityText(book.S("author"));
        if (author.StartsWith("作者:", StringComparison.Ordinal)) author = author[3..].Trim();
        return author is "佚名" or "未知" or "未知作者" or "作者未知" or "不详" ? "" : author;
    }
    private static bool IsSwitchCandidate(JsonObject current, JsonObject candidate) =>
        BookIdentityText(current.S("name")) == BookIdentityText(candidate.S("name")) &&
        (BookAuthor(current) == "" || BookAuthor(candidate) == "" || BookAuthor(current) == BookAuthor(candidate));

    private JsonObject[] SearchSources(JsonObject? book = null)
    {
        var sourceId = book?.S("sourceId");
        var enabled = store.Sources.Objects().Where(s => s.B("enabled", true) && s.S("searchUrl") != "" && s.S("id") != sourceId).ToArray();
        var configured = book is null ? store.Settings.I("searchLimit", 40) : store.Settings.I("switchLimit", 24);
        var available = configured != 0 && enabled.Any(s => s.S("quality") != "dead")
            ? enabled.Where(s => s.S("quality") != "dead") : enabled;
        var used = store.Books.Objects().Select(b => b.S("sourceId")).ToHashSet();
        var ordered = available.OrderBy(s => used.Contains(s.S("id")) ? 1 : s.S("quality") switch
        {
            "great" or "ok" => 2, "dead" => 4, _ => 3
        });
        if (configured == 0) return ordered.ToArray();
        return ordered.Take(Math.Clamp(configured, 1, 120)).ToArray();
    }

    private async Task<List<string>> SearchAcrossAsync(JsonObject[] targets, string keyword, CancellationToken token, Action<JsonObject> onResult, Action onComplete)
    {
        int cursor = 0;
        var errors = new List<string>();
        async Task Worker()
        {
            while (cursor < targets.Length && !token.IsCancellationRequested)
            {
                var source = targets[cursor++];
                try
                {
                    var result = await engine.RunAsync("search", new() { ["source"] = source.DeepClone(), ["key"] = keyword, ["timeout"] = 9000 }, token);
                    if (token.IsCancellationRequested) return;
                    foreach (var hit in result.Objects()) onResult(hit);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception e) { errors.Add(source.S("name") + "：" + e.Message); }
                onComplete();
            }
        }
        int workers = Math.Min(targets.Length, Math.Clamp(store.Settings.I("maxConcurrent", 3), 1, 6));
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Worker()));
        token.ThrowIfCancellationRequested();
        return errors;
    }

    private async Task PreviewResultAsync(SearchResult group)
    {
        await initialization;
        var candidates = group.Hits.ToArray();
        JsonObject result = candidates[0];
        if (candidates.Length > 1)
        {
            var picker = Ui.Combo(candidates.Select(h => h.S("sourceName")), 0, 380);
            if (await DialogAsync("选择来源", picker, "查看") != ContentDialogResult.Primary) return;
            result = candidates[Math.Max(0, picker.SelectedIndex)];
        }
        var book = await BuildOnlineBookAsync(result);
        await ShowBookPreviewAsync(book);
    }

    private async Task ShowBookPreviewAsync(JsonObject book)
    {
        var contents = book["chapters"].Objects().Select(c => c.S("title")).ToArray();
        var chapters = new ListView { ItemsSource = contents, SelectionMode = ListViewSelectionMode.Single, SelectedIndex = contents.Length > 0 ? 0 : -1, Height = 220 };
        var details = Ui.Stack(Ui.Text(book.S("author", "佚名") + "  ·  " + book.S("sourceName"), 14, true));
        if (book.S("intro") is { Length: > 0 } intro) details.Children.Add(Ui.Text(intro.Length > 420 ? intro[..420] + "…" : intro, 13));
        if (book.B("webTocPartial")) details.Children.Add(Ui.Text($"已识别 {contents.Length} 章，部分目录页未能加载", 13, true));
        details.Children.Add(contents.Length > 0 ? chapters : Ui.Text("暂时无法获取目录", 14, true));
        details.MaxWidth = 520;
        var action = await DialogAsync(book.S("name"), Ui.Scroll(details), "加入书架", contents.Length > 0 ? "试读" : null);
        if (action == ContentDialogResult.Primary)
        {
            await AddPreviewToShelfAsync(book);
        }
        else if (action == ContentDialogResult.Secondary) await OpenReaderAsync(book, Math.Max(0, chapters.SelectedIndex), 0);
    }

    private async Task AddPreviewToShelfAsync(JsonObject book)
    {
        if (store.Books.Objects().Any(item => item.S("bookUrl") == book.S("bookUrl")))
        { ShowNotice("这本书已在书架"); return; }
        store.Books.Add(book);
        try { await store.SaveAsync(); }
        catch { store.Books.Remove(book); throw; }
        ShowNotice($"已加入《{book.S("name")}》");
    }

    private async Task<JsonObject> BuildOnlineBookAsync(JsonObject hit, JsonObject? inspected = null, CancellationToken cancellation = default)
    {
        var web = hit.S("kind") == "web";
        var book = new JsonObject
        {
            ["id"] = J.Id("O"), ["kind"] = web ? "web" : "online", ["name"] = hit.S("name"),
            ["author"] = hit.S("author"), ["sourceId"] = hit.S("sourceId"), ["sourceName"] = hit.S("sourceName"),
            ["bookUrl"] = hit.S("bookUrl"), ["intro"] = hit.S("intro"), ["cover"] = hit.S("coverUrl"),
            ["groupId"] = "g_default", ["createdAt"] = J.Now, ["updatedAt"] = J.Now, ["chapters"] = new JsonArray()
        };
        if (web && inspected is not null) ApplyWebRules(book, inspected, Network.WebUri(book.S("bookUrl")), book.S("bookUrl"));
        else await FetchTocAsync(book, cancellation);
        return book;
    }

    private JsonObject? SourceForBook(JsonObject book)
    {
        if (book.S("kind") is "web" or "comic")
        {
            var rules = book["webRule"] as JsonObject;
            var site = rules.S("siteUrl");
            if (site.Length == 0) site = Network.WebUri(book.S("bookUrl")).GetLeftPart(UriPartial.Authority);
            return new JsonObject
            {
                ["id"] = "__web", ["url"] = site, ["name"] = "网页抓取", ["headers"] = new JsonObject { ["Referer"] = site + "/" },
                ["ruleToc"] = rules?["toc"]?.DeepClone(), ["ruleContent"] = rules?["content"]?.DeepClone()
            };
        }
        var id = book.S("sourceId");
        var direct = store.Sources.Objects().FirstOrDefault(s => s.S("id") == id && id.Length > 0);
        if (direct is not null) return direct;
        var origin = book.S("origin", book.S("originRaw")).TrimEnd('/');
        var name = book.S("originName", book.S("sourceName"));
        return origin.Length > 0 ? store.Sources.Objects().FirstOrDefault(s => s.S("url").TrimEnd('/').Equals(origin, StringComparison.OrdinalIgnoreCase) && s.S("name") == name) : null;
    }

    private async Task<JsonArray> FetchTocAsync(JsonObject book, CancellationToken cancellation = default, bool useBrowser = false)
    {
        var url = Network.WebUri(book.S("bookUrl"));
        JsonArray chapters;
        if (book.S("kind") is "web" or "comic")
        {
            if (useBrowser)
            {
                var address = Uri.TryCreate(book.S("tocUrl"), UriKind.Absolute, out var known) &&
                    known.Scheme is "http" or "https" && known.UserInfo.Length == 0 && known.Host == url.Host ? known : url;
                var (loaded, inspected) = await InspectCatalogInBrowserAsync(address, cancellation);
                if (inspected.B("serp")) throw new IOException("请使用具体的书籍页面链接");
                return ApplyWebRules(book, inspected, url, loaded.AbsoluteUri);
            }
            var page = await engine.RunAsync("sniff", new() { ["url"] = url.AbsoluteUri }, cancellation);
            if (page.B("serp")) throw new IOException("请使用具体的书籍页面链接");
            var data = page?["d"] as JsonObject ?? throw new IOException("该页面无法读取");
            return ApplyWebRules(book, data, url, page.S("url", url.AbsoluteUri));
        }
        else
        {
            var source = SourceForBook(book) ?? throw new IOException("书源已移除或不可用，请换源");
            var request = new JsonObject { ["source"] = source.DeepClone(), ["url"] = url.AbsoluteUri, ["expect"] = book.I("total") };
            var selected = await engine.RunAsync("toc", request, cancellation);
            var preferred = book.S("tocUrl");
            if (Uri.TryCreate(preferred, UriKind.Absolute, out var preferredUri) && preferredUri != url && (selected?["chapters"] as JsonArray)?.Count < book.I("total"))
            {
                try
                {
                    request["url"] = preferredUri.AbsoluteUri;
                    var fallback = await engine.RunAsync("toc", request, cancellation);
                    if ((fallback?["chapters"] as JsonArray)?.Count > (selected?["chapters"] as JsonArray)?.Count) selected = fallback;
                }
                catch (IOException) { }
            }
            chapters = J.Array(selected?["chapters"].Objects() ?? []);
            IdentityDetails(book, selected?["info"]);
            book["tocUrl"] = selected.S("tocUrl", url.AbsoluteUri);
            book["origin"] = source.S("url");
            book["originName"] = source.S("name");
        }
        book["chapters"] = chapters;
        book["total"] = chapters.Count;
        book["updatedAt"] = J.Now;
        return chapters;
    }

    private static JsonArray ApplyWebRules(JsonObject book, JsonObject data, Uri url, string detectedUrl)
    {
        var info = data["info"];
        var toc = data["toc"];
        var content = data["content"];
        var chapters = J.Array(toc?["chapters"].Objects() ?? []);
        if (chapters.Count == 0 && (content is not null || data["comic"] is not null))
            chapters.Add(new JsonObject { ["url"] = detectedUrl, ["title"] = info.S("name", book.S("name")) });
        book["webRule"] = new JsonObject
        {
            ["siteUrl"] = url.GetLeftPart(UriPartial.Authority),
            ["toc"] = toc?["rule"]?.DeepClone(),
            ["content"] = new JsonObject { ["content"] = content.S("selector") }
        };
        IdentityDetails(book, info, replaceName: true);
        book["tocUrl"] = detectedUrl;
        book["webTocPartial"] = toc.B("partial");
        book["chapters"] = chapters;
        book["total"] = chapters.Count;
        book["updatedAt"] = J.Now;
        return chapters;
    }

    private static void IdentityDetails(JsonObject book, JsonNode? info, bool replaceName = false)
    {
        if (replaceName && info.S("name") is { Length: > 0 } name) book["name"] = name;
        if (info.S("author") is { Length: > 0 } author) book["author"] = author;
        if (info.S("intro") is { Length: > 0 } intro) book["intro"] = intro;
        if (info.S("coverUrl", info.S("cover")) is { Length: > 0 } cover) book["cover"] = cover;
    }

    private async Task<int> ChapterMatchAsync(JsonArray chapters, string title, int previous, int oldTotal)
    {
        if (chapters.Count == 0) return 0;
        var args = new JsonObject { ["chapters"] = new JsonArray(chapters.Objects().Select(c => (JsonNode?)JsonValue.Create(c.S("title"))).ToArray()), ["title"] = title, ["index"] = previous, ["previousTotal"] = oldTotal };
        var match = await engine.RunAsync("matchChapter", args);
        return Math.Clamp(match?.GetValue<int>() ?? previous, 0, chapters.Count - 1);
    }

    private async Task<JsonArray> RefreshTocAsync(JsonObject book, bool shelfCheck = false)
    {
        await initialization;
        var oldChapters = book["chapters"] as JsonArray;
        var oldTotal = book.I("total");
        var copy = book.Copy();
        var chapters = await FetchTocAsync(copy, useBrowser: true);
        if (chapters.Count == 0) throw new IOException("没有获取到目录");
        var web = book.S("kind") is "web" or "comic";
        if (shelfCheck && web && (copy.B("webTocPartial") || oldChapters?.Count > chapters.Count))
            throw new IOException("网页目录未完整加载，原目录已保留");
        var progress = store.Progress[book.S("id")];
        var savedChapter = web && progress is not null ? oldChapters?.Objects().ElementAtOrDefault(progress.I("ci")) : null;
        var match = -1;
        if (savedChapter.S("url") is { Length: > 0 } savedUrl)
        {
            var entries = chapters.Objects().ToArray();
            match = Array.FindIndex(entries, chapter => chapter.S("url") == savedUrl && chapter.S("title") == savedChapter.S("title"));
            if (match < 0) match = Array.FindIndex(entries, chapter => chapter.S("url") == savedUrl);
        }
        if (match < 0)
            match = progress is null ? 0 : await ChapterMatchAsync(chapters, progress.S("title"), progress.I("ci"), oldTotal);
        if (shelfCheck)
        {
            if (closing || !store.Books.Contains(book) || !ReferenceEquals(oldChapters, book["chapters"]) ||
                !ReferenceEquals(progress, store.Progress[book.S("id")]) ||
                ReferenceEquals(readerBook, book) || book.S("bookUrl") != copy.S("bookUrl") || book.S("sourceId") != copy.S("sourceId"))
                throw new IOException("书籍状态已变动，请稍后重新检查");
            var added = CountNewShelfChapters(oldChapters, chapters);
            copy["tocCheckedAt"] = J.Now;
            copy["tocAdded"] = added is { } count ? JsonValue.Create(count) : null;
            if (oldChapters is { Count: > 0 } && !(added > 0)) copy["updatedAt"] = book["updatedAt"]?.DeepClone();
        }
        foreach (var (key, value) in copy) book[key] = value?.DeepClone();
        if (progress is JsonObject position)
        {
            position["ci"] = match;
            position["title"] = chapters[match].S("title");
        }
        if (book.Parent is not null) await store.SaveAsync();
        return (JsonArray)book["chapters"]!;
    }

    private static int? CountNewShelfChapters(JsonArray? old, JsonArray current)
    {
        var previous = old.Objects().ToArray();
        if (previous.Length == 0) return null;
        var urls = previous.Select(chapter => chapter.S("url")).Where(url => url.Length > 0).ToHashSet(StringComparer.Ordinal);
        var titles = previous.Select(chapter => BookIdentityText(chapter.S("title"))).Where(title => title.Length > 0).ToHashSet();
        var tail = previous[^1];
        var tailUrl = tail.S("url");
        var tailTitle = BookIdentityText(tail.S("title"));
        var chapters = current.Objects().ToArray();
        var end = tailUrl.Length > 0 ? Array.FindLastIndex(chapters, chapter => chapter.S("url") == tailUrl) : -1;
        if (end < 0 && tailTitle.Length > 0)
            end = Array.FindLastIndex(chapters, chapter => BookIdentityText(chapter.S("title")) == tailTitle);
        return end < 0 ? null : chapters.Skip(end + 1).Count(chapter =>
            !urls.Contains(chapter.S("url")) && !titles.Contains(BookIdentityText(chapter.S("title"))));
    }

    private async Task SwitchSourceAsync(JsonObject book)
    {
        await initialization;
        if (ReferenceEquals(readerBook, book) && reviewOrigin is not null)
        {
            ShowNotice("请先回到刚才，或选择从这里继续");
            return;
        }
        var targets = SearchSources(book);
        if (targets.Length == 0) { ShowNotice("先在「书源」中启用可用的网络书源", true); return; }
        if (ReferenceEquals(readerBook, book)) await CaptureReadingPositionAsync();
        var session = readerSession;
        var previous = store.Progress[book.S("id")];
        var active = ReferenceEquals(readerBook, book);
        var chapter = active ? (readerError?.Visibility == Visibility.Visible ? requestedChapter : readingIndex) : previous.I("ci");
        var position = active ? (chapter == readingIndex ? readingPercent : 0) : previous.D("pct");
        var title = (book["chapters"] as JsonArray) is { } old && chapter >= 0 && chapter < old.Count ? old[chapter].S("title") : previous.S("title");
        if (title.Length == 0 && (active || previous is not null))
        {
            ShowNotice("当前章节缺少标题，请刷新目录后再试读", true);
            return;
        }
        var targetLabel = title.Length > 0 ? title : "第一章";
        var query = new TextBox { Header = "书名", Text = book.S("name"), MinWidth = 320 };
        var status = Ui.Text($"{targets.Length} 个候选书源", 13, true);
        var hits = new ObservableCollection<SwitchHit>();
        var list = new ListView { ItemsSource = hits, Height = 280, SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = Ui.Template("""<StackPanel Spacing="4" Padding="4,6"><TextBlock Text="{Binding Name}"/><TextBlock Text="{Binding Description}" FontSize="13" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/></StackPanel>""") };
        CancellationTokenSource? search = null;
        var run = Button("搜索", () => { _ = RunAsync(FindAsync); });
        var stop = Button("停止", () => search?.Cancel());
        async Task FindAsync()
        {
            search?.Cancel();
            using var cancellation = new CancellationTokenSource();
            search = cancellation;
            hits.Clear();
            int completed = 0;
            var keyword = query.Text.Trim();
            if (keyword == "") { search = null; return; }
            status.Text = "正在查找其他来源…";
            try
            {
                await SearchAcrossAsync(targets, keyword, cancellation.Token, h =>
                {
                    if (IsSwitchCandidate(book, h)) hits.Add(new(h));
                }, () => status.Text = $"已检索 {++completed} / {targets.Length} 个书源");
                status.Text = hits.Count == 0 ? "未找到可换的书源" : $"找到 {hits.Count} 个版本";
            }
            catch (OperationCanceledException) { if (search == cancellation) status.Text = "已停止搜索"; }
            finally { if (search == cancellation) search = null; }
        }
        var dialog = new ContentDialog
        {
            Title = "换源", Content = Ui.Stack(Ui.Text($"试读《{book.S("name")}》 · {targetLabel}", 14, true),
                Ui.Columns("*,Auto", query, Ui.Row(run, stop)), status, list), XamlRoot = root.XamlRoot,
            PrimaryButtonText = "试读当前章", CloseButtonText = "取消", IsPrimaryButtonEnabled = false
        };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is SwitchHit;
        var started = false;
        dialog.Opened += (_, _) => { if (!started) { started = true; _ = RunAsync(FindAsync); } };
        while (true)
        {
            var choice = await dialog.ShowAsync();
            var pending = search;
            search = null;
            pending?.Cancel();
            if (choice != ContentDialogResult.Primary || list.SelectedItem is not SwitchHit hit) return;

            (JsonObject Book, int Index, string Excerpt) preview;
            try { preview = await PreviewSourceAsync(book, hit.Data, title); }
            catch (Exception error) when (error is IOException or TimeoutException) { status.Text = error.Message; continue; }

            var target = preview.Book["chapters"]![preview.Index];
            var heading = Ui.Text(target.S("title"), 18);
            var content = Ui.Stack(heading, Ui.Text(hit.Name + " · " + preview.Book.S("author") + " · " + preview.Book.S("sourceName"), 13, true),
                Ui.Text(preview.Excerpt, 15));
            if (BookAuthor(preview.Book) == "" || BookAuthor(book) == "")
                content.Children.Insert(2, Ui.Text("作者信息不完整，请核对正文", 13, true));
            var scroll = Ui.Scroll(content);
            scroll.MaxHeight = 420;
            scroll.Width = DialogWidth(460);
            var confirm = await DialogAsync("换源试读", scroll, "确认换源", "选择其他来源", ContentDialogButton.Close);
            if (confirm == ContentDialogResult.Secondary) continue;
            if (confirm != ContentDialogResult.Primary) return;
            if (readerSession != session)
            {
                ShowNotice("阅读位置已变化，请重新试读当前章", true);
                return;
            }

            foreach (var key in new[] { "kind", "bookUrl", "tocUrl", "sourceId", "sourceName", "origin", "originName", "chapters", "total", "updatedAt" })
                book[key] = preview.Book[key]?.DeepClone();
            book.Remove("tocCheckedAt");
            book.Remove("tocAdded");
            if (book.Parent is not null)
            {
                store.Progress[book.S("id")] = NewProgress(preview.Index, target.S("title"), position);
                await store.SaveAsync();
            }
            if (ReferenceEquals(readerBook, book)) await OpenReaderAsync(book, preview.Index, position);
            else if (currentPage == "shelf") Navigate("shelf");
            ShowNotice($"已切换到「{book.S("sourceName")}」");
            return;
        }
    }

    private async Task<(JsonObject Book, int Index, string Excerpt)> PreviewSourceAsync(JsonObject book, JsonObject hit, string title)
    {
        if (!IsSwitchCandidate(book, hit)) throw new IOException("所选来源的书名或作者与当前书籍不符");
        var replacement = await BuildOnlineBookAsync(hit);
        if (!IsSwitchCandidate(book, replacement)) throw new IOException("所选来源的书名或作者与当前书籍不符");
        var chapters = replacement["chapters"].Objects().ToArray();
        if (chapters.Length == 0) throw new IOException("所选书源没有可用目录");
        var index = 0;
        if (title.Length > 0)
        {
            var match = await engine.RunAsync("matchChapter", new()
            {
                ["chapters"] = new JsonArray(chapters.Select(c => (JsonNode?)JsonValue.Create(c.S("title"))).ToArray()),
                ["title"] = title, ["strict"] = true
            });
            index = match?.GetValue<int>() ?? -1;
            if (index < 0 || index >= chapters.Length) throw new IOException($"所选书源找不到对应章节「{title}」");
        }
        replacement["id"] = book.S("id");
        var paragraphs = await LoadOnlineChapterAsync(replacement, chapters[index]);
        var excerpt = string.Join("\n\n", paragraphs.OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var text) ? text.Trim() : "")
            .Where(text => text.Length > 0 && !text.StartsWith("@img:", StringComparison.Ordinal) && !text.StartsWith("data:image/", StringComparison.Ordinal))
            .Take(4).Select(text => text.Length > 600 ? text[..600] : text));
        if (excerpt.Length == 0) throw new IOException("所选章节没有可试读的文字");
        return (replacement, index, excerpt.Length > 600 ? excerpt[..600] + "…" : excerpt);
    }
}

public sealed record SwitchHit(JsonObject Data)
{
    public string Name => Data.S("name");
    public string Description => Data.S("sourceName") + "  ·  " + Data.S("author");
}

public sealed record SearchSourceChoice(JsonObject Hit)
{
    public string Name => Hit.S("sourceName") is { Length: > 0 } name ? name :
        Uri.TryCreate(Hit.S("bookUrl"), UriKind.Absolute, out var uri) ? uri.Host : "来源未命名";
}

public sealed class SearchResult(JsonObject hit) : INotifyPropertyChanged
{
    public List<JsonObject> Hits { get; } = [hit];
    public string Name => Hits[0].S("name");
    public Microsoft.UI.Xaml.Media.Brush CoverTint => Ui.CoverTint(Name);
    public string? Cover => Uri.TryCreate(Hits[0].S("coverUrl"), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
    public string Detail => string.Join("  ·  ", new[] { Hits[0].S("author"), Hits.Count > 1 ? $"{Hits.Count} 个来源" : Hits[0].S("sourceName") }.Where(v => v != ""));
    public void Add(JsonObject entry)
    {
        if (Hits.Any(h => h.S("bookUrl") == entry.S("bookUrl") && h.S("sourceId") == entry.S("sourceId"))) return;
        Hits.Add(entry);
        PropertyChanged?.Invoke(this, new(nameof(Detail)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
