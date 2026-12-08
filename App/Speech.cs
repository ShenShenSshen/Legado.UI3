using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;
using Legado.UI3.Core;

namespace Legado.UI3;

public sealed partial class MainWindow
{
    private SpeechPlayback? speech;
    private Button? readerSpeechToggle, readerSpeechStop;
    private MenuFlyoutItem? readerSpeechStopMenu;

    private Task ToggleSpeechAsync()
    {
        if (speech is null) StartSpeech();
        else if (speech.IsPaused) speech.Resume();
        else speech.Pause();
        UpdateSpeechControls();
        return Task.CompletedTask;
    }

    private void StartSpeech(int? chapter = null, int? paragraph = null)
    {
        if (readerBook is null || readerBusy || readingToken == "") return;
        StopSpeech();
        var playback = new SpeechPlayback();
        speech = playback;
        UpdateSpeechControls();
        _ = RunAsync(() => SpeakChaptersAsync(chapter, paragraph, playback));
    }

    private void StopSpeech()
    {
        var running = speech;
        speech = null;
        running?.Stop();
        UpdateSpeechControls();
        if (readerWeb?.CoreWebView2 is not null && readingToken != "") _ = ReaderScriptAsync("highlight", JsonValue.Create(readingIndex), JsonValue.Create(-1));
    }

    private void UpdateSpeechControls()
    {
        var label = speech is null ? "朗读" : speech.IsPaused ? "继续朗读" : "暂停朗读";
        if (readerSpeech is not null) readerSpeech.Content = label;
        if (readerSpeechToggle is not null) readerSpeechToggle.Content = label;
        if (readerSpeechStop is not null) readerSpeechStop.IsEnabled = speech is not null;
        if (readerSpeechStopMenu is not null) readerSpeechStopMenu.IsEnabled = speech is not null;
    }

    private void ShowParagraphSpeechMenu(JsonNode message)
    {
        var chapter = message.I("ci", -1);
        var paragraph = message.I("index", -1);
        if (readerWeb is null || chapter < 0 || chapter >= readerChapters.Length || paragraph < 0) return;
        var token = readingToken;
        var start = new MenuFlyoutItem { Text = "从这段开始" };
        start.Click += (_, _) => { if (token == readingToken) StartSpeech(chapter, paragraph); };
        var menu = new MenuFlyout { Items = { start } };
        menu.ShowAt(readerWeb, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(message.D("x"), message.D("y"))
        });
    }
    private SpeechSynthesizer CreateSpeechSynthesizer()
    {
        var preferences = store.Settings["tts"];
        var synthesizer = new SpeechSynthesizer();
        var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Id == preferences.S("voiceURI"))
            ?? SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        if (voice is not null) synthesizer.Voice = voice;
        synthesizer.Options.SpeakingRate = Math.Clamp(preferences.D("rate", 1), .5, 2);
        synthesizer.Options.AudioPitch = Math.Clamp(preferences.D("pitch", 1), .5, 2);
        return synthesizer;
    }
    private HttpVoice? SelectedHttpVoice()
    {
        var id = store.Settings["tts"].S("voiceURI");
        if (!id.StartsWith("http:", StringComparison.Ordinal)) return null;
        return voiceLibrary.Load().FirstOrDefault(v => v.Id == id) ?? throw new IOException("此网络语音未在本机配置，请重新导入或切换音色");
    }
    private async Task SpeakChaptersAsync(int? selectedChapter, int? selectedParagraph, SpeechPlayback playback)
    {
        using var lifetime = playback;
        var token = playback.Token;
        try
        {
            var start = selectedChapter is null
                ? JsonNode.Parse(await ReaderScriptAsync("speechStart"))
                : null;
            token.ThrowIfCancellationRequested();
            int chapter = selectedChapter ?? start.I("ci", readingIndex);
            int index = selectedParagraph ?? start.I("index");
            while (chapter >= 0 && chapter < readerChapters.Length)
            {
                var raw = await ReaderScriptAsync("chapterText", JsonValue.Create(chapter));
                token.ThrowIfCancellationRequested();
                if (JsonNode.Parse(raw) is not JsonArray text || index < 0 || index >= text.Count) return;
                var custom = SelectedHttpVoice();
                using var synthesizer = custom is null ? CreateSpeechSynthesizer() : null;
                for (; index < text.Count; index++)
                {
                    var paragraph = text[index]?.GetValue<string>() ?? "";
                    if (paragraph == "" || paragraph.StartsWith("data:image/") || paragraph.StartsWith("@img:")) continue;
                    await playback.WaitForResumeAsync();
                    await ReaderScriptAsync("highlight", JsonValue.Create(chapter), JsonValue.Create(index));
                    await SpeakAsync(synthesizer, custom, playback, paragraph);
                }
                await playback.WaitForResumeAsync();
                if (!store.Settings["tts"].B("autoNext", true) || chapter + 1 >= readerChapters.Length) return;
                var next = readerChapters[chapter + 1];
                await ReadChapterAsync(chapter + 1, narration: playback);
                token.ThrowIfCancellationRequested();
                if (readingToken == "" || !ReferenceEquals(readerChapters.ElementAtOrDefault(readingIndex), next)) return;
                chapter = readingIndex;
                index = 0;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(speech, playback))
            {
                speech = null;
                UpdateSpeechControls();
                if (readingToken != "") await ReaderScriptAsync("highlight", JsonValue.Create(readingIndex), JsonValue.Create(-1));
            }
        }
    }
    private async Task SpeakAsync(SpeechSynthesizer? synthesizer, HttpVoice? voice, SpeechPlayback playback, string text)
    {
        var token = playback.Token;
        await playback.WaitForResumeAsync();
        if (voice is null)
        {
            using var stream = await synthesizer!.SynthesizeTextToStreamAsync(text).AsTask(token);
            await playback.PlayAsync(stream, stream.ContentType, 1);
            return;
        }
        var preferences = store.Settings["tts"];
        var rate = Math.Clamp(preferences.D("rate", 1), .5, 2);
        var pitch = Math.Clamp(preferences.D("pitch", 1), .5, 2);
        for (int start = 0; start < text.Length;)
        {
            await playback.WaitForResumeAsync();
            var length = Math.Min(voice.Method == "GET" ? 400 : 1600, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1])) length--;
            var (bytes, mime) = await voice.SynthesizeAsync(text.Substring(start, length), rate, pitch, token);
            using var audio = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
            await playback.PlayAsync(audio, mime, voice.HasRate ? 1 : rate);
            start += length;
        }
    }

    private sealed class SpeechPlayback : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private TaskCompletionSource? resume;
        private Task? clip;
        public MediaPlayer Player { get; } = new();
        public CancellationToken Token => cancellation.Token;
        public bool IsPaused => resume is not null;

        public void Pause()
        {
            resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (clip is { IsCompleted: false }) Player.Pause();
        }

        public void Resume()
        {
            if (resume is null) return;
            if (clip is { IsCompleted: false }) Player.Play();
            var signal = resume;
            resume = null;
            signal.TrySetResult();
        }

        public void Stop() => cancellation.Cancel();

        public void SetTimeout(TimeSpan timeout) => cancellation.CancelAfter(timeout);

        public async Task WaitForResumeAsync()
        {
            while (resume is { } signal) await signal.Task.WaitAsync(Token);
            Token.ThrowIfCancellationRequested();
        }

        public async Task PlayAsync(IRandomAccessStream stream, string mime, double rate)
        {
            await WaitForResumeAsync();
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Finished(MediaPlayer sender, object args) => completion.TrySetResult();
            void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => completion.TrySetException(new IOException(args.ErrorMessage));
            using var source = MediaSource.CreateFromStream(stream, mime);
            Player.MediaEnded += Finished;
            Player.MediaFailed += Failed;
            clip = completion.Task;
            try
            {
                Player.Source = source;
                Player.PlaybackSession.PlaybackRate = rate;
                Player.Play();
                await completion.Task.WaitAsync(Token);
            }
            finally
            {
                clip = null;
                Player.Source = null;
                Player.MediaEnded -= Finished;
                Player.MediaFailed -= Failed;
            }
        }

        public void Dispose()
        {
            Player.Dispose();
            cancellation.Dispose();
        }
    }
    private async Task PreviewSpeechAsync()
    {
        var custom = SelectedHttpVoice();
        using var synthesizer = custom is null ? CreateSpeechSynthesizer() : null;
        using var playback = new SpeechPlayback();
        playback.SetTimeout(TimeSpan.FromSeconds(45));
        await SpeakAsync(synthesizer, custom, playback, "这是一段Legado·UI3朗读试听。");
    }
}
