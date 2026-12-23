using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Legado.UI3.Core;

namespace Legado.UI3;

public sealed partial class MainWindow
{
    private string lastExploreSource = "";
    private static bool CanExplore(JsonObject source) => source.B("enabled", true) &&
        source.B("enabledExplore", true) && (source["exploreUrl"] is JsonArray { Count: > 0 } || !string.IsNullOrWhiteSpace(source.S("exploreUrl")));

    private FrameworkElement ExplorePage()
    {
        var sources = store.Sources.Objects().Where(CanExplore).Select(source => new ExploreOption(source, source.S("name"), source.S("group")))
            .OrderBy(source => source.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var manage = Button("管理书源", () => SelectPage("sources"));
        var header = PageHeader("浏览", manage);
        if (sources.Length == 0)
            return PageLayout(header, Ui.Text("暂无可浏览的书源。请导入或启用带发现规则的书源。", 15, true));

        var selectedSource = sources.FirstOrDefault(source => source.Data.S("id") == lastExploreSource) ?? sources[0];
        var status = Ui.Text("", 13, true);
        var results = new GridView
        {
            IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
            ItemContainerStyle = new Style(typeof(GridViewItem))
            {
                Setters =
                {
                    new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                    new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch),
                    new Setter(Control.PaddingProperty, new Thickness(0))
                }
            },
            ItemTemplate = Ui.Template("""
                <Border Margin="0,0,8,8" Padding="12" CornerRadius="10"
                        Background="{ThemeResource CardBackgroundFillColorDefaultBrush}">
                  <Grid ColumnSpacing="12">
                    <Grid.ColumnDefinitions><ColumnDefinition Width="76"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                    <Border Height="108" CornerRadius="5" Background="{Binding CoverTint}" VerticalAlignment="Center">
                      <Grid>
                        <Border Margin="5,0,0,0" BorderBrush="#45FFFFFF" BorderThickness="1,0,0,0"/>
                        <TextBlock Text="{Binding Name}" FontFamily="SimSun" FontSize="15" Margin="12,13,7,8"
                                   TextWrapping="Wrap" MaxLines="4" TextTrimming="CharacterEllipsis"
                                   Foreground="#FFFFF5DF" VerticalAlignment="Top" AutomationProperties.AccessibilityView="Raw"/>
                        <Image Source="{Binding Cover}" Stretch="UniformToFill" AutomationProperties.AccessibilityView="Raw"/>
                      </Grid>
                    </Border>
                    <StackPanel Grid.Column="1" Spacing="4" VerticalAlignment="Center">
                      <Grid ColumnSpacing="6">
                        <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                        <TextBlock Text="{Binding Name}" FontSize="15" FontWeight="SemiBold" TextWrapping="Wrap"
                                   MaxLines="2" TextTrimming="CharacterEllipsis"/>
                        <Border Grid.Column="1" CornerRadius="5" Padding="6,3" VerticalAlignment="Top"
                                Background="{Binding RankBrush}" Visibility="{Binding RankVisibility}">
                          <TextBlock Text="{Binding RankLabel}" FontSize="12" FontWeight="SemiBold" Foreground="White"/>
                        </Border>
                      </Grid>
                      <TextBlock Text="{Binding Metadata}" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}"
                                 TextTrimming="CharacterEllipsis"/>
                      <TextBlock Text="{Binding LastChapter}" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}"
                                 TextTrimming="CharacterEllipsis"/>
                    </StackPanel>
                  </Grid>
                </Border>
                """)
        };
        AutomationProperties.SetName(results, "书单");
        ScrollViewer.SetHorizontalScrollMode(results, ScrollMode.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(results, ScrollBarVisibility.Disabled);
        void SizeCards()
        {
            if (results.ItemsPanelRoot is not ItemsWrapGrid panel || results.ActualWidth <= 0) return;
            var width = Math.Max(1, results.ActualWidth - 16);
            var columns = Math.Clamp((int)(width / 300), 1, 3);
            panel.ItemWidth = Math.Floor(width / columns);
            panel.ItemHeight = 148;
            panel.MaximumRowsOrColumns = columns;
        }
        results.Loaded += (_, _) => SizeCards();
        results.SizeChanged += (_, _) => SizeCards();
        results.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is ExploreBookRow row) _ = RunAsync(() => PreviewResultAsync(row.Book));
        };
        ExploreOption[] categories = [];
        ExploreOption? selectedCategory = null;
        CancellationTokenSource? request = null;
        int pageNumber = 1;
        int resultOffset = 0;
        int previousCount = 0;
        var previous = new Button { Content = "上一页" };
        var next = new Button { Content = "下一页" };
        var pageLabel = Ui.Text("第 1 页", 13, true);
        var paging = Ui.Row(previous, pageLabel, next);
        previous.Click += (_, _) => _ = LoadBooksAsync(pageNumber - 1);
        next.Click += (_, _) => _ = LoadBooksAsync(pageNumber + 1);
        previous.IsEnabled = next.IsEnabled = false;
        paging.Visibility = Visibility.Collapsed;
        var shortcuts = Ui.Row();
        var strip = Ui.AdaptiveCommands(shortcuts);
        strip.Visibility = Visibility.Collapsed;
        DropDownButton? categoryButton = null;
        categoryButton = ExplorePicker("分类或榜单", "筛选分类或榜单", () => categories, () => selectedCategory, SelectCategory);
        void SelectCategory(ExploreOption choice)
        {
            if (ReferenceEquals(selectedCategory, choice)) return;
            selectedCategory = choice;
            SetExploreChoice(categoryButton!, "分类或榜单", choice);
            foreach (var button in shortcuts.Children.OfType<ToggleButton>())
                button.IsChecked = ReferenceEquals(button.Tag, choice);
            pageNumber = 1;
            resultOffset = previousCount = 0;
            paging.Visibility = Visibility.Collapsed;
            _ = LoadBooksAsync(1);
        }
        categoryButton.IsEnabled = false;
        var sourceButton = ExplorePicker("书源", "筛选书源名称或分组", () => sources, () => selectedSource, choice =>
        {
            selectedSource = choice;
            _ = LoadCategoriesAsync();
        });
        var retry = Button("刷新", () =>
        {
            if (selectedCategory is null) _ = LoadCategoriesAsync();
            else _ = LoadBooksAsync(pageNumber);
        });

        async Task LoadCategoriesAsync()
        {
            request?.Cancel();
            categoryButton.Flyout.Hide();
            shortcuts.Children.Clear();
            strip.Visibility = Visibility.Collapsed;
            categories = [];
            selectedCategory = null;
            SetExploreChoice(categoryButton, "分类或榜单", null);
            categoryButton.IsEnabled = false;
            pageNumber = 1;
            resultOffset = previousCount = 0;
            results.ItemsSource = null;
            paging.Visibility = Visibility.Collapsed;
            var source = selectedSource.Data;
            lastExploreSource = source.S("id");
            using var loading = new CancellationTokenSource();
            request = loading;
            status.Text = "正在读取分类…";
            try
            {
                await initialization;
                loading.Token.ThrowIfCancellationRequested();
                var reply = await engine.RunAsync("exploreCategories", new() { ["source"] = source.DeepClone() }, loading.Token);
                if (loading.IsCancellationRequested) return;
                categories = reply.Objects().Select(category => new ExploreOption(category, category.S("title"))).ToArray();
                if (categories.Length == 0) { status.Text = "此书源没有可用的分类入口"; return; }
                selectedCategory = categories[0];
                SetExploreChoice(categoryButton, "分类或榜单", selectedCategory);
                categoryButton.IsEnabled = true;
                if (categories.Length > 1)
                {
                    // Only the shortcuts have permanent controls. The full picker stays virtualized.
                    foreach (var choice in categories.Take(7))
                    {
                        var button = new ToggleButton
                        {
                            Content = new TextBlock { Text = choice.Name, MaxWidth = 128, TextTrimming = TextTrimming.CharacterEllipsis },
                            Tag = choice, IsChecked = choice == selectedCategory
                        };
                        AutomationProperties.SetName(button, choice.Name);
                        ToolTipService.SetToolTip(button, choice.Name);
                        button.Click += (_, _) => { button.IsChecked = true; SelectCategory(choice); };
                        shortcuts.Children.Add(button);
                    }
                    strip.Visibility = Visibility.Visible;
                }
            }
            catch (Exception e) { if (!loading.IsCancellationRequested) status.Text = e.Message; return; }
            finally { if (request == loading) request = null; }
            await LoadBooksAsync(1);
        }

        async Task LoadBooksAsync(int target)
        {
            if (selectedCategory is not { } choice || target < 1) return;
            request?.Cancel();
            using var loading = new CancellationTokenSource();
            request = loading;
            var category = choice.Data;
            var source = selectedSource.Data;
            previous.IsEnabled = next.IsEnabled = false;
            status.Text = "正在加载书单…";
            results.ItemsSource = null;
            try
            {
                var reply = await engine.RunAsync("exploreBooks", new()
                {
                    ["source"] = source.DeepClone(), ["url"] = category.S("url"), ["page"] = target
                }, loading.Token);
                if (loading.IsCancellationRequested) return;
                var books = reply.Objects().ToArray();
                if (target == 1) resultOffset = 0;
                else if (target > pageNumber) resultOffset += previousCount;
                else if (target < pageNumber) resultOffset = Math.Max(0, resultOffset - books.Length);
                pageNumber = target;
                previousCount = books.Length;
                var ranked = choice.Name.Contains('榜') || choice.Name.Contains("排行", StringComparison.Ordinal);
                results.ItemsSource = books.Select((hit, i) => new ExploreBookRow(new SearchResult(hit), ranked ? resultOffset + i + 1 : 0)).ToArray();
                SizeCards();
                status.Text = books.Length > 0 ? $"{books.Length} 本书" : "此页没有书籍";
                paging.Visibility = category.B("paged") ? Visibility.Visible : Visibility.Collapsed;
                pageLabel.Text = $"第 {target} 页";
                previous.IsEnabled = target > 1;
                next.IsEnabled = books.Length > 0;
            }
            catch (Exception e)
            {
                if (loading.IsCancellationRequested) return;
                status.Text = e.Message;
                previous.IsEnabled = pageNumber > 1;
                next.IsEnabled = paging.Visibility == Visibility.Visible;
            }
            finally { if (request == loading) request = null; }
        }

        var filters = Ui.Columns("*,*,Auto", sourceButton, categoryButton, retry);
        filters.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filters.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filters.RowSpacing = 6;
        foreach (var control in new FrameworkElement[] { sourceButton, categoryButton, retry })
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(control, 1);
        }
        var sourceLabel = Ui.Text("书源", 13);
        var categoryLabel = Ui.Text("分类或榜单", 13);
        Grid.SetColumn(categoryLabel, 1);
        filters.Children.Add(sourceLabel);
        filters.Children.Add(categoryLabel);
        var controls = Ui.Stack(filters, strip);
        controls.Spacing = 12;
        var layout = PageLayout(header, controls, Ui.Columns("*,Auto", status, paging), results);
        layout.Loaded += (_, _) => _ = LoadCategoriesAsync();
        layout.Unloaded += (_, _) => request?.Cancel();
        return layout;
    }

    private DropDownButton ExplorePicker(string label, string placeholder, Func<ExploreOption[]> choices,
        Func<ExploreOption?> selected, Action<ExploreOption> select)
    {
        var button = new DropDownButton
        {
            Content = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis },
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left
        };
        SetExploreChoice(button, label, selected());
        var filter = new TextBox { PlaceholderText = placeholder };
        AutomationProperties.SetName(filter, placeholder);
        var list = new ListView
        {
            IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = Ui.Template("""<TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>""")
        };
        AutomationProperties.SetName(list, "可浏览" + label);
        var empty = Ui.Text("没有匹配的选项", 13, true);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        var rows = new Grid();
        rows.Children.Add(list);
        rows.Children.Add(empty);
        // The finite list viewport lets WinUI recycle rows even at the end of a long list.
        var body = Ui.Rows("Auto,*", filter, rows);
        body.RowSpacing = 8;
        var flyout = new Flyout { Content = body, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        button.Flyout = flyout;

        void RefreshList()
        {
            var query = filter.Text.Trim();
            var items = choices();
            var matches = query.Length == 0 ? items : items.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Group.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = matches;
            var choice = selected();
            list.SelectedItem = choice is not null && matches.Contains(choice) ? choice : null;
            empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        filter.TextChanged += (_, _) => RefreshList();
        flyout.Opening += (_, _) =>
        {
            body.Width = Math.Max(200, Math.Min(DialogWidth(420), button.ActualWidth + 24));
            body.Height = Math.Min(Math.Clamp(root.ActualHeight - 240, 156, 380), 56 + choices().Length * 38.0);
            filter.Text = "";
            RefreshList();
        };
        flyout.Opened += (_, _) =>
        {
            if (list.SelectedItem is { } item) list.ScrollIntoView(item);
            filter.Focus(FocusState.Programmatic);
        };
        list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is not ExploreOption choice) return;
            flyout.Hide();
            if (ReferenceEquals(selected(), choice)) return;
            SetExploreChoice(button, label, choice);
            select(choice);
        };
        return button;
    }

    private static void SetExploreChoice(DropDownButton button, string label, ExploreOption? choice)
    {
        ((TextBlock)button.Content).Text = choice?.Name ?? "选择" + label;
        AutomationProperties.SetName(button, choice is null ? "选择" + label : $"选择{label}，当前为 {choice.Name}");
    }
}

public sealed record ExploreOption(JsonObject Data, string Name, string Group = "");

public sealed record ExploreBookRow(SearchResult Book, int Rank)
{
    public string Name => Book.Name;
    public string? Cover => Book.Cover;
    public Visibility RankVisibility => Rank > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Microsoft.UI.Xaml.Media.Brush RankBrush => Rank switch
    {
        1 => new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 153, 94, 23)),
        2 => new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 79, 99, 121)),
        3 => new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 145, 75, 52)),
        _ => new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 87, 100, 103))
    };
    public Microsoft.UI.Xaml.Media.Brush CoverTint => Ui.CoverTint(Name);
    public string Metadata => string.Join("  ·  ", new[] { Book.Hits[0].S("author"), Book.Hits[0].S("kind") }.Where(s => s.Length > 0));
    public string LastChapter => Book.Hits[0].S("lastChapter");
    public string RankLabel => Rank > 0 ? $"{Rank:00}" : "";
}
