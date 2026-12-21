using System.Runtime.InteropServices;

namespace PopGuy.Platform.Interop;

/// <summary>
/// The libgstreamer P/Invokes the audio player uses (spike 2.5: a <c>playbin</c> on a file uri). The library and the
/// playbin plugin are probed once: a machine without them never throws at load, <see cref="TryInit"/> is false.
/// </summary>
internal static unsafe class GStreamer
{
    public const string Lib = "libgstreamer-1.0.so.0";
    public const string GObjectLib = "libgobject-2.0.so.0";

    /// <summary>GstState values and GstStateChangeReturn values the player reads.</summary>
    public const int StateNull = 1, StatePlaying = 4;
    public const int StateChangeFailure = 0, StateChangeSuccess = 1;

    /// <summary>GstMessageType bits for the bus filter.</summary>
    public const uint MessageEos = 1 << 0, MessageError = 1 << 1;

    public const ulong ClockTimeNone = ulong.MaxValue;

    private static readonly object InitGate = new();
    private static bool _probed, _ok;

    /// <summary>Loads and initialises GStreamer once and checks that playbin exists. Never throws.</summary>
    public static bool TryInit()
    {
        if (!OperatingSystem.IsLinux())
            return false;
        lock (InitGate)
        {
            if (_probed)
                return _ok;
            _probed = true;
            try
            {
                if (!NativeLibrary.TryLoad(Lib, out var handle))
                    return false;
                NativeLibrary.Free(handle);
                int argc = 0;
                if (InitCheck(&argc, 0, out var err) == 0)
                {
                    if (err != 0)
                        GClearError(ref err);
                    return false;
                }
                var probe = MakeElement("playbin");
                if (probe == 0)
                    return false;
                ObjectUnref(probe);
                _ok = true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _ok = false;
            }
            return _ok;
        }
    }

    public static nint MakeElement(string factory)
    {
        var p = Marshal.StringToCoTaskMemUTF8(factory);
        try { return ElementFactoryMake(p, 0); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    /// <summary>Sets the playbin uri through its GstURIHandler interface (non-variadic, unlike g_object_set).</summary>
    public static bool SetUri(nint element, string uri)
    {
        var p = Marshal.StringToCoTaskMemUTF8(uri);
        try
        {
            var ok = UriHandlerSetUri(element, p, out var err);
            if (err != 0)
                GClearError(ref err);
            return ok != 0;
        }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    private static void GClearError(ref nint err)
    {
        g_clear_error(ref err);
    }

    [DllImport(Lib, EntryPoint = "gst_init_check")]
    private static extern int InitCheck(int* argc, nint argv, out nint error);

    [DllImport(Lib, EntryPoint = "gst_element_factory_make")]
    private static extern nint ElementFactoryMake(nint factory, nint name);

    [DllImport(Lib, EntryPoint = "gst_uri_handler_set_uri")]
    private static extern int UriHandlerSetUri(nint handler, nint uri, out nint error);

    [DllImport(Lib, EntryPoint = "gst_element_set_state")]
    public static extern int SetState(nint element, int state);

    [DllImport(Lib, EntryPoint = "gst_element_get_state")]
    public static extern int GetState(nint element, out int state, out int pending, ulong timeout);

    [DllImport(Lib, EntryPoint = "gst_element_get_bus")]
    public static extern nint GetBus(nint element);

    [DllImport(Lib, EntryPoint = "gst_bus_timed_pop_filtered")]
    public static extern nint BusTimedPopFiltered(nint bus, ulong timeout, uint types);

    [DllImport(Lib, EntryPoint = "gst_mini_object_unref")]
    public static extern void MiniObjectUnref(nint obj);

    [DllImport(Lib, EntryPoint = "gst_object_unref")]
    public static extern void ObjectUnref(nint obj);

    [DllImport("libglib-2.0.so.0", EntryPoint = "g_clear_error")]
    private static extern void g_clear_error(ref nint error);
}
