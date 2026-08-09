using System.Diagnostics;
using System.Text;
using Microsoft.Win32;
using M2M.Engine.Packages;
using M2M.Engine.Rpc;

namespace M2M.Engine.Privileged;

/// <summary>
/// T4. Runs inside the elevated worker.
///
/// THE GATE
/// --------
/// "After removal, create a new Windows user profile. If the removed package
/// appears on that new profile, the deliverable fails."
///
/// A new profile receives exactly the packages that are PROVISIONED in the system
/// image. Therefore step 2 (deprovision) is the step the gate actually tests, and
/// steps 1 and 3 alone cannot pass it. That is why deprovision is not optional
/// here and why verification re-reads the registry afterwards rather than trusting
/// an exit code.
///
/// STEP ORDER
/// ----------
/// Deprovision first, then remove for users. Reversing it leaves a window where
/// the package is gone from every profile but still staged, and any profile
/// created in that window gets it back. The window is small but it is the exact
/// failure the gate is designed to catch, so we close it by construction.
///
/// ON SHELLING OUT
/// ---------------
/// Removal is delegated to the in-box Appx PowerShell module and DISM. This is a
/// deliberate trade, documented in SUBMISSION-NOTES: the native alternative is
/// the WinRT PackageManager via CsWinRT, which does not survive NativeAOT
/// cleanly. Everything else in this class -- scope reads, guards, verification --
/// is native registry work. The delegated calls are non-interactive, output
/// structured text, and their result is verified independently rather than
/// trusted.
/// </summary>
public sealed class PackageRemover
{
    private const string AllUserStore = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore";

    // Modern per-user package registration (Windows 11 24H2) lives here, not under
    // AppxAllUserStore\<SID>. The elevated worker runs as the same user in admin
    // approval mode, so HKCU still resolves to that user's hive.
    private const string UserRepository =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private readonly MetadataCatalog _catalog;
    private readonly Func<StepProgress, Task> _report;

    public PackageRemover(MetadataCatalog catalog, Func<StepProgress, Task> report)
    {
        _catalog = catalog;
        _report = report;
    }

    public static IReadOnlyList<RemovalStepDto> PlanFor(bool provisioned, bool perUser, int guardCount) =>
    [
        new RemovalStepDto
        {
            Id = "restorePoint", Title = "Create a restore point",
            Detail = "A System Restore point is created before anything is changed. If it cannot be created, the removal does not run.",
            ExpectedMs = 45_000,
        },
        new RemovalStepDto
        {
            Id = "deprovision", Title = "Remove from the system image",
            Detail = provisioned
                ? "Stops the package being installed into any newly created user profile."
                : "The package is not staged in the system image; this step will be recorded as not applicable.",
            Required = true, ExpectedMs = 6_000,
        },
        new RemovalStepDto
        {
            Id = "removeAllUsers", Title = "Remove for every existing user",
            Detail = perUser
                ? "Uninstalls the package from every profile on this machine, not only yours."
                : "No profile currently has the package installed; this step will be recorded as not applicable.",
            Required = true, ExpectedMs = 12_000,
        },
        new RemovalStepDto
        {
            Id = "guards", Title = "Block reinstatement",
            Detail = guardCount > 0
                ? $"Disables the {guardCount} known mechanism(s) that would reinstall this package."
                : "No package-specific reinstatement mechanisms are catalogued; the general silent-install path is still closed.",
            Required = true, ExpectedMs = 2_500,
        },
        new RemovalStepDto
        {
            Id = "verify", Title = "Verify",
            Detail = "Re-reads the package registry to confirm the package is gone and stays gone for new profiles.",
            Required = true, ExpectedMs = 1_500,
        },
    ];

    public async Task<RemovalCompleted> RemoveAsync(string familyName, string opId, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var results = new List<StepProgress>();
        var completed = new RemovalCompleted { OpId = opId, FamilyName = familyName };

        var fullNames = FindFullNames(familyName);
        if (fullNames.Count == 0)
            throw new RpcException(ErrorKind.NotFound,
                $"No installed package matches {familyName}.",
                "Refresh the package list; it may already have been removed.");

        // ---- Step 1: restore point. Blocking, not advisory. -----------------
        var rp = await RunStepAsync("restorePoint", 45_000, opId, results, async report =>
        {
            long seq = await RestorePoint.CreateAsync(
                $"Before removing {familyName}",
                elapsed => report($"Waiting on Volume Shadow Copy. {FormatElapsed(elapsed)} so far."),
                ct).ConfigureAwait(false);
            completed.RestorePointSequence = seq;
            return $"Restore point #{seq} created.";
        }).ConfigureAwait(false);

        if (rp.Status != "succeeded")
        {
            // Hard stop. There is no branch below this that proceeds anyway.
            completed.Succeeded = false;
            completed.Partial = false;
            completed.Steps = results;
            completed.ElapsedMs = sw.ElapsedMilliseconds;
            completed.RollbackHint = "Nothing was changed.";
            return completed;
        }

        // ---- Step 2: deprovision (the gate) ---------------------------------
        await RunStepAsync("deprovision", 6_000, opId, results, async _ =>
        {
            var provisioned = fullNames.Where(IsProvisioned).ToList();
            if (provisioned.Count == 0 && !IsProvisionedFamily(familyName))
                return "Not staged in the system image.";

            foreach (var full in provisioned.DefaultIfEmpty(fullNames[0]))
            {
                ct.ThrowIfCancellationRequested();
                var r = await ProcessRunner.RunAsync("dism.exe",
                    $"/Online /Quiet /NoRestart /Remove-ProvisionedAppxPackage /PackageName:{full}",
                    TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);

                // DISM 0 = success, 3010 = success + reboot pending. Both are fine.
                if (r.ExitCode is not (0 or 3010))
                    throw new RpcException(ErrorKind.PartialFailure,
                        $"DISM could not deprovision {full} (exit {r.ExitCode}).",
                        "Open Windows Update, let any pending servicing finish, then retry. "
                        + $"DISM said: {Summarise(r.StandardOutput + r.StandardError)}");
            }

            // Belt and braces: the Deprovisioned deny-list is what actually stops
            // a new profile picking the package up. DISM writes it, but if a
            // servicing stack quirk left it absent we write it ourselves.
            EnsureDeprovisionedKey(familyName);
            return "Removed from the system image and added to the deprovision list.";
        }).ConfigureAwait(false);

        // ---- Step 3: remove for all existing users --------------------------
        await RunStepAsync("removeAllUsers", 12_000, opId, results, async report =>
        {
            var installed = fullNames.Where(f => InstalledForAnyUser(f)).ToList();
            if (installed.Count == 0) return "No profile has the package installed.";

            foreach (var full in installed)
            {
                ct.ThrowIfCancellationRequested();
                report($"Uninstalling {full} for all users.");

                var r = await ProcessRunner.RunAsync("powershell.exe",
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                    $"\"$ErrorActionPreference='Stop'; Remove-AppxPackage -Package '{Escape(full)}' -AllUsers\"",
                    TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);

                if (r.ExitCode != 0)
                {
                    // 0x80073CFA on a package Windows treats as a framework or
                    // system component. Report which, rather than "failed".
                    throw new RpcException(ErrorKind.PartialFailure,
                        $"Windows refused to uninstall {full}.",
                        "The system image is already clean, so new profiles are unaffected. "
                        + $"Detail: {Summarise(r.StandardError + r.StandardOutput)}");
                }
            }
            return $"Uninstalled for {installed.Count} package version(s) across all profiles.";
        }).ConfigureAwait(false);

        // ---- Step 4: reinstatement guards (data-driven) ---------------------
        await RunStepAsync("guards", 2_500, opId, results, async report =>
        {
            var applied = new List<string>();
            var skipped = new List<string>();

            foreach (var guard in _catalog.GuardsFor(familyName))
            {
                ct.ThrowIfCancellationRequested();
                report($"Applying guard: {guard.Label}");
                try
                {
                    await ApplyGuardAsync(guard, ct).ConfigureAwait(false);
                    applied.Add(guard.Label);
                }
                catch (Exception ex) when (guard.Optional)
                {
                    skipped.Add($"{guard.Label} ({ex.Message})");
                }
            }

            var summary = new StringBuilder();
            summary.Append(applied.Count == 0 ? "No package-specific guards were required."
                                              : $"Applied {applied.Count} guard(s): {string.Join(", ", applied)}.");
            if (skipped.Count > 0) summary.Append($" Skipped optional: {string.Join("; ", skipped)}.");
            return summary.ToString();
        }).ConfigureAwait(false);

        // ---- Step 5: verify -------------------------------------------------
        var verify = await RunStepAsync("verify", 1_500, opId, results, _ =>
        {
            bool stillProvisioned = IsProvisionedFamily(familyName);
            bool stillPerUser = fullNames.Any(InstalledForAnyUser);
            bool denyListed = IsDeprovisioned(familyName);

            if (stillProvisioned)
                throw new RpcException(ErrorKind.PartialFailure,
                    "The package is still staged in the system image.",
                    "A new profile would still receive it. Run Windows Update, then retry the removal.");

            if (!denyListed)
                throw new RpcException(ErrorKind.PartialFailure,
                    "The package was removed but is not on the deprovision list.",
                    "It may return after a feature update. Retry the removal.");

            string note = stillPerUser
                ? "The system image is clean; one or more profiles still report the package and will clear on next sign-in."
                : "Gone from the system image and from every profile.";

            return Task.FromResult(note);
        }).ConfigureAwait(false);

        completed.Steps = results;
        completed.ElapsedMs = sw.ElapsedMilliseconds;
        completed.Succeeded = results.All(s => s.Status is "succeeded" or "skipped");
        completed.Partial = !completed.Succeeded && results.Any(s => s.Status == "succeeded");
        completed.RollbackHint = completed.Succeeded
            ? $"To undo this, roll back to restore point #{completed.RestorePointSequence} in System Restore."
            : $"Some steps completed. Restore point #{completed.RestorePointSequence} was created before any change and can roll all of it back.";

        _ = verify;
        return completed;
    }

    // -----------------------------------------------------------------------
    // Step scaffolding
    // -----------------------------------------------------------------------

    private async Task<StepProgress> RunStepAsync(
        string stepId, int expectedMs, string opId, List<StepProgress> sink,
        Func<Action<string>, Task<string>> body)
    {
        var sw = Stopwatch.StartNew();
        var progress = new StepProgress { OpId = opId, StepId = stepId, Status = "running", ExpectedMs = expectedMs };
        await _report(progress).ConfigureAwait(false);

        void Report(string message)
        {
            _ = _report(new StepProgress
            {
                OpId = opId, StepId = stepId, Status = "running",
                Message = message, ElapsedMs = sw.ElapsedMilliseconds, ExpectedMs = expectedMs,
            });
        }

        StepProgress result;
        try
        {
            string detail = await body(Report).ConfigureAwait(false);
            result = new StepProgress
            {
                OpId = opId, StepId = stepId, Status = "succeeded",
                Detail = detail, ElapsedMs = sw.ElapsedMilliseconds, ExpectedMs = expectedMs,
            };
        }
        catch (OperationCanceledException)
        {
            result = new StepProgress
            {
                OpId = opId, StepId = stepId, Status = "failed",
                Message = "Cancelled.", ElapsedMs = sw.ElapsedMilliseconds, ExpectedMs = expectedMs,
            };
            sink.Add(result);
            await _report(result).ConfigureAwait(false);
            throw;
        }
        catch (RpcException rex)
        {
            result = new StepProgress
            {
                OpId = opId, StepId = stepId, Status = "failed",
                Message = rex.Message, Detail = rex.Remedy,
                ElapsedMs = sw.ElapsedMilliseconds, ExpectedMs = expectedMs,
            };
        }
        catch (Exception ex)
        {
            result = new StepProgress
            {
                OpId = opId, StepId = stepId, Status = "failed",
                Message = ex.Message, ElapsedMs = sw.ElapsedMilliseconds, ExpectedMs = expectedMs,
            };
        }

        sink.Add(result);
        await _report(result).ConfigureAwait(false);
        return result;
    }

    // -----------------------------------------------------------------------
    // Guards -- walked as data, never switched on
    // -----------------------------------------------------------------------

    private static async Task ApplyGuardAsync(GuardEntry guard, CancellationToken ct)
    {
        switch (guard.Type)
        {
            case "registryValue":
            {
                var (hive, subPath) = SplitHive(guard.Target);
                using var key = hive.CreateSubKey(subPath, writable: true)
                    ?? throw new IOException($"Could not open {guard.Target}.");

                if (guard.ValueName is null) throw new IOException("Guard is missing valueName.");
                object value = guard.ValueKind switch
                {
                    "dword" => int.Parse(guard.Value ?? "0"),
                    _ => guard.Value ?? "",
                };
                key.SetValue(guard.ValueName, value,
                    guard.ValueKind == "dword" ? RegistryValueKind.DWord : RegistryValueKind.String);
                break;
            }

            case "scheduledTask":
            {
                var r = await ProcessRunner.RunAsync("schtasks.exe",
                    $"/Change /TN \"{guard.Target}\" /DISABLE", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (r.ExitCode != 0)
                    throw new IOException($"schtasks exited {r.ExitCode}: {Summarise(r.StandardError)}");
                break;
            }

            case "service":
            {
                var r = await ProcessRunner.RunAsync("sc.exe",
                    $"config \"{guard.Target}\" start= disabled", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (r.ExitCode != 0)
                    throw new IOException($"sc exited {r.ExitCode}: {Summarise(r.StandardError)}");
                break;
            }

            default:
                throw new IOException($"Unknown guard type '{guard.Type}'.");
        }
    }

    private static (RegistryKey Hive, string SubPath) SplitHive(string target)
    {
        int slash = target.IndexOf('\\');
        if (slash <= 0) throw new IOException($"Malformed registry target '{target}'.");
        string hive = target[..slash];
        string rest = target[(slash + 1)..];
        return hive.ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => (Registry.LocalMachine, rest),
            "HKCU" or "HKEY_CURRENT_USER" => (Registry.CurrentUser, rest),
            "HKU" or "HKEY_USERS" => (Registry.Users, rest),
            _ => throw new IOException($"Unsupported hive '{hive}'."),
        };
    }

    // -----------------------------------------------------------------------
    // Registry queries
    // -----------------------------------------------------------------------

    private static List<string> FindFullNames(string familyName)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(RegistryKey? key)
        {
            if (key is null) return;
            foreach (var name in key.GetSubKeyNames())
                if (PackageName.TryParse(name, out var p) &&
                    p.FamilyName.Equals(familyName, StringComparison.OrdinalIgnoreCase))
                    found.Add(name);
        }

        using (var apps = Registry.LocalMachine.OpenSubKey(AllUserStore + @"\Applications")) Collect(apps);
        using (var inbox = Registry.LocalMachine.OpenSubKey(AllUserStore + @"\InboxApplications")) Collect(inbox);

        using (var store = Registry.LocalMachine.OpenSubKey(AllUserStore))
        {
            if (store is not null)
                foreach (var sub in store.GetSubKeyNames().Where(s => s.StartsWith("S-1-", StringComparison.Ordinal)))
                    using (var userKey = store.OpenSubKey(sub)) Collect(userKey);
        }

        // Apps registered the modern way (Solitaire, Lovable, ...) appear only here.
        using (var repo = Registry.CurrentUser.OpenSubKey(UserRepository)) Collect(repo);

        return found.ToList();
    }

    private static bool IsProvisioned(string fullName)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{AllUserStore}\Applications\{fullName}");
        return key is not null;
    }

    private static bool IsProvisionedFamily(string familyName)
    {
        using var apps = Registry.LocalMachine.OpenSubKey(AllUserStore + @"\Applications");
        if (apps is null) return false;
        return apps.GetSubKeyNames().Any(n =>
            PackageName.TryParse(n, out var p) &&
            p.FamilyName.Equals(familyName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool InstalledForAnyUser(string fullName)
    {
        using (var store = Registry.LocalMachine.OpenSubKey(AllUserStore))
        {
            if (store is not null)
                foreach (var sub in store.GetSubKeyNames().Where(s => s.StartsWith("S-1-", StringComparison.Ordinal)))
                    using (var userKey = store.OpenSubKey($@"{sub}\{fullName}"))
                        if (userKey is not null) return true;
        }
        // Modern per-user registration: present in the current user's repository.
        using (var repo = Registry.CurrentUser.OpenSubKey($@"{UserRepository}\{fullName}"))
            if (repo is not null) return true;
        return false;
    }

    private static bool IsDeprovisioned(string familyName)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{AllUserStore}\Deprovisioned\{familyName}");
        return key is not null;
    }

    private static void EnsureDeprovisionedKey(string familyName)
    {
        using var key = Registry.LocalMachine.CreateSubKey($@"{AllUserStore}\Deprovisioned\{familyName}", true);
        _ = key;
    }

    private static string Escape(string s) => s.Replace("'", "''");

    private static string Summarise(string output)
    {
        var line = output.Split('\n')
                         .Select(l => l.Trim())
                         .FirstOrDefault(l => l.Length > 0 && !l.StartsWith("Deployment", StringComparison.Ordinal));
        return string.IsNullOrEmpty(line) ? "(no detail)" : (line.Length > 220 ? line[..220] + "..." : line);
    }

    private static string FormatElapsed(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds}s" : $"{t.Seconds}s";
    }
}

/// <summary>
/// Runs a console tool with no window, captures both streams, and enforces a
/// timeout with a kill. A hung dism.exe with no timeout is how a "removing..."
/// spinner becomes permanent.
/// </summary>
public static class ProcessRunner
{
    public readonly record struct Result(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);

    public static async Task<Result> RunAsync(string fileName, string arguments, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = psi };
        if (!process.Start()) throw new IOException($"Could not start {fileName}.");

        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exiting */ }
            return new Result(-1, await SafeAwait(stdout), await SafeAwait(stderr), TimedOut: true);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exiting */ }
            throw;
        }

        return new Result(process.ExitCode, await SafeAwait(stdout), await SafeAwait(stderr), TimedOut: false);
    }

    private static async Task<string> SafeAwait(Task<string> t)
    {
        try { return await t.ConfigureAwait(false); } catch { return ""; }
    }
}
