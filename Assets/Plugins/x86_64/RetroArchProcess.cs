#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// RetroArch, запущенный без видимого окна и без перехвата фокуса.
/// ProcessStartInfo.WindowStyle при UseShellExecute=false не действует, поэтому используется CreateProcessW.
/// </summary>
public sealed class RetroArchProcess : IDisposable
{
    private IntPtr _process;
    private IntPtr _job;
    private IntPtr _window;
    private Task _hideTask;
    private readonly IntPtr _unityWindow, _unityFocus;

    public int Id { get; private set; }

    /// <summary>Код завершения или null, пока процесс работает.</summary>
    public uint? ExitCode
    {
        get
        {
            if (_process == IntPtr.Zero) return 0;
            if (WaitForSingleObject(_process, 0) != 0) return null;
            GetExitCodeProcess(_process, out uint code);
            return code;
        }
    }

    public RetroArchProcess(string exe, string arguments, string workingDirectory)
    {
        IntPtr foreground = GetForegroundWindow();
        GetWindowThreadProcessId(foreground, out uint foregroundPid);
        if (foregroundPid == GetCurrentProcessId())
        {
            _unityWindow = foreground;
            _unityFocus = GetFocus(); // в редакторе — Game View внутри главного окна
        }

        // RetroArch сам вызывает SetForegroundWindow при создании окна; запрещаем это, пока он работает.
        LockSetForegroundWindow(LSFW_LOCK);

        var startup = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            dwFlags = STARTF_USESHOWWINDOW,
            wShowWindow = SW_HIDE
        };
        var commandLine = new StringBuilder($"\"{exe}\" {arguments}");
        if (!CreateProcessW(exe, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CREATE_NO_WINDOW | CREATE_SUSPENDED, IntPtr.Zero, workingDirectory, ref startup, out var info))
        {
            int error = Marshal.GetLastWin32Error();
            LockSetForegroundWindow(LSFW_UNLOCK);
            throw new Win32Exception(error);
        }

        _process = info.hProcess;
        Id = (int)info.dwProcessId;

        // Job с KILL_ON_JOB_CLOSE: невидимый процесс не переживёт аварийное завершение Unity.
        _job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limits.Basic.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        AssignProcessToJobObject(_job, _process);

        ResumeThread(info.hThread);
        CloseHandle(info.hThread);
    }

    /// <summary>
    /// Вызывать каждый кадр во время запуска. true — окно за экраном, его можно захватывать.
    /// </summary>
    public bool PrepareWindow()
    {
        if (_window == IntPtr.Zero)
        {
            _window = FindMainWindow();
            if (_window == IntPtr.Zero) return false;

            // Эти вызовы ждут поток окна RetroArch (сотни мс при загрузке ядра) — не в главном потоке Unity.
            IntPtr window = _window;
            _hideTask = Task.Run(() =>
            {
                // RetroArch сам показывает окно в конце инициализации; скрывать раньше бесполезно.
                for (int i = 0; i < 500 && IsWindow(window) && !IsWindowVisible(window); i++) Thread.Sleep(10);
                // Проводник убирает кнопку с панели задач асинхронно. Если сменить стиль раньше,
                // он пропустит скрытие, и мёртвая кнопка останется даже после закрытия RetroArch.
                ShowWindow(window, SW_HIDE);
                Thread.Sleep(200);
                long style = GetWindowLongPtrW(window, GWL_EXSTYLE).ToInt64();
                style = (style | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW;
                SetWindowLongPtrW(window, GWL_EXSTYLE, new IntPtr(style));
                SetWindowPos(window, IntPtr.Zero, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                ShowWindow(window, SW_SHOWNA); // скрытое окно не композитится, захватывать нужно «видимое» за экраном
            });
        }
        return _hideTask.IsCompleted && IsWindowVisible(_window);
    }

    /// <summary>Вызывать каждый кадр: не даёт RetroArch забрать фокус Unity или остаться свёрнутым.</summary>
    public void KeepInBackground()
    {
        // Свёрнутое окно (Win+D) не рисуется — экран консоли стал бы чёрным.
        if (_window != IntPtr.Zero && _hideTask.IsCompleted && IsIconic(_window))
            ShowWindowAsync(_window, SW_SHOWNOACTIVATE);

        if (_unityWindow == IntPtr.Zero) return;
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        if (pid == (uint)Id) SetForegroundWindow(_unityWindow);

        // Через несколько секунд после показа окна RetroArch Windows переводит фокус редактора с Game View
        // на главное окно, и Unity перестаёт получать клавиши. В сборке это одно и то же окно.
        if (_unityFocus != IntPtr.Zero && _unityFocus != _unityWindow && GetFocus() == _unityWindow)
            SetFocus(_unityFocus);
    }

    public void Dispose()
    {
        if (_process == IntPtr.Zero) return;
        if (WaitForSingleObject(_process, 0) != 0)
        {
            TerminateProcess(_process, 0);
            WaitForSingleObject(_process, 1500);
        }
        CloseHandle(_process);
        if (_job != IntPtr.Zero) CloseHandle(_job);
        _process = _job = _window = IntPtr.Zero;
        LockSetForegroundWindow(LSFW_UNLOCK);
    }

    private IntPtr FindMainWindow()
    {
        // Окно принадлежит именно нашему процессу; скрытое тоже подходит — его надо найти до показа.
        IntPtr window = IntPtr.Zero;
        while ((window = FindWindowExW(IntPtr.Zero, window, "RetroArch", null)) != IntPtr.Zero)
        {
            GetWindowThreadProcessId(window, out uint pid);
            if (pid == (uint)Id) return window;
        }
        return IntPtr.Zero;
    }

    private const uint LSFW_LOCK = 1, LSFW_UNLOCK = 2;
    private const int STARTF_USESHOWWINDOW = 0x1;
    private const short SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4, SW_SHOWNA = 8;
    private const uint CREATE_SUSPENDED = 0x4, CREATE_NO_WINDOW = 0x08000000;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; // IO_COUNTERS
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string currentDirectory, ref STARTUPINFO startup, out PROCESS_INFORMATION info);
    [DllImport("kernel32.dll")] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("user32.dll")] private static extern bool LockSetForegroundWindow(uint code);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string title);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr window, int index, IntPtr value);
}
#endif
