using WinSpeech = global::Windows.Media.SpeechSynthesis;
using WinPlayback = global::Windows.Media.Playback;
using WinCore = global::Windows.Media.Core;

namespace PaperHawk.Services;

/// <summary>Reads text out loud with the voices built into Windows.</summary>
public static class ReadAloud
{
    private static WinPlayback.MediaPlayer? _player;
    private static int _generation;

    public static bool IsSpeaking { get; private set; }

    /// <summary>Raised (on the UI thread) when speaking starts or stops.</summary>
    public static event EventHandler? StateChanged;

    public static async Task SpeakAsync(string text)
    {
        Stop();
        text = text.Trim();
        if (text.Length == 0) throw new InvalidOperationException("There's no text on this page to read. If it's a scan, recognize its text first (Scan & OCR).");
        int gen = ++_generation;
        IsSpeaking = true;
        StateChanged?.Invoke(null, EventArgs.Empty);
        using var synth = new WinSpeech.SpeechSynthesizer();
        var stream = await synth.SynthesizeTextToStreamAsync(text.Length > 20000 ? text[..20000] : text);
        if (gen != _generation) return;
        var player = new WinPlayback.MediaPlayer { Source = WinCore.MediaSource.CreateFromStream(stream, stream.ContentType) };
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        player.MediaEnded += (_, _) => dispatcher.BeginInvoke(() => { if (gen == _generation) Stop(); });
        _player = player;
        player.Play();
    }

    public static void Stop()
    {
        _generation++;
        if (_player != null)
        {
            try { _player.Pause(); _player.Dispose(); } catch { /* already gone */ }
            _player = null;
        }
        if (IsSpeaking)
        {
            IsSpeaking = false;
            StateChanged?.Invoke(null, EventArgs.Empty);
        }
    }
}
