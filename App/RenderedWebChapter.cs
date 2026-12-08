using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Legado.UI3.Core;

namespace Legado.UI3;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim webChapterNavigation = new(1);
    private readonly Dictionary<(string Url, string Selector), JsonObject> renderedChapters = [];
    private ((string Url, string Selector) Key, Task<JsonObject> Task, CancellationTokenSource Cancellation)? pendingWebChapter;
    private string? webChapterScript;

    private void ResetRenderedChapters()
    {
        pendingWebChapter?.Cancellation.Cancel();
        pendingWebChapter = null;
        renderedChapters.Clear();
    }

    private async Task<JsonObject> GetRenderedChapterAsync(Uri url, string selector)
    {
        var key = (url.GetLeftPart(UriPartial.Query), selector);
        if (renderedChapters.TryGetValue(key, out var cached)) return cached;
        if (pendingWebChapter is { } previous)
        {
            if (previous.Key == key) return await previous.Task;
            previous.Cancellation.Cancel();
        }
        using var cancellation = new CancellationTokenSource();
        var task = ReadRenderedWebChapterAsync(url, selector, cancellation.Token);
        pendingWebChapter = (key, task, cancellation);
        try
        {
            var rendered = await task;
            cancellation.Token.ThrowIfCancellationRequested();
            if (renderedChapters.Count >= 6) renderedChapters.Remove(renderedChapters.Keys.First());
            renderedChapters[key] = rendered;
            return rendered;
        }
        finally
        {
            if (pendingWebChapter?.Cancellation == cancellation) pendingWebChapter = null;
        }
    }

    private async Task<JsonObject> ReadRenderedWebChapterAsync(Uri url, string selector, CancellationToken token)
    {
        await webChapterNavigation.WaitAsync(token);
        try
        {
            void CheckSession()
            {
                token.ThrowIfCancellationRequested();
                if (closing) throw new OperationCanceledException();
            }
            CheckSession();
            var view = await PrepareWebPageAsync(forReading: true);
            CheckSession();
            var core = view.CoreWebView2;
            if (webChapterScript is null)
            {
                var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
                var cleaner = await File.ReadAllTextAsync(Path.Combine(assets, "web-text.js"), token);
                var extractor = await File.ReadAllTextAsync(Path.Combine(assets, "web-chapter.js"), token);
                webChapterScript = "(selector => {\n" + cleaner + "\nreturn " + extractor + "(selector);\n})";
            }
            var script = webChapterScript + "(" + JsonValue.Create(selector)!.ToJsonString() + ")";
            var first = await ReadPageAsync(url);
            var seen = new HashSet<string>(StringComparer.Ordinal) { url.GetLeftPart(UriPartial.Query) };
            var paragraphs = (JsonArray)first["paras"]!;
            var bodies = new HashSet<string>(StringComparer.Ordinal) { paragraphs.ToJsonString() };
            var latest = first;
            for (int page = 0; page < 12 && Uri.TryCreate(latest.S("nextPage"), UriKind.Absolute, out var next); page++)
            {
                CheckSession();
                if (next.Scheme != url.Scheme || next.Authority != url.Authority || next.UserInfo.Length > 0 ||
                    !seen.Add(next.GetLeftPart(UriPartial.Query))) break;
                var following = await ReadPageAsync(next);
                var title = following.S("title");
                if (title.Length > 0 && first.S("title") is { Length: > 0 } initialTitle && title != initialTitle) break;
                var more = (JsonArray)following["paras"]!;
                if (!bodies.Add(more.ToJsonString())) break;
                foreach (var paragraph in more) paragraphs.Add(paragraph?.DeepClone());
                first["next"] ??= following["next"]?.DeepClone();
                latest = following;
            }
            first.Remove("nextPage");
            return first;

            async Task<JsonObject> ReadPageAsync(Uri target)
            {
                var loaded = await NavigateReadingPageAsync(core, target, token);
                for (var attempt = 0; attempt < 24; attempt++)
                {
                    CheckSession();
                    if (!SameWebChapter(core.Source, loaded)) break;
                    var raw = await view.ExecuteScriptAsync(script).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                    CheckSession();
                    if (!SameWebChapter(core.Source, loaded)) break;
                    if (JsonNode.Parse(raw) is JsonObject result)
                    {
                        if (result.B("blocked")) throw new IOException("网页需要登录、订阅或验证");
                        if (result["paras"] is JsonArray { Count: > 0 }) return result;
                    }
                    await Task.Delay(250, token);
                }
                throw new IOException("原网页暂未显示可读正文");
            }
        }
        finally { webChapterNavigation.Release(); }
    }

    private async Task<(Uri Url, JsonObject Data)> InspectCatalogInBrowserAsync(Uri url, CancellationToken token)
    {
        await webChapterNavigation.WaitAsync(token);
        try
        {
            if (closing) throw new OperationCanceledException();
            var view = await PrepareWebPageAsync(forReading: true);
            await NavigateReadingPageAsync(view.CoreWebView2, url, token);
            return await InspectWebDocumentAsync(view, token);
        }
        finally { webChapterNavigation.Release(); }
    }

    private static async Task<Uri> NavigateReadingPageAsync(CoreWebView2 core, Uri url, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completed = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigationId = null;
        var expected = url;
        void Started(CoreWebView2 _, CoreWebView2NavigationStartingEventArgs args)
        {
            if (navigationId is null && SameWebChapter(args.Uri, url)) navigationId = args.NavigationId;
            if (args.IsRedirected && args.NavigationId == navigationId && Uri.TryCreate(args.Uri, UriKind.Absolute, out var redirected) &&
                redirected.Scheme is "http" or "https" && redirected.UserInfo.Length == 0 &&
                string.Equals(redirected.Host, url.Host, StringComparison.OrdinalIgnoreCase))
                expected = redirected;
        }
        void Completed(CoreWebView2 _, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId == navigationId) completed.TrySetResult(args);
        }
        core.NavigationStarting += Started;
        core.NavigationCompleted += Completed;
        try
        {
            core.Navigate(url.AbsoluteUri);
            var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            if (!result.IsSuccess)
            {
                var status = result.WebErrorStatus.ToString();
                throw new IOException(status.Contains("Certificate", StringComparison.Ordinal)
                    ? "浏览器无法验证原网页的 HTTPS 证书" : $"浏览器未能加载原网页（{status}）");
            }
            if (!SameWebChapter(core.Source, expected)) throw new IOException("原网页跳转到了其他页面");
            return expected;
        }
        catch (TimeoutException) { throw new IOException("原网页加载超时"); }
        finally
        {
            core.NavigationStarting -= Started;
            core.NavigationCompleted -= Completed;
        }
    }

    private static bool SameWebChapter(string address, Uri chapter) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        Uri.Compare(uri, chapter, UriComponents.SchemeAndServer | UriComponents.PathAndQuery,
            UriFormat.UriEscaped, StringComparison.Ordinal) == 0;

    private int UpdateRenderedChapter(JsonObject book, JsonObject chapter, int index, Uri url, JsonObject rendered)
    {
        chapter["browserRendered"] = true;
        var chapters = (JsonArray)book["chapters"]!;
        if (rendered.S("title") is { Length: > 0 } title &&
            !chapters.Objects().Any(item => !ReferenceEquals(item, chapter) && SameWebChapter(item.S("url"), url)))
            chapter["title"] = title;
        var previous = Adjacent("previous", "上一章");
        if (index == 0 && previous is not null)
        {
            chapters.Insert(0, previous);
            index++;
            ShiftChapterPositions(book);
        }
        var next = Adjacent("next", "下一章");
        if (index == chapters.Count - 1 && next is not null) chapters.Add(next);
        readerChapters = chapters.Objects().ToArray();
        book["total"] = chapters.Count;
        return index;

        JsonObject? Adjacent(string direction, string label)
        {
            var link = rendered[direction];
            if (!Uri.TryCreate(link.S("url"), UriKind.Absolute, out var neighbor) ||
                neighbor.Scheme != url.Scheme || neighbor.Authority != url.Authority || neighbor.UserInfo.Length > 0 ||
                new Uri(neighbor, ".").AbsolutePath != new Uri(url, ".").AbsolutePath ||
                SameWebChapter(neighbor.AbsoluteUri, url) ||
                chapters.Objects().Any(item => SameWebChapter(item.S("url"), neighbor))) return null;
            return new() { ["url"] = neighbor.GetLeftPart(UriPartial.Query), ["title"] = link.S("title", label), ["browserRendered"] = true };
        }
    }

    private void ShiftChapterPositions(JsonObject book)
    {
        if (book.Parent is null) return;
        var id = book.S("id");
        var entries = store.State["bookmarks"].Objects().Where(entry => entry.S("bookId") == id);
        foreach (var entry in entries) entry["ci"] = entry.I("ci") + 1;
        if (store.Progress[id] is JsonObject progress) progress["ci"] = progress.I("ci") + 1;
    }
}
