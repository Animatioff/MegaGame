#!/usr/bin/env bash
set -euo pipefail
DIR="Assets/Plugins/x86_64"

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
    private string _currentDisplay;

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

    private static void DeleteDisplayFiles(string display)
    {
        if (string.IsNullOrEmpty(display) || display.Length < 2 || display[0] != ':') return;
        if (!int.TryParse(display.Substring(1), out int n)) return;
        try { File.Delete($"/tmp/.X{n}-lock"); } catch { }
        try { File.Delete($"/tmp/.X11-unix/X{n}"); } catch { }
    }

    private void OnEnable()
    {
        AssignExistingTexture();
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

    private void Start() { }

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
        _currentDisplay = virtualDisplay;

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
            _launched = false;
            yield break;
        }

        // Ждём, пока дисплей реально начнёт открываться
        float readyTimeout = 8f, readyT = 0f;
        while (readyT < readyTimeout && _capture == null)
        {
            if (_xvfb.HasExited)
            {
                Debug.LogError($"[RetroArchMuseum] Xvfb завершился с кодом {_xvfb.ExitCode}");
                _launched = false;
                yield break;
            }
            _capture = X11Capture.TryCreate(virtualDisplay);
            if (_capture != null) break;
            readyT += 0.25f;
            yield return new WaitForSeconds(0.25f);
        }
        if (_capture == null)
        {
            Debug.LogError($"[RetroArchMuseum] Дисплей {virtualDisplay} так и не стал доступен");
            Cleanup();
            _launched = false;
            yield break;
        }
        Debug.Log($"[RetroArchMuseum] Xvfb готов: {virtualDisplay}");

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
            Cleanup();
            _launched = false;
            yield break;
        }

        float timeout = 30f, t = 0f;
        bool inited = false;
        while (t < timeout && !inited)
        {
            if (_retroarch.HasExited)
            {
                Debug.LogError($"[RetroArchMuseum] RetroArch завершился с кодом {_retroarch.ExitCode}");
                Cleanup();
                _launched = false;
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
            _launched = false;
            yield break;
        }

        _w = Mathf.Max(1, _capture.Width);
        _h = Mathf.Max(1, _capture.Height);
        CreateTextureAndBuffer(_w, _h);
        _capturing = true;
        Debug.Log($"[RetroArchMuseum] Захват запущен: {_w}x{_h} на {virtualDisplay}");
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
        {
            AssignExistingTexture();
            return;
        }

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

    private void OnDestroy()
    {
        Cleanup();
        ReleaseResources();
    }

    private void OnApplicationQuit()
    {
        Cleanup();
        ReleaseResources();
    }

    private void ReleaseResources()
    {
        if (_texture != null)
        {
            Destroy(_texture);
            _texture = null;
        }
        if (_bufferPtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_bufferPtr);
            _bufferPtr = IntPtr.Zero;
        }
    }

    private void Cleanup()
    {
        _capturing = false;

        if (_capture != null)
        {
            try { _capture.Dispose(); } catch { }
            _capture = null;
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
                if (_xvfb.HasExited)
                    DeleteDisplayFiles(_currentDisplay);
            }
            catch { }
            _xvfb = null;
        }

        _currentDisplay = null;
    }
}
CS

echo "OK: C# files updated (no .so rebuild needed)"
