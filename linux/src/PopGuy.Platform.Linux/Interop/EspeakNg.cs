using System.Runtime.InteropServices;

namespace PopGuy.Platform.Interop;

/// <summary>
/// The libespeak-ng P/Invokes the system voice uses (spike 2.5: AUDIO_OUTPUT_SYNCHRONOUS plus a synth callback, PCM in
/// memory). The library is probed with <see cref="NativeLibrary.TryLoad(string, out nint)"/>, so a machine without it
/// never throws at load: <see cref="IsAvailable"/> is false and callers check it before any call.
/// </summary>
internal static unsafe class EspeakNg
{
    public const string Lib = "libespeak-ng.so.1";

    /// <summary>espeak_AUDIO_OUTPUT: no playback, the synth callback gets the PCM, and espeak_Synth blocks until done.</summary>
    public const int AudioOutputSynchronous = 2;

    /// <summary>espeakINITIALIZE_DONT_EXIT: an init failure returns an error instead of exiting the process.</summary>
    public const int InitializeDontExit = 0x8000;

    public const int ParameterRate = 1, ParameterPitch = 3;

    /// <summary>espeakCHARS_UTF8 for espeak_Synth, and POS_CHARACTER for its position type.</summary>
    public const uint CharsUtf8 = 1, PositionCharacter = 1;

    private static readonly Lazy<bool> Available = new(Probe);

    public static bool IsAvailable => OperatingSystem.IsLinux() && Available.Value;

    private static bool Probe()
    {
        if (!NativeLibrary.TryLoad(Lib, out var handle))
            return false;
        NativeLibrary.Free(handle);
        return true;
    }

    /// <summary>espeak_VOICE: name, languages (priority byte then a NUL-ended language, repeated, ended by a NUL), identifier.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Voice
    {
        public byte* Name;
        public byte* Languages;
        public byte* Identifier;
    }

    [DllImport(Lib, EntryPoint = "espeak_Initialize")]
    public static extern int Initialize(int output, int buflength, byte* path, int options);

    [DllImport(Lib, EntryPoint = "espeak_SetSynthCallback")]
    public static extern void SetSynthCallback(delegate* unmanaged[Cdecl]<short*, int, nint, int> callback);

    [DllImport(Lib, EntryPoint = "espeak_ListVoices")]
    public static extern Voice** ListVoices(nint voiceSpec);

    [DllImport(Lib, EntryPoint = "espeak_SetVoiceByName")]
    public static extern int SetVoiceByName(byte* name);

    [DllImport(Lib, EntryPoint = "espeak_SetParameter")]
    public static extern int SetParameter(int parameter, int value, int relative);

    [DllImport(Lib, EntryPoint = "espeak_Synth")]
    public static extern int Synth(byte* text, nuint size, uint position, uint positionType, uint endPosition, uint flags, uint* uniqueIdentifier, nint userData);

    [DllImport(Lib, EntryPoint = "espeak_Cancel")]
    public static extern int Cancel();
}
