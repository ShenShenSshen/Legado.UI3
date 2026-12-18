using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Legado.UI3.Core;

internal static class FeedbackReport
{
    private const int LogTailBytes = 64 * 1024;
    internal const string RuntimeLog = "errors.log";
    internal const string StartupLog = "startup-error.txt";

    // Only these labels and counts leave the log reader. Exception messages and stack traces can contain secrets.
    private static readonly Dictionary<string, string> KnownErrors = new(StringComparer.Ordinal)
    {
        ["System.Net.Http.HttpRequestException"] = "网络请求",
        ["System.Net.Sockets.SocketException"] = "网络连接",
        ["System.Security.Authentication.AuthenticationException"] = "TLS 验证",
        ["System.TimeoutException"] = "超时",
        ["System.Threading.Tasks.TaskCanceledException"] = "任务取消",
        ["System.OperationCanceledException"] = "任务取消",
        ["System.UnauthorizedAccessException"] = "访问权限",
        ["System.IO.FileNotFoundException"] = "文件缺失",
        ["System.IO.IOException"] = "文件或数据读写",
        ["System.IO.InvalidDataException"] = "数据格式",
        ["System.Text.Json.JsonException"] = "JSON 解析",
        ["System.Text.Json.JsonReaderException"] = "JSON 解析",
        ["System.Runtime.InteropServices.COMException"] = "Windows 组件",
        ["System.InvalidOperationException"] = "操作状态"
    };

    internal static string EnvironmentReport() =>
        $"""
        ## 环境
        - Legado·UI3 v{Updates.CurrentVersion}
        - Windows {Environment.OSVersion.Version} · {RuntimeInformation.OSArchitecture}
        - 应用架构 {RuntimeInformation.ProcessArchitecture}
        - 界面语言 {CultureInfo.CurrentUICulture.Name}
        """;

    internal static string Create(string root)
    {
        var report = new StringBuilder(EnvironmentReport());
        report.AppendLine().AppendLine().AppendLine("## 最近日志摘要");
        AppendLog(report, root, RuntimeLog, "运行");
        AppendLog(report, root, StartupLog, "启动");
        return report.ToString().TrimEnd();
    }

    private static void AppendLog(StringBuilder report, string root, string name, string label)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            using var stream = new FileStream(Path.Combine(root, name), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - LogTailBytes);
            stream.Position = Math.Max(0, start - 1);
            var partialLine = start > 0 && stream.ReadByte() != '\n';
            var bytes = new byte[LogTailBytes];
            var count = stream.ReadAtLeast(bytes, bytes.Length, false);
            var tail = Encoding.UTF8.GetString(bytes, 0, count);
            using var reader = new StringReader(tail);
            if (partialLine) reader.ReadLine();
            while (reader.ReadLine() is { } line)
            {
                var space = line.IndexOf(' ');
                if (space != 33 || !DateTimeOffset.TryParseExact(line.AsSpan(0, space), "O",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;

                var separator = line.IndexOf(':', space + 1);
                var type = (separator < 0 ? line[(space + 1)..] : line[(space + 1)..separator]).Trim();
                var category = KnownErrors.GetValueOrDefault(type, "其他错误");
                counts[category] = counts.GetValueOrDefault(category) + 1;
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            report.AppendLine($"- {label}日志暂时无法读取");
            return;
        }

        var summary = string.Join("、",
            counts.OrderByDescending(item => item.Value).ThenBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => $"{item.Key} {item.Value} 次"));
        report.AppendLine(counts.Count == 0 ? $"- {label}日志暂无记录" : $"- {label}错误：{summary}");
    }

    internal static Uri Draft(bool suggestion, string report = "")
    {
        var title = suggestion ? "[建议] " : "[问题] ";
        var body = suggestion
            ? "## 使用场景\n\n## 希望改进什么\n"
            : $"## 遇到什么问题\n\n## 复现步骤\n1. \n\n## 预期结果\n\n{report}";
        return new($"{Updates.ProjectPage}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}");
    }
}
