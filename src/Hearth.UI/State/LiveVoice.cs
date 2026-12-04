using Hearth.Core.Models;
using Hearth.Core.Services;
using Microsoft.JSInterop;

namespace Hearth.UI.State;

public enum LivePhase { Off, Listening, Thinking, Speaking }

/// <summary>One part of a spoken answer, said in <see cref="Bot"/>'s voice (null: Settings → Voice).</summary>
public sealed record LiveReply(string Text, Bot? Bot);

/// <summary>
/// Hands-free conversation: listen for one spoken turn, hand it to the chat, read the reply aloud, listen again.
/// Uses the speech-to-text server when one is set (recording with silence detection), otherwise browser recognition.
/// </summary>
public sealed class LiveVoice(IJSRuntime js, SpeechService speech) : IAsyncDisposable
{
    private CancellationTokenSource? _cts;
    private DotNetObjectReference<LiveVoice>? _ref;

    public LivePhase Phase { get; private set; }
    /// <summary>What's being heard right now (browser recognition only).</summary>
    public string Heard { get; private set; } = "";
    /// <summary>Microphone level 0–1 while listening (recorder mode).</summary>
    public double Level { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;

    public bool Active => _cts is not null;

    private void Set(LivePhase p) { Phase = p; if (p != LivePhase.Listening) Level = 0; Changed?.Invoke(); }

    /// <summary>
    /// Runs the loop until <see cref="StopAsync"/>. <paramref name="respond"/> sends the text and returns the reply to speak.
    /// </summary>
    public async Task RunAsync(AppSettings settings, Func<string, Task<IReadOnlyList<LiveReply>?>> respond)
    {
        if (_cts is not null) return;
        using var cts = _cts = new CancellationTokenSource();
        _ref ??= DotNetObjectReference.Create(this);
        var useServer = !string.IsNullOrWhiteSpace(settings.Voice.SttUrl);
        Error = null;
        var support = await js.InvokeAsync<Support>("hearth.voice.support");
        if (BrowserVoiceInput.WhyNot(support.Secure, useServer ? support.Recorder : support.Recognition, useServer) is { } why)
        {
            Error = why;
            _cts = null;
            Set(LivePhase.Off);
            return;
        }
        var emptyTurns = 0;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                Heard = "";
                Set(LivePhase.Listening);
                var turn = await js.InvokeAsync<Turn?>("hearth.live.listen", cts.Token, useServer, settings.Voice.Language, _ref);
                if (cts.IsCancellationRequested) break;
                if (turn?.Error is { } err) { Error = BrowserVoiceInput.Explain(err); break; }
                string text;
                if (turn?.Base64 is { Length: > 0 } b64)
                {
                    Set(LivePhase.Thinking);
                    text = (await speech.TranscribeAsync(settings.Voice, Convert.FromBase64String(b64), turn.Mime ?? "audio/webm", cts.Token)).Trim();
                }
                else text = turn?.Text?.Trim() ?? "";
                // Whisper often hears silence as one of these.
                if (text.Length < 2 || text is "you" or "You" or "Thank you." or "." or "Bye.")
                {
                    if (turn is null && ++emptyTurns >= 3) break; // nobody's talking: hang up after ~2 minutes
                    continue;
                }
                emptyTurns = 0;
                Heard = text;
                Set(LivePhase.Thinking);
                var replies = await respond(text);
                if (cts.IsCancellationRequested) break;
                // Each bot says its part in its own voice; talking over one skips the rest of the turn.
                foreach (var reply in replies ?? [])
                {
                    var spoken = SpeechService.ForSpeech(reply.Text);
                    if (spoken.Length == 0) continue;
                    if (!await SpeakAsync(settings, spoken, reply.Bot, cts.Token) || cts.IsCancellationRequested) break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (JSDisconnectedException) { }
        catch (Exception ex) { Error = ex.Message; }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            try { await js.InvokeVoidAsync("hearth.live.end"); } catch { /* page gone */ }
            Set(LivePhase.Off);
        }
    }

    /// <summary>Says it in <paramref name="bot"/>'s voice. False when the user talked over it.</summary>
    private async Task<bool> SpeakAsync(AppSettings settings, string spoken, Bot? bot, CancellationToken ct)
    {
        Set(LivePhase.Speaking);
        var voice = settings.Voice.For(bot);
        if (!string.IsNullOrWhiteSpace(voice.TtsUrl))
        {
            try
            {
                var (audio, mime) = await speech.SynthesizeAsync(voice, spoken, ct);
                return await js.InvokeAsync<bool>("hearth.live.play", ct, Convert.ToBase64String(audio), mime);
            }
            // The server can't be reached (Docker Desktop isn't running, say): the device's voice rather than silence.
            catch (HttpRequestException) when (!ct.IsCancellationRequested) { }
        }
        return await js.InvokeAsync<bool>("hearth.live.speak", ct, spoken, voice.Language, voice.SystemVoice);
    }

    /// <summary>Says something while the reply is still being worked on (the lead's "on it"), then goes back to thinking.</summary>
    public async Task SayMeanwhileAsync(AppSettings settings, string text, Bot? bot = null)
    {
        if (_cts is not { } cts || SpeechService.ForSpeech(text) is not { Length: > 0 } spoken) return;
        try { await SpeakAsync(settings, spoken, bot, cts.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or JSDisconnectedException) { }
        if (_cts is not null) Set(LivePhase.Thinking);
    }

    /// <summary>Stops talking and listens right away (barge-in).</summary>
    public async Task InterruptAsync()
    {
        if (Phase == LivePhase.Speaking) await js.InvokeVoidAsync("hearth.live.cancel");
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        try { await js.InvokeVoidAsync("hearth.live.end"); } catch { /* page gone */ }
    }

    [JSInvokable] public void OnHeard(string text) { Heard = text; Changed?.Invoke(); }
    [JSInvokable] public void OnLevel(double level) { if (Math.Abs(level - Level) > 0.05) { Level = level; Changed?.Invoke(); } }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _ref?.Dispose();
    }

    private sealed record Support(bool Recorder, bool Recognition, bool Secure);
    private sealed record Turn(string? Text, string? Base64, string? Mime, string? Error);
}
