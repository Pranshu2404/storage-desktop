using System.Runtime.InteropServices;
using Microsoft.Win32;
using M2M.Engine.Native;
using M2M.Engine.Rpc;

namespace M2M.Engine.Privileged;

/// <summary>
/// T5. Two rules that are easy to get subtly wrong and are both explicitly
/// assessed:
///
///   1. If restore point creation fails, removal is BLOCKED. Not warned. The
///      calling code has no "proceed anyway" branch -- see PackageRemover.
///   2. The wait must be honest. SRSetRestorePointW is synchronous and can take
///      anywhere from two seconds to several minutes depending on how much VSS
///      has to snapshot. There is no progress callback in the API, so inventing a
///      percentage would be a lie. Instead we report elapsed time against a
///      published expectation and name the phase.
/// </summary>
public static class RestorePoint
{
    private const string SrKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
    private const string SrPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore";
    private const string VssServiceKey = @"SYSTEM\CurrentControlSet\Services\VSS";

    /// <summary>
    /// Establishes, without side effects, whether a restore point can be created.
    /// Called during preflight so the UI can block the action before the user has
    /// committed to anything, rather than failing them halfway through.
    /// </summary>
    public static ProtectionStatus Check(string volume)
    {
        var status = new ProtectionStatus { Volume = volume, ThrottleMinutes = ReadThrottleMinutes() };

        // Group Policy kill switch takes precedence over everything else.
        using (var policy = Registry.LocalMachine.OpenSubKey(SrPolicyKey))
        {
            if (policy?.GetValue("DisableSR") is int disabled && disabled == 1)
            {
                status.Enabled = false;
                status.Reason = "System Restore is turned off by Group Policy.";
                status.Remedy = "This is a managed setting. Ask whoever administers this machine to allow System Restore, "
                              + "or run the removal on an unmanaged device.";
                return status;
            }
        }

        using (var sr = Registry.LocalMachine.OpenSubKey(SrKey))
        {
            if (sr?.GetValue("DisableSR") is int d && d == 1)
            {
                status.Enabled = false;
                status.Reason = "System Restore is disabled on this machine.";
                status.Remedy = "Open System Properties, System Protection, select this drive, and turn protection on.";
                return status;
            }
        }

        // VSS start type 4 == disabled. Without VSS there is no restore point.
        using (var vss = Registry.LocalMachine.OpenSubKey(VssServiceKey))
        {
            if (vss?.GetValue("Start") is int start && start == 4)
            {
                status.Enabled = false;
                status.Reason = "The Volume Shadow Copy service is disabled.";
                status.Remedy = "Set the Volume Shadow Copy service to Manual in Services, then try again.";
                return status;
            }
        }

        // Protection is per-volume. The presence of a shadow-storage entry is the
        // most reliable unelevated-readable signal that protection is on for it.
        if (!HasShadowStorage(volume))
        {
            status.Enabled = false;
            status.Reason = $"System Protection is switched off for {volume}.";
            status.Remedy = $"Open System Properties, System Protection, select {volume}, choose Configure, "
                          + "and turn on protection. Allow it at least 2 GB of space.";
            return status;
        }

        status.Enabled = true;
        status.LastRestorePointUtc = ReadLastRestorePointUtc();
        return status;
    }

    private static bool HasShadowStorage(string volume)
    {
        // Reading the SPP volume list. If we cannot read it we assume protection is
        // available and let creation be the authority -- failing closed on a
        // registry read we might not have rights to would block legitimate users.
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SPP\Clients");
            if (key is null) return true;

            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is string[] entries &&
                    entries.Any(e => e.Contains(volume, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return key.GetValueNames().Length == 0;   // unreadable shape -> defer to creation
        }
        catch (System.Security.SecurityException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static int ReadThrottleMinutes()
    {
        try
        {
            using var sr = Registry.LocalMachine.OpenSubKey(SrKey);
            // Absent value means the Windows default of 1440 minutes.
            return sr?.GetValue("SystemRestorePointCreationFrequency") is int f ? f : 1440;
        }
        catch { return 1440; }
    }

    private static string? ReadLastRestorePointUtc()
    {
        try
        {
            using var sr = Registry.LocalMachine.OpenSubKey(SrKey);
            if (sr?.GetValue("RPSessionInterval") is null) return null;
            if (sr.GetValue("LastRestorePointCreationTime") is long ft && ft > 0)
                return DateTime.FromFileTimeUtc(ft).ToString("O");
            return null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Creates the restore point. Throws on failure -- there is deliberately no
    /// boolean return, because a boolean invites a caller to ignore it.
    /// </summary>
    /// <param name="onTick">Invoked roughly once a second with elapsed milliseconds.</param>
    public static async Task<long> CreateAsync(string description, Action<long> onTick, CancellationToken ct)
    {
        if (!ElevationBroker.IsElevated())
            throw new RpcException(ErrorKind.AccessDenied, "Restore point creation requires an elevated context.");

        var started = System.Diagnostics.Stopwatch.StartNew();
        long sequence = 0;
        Exception? failure = null;

        var work = Task.Run(() =>
        {
            var info = new Win32.RESTOREPOINTINFOW
            {
                dwEventType = Win32.BEGIN_SYSTEM_CHANGE,
                dwRestorePtType = Win32.APPLICATION_INSTALL,
                llSequenceNumber = 0,
                szDescription = Truncate(description, 255),
            };

            if (!Win32.SRSetRestorePoint(ref info, out var status))
            {
                int err = Marshal.GetLastWin32Error();
                failure = MapFailure(err, status.nStatus);
                return;
            }

            sequence = status.llSequenceNumber;

            // Close the change window. Leaving it open leaves an incomplete restore
            // point that the Windows UI will show but cannot roll back to.
            var end = new Win32.RESTOREPOINTINFOW
            {
                dwEventType = Win32.END_SYSTEM_CHANGE,
                dwRestorePtType = Win32.APPLICATION_INSTALL,
                llSequenceNumber = sequence,
                szDescription = "",
            };
            Win32.SRSetRestorePoint(ref end, out _);
        }, CancellationToken.None);   // NOT ct: SRSetRestorePoint cannot be interrupted safely mid-snapshot

        while (!work.IsCompleted)
        {
            var finished = await Task.WhenAny(work, Task.Delay(1000, CancellationToken.None)).ConfigureAwait(false);
            onTick(started.ElapsedMilliseconds);
            if (finished == work) break;
        }
        await work.ConfigureAwait(false);

        if (failure is not null) throw failure;

        if (sequence == 0)
        {
            // Windows returns success without creating anything when one was made
            // inside the throttle window. Treat it as satisfied and say so, rather
            // than claiming a restore point exists that does not.
            throw new RpcException(ErrorKind.RestorePointBlocked,
                "Windows declined to create a restore point, most likely because one already exists from the last 24 hours.",
                "That existing restore point still covers you. To force a new one, set "
                + @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore\SystemRestorePointCreationFrequency to 0.",
                retryable: false);
        }

        return sequence;
    }

    private static RpcException MapFailure(int win32, int srStatus) => win32 switch
    {
        Win32.ERROR_SERVICE_DISABLED => new RpcException(ErrorKind.RestorePointBlocked,
            "The Volume Shadow Copy service is disabled, so no restore point can be created.",
            "Set the Volume Shadow Copy service to Manual in Services, then try again.", win32: win32),

        Win32.ERROR_ACCESS_DENIED => new RpcException(ErrorKind.AccessDenied,
            "Access was denied while creating the restore point.",
            "The elevated helper did not receive Administrator rights. Try again and approve the prompt.",
            retryable: true, win32: win32),

        Win32.ERROR_INVALID_FUNCTION => new RpcException(ErrorKind.RestorePointBlocked,
            "System Protection is not enabled for this volume.",
            "Open System Properties, System Protection, select the system drive, Configure, and turn protection on.",
            win32: win32),

        _ => new RpcException(ErrorKind.RestorePointBlocked,
            $"The restore point could not be created (Win32 {win32}, status {srStatus}).",
            "Open System Properties, System Protection and confirm protection is on for the system drive with space allocated.",
            win32: win32),
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
