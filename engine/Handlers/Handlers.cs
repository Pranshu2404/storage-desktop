using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using M2M.Engine.Native;
using M2M.Engine.Packages;
using M2M.Engine.Privileged;
using M2M.Engine.Rpc;
using M2M.Engine.Scanning;

namespace M2M.Engine.Handlers;

/// <summary>
/// Wires every method in docs/ipc-contract.md to an implementation. Registration
/// is the only place that knows the method names, which is what keeps adding an
/// operation to a one-line change plus a handler.
/// </summary>
public sealed class EngineHandlers
{
    private readonly JsonRpcServer _server;
    private readonly MetadataCatalog _catalog;
    private readonly ElevationBroker _broker;
    private readonly ConcurrentDictionary<string, NodeStore> _scans = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PreflightResult> _pendingRemovals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ShredPreflightResult> _pendingShreds = new(StringComparer.Ordinal);

    public EngineHandlers(JsonRpcServer server, MetadataCatalog catalog, string enginePath)
    {
        _server = server;
        _catalog = catalog;
        _broker = new ElevationBroker(enginePath);
    }

    public void Register()
    {
        _server.On("session.handshake", Handshake);
        _server.On("system.volumes.list", (_, _) => Task.FromResult(ListVolumes().ToNode(EngineJson.Default.VolumeListResult)));
        _server.On("system.protection.status", ProtectionStatusAsync);

        _server.On("disk.scan.start", StartScan);
        _server.On("disk.node.children", Children);
        _server.On("disk.node.path", NodePath);
        _server.On("disk.scan.release", ReleaseScan);

        _server.On("packages.list", ListPackages);
        _server.On("packages.remove.preflight", RemovalPreflight);
        _server.On("packages.remove.start", StartRemoval);

        _server.On("shred.preflight", ShredPreflight);
        _server.On("shred.start", StartShred);
    }

    // -----------------------------------------------------------------------
    // session / system
    // -----------------------------------------------------------------------

    private Task<JsonNode?> Handshake(JsonNode? _, RpcContext ctx)
    {
        var result = new HandshakeResult
        {
            Engine = new EngineIdentity
            {
                Version = ThisAssembly.Version,
                Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                Pid = Environment.ProcessId,
                Elevated = ElevationBroker.IsElevated(),
            },
            Capabilities =
            [
                "disk.scan.standard",
                "disk.scan.fast",
                "disk.paging",
                "packages.inventory",
                "packages.removal",
                "restorePoint.blocking",
                "shred.multipass",
                "shred.lockHolders",
            ],
        };

        // If the broker ever finds itself elevated, something launched us wrong.
        // Say so rather than proceeding: Section 2.3 is a hard constraint and a
        // silently-elevated broker would violate it for the whole session.
        if (result.Engine.Elevated)
            result.Capabilities.Add("warning.brokerElevated");

        if (_catalog.LoadError is { } err)
            result.Capabilities.Add("warning.catalog:" + err);

        return Task.FromResult(result.ToNode(EngineJson.Default.HandshakeResult));
    }

    private static VolumeListResult ListVolumes()
    {
        var result = new VolumeListResult();
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady) continue;

            var info = new VolumeInfo
            {
                Path = drive.Name,
                DriveType = drive.DriveType.ToString().ToLowerInvariant(),
                IsSystemVolume = string.Equals(drive.Name, systemRoot, StringComparison.OrdinalIgnoreCase),
            };

            try
            {
                info.Label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? (info.IsSystemVolume ? "Windows" : "Local Disk")
                    : drive.VolumeLabel;
                info.FileSystem = drive.DriveFormat;
                info.TotalBytes = drive.TotalSize;
                info.FreeBytes = drive.AvailableFreeSpace;
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            if (Win32.GetDiskFreeSpace(drive.Name, out uint spc, out uint bps, out _, out _))
                info.ClusterBytes = (int)(spc * bps);
            else
                info.ClusterBytes = 4096;

            info.MediaType = M2M.Engine.Privileged.MediaType.Of(drive.Name);
            info.SupportsFastScan = info.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
                                    && drive.DriveType == DriveType.Fixed;

            result.Volumes.Add(info);
        }

        return result;
    }

    private Task<JsonNode?> ProtectionStatusAsync(JsonNode? @params, RpcContext ctx)
    {
        string volume = @params?["volume"]?.GetValue<string>()
                        ?? Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        var status = RestorePoint.Check(volume.TrimEnd('\\'));
        return Task.FromResult(status.ToNode(EngineJson.Default.ProtectionStatus));
    }

    // -----------------------------------------------------------------------
    // disk
    // -----------------------------------------------------------------------

    private Task<JsonNode?> StartScan(JsonNode? @params, RpcContext ctx)
    {
        var p = @params.Require(EngineJson.Default.ScanStartParams);
        if (string.IsNullOrWhiteSpace(p.Volume))
            throw new RpcException(ErrorKind.BadRequest, "volume is required.");

        string opId = "scan-" + Guid.NewGuid().ToString("N")[..10];
        var ct = _server.BeginOperation(opId);

        var store = new NodeStore();
        if (Win32.GetDiskFreeSpace(Path.GetPathRoot(p.Volume) ?? p.Volume, out uint spc, out uint bps, out _, out _))
            store.ClusterBytes = (int)(spc * bps);
        _scans[store.ScanId] = store;

        _ = Task.Run(() => RunScanAsync(p, store, opId, ct), CancellationToken.None);

        return Task.FromResult(new OperationHandle { OpId = opId }.ToNode(EngineJson.Default.OperationHandle));
    }

    private async Task RunScanAsync(ScanStartParams p, NodeStore store, string opId, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var stats = new ScanStats();
        bool cancelled = false;

        // Emit the scan id immediately so the UI can start requesting children
        // before a single directory has been read. This is what makes the
        // treemap fill in rather than appear.
        await _server.NotifyAsync("disk.scan.progress", new ScanProgress
        {
            OpId = opId, ScanId = store.ScanId, Phase = "starting",
        }).ConfigureAwait(false);

        DirectoryScanner? scanner = null;
        using var ticker = new Timer(_ =>
        {
            _ = _server.NotifyAsync("disk.scan.progress", new ScanProgress
            {
                OpId = opId,
                ScanId = store.ScanId,
                Phase = "enumerating",
                DirsScanned = Interlocked.Read(ref stats.Dirs),
                FilesScanned = Interlocked.Read(ref stats.Files),
                BytesFound = Interlocked.Read(ref stats.Bytes),
                DeniedCount = Interlocked.Read(ref stats.Denied),
                CurrentPath = Volatile.Read(ref stats.CurrentPath),
                ElapsedMs = sw.ElapsedMilliseconds,
                DirtyNodes = scanner?.DrainDirty() ?? [],
            });
        }, null, 250, 250);   // 4 Hz: fast enough to feel live, slow enough not to flood the UI thread

        try
        {
            if (p.Mode == "fast")
                await RunFastScanAsync(p, store, stats, ct).ConfigureAwait(false);
            else
            {
                scanner = new DirectoryScanner(store, stats);
                await Task.Run(() => scanner.Run(p.Volume, ct), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { cancelled = true; }
        catch (RpcException rex)
        {
            await ticker.DisposeAsync().ConfigureAwait(false);
            await _server.NotifyAsync("disk.scan.failed", new StepProgress
            {
                OpId = opId, StepId = "scan", Status = "failed",
                Message = rex.Message, Detail = rex.Remedy, ElapsedMs = sw.ElapsedMilliseconds,
            }).ConfigureAwait(false);
            _server.EndOperation(opId);
            return;
        }
        finally
        {
            await ticker.DisposeAsync().ConfigureAwait(false);
        }

        if (ct.IsCancellationRequested) cancelled = true;

        await _server.NotifyAsync("disk.scan.completed", new ScanCompleted
        {
            OpId = opId,
            ScanId = store.ScanId,
            RootId = store.RootId,
            TotalBytes = store.AllocOf(store.RootId),
            TotalFiles = Interlocked.Read(ref stats.Files),
            TotalDirs = Interlocked.Read(ref stats.Dirs),
            DeniedCount = Interlocked.Read(ref stats.Denied),
            ElapsedMs = sw.ElapsedMilliseconds,
            Cancelled = cancelled,
            Mode = p.Mode,
        }).ConfigureAwait(false);

        _server.EndOperation(opId);
    }

    /// <summary>
    /// The elevated fast path. The elevated worker parses the MFT and streams
    /// flat records back; the broker builds the tree. See SUBMISSION-NOTES for
    /// why the parse happens there and the build happens here.
    /// </summary>
    private async Task RunFastScanAsync(ScanStartParams p, NodeStore store, ScanStats stats, CancellationToken ct)
    {
        var builder = new MftTreeBuilder(store);
        long received = 0;

        var job = new JsonObject { ["volume"] = p.Volume };

        await _broker.RunAsync("mftScan", job, (method, payload) =>
        {
            if (method == "worker.mft.batch" && payload is JsonArray batch)
            {
                foreach (var node in batch)
                {
                    if (node is not JsonArray a || a.Count < 6) continue;
                    builder.Add(new MftEntry(
                        a[0]!.GetValue<long>(), a[1]!.GetValue<long>(), a[2]!.GetValue<string>(),
                        a[3]!.GetValue<long>(), a[4]!.GetValue<long>(), a[5]!.GetValue<bool>()));
                    received++;
                }
                Interlocked.Exchange(ref stats.Files, received);
            }
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);

        builder.Build(p.Volume, ct);
        Interlocked.Exchange(ref stats.Bytes, store.AllocOf(store.RootId));
    }

    private Task<JsonNode?> Children(JsonNode? @params, RpcContext ctx)
    {
        var p = @params.Require(EngineJson.Default.ChildrenParams);
        if (!_scans.TryGetValue(p.ScanId, out var store))
            throw new RpcException(ErrorKind.NotFound,
                "That scan is no longer available.", "Run the scan again.");

        var result = store.Children(p.NodeId, p.Offset, p.Limit, p.Sort, p.TailFraction);
        return Task.FromResult(result.ToNode(EngineJson.Default.ChildrenResult));
    }

    private Task<JsonNode?> NodePath(JsonNode? @params, RpcContext ctx)
    {
        var p = @params.Require(EngineJson.Default.NodePathParams);
        if (!_scans.TryGetValue(p.ScanId, out var store))
            throw new RpcException(ErrorKind.NotFound, "That scan is no longer available.");

        var result = new BreadcrumbResult { Segments = store.Breadcrumb(p.NodeId) };
        return Task.FromResult(result.ToNode(EngineJson.Default.BreadcrumbResult));
    }

    private Task<JsonNode?> ReleaseScan(JsonNode? @params, RpcContext ctx)
    {
        string? scanId = @params?["scanId"]?.GetValue<string>();
        if (scanId is not null) _scans.TryRemove(scanId, out _);
        return Task.FromResult<JsonNode?>(JsonValue.Create(true));
    }

    // -----------------------------------------------------------------------
    // packages
    // -----------------------------------------------------------------------

    private Task<JsonNode?> ListPackages(JsonNode? _, RpcContext ctx)
    {
        var inventory = new PackageInventory(_catalog);
        var result = inventory.List();
        if (_catalog.LoadError is { } err) result.Warnings.Add(err);
        return Task.FromResult(result.ToNode(EngineJson.Default.PackageListResult));
    }

    private Task<JsonNode?> RemovalPreflight(JsonNode? @params, RpcContext ctx)
    {
        var p = @params.Require(EngineJson.Default.PreflightParams);

        var inventory = new PackageInventory(_catalog);
        var pkg = inventory.List().Items
            .FirstOrDefault(i => i.FamilyName.Equals(p.FamilyName, StringComparison.OrdinalIgnoreCase))
            ?? throw new RpcException(ErrorKind.NotFound, "That package is not installed on this machine.");

        string systemVolume = (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\").TrimEnd('\\');
        var protection = RestorePoint.Check(systemVolume);

        var result = new PreflightResult
        {
            FamilyName = pkg.FamilyName,
            DisplayName = pkg.DisplayName,
            Protection = protection,
            Steps = PackageRemover.PlanFor(pkg.Scope.Provisioned, pkg.Scope.PerUser,
                                           _catalog.GuardsFor(pkg.FamilyName).Count).ToList(),
            ConfirmToken = Guid.NewGuid().ToString("N"),
        };

        // T5, stated as a blocker at preflight time rather than discovered at
        // execution time. The UI renders blockers as a hard stop with no proceed
        // affordance -- there is deliberately no "continue anyway" path.
        if (!protection.Enabled)
            result.Blockers.Add(new PreflightBlocker
            {
                Kind = "restorePointUnavailable",
                Message = protection.Reason ?? "A System Restore point cannot be created.",
                Remedy = protection.Remedy ?? "Turn on System Protection for the system drive and try again.",
            });

        if (pkg.RemovalClass == "protected")
            result.Blockers.Add(new PreflightBlocker
            {
                Kind = "protectedPackage",
                Message = $"{pkg.DisplayName} is required by Windows.",
                Remedy = "Removing it would break parts of the operating system, so this app will not do it.",
            });

        _pendingRemovals[result.ConfirmToken] = result;
        return Task.FromResult(result.ToNode(EngineJson.Default.PreflightResult));
    }

    private Task<JsonNode?> StartRemoval(JsonNode? @params, RpcContext ctx)
    {
        var p = @params.Require(EngineJson.Default.RemovalStartParams);

        if (!_pendingRemovals.TryRemove(p.ConfirmToken, out var preflight))
            throw new RpcException(ErrorKind.BadRequest,
                "This confirmation has expired.", "Re-open the package and confirm again.");

        if (!preflight.FamilyName.Equals(p.FamilyName, StringComparison.OrdinalIgnoreCase))
            throw new RpcException(ErrorKind.BadRequest, "The confirmation does not match this package.");

        if (preflight.Blockers.Count > 0)
            throw new RpcException(ErrorKind.RestorePointBlocked,
                preflight.Blockers[0].Message, preflight.Blockers[0].Remedy);

        string opId = "rm-" + Guid.NewGuid().ToString("N")[..10];
        var ct = _server.BeginOperation(opId);

        _ = Task.Run(() => RunRemovalAsync(p.FamilyName, opId, ct), CancellationToken.None);
        return Task.FromResult(new OperationHandle { OpId = opId }.ToNode(EngineJson.Default.OperationHandle));
    }

    private async Task RunRemovalAsync(string familyName, string opId, CancellationToken ct)
    {
        try
        {
            var job = new JsonObject { ["familyName"] = familyName, ["opId"] = opId };

            var raw = await _broker.RunAsync("removePackage", job, async (method, payload) =>
            {
                // Forward the elevated worker's step notifications straight through.
                if (method == "worker.step" && payload is not null)
                    await _server.NotifyAsync("packages.remove.progress", payload).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);

            var completed = raw?.Deserialize(EngineJson.Default.RemovalCompleted)
                            ?? new RemovalCompleted { OpId = opId, FamilyName = familyName };
            completed.OpId = opId;

            await _server.NotifyAsync("packages.remove.completed", completed).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await _server.NotifyAsync("packages.remove.failed", new RemovalCompleted
            {
                OpId = opId, FamilyName = familyName, Succeeded = false,
                RollbackHint = "Cancelled. Any completed steps are listed above.",
            }).ConfigureAwait(false);
        }
        catch (RpcException rex)
        {
            await _server.NotifyAsync("packages.remove.failed", new RemovalCompleted
            {
                OpId = opId,
                FamilyName = familyName,
                Succeeded = false,
                RollbackHint = rex.Remedy,
                Steps = [new StepProgress { OpId = opId, StepId = "elevation", Status = "failed", Message = rex.Message, Detail = rex.Remedy }],
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Safety net: nothing may leave the UI waiting forever. Any unexpected
            // failure is reported as a result the person can dismiss.
            await _server.NotifyAsync("packages.remove.failed", new RemovalCompleted
            {
                OpId = opId,
                FamilyName = familyName,
                Succeeded = false,
                RollbackHint = "The removal stopped unexpectedly. Refresh the list to see the current state.",
                Steps = [new StepProgress { OpId = opId, StepId = "verify", Status = "failed", Message = "Unexpected error.", Detail = ex.Message }],
            }).ConfigureAwait(false);
        }
        finally
        {
            _server.EndOperation(opId);
        }
    }

    // -----------------------------------------------------------------------
    // shred
    // -----------------------------------------------------------------------

    private Task<JsonNode?> ShredPreflight(JsonNode? @params, RpcContext ctx)
    {
        var p = @params.Require(EngineJson.Default.ShredPreflightParams);
        if (p.Paths.Count == 0) throw new RpcException(ErrorKind.BadRequest, "No files were provided.");
        if (p.Paths.Count > 5000) throw new RpcException(ErrorKind.BadRequest, "Too many items in one operation.");

        var result = SecureEraser.Preflight(p.Paths);
        _pendingShreds[result.ConfirmToken] = result;
        return Task.FromResult(result.ToNode(EngineJson.Default.ShredPreflightResult));
    }

    private Task<JsonNode?> StartShred(JsonNode? @params, RpcContext ctx)
    {
        var p = @params.Require(EngineJson.Default.ShredStartParams);

        if (!_pendingShreds.TryRemove(p.ConfirmToken, out _))
            throw new RpcException(ErrorKind.BadRequest,
                "This confirmation has expired.", "Re-check the files and confirm again.");

        string opId = "shred-" + Guid.NewGuid().ToString("N")[..10];
        var ct = _server.BeginOperation(opId);

        _ = Task.Run(() => RunShredAsync(p, opId, ct), CancellationToken.None);
        return Task.FromResult(new OperationHandle { OpId = opId }.ToNode(EngineJson.Default.OperationHandle));
    }

    private async Task RunShredAsync(ShredStartParams p, string opId, CancellationToken ct)
    {
        try
        {
            ShredCompleted completed;

            if (p.Elevate)
            {
                // Only reached after the user explicitly acknowledged that some
                // files need Administrator. Never automatic.
                var job = new JsonObject
                {
                    ["paths"] = new JsonArray(p.Paths.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    ["passes"] = p.Passes,
                    ["opId"] = opId,
                };

                var raw = await _broker.RunAsync("shred", job, async (method, payload) =>
                {
                    if (method == "worker.shred.progress" && payload is not null)
                        await _server.NotifyAsync("shred.progress", payload).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);

                completed = raw?.Deserialize(EngineJson.Default.ShredCompleted) ?? new ShredCompleted { OpId = opId };
            }
            else
            {
                var eraser = new SecureEraser(progress => _server.NotifyAsync("shred.progress", progress));
                completed = await eraser.EraseAsync(p.Paths, p.Passes, opId, ct).ConfigureAwait(false);
            }

            completed.OpId = opId;
            await _server.NotifyAsync("shred.completed", completed).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await _server.NotifyAsync("shred.completed", new ShredCompleted
            {
                OpId = opId, Cancelled = true,
            }).ConfigureAwait(false);
        }
        catch (RpcException rex)
        {
            await _server.NotifyAsync("shred.failed", new ShredCompleted
            {
                OpId = opId,
                Outcomes = [new ShredOutcome { Path = "", Status = "failed", Message = rex.Message }],
            }).ConfigureAwait(false);
        }
        finally
        {
            _server.EndOperation(opId);
        }
    }
}

internal static class ThisAssembly
{
    public const string Version = "1.0.0";
}
