using System.Runtime.InteropServices;
using M2M.Engine.Rpc;

namespace M2M.Engine.Native;

/// <summary>
/// T6 assessed path: "locked or in-use files are reported with the holding
/// process named, not silently skipped."
///
/// The naive approach is to catch the sharing violation and say "file in use",
/// which tells the user nothing actionable. Restart Manager (rstrtmgr.dll) is the
/// documented way to answer *which* process -- it is what Windows Installer uses
/// to produce the "these applications must be closed" list. It works unelevated
/// for processes in the same session; processes in other sessions come back only
/// when elevated, which we surface honestly rather than hiding.
/// </summary>
internal static partial class RestartManager
{
    private const int CCH_RM_SESSION_KEY = 32;
    private const int CCH_RM_MAX_APP_NAME = 255;
    private const int CCH_RM_MAX_SVC_NAME = 63;
    private const int RmRebootReasonNone = 0;

    private enum RM_APP_TYPE
    {
        RmUnknownApp = 0,
        RmMainWindow = 1,
        RmOtherWindow = 2,
        RmService = 3,
        RmExplorer = 4,
        RmConsole = 5,
        RmCritical = 1000
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)] public string strServiceShortName;
        public RM_APP_TYPE ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, EntryPoint = "RmStartSession")]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll", EntryPoint = "RmEndSession")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, EntryPoint = "RmRegisterResources")]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles, string[] rgsFilenames,
        uint nApplications, IntPtr rgApplications,
        uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll", EntryPoint = "RmGetList")]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        out uint lpdwRebootReasons);

    /// <summary>
    /// Returns the processes currently holding <paramref name="path"/>. Empty list
    /// means nothing holds it (or RM is unavailable, which we treat as "unknown"
    /// rather than "unlocked" -- the caller still attempts the open and reports the
    /// real Win32 error if it fails).
    /// </summary>
    public static List<LockHolder> WhoIsUsing(string path)
    {
        var result = new List<LockHolder>();
        string key = Guid.NewGuid().ToString("N")[..CCH_RM_SESSION_KEY];

        int rc = RmStartSession(out uint session, 0, key);
        if (rc != 0) return result;

        try
        {
            rc = RmRegisterResources(session, 1, [path], 0, IntPtr.Zero, 0, null);
            if (rc != 0) return result;

            uint procInfo = 0;
            rc = RmGetList(session, out uint needed, ref procInfo, null, out _);

            if (rc == Win32.ERROR_MORE_DATA && needed > 0)
            {
                var infos = new RM_PROCESS_INFO[needed];
                procInfo = needed;
                rc = RmGetList(session, out _, ref procInfo, infos, out _);
                if (rc != 0) return result;

                for (int i = 0; i < procInfo; i++)
                {
                    var info = infos[i];
                    result.Add(new LockHolder
                    {
                        Pid = info.Process.dwProcessId,
                        Name = string.IsNullOrWhiteSpace(info.strAppName)
                            ? SafeProcessName(info.Process.dwProcessId)
                            : info.strAppName,
                        Kind = info.ApplicationType switch
                        {
                            RM_APP_TYPE.RmService => "service",
                            RM_APP_TYPE.RmExplorer => "explorer",
                            RM_APP_TYPE.RmCritical => "critical",
                            _ => "process"
                        },
                        StartedUtc = ToUtcIso(info.Process.ProcessStartTime),
                        // Never offer to kill Explorer or a critical system process --
                        // "close it for me" on those is a footgun, not a feature.
                        CanTerminate = info.ApplicationType is RM_APP_TYPE.RmMainWindow
                                       or RM_APP_TYPE.RmOtherWindow or RM_APP_TYPE.RmConsole
                    });
                }
            }
        }
        catch (DllNotFoundException) { /* RM absent: fall through with empty list */ }
        catch (EntryPointNotFoundException) { }
        finally
        {
            RmEndSession(session);
        }

        return result;
    }

    private static string SafeProcessName(int pid)
    {
        try { return System.Diagnostics.Process.GetProcessById(pid).ProcessName; }
        catch { return $"PID {pid}"; }
    }

    private static string? ToUtcIso(System.Runtime.InteropServices.ComTypes.FILETIME ft)
    {
        long value = ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
        if (value <= 0) return null;
        try { return DateTime.FromFileTimeUtc(value).ToString("O"); }
        catch { return null; }
    }
}
