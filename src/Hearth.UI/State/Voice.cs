using Hearth.Core.Models;
using Hearth.Core.Services;
using Microsoft.JSInterop;

namespace Hearth.UI.State;

/// <summary>Dictation. Hosts can replace the browser implementation (MAUI uses native on-device recognition).</summary>
public interface IVoiceInput
{
    Task<bool> IsAvailableAsync(AppSettings settings);
    /// <summary>Why dictation can't work here, in words the user can act on (null when it can).</summary>
    Task<string?> UnavailableReasonAsync(AppSettings settings) => Task.FromResult<string?>(null);
    /// <summary>Called when listening fails after it started (microphone blocked, no internet…), with a readable message.</summary>
    Func<string, Task>? OnError { get => null; set { } }
    Task StartAsync(AppSettings settings, Func<string, Task> onPartial);
    /// <summary>Stops listening and returns the final transcript.</summary>
    Task<string> StopAsync(AppSettings settings);
}

/// <summary>Read-aloud. Uses a TTS server when configured, otherwise the platform's voices.</summary>
public interface ISpeechOutput
{
    /// <summary>Reads <paramref name="text"/> aloud, in <paramref name="bot"/>'s own voice when it has one.</summary>
    Task SpeakAsync(AppSettings settings, string text, Bot? bot = null);
    Task StopAsync();
}

public sealed class BrowserVoiceInput(IJSRuntime js, SpeechService speech) : IVoiceInput, IDisposable
{
    private DotNetObjectReference<BrowserVoiceInput>? _ref;
    private Func<string, Task>? _onPartial;
    private bool _recording;

    public Func<string, Task>? OnError { get; set; }

    public async Task<bool> IsAvailableAsync(AppSettings s) => await UnavailableReasonAsync(s) is null;

    public async Task<string?> UnavailableReasonAsync(AppSettings s)
    {
        var support = await js.InvokeAsync<VoiceSupport>("hearth.voice.support");
        return WhyNot(support.Secure, string.IsNullOrWhiteSpace(s.Voice.SttUrl) ? support.Recognition : support.Recorder,
            !string.IsNullOrWhiteSpace(s.Voice.SttUrl));
    }

    /// <summary>The reason dictation can't start, or null.</summary>
    public static string? WhyNot(bool secure, bool supported, bool usesServer) =>
        !secure ? "Browsers only allow the microphone on a secure (https://) address or on localhost. On this computer open " +
                  "http://localhost:5290; on your phone use the Tailscale https link (Settings → Phone access)."
        : supported ? null
        : usesServer ? "This browser can't record audio."
        : "This browser has no built-in speech recognition (Firefox doesn't). Use Chrome, Edge or Safari, or set a " +
          "speech-to-text server in Settings → Voice.";

    /// <summary>Speech recognition error codes as something the user can fix.</summary>
    public static string Explain(string code) => code switch
    {
        "not-allowed" or "service-not-allowed" => "The microphone is blocked for this site. Allow it from the 🔒 icon in the address bar (and in System Settings → Privacy → Microphone for your browser), then try again.",
        "audio-capture" => "No microphone was found.",
        "network" => "Speech recognition couldn't reach its online service (Chrome sends audio to Google to transcribe). Check your internet, or set a local speech-to-text server in Settings → Voice.",
        "language-not-supported" => "Speech recognition doesn't support the language set in Settings → Voice.",
        _ => $"Speech recognition stopped ({code}).",
    };

    [JSInvokable] public Task OnRecognitionError(string code) => OnError?.Invoke(Explain(code)) ?? Task.CompletedTask;

    public async Task StartAsync(AppSettings s, Func<string, Task> onPartial)
    {
        _onPartial = onPartial;
        if (!string.IsNullOrWhiteSpace(s.Voice.SttUrl))
        {
            _recording = true;
            await js.InvokeVoidAsync("hearth.voice.startRecording");
        }
        else
        {
            _recording = false;
            _ref ??= DotNetObjectReference.Create(this);
            await js.InvokeVoidAsync("hearth.voice.startRecognition", _ref, s.Voice.Language);
        }
    }

    public async Task<string> StopAsync(AppSettings s)
    {
        if (!_recording) return await js.InvokeAsync<string>("hearth.voice.stopRecognition");
        var clip = await js.InvokeAsync<AudioClip?>("hearth.voice.stopRecording");
        if (clip is null || string.IsNullOrEmpty(clip.Base64)) return "";
        return await speech.TranscribeAsync(s.Voice, Convert.FromBase64String(clip.Base64), clip.Mime, CancellationToken.None);
    }

    [JSInvokable] public Task OnPartial(string text) => _onPartial?.Invoke(text) ?? Task.CompletedTask;

    public void Dispose() => _ref?.Dispose();

    private sealed record VoiceSupport(bool Recorder, bool Recognition, bool Secure);
    private sealed record AudioClip(string Base64, string Mime);
}

/// <summary>A voice the browser or computer can speak with. Not <see cref="Local"/> = an online voice that sends the text to its provider.</summary>
public sealed record SystemVoice(string Name, string Lang, bool Local, bool IsDefault);

public sealed class BrowserSpeechOutput(IJSRuntime js, SpeechService speech) : ISpeechOutput
{
    /// <summary>The system voices on this device (empty when it has none, or no speech support).</summary>
    public static async Task<List<SystemVoice>> VoicesAsync(IJSRuntime js) =>
        await js.InvokeAsync<List<SystemVoice>>("hearth.voice.voices") ?? [];

    public async Task SpeakAsync(AppSettings s, string text, Bot? bot = null)
    {
        var clean = SpeechService.ForSpeech(text);
        if (clean.Length == 0) return;
        var voice = s.Voice.For(bot);
        if (!string.IsNullOrWhiteSpace(voice.TtsUrl))
        {
            try
            {
                var (audio, mime) = await speech.SynthesizeAsync(voice, clean, CancellationToken.None);
                await js.InvokeVoidAsync("hearth.voice.playAudio", Convert.ToBase64String(audio), mime);
                return;
            }
            // The server can't be reached (Docker Desktop isn't running, say): the device's voice rather than silence.
            catch (HttpRequestException) { }
        }
        await js.InvokeVoidAsync("hearth.voice.speak", clean, voice.Language, voice.SystemVoice);
    }

    public async Task StopAsync() => await js.InvokeVoidAsync("hearth.voice.stopSpeaking");
}
