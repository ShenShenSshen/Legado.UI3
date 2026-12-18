using Legado.UI3.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Legado.UI3;

public sealed partial class MainWindow
{
    private FrameworkElement AboutSettings()
    {
        var version = Ui.Stack(Ui.Text("Legado·UI3", 22), Ui.Text($"版本 {Updates.CurrentVersion} · Windows x64", 13, true));
        version.Spacing = 2;
        return Ui.Stack(version,
            Ui.Text("启动时自动检查更新。发现新版后，可在应用内下载并重启更新。", 13, true),
            Ui.AdaptiveCommands(ActionButton("检查更新", () => CheckForUpdatesAsync(manual: true), true),
                ActionButton("查看发布记录", () => OpenFeedbackLinkAsync(new(Updates.ReleasePage))),
                ActionButton("上游项目 Legado", () => OpenFeedbackLinkAsync(new("https://github.com/gedoor/legado")))),
            FeedbackSettings());
    }

    private Expander FeedbackSettings()
    {
        var logs = new CheckBox { Content = "附上最近的错误摘要" };
        var preview = new TextBox
        {
            Text = FeedbackReport.EnvironmentReport(), IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, Height = 168, FontFamily = new FontFamily("Consolas")
        };
        AutomationProperties.SetName(preview, "反馈内容预览");
        ScrollViewer.SetVerticalScrollBarVisibility(preview, ScrollBarVisibility.Auto);

        var report = ActionButton("在 GitHub 报告问题", () => OpenFeedbackLinkAsync(FeedbackReport.Draft(false, preview.Text)), true);
        var copy = Button("复制内容", () =>
        {
            var data = new DataPackage();
            data.SetText(preview.Text);
            Clipboard.SetContent(data);
            Clipboard.Flush();
            ShowNotice("反馈内容已复制");
        });
        var save = ActionButton("保存为文本", async () =>
        {
            var snapshot = preview.Text;
            var path = await SaveFileAsync("Legado.UI3-feedback", ".txt");
            if (path is null) return;
            await File.WriteAllTextAsync(path, snapshot);
            ShowNotice("反馈内容已保存");
        });
        var refreshId = 0;
        async Task RefreshAsync()
        {
            var id = ++refreshId;
            report.IsEnabled = copy.IsEnabled = save.IsEnabled = false;
            try
            {
                var content = logs.IsChecked == true
                    ? await Task.Run(() => FeedbackReport.Create(store.Root))
                    : FeedbackReport.EnvironmentReport();
                if (id == refreshId) preview.Text = content;
            }
            finally
            {
                if (id == refreshId) report.IsEnabled = copy.IsEnabled = save.IsEnabled = true;
            }
        }
        logs.Checked += (_, _) => _ = RunAsync(RefreshAsync);
        logs.Unchecked += (_, _) => _ = RunAsync(RefreshAsync);

        return new Expander
        {
            Header = "反馈问题与建议",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = Ui.Stack(
                Ui.Text("报告问题时，这份预览会填入 GitHub 草稿。错误摘要只包含类型和次数。", 13, true),
                Ui.AdaptiveCommands(logs, ActionButton("刷新预览", RefreshAsync)),
                preview,
                Ui.AdaptiveCommands(report,
                    ActionButton("在 GitHub 提建议", () => OpenFeedbackLinkAsync(FeedbackReport.Draft(true)))),
                Ui.AdaptiveCommands(copy, save, ActionButton("打开日志位置", OpenFeedbackLogsAsync)))
        };
    }

    private async Task OpenFeedbackLinkAsync(Uri uri)
    {
        if (!await Launcher.LaunchUriAsync(uri)) ShowNotice("无法打开浏览器", true);
    }

    private async Task OpenFeedbackLogsAsync()
    {
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(store.Root);
        var options = new FolderLauncherOptions();
        foreach (var name in new[] { FeedbackReport.RuntimeLog, FeedbackReport.StartupLog })
            if (await folder.TryGetItemAsync(name) is Windows.Storage.StorageFile log) options.ItemsToSelect.Add(log);
        if (options.ItemsToSelect.Count == 0) { ShowNotice("目前没有错误日志"); return; }
        if (!await Launcher.LaunchFolderAsync(folder, options)) ShowNotice("无法打开日志位置", true);
    }
}
