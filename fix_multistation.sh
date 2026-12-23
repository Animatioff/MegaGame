#!/usr/bin/env bash
set -euo pipefail
DIR="Assets/Plugins/x86_64"

cat > "$DIR/x11_capture.cpp" << 'CPP'
#include <X11/Xlib.h>
#include <X11/Xutil.h>
#include <X11/Xatom.h>
#include <X11/extensions/Xcomposite.h>
#include <X11/extensions/XShm.h>
#include <X11/extensions/XTest.h>
#include <sys/ipc.h>
#include <sys/shm.h>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <atomic>
#include <mutex>

static const int MAX_SESSIONS = 16;

struct CaptureSession {
    Display* dpy = nullptr;
    char display_name[128] = {0};
    Window target = 0;
    XImage* ximg = nullptr;
    XShmSegmentInfo shminfo;
    bool shm_attached = false;
    int width = 640;
    int height = 480;
    std::atomic<bool> composite_ok{false};
};

static CaptureSession* g_sessions[MAX_SESSIONS] = {nullptr};
static std::mutex g_sessions_mtx;
static std::atomic<int> g_last_error{0};

static int x11_error_handler(Display*, XErrorEvent* ev) {
    g_last_error.store(ev->error_code);
    return 0;
}

static CaptureSession* get_session(int handle) {
    if (handle < 0 || handle >= MAX_SESSIONS) return nullptr;
    return g_sessions[handle];
}

static Window find_window_by_pid_rec(Display* dpy, Window w, pid_t pid, Atom pid_atom) {
    if (pid_atom != None) {
        Atom actual_type; int actual_format; unsigned long nitems, bytes_after;
        unsigned char* prop = nullptr;
        if (XGetWindowProperty(dpy, w, pid_atom, 0, 1, False, XA_CARDINAL,
                               &actual_type, &actual_format, &nitems, &bytes_after, &prop) == Success && prop) {
            pid_t wpid = (nitems > 0) ? (pid_t)(*(unsigned long*)prop) : 0;
            XFree(prop);
            if (wpid == pid) return w;
        }
    }
    Window root_ret, parent_ret, *children = nullptr;
    unsigned int nchildren = 0;
    if (XQueryTree(dpy, w, &root_ret, &parent_ret, &children, &nchildren)) {
        for (unsigned int i = 0; i < nchildren; ++i) {
            Window res = find_window_by_pid_rec(dpy, children[i], pid, pid_atom);
            if (res) { if (children) XFree(children); return res; }
        }
        if (children) XFree(children);
    }
    return 0;
}

static void free_shm_image(CaptureSession* s) {
    if (s->ximg) {
        if (s->shm_attached && s->dpy) {
            XShmDetach(s->dpy, &s->shminfo);
            s->shm_attached = false;
        }
        if (s->shminfo.shmaddr && s->shminfo.shmaddr != (char*)-1) {
            shmdt(s->shminfo.shmaddr);
            s->shminfo.shmaddr = nullptr;
        }
        if (s->shminfo.shmid >= 0) {
            shmctl(s->shminfo.shmid, IPC_RMID, nullptr);
            s->shminfo.shmid = -1;
        }
        s->ximg->data = nullptr;
        XDestroyImage(s->ximg);
        s->ximg = nullptr;
    }
}

static bool create_shm_image(CaptureSession* s, int w, int h) {
    free_shm_image(s);
    Visual* vis = DefaultVisual(s->dpy, DefaultScreen(s->dpy));
    int depth = DefaultDepth(s->dpy, DefaultScreen(s->dpy));
    memset(&s->shminfo, 0, sizeof(s->shminfo));
    s->shminfo.shmid = -1;
    s->ximg = XShmCreateImage(s->dpy, vis, depth, ZPixmap, nullptr, &s->shminfo, w, h);
    if (!s->ximg) return false;
    s->shminfo.shmid = shmget(IPC_PRIVATE, (size_t)s->ximg->bytes_per_line * h, IPC_CREAT | 0777);
    if (s->shminfo.shmid < 0) { XDestroyImage(s->ximg); s->ximg = nullptr; return false; }
    s->shminfo.shmaddr = s->ximg->data = (char*)shmat(s->shminfo.shmid, nullptr, 0);
    if (s->shminfo.shmaddr == (char*)-1) {
        shmctl(s->shminfo.shmid, IPC_RMID, nullptr);
        XDestroyImage(s->ximg); s->ximg = nullptr; return false;
    }
    s->shminfo.readOnly = False;
    if (!XShmAttach(s->dpy, &s->shminfo)) {
        shmdt(s->shminfo.shmaddr);
        shmctl(s->shminfo.shmid, IPC_RMID, nullptr);
        XDestroyImage(s->ximg); s->ximg = nullptr; return false;
    }
    s->shm_attached = true;
    return true;
}

static void convert_image_to_bgra(const XImage* img, uint8_t* dst, int w, int h) {
    for (int y = 0; y < h; ++y) {
        const uint8_t* src_row = (const uint8_t*)img->data + y * img->bytes_per_line;
        uint8_t* dst_row = dst + y * w * 4;
        if (img->bits_per_pixel == 32) {
            const uint32_t* src = (const uint32_t*)src_row;
            uint32_t* d = (uint32_t*)dst_row;
            for (int x = 0; x < w; ++x) d[x] = src[x] | 0xFF000000u;
        } else if (img->bits_per_pixel == 16) {
            const uint16_t* src = (const uint16_t*)src_row;
            for (int x = 0; x < w; ++x) {
                uint16_t p = src[x];
                uint8_t r = (uint8_t)(((p >> 11) & 0x1F) * 255 / 31);
                uint8_t g = (uint8_t)(((p >> 5) & 0x3F) * 255 / 63);
                uint8_t b = (uint8_t)((p & 0x1F) * 255 / 31);
                dst_row[x * 4 + 0] = b;
                dst_row[x * 4 + 1] = g;
                dst_row[x * 4 + 2] = r;
                dst_row[x * 4 + 3] = 255;
            }
        }
    }
}

extern "C" {

int x11_capture_create(const char* display_name) {
    std::lock_guard<std::mutex> lock(g_sessions_mtx);
    int slot = -1;
    for (int i = 0; i < MAX_SESSIONS; ++i) {
        if (g_sessions[i] == nullptr) { slot = i; break; }
    }
    if (slot < 0) return -1;

    auto* s = new CaptureSession();
    if (display_name && *display_name) {
        strncpy(s->display_name, display_name, sizeof(s->display_name) - 1);
        s->display_name[sizeof(s->display_name) - 1] = 0;
    }
    s->dpy = XOpenDisplay(s->display_name[0] ? s->display_name : nullptr);
    if (!s->dpy) { delete s; return -1; }
    XSetErrorHandler(x11_error_handler);
    g_sessions[slot] = s;
    fprintf(stderr, "[x11_capture] create handle=%d display='%s' dpy=%p\n",
            slot, s->display_name[0] ? s->display_name : "default", (void*)s->dpy);
    return slot;
}

void x11_capture_destroy(int handle) {
    CaptureSession* s = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_sessions_mtx);
        if (handle < 0 || handle >= MAX_SESSIONS) return;
        s = g_sessions[handle];
        g_sessions[handle] = nullptr;
    }
    if (!s) return;
    free_shm_image(s);
    if (s->dpy) {
        if (s->target && s->composite_ok.load()) {
            XCompositeUnredirectWindow(s->dpy, s->target, CompositeRedirectAutomatic);
        }
        XCloseDisplay(s->dpy);
    }
    delete s;
}

void x11_capture_set_display(int handle, const char* displayName) {
    CaptureSession* s = get_session(handle);
    if (!s) return;
    if (s->dpy) {
        const char* cur = DisplayString(s->dpy);
        if (displayName && cur && strcmp(displayName, cur) == 0) return;
        XCloseDisplay(s->dpy);
        s->dpy = nullptr;
    }
    if (displayName && *displayName) {
        strncpy(s->display_name, displayName, sizeof(s->display_name) - 1);
        s->display_name[sizeof(s->display_name) - 1] = 0;
    } else {
        s->display_name[0] = 0;
    }
    s->dpy = XOpenDisplay(s->display_name[0] ? s->display_name : nullptr);
    fprintf(stderr, "[x11_capture] set_display(%d, '%s') -> dpy=%p\n",
            handle, s->display_name[0] ? s->display_name : "default", (void*)s->dpy);
}

bool x11_capture_init(int handle, int pid, int requested_width, int requested_height) {
    CaptureSession* s = get_session(handle);
    if (!s) return false;
    if (!s->dpy) {
        s->dpy = XOpenDisplay(s->display_name[0] ? s->display_name : nullptr);
        if (!s->dpy) { fprintf(stderr, "[x11_capture] XOpenDisplay failed (handle %d)\n", handle); return false; }
        XSetErrorHandler(x11_error_handler);
    }

    Window root = DefaultRootWindow(s->dpy);
    Atom pid_atom = XInternAtom(s->dpy, "_NET_WM_PID", False);
    s->target = find_window_by_pid_rec(s->dpy, root, (pid_t)pid, pid_atom);
    if (!s->target) { fprintf(stderr, "[x11_capture] window for pid %d not found (handle %d)\n", pid, handle); return false; }

    XWindowAttributes attr;
    if (!XGetWindowAttributes(s->dpy, s->target, &attr)) { fprintf(stderr, "[x11_capture] XGetWindowAttributes failed\n"); return false; }
    s->width = attr.width > 0 ? attr.width : requested_width;
    s->height = attr.height > 0 ? attr.height : requested_height;

    XSetInputFocus(s->dpy, s->target, RevertToParent, CurrentTime);

    if (XShmQueryExtension(s->dpy)) {
        if (!create_shm_image(s, s->width, s->height))
            fprintf(stderr, "[x11_capture] XShm create failed, fallback XGetImage\n");
    }

    g_last_error.store(0);
    XCompositeRedirectWindow(s->dpy, s->target, CompositeRedirectAutomatic);
    XSync(s->dpy, False);
    s->composite_ok.store(g_last_error.load() == 0);
    fprintf(stderr, "[x11_capture] init handle=%d pid=%d win=0x%lx size=%dx%d composite=%d shm=%d\n",
            handle, pid, (unsigned long)s->target, s->width, s->height,
            (int)s->composite_ok.load(), (int)(s->ximg != nullptr));
    return true;
}

int x11_capture_get_width(int handle) {
    CaptureSession* s = get_session(handle);
    return s ? s->width : 0;
}

int x11_capture_get_height(int handle) {
    CaptureSession* s = get_session(handle);
    return s ? s->height : 0;
}

void x11_capture_frame(int handle, uint8_t* out_bgra) {
    CaptureSession* s = get_session(handle);
    if (!s || !s->dpy || !s->target || !out_bgra) return;

    XWindowAttributes attr;
    if (XGetWindowAttributes(s->dpy, s->target, &attr)) {
        if (attr.width > 0 && attr.height > 0 && (attr.width != s->width || attr.height != s->height)) {
            s->width = attr.width; s->height = attr.height;
            if (s->ximg) { free_shm_image(s); create_shm_image(s, s->width, s->height); }
        }
    }

    bool captured = false;
    if (s->composite_ok.load()) {
        g_last_error.store(0);
        Pixmap pm = XCompositeNameWindowPixmap(s->dpy, s->target);
        XSync(s->dpy, False);
        if (pm && g_last_error.load() == 0) {
            if (s->ximg && s->shm_attached) {
                XShmGetImage(s->dpy, pm, s->ximg, 0, 0, AllPlanes);
                convert_image_to_bgra(s->ximg, out_bgra, s->width, s->height);
                captured = true;
            } else {
                XImage* img = XGetImage(s->dpy, pm, 0, 0, s->width, s->height, AllPlanes, ZPixmap);
                if (img) { convert_image_to_bgra(img, out_bgra, s->width, s->height); XDestroyImage(img); captured = true; }
            }
            XFreePixmap(s->dpy, pm);
        }
    }

    if (!captured) {
        XImage* img = XGetImage(s->dpy, s->target, 0, 0, s->width, s->height, AllPlanes, ZPixmap);
        if (img) { convert_image_to_bgra(img, out_bgra, s->width, s->height); XDestroyImage(img); }
    }
}

void x11_send_keysym(int handle, const char* keysym_name, int down) {
    CaptureSession* s = get_session(handle);
    if (!s || !s->dpy || !s->target || !keysym_name) return;
    KeySym ks = XStringToKeysym(keysym_name);
    if (ks == NoSymbol) return;
    KeyCode kc = XKeysymToKeycode(s->dpy, ks);
    if (!kc) return;

    XSetInputFocus(s->dpy, s->target, RevertToParent, CurrentTime);
    XTestFakeKeyEvent(s->dpy, kc, down ? True : False, 0);
    XFlush(s->dpy);
}

void x11_capture_shutdown(int handle) {
    CaptureSession* s = get_session(handle);
    if (!s) return;
    free_shm_image(s);
    if (s->dpy) {
        if (s->target && s->composite_ok.load())
            XCompositeUnredirectWindow(s->dpy, s->target, CompositeRedirectAutomatic);
        XCloseDisplay(s->dpy);
        s->dpy = nullptr;
    }
    s->target = 0;
    s->composite_ok.store(false);
}

} // extern "C"
CPP

cat > "$DIR/X11Capture.cs" << 'CS'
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

    public int Handle { get; private set; }

    public X11Capture(string display)
    {
        Handle = x11_capture_create(display);
        if (Handle < 0) throw new Exception("x11_capture_create failed");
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
CS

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

    [Header("Виртуальный дисплей")]
    public string virtualDisplay = ":99";

    [Header("Отладка")]
    public bool logInput = false;

    private Process _retroarch;
    private Process _xvfb;
    private X11Capture _capture;
    private Texture2D _texture;
    private IntPtr _bufferPtr = IntPtr.Zero;
    private int _w, _h;
    private bool _capturing;
    private bool _launched;

    private struct KeyBinding
    {
        public KeyCode Key;
        public string Keysym;
        public KeyBinding(KeyCode k, string ks) { Key = k; Keysym = ks; }
    }

    private static readonly KeyBinding[] Bindings = new[]
    {
        new KeyBinding(KeyCode.UpArrow,    "Up"),
        new KeyBinding(KeyCode.DownArrow,  "Down"),
        new KeyBinding(KeyCode.LeftArrow,  "Left"),
        new KeyBinding(KeyCode.RightArrow, "Right"),
        new KeyBinding(KeyCode.W, "w"),
        new KeyBinding(KeyCode.S, "s"),
        new KeyBinding(KeyCode.A, "a"),
        new KeyBinding(KeyCode.D, "d"),
        new KeyBinding(KeyCode.X, "x"),
        new KeyBinding(KeyCode.Space, "space"),
        new KeyBinding(KeyCode.Z, "z"),
        new KeyBinding(KeyCode.C, "c"),
        new KeyBinding(KeyCode.V, "v"),
        new KeyBinding(KeyCode.Return, "Return"),
        new KeyBinding(KeyCode.KeypadEnter, "Return"),
        new KeyBinding(KeyCode.RightShift, "Shift_R"),
        new KeyBinding(KeyCode.Q, "q"),
        new KeyBinding(KeyCode.E, "e"),
        new KeyBinding(KeyCode.Alpha1, "1"),
        new KeyBinding(KeyCode.Alpha2, "2"),
        new KeyBinding(KeyCode.Alpha3, "3"),
        new KeyBinding(KeyCode.Alpha4, "4"),
    };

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

    private void OnEnable()
    {
        if (!_launched)
        {
            _launched = true;
            StartCoroutine(LaunchRoutine());
        }
    }

    private void OnDisable()
    {
        Cleanup();
        _launched = false;
    }

    private void Start()
    {
        // На случай, если объект активен на старте и OnEnable уже сработал.
    }

    public void StopRendering()
    {
        Cleanup();
        _launched = false;
    }

    private string WriteHiddenConfig()
    {
        string cfgPath = Path.Combine(Application.persistentDataPath, "retroarch_hidden.cfg");
        string cfg = $@"
video_fullscreen = ""false""
video_windowed_fullscreen = ""false""
video_windowed_position_x = 0
video_windowed_position_y = 0
video_windowed_position_width = {initialWidth}
video_windowed_position_height = {initialHeight}
video_driver = ""gl""
video_threaded = ""true""
video_vsync = ""true""
pause_nonactive = ""false""
audio_enable = ""true""
audio_driver = ""pipewire""
input_driver = ""x""
config_save_on_exit = ""false""
menu_driver = ""null""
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
            Debug.LogError("[RetroArchMuseum] Заполните corePath и romPath в инспекторе!");
            yield break;
        }

        string cfgPath = WriteHiddenConfig();
        virtualDisplay = FindFreeDisplay();

        var xvfbPsi = new ProcessStartInfo
        {
            FileName = "Xvfb",
            Arguments = $"{virtualDisplay} -screen 0 {initialWidth}x{initialHeight}x24 +extension GLX +extension RANDR +extension Composite +extension XTEST +render -nolisten tcp -ac",
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        Debug.Log($"[RetroArchMuseum] Запуск Xvfb: {xvfbPsi.FileName} {xvfbPsi.Arguments}");
        _xvfb = Process.Start(xvfbPsi);
        if (_xvfb == null)
        {
            Debug.LogError("[RetroArchMuseum] Не удалось запустить Xvfb. Установите xvfb.");
            yield break;
        }

        yield return new WaitForSeconds(1.5f);
        if (_xvfb.HasExited)
        {
            Debug.LogError($"[RetroArchMuseum] Xvfb завершился с кодом {_xvfb.ExitCode}");
            yield break;
        }

        var psi = new ProcessStartInfo
        {
            FileName = retroarchBinary,
            Arguments = $"-L \"{corePath}\" \"{romPath}\" --config=\"{cfgPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        psi.Environment["DISPLAY"] = virtualDisplay;
        psi.Environment["SDL_VIDEODRIVER"] = "x11";
        psi.Environment["LIBGL_ALWAYS_SOFTWARE"] = "1";
        psi.Environment.Remove("WAYLAND_DISPLAY");

        Debug.Log($"[RetroArchMuseum] Запуск RetroArch: {psi.FileName} {psi.Arguments} (DISPLAY={virtualDisplay})");
        _retroarch = Process.Start(psi);
        if (_retroarch == null)
        {
            Debug.LogError("[RetroArchMuseum] Не удалось запустить RetroArch");
            yield break;
        }

        _capture = new X11Capture(virtualDisplay);

        float timeout = 20f;
        float t = 0f;
        bool inited = false;
        while (t < timeout && !inited)
        {
            if (_retroarch.HasExited)
            {
                Debug.LogError($"[RetroArchMuseum] RetroArch завершился с кодом {_retroarch.ExitCode}");
                Cleanup();
                yield break;
            }
            inited = _capture.Init(_retroarch.Id, initialWidth, initialHeight);
            t += 0.25f;
            yield return new WaitForSeconds(0.25f);
        }

        if (!inited)
        {
            Debug.LogError("[RetroArchMuseum] Не удалось найти X11-окно RetroArch на " + virtualDisplay);
            Cleanup();
            yield break;
        }

        _w = Mathf.Max(1, _capture.Width);
        _h = Mathf.Max(1, _capture.Height);
        CreateTextureAndBuffer(_w, _h);
        _capturing = true;
        Debug.Log($"[RetroArchMuseum] Захват запущен: {_w}x{_h} на {virtualDisplay}");
    }

    private void CreateTextureAndBuffer(int w, int h)
    {
        if (_texture != null) Destroy(_texture);
        if (_bufferPtr != IntPtr.Zero) Marshal.FreeHGlobal(_bufferPtr);

        _texture = new Texture2D(w, h, TextureFormat.BGRA32, false);
        _texture.filterMode = FilterMode.Bilinear;
        _texture.wrapMode = TextureWrapMode.Clamp;
        _bufferPtr = Marshal.AllocHGlobal(w * h * 4);

        if (screenRenderer != null)
        {
            var mat = screenRenderer.material;
            mat.mainTexture = _texture;
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", _texture);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", _texture);
        }
    }

    private void Update()
    {
        if (!_capturing || _capture == null) return;

        int curW = _capture.Width;
        int curH = _capture.Height;
        if (curW > 0 && curH > 0 && (curW != _w || curH != _h))
        {
            _w = curW; _h = curH;
            CreateTextureAndBuffer(_w, _h);
        }

        _capture.Frame(_bufferPtr);
        _texture.LoadRawTextureData(_bufferPtr, _w * _h * 4);
        _texture.Apply(false);

        for (int i = 0; i < Bindings.Length; i++)
        {
            var b = Bindings[i];
            if (Input.GetKeyDown(b.Key))
            {
                _capture.SendKeysym(b.Keysym, 1);
                if (logInput) Debug.Log($"[Input] down {b.Key} -> {b.Keysym}");
            }
            if (Input.GetKeyUp(b.Key))
            {
                _capture.SendKeysym(b.Keysym, 0);
                if (logInput) Debug.Log($"[Input] up {b.Key} -> {b.Keysym}");
            }
        }
    }

    private void OnDestroy() => Cleanup();
    private void OnApplicationQuit() => Cleanup();

    private void Cleanup()
    {
        _capturing = false;

        if (_capture != null)
        {
            try { _capture.Dispose(); } catch { }
            _capture = null;
        }

        if (_bufferPtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_bufferPtr);
            _bufferPtr = IntPtr.Zero;
        }
        if (_texture != null)
        {
            Destroy(_texture);
            _texture = null;
        }
        if (_retroarch != null)
        {
            try
            {
                if (!_retroarch.HasExited)
                {
                    _retroarch.Kill();
                    _retroarch.WaitForExit(1500);
                }
            }
            catch { }
            _retroarch = null;
        }
        if (_xvfb != null)
        {
            try
            {
                if (!_xvfb.HasExited)
                {
                    _xvfb.Kill();
                    _xvfb.WaitForExit(1500);
                }
            }
            catch { }
            _xvfb = null;
        }
    }
}
CS

LIB_PATH=$(nix-instantiate --eval --strict -E 'with import <nixpkgs> {}; lib.makeLibraryPath [ libX11 libXcomposite libXext libXtst libXi ]' | tr -d '"')
nix-shell -p gcc libX11 libXcomposite libXext libXtst libXi --run "
  g++ -shared -fPIC -O2 -Wl,-rpath,$LIB_PATH \
    -o '$DIR/libx11_capture.so' \
    '$DIR/x11_capture.cpp' \
    -lX11 -lXcomposite -lXext -lXtst -lXi
"

echo "OK: libx11_capture.so rebuilt"
