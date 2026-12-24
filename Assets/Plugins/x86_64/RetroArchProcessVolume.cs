using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>Controls RetroArch's per-process audio session.</summary>
public static class RetroArchProcessVolume
{
    public static void Apply(int processId, float volume)
    {
        volume = Math.Max(0f, Math.Min(1f, volume));
#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        ApplyLinux(processId, volume);
#elif UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        WindowsSessionVolume.Apply(processId, volume);
#endif
    }

#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
    private static void ApplyLinux(int pid, float volume)
    {
        // pactl works with PulseAudio and PipeWire's PulseAudio compatibility server.
        try
        {
            var start = new ProcessStartInfo("pactl", "list sink-inputs")
            {
                UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true
            };
            using (var p = Process.Start(start))
            {
                if (p == null) return;
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(700);
                string[] blocks = Regex.Split(output, @"(?m)(?=^Sink Input #)");
                foreach (string block in blocks)
                {
                    Match id = Regex.Match(block, @"(?m)^Sink Input #(\d+)");
                    Match owner = Regex.Match(block, @"(?m)^\s*application\.process\.id\s*=\s*""?(\d+)""?");
                    if (!id.Success || !owner.Success || owner.Groups[1].Value != pid.ToString(CultureInfo.InvariantCulture)) continue;
                    string args = "set-sink-input-volume " + id.Groups[1].Value + " " + volume.ToString("P0", CultureInfo.InvariantCulture);
                    using (var set = Process.Start(new ProcessStartInfo("pactl", args) { UseShellExecute = false, CreateNoWindow = true }))
                        set?.WaitForExit(700);
                }
            }
        }
        catch { /* Audio server may not have created the session yet; next Update retries. */ }
    }
#endif

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    private static class WindowsSessionVolume
    {
        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }
        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
            int GetDevice([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }
        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("D666063F-1587-4E43-81F1-B948E807363F"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice { int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out object instance); }
        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            int GetAudioSessionControl(ref Guid guid, int flags, out IntPtr control);
            int GetSimpleAudioVolume(ref Guid guid, int flags, out IntPtr volume);
            int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        }
        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator { int GetCount(out int count); int GetSession(int index, out IAudioSessionControl control); }
        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            int GetState(out int state); int GetDisplayName(out IntPtr name); int SetDisplayName([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string name, ref Guid context);
            int GetIconPath(out IntPtr path); int SetIconPath([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string path, ref Guid context);
            int GetGroupingParam(out Guid grouping); int SetGroupingParam(ref Guid grouping, ref Guid context); int RegisterAudioSessionNotification(IntPtr notification); int UnregisterAudioSessionNotification(IntPtr notification);
        }
        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            int GetState(out int state); int GetDisplayName(out IntPtr name); int SetDisplayName([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string name, ref Guid context);
            int GetIconPath(out IntPtr path); int SetIconPath([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string path, ref Guid context);
            int GetGroupingParam(out Guid grouping); int SetGroupingParam(ref Guid grouping, ref Guid context); int RegisterAudioSessionNotification(IntPtr notification); int UnregisterAudioSessionNotification(IntPtr notification);
            int GetSessionIdentifier(out IntPtr id); int GetSessionInstanceIdentifier(out IntPtr id); int GetProcessId(out uint pid); int IsSystemSoundsSession(); int SetDuckingPreference(bool optOut);
        }
        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume { int SetMasterVolume(float level, ref Guid context); int GetMasterVolume(out float level); int SetMute(bool mute, ref Guid context); int GetMute(out bool mute); }
        internal static void Apply(int pid, float level)
        {
            IMMDeviceEnumerator e = null; IMMDevice d = null; IAudioSessionEnumerator sessions = null; IAudioSessionManager2 manager = null;
            try
            {
                e = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                e.GetDefaultAudioEndpoint(0, 0, out d);
                Guid iid = typeof(IAudioSessionManager2).GUID; object managerObject;
                d.Activate(ref iid, 23, IntPtr.Zero, out managerObject);
                manager = (IAudioSessionManager2)managerObject;
                manager.GetSessionEnumerator(out sessions);
                int count; sessions.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl c; sessions.GetSession(i, out c);
                    var c2 = (IAudioSessionControl2)c; uint owner; c2.GetProcessId(out owner);
                    if (owner == (uint)pid) { var v = (ISimpleAudioVolume)c; Guid context = Guid.Empty; v.SetMasterVolume(level, ref context); }
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(c);
                }
            }
            catch { }
            finally
            {
                if (sessions != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(sessions);
                if (manager != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(manager);
                if (d != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(d);
                if (e != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(e);
            }
        }
    }
#endif
}
