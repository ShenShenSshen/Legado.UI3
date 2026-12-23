using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Legado.UI3.Core;

namespace Legado.UI3;

public sealed partial class MainWindow
{
    private ListView? sourceList;
    private TextBlock? sourceCount;
    private TextBlock? selectedCount;
    private Button? deleteSelected;
    private Grid? sourceHeader;
    private StackPanel? selectionBar;
    private ToggleButton[] sourceViews = [];
    private Button? retestSources;
    private Action? updateSourceDetails;
    private const string AllQuality = "全部质量";
    private string sourceQuery = "", sourceGroup = "全部分组", sourceStatus = "全部状态", sourceQuality = AllQuality;
    private bool sourceSelecting;
    private bool refreshingSources;
    private SourceView sourceView;
    private string sourceSelectedId = "";
    private CancellationTokenSource? detectCancellation;
    private enum SourceView { All, Failed, Untested }

    private UIElement SourcesPage()
    {
        sourceSelecting = false;
        var importMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (var (label, action) in new (string, Func<Task>)[] { ("网络链接", ImportNetworkAsync), ("本地文件", ImportSourceFileAsync), ("粘贴 JSON", ImportPasteAsync) })
        {
            var item = new MenuFlyoutItem { Text = label }; item.Click += (_, _) => _ = RunAsync(action); importMenu.Items.Add(item);
        }
        var import = new Button { Content = "导入 ▾", Flyout = importMenu, Style = (Style)Application.Current.Resources["LegadoPrimaryButtonStyle"] };
        AutomationProperties.SetName(import, "导入书源");
        var more = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (var (label, action) in new (string, Func<Task>)[] { ("新建书源", () => EditSourceAsync(null)), ("导出全部", ExportSourcesAsync), ("上传书源到 WebDAV", UploadSourcesAsync), ("从 WebDAV 导入书源", DownloadSourcesAsync) })
        { var item = new MenuFlyoutItem { Text = label }; item.Click += (_, _) => _ = RunAsync(action); more.Items.Add(item); }
        more.Items.Add(new MenuFlyoutSeparator());
        AddMenuAction(more, "按检测结果分组", () => ReclassifySourcesAsync(restore: false));
        AddMenuAction(more, "恢复检测前分组", () => ReclassifySourcesAsync(restore: true));
        AddMenuAction(more, "停用失效源", async () =>
        {
            var unavailable = store.Sources.Objects().Where(s => s.S("quality") == "dead" && s.B("enabled", true)).ToArray();
            foreach (var source in unavailable) source["enabled"] = false;
            if (unavailable.Length > 0) await store.SaveAsync();
            RefreshSources();
            ShowNotice($"已停用 {unavailable.Length} 个失效源");
        });
        var actions = Ui.AdaptiveCommands(import, Button("批量选择", ToggleSourceSelection), ActionButton("检测", DetectSourcesAsync), new DropDownButton { Content = "更多", Flyout = more });
        var query = new TextBox { PlaceholderText = "搜索书源、网址或分组", Text = sourceQuery, MinWidth = 135 };
        AutomationProperties.SetName(query, "搜索书源名称、网址或分组");
        var groups = new[] { "全部分组" }.Concat(store.Sources.Objects().Select(s => s.S("group", "未分组")).Distinct().Order()).ToArray();
        var group = Ui.Combo(groups, Math.Max(0, Array.IndexOf(groups, sourceGroup)), 120);
        sourceGroup = (string)group.SelectedItem;
        string[] sourceStates = ["全部状态", "已启用", "已停用"];
        string[] qualityLevels = [AllQuality, "优质", "可用", "较差", "失效"];
        var status = Ui.Combo(sourceStates, Array.IndexOf(sourceStates, sourceStatus));
        var quality = Ui.Combo(qualityLevels, Array.IndexOf(qualityLevels, sourceQuality), 126);
        var filter = Ui.Columns("*,Auto,Auto,Auto", query, group, status, quality);
        filter.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filter.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filter.SizeChanged += (_, e) =>
        {
            var stacked = e.NewSize.Width < 532;
            Grid.SetColumnSpan(query, stacked ? 4 : 1);
            foreach (var element in new[] { group, status, quality }) Grid.SetRow(element, stacked ? 1 : 0);
            filter.RowSpacing = stacked ? 8 : 0;
        };
        sourceCount = Ui.Text("", 13, true);
        query.TextChanged += (_, _) => { sourceQuery = query.Text.Trim(); RefreshSources(); };
        group.SelectionChanged += (_, _) => { sourceGroup = (string)group.SelectedItem; RefreshSources(); };
        status.SelectionChanged += (_, _) => { sourceStatus = (string)status.SelectedItem; RefreshSources(); };
        quality.SelectionChanged += (_, _) => { sourceQuality = (string)quality.SelectedItem; RefreshSources(); };
        sourceViews = new[] { "全部", "失败", "未检测" }.Select((label, index) =>
        {
            var view = new ToggleButton { Content = label };
            AutomationProperties.SetName(view, label + "书源");
            view.Checked += (_, _) =>
            {
                if (refreshingSources) return;
                sourceView = (SourceView)index;
                RefreshSources();
            };
            view.Unchecked += (_, _) =>
            {
                if (!refreshingSources && sourceView == (SourceView)index) view.IsChecked = true;
            };
            return view;
        }).ToArray();
        retestSources = new Button { Content = "重测失败", VerticalAlignment = VerticalAlignment.Center };
        retestSources.Click += (_, _) => _ = RunAsync(RetestFailedSourcesAsync);
        var shortcuts = Ui.Columns("*,Auto", Ui.AdaptiveCommands(sourceViews), retestSources);
        selectedCount = Ui.Text("已选 0 项");
        var selectionActions = new MenuFlyout();
        AddMenuAction(selectionActions, "启用所选", () => { SetSelectedSourcesEnabled(true); return Task.CompletedTask; });
        AddMenuAction(selectionActions, "停用所选", () => { SetSelectedSourcesEnabled(false); return Task.CompletedTask; });
        deleteSelected = ActionButton("删除所选", DeleteSelectedSourcesAsync);
        deleteSelected.IsEnabled = false;
        selectionBar = Ui.Row(selectedCount, Button("全选筛选结果", () => sourceList!.SelectAll()), deleteSelected, new DropDownButton { Content = "更多", Flyout = selectionActions }, Button("取消", ToggleSourceSelection));
        selectionBar.Visibility = Visibility.Collapsed;
        sourceList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = Ui.Template("""
            <Grid Padding="8,9" ColumnSpacing="12" BorderThickness="0,0,0,1" BorderBrush="{ThemeResource DividerStrokeColorDefaultBrush}">
              <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="80"/><ColumnDefinition Width="86"/><ColumnDefinition Width="60"/></Grid.ColumnDefinitions>
              <StackPanel Spacing="3"><TextBlock Text="{Binding Name}" FontSize="15" FontWeight="SemiBold" TextTrimming="CharacterEllipsis"/><TextBlock Text="{Binding Url}" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}" TextTrimming="CharacterEllipsis"/></StackPanel>
              <TextBlock Grid.Column="1" Text="{Binding Group}" FontSize="13" Foreground="{ThemeResource TextFillColorSecondaryBrush}" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
              <StackPanel Grid.Column="2" Orientation="Horizontal" VerticalAlignment="Center" Spacing="6">
                <Ellipse Fill="{ThemeResource SystemFillColorCriticalBrush}" Width="7" Height="7" Visibility="{Binding FailureVisibility}"/>
                <TextBlock Text="{Binding DetectionLabel}" FontSize="13"/>
              </StackPanel>
              <ToggleSwitch Grid.Column="3" IsOn="{Binding Enabled,Mode=TwoWay}" OnContent="" OffContent="" MinWidth="60" VerticalAlignment="Center" AutomationProperties.Name="{Binding Name}"/>
            </Grid>
            """)
        };
        AutomationProperties.SetName(sourceList, "书源列表");
        sourceHeader = Ui.Columns("*,80,86,60", sourceCount, Ui.Text("分组", 13, true), Ui.Text("检测结果", 13, true), Ui.Text("启用", 13, true));
        sourceHeader.Margin = new Thickness(20, 0, 22, 3);
        var empty = Ui.Text("没有符合筛选条件的书源", 14, true);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.VerticalAlignment = VerticalAlignment.Center;
        sourceEmpty = empty;
        var body = new Grid();
        body.Children.Add(sourceList);
        body.Children.Add(empty);
        var labels = Ui.Stack(Ui.AdaptiveCommands(selectionBar), sourceHeader);
        labels.Spacing = 8;
        var catalogue = Ui.Rows("Auto,Auto,Auto,*", shortcuts, filter, labels, body);
        catalogue.RowSpacing = 10;
        var split = SourceSplit(sourceList, catalogue);
        RefreshSources();
        return PageLayout(PageHeader("书源", actions), split);
    }

    private Grid SourceSplit(ListView list, Grid catalogue)
    {
        var details = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var close = new Button { Content = "关闭" };
        AutomationProperties.SetName(close, "关闭检测详情");
        var header = Ui.Columns("*,Auto", Ui.Text("检测详情", 14, true), close);
        var detail = Ui.Panel(Ui.Rows("Auto,*", header, Ui.Scroll(details)));
        AutomationProperties.SetName(detail, "书源检测详情");
        detail.Padding = new(16);
        var cardBackground = detail.Background;
        var split = Ui.Columns("*,Auto", catalogue, detail);
        split.ColumnSpacing = 0;
        bool showNarrow = false;
        JsonObject? rendered = null;
        void Arrange()
        {
            var wide = split.ActualWidth >= 845;
            var active = !sourceSelecting ? (list.SelectedItem as SourceRow)?.Data : null;
            Grid.SetColumn(detail, wide ? 1 : 0);
            Grid.SetColumnSpan(detail, wide ? 1 : 2);
            detail.Width = wide ? Math.Clamp(split.ActualWidth * .34, 300, 410) : double.NaN;
            detail.Height = wide ? double.NaN : Math.Max(90, Math.Min(490, split.ActualHeight - 8));
            detail.Margin = wide ? new Thickness(14, 0, 0, 0) : new Thickness(0);
            detail.VerticalAlignment = wide ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
            detail.Background = wide ? cardBackground : Ui.Brush("SolidBackgroundFillColorBaseBrush");
            detail.Visibility = wide || showNarrow && active is not null ? Visibility.Visible : Visibility.Collapsed;
            close.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
            if (ReferenceEquals(rendered, active) && details.Content is not null) return;
            rendered = active;
            details.Content = active is not null ? SourceDetails(active) :
                Ui.Text(sourceSelecting ? "退出批量选择后可查看检测详情" : "选择书源查看检测详情", 14, true);
        }
        void OpenDetail(SourceRow row)
        {
            sourceSelectedId = row.Id;
            showNarrow = true;
            Arrange();
        }
        updateSourceDetails = () => { details.Content = null; Arrange(); };
        list.ItemClick += (_, e) =>
        {
            if (sourceSelecting || e.ClickedItem is not SourceRow row) return;
            list.SelectedItem = row;
            OpenDetail(row);
        };
        list.SelectionChanged += (_, _) =>
        {
            if (refreshingSources) return;
            UpdateSourceSelectionCount();
            if (!sourceSelecting && list.SelectedItem is SourceRow row) OpenDetail(row);
        };
        close.Click += (_, _) => { showNarrow = false; Arrange(); list.Focus(FocusState.Programmatic); };
        split.SizeChanged += (_, _) => Arrange();
        return split;
    }

    private IEnumerable<JsonObject> SourcesMatchingFilters() => store.Sources.Objects().Where(s =>
        (sourceQuery == "" || (s.S("name") + " " + s.S("url") + " " + s.S("group")).Contains(sourceQuery, StringComparison.OrdinalIgnoreCase)) &&
        (sourceGroup == "全部分组" || s.S("group", "未分组") == sourceGroup) &&
        (sourceStatus switch { "已启用" => s.B("enabled", true), "已停用" => !s.B("enabled", true), _ => true }) &&
        (sourceQuality == AllQuality || Ui.Quality(s) == sourceQuality));

    private static bool MatchesSourceView(JsonObject source, SourceView view) => view switch
    {
        SourceView.Failed => SourceRow.DetectionFailed(source),
        SourceView.Untested => SourceRow.NeedsDetection(source),
        _ => true
    };

    private void RefreshSources()
    {
        if (sourceList is null) return;
        var candidates = SourcesMatchingFilters().ToList();
        var failed = candidates.Count(SourceRow.DetectionFailed);
        var counts = new[] { $"全部 {candidates.Count}", $"失败 {failed}", $"未检测 {candidates.Count(SourceRow.NeedsDetection)}" };
        if (retestSources is not null) retestSources.IsEnabled = failed > 0 && detectCancellation is null;
        var filtered = candidates.Where(source => MatchesSourceView(source, sourceView)).Select(s => new SourceRow(s, SaveSoon)).ToList();
        refreshingSources = true;
        try
        {
            for (int i = 0; i < sourceViews.Length; i++)
            {
                sourceViews[i].Content = counts[i];
                sourceViews[i].IsChecked = i == (int)sourceView;
            }
            if (sourceSelecting) sourceList.SelectedItems.Clear();
            sourceList.ItemsSource = filtered;
            if (!sourceSelecting) sourceList.SelectedItem = filtered.FirstOrDefault(row => row.Id == sourceSelectedId) ?? filtered.FirstOrDefault();
        }
        finally { refreshingSources = false; }
        if (sourceCount is not null) sourceCount.Text = $"{filtered.Count} / {store.Sources.Count} 个书源";
        if (sourceEmpty is not null)
        {
            sourceEmpty.Text = store.Sources.Count == 0 ? "还没有书源。可从网络链接、文件或 JSON 导入。" : "没有符合筛选条件的书源";
            sourceEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (sourceHeader is not null) sourceHeader.Visibility = filtered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSourceSelectionCount();
        updateSourceDetails?.Invoke();
    }
    private TextBlock? sourceEmpty;
    private void UpdateSourceSelectionCount()
    {
        var count = sourceList?.SelectionMode == ListViewSelectionMode.Multiple ? sourceList.SelectedItems.Count : 0;
        if (selectedCount is not null) selectedCount.Text = $"已选 {count} 项";
        if (deleteSelected is not null) deleteSelected.IsEnabled = count > 0;
        if (sourceHeader is not null) sourceHeader.Margin = new Thickness(sourceSelecting ? 54 : 20, 0, 22, 3);
    }
    private void ToggleSourceSelection()
    {
        refreshingSources = true;
        try
        {
            if (sourceSelecting) sourceList!.SelectedItems.Clear();
            sourceSelecting = !sourceSelecting;
            sourceList!.SelectionMode = sourceSelecting ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
            sourceList.IsItemClickEnabled = !sourceSelecting;
            if (sourceSelecting) sourceList.SelectedItems.Clear();
            else
                sourceList.SelectedItem = sourceList.Items.OfType<SourceRow>().FirstOrDefault(row => row.Id == sourceSelectedId) ??
                    sourceList.Items.OfType<SourceRow>().FirstOrDefault();
        }
        finally { refreshingSources = false; }
        selectionBar!.Visibility = sourceSelecting ? Visibility.Visible : Visibility.Collapsed;
        UpdateSourceSelectionCount();
        updateSourceDetails?.Invoke();
    }
    private async Task DeleteSelectedSourcesAsync()
    {
        var ids = sourceList!.SelectedItems.OfType<SourceRow>().Select(r => r.Id).ToHashSet();
        if (ids.Count == 0) { ShowNotice("先选择要删除的书源"); return; }
        try { await DeleteSourcesAsync(ids); }
        finally { DispatcherQueue.TryEnqueue(UpdateSourceSelectionCount); }
    }
    private async Task DeleteSourcesAsync(HashSet<string> ids)
    {
        var affected = store.Books.Objects().Count(b => ids.Contains(b.S("sourceId")));
        var message = $"删除选中的 {ids.Count} 个书源？" + (affected > 0 ? $"\n书架中有 {affected} 本书正在使用它们。" : "") + "\n书籍、缓存、进度和书签会保留，需要联网时可以换源。";
        if (!await ConfirmAsync("删除书源", message)) return;
        var removed = await store.DeleteSourcesAsync(ids);
        RefreshSources(); ShowNotice($"已删除 {removed} 个书源");
    }
    private void SetSelectedSourcesEnabled(bool enabled)
    {
        foreach (var row in sourceList!.SelectedItems.OfType<SourceRow>().ToArray()) row.Data["enabled"] = enabled;
        SaveSoon(); RefreshSources();
    }

    private async Task ImportNetworkAsync()
    {
        var input = new TextBox { PlaceholderText = "GitHub 文件页、Raw 或 HTTPS JSON 链接", Width = DialogWidth(480), TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 72 };
        if (await DialogAsync("网络导入", input, "获取书源") != ContentDialogResult.Primary) return;
        using var cancellation = new CancellationTokenSource();
        notice.ActionButton = Button("取消获取", cancellation.Cancel); ShowNotice("正在获取书源…");
        string text;
        try { using var network = new Network(); text = await network.DownloadSourceAsync(input.Text, cancellation.Token); }
        catch (OperationCanceledException) { ShowNotice("已取消获取"); return; }
        finally { notice.ActionButton = null; }
        await ImportPreviewAsync(text);
    }
    private async Task ImportSourceFileAsync()
    {
        var files = await PickFilesAsync(".json", ".txt", ".bak", "*");
        foreach (var file in files)
        {
            if (new FileInfo(file.Path).Length > Network.Limit) throw new InvalidDataException("书源文件过大");
            await ImportPreviewAsync(Network.Decode(await File.ReadAllBytesAsync(file.Path)));
        }
    }
    private async Task ImportPasteAsync()
    {
        var input = new TextBox { PlaceholderText = "粘贴 Legado 书源 JSON", Width = DialogWidth(520), Height = 260, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        if (await DialogAsync("粘贴导入", input, "预览") == ContentDialogResult.Primary) await ImportPreviewAsync(input.Text);
    }
    private async Task ImportPreviewAsync(string text)
    {
        var rows = SourceImport.Preview(text, store.Sources.Objects());
        var update = new CheckBox { Content = "更新已勾选的重复书源", IsChecked = false };
        var select = Button("选择全部有效项", () => { foreach (var row in rows) row.Selected = row.Valid; });
        var list = new ListView { ItemsSource = rows, SelectionMode = ListViewSelectionMode.None, Height = 320, Width = DialogWidth(540), ItemTemplate = Ui.Template("""
        <Grid Padding="0,8" ColumnSpacing="12"><Grid.ColumnDefinitions><ColumnDefinition Width="32"/><ColumnDefinition Width="*"/><ColumnDefinition Width="110"/></Grid.ColumnDefinitions>
        <CheckBox IsChecked="{Binding Selected,Mode=TwoWay}" IsEnabled="{Binding Valid}" AutomationProperties.Name="{Binding Name}"/>
        <StackPanel Grid.Column="1" Spacing="4"><TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis"/><TextBlock Text="{Binding Url}" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}" TextTrimming="CharacterEllipsis"/><TextBlock Text="{Binding Group}" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}" TextTrimming="CharacterEllipsis"/></StackPanel>
        <TextBlock Grid.Column="2" Text="{Binding Status}" TextWrapping="Wrap" VerticalAlignment="Center"/></Grid>
        """) };
        var content = Ui.Stack(Ui.Text($"新增 {rows.Count(r => r.Status == "新增")}，重复 {rows.Count(r => r.Status == "重复")}，无效 {rows.Count(r => !r.Valid)}", 13, true), Ui.AdaptiveCommands(select, update), list);
        if (await DialogAsync("预览书源", content, "导入所选") != ContentDialogResult.Primary) return;
        var result = await store.ApplySourcesAsync(rows, update.IsChecked == true);
        SelectPage("sources");
        ShowNotice($"导入完成：新增 {result.Added}，更新 {result.Updated}");
    }
    private async Task ExportSourcesAsync()
    {
        var path = await SaveFileAsync("bookSource", ".json");
        if (path is not null) { await File.WriteAllTextAsync(path, J.Array(store.Sources.Objects().Select(SourceImport.ToLegado)).ToJsonString(J.Pretty)); ShowNotice("书源已导出"); }
    }

    private FrameworkElement SourceDetails(JsonObject source)
    {
        var name = Ui.Text(source.S("name"), 22);
        name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var url = Ui.Text(source.S("url"), 12, true);
        url.MaxLines = 2;
        url.TextTrimming = TextTrimming.CharacterEllipsis;
        var identity = Ui.Stack(name, url);
        identity.Spacing = 5;
        var run = ActionButton("检测此源", () => DetectBatchAsync([source]));
        run.IsEnabled = detectCancellation is null;
        var card = Ui.Stack(identity, SourceDetectionDetails(source),
            Ui.AdaptiveCommands(run, ActionButton("编辑书源", () => EditSourceAsync(source))));
        card.Spacing = 16;
        return card;
    }

    private static StackPanel SourceDetectionDetails(JsonObject source)
    {
        var report = source["detection"] as JsonObject;
        var content = Ui.Stack();
        content.Spacing = 12;
        var timestamp = source.D("qAt");
        if (timestamp is > 0 and <= 253402300799999)
        {
            var date = DateTimeOffset.FromUnixTimeMilliseconds((long)timestamp).ToLocalTime();
            var duration = report.D("ms") is > 0 and var ms ? $"  ·  {ms / 1000:0.0} 秒" : "";
            content.Children.Add(Ui.Text($"上次检测 {date:yyyy-MM-dd HH:mm}{duration}", 12, true));
        }
        if (report.S("keyword") is { Length: > 0 } keyword) content.Children.Add(Ui.Text($"检测词  {keyword}", 13, true));
        if (report?["stages"] is not JsonObject)
        {
            var summary = source.S("lastError");
            if (summary == "") summary = source.S("qNote");
            if (summary.Length > 0) content.Children.Add(Ui.Text(summary, 13));
            if (report is null)
                content.Children.Add(Ui.Text(SourceRow.NeedsDetection(source) ? "尚未检测" : "重新检测可查看各阶段结果", 13, true));
        }
        foreach (var (key, label) in new[] { ("search", "搜索"), ("toc", "目录"), ("content", "正文") })
        {
            var stage = SourceRow.DetectionStage(source, key);
            var name = stage.S("state") switch { "passed" => "通过", "failed" => "失败", "noResult" => "无结果", _ => "未检测" };
            var status = Ui.Text(name, 13);
            status.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var note = stage.S("note");
            var icon = new FontIcon { FontSize = 15, Glyph = name switch
            {
                "通过" => "\uE73E", "失败" => "\uE711", "无结果" => "\uE721", _ => "\uE823"
            }};
            if (name is "通过" or "失败")
                icon.Foreground = Ui.Brush(name == "通过" ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
            var heading = Ui.Columns("Auto,*,Auto", icon, Ui.Text(label, 15), status);
            var stageInfo = Ui.Stack(heading);
            stageInfo.Spacing = 5;
            if (note.Length > 0)
            {
                var reason = Ui.Text(note, 13, true);
                reason.IsTextSelectionEnabled = true;
                reason.Margin = new Thickness(27, 0, 0, 0);
                stageInfo.Children.Add(reason);
            }
            var stageCard = Ui.Panel(stageInfo);
            stageCard.Padding = new Thickness(12);
            content.Children.Add(stageCard);
        }
        return content;
    }

    private async Task EditSourceAsync(JsonObject? source)
    {
        var original = source;
        source ??= new JsonObject { ["name"] = "", ["url"] = "https://", ["group"] = "未分组", ["enabled"] = true, ["searchUrl"] = "", ["ruleSearch"] = new JsonObject(), ["ruleBookInfo"] = new JsonObject(), ["ruleToc"] = new JsonObject(), ["ruleContent"] = new JsonObject() };
        var name = new TextBox { Header = "名称", Text = source.S("name") };
        var url = new TextBox { Header = "网址", Text = source.S("url") };
        var group = new TextBox { Header = "分组", Text = source.S("group", "未分组") };
        var showExplore = new ToggleSwitch { Header = "在浏览页显示", IsOn = source.B("enabledExplore", true) };
        var json = new TextBox { Header = "书源 JSON", Text = source.ToJsonString(J.Pretty), AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 220, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas") };
        var details = new Pivot { Width = DialogWidth(540), Height = 380 };
        details.Items.Add(new PivotItem { Header = "基本", Content = Ui.Stack(name, url, group, showExplore) });
        details.Items.Add(new PivotItem { Header = "规则", Content = Ui.Scroll(json) });
        details.Items.Add(new PivotItem { Header = "检测", Content = Ui.Scroll(SourceDetectionDetails(source)) });
        var result = await DialogAsync(original is null ? "新建书源" : source.S("name"), details, "保存", original is null ? null : "删除");
        if (result == ContentDialogResult.Secondary && original is not null) { await DeleteSourcesAsync([original.S("id")]); return; }
        if (result != ContentDialogResult.Primary) return;
        var edited = JsonNode.Parse(json.Text) as JsonObject ?? throw new InvalidDataException("书源 JSON 必须是对象");
        // Basic fields win only when edited; otherwise preserve changes made in the JSON tab.
        if (name.Text != source.S("name")) { edited["name"] = name.Text; edited.Remove("bookSourceName"); }
        if (url.Text != source.S("url")) { edited["url"] = url.Text; edited.Remove("bookSourceUrl"); }
        if (group.Text != source.S("group", "未分组")) { edited["group"] = group.Text; edited.Remove("bookSourceGroup"); }
        if (showExplore.IsOn != source.B("enabledExplore", true)) edited["enabledExplore"] = showExplore.IsOn;
        edited = SourceImport.Normalize(edited);
        if (original is not null) { edited["id"] = original.S("id"); store.Sources[store.Sources.IndexOf(original)] = edited; }
        else { edited["id"] = J.Id("S"); store.Sources.Add(edited); }
        await store.SaveAsync(); RefreshSources();
    }

    private Task DetectSourcesAsync()
    {
        if (detectCancellation is not null) { detectCancellation.Cancel(); return Task.CompletedTask; }
        var targets = sourceSelecting ? sourceList!.SelectedItems.OfType<SourceRow>().Select(row => row.Data) :
            SourcesMatchingFilters().Where(source => MatchesSourceView(source, sourceView));
        return DetectBatchAsync(targets.ToArray());
    }

    private Task RetestFailedSourcesAsync() =>
        DetectBatchAsync(SourcesMatchingFilters().Where(SourceRow.DetectionFailed).ToArray(), retest: true);

    private async Task DetectBatchAsync(JsonObject[] targets, bool retest = false)
    {
        if (detectCancellation is not null) return;
        await initialization;
        if (targets.Length == 0) { ShowNotice(retest ? "当前筛选没有检测失败的书源" : "没有可检测的书源"); return; }
        var key = new TextBox { Header = "搜索关键词", Text = (targets[0]["detection"] as JsonObject).S("keyword", "我的"), Width = DialogWidth(400) };
        var deep = new CheckBox { Content = "检查目录与正文", IsChecked = true };
        var title = retest ? $"重测 {targets.Length} 个失败书源" : $"检测 {targets.Length} 个书源";
        if (await DialogAsync(title, retest ? key : Ui.Stack(key, deep), retest ? "开始重测" : "开始检测") != ContentDialogResult.Primary ||
            detectCancellation is not null) return;
        var keyword = key.Text.Trim();
        if (keyword.Length == 0) keyword = "我的";
        var checkChapters = retest || deep.IsChecked == true;
        using var cancellation = new CancellationTokenSource(); detectCancellation = cancellation;
        if (retestSources is not null) retestSources.IsEnabled = false;
        updateSourceDetails?.Invoke();
        var stop = Button("停止检测", cancellation.Cancel);
        notice.ActionButton = stop;
        int done = 0, cursor = 0;
        try
        {
            async Task Worker()
            {
                while (cursor < targets.Length && !cancellation.IsCancellationRequested)
                {
                    var source = targets[cursor++];
                    if (!store.Sources.Contains(source)) continue;
                    try
                    {
                        await DetectOneAsync(source, keyword, checkChapters, cancellation.Token);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
                    catch (Exception e) when (e is IOException or TimeoutException or HttpRequestException)
                    {
                        if (store.Sources.Contains(source))
                        {
                            source["qAt"] = J.Now;
                            source["lastError"] = e.Message;
                            source["detection"] = new JsonObject { ["keyword"] = keyword };
                        }
                    }
                    ShowNotice($"检测 {++done} / {targets.Length} · {source.S("name")}");
                    if (currentPage == "sources" && (sourceList?.SelectedItem as SourceRow)?.Data == source) updateSourceDetails?.Invoke();
                }
            }
            await Task.WhenAll(Enumerable.Range(0, Math.Min(3, targets.Length)).Select(_ => Worker()));
            ShowNotice(cancellation.IsCancellationRequested ? $"已停止，完成 {done} 个" : $"检测完成，共 {done} 个书源");
        }
        finally
        {
            detectCancellation = null;
            if (ReferenceEquals(notice.ActionButton, stop)) notice.ActionButton = null;
            if (currentPage == "sources") RefreshSources();
            if (done > 0) await store.SaveAsync();
        }
    }
    private async Task DetectOneAsync(JsonObject source, string keyword, bool deep, CancellationToken token = default)
    {
        await initialization;
        var result = await engine.RunAsync("detect", new() { ["source"] = source.DeepClone(), ["key"] = keyword, ["deep"] = deep }, token);
        token.ThrowIfCancellationRequested();
        if (!store.Sources.Contains(source)) return;
        if (result is not JsonObject detection) throw new IOException("检测引擎未返回结果");
        source["quality"] = detection.S("quality");
        source["qNote"] = detection.S("note");
        source["qAt"] = J.Now;
        source["qScore"] = detection.D("score");
        source["lastError"] = detection.S("quality") == "dead" ? detection.S("note") : "";
        source["detection"] = new JsonObject
        {
            ["keyword"] = keyword,
            ["ms"] = detection.I("ms"),
            ["stages"] = detection["stages"]?.DeepClone()
        };
    }
    private async Task ReclassifySourcesAsync(bool restore)
    {
        int count = 0;
        foreach (var source in store.Sources.Objects())
        {
            if (restore)
            {
                if (source["originalGroup"] is null) continue;
                source["group"] = source.S("originalGroup", "未分组");
                source.Remove("originalGroup");
            }
            else
            {
                var quality = Ui.Quality(source);
                if (quality == "未检测") continue;
                if (source["originalGroup"] is null) source["originalGroup"] = source.S("group", "未分组");
                source["group"] = quality + "源";
            }
            if (source["bookSourceGroup"] is not null) source["bookSourceGroup"] = source.S("group");
            count++;
        }
        if (count > 0) await store.SaveAsync();
        Navigate("sources");
        ShowNotice(restore ? $"已恢复 {count} 个书源的分组" : $"已重新分组 {count} 个书源");
    }
    private WebDav Dav() => new(store.Settings["webdav"]!.AsObject());
    private async Task UploadSourcesAsync() { using var dav = Dav(); await dav.UploadSourcesAsync(store.Sources.Objects()); ShowNotice("书源已上传"); }
    private async Task DownloadSourcesAsync() { using var dav = Dav(); await ImportPreviewAsync(await dav.DownloadSourcesAsync()); }
}
