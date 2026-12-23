#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
using System;
using System.Runtime.InteropServices;

public sealed class X11Capture : IDisposable
{
    private const string DLL_NAME = "x11_capture";

    [DllImport(DLL_NAME)] private static extern int x11_capture_create([MarshalAs(UnmanagedType.LPStr)] string display);
    [DllImport(DLL_NAME)] private static extern void x11_capture_destroy(int handle);
    [DllImport(DLL_NAME)] private static extern void x11_capture_set_display(int handle, [MarshalAs(UnmanagedType.LPStr)] string display);
    [DllImport(DLL_NAME)] private static extern bool x11_capture_init(int handle, int pid, int w, int h);
    [DllImport(DLL_NAME)] private static extern int x11_capture_get_width(int handle);
    [DllImport(DLL_NAME)] private static extern int x11_capture_get_height(int handle);
    [DllImport(DLL_NAME)] private static extern void x11_capture_frame(int handle, IntPtr dstBgra);
    [DllImport(DLL_NAME)] private static extern void x11_send_keysym(int handle, [MarshalAs(UnmanagedType.LPStr)] string keysym, int down);
    [DllImport(DLL_NAME)] private static extern void x11_capture_shutdown(int handle);

    public int Handle { get; private set; } = -1;
    public bool IsValid => Handle >= 0;

    public X11Capture(string display) { Handle = x11_capture_create(display); }

    public static X11Capture TryCreate(string display)
    {
        var c = new X11Capture(display);
        if (!c.IsValid) { c.Dispose(); return null; }
        return c;
    }

    public void SetDisplay(string display) => x11_capture_set_display(Handle, display);
    public bool Init(int pid, int w, int h) => x11_capture_init(Handle, pid, w, h);
    public int Width => x11_capture_get_width(Handle);
    public int Height => x11_capture_get_height(Handle);
    public void Frame(IntPtr dst) => x11_capture_frame(Handle, dst);
    public void SendKeysym(string keysym, int down) => x11_send_keysym(Handle, keysym, down);

    public void Dispose()
    {
        if (Handle >= 0)
        {
            try { x11_capture_shutdown(Handle); } catch { }
            try { x11_capture_destroy(Handle); } catch { }
            Handle = -1;
        }
    }
}

#endif
