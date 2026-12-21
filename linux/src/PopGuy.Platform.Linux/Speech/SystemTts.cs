using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PopGuy.Core.Speak;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Platform.Interop;

namespace PopGuy.Platform.Speech;

/// <summary>
/// The system voice on libespeak-ng (spike 2.5): its installed voices, and the text rendered as 16-bit mono WAV for
/// <see cref="AudioPlayback"/>. The library is loaded lazily and its absence never throws here: <see cref="Voices"/> is
/// empty and <see cref="SynthesizeAsync"/> fails the way the Windows one does (an exception, which the coordinator
/// treats as "nothing to play"). A voice id that is not an espeak voice (a macOS or Windows id) uses the default voice.
/// espeak-ng is not thread-safe, so every native call runs under one lock, off the calling thread. UNTRUSTED DATA: the
/// text is never logged, put in an error or in a probe.
/// </summary>
public sealed class SystemTts : ISystemTts
{
    /// <summary>The text is cut here (UTF-16 units) so one request cannot render minutes of audio.</summary>
    internal const int MaxTextLength = 10_000;

    /// <summary>The PCM is cut here (bytes), a second guard for fast, long renders.</summary>
    private const int MaxPcmBytes = 48 * 1024 * 1024;

    /// <summary>espeak's words per minute: its default, and the range it accepts.</summary>
    private const double NormalWpm = 175, SlowestWpm = 80, FastestWpm = 450;

    /// <summary>The Windows mapping of PopGuy's rate: half speed at the minimum, normal at the default, 3x at the maximum.</summary>
    private const double SlowestFactor = 0.5, FastestFactor = 3.0;

    private static readonly object Gate = new();
    private static bool _initialized;
    private static int _sampleRate;
    private static IReadOnlyList<SystemVoice>? _voices;

    // Only touched under Gate (one render at a time), read by the native callback on the same thread.
    private static MemoryStream? _pcm;
    private static bool _pcmFull;
#if DEBUG
    private static long _renderStarted;
    private static bool _firstAudioSeen;
#endif

    public IReadOnlyList<SystemVoice> Voices()
    {
        if (!EspeakNg.IsAvailable)
            return [];
        try
        {
            lock (Gate)
                return EnsureInitialized() ? _voices ??= ListVoices() : [];
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return [];
        }
    }

    /// <summary>Renders the text into memory, so the result is seekable and outlives the engine. Throws when it cannot.</summary>
    public Task<Stream> SynthesizeAsync(string text, string? voiceId, float rate, float pitch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!EspeakNg.IsAvailable)
            throw new InvalidOperationException("The speech engine is not installed.");
        return Task.Run(() => Render(text, voiceId, rate, pitch, ct), ct);
    }

    private static Stream Render(string text, string? voiceId, float rate, float pitch, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        MemoryStream pcm;
        int sampleRate;
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!EnsureInitialized())
                throw new InvalidOperationException("The speech engine could not start.");
#if DEBUG
            _renderStarted = started;
            _firstAudioSeen = false;
#endif
            _pcm = pcm = new MemoryStream();
            _pcmFull = false;
            sampleRate = _sampleRate;
            try
            {
                SelectVoice(voiceId);
                unsafe
                {
                    EspeakNg.SetParameter(EspeakNg.ParameterRate, WordsPerMinute(rate), 0);
                    EspeakNg.SetParameter(EspeakNg.ParameterPitch, PitchValue(pitch), 0);
                }
                Speak(Cap(text), ct);
            }
            finally
            {
                _pcm = null;
            }
        }
        ct.ThrowIfCancellationRequested();
        if (pcm.Length == 0)
            throw new InvalidOperationException("The speech engine produced no audio.");
        return WithWavHeader(pcm, sampleRate);
    }

    /// <summary>Runs the blocking synthesis. espeak_Cancel is the only safe stop (a non-zero callback result hangs it).</summary>
    private static unsafe void Speak(string text, CancellationToken ct)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        using var cancel = ct.Register(static () => EspeakNg.Cancel());
        int result;
        fixed (byte* p = bytes)
            result = EspeakNg.Synth(p, (nuint)bytes.Length, 0, EspeakNg.PositionCharacter, 0, EspeakNg.CharsUtf8, null, 0);
        if (result != 0 && !ct.IsCancellationRequested)
            throw new InvalidOperationException("The speech engine failed.");
    }

    private static unsafe bool EnsureInitialized()
    {
        if (_initialized)
            return _sampleRate > 0;
        _initialized = true;
        _sampleRate = EspeakNg.Initialize(EspeakNg.AudioOutputSynchronous, 0, null, EspeakNg.InitializeDontExit);
        if (_sampleRate > 0)
            EspeakNg.SetSynthCallback(&OnSynth);
        return _sampleRate > 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe int OnSynth(short* wav, int numSamples, nint events)
    {
        try
        {
            if (wav == null || numSamples <= 0 || _pcm is not { } pcm || _pcmFull)
                return 0;
            var bytes = new ReadOnlySpan<byte>(wav, numSamples * sizeof(short));
            if (pcm.Length + bytes.Length > MaxPcmBytes)
            {
                _pcmFull = true;
                EspeakNg.Cancel();
                return 0;
            }
            pcm.Write(bytes);
#if DEBUG
            if (!_firstAudioSeen && HasSignal(new ReadOnlySpan<short>(wav, numSamples)))
            {
                _firstAudioSeen = true;
                var ms = (long)Stopwatch.GetElapsedTime(_renderStarted).TotalMilliseconds;
                if (OperatingSystem.IsLinux())
                    ProbeLog.Write("media", new Dictionary<string, object?> { ["event"] = "tts", ["ttsFirstAudioMs"] = ms });
            }
#endif
        }
        catch (Exception)
        {
            // A managed exception must not cross the native frame; the render ends short instead.
        }
        return 0;
    }

#if DEBUG
    private static bool HasSignal(ReadOnlySpan<short> samples)
    {
        foreach (var s in samples)
            if (s != 0)
                return true;
        return false;
    }
#endif

    private static unsafe IReadOnlyList<SystemVoice> ListVoices()
    {
        var list = new List<SystemVoice>();
        var all = EspeakNg.ListVoices(0);
        if (all == null)
            return list;
        for (var i = 0; all[i] != null; i++)
        {
            var v = all[i];
            var id = Marshal.PtrToStringUTF8((nint)v->Identifier);
            if (string.IsNullOrEmpty(id))
                continue;
            var name = Marshal.PtrToStringUTF8((nint)v->Name) ?? id;
            list.Add(new SystemVoice(id, name, Bcp47(FirstLanguage(v->Languages)), IsDefaultVoice(id)));
        }
        return list;
    }

    /// <summary>espeak's own default voice is "en" (en-GB): <c>gmw/en</c>.</summary>
    private static bool IsDefaultVoice(string id) => id is "gmw/en" or "en";

    private static unsafe string FirstLanguage(byte* languages) =>
        languages == null || languages[0] == 0 ? "" : Marshal.PtrToStringUTF8((nint)(languages + 1)) ?? "";

    /// <summary>"en-gb" and "cmn-latn-pinyin" as "en-GB" and "cmn": the language, plus a two-letter region when espeak has one.</summary>
    internal static string Bcp47(string espeak)
    {
        var parts = espeak.Split('-');
        if (parts[0].Length == 0)
            return "";
        return parts.Length > 1 && parts[1].Length == 2 ? $"{parts[0]}-{parts[1].ToUpperInvariant()}" : parts[0];
    }

    /// <summary>The voice when it is an installed espeak voice, else the default one (an unknown id never fails the render).</summary>
    private static unsafe void SelectVoice(string? voiceId)
    {
        var voices = _voices ??= ListVoices();
        var id = voiceId is { Length: > 0 } && voices.Any(v => v.Id == voiceId)
            ? voiceId
            : voices.FirstOrDefault(v => v.IsDefault)?.Id ?? "en";
        var name = Encoding.UTF8.GetBytes(id + "\0");
        fixed (byte* p = name)
            EspeakNg.SetVoiceByName(p);
    }

    private static string Cap(string text)
    {
        if (text.Length <= MaxTextLength)
            return text;
        var length = char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        return text[..length];
    }

    /// <summary>
    /// PopGuy's rate (0-1, default 0.5) as espeak words per minute, with the Windows speed factors (0.5x, 1x, 3x),
    /// linear on each side of the default, clamped to espeak's 80-450.
    /// </summary>
    internal static int WordsPerMinute(float rate)
    {
        double min = SpeakRules.MinimumRate, standard = SpeakRules.DefaultRate, max = SpeakRules.MaximumRate;
        var clamped = Math.Clamp((double)rate, min, max);
        var factor = clamped <= standard
            ? SlowestFactor + (clamped - min) / (standard - min) * (1.0 - SlowestFactor)
            : 1.0 + (clamped - standard) / (max - standard) * (FastestFactor - 1.0);
        return (int)Math.Round(Math.Clamp(NormalWpm * factor, SlowestWpm, FastestWpm));
    }

    /// <summary>PopGuy's pitch multiplier (0.5-2, default 1) as espeak's 0-100 pitch (default 50), clamped.</summary>
    internal static int PitchValue(float pitch) => (int)Math.Round(Math.Clamp(pitch * 50.0, 0.0, 100.0));

    /// <summary>The PCM behind a 44-byte RIFF header (mono, 16-bit), as a seekable stream at position 0.</summary>
    internal static MemoryStream WithWavHeader(MemoryStream pcm, int sampleRate)
    {
        var data = (int)pcm.Length;
        var wav = new MemoryStream(44 + data);
        Span<byte> h = stackalloc byte[44];
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteInt32LittleEndian(h[4..], 36 + data);
        "WAVEfmt "u8.CopyTo(h[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(h[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(h[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(h[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(h[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(h[28..], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(h[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(h[34..], 16);
        "data"u8.CopyTo(h[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(h[40..], data);
        wav.Write(h);
        pcm.Position = 0;
        pcm.CopyTo(wav);
        wav.Position = 0;
        return wav;
    }
}
