using System;
using System.Runtime.InteropServices;

public sealed class WinCapture : IDisposable
{
    private const string DLL_NAME = "win_capture_client";

    [DllImport(DLL_NAME)] private static extern int win_capture_create();
    [DllImport(DLL_NAME)] private static extern void win_capture_destroy(int handle);
    [DllImport(DLL_NAME)] private static extern bool win_capture_init(int handle, int pid, int w, int h);
    [DllImport(DLL_NAME)] private static extern bool win_capture_move_offscreen(int handle);
    [DllImport(DLL_NAME)] private static extern int win_capture_get_width(int handle);
    [DllImport(DLL_NAME)] private static extern int win_capture_get_height(int handle);
    [DllImport(DLL_NAME)] private static extern void win_capture_frame(int handle, IntPtr dst);
    [DllImport(DLL_NAME)] private static extern int win_capture_send_vk(int handle, int vk, int down);
    [DllImport(DLL_NAME)] private static extern void win_capture_shutdown(int handle);

    public int Handle { get; private set; } = -1;
    public bool IsValid => Handle >= 0;

    public WinCapture() { Handle = win_capture_create(); }

    public bool Init(int pid, int w, int h) => win_capture_init(Handle, pid, w, h);
    public bool MoveOffscreen() => win_capture_move_offscreen(Handle);
    public int Width => win_capture_get_width(Handle);
    public int Height => win_capture_get_height(Handle);
    public void Frame(IntPtr dst) => win_capture_frame(Handle, dst);
    public bool SendVk(int vk, int down) => win_capture_send_vk(Handle, vk, down) != 0;

    public void Dispose()
    {
        if (Handle >= 0)
        {
            try { win_capture_shutdown(Handle); } catch { }
            try { win_capture_destroy(Handle); } catch { }
            Handle = -1;
        }
    }
}
