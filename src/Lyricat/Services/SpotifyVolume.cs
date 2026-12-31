using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LyricsStatus.Services;

// Spotify's own slider in the Windows volume mixer (default output device). Other sound is not touched.
public static class SpotifyVolume
{
    public static float? Get()
    {
        float? result = null;
        ForEach(v => { if (v.GetMasterVolume(out var level) == 0) result = level; });
        return result;
    }

    public static void Set(float level)
    {
        var context = Guid.Empty;
        ForEach(v => v.SetMasterVolume(Math.Clamp(level, 0, 1), ref context));
    }

    static void ForEach(Action<ISimpleAudioVolume> action)
    {
        try
        {
            var ids = new HashSet<uint>();
            foreach (var process in Process.GetProcessesByName("Spotify"))
                using (process) ids.Add((uint)process.Id);
            if (ids.Count == 0) return;

            var held = new List<object>();
            T Hold<T>(T com) where T : notnull { held.Add(com); return com; }
            try
            {
            var devices = Hold((IMMDeviceEnumerator)new DeviceEnumerator());
            if (devices.GetDefaultAudioEndpoint(0, 1, out var device) != 0) return;
            Hold(device);
            var iid = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iid, 23, IntPtr.Zero, out var manager) != 0) return;
            Hold(manager);
            if (((IAudioSessionManager2)manager).GetSessionEnumerator(out var sessions) != 0) return;
            Hold(sessions);
            sessions.GetCount(out var count);
            for (var i = 0; i < count; i++)
            {
                if (sessions.GetSession(i, out var session) != 0) continue;
                Hold(session);
                if (session is IAudioSessionControl2 info && info.GetProcessId(out var id) >= 0 && ids.Contains(id))
                    action((ISimpleAudioVolume)session);
            }
            }
            finally { foreach (var com in held) Marshal.ReleaseComObject(com); }
        }
        catch (Exception) { /* no audio device or it just changed */ }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr session, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr session, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        // The first nine slots belong to IAudioSessionControl, the next two come before the process id.
        void GetState(); void GetDisplayName(); void SetDisplayName(); void GetIconPath(); void SetIconPath();
        void GetGroupingParam(); void SetGroupingParam(); void Register(); void Unregister();
        void GetSessionIdentifier(); void GetSessionInstanceIdentifier();
        [PreserveSig] int GetProcessId(out uint id);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
    }
}
