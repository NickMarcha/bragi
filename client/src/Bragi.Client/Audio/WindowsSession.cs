using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bragi.Client.Audio;

/// <summary>Where this process's login session is shown right now (LinkWatch.SessionIs).</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsSession
{
    private const int SM_REMOTESESSION = 0x1000;
    private const int WTSConnectState = 8;
    private const int WTSDisconnected = 4;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    /// <summary>Null when Windows won't say.</summary>
    public static SessionPlace? Current()
    {
        try
        {
            if (ProcessIdToSessionId((uint)Environment.ProcessId, out var id)
                && WTSQuerySessionInformationW(IntPtr.Zero, id, WTSConnectState, out var buffer, out _))
            {
                var state = Marshal.ReadInt32(buffer);
                WTSFreeMemory(buffer);
                if (state == WTSDisconnected)
                {
                    return SessionPlace.Disconnected;
                }
            }
            return GetSystemMetrics(SM_REMOTESESSION) != 0 ? SessionPlace.Remote : SessionPlace.Console;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
