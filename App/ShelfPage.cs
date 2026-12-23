using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Legado.UI3.Core;

namespace Legado.UI3;

public sealed partial class MainWindow
{
    private static readonly string[] SortLabels = ["最近阅读", "最近加入", "书名", "作者", "阅读进度", "最近更新"];
    private static readonly string[] SortKeys = ["recent", "created", "name", "author", "progress", "updated"];
    private static readonly string[] SizeKeys = ["sm", "md", "lg"];

    private int shelfStatus;
    private string shelfGroup = "", shelfKind = "", shelfSelected = "", shelfQuery = "";
    private Func<JsonObject, Action>? captureShelfPosition;
    private Action? returnToShelf;
    private readonly HashSet<string> checkingShelfBooks = new(StringComparer.Ordinal);

    private FrameworkElement ShelfPage()
    {
        var (coverSize, titleSize, titleColumns) = store.Settings.S("shelfSize") switch
        {
            "sm" => (116, 15, 5),
            "lg" => (184, 20, 7),
            _ => (152, 18, 6)
        };
        var books = store.Books.Objects().Select(book => new BookRow(book, store.Progress, titleColumns)).ToArray();
        var add = ActionButton("导入本地书", ImportBooksAsync, true);
        if (books.Length == 0)
        {
            var empty = Ui.Stack(Ui.Text("书架里还没有书", 20), Ui.Text("可拖入 TXT 或 EPUB 文件，也可以搜索在线书。", 14, true));
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.VerticalAlignment = VerticalAlignment.Center;
            return PageLayout(PageHeader("书架", Ui.Row(Button("搜索", () => SelectPage("search")), add)), empty);
        }

        var search = new TextBox { Width = 190, PlaceholderText = "搜索书架", Text = shelfQuery };
        AutomationProperties.SetName(search, "搜索书架");
        var headerActions = Ui.Row(search, add);
        var actionStrip = Ui.AdaptiveCommands(headerActions);
        actionStrip.HorizontalAlignment = HorizontalAlignment.Right;
        var header = Ui.Columns("Auto,*", Ui.Text("我的书架", 28), actionStrip);
        header.SizeChanged += (_, _) =>
        {
            var fixedWidth = headerActions.Children.Where(child => child != search)
                .Sum(child => child.DesiredSize.Width) + (headerActions.Children.Count - 1) * headerActions.Spacing;
            var available = header.ActualWidth - header.Children[0].DesiredSize.Width - header.ColumnSpacing;
            search.Width = Math.Clamp(available - fixedWidth, 110, 190);
        };
        ((TextBlock)header.Children[0]).FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var groupList = store.State["groups"].Objects().ToArray();
        var groups = Ui.Combo(new[] { "全部分组" }.Concat(groupList.Select(group => group.S("name"))),
            Array.FindIndex(groupList, group => group.S("id") == shelfGroup) + 1);
        var kinds = Ui.Combo(["全部书籍", "本地", "在线"], shelfKind == "local" ? 1 : shelfKind == "online" ? 2 : 0);
        var sort = Ui.Combo(SortLabels, Math.Max(0, Array.IndexOf(SortKeys, store.Settings.S("shelfSort"))));
        AutomationProperties.SetName(groups, "书籍分组");
        AutomationProperties.SetName(kinds, "书籍类型");
        AutomationProperties.SetName(sort, "书架排序");
        var gridMode = ShelfViewButton("封面网格", "\uE80A");
        var listMode = ShelfViewButton("紧凑列表", "\uE8FD");
        var newGroup = ActionButton("新建分组", CreateGroupAsync);
        var tabs = new SelectorBar();
        foreach (var label in new[] { "全部", "在读", "未读", "已读完" })
            tabs.Items.Add(new SelectorBarItem { Text = label });
        tabs.SelectedItem = tabs.Items[shelfStatus];
        var filter = new Button { Content = "筛选", Flyout = new Flyout { Content = Ui.Stack(groups, kinds, newGroup) } };
        sort.Width = 124;
        tabs.VerticalAlignment = VerticalAlignment.Center;
        foreach (var control in new Control[] { filter, sort, gridMode, listMode })
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            control.MinHeight = 32;
        }
        var views = Ui.Row(gridMode, listMode);
        views.Spacing = 4;
        var tools = Ui.Row(filter, sort, views);
        tools.VerticalAlignment = VerticalAlignment.Center;
        tools.HorizontalAlignment = HorizontalAlignment.Right;
        var filters = Ui.Columns("*,Auto", tabs, tools);
        filters.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filters.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filters.SizeChanged += (_, e) =>
        {
            var stacked = e.NewSize.Width < 540;
            Grid.SetColumnSpan(tabs, stacked ? 2 : 1);
            Grid.SetRow(tools, stacked ? 1 : 0);
            Grid.SetColumn(tools, stacked ? 0 : 1);
            Grid.SetColumnSpan(tools, stacked ? 2 : 1);
            tools.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            filters.RowSpacing = stacked ? 4 : 0;
        };
        var covers = new GridView
        {
            SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = Ui.Template($$"""
                <StackPanel Width="{{coverSize}}" Spacing="6" Padding="5,6,5,13">
                  <Border Height="{{(coverSize - 10) * 3 / 2}}" CornerRadius="6">
                    <Grid Background="{Binding CoverTint}">
                      <Border Margin="8,0,0,0" BorderThickness="1,0,0,0" BorderBrush="#42FFFFFF"/>
                      <Border Margin="11,0,0,0" BorderThickness="1,0,0,0" BorderBrush="#33000000"/>
                      <Grid Margin="20,18,10,16" RowSpacing="8">
                        <Grid.RowDefinitions><RowDefinition Height="*"/><RowDefinition Height="Auto"/></Grid.RowDefinitions>
                        <TextBlock Text="{Binding CoverTitle}" Foreground="#FFFFF5DF" FontFamily="SimSun" FontSize="{{titleSize}}"
                                   TextWrapping="Wrap" TextTrimming="CharacterEllipsis" MaxLines="4"/>
                        <StackPanel Grid.Row="1" Spacing="7">
                          <Border Background="#99F8DB9E" Width="22" Height="1" HorizontalAlignment="Left"/>
                          <TextBlock Text="{Binding Author}" Foreground="#E6FFFFFF" FontSize="11" TextTrimming="CharacterEllipsis"/>
                        </StackPanel>
                      </Grid>
                      <Image Source="{Binding Cover}" Stretch="UniformToFill" AutomationProperties.AccessibilityView="Raw"/>
                      <Button Name="BookActions" HorizontalAlignment="Right" VerticalAlignment="Top" Margin="6"
                              Padding="7" Visibility="Collapsed" AutomationProperties.Name="书籍操作">
                        <FontIcon Glyph="&#xE712;" FontSize="15"/>
                      </Button>
                      <ProgressBar Value="{Binding Percent}" VerticalAlignment="Bottom" Height="3" Background="Transparent" Foreground="#FFF1CB83"/>
                    </Grid>
                  </Border>
                  <TextBlock Text="{Binding Name}" FontWeight="SemiBold" TextTrimming="CharacterEllipsis"/>
                  <TextBlock Text="{Binding Author}" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}" TextTrimming="CharacterEllipsis"/>
                  <TextBlock Text="{Binding NewChapters}" Visibility="{Binding NewChaptersVisibility}"
                             FontSize="12" Foreground="{ThemeResource AccentTextFillColorPrimaryBrush}"/>
                </StackPanel>
                """)
        };
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = Ui.Template("""
                <Grid Padding="8,5" ColumnSpacing="12" BorderThickness="0,0,0,1" BorderBrush="{ThemeResource DividerStrokeColorDefaultBrush}">
                  <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="98"/><ColumnDefinition Width="148"/><ColumnDefinition Width="62"/></Grid.ColumnDefinitions>
                  <Grid ColumnSpacing="10">
                    <Grid.ColumnDefinitions><ColumnDefinition Width="26"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                    <Border Height="36" CornerRadius="3" Background="{Binding CoverTint}"><Image Source="{Binding Cover}" Stretch="UniformToFill" AutomationProperties.AccessibilityView="Raw"/></Border>
                    <StackPanel Grid.Column="1" VerticalAlignment="Center">
                      <TextBlock Text="{Binding Name}" FontWeight="SemiBold" TextTrimming="CharacterEllipsis"/>
                      <TextBlock Text="{Binding NewChapters}" Visibility="{Binding NewChaptersVisibility}"
                                 FontSize="12" Foreground="{ThemeResource AccentTextFillColorPrimaryBrush}"/>
                    </StackPanel>
                  </Grid>
                  <TextBlock Grid.Column="1" Text="{Binding Author}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
                  <TextBlock Grid.Column="2" Text="{Binding Chapter}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
                  <TextBlock Grid.Column="3" Text="{Binding ProgressLabel}" HorizontalAlignment="Right" VerticalAlignment="Center"/>
                </Grid>
                """)
        };
        list.ItemContainerStyle = new Style(typeof(ListViewItem));
        list.ItemContainerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        var listHead = Ui.Columns("*,98,148,62", Ui.Text("书名", 13, true), Ui.Text("作者", 13, true),
            Ui.Text("上次读到", 13, true), new TextBlock { Text = "进度", FontSize = 13, Opacity = .76, HorizontalAlignment = HorizontalAlignment.Right });
        listHead.Margin = new(20, 0, 20, 2);
        var compactList = Ui.Rows("Auto,*", listHead, list);
        compactList.RowSpacing = 4;

        var noMatch = Ui.Text("没有符合筛选条件的书籍", 15, true);
        noMatch.HorizontalAlignment = HorizontalAlignment.Center;
        var items = new Grid { Children = { covers, compactList, noMatch } };
        var details = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(details, "书籍详情面板");
        var backdrop = new Border { Opacity = .13, CornerRadius = new(12) };
        BookRow? selected = null;
        var quickRead = ActionButton("继续阅读", () => selected is { } row ? OpenReaderAsync(row.Data) : Task.CompletedTask, true);
        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var more = new Button { Content = "详情", Flyout = flyout };
        flyout.Opening += (_, _) =>
        {
            if (selected is not { } row) return;
            var sheet = Ui.Scroll(ShelfDetails(row, flyout.Hide));
            sheet.Width = DialogWidth(292);
            sheet.MaxHeight = Math.Clamp(root.ActualHeight - 140, 200, 480);
            flyout.Content = sheet;
        };
        // Keep a valid presenter before the first opening.
        flyout.Content = new Grid();
        var update = ActionButton("更新目录", async () =>
        {
            if (selected is not { } row) return;
            await CheckShelfBookAsync(row.Data);
            row.UpdateReadingProgress(store.Progress);
            if (row == selected) RenderBook(row);
            ShowNotice(ShelfUpdateText(row.Data));
        });
        var quick = Ui.Columns("Auto,Auto,Auto", update, more, quickRead);
        quick.ColumnSpacing = 8;
        quick.VerticalAlignment = VerticalAlignment.Center;
        var banner = Ui.Columns("*,Auto", details, quick);
        banner.Padding = new(16, 12, 16, 12);
        var feature = new Grid { Children = { backdrop, banner } };
        void UpdateActions() => update.Visibility = feature.ActualWidth >= 700 && selected is { } row && CanRefreshShelfToc(row.Data)
            ? Visibility.Visible : Visibility.Collapsed;
        feature.SizeChanged += (_, _) => UpdateActions();
        flyout.Closed += (_, _) =>
        {
            details.Tag = null;
            ArrangeDetails();
        };
        var split = Ui.Rows("Auto,Auto,*", feature, filters, items);
        split.RowSpacing = 10;
        var listVisible = store.Settings.B("shelfList");
        var synchronizing = false;
        var updatingViewButtons = false;

        void ArrangeDetails()
        {
            UpdateActions();
            feature.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
            if (selected is not { } row || ReferenceEquals(details.Tag, row)) return;
            RenderBook(row);
        }
        void RenderBook(BookRow row)
        {
            details.Tag = row;
            backdrop.Background = row.CoverTint;
            var title = Ui.Text(row.Name, 21);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var chapter = Ui.Text($"{row.Author}  ·  {row.Chapter}", 13, true);
            foreach (var line in new[] { title, chapter })
            {
                line.MaxLines = 1;
                line.TextTrimming = TextTrimming.CharacterEllipsis;
            }
            var progress = new ProgressBar { Value = row.Percent, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(progress, "全书阅读进度");
            var track = Ui.Columns("*,Auto", progress, Ui.Text(row.ProgressLabel, 12, true));
            var description = Ui.Stack(title, chapter, track);
            description.Spacing = 4;
            description.VerticalAlignment = VerticalAlignment.Center;
            details.Content = Ui.Columns("Auto,*", ShelfThumbnail(row), description);
        }
        void SelectBook(BookRow? row)
        {
            selected = row;
            if (row is not null) shelfSelected = row.Id;
            synchronizing = true;
            try { covers.SelectedItem = row; list.SelectedItem = row; }
            finally { synchronizing = false; }
            quickRead.Content = row?.ReadLabel ?? "开始阅读";
            ArrangeDetails();
        }
        void UpdateView()
        {
            covers.Visibility = listVisible ? Visibility.Collapsed : Visibility.Visible;
            compactList.Visibility = listVisible ? Visibility.Visible : Visibility.Collapsed;
            updatingViewButtons = true;
            try { gridMode.IsChecked = !listVisible; listMode.IsChecked = listVisible; }
            finally { updatingViewButtons = false; }
        }
        void SetView(bool showList)
        {
            if (listVisible != showList)
            {
                listVisible = showList;
                store.Settings["shelfList"] = showList;
                SaveSoon();
            }
            UpdateView();
            if (selected is { } row) ((ListViewBase)(showList ? list : covers)).ScrollIntoView(row);
        }
        void Refresh()
        {
            shelfGroup = groups.SelectedIndex > 0 ? groupList[groups.SelectedIndex - 1].S("id") : "";
            shelfKind = kinds.SelectedIndex == 1 ? "local" : kinds.SelectedIndex == 2 ? "online" : "";
            shelfQuery = search.Text;
            var query = shelfQuery.Trim();
            filter.Content = shelfGroup == "" && shelfKind == "" ? "筛选" : "已筛选";
            var visible = books.Where(book => (shelfStatus switch
            {
                1 => book.Progress.Length > 0 && book.Percent < 100,
                2 => book.Progress.Length == 0,
                3 => book.Percent >= 100,
                _ => true
            }) && (shelfGroup == "" || book.Data.S("groupId", "g_default") == shelfGroup) &&
                (shelfKind == "" || (book.Data.S("kind") == "local") == (shelfKind == "local")) &&
                (query.Length == 0 || book.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || book.Author.Contains(query, StringComparison.OrdinalIgnoreCase)));
            var chinese = StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), true);
            var sorted = store.Settings.S("shelfSort") switch
            {
                "name" => visible.OrderBy(book => book.Name, chinese),
                "author" => visible.OrderBy(book => book.Author, chinese),
                "created" => visible.OrderByDescending(book => book.Data.D("createdAt")),
                "updated" => visible.OrderByDescending(book => book.Data.D("updatedAt")),
                "progress" => visible.OrderByDescending(book => book.Percent),
                _ => visible.OrderByDescending(book => store.Progress[book.Id].D("at")).ThenByDescending(book => book.Data.D("createdAt"))
            };
            var rows = sorted.ToArray();
            synchronizing = true;
            try { covers.ItemsSource = rows; list.ItemsSource = rows; }
            finally { synchronizing = false; }
            SelectBook(rows.FirstOrDefault(book => book.Id == shelfSelected) ??
                rows.Where(book => store.Progress[book.Id] is not null).MaxBy(book => store.Progress[book.Id].D("at")) ?? rows.FirstOrDefault());
            noMatch.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (var view in new ListViewBase[] { covers, list })
        {
            AutomationProperties.SetName(view, ReferenceEquals(view, covers) ? "封面书架" : "紧凑书架");
            view.SelectionChanged += (_, _) =>
            {
                if (!synchronizing && view.SelectedItem is BookRow row) SelectBook(row);
            };
            view.ContainerContentChanging += (_, e) =>
            {
                if (view == covers)
                {
                    e.ItemContainer.PointerEntered -= ShowBookActions;
                    e.ItemContainer.PointerExited -= HideBookActions;
                    HideBookActions(e.ItemContainer, null);
                    if (!e.InRecycleQueue)
                    {
                        e.ItemContainer.PointerEntered += ShowBookActions;
                        e.ItemContainer.PointerExited += HideBookActions;
                    }
                }
                if (!e.InRecycleQueue && e.Item is BookRow row) e.ItemContainer.ContextFlyout = BookMenu(row.Data);
            };
            view.AddHandler(UIElement.DoubleTappedEvent, new Microsoft.UI.Xaml.Input.DoubleTappedEventHandler((_, e) =>
            {
                for (var node = e.OriginalSource as DependencyObject; node is not null && node != view; node = VisualTreeHelper.GetParent(node))
                {
                    if (node is not Microsoft.UI.Xaml.Controls.Primitives.SelectorItem { Content: BookRow row }) continue;
                    e.Handled = true;
                    _ = RunAsync(() => OpenReaderAsync(row.Data));
                    break;
                }
            }), true);
            var enter = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.Enter, ScopeOwner = view };
            enter.Invoked += (sender, args) =>
            {
                if (view.SelectedItem is not BookRow row) return;
                args.Handled = true;
                _ = RunAsync(() => OpenReaderAsync(row.Data));
            };
            view.KeyboardAccelerators.Add(enter);
        }
        gridMode.Checked += (_, _) => { if (!updatingViewButtons) SetView(false); };
        listMode.Checked += (_, _) => { if (!updatingViewButtons) SetView(true); };
        gridMode.Unchecked += (_, _) => { if (!updatingViewButtons && !listVisible) UpdateView(); };
        listMode.Unchecked += (_, _) => { if (!updatingViewButtons && listVisible) UpdateView(); };
        groups.SelectionChanged += (_, _) => Refresh();
        kinds.SelectionChanged += (_, _) => Refresh();
        search.TextChanged += (_, _) => Refresh();
        sort.SelectionChanged += (_, _) => { store.Settings["shelfSort"] = SortKeys[Math.Max(0, sort.SelectedIndex)]; SaveSoon(); Refresh(); };
        tabs.SelectionChanged += (_, _) =>
        {
            if (tabs.SelectedItem is null) return;
            shelfStatus = tabs.Items.IndexOf(tabs.SelectedItem);
            Refresh();
        };
        if (books.Any(row => row.Data.S("kind") == "online"))
            headerActions.Children.Insert(1, ActionButton("批量检查更新", () => ChooseShelfUpdatesAsync(
                (listVisible ? (ListViewBase)list : covers).Items.OfType<BookRow>().Where(row => row.Data.S("kind") == "online").ToArray(),
                row =>
                {
                    if (!ReferenceEquals(selected, row)) return;
                    details.Tag = null;
                    ArrangeDetails();
                })));
        UpdateView();
        Refresh();
        captureShelfPosition = book =>
        {
            ListViewBase view = listVisible ? list : covers;
            var scroll = ShelfScrollViewer(view);
            var offset = scroll?.VerticalOffset ?? 0;
            var width = view.ActualWidth;
            var firstIndex = view.ItemsPanelRoot switch
            {
                ItemsWrapGrid wrap => wrap.FirstVisibleIndex,
                ItemsStackPanel stack => stack.FirstVisibleIndex,
                _ => -1
            };
            var first = firstIndex >= 0 && firstIndex < view.Items.Count ? view.Items[firstIndex] : null;
            var inset = first is not null && scroll is not null && view.ContainerFromItem(first) is FrameworkElement firstContainer
                ? firstContainer.TransformToVisual(scroll).TransformPoint(default).Y : 0;

            return () =>
            {
                // Keep the visible order when returning. A new sort or filter still reads the updated progress.
                var opened = view.Items.OfType<BookRow>().FirstOrDefault(row => ReferenceEquals(row.Data, book));
                opened?.UpdateReadingProgress(store.Progress);
                if (opened is not null && (shelfStatus == 2 || shelfStatus == 1 && opened.Percent >= 100 ||
                    shelfStatus == 3 && opened.Percent < 100)) Refresh();
                details.Tag = null;
                SelectBook(selected);
                root.UpdateLayout();
                if (ShelfScrollViewer(view) is not { } target) return;
                var destination = offset;
                if (first is not null && Math.Abs(width - view.ActualWidth) > .5)
                {
                    view.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
                    view.UpdateLayout();
                    if (view.ContainerFromItem(first) is FrameworkElement container)
                        destination = target.VerticalOffset + container.TransformToVisual(target).TransformPoint(default).Y - inset;
                }
                target.ChangeView(null, Math.Clamp(destination, 0, target.ScrollableHeight), null, true);
                view.UpdateLayout();
                if (selected is not null && view.ContainerFromItem(selected) is Control item)
                {
                    var top = item.TransformToVisual(target).TransformPoint(default).Y;
                    if (top >= 0 && top + item.ActualHeight <= target.ViewportHeight)
                        item.Focus(FocusState.Programmatic);
                }
            };
        };
        return PageLayout(header, split);
    }

    private static void ShowBookActions(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        if (sender is GridViewItem { ContentTemplateRoot: FrameworkElement template } item && template.FindName("BookActions") is Button button)
        {
            button.Flyout = item.ContextFlyout;
            button.Visibility = Visibility.Visible;
        }
    }

    private static void HideBookActions(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs? args)
    {
        if (sender is GridViewItem { ContentTemplateRoot: FrameworkElement template } && template.FindName("BookActions") is Button button)
            button.Visibility = Visibility.Collapsed;
    }

    private static ScrollViewer? ShelfScrollViewer(ListViewBase view)
    {
        for (DependencyObject? node = view.ItemsPanelRoot; node is not null && node != view; node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer scroll) return scroll;
        return null;
    }

    private static Microsoft.UI.Xaml.Controls.Primitives.ToggleButton ShelfViewButton(string label, string glyph)
    {
        var button = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = new FontIcon { Glyph = glyph, FontSize = 16 } };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private static Border ShelfThumbnail(BookRow row)
    {
        const double width = 64;
        var cover = new Border { Width = width, Height = 96, CornerRadius = new(6), Background = row.CoverTint };
        AutomationProperties.SetAccessibilityView(cover, AccessibilityView.Raw);
        var coverTitle = new TextBlock
        {
            Text = BookRow.BalancedTitle(row.Name, 3), FontFamily = new("SimSun"), FontSize = 14,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 4,
            Margin = new(10, 10, 5, 5),
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            VerticalAlignment = VerticalAlignment.Top
        };
        var spine = new Border
        {
            Margin = new(4, 0, 0, 0), BorderThickness = new(1, 0, 0, 0),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.White), Opacity = .26
        };
        var coverLayer = new Grid { Children = { spine, coverTitle } };
        if (row.Cover is { } uri)
            coverLayer.Children.Add(new Image { Source = new BitmapImage(new Uri(uri)) { DecodePixelWidth = (int)width * 2 },
                Stretch = Stretch.UniformToFill });
        cover.Child = coverLayer;
        return cover;
    }

    private FrameworkElement ShelfDetails(BookRow row, Action? dismiss = null)
    {
        var cover = ShelfThumbnail(row);

        var title = Ui.Text(row.Name, 21);
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        title.MaxLines = 2;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var names = Ui.Stack(title, Ui.Text(row.Author, 14, true));
        names.Spacing = 4;
        names.VerticalAlignment = VerticalAlignment.Center;
        var progress = new ProgressBar { Value = row.Percent, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(progress, "全书阅读进度");
        var chapter = Ui.Text(row.Chapter, 14, true);
        chapter.MaxLines = 2;
        chapter.TextTrimming = TextTrimming.CharacterEllipsis;
        var reading = Ui.Stack(chapter);
        reading.Spacing = 8;
        var progressLabel = Ui.Text(row.Progress, 13, true);
        if (row.Progress.Length > 0) reading.Children.Add(Ui.Columns("*,Auto", progress, progressLabel));
        var read = ActionButton(row.ReadLabel, () => { dismiss?.Invoke(); return OpenReaderAsync(row.Data); }, true);
        read.HorizontalAlignment = HorizontalAlignment.Stretch;
        read.HorizontalContentAlignment = HorizontalAlignment.Center;
        var content = Ui.Stack(Ui.Columns("Auto,*", cover, names), reading, read);
        content.Spacing = 12;
        content.Padding = new(2, 5, 4, 12);
        if (CanRefreshShelfToc(row.Data))
        {
            var latest = Ui.Text(ShelfUpdateText(row.Data), 13, true);
            AutomationProperties.SetLiveSetting(latest, AutomationLiveSetting.Polite);
            content.Children.Add(Ui.Stack(latest, ActionButton("更新目录", async () =>
            {
                await CheckShelfBookAsync(row.Data);
                row.UpdateReadingProgress(store.Progress);
                latest.Text = ShelfUpdateText(row.Data);
                chapter.Text = row.Chapter;
                progress.Value = row.Percent;
                progressLabel.Text = row.Progress;
            })));
        }
        if (row.Data.S("intro") is { Length: > 0 } intro)
        {
            var summary = Ui.Text(intro.Trim(), 13, true);
            summary.MaxLines = 6;
            summary.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.Add(summary);
        }
        return content;
    }
    private void AddMenuAction(MenuFlyout menu, string caption, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = caption };
        item.Click += (_, _) => _ = RunAsync(action);
        menu.Items.Add(item);
    }

    private static bool CanRefreshShelfToc(JsonObject book) => book.S("kind") == "online" ||
        (book.S("kind") is "web" or "comic") && (book["webRule"] as JsonObject)?["toc"] is JsonObject;

    private static string ShelfUpdateText(JsonObject book)
    {
        var chapter = book["chapters"].Objects().LastOrDefault().S("title");
        var latest = chapter.Length > 0 ? $"最新章  {chapter}" : "";
        var checkedText = book["tocCheckedAt"] is null ? "" :
            book["tocAdded"] is null ? "目录已刷新" :
            book.I("tocAdded") is > 0 and var added ? $"新增 {added} 章" : "暂无新章";
        return string.Join("\n", new[] { checkedText, latest }.Where(line => line.Length > 0));
    }

    private async Task CheckShelfBookAsync(JsonObject book)
    {
        var id = book.S("id");
        if (!checkingShelfBooks.Add(id)) throw new IOException("这本书正在检查更新");
        try { await RefreshTocAsync(book, shelfCheck: true); }
        finally { checkingShelfBooks.Remove(id); }
    }

    private async Task ChooseShelfUpdatesAsync(BookRow[] candidates, Action<BookRow> onChecked)
    {
        if (candidates.Length == 0) { ShowNotice("当前筛选结果没有可检查的在线书"); return; }
        var selection = new ListView
        {
            Height = Math.Clamp(root.ActualHeight - 310, 150, 320), Width = DialogWidth(440),
            SelectionMode = ListViewSelectionMode.Multiple, ItemsSource = candidates,
            ItemTemplate = Ui.Template("""<TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis"/>""")
        };
        var dialog = new ContentDialog
        {
            Title = "批量检查更新", Content = selection, XamlRoot = root.XamlRoot,
            PrimaryButtonText = "检查所选", CloseButtonText = "取消", IsPrimaryButtonEnabled = false
        };
        selection.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = selection.SelectedItems.Count > 0;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var books = selection.SelectedItems.OfType<BookRow>().ToArray();
        int done = 0, changed = 0, failed = 0;
        var failures = new List<string>();
        foreach (var row in books)
        {
            ShowNotice($"正在检查 {++done}/{books.Length} 本 · {row.Name}");
            try
            {
                await CheckShelfBookAsync(row.Data);
                if (row.Data.I("tocAdded") > 0) changed++;
                row.UpdateReadingProgress(store.Progress);
                onChecked(row);
            }
            catch (Exception error) when (error is IOException or TimeoutException or HttpRequestException)
            { failed++; failures.Add($"{row.Name}：{error.Message}"); }
        }
        var summary = $"已检查 {done} 本，{changed} 本有新章" + (failed > 0 ? $"，{failed} 本失败" : "");
        ShowNotice(summary, failed > 0);
        if (failures.Count > 0)
        {
            var errors = Ui.Scroll(Ui.Text(string.Join("\n", failures), 13));
            errors.MaxHeight = 320;
            await DialogAsync(summary, errors);
        }
    }

    private MenuFlyout BookMenu(JsonObject book)
    {
        var menu = new MenuFlyout();
        AddMenuAction(menu, "阅读", () => OpenReaderAsync(book));
        var group = new MenuFlyoutSubItem { Text = "移动到分组" };
        foreach (var entry in store.State["groups"].Objects())
        {
            var item = new MenuFlyoutItem { Text = entry.S("name") };
            item.Click += (_, _) => _ = RunAsync(async () => { book["groupId"] = entry.S("id"); await store.SaveAsync(); Navigate("shelf"); });
            group.Items.Add(item);
        }
        menu.Items.Add(group);
        if (CanRefreshShelfToc(book))
        {
            AddMenuAction(menu, "更新目录", async () =>
            {
                await CheckShelfBookAsync(book);
                Navigate("shelf");
                ShowNotice(ShelfUpdateText(book));
            });
        }
        if (book.S("kind") == "online") AddMenuAction(menu, "换源", () => SwitchSourceAsync(book));
        AddMenuAction(menu, "移出书架", async () =>
        {
            if (!await ConfirmAsync("移出书架", $"移出《{book.S("name")}》？", "移出")) return;
            store.Books.Remove(book);
            await store.SaveAsync();
            Navigate("shelf");
        });
        return menu;
    }

    private async Task CreateGroupAsync()
    {
        var input = new TextBox { Header = "分组名称", Width = 320, MaxLength = 40 };
        if (await DialogAsync("新建分组", input, "创建") != ContentDialogResult.Primary) return;
        var name = input.Text.Trim();
        if (name.Length == 0 || store.State["groups"].Objects().Any(g => g.S("name") == name))
        { ShowNotice("请输入一个未使用的分组名称", true); return; }
        store.State["groups"]!.AsArray().Add(new JsonObject { ["id"] = J.Id("G"), ["name"] = name });
        await store.SaveAsync();
        Navigate("shelf");
    }

}
