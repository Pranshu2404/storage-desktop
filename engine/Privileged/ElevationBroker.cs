using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using M2M.Engine.Native;
using M2M.Engine.Rpc;

namespace M2M.Engine.Privileged;

/// <summary>
/// Spawns a short-lived elevated copy of this same binary for exactly one
/// operation, relays its progress, and reaps it.
///
/// WHY THE ENGINE BROKERS THIS AND NOT FLUTTER
/// -------------------------------------------
/// Section 2.3 says a second engine instance is spawned elevated through UAC per
/// privileged operation. Section 2.1 says the Flutter process performs no
/// privileged operation and no Windows API call. Triggering UAC requires
/// ShellExecuteEx with the "runas" verb -- a Windows API call. Those two clauses
/// can only both hold if the *unelevated engine* is the one that calls it.
///
/// So: Flutter owns the broker engine's lifetime (Section 2.1), the broker owns
/// the elevated worker's lifetime, and Flutter never touches Win32. The UI still
/// initiates every elevation; it simply asks the broker to do it.
///
/// WHY A NAMED PIPE AND NOT STDIO
/// ------------------------------
/// ShellExecuteEx cannot redirect standard handles. There is no supported way to
/// hand stdin/stdout to a process launched through the UAC consent path. A named
/// pipe is the documented alternative and stays inside Section 2.2 -- it is a
/// local kernel object, not a listening socket.
/// </summary>
public sealed class ElevationBroker
{
    private readonly string _enginePath;

    public ElevationBroker(string enginePath) => _enginePath = enginePath;

    public static bool IsElevated()
    {
        if (!Win32.OpenProcessToken(Win32.GetCurrentProcess(), Win32.TOKEN_QUERY, out IntPtr token))
            return false;
        try
        {
            return Win32.GetTokenInformation(token, Win32.TokenElevation, out int elevated, sizeof(int), out _)
                   && elevated != 0;
        }
        finally { Win32.CloseHandle(token); }
    }

    /// <summary>
    /// Runs <paramref name="job"/> in an elevated worker. <paramref name="onNotify"/>
    /// receives every progress notification the worker emits, verbatim, so the
    /// broker can forward it to the UI without knowing what the job is.
    /// </summary>
    public async Task<JsonNode?> RunAsync(
        string jobName,
        JsonNode job,
        Func<string, JsonNode?, Task> onNotify,
        CancellationToken ct)
    {
        string pipeName = "m2m-elev-" + Guid.NewGuid().ToString("N");
        string nonce = Guid.NewGuid().ToString("N");

        // SECURITY / CROSS-ELEVATION.
        // PipeOptions.CurrentUserOnly cannot be used here: it validates the pipe's
        // OWNER against the connecting process's owner, and an elevated process is
        // owned by the Administrators group, not by the user -- so the elevated
        // worker would connect and then reject its own connection, hanging the
        // broker. Instead we set an explicit DACL that grants the user's SID (which
        // BOTH the normal and the elevated token carry) plus SYSTEM, and nobody
        // else. The random pipe name and the nonce handshake below close the
        // same-user squatting window.
        var pipeSecurity = new PipeSecurity();
        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
        {
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        await using var server = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity);

        var (process, exitCode) = LaunchElevated(pipeName, nonce);

        // 20s is generous for a UAC prompt the user is actually looking at; past
        // that the worker is not coming and we must not hang the UI forever.
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(20));

        try
        {
            await server.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            KillQuietly(process);
            throw new RpcException(ErrorKind.ElevationFailed,
                "The elevated helper did not connect.",
                "Try again. If it keeps failing, check that the engine binary is not blocked by policy or an EDR agent.",
                retryable: true);
        }

        try
        {
            var client = new PipeRpcClient(server, onNotify);
            var runner = client.RunAsync(ct);

            // Handshake first: the worker proves it holds the nonce before we hand
            // it anything to do.
            var hello = await client.CallAsync("worker.hello", new JsonObject { ["nonce"] = nonce }, ct)
                                    .ConfigureAwait(false);
            if (hello?["ok"]?.GetValue<bool>() != true)
                throw new RpcException(ErrorKind.ElevationFailed, "Elevated helper failed the handshake.");

            var payload = new JsonObject { ["job"] = jobName, ["params"] = job.DeepClone() };

            JsonNode? result;
            try
            {
                result = await client.CallAsync("worker.execute", payload, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The user cancelled. Tell the worker; if it does not wind down
                // promptly, terminate it -- cancellation must stop the work.
                await client.NotifyAsync("$/cancel", new JsonObject()).ConfigureAwait(false);
                if (!process.WaitForExit(3000)) KillQuietly(process);
                throw;
            }

            // The result is in hand. Every progress notification was delivered
            // before the worker produced it (the pipe is ordered), so there is
            // nothing left to drain. The reader loop only ends when the pipe is
            // torn down in the finally, so blocking on it here would just time out
            // and lose a successful result. Observe its eventual completion so the
            // task is never unobserved, then return.
            _ = runner.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default);
            return result;
        }
        finally
        {
            // T7: no orphaned elevated process, under any exit path.
            if (!process.HasExited)
            {
                if (!process.WaitForExit(2000)) KillQuietly(process);
            }
            process.Dispose();
            _ = exitCode;
        }
    }

    private (Process Process, uint ExitCode) LaunchElevated(string pipeName, string nonce)
    {
        var sei = new Win32.SHELLEXECUTEINFOW
        {
            cbSize = Marshal.SizeOf<Win32.SHELLEXECUTEINFOW>(),
            fMask = Win32.SEE_MASK_NOCLOSEPROCESS | Win32.SEE_MASK_NOASYNC,
            hwnd = IntPtr.Zero,
            lpVerb = "runas",                       // <- the UAC prompt, and the only one
            lpFile = _enginePath,
            lpParameters = $"--worker --pipe \"{pipeName}\" --nonce \"{nonce}\" --parent {Environment.ProcessId}",
            lpDirectory = Path.GetDirectoryName(_enginePath),
            nShow = Win32.SW_HIDE,                  // the worker is headless (Section 2.1)
        };

        if (!Win32.ShellExecuteEx(ref sei))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == Win32.ERROR_CANCELLED)
            {
                // T7: "the user declines the UAC prompt -- the application returns
                // to its prior state cleanly." A distinct kind, not a generic failure.
                throw new RpcException(ErrorKind.ElevationDeclined,
                    "Administrator approval was declined.",
                    "This step needs Administrator. Nothing was changed.",
                    retryable: true, win32: err);
            }

            throw new RpcException(ErrorKind.ElevationFailed,
                $"Could not start the elevated helper (Win32 {err}).",
                "Check that the engine binary exists next to the app and is not blocked.",
                retryable: true, win32: err);
        }

        if (sei.hProcess == IntPtr.Zero)
            throw new RpcException(ErrorKind.ElevationFailed, "Elevated helper produced no process handle.");

        // Adopt the raw handle into a Process so the rest of the class can use
        // ordinary .NET lifetime APIs.
        int pid = GetProcessIdFromHandle(sei.hProcess);
        Win32.CloseHandle(sei.hProcess);

        try { return (Process.GetProcessById(pid), 0); }
        catch (ArgumentException)
        {
            throw new RpcException(ErrorKind.ElevationFailed, "The elevated helper exited immediately.");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetProcessId")]
    private static extern int GetProcessIdFromHandle(IntPtr handle);

    private static void KillQuietly(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch { /* already gone */ }
    }
}

/// <summary>
/// Minimal JSON-RPC client speaking the same framing as <see cref="JsonRpcServer"/>.
/// Used only broker -> elevated worker.
/// </summary>
internal sealed class PipeRpcClient(Stream stream, Func<string, JsonNode?, Task> onNotify)
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<long, TaskCompletionSource<RpcMessage>> _pending = new();
    private readonly object _pendingLock = new();
    private long _nextId;

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await Framing.ReadAsync(stream, ct).ConfigureAwait(false);
                if (frame is null) break;

                var msg = JsonSerializer.Deserialize(frame, EngineJson.Default.RpcMessage);
                if (msg is null) continue;

                if (msg.Id is { } id)
                {
                    TaskCompletionSource<RpcMessage>? tcs;
                    lock (_pendingLock) { _pending.Remove(id, out tcs); }
                    tcs?.TrySetResult(msg);
                }
                else if (msg.Method is not null)
                {
                    await onNotify(msg.Method, msg.Params).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Worker vanished. Fail every outstanding call rather than leave the
            // broker awaiting forever -- this is the T7 "engine died mid-operation"
            // path, one level down.
        }
        finally
        {
            lock (_pendingLock)
            {
                foreach (var kv in _pending)
                    kv.Value.TrySetException(new RpcException(ErrorKind.ElevationFailed,
                        "The elevated helper exited before finishing.",
                        "Nothing further was changed. Review the step list and retry if needed."));
                _pending.Clear();
            }
        }
    }

    public async Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<RpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock) _pending[id] = tcs;

        await SendAsync(new RpcMessage { Id = id, Method = method, Params = @params }, ct).ConfigureAwait(false);

        await using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        var reply = await tcs.Task.ConfigureAwait(false);

        if (reply.Error is { } err)
            throw new RpcException(err.Data?.Kind ?? ErrorKind.Internal, err.Message,
                                   err.Data?.Remedy, err.Data?.Retryable ?? false, err.Data?.Win32);
        return reply.Result;
    }

    public Task NotifyAsync(string method, JsonNode? @params)
        => SendAsync(new RpcMessage { Method = method, Params = @params }, CancellationToken.None);

    private async Task SendAsync(RpcMessage msg, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, EngineJson.Default.RpcMessage);
        await Framing.WriteAsync(stream, bytes, _writeGate, ct).ConfigureAwait(false);
    }
}
