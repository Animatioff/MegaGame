#!/usr/bin/env bash
set -euo pipefail

DIR="Assets/Plugins/x86_64"

# ---------- 1. Windows native plugin ----------
cat > "$DIR/win_capture.cpp" << 'CPP'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdio>
#include <cstdint>
#include <cstring>

#ifndef PW_RENDERFULLCONTENT
#define PW_RENDERFULLCONTENT 0x00000002
#endif

static const int MAX_SESSIONS = 16;

struct WinSession {
    HWND hwnd = nullptr;
    HDC hdcMem = nullptr;
    HBITMAP hbmMem = nullptr;
    void* bits = nullptr;
    int width = 0;
    int height = 0;
    HDC hdcWindow = nullptr;
    bool initialized = false;
};

static WinSession* g_sessions[MAX_SESSIONS] = {nullptr};

static void release_session_resources(WinSession* s) {
    if (s->hbmMem)  { DeleteObject(s->hbmMem); s->hbmMem = nullptr; s->bits = nullptr; }
    if (s->hdcMem)  { DeleteDC(s->hdcMem); s->hdcMem = nullptr; }
    if (s->hdcWindow) { ReleaseDC(s->hwnd, s->hdcWindow); s->hdcWindow = nullptr; }
}

static bool setup_session_resources(WinSession* s, int w, int h) {
    release_session_resources(s);

    s->hdcWindow = GetDC(s->hwnd);
    if (!s->hdcWindow) return false;

    s->hdcMem = CreateCompatibleDC(s->hdcWindow);
    if (!s->hdcMem) return false;

    BITMAPINFO bmi = {};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = w;
    bmi.bmiHeader.biHeight = -h; // top-down DIB
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    s->hbmMem = CreateDIBSection(s->hdcMem, &bmi, DIB_RGB_COLORS, &s->bits, nullptr, 0);
    if (!s->hbmMem || !s->bits) return false;

    SelectObject(s->hdcMem, s->hbmMem);
    s->width = w;
    s->height = h;
    return true;
}

struct EnumData { DWORD pid; HWND result; };

static BOOL CALLBACK enum_windows_proc(HWND hwnd, LPARAM lParam) {
    EnumData* d = (EnumData*)lParam;
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid != d->pid) return TRUE;

    RECT r;
    if (IsWindowVisible(hwnd) && GetWindowRect(hwnd, &r)) {
        if (r.right - r.left > 0 && r.bottom - r.top > 0) {
            d->result = hwnd;
            return FALSE;
        }
    }
    return TRUE;
}

extern "C" {

__declspec(dllexport) int win_capture_create() {
    for (int i = 0; i < MAX_SESSIONS; ++i) {
        if (!g_sessions[i]) {
            g_sessions[i] = new WinSession();
            fprintf(stderr, "[win_capture] create handle=%d\n", i);
            return i;
        }
    }
    return -1;
}

__declspec(dllexport) void win_capture_destroy(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return;
    WinSession* s = g_sessions[handle];
    if (!s) return;
    release_session_resources(s);
    delete s;
    g_sessions[handle] = nullptr;
}

__declspec(dllexport) bool win_capture_init(int handle, int pid, int reqW, int reqH) {
    if (handle < 0 || handle >= MAX_SESSIONS) return false;
    WinSession* s = g_sessions[handle];
    if (!s) return false;

    EnumData d = { (DWORD)pid, nullptr };
    EnumWindows(enum_windows_proc, (LPARAM)&d);
    if (!d.result) {
        fprintf(stderr, "[win_capture] window not found for pid %d\n", pid);
        return false;
    }
    s->hwnd = d.result;

    RECT r;
    GetWindowRect(s->hwnd, &r);
    int w = r.right - r.left;
    int h = r.bottom - r.top;
    if (w <= 0) w = reqW;
    if (h <= 0) h = reqH;

    if (!setup_session_resources(s, w, h)) {
        fprintf(stderr, "[win_capture] setup resources failed\n");
        return false;
    }

    s->initialized = true;
    fprintf(stderr, "[win_capture] init pid=%d hwnd=0x%llx size=%dx%d\n",
            pid, (unsigned long long)s->hwnd, w, h);
    return true;
}

__declspec(dllexport) int win_capture_get_width(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return 0;
    return g_sessions[handle] ? g_sessions[handle]->width : 0;
}

__declspec(dllexport) int win_capture_get_height(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return 0;
    return g_sessions[handle] ? g_sessions[handle]->height : 0;
}

__declspec(dllexport) void win_capture_frame(int handle, uint8_t* dst) {
    if (handle < 0 || handle >= MAX_SESSIONS) return;
    WinSession* s = g_sessions[handle];
    if (!s || !s->initialized || !dst) return;

    RECT r;
    if (GetWindowRect(s->hwnd, &r)) {
        int w = r.right - r.left;
        int h = r.bottom - r.top;
        if ((w != s->width || h != s->height) && w > 0 && h > 0)
            setup_session_resources(s, w, h);
    }

    BOOL ok = PrintWindow(s->hwnd, s->hdcMem, PW_RENDERFULLCONTENT);
    if (!ok)
        BitBlt(s->hdcMem, 0, 0, s->width, s->height, s->hdcWindow, 0, 0, SRCCOPY);

    memcpy(dst, s->bits, (size_t)s->width * s->height * 4);
}

__declspec(dllexport) void win_capture_send_vk(int handle, int vk, int down) {
    if (handle < 0 || handle >= MAX_SESSIONS) return;
    WinSession* s = g_sessions[handle];
    if (!s || !s->hwnd) return;

    LPARAM lp = 1;
    if (!down) lp |= 0xC0000000;
    PostMessage(s->hwnd, down ? WM_KEYDOWN : WM_KEYUP, (WPARAM)vk, lp);
}

__declspec(dllexport) void win_capture_shutdown(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return;
    WinSession* s = g_sessions[handle];
    if (!s) return;
    release_session_resources(s);
    s->initialized = false;
    s->hwnd = nullptr;
}

}
CPP

# ---------- 2. Windows C# wrapper ----------
cat > "$DIR/WinCapture.cs" << 'CS'
using System;
using System.Runtime.InteropServices;

public sealed class WinCapture : IDisposable
{
    private const string DLL_NAME = "win_capture";

    [DllImport(DLL_NAME)] private static extern int win_capture_create();
    [DllImport(DLL_NAME)] private static extern void win_capture_destroy(int handle);
    [DllImport(DLL_NAME)] private static extern bool win_capture_init(int handle, int pid, int w, int h);
    [DllImport(DLL_NAME)] private static extern int win_capture_get_width(int handle);
    [DllImport(DLL_NAME)] private static extern int win_capture_get_height(int handle);
    [DllImport(DLL_NAME)] private static extern void win_capture_frame(int handle, IntPtr dst);
    [DllImport(DLL_NAME)] private static extern void win_capture_send_vk(int handle, int vk, int down);
    [DllImport(DLL_NAME)] private static extern void win_capture_shutdown(int handle);

    public int Handle { get; private set; } = -1;
    public bool IsValid => Handle >= 0;

    public WinCapture() { Handle = win_capture_create(); }

    public bool Init(int pid, int w, int h) => win_capture_init(Handle, pid, w, h);
    public int Width => win_capture_get_width(Handle);
    public int Height => win_capture_get_height(Handle);
    public void Frame(IntPtr dst) => win_capture_frame(Handle, dst);
    public void SendVk(int vk, int down) => win_capture_send_vk(Handle, vk, down);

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
CS

# ---------- 3. Cross-compile DLL ----------
echo "Cross-compiling win_capture.dll ..."
if command -v x86_64-w64-mingw32-g++ >/dev/null 2>&1; then
    x86_64-w64-mingw32-g++ -shared -fPIC -O2 \
        -static-libgcc -static-libstdc++ -Wl,--kill-at \
        -o "$DIR/win_capture.dll" \
        "$DIR/win_capture.cpp" \
        -luser32 -lgdi32
    echo "OK: $DIR/win_capture.dll (system mingw)"
elif nix-shell -p pkgsCross.mingwW64.stdenv.cc --run "which x86_64-w64-mingw32-g++" >/dev/null 2>&1; then
    nix-shell -p pkgsCross.mingwW64.stdenv.cc --run "
      x86_64-w64-mingw32-g++ -shared -fPIC -O2 \
        -static-libgcc -static-libstdc++ -Wl,--kill-at \
        -o '$DIR/win_capture.dll' \
        '$DIR/win_capture.cpp' \
        -luser32 -lgdi32
    "
    echo "OK: $DIR/win_capture.dll (nix mingw)"
else
    echo "WARN: mingw-w64 не найден. Скомпилируйте win_capture.cpp на Windows:"
    echo "  x86_64-w64-mingw32-g++ -shared -fPIC -O2 -static-libgcc -static-libstdc++ -Wl,--kill-at -o win_capture.dll win_capture.cpp -luser32 -lgdi32"
fi

# ---------- 4. Update RetroArchMuseumController.cs (cross-platform) ----------
cat > "$DIR/RetroArchMuseumController.cs" << 'CS'
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using Debug = UnityEngine.Debug;

[DisallowMultipleComponent]
public sealed class RetroArchMuseumController : MonoBehaviour
{
    [Header("Пути")]
    public string retroarchBinary = "retroarch";
    public string corePath = "";
    public string romPath  = "";

    [Header("Экран")]
    public Renderer screenRenderer;
    public int initialWidth  = 640;
    public int initialHeight = 480;

    [Header("Отладка")]
    public bool logInput = false;

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    [Header("Виртуальный дисплей (Linux)")]
    public string virtualDisplay = ":99";
    private Process _xvfb;
    private X11Capture _x11Capture;
    private string _currentDisplay;
#endif
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    private WinCapture _winCapture;
#endif

    private Process _retroarch;
    private Texture2D _texture;
    private IntPtr _bufferPtr = IntPtr.Zero;
    private int _w, _h;
    private bool _capturing;
    private bool _launched;

    private static readonly KeyCode[] Keys = new[]
    {
        KeyCode.UpArrow, KeyCode.DownArrow, KeyCode.LeftArrow, KeyCode.RightArrow,
        KeyCode.W, KeyCode.S, KeyCode.A, KeyCode.D,
        KeyCode.Space, KeyCode.C, KeyCode.X, KeyCode.Z, KeyCode.V,
        KeyCode.Return, KeyCode.RightShift, KeyCode.Q, KeyCode.E,
        KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4,
    };

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    private static readonly string[] Keysyms = new[]
    {
        "Up", "Down", "Left", "Right",
        "w", "s", "a", "d",
        "space", "c", "x", "z", "v",
        "Return", "Shift_R", "q", "e",
        "1", "2", "3", "4",
    };
#endif
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    private static readonly int[] Vks = new[]
    {
        0x26, 0x28, 0x25, 0x27,             // VK_UP, DOWN, LEFT, RIGHT
        0x57, 0x53, 0x41, 0x44,             // W, S, A, D
        0x20, 0x43, 0x58, 0x5A, 0x56,       // SPACE, C, X, Z, V
        0x0D, 0xA1, 0x51, 0x45,             // RETURN, RSHIFT, Q, E
        0x31, 0x32, 0x33, 0x34,             // 1, 2, 3, 4
    };
#endif

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    private static readonly object _displayLock = new object();

    private string FindFreeDisplay()
    {
        lock (_displayLock)
        {
            for (int i = 99; i < 130; i++)
            {
                if (!File.Exists($"/tmp/.X{i}-lock") && !File.Exists($"/tmp/.X11-unix/X{i}"))
                    return $":{i}";
            }
            return ":99";
        }
    }

    private static void DeleteDisplayFiles(string display)
    {
        if (string.IsNullOrEmpty(display) || display.Length < 2 || display[0] != ':') return;
        if (!int.TryParse(display.Substring(1), out int n)) return;
        try { File.Delete($"/tmp/.X{n}-lock"); } catch { }
        try { File.Delete($"/tmp/.X11-unix/X{n}"); } catch { }
    }
#endif

    private void OnEnable()
    {
        AssignExistingTexture();
        if (!_launched) { _launched = true; StartCoroutine(LaunchRoutine()); }
    }

    private void OnDisable() { Cleanup(); _launched = false; }
    public void StopRendering() { Cleanup(); _launched = false; }

    private string WriteHiddenConfig()
    {
        string cfgPath = Path.Combine(Application.persistentDataPath, "retroarch_hidden.cfg");
#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        string videoDriver = "gl", inputDriver = "x", audioDriver = "pipewire", winX = "0", winY = "0";
#elif UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        string videoDriver = "gl", inputDriver = "sdl2", audioDriver = "wasapi", winX = "-10000", winY = "-10000";
#else
        string videoDriver = "gl", inputDriver = "sdl2", audioDriver = "pipewire", winX = "0", winY = "0";
#endif
        string cfg = $@"
video_fullscreen = ""false""
video_windowed_fullscreen = ""false""
video_windowed_position_x = {winX}
video_windowed_position_y = {winY}
video_windowed_position_width = {initialWidth}
video_windowed_position_height = {initialHeight}
video_driver = ""{videoDriver}""
video_threaded = ""true""
video_vsync = ""true""
pause_nonactive = ""false""
audio_enable = ""true""
audio_driver = ""{audioDriver}""
input_driver = ""{inputDriver}""
config_save_on_exit = ""false""
menu_driver = ""null""
menu_show_load_content_animation = ""false""
input_enable_hotkey = ""nul""
input_hold_fast_forward = ""nul""
input_toggle_fast_forward = ""nul""
input_screenshot = ""nul""
input_menu_toggle = ""nul""
input_exit_emulator = ""nul""
input_player1_a = ""space""
input_player1_b = ""c""
input_player1_x = ""x""
input_player1_y = ""z""
input_player1_start = ""enter""
input_player1_select = ""rshift""
input_player1_up = ""up""
input_player1_down = ""down""
input_player1_left = ""left""
input_player1_right = ""right""
input_player1_l = ""q""
input_player1_r = ""e""
input_player1_l2 = ""v""
input_player1_r2 = ""3""
input_player1_l3 = ""2""
input_player1_r3 = ""4""
input_player1_l_x_plus = ""d""
input_player1_l_x_minus = ""a""
input_player1_l_y_plus = ""w""
input_player1_l_y_minus = ""s""
input_player1_analog_dpad_mode = ""0""
";
        File.WriteAllText(cfgPath, cfg);
        return cfgPath;
    }

    private IEnumerator LaunchRoutine()
    {
        if (string.IsNullOrWhiteSpace(corePath) || string.IsNullOrWhiteSpace(romPath))
        {
            Debug.LogError("[RetroArchMuseum] Заполните corePath и romPath!");
            yield break;
        }
        string cfgPath = WriteHiddenConfig();

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        virtualDisplay = FindFreeDisplay();
        _currentDisplay = virtualDisplay;

        var xvfbPsi = new ProcessStartInfo
        {
            FileName = "Xvfb",
            Arguments = $"{virtualDisplay} -screen 0 {initialWidth}x{initialHeight}x24 +extension GLX +extension RANDR +extension Composite +extension XTEST +render -nolisten tcp -ac",
            UseShellExecute = false
        };
        Debug.Log($"[RetroArchMuseum] Xvfb: {xvfbPsi.Arguments}");
        _xvfb = Process.Start(xvfbPsi);
        if (_xvfb == null) { Debug.LogError("Xvfb не запустился"); _launched = false; yield break; }

        float rto = 8f, rt = 0f;
        while (rt < rto && _x11Capture == null)
        {
            if (_xvfb.HasExited) { Debug.LogError($"Xvfb exited {_xvfb.ExitCode}"); _launched = false; yield break; }
            _x11Capture = X11Capture.TryCreate(virtualDisplay);
            if (_x11Capture != null) break;
            rt += 0.25f;
            yield return new WaitForSeconds(0.25f);
        }
        if (_x11Capture == null) { Debug.LogError("Дисплей не открылся"); Cleanup(); _launched = false; yield break; }

        var psi = new ProcessStartInfo
        {
            FileName = retroarchBinary,
            Arguments = $"-L \"{corePath}\" \"{romPath}\" --config=\"{cfgPath}\"",
            UseShellExecute = false
        };
        psi.Environment["DISPLAY"] = virtualDisplay;
        psi.Environment["SDL_VIDEODRIVER"] = "x11";
        psi.Environment["LIBGL_ALWAYS_SOFTWARE"] = "1";
        psi.Environment.Remove("WAYLAND_DISPLAY");
        Debug.Log($"[RetroArchMuseum] RetroArch: {psi.Arguments} (DISPLAY={virtualDisplay})");
        _retroarch = Process.Start(psi);
        if (_retroarch == null) { Debug.LogError("RetroArch не запустился"); Cleanup(); _launched = false; yield break; }

        float timeout = 30f, t = 0f;
        bool inited = false;
        while (t < timeout && !inited)
        {
            if (_retroarch.HasExited) { Debug.LogError($"RetroArch exited {_retroarch.ExitCode}"); Cleanup(); _launched = false; yield break; }
            inited = _x11Capture.Init(_retroarch.Id, initialWidth, initialHeight);
            t += 0.25f;
            yield return new WaitForSeconds(0.25f);
        }
        if (!inited) { Debug.LogError("Окно RetroArch не найдено на " + virtualDisplay); Cleanup(); _launched = false; yield break; }

        _w = Mathf.Max(1, _x11Capture.Width);
        _h = Mathf.Max(1, _x11Capture.Height);
        CreateTextureAndBuffer(_w, _h);
        _capturing = true;
        Debug.Log($"[RetroArchMuseum] Захват: {_w}x{_h} на {virtualDisplay}");
#elif UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        var psi = new ProcessStartInfo
        {
            FileName = retroarchBinary,
            Arguments = $"-L \"{corePath}\" \"{romPath}\" --config=\"{cfgPath}\"",
            UseShellExecute = false
        };
        Debug.Log($"[RetroArchMuseum] RetroArch: {psi.Arguments}");
        _retroarch = Process.Start(psi);
        if (_retroarch == null) { Debug.LogError("RetroArch не запустился"); _launched = false; yield break; }

        _winCapture = new WinCapture();
        if (!_winCapture.IsValid) { Debug.LogError("WinCapture create failed"); Cleanup(); _launched = false; yield break; }

        float timeout = 30f, t = 0f;
        bool inited = false;
        while (t < timeout && !inited)
        {
            if (_retroarch.HasExited) { Debug.LogError($"RetroArch exited {_retroarch.ExitCode}"); Cleanup(); _launched = false; yield break; }
            inited = _winCapture.Init(_retroarch.Id, initialWidth, initialHeight);
            t += 0.25f;
            yield return new WaitForSeconds(0.25f);
        }
        if (!inited) { Debug.LogError("Окно RetroArch не найдено"); Cleanup(); _launched = false; yield break; }

        _w = Mathf.Max(1, _winCapture.Width);
        _h = Mathf.Max(1, _winCapture.Height);
        CreateTextureAndBuffer(_w, _h);
        _capturing = true;
        Debug.Log($"[RetroArchMuseum] Захват: {_w}x{_h}");
#endif
    }

    private void AssignExistingTexture()
    {
        if (_texture == null || screenRenderer == null) return;
        var mat = screenRenderer.material;
        mat.mainTexture = _texture;
        if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", _texture);
        if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", _texture);
    }

    private void CreateTextureAndBuffer(int w, int h)
    {
        if (_texture != null && _texture.width == w && _texture.height == h && _bufferPtr != IntPtr.Zero)
        { AssignExistingTexture(); return; }

        if (_texture != null) Destroy(_texture);
        if (_bufferPtr != IntPtr.Zero) Marshal.FreeHGlobal(_bufferPtr);

        _texture = new Texture2D(w, h, TextureFormat.BGRA32, false);
        _texture.filterMode = FilterMode.Bilinear;
        _texture.wrapMode = TextureWrapMode.Clamp;
        _bufferPtr = Marshal.AllocHGlobal(w * h * 4);
        AssignExistingTexture();
    }

    private void Update()
    {
        if (!_capturing) return;

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        if (_x11Capture == null) return;
        int curW = _x11Capture.Width, curH = _x11Capture.Height;
        if (curW > 0 && curH > 0 && (curW != _w || curH != _h)) { _w = curW; _h = curH; CreateTextureAndBuffer(_w, _h); }
        _x11Capture.Frame(_bufferPtr);
#elif UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        if (_winCapture == null) return;
        int curW = _winCapture.Width, curH = _winCapture.Height;
        if (curW > 0 && curH > 0 && (curW != _w || curH != _h)) { _w = curW; _h = curH; CreateTextureAndBuffer(_w, _h); }
        _winCapture.Frame(_bufferPtr);
#endif

        _texture.LoadRawTextureData(_bufferPtr, _w * _h * 4);
        _texture.Apply(false);

        for (int i = 0; i < Keys.Length; i++)
        {
            if (Input.GetKeyDown(Keys[i])) SendKey(i, true);
            if (Input.GetKeyUp(Keys[i])) SendKey(i, false);
        }
    }

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    private void SendKey(int i, bool down)
    {
        _x11Capture?.SendKeysym(Keysyms[i], down ? 1 : 0);
        if (logInput) Debug.Log($"[Input] {Keys[i]} -> {Keysyms[i]} {(down ? "down" : "up")}");
    }
#elif UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    private void SendKey(int i, bool down)
    {
        _winCapture?.SendVk(Vks[i], down ? 1 : 0);
        if (logInput) Debug.Log($"[Input] {Keys[i]} -> VK 0x{Vks[i]:X} {(down ? "down" : "up")}");
    }
#else
    private void SendKey(int i, bool down) { }
#endif

    private void OnDestroy() { Cleanup(); ReleaseResources(); }
    private void OnApplicationQuit() { Cleanup(); ReleaseResources(); }

    private void ReleaseResources()
    {
        if (_texture != null) { Destroy(_texture); _texture = null; }
        if (_bufferPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_bufferPtr); _bufferPtr = IntPtr.Zero; }
    }

    private void Cleanup()
    {
        _capturing = false;

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        if (_x11Capture != null) { try { _x11Capture.Dispose(); } catch { } _x11Capture = null; }
#endif
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        if (_winCapture != null) { try { _winCapture.Dispose(); } catch { } _winCapture = null; }
#endif

        if (_retroarch != null)
        {
            try { if (!_retroarch.HasExited) { _retroarch.Kill(); _retroarch.WaitForExit(1500); } } catch { }
            _retroarch = null;
        }

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        if (_xvfb != null)
        {
            try {
                if (!_xvfb.HasExited) { _xvfb.Kill(); _xvfb.WaitForExit(1500); }
                if (_xvfb.HasExited) DeleteDisplayFiles(_currentDisplay);
            } catch { }
            _xvfb = null;
        }
        _currentDisplay = null;
#endif
    }
}
CS

# ---------- 5. Guard X11Capture.cs for Windows builds ----------
python3 - << 'PY'
p = "Assets/Plugins/x86_64/X11Capture.cs"
s = open(p).read()
if not s.lstrip().startswith("#if UNITY_STANDALONE_LINUX"):
    wrapped = "#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX\n" + s + "\n#endif\n"
    open(p, "w").write(wrapped)
    print("X11Capture.cs guarded for Linux")
else:
    print("X11Capture.cs already guarded")
PY

echo ""
echo "=== Готово ==="
echo "Что сделано:"
echo "  Assets/Plugins/x86_64/win_capture.cpp    — исходник Windows-плагина"
echo "  Assets/Plugins/x86_64/win_capture.dll    — собранный плагин (если был mingw)"
echo "  Assets/Plugins/x86_64/WinCapture.cs      — C# обёртка"
echo "  Assets/Plugins/x86_64/RetroArchMuseumController.cs — переписан под обе ОС"
echo "  Assets/Plugins/x86_64/X11Capture.cs      — обёрнут в #if для Linux"
echo ""
echo "На Windows-машине нужно:"
echo "  1. Установить RetroArch (portable ZIP) и ядро под нужную игру."
echo "  2. В инспекторе RetroArchMuseumController указать полные пути:"
echo "     Retroarch Binary = C:\\RetroArch\\retroarch.exe"
echo "     Core Path        = C:\\RetroArch\\cores\\nestopia_libretro.dll"
echo "     Rom Path         = C:\\Games\\Super Mario Bros. (World).nes"
echo "  3. Убедиться, что libx11_capture.so исключён из Windows-сборки"
echo "     (в Inspector плагина снимите Windows-платформы), а win_capture.dll — включён для Standalone Windows x86_64."
echo "  4. Собрать проект под Windows x86_64."
