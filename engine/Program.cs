using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using M2M.Engine.Handlers;
using M2M.Engine.Packages;
using M2M.Engine.Privileged;
using M2M.Engine.Rpc;
using M2M.Engine.Scanning;

namespace M2M.Engine;

/// <summary>
/// One binary, two roles.
///
///   default    -- broker. Spawned by Flutter with redirected stdio, unelevated,
///                 lives for the whole session.
///   --worker   -- elevated worker. Spawned by the broker through UAC for exactly
///                 one job, connects back over a named pipe, exits when done.
///
/// Both roles run headless. Neither ever creates a window.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var options = CommandLine.Parse(args);

        // T7: no orphaned engine process. Two independent guarantees, because
        // either one alone has a hole:
        //
        //   * stdin EOF -- fires when the UI's handle to our stdin closes, which
        //     covers a clean exit and most crashes.
        //   * parent watchdog -- covers the case where the UI is killed in a way
        //     that leaves the pipe handle inherited by some other process, so EOF
        //     never arrives. Rare, but it is exactly the leak the requirement is
        //     about.
        StartParentWatchdog(options.ParentPid);

        try
        {
            return options.Worker
                ? await RunWorkerAsync(options).ConfigureAwait(false)
                : await RunBrokerAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Last-resort: never let an unhandled exception produce a Windows
            // error dialog from a headless process.
            await Console.Error.WriteLineAsync(ex.ToString()).ConfigureAwait(false);
            return 1;
        }
    }

    // -----------------------------------------------------------------------
    // Broker
    // -----------------------------------------------------------------------

    private static async Task<int> RunBrokerAsync()
    {
        string enginePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not determine the engine path.");

        string catalogPath = Path.Combine(AppContext.BaseDirectory, "data", "packages.json");
        var catalog = MetadataCatalog.Load(catalogPath);

        await using var transport = new StdioTransport();
        await using var server = new JsonRpcServer(transport);

        new EngineHandlers(server, catalog, enginePath).Register();

        // Returns when the UI closes the channel.
        await server.RunAsync().ConfigureAwait(false);
        return 0;
    }

    // -----------------------------------------------------------------------
    // Elevated worker
    // -----------------------------------------------------------------------

    private static async Task<int> RunWorkerAsync(CommandLine options)
    {
        if (options.PipeName is null || options.Nonce is null)
        {
            await Console.Error.WriteLineAsync("Worker mode requires --pipe and --nonce.").ConfigureAwait(false);
            return 2;
        }

        // No CurrentUserOnly here: this process is elevated and its owner is the
        // Administrators group, so CurrentUserOnly's owner check would reject the
        // broker's user-owned pipe. Access is enforced by the pipe's explicit DACL
        // (user SID + SYSTEM) on the broker side, and identity by the nonce below.
        await using var client = new NamedPipeClientStream(
            ".", options.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous);

        try
        {
            await client.ConnectAsync(10_000).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return 3;   // broker went away before we got consent; nothing to do
        }

        string catalogPath = Path.Combine(AppContext.BaseDirectory, "data", "packages.json");
        var catalog = MetadataCatalog.Load(catalogPath);

        await using var transport = new StreamTransport(client, client);
        await using var server = new JsonRpcServer(transport);

        bool authenticated = false;

        server.On("worker.hello", (p, _) =>
        {
            authenticated = string.Equals(p?["nonce"]?.GetValue<string>(), options.Nonce, StringComparison.Ordinal);
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = authenticated });
        });

        server.On("worker.execute", async (p, ctx) =>
        {
            if (!authenticated)
                throw new RpcException(ErrorKind.AccessDenied, "Worker was not authenticated.");

            string job = p?["job"]?.GetValue<string>()
                ?? throw new RpcException(ErrorKind.BadRequest, "Missing job name.");
            var jobParams = p?["params"] as JsonObject ?? new JsonObject();

            return job switch
            {
                "removePackage" => await RemovePackageJob(server, catalog, jobParams, ctx.Cancellation).ConfigureAwait(false),
                "mftScan"       => await MftScanJob(server, jobParams, ctx.Cancellation).ConfigureAwait(false),
                "shred"         => await ShredJob(server, jobParams, ctx.Cancellation).ConfigureAwait(false),
                _ => throw new RpcException(ErrorKind.BadRequest, $"Unknown job '{job}'."),
            };
        });

        await server.RunAsync().ConfigureAwait(false);
        return 0;
    }

    private static async Task<JsonNode?> RemovePackageJob(
        JsonRpcServer server, MetadataCatalog catalog, JsonObject p, CancellationToken ct)
    {
        string familyName = p["familyName"]?.GetValue<string>()
            ?? throw new RpcException(ErrorKind.BadRequest, "familyName is required.");
        string opId = p["opId"]?.GetValue<string>() ?? "";

        var remover = new PackageRemover(catalog, step => server.NotifyAsync("worker.step", step));
        var result = await remover.RemoveAsync(familyName, opId, ct).ConfigureAwait(false);
        return result.ToNode(EngineJson.Default.RemovalCompleted);
    }

    private static async Task<JsonNode?> ShredJob(JsonRpcServer server, JsonObject p, CancellationToken ct)
    {
        var paths = (p["paths"] as JsonArray)?.Select(n => n!.GetValue<string>()).ToList() ?? [];
        int passes = p["passes"]?.GetValue<int>() ?? 3;
        string opId = p["opId"]?.GetValue<string>() ?? "";

        var eraser = new SecureEraser(progress => server.NotifyAsync("worker.shred.progress", progress));
        var result = await eraser.EraseAsync(paths, passes, opId, ct).ConfigureAwait(false);
        return result.ToNode(EngineJson.Default.ShredCompleted);
    }

    /// <summary>
    /// Parses the MFT here (elevated) and streams flat records to the broker,
    /// which builds the tree. The records are batched: one notification per entry
    /// would be a million frames, and one notification for all of them would be a
    /// single enormous allocation on both sides.
    /// </summary>
    private static async Task<JsonNode?> MftScanJob(JsonRpcServer server, JsonObject p, CancellationToken ct)
    {
        string volume = p["volume"]?.GetValue<string>()
            ?? throw new RpcException(ErrorKind.BadRequest, "volume is required.");

        var scanner = new MftScanner(volume);
        scanner.Open();

        var batch = new JsonArray();
        long emitted = 0;

        void Flush()
        {
            if (batch.Count == 0) return;
            var payload = batch.DeepClone();
            batch.Clear();
            server.NotifyAsync("worker.mft.batch", payload).GetAwaiter().GetResult();
        }

        try
        {
            scanner.Enumerate(entry =>
            {
                // Cast to JsonNode so this binds to Add(JsonNode?) rather than the
                // generic Add<T>(T), which requires runtime code generation and is
                // rejected under NativeAOT (IL3050/IL2026).
                batch.Add((JsonNode)new JsonArray(
                    JsonValue.Create(entry.Frn), JsonValue.Create(entry.ParentFrn),
                    JsonValue.Create(entry.Name), JsonValue.Create(entry.AllocBytes),
                    JsonValue.Create(entry.LogicalBytes), JsonValue.Create(entry.IsDirectory)));
                emitted++;
                if (batch.Count >= 4096) Flush();
            },
            (done, total) => { /* progress is derived from batch arrival on the broker side */ },
            ct);

            Flush();
        }
        finally
        {
            scanner.Dispose();
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return new JsonObject { ["entries"] = emitted };
    }

    // -----------------------------------------------------------------------
    // Lifecycle
    // -----------------------------------------------------------------------

    private static void StartParentWatchdog(int parentPid)
    {
        if (parentPid <= 0) return;

        var thread = new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
            }
            catch (ArgumentException)
            {
                // Parent already gone before we looked.
            }

            // Hard exit. A graceful shutdown would try to write a final frame down
            // a pipe whose other end no longer exists.
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "m2m-parent-watchdog",
        };
        thread.Start();
    }

    private sealed class CommandLine
    {
        public bool Worker { get; private init; }
        public string? PipeName { get; private init; }
        public string? Nonce { get; private init; }
        public int ParentPid { get; private init; }

        public static CommandLine Parse(string[] args)
        {
            bool worker = false;
            string? pipe = null, nonce = null;
            int parent = 0;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--worker": worker = true; break;
                    case "--pipe" when i + 1 < args.Length: pipe = args[++i]; break;
                    case "--nonce" when i + 1 < args.Length: nonce = args[++i]; break;
                    case "--parent" when i + 1 < args.Length: int.TryParse(args[++i], out parent); break;
                }
            }

            return new CommandLine { Worker = worker, PipeName = pipe, Nonce = nonce, ParentPid = parent };
        }
    }
}
