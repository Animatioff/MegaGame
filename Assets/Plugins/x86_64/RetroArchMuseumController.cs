using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

[DisallowMultipleComponent]
public sealed class RetroArchMuseumController : MonoBehaviour
{
    [Header("Пути")]
    public string retroarchBinary = "retroarch";
    public string corePath = "";
    public string romPath  = "";
    public string windowsCorePath = "";
    public bool launchOnEnable = false;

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

    private RetroArchProcess _winProcess;

    // Эта сборка RetroArch не читает клавиатуру, пока её окно не активно, а WM_KEYDOWN не попадает в RetroPad.
    // Поэтому Unity остаётся в фокусе и передаёт кнопки командой SET_INPUT на порт, открытый только для 127.0.0.1.
    private Socket _inputSocket;
    private IPEndPoint _inputEndPoint;
    private readonly bool[] _buttonsSent = new bool[Buttons.Length];
    private readonly int[] _axesSent = new int[Axes.Length];

    private static readonly (KeyCode key, string control)[] Buttons =
    {
        (KeyCode.UpArrow, "up"), (KeyCode.DownArrow, "down"), (KeyCode.LeftArrow, "left"), (KeyCode.RightArrow, "right"),
        (KeyCode.Space, "a"), (KeyCode.C, "b"), (KeyCode.X, "x"), (KeyCode.Z, "y"),
        (KeyCode.Return, "start"), (KeyCode.RightShift, "select"),
        (KeyCode.Q, "l"), (KeyCode.E, "r"), (KeyCode.V, "l2"), (KeyCode.Alpha3, "r2"),
        (KeyCode.Alpha2, "l3"), (KeyCode.Alpha4, "r3"),
    };

    // Положительное направление Y у RetroPad — вниз.
    private static readonly (KeyCode minus, KeyCode plus, string control)[] Axes =
    {
        (KeyCode.A, KeyCode.D, "left_x"), (KeyCode.W, KeyCode.S, "left_y"),
    };
#endif

    // RetroArch может работать только у одной консоли.
    private static RetroArchMuseumController _active;

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    private Process _retroarch;
#endif
    private Texture2D _texture;
    private IntPtr _bufferPtr = IntPtr.Zero;
    private int _w, _h;
    private bool _capturing;
    private bool _launched;
    private Coroutine _launchCoroutine;

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    private static readonly KeyCode[] Keys = new[]
    {
        KeyCode.UpArrow, KeyCode.DownArrow, KeyCode.LeftArrow, KeyCode.RightArrow,
        KeyCode.W, KeyCode.S, KeyCode.A, KeyCode.D,
        KeyCode.Space, KeyCode.C, KeyCode.X, KeyCode.Z, KeyCode.V,
        KeyCode.Return, KeyCode.RightShift, KeyCode.Q, KeyCode.E,
        KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4,
    };

    private static readonly string[] Keysyms = new[]
    {
        "Up", "Down", "Left", "Right",
        "w", "s", "a", "d",
        "space", "c", "x", "z", "v",
        "Return", "Shift_R", "q", "e",
        "1", "2", "3", "4",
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
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        // Захват кадров должен продолжаться, если игрок переключился в другое окно.
        Application.runInBackground = true;
#endif
        AssignExistingTexture();
        if (launchOnEnable && !string.IsNullOrWhiteSpace(corePath) && !string.IsNullOrWhiteSpace(romPath))
            StartRendering();
    }

    public void StartRendering()
    {
        if (!isActiveAndEnabled || _launched) return;
        if (_active != null && _active != this) _active.StopRendering();
        _active = this;
        _launched = true;
        _launchCoroutine = StartCoroutine(LaunchRoutine());
    }

    private void CancelLaunchRoutine()
    {
        if (_launchCoroutine == null) return;
        StopCoroutine(_launchCoroutine);
        _launchCoroutine = null;
    }

    private void OnDisable() => StopRendering();

    public void StopRendering()
    {
        CancelLaunchRoutine();
        Cleanup();
        _launched = false;
        if (_active == this) _active = null;
    }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    private string WriteWindowsConfig(int commandPort)
    {
        string cfgPath = Path.Combine(Application.persistentDataPath, "retroarch_hidden.cfg");
        // video_window_save_positions обязателен: без него video_windowed_position_* игнорируются
        // и окно создаётся на видимой части экрана.
        // Клавиатурные привязки сняты: единственный источник клавиш — Unity (SendInput).
        var cfg = new StringBuilder($@"
video_fullscreen = ""false""
video_windowed_fullscreen = ""false""
video_window_save_positions = ""true""
video_windowed_position_x = ""-32000""
video_windowed_position_y = ""-32000""
video_windowed_position_width = ""{initialWidth}""
video_windowed_position_height = ""{initialHeight}""
video_driver = ""gl""
video_threaded = ""true""
video_vsync = ""true""
pause_nonactive = ""false""
audio_enable = ""true""
audio_driver = ""wasapi""
input_driver = ""raw""
input_joypad_background = ""true""
config_save_on_exit = ""false""
history_list_enable = ""false""
menu_driver = ""null""
menu_show_load_content_animation = ""false""
notification_show_autoconfig = ""false""
network_cmd_enable = ""true""
network_cmd_port = ""{commandPort}""
network_cmd_bind_address = ""127.0.0.1""
input_enable_hotkey = ""nul""
input_hold_fast_forward = ""nul""
input_toggle_fast_forward = ""nul""
input_screenshot = ""nul""
input_menu_toggle = ""nul""
input_exit_emulator = ""nul""
");
        foreach (var button in Buttons) cfg.Append($"input_player1_{button.control} = \"nul\"\n");
        File.WriteAllText(cfgPath, cfg.ToString());
        return cfgPath;
    }

    private static int FindFreeLocalUdpPort()
    {
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)probe.LocalEndPoint).Port;
        }
    }
#else
    private string WriteHiddenConfig()
    {
        string cfgPath = Path.Combine(Application.persistentDataPath, "retroarch_hidden.cfg");
#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        string videoDriver = "gl", inputDriver = "x", audioDriver = "pipewire", winX = "0", winY = "0";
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
savefile_directory = "E:\Git\MegaGame\Assets\Retroarch\saves"
savefile_directory = "Assets\Retroarch\saves"
";
        File.WriteAllText(cfgPath, cfg);
        return cfgPath;
    }
#endif

    private static string ResolvePath(string path)
    {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        // The scene stores the Linux core path. Select its Windows DLL counterpart when bundled.
        if (path.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
        {
            string windowsCore = Path.Combine(Application.streamingAssetsPath, "RetroArchWindows", "cores", Path.GetFileNameWithoutExtension(path) + ".dll");
            return windowsCore;
        }
#endif
        if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
        // В билде папки Assets/StreamingAssets нет: её содержимое лежит в <Игра>_Data/StreamingAssets.
        const string streamingPrefix = "Assets/StreamingAssets/";
        if (path.Replace('\\', '/').StartsWith(streamingPrefix, StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(Path.Combine(Application.streamingAssetsPath, path.Substring(streamingPrefix.Length)));

        string projectPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", path));
        if (File.Exists(projectPath)) return projectPath;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        // Ядра из Assets/Retroarch/cores в билд по этому пути не попадают, но есть рядом с RetroArch.
        string bundledCore = Path.Combine(Application.streamingAssetsPath, "RetroArchWindows", "cores", Path.GetFileName(path));
        if (File.Exists(bundledCore)) return Path.GetFullPath(bundledCore);
#endif
        return Path.GetFullPath(Path.Combine(Application.streamingAssetsPath, path));
    }

    private static string ResolveExecutable(string configuredPath, string defaultName)
    {
        string candidate = string.IsNullOrWhiteSpace(configuredPath) ? defaultName : configuredPath;
        if (Path.IsPathRooted(candidate) || candidate.IndexOf(Path.DirectorySeparatorChar) >= 0 || candidate.IndexOf(Path.AltDirectorySeparatorChar) >= 0)
            return ResolvePath(candidate);

        string bundled = Path.Combine(Application.streamingAssetsPath, candidate);
        if (File.Exists(bundled)) return bundled;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        string windowsBundle = Path.Combine(Application.streamingAssetsPath, "RetroArchWindows", "retroarch.exe");
        if (File.Exists(windowsBundle)) return windowsBundle;
#endif
        return candidate;
    }

    private IEnumerator LaunchRoutine()
    {
        if (string.IsNullOrWhiteSpace(corePath) || string.IsNullOrWhiteSpace(romPath))
        {
            Debug.LogError("[RetroArchMuseum] Заполните corePath и romPath!", this);
            _launched = false;
            yield break;
        }
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        string core = ResolvePath(string.IsNullOrWhiteSpace(windowsCorePath) ? corePath : windowsCorePath);
        string rom = ResolvePath(romPath);
        string exe = ResolveExecutable(retroarchBinary, "retroarch.exe");
        if (!File.Exists(exe) || !File.Exists(core) || !File.Exists(rom))
        {
            Debug.LogError($"[RetroArchMuseum] Файл не найден. RetroArch='{exe}', core='{core}', ROM='{rom}'", this);
            _launched = false;
            yield break;
        }
#endif

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        string cfgPath = WriteHiddenConfig();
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
        int commandPort = FindFreeLocalUdpPort();
        string cfgPath = WriteWindowsConfig(commandPort);
        string arguments = $"-L \"{core}\" \"{rom}\" --config=\"{cfgPath}\"";
        Debug.Log($"[RetroArchMuseum] RetroArch: {arguments}", this);

        _winCapture = new WinCapture();
        if (!_winCapture.IsValid) { Debug.LogError("WinCapture create failed"); Cleanup(); _launched = false; yield break; }

        try { _winProcess = new RetroArchProcess(exe, arguments, Path.GetDirectoryName(exe)); }
        catch (System.ComponentModel.Win32Exception e)
        {
            Debug.LogError($"[RetroArchMuseum] RetroArch не запустился: {e.Message} ({e.NativeErrorCode})", this);
            Cleanup(); _launched = false; yield break;
        }

        float deadline = Time.realtimeSinceStartup + 30f;
        while (!(_winProcess.PrepareWindow() && _winCapture.Init(_winProcess.Id, initialWidth, initialHeight)))
        {
            uint? exitCode = _winProcess.ExitCode;
            if (exitCode.HasValue || Time.realtimeSinceStartup > deadline)
            {
                Debug.LogError(exitCode.HasValue
                    ? $"[RetroArchMuseum] RetroArch завершился с кодом {exitCode.Value}"
                    : "[RetroArchMuseum] Окно RetroArch не найдено", this);
                Cleanup(); _launched = false; yield break;
            }
            _winProcess.KeepInBackground();
            yield return null;
        }

        _inputEndPoint = new IPEndPoint(IPAddress.Loopback, commandPort);
        _inputSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
        Array.Clear(_buttonsSent, 0, _buttonsSent.Length);
        Array.Clear(_axesSent, 0, _axesSent.Length);

        _w = Mathf.Max(1, _winCapture.Width);
        _h = Mathf.Max(1, _winCapture.Height);
        CreateTextureAndBuffer(_w, _h);
        _capturing = true;
        Debug.Log($"[RetroArchMuseum] Захват: {_w}x{_h}, PID {_winProcess.Id}", this);
#endif
    }

    private void AssignExistingTexture()
    {
        if (_texture == null || screenRenderer == null) return;
        var mat = screenRenderer.material;
        mat.mainTexture = _texture;
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
        if (mat.HasProperty("_BaseMap"))
        {
            mat.SetTexture("_BaseMap", _texture);
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            mat.SetTextureScale("_BaseMap", new Vector2(1f, -1f));
            mat.SetTextureOffset("_BaseMap", new Vector2(0f, 1f));
#endif
        }
        if (mat.HasProperty("_MainTex"))
        {
            mat.SetTexture("_MainTex", _texture);
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            mat.SetTextureScale("_MainTex", new Vector2(1f, -1f));
            mat.SetTextureOffset("_MainTex", new Vector2(0f, 1f));
#endif
        }
    }

    private void CreateTextureAndBuffer(int w, int h)
    {
        if (_texture != null && _texture.width == w && _texture.height == h && _bufferPtr != IntPtr.Zero)
        { AssignExistingTexture(); return; }

        if (_texture != null) Destroy(_texture);
        if (_bufferPtr != IntPtr.Zero) Marshal.FreeHGlobal(_bufferPtr);

        _texture = new Texture2D(w, h, TextureFormat.BGRA32, false, false);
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
        if (_winCapture == null || _winProcess == null) return;
        if (_winProcess.ExitCode.HasValue)
        {
            Debug.LogError($"[RetroArchMuseum] RetroArch неожиданно завершился с кодом {_winProcess.ExitCode}", this);
            StopRendering();
            return;
        }
        _winProcess.KeepInBackground();
        SendInput();
        int curW = _winCapture.Width, curH = _winCapture.Height;
        if (curW > 0 && curH > 0 && (curW != _w || curH != _h)) { _w = curW; _h = curH; CreateTextureAndBuffer(_w, _h); }
        _winCapture.Frame(_bufferPtr);
#endif

        _texture.LoadRawTextureData(_bufferPtr, _w * _h * 4);
        _texture.Apply(false);

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        for (int i = 0; i < Keys.Length; i++)
        {
            if (Input.GetKeyDown(Keys[i])) SendKey(i, true);
            if (Input.GetKeyUp(Keys[i])) SendKey(i, false);
        }
#endif
    }

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    private void SendKey(int i, bool down)
    {
        _x11Capture?.SendKeysym(Keysyms[i], down ? 1 : 0);
        if (logInput) Debug.Log($"[Input] {Keys[i]} -> {Keysyms[i]} {(down ? "down" : "up")}");
    }
#elif UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    private void SendInput()
    {
        // Без фокуса Unity все кнопки отпущены: набор текста в другом окне не управляет игрой.
        bool focused = Application.isFocused;
        for (int i = 0; i < Buttons.Length; i++)
        {
            bool down = focused && Input.GetKey(Buttons[i].key);
            if (down != _buttonsSent[i] && SendControl(Buttons[i].control, down ? 1 : 0)) _buttonsSent[i] = down;
        }
        for (int i = 0; i < Axes.Length; i++)
        {
            int value = 0;
            if (focused && Input.GetKey(Axes[i].plus)) value += 32767;
            if (focused && Input.GetKey(Axes[i].minus)) value -= 32767;
            if (value != _axesSent[i] && SendControl(Axes[i].control, value)) _axesSent[i] = value;
        }
    }

    private bool SendControl(string control, int value)
    {
        if (logInput) Debug.Log($"[Input] {control} = {value}", this);
        try
        {
            _inputSocket.SendTo(Encoding.ASCII.GetBytes($"SET_INPUT 1 {control} {value}"), _inputEndPoint);
            return true;
        }
        catch (SocketException) { return false; } // повторим в следующем кадре
    }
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
        if (_inputSocket != null) { _inputSocket.Dispose(); _inputSocket = null; }
        if (_winProcess != null) { _winProcess.Dispose(); _winProcess = null; }
#endif

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        if (_retroarch != null)
        {
            try { if (!_retroarch.HasExited) { _retroarch.Kill(); _retroarch.WaitForExit(1500); } } catch { }
            _retroarch = null;
        }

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
