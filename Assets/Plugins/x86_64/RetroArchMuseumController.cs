using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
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

    [Header("Звук")]
    [Range(0f, 1f)]
    [Tooltip("Громкость процесса RetroArch: 0 = тишина, 1 = без ослабления. Можно менять во время игры.")]
    public float volume = 0.5f;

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
audio_volume = ""0.000000""
audio_driver = ""{audioDriver}""
audio_wasapi_exclusive_mode = ""false""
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
        StartCoroutine(VolumeRoutine(_retroarch));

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
        StartCoroutine(VolumeRoutine(_retroarch));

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

    // ───────────────────────────── Громкость ─────────────────────────────

    // Аудиопоток появляется не сразу после старта процесса и может пересоздаваться
    // (смена частоты ядром, смена устройства), а ОС может вернуть ему старую громкость.
    // Поэтому первые секунды громкость ставится часто, затем раз в 2 с и сразу при движении слайдера.
    private IEnumerator VolumeRoutine(Process target)
    {
        const float fastPhase = 15f, fastInterval = 0.1f, slowInterval = 2f;
        int pid = target.Id;
        float started = Time.realtimeSinceStartup, nextApply = 0f, lastVolume = -1f;
        bool everApplied = false, warned = false;

        while (_retroarch == target)
        {
            float now = Time.realtimeSinceStartup;
            float v = Mathf.Clamp01(volume);

            if (now >= nextApply || !Mathf.Approximately(v, lastVolume))
            {
                bool ok = false;
#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
                // Внешние утилиты вызываются в фоне, чтобы не было рывков кадра.
                Task<bool> task = Task.Run(() => LinuxProcessVolume.Set(pid, v));
                while (!task.IsCompleted) yield return null;
                ok = task.Status == TaskStatus.RanToCompletion && task.Result;
#elif UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                try { ok = WindowsProcessVolume.Set(pid, v); }
                catch (Exception e)
                {
                    if (!warned) { warned = true; Debug.LogWarning("[RetroArchMuseum] Core Audio: " + e.Message); }
                }
#endif
                everApplied |= ok;
                lastVolume = v;
                now = Time.realtimeSinceStartup;
                nextApply = now + (now - started < fastPhase ? fastInterval : slowInterval);

                if (!everApplied && !warned && now - started > fastPhase)
                {
                    warned = true;
                    Debug.LogWarning("[RetroArchMuseum] Не удалось задать громкость: аудиопоток RetroArch не найден" +
                                     " (на Linux нужны wpctl или pactl).");
                }
            }
            yield return new WaitForSecondsRealtime(fastInterval);
        }
    }

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    private static class LinuxProcessVolume
    {
        public static bool Set(int rootPid, float volume)
        {
            string vol = volume.ToString("0.000", CultureInfo.InvariantCulture);
            HashSet<int> pids = ProcessTree(rootPid);

            // PipeWire. Находит и нативные потоки (audio_driver = "pipewire"), и потоки через pipewire-pulse.
            bool ok = false;
            foreach (int pid in pids)
                ok |= Run("wpctl", $"set-volume -p {pid} {vol}", out _) == 0;
            return ok || SetViaPactl(pids, volume);
        }

        // Запасной вариант: чистый PulseAudio или система без wpctl.
        private static bool SetViaPactl(HashSet<int> pids, float volume)
        {
            if (Run("pactl", "list sink-inputs", out string list) != 0) return false;

            string percent = Mathf.RoundToInt(volume * 100f).ToString(CultureInfo.InvariantCulture) + "%";
            string input = null;
            bool ok = false;
            foreach (string line in list.Split('\n'))
            {
                Match m = Regex.Match(line, @"^Sink Input #(\d+)");
                if (m.Success) { input = m.Groups[1].Value; continue; }

                m = Regex.Match(line, @"application\.process\.id = ""(\d+)""");
                if (m.Success && input != null && int.TryParse(m.Groups[1].Value, out int pid) && pids.Contains(pid))
                    ok |= Run("pactl", $"set-sink-input-volume {input} {percent}", out _) == 0;
            }
            return ok;
        }

        // Сам процесс и его потомки: retroarchBinary может быть скриптом-обёрткой или AppImage.
        private static HashSet<int> ProcessTree(int rootPid)
        {
            var parents = new Dictionary<int, int>();
            try
            {
                foreach (string dir in Directory.GetDirectories("/proc"))
                {
                    if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
                    try
                    {
                        // Формат: pid (имя) состояние ppid ...; имя может содержать пробелы и скобки.
                        string stat = File.ReadAllText(dir + "/stat");
                        string[] f = stat.Substring(stat.LastIndexOf(')') + 2).Split(' ');
                        parents[pid] = int.Parse(f[1], CultureInfo.InvariantCulture);
                    }
                    catch { } // процесс успел завершиться
                }
            }
            catch { }

            var tree = new HashSet<int> { rootPid };
            bool added = true;
            while (added)
            {
                added = false;
                foreach (var p in parents)
                    if (tree.Contains(p.Value) && tree.Add(p.Key)) added = true;
            }
            return tree;
        }

        // Возвращает код выхода или -1, если утилиты нет либо она зависла.
        private static int Run(string file, string args, out string output)
        {
            output = "";
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = file,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.Environment["LC_ALL"] = "C"; // вывод pactl зависит от языка системы
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    Task<string> stdout = p.StandardOutput.ReadToEndAsync();
                    Task<string> stderr = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(2000)) { try { p.Kill(); } catch { } return -1; }
                    if (!Task.WaitAll(new Task[] { stdout, stderr }, 1000)) return -1;
                    output = stdout.Result;
                    return p.ExitCode;
                }
            }
            catch { return -1; }
        }
    }
#endif

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    private static class WindowsProcessVolume
    {
        private const int ERender = 0;
        private const int DeviceStateActive = 1;
        private const int ClsCtxAll = 23;

        // Проходит по всем активным устройствам вывода: RetroArch может играть не в устройство по умолчанию.
        public static bool Set(int pid, float volume)
        {
            // wpctl и pactl используют кубическую шкалу, Core Audio линейную.
            // Приводим к кубической, чтобы слайдер звучал одинаково на обеих ОС.
            float gain = volume * volume * volume;
            bool ok = false;

            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDeviceCollection devices = null;
            try
            {
                if (enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out devices) != 0) return false;
                devices.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (devices.Item(i, out IMMDevice device) != 0) continue;
                    try { ok |= SetOnDevice(device, pid, gain); }
                    finally { Release(device); }
                }
            }
            finally { Release(devices); Release(enumerator); }
            return ok;
        }

        private static bool SetOnDevice(IMMDevice device, int pid, float gain)
        {
            Guid iid = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out object managerObj) != 0) return false;

            IAudioSessionEnumerator sessions = null;
            bool ok = false;
            try
            {
                if (((IAudioSessionManager2)managerObj).GetSessionEnumerator(out sessions) != 0) return false;
                sessions.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out object session) != 0) continue;
                    try
                    {
                        if (((IAudioSessionControl2)session).GetProcessId(out uint sessionPid) < 0 || sessionPid != (uint)pid) continue;
                        Guid context = Guid.Empty;
                        ok |= ((ISimpleAudioVolume)session).SetMasterVolume(gain, ref context) == 0;
                    }
                    finally { Release(session); }
                }
            }
            finally { Release(sessions); Release(managerObj); }
            return ok;
        }

        private static void Release(object com)
        {
            if (com != null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com);
        }

        // Порядок методов в интерфейсах повторяет vtable из Windows SDK, менять его нельзя.

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int Item(int index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                                       [MarshalAs(UnmanagedType.IUnknown)] out object result);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            // IAudioSessionControl
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
            [PreserveSig] int GetGroupingParam(out Guid param);
            [PreserveSig] int SetGroupingParam(IntPtr param, IntPtr context);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
            // IAudioSessionControl2
            [PreserveSig] int GetSessionIdentifier(out IntPtr id);
            [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
            [PreserveSig] int GetProcessId(out uint pid);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        }
    }
#endif

    // ─────────────────────────────── Экран ───────────────────────────────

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
