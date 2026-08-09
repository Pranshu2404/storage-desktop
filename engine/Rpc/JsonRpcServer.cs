using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace M2M.Engine.Rpc;

/// <summary>
/// A framed, bidirectional byte channel. Two implementations exist:
///   * StdioTransport  -- broker engine &lt;-&gt; Flutter UI (Flutter owns the process)
///   * PipeTransport   -- elevated worker &lt;-&gt; broker engine
///
/// Section 2.2: neither opens a listening socket. The named pipe is a local
/// kernel object with an explicit DACL, not a network endpoint.
/// </summary>
public interface IDuplexTransport : IAsyncDisposable
{
    Stream Input { get; }
    Stream Output { get; }
}

public sealed class StdioTransport : IDuplexTransport
{
    public Stream Input { get; }
    public Stream Output { get; }

    public StdioTransport()
    {
        Input = Console.OpenStandardInput();
        Output = Console.OpenStandardOutput();
    }

    public ValueTask DisposeAsync()
    {
        Input.Dispose();
        Output.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class StreamTransport(Stream input, Stream output) : IDuplexTransport
{
    public Stream Input { get; } = input;
    public Stream Output { get; } = output;

    public ValueTask DisposeAsync()
    {
        Input.Dispose();
        if (!ReferenceEquals(Input, Output)) Output.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// LSP-style length-prefixed framing.
///
/// Why not newline-delimited JSON: NDJSON is fine right up until a payload
/// legitimately contains a raw newline (it cannot today, because JSON escapes
/// them -- but the moment anyone adds a binary or pre-encoded field it silently
/// corrupts the stream). Length prefixing costs one header line and removes the
/// class of bug entirely. It also lets the reader allocate exactly once per frame.
/// </summary>
public static class Framing
{
    private static readonly byte[] HeaderPrefix = "Content-Length: "u8.ToArray();
    private static readonly byte[] HeaderSuffix = "\r\n\r\n"u8.ToArray();
    private const int MaxFrameBytes = 64 * 1024 * 1024;

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, SemaphoreSlim gate, CancellationToken ct)
    {
        // A single writer gate: notifications are emitted from scan worker threads
        // while responses come off the dispatch loop. Interleaved writes would
        // shred the framing.
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var header = Encoding.ASCII.GetBytes(payload.Length.ToString());
            await stream.WriteAsync(HeaderPrefix, ct).ConfigureAwait(false);
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(HeaderSuffix, ct).ConfigureAwait(false);
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Returns null on clean EOF -- which is how the engine learns the UI died.</summary>
    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken ct)
    {
        int contentLength = -1;
        var line = new List<byte>(64);

        while (true)
        {
            line.Clear();
            while (true)
            {
                int b = await ReadByteAsync(stream, ct).ConfigureAwait(false);
                if (b < 0) return null;                 // EOF
                if (b == '\n') break;
                if (b != '\r') line.Add((byte)b);
            }

            if (line.Count == 0)
            {
                if (contentLength < 0) throw new IOException("Frame header ended without Content-Length.");
                break;
            }

            var text = Encoding.ASCII.GetString(CollectionsMarshalSpan(line));
            int colon = text.IndexOf(':');
            if (colon <= 0) continue;
            if (text.AsSpan(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(text.AsSpan(colon + 1).Trim(), out contentLength))
                    throw new IOException("Malformed Content-Length.");
                if (contentLength < 0 || contentLength > MaxFrameBytes)
                    throw new IOException($"Frame size {contentLength} out of range.");
            }
        }

        var buffer = new byte[contentLength];
        int read = 0;
        while (read < contentLength)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
            if (n == 0) return null;                    // truncated -> treat as EOF
            read += n;
        }
        return buffer;
    }

    private static ReadOnlySpan<byte> CollectionsMarshalSpan(List<byte> list)
        => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

    private static async ValueTask<int> ReadByteAsync(Stream stream, CancellationToken ct)
    {
        var one = ArrayPool<byte>.Shared.Rent(1);
        try
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            return n == 0 ? -1 : one[0];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(one);
        }
    }
}

public delegate Task<JsonNode?> RpcHandler(JsonNode? @params, RpcContext ctx);

/// <summary>Per-request context. Carries the peer so handlers can stream notifications.</summary>
public sealed class RpcContext(JsonRpcServer server, CancellationToken ct)
{
    public JsonRpcServer Server { get; } = server;
    public CancellationToken Cancellation { get; } = ct;

    public Task NotifyAsync<T>(string method, T payload) => Server.NotifyAsync(method, payload);
}

public sealed class RpcException(string kind, string message, string? remedy = null, bool retryable = false, int? win32 = null)
    : Exception(message)
{
    public string Kind { get; } = kind;
    public string? Remedy { get; } = remedy;
    public bool Retryable { get; } = retryable;
    public int? Win32Code { get; } = win32;
}

public sealed class JsonRpcServer : IAsyncDisposable
{
    private readonly IDuplexTransport _transport;
    private readonly Dictionary<string, RpcHandler> _handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _operations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();

    public JsonRpcServer(IDuplexTransport transport) => _transport = transport;

    public CancellationToken Shutdown => _shutdown.Token;

    public void On(string method, RpcHandler handler) => _handlers[method] = handler;

    /// <summary>Registers an operation id so $/cancel can reach it. Handlers own disposal via EndOperation.</summary>
    public CancellationToken BeginOperation(string opId)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _operations[opId] = cts;
        return cts.Token;
    }

    public void EndOperation(string opId)
    {
        if (_operations.TryRemove(opId, out var cts)) cts.Dispose();
    }

    public bool CancelOperation(string opId)
    {
        if (!_operations.TryGetValue(opId, out var cts)) return false;
        try { cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    public async Task NotifyAsync<T>(string method, T payload)
    {
        // A payload that is already a JsonNode (a notification forwarded from the
        // elevated worker) is used verbatim -- serialising it again would double-
        // encode it. Everything else is a registered DTO, serialised through the
        // source-generated type info so nothing needs reflection under AOT.
        JsonNode? node = (object?)payload is JsonNode existing
            ? existing
            : JsonSerializer.SerializeToNode(payload, (JsonTypeInfo<T>)EngineJson.Default.Options.GetTypeInfo(typeof(T)));
        var msg = new RpcMessage { Method = method, Params = node };
        await SendAsync(msg).ConfigureAwait(false);
    }

    private async Task SendAsync(RpcMessage msg)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(msg, EngineJson.Default.RpcMessage);
        try
        {
            await Framing.WriteAsync(_transport.Output, bytes, _writeGate, _shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Peer is gone. Nothing to report to -- unwind quietly.
            _shutdown.Cancel();
        }
    }

    /// <summary>
    /// Runs until the peer closes the channel. Returns normally on clean EOF so the
    /// caller can exit with code 0 -- an engine that dies noisily when the UI closes
    /// looks like a crash in Event Viewer.
    /// </summary>
    public async Task RunAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            byte[]? frame;
            try
            {
                frame = await Framing.ReadAsync(_transport.Input, _shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { break; }

            if (frame is null) break;   // T7: UI terminated. Fall out and exit.

            RpcMessage? msg;
            try
            {
                msg = JsonSerializer.Deserialize(frame, EngineJson.Default.RpcMessage);
            }
            catch (JsonException je)
            {
                await SendAsync(new RpcMessage
                {
                    Id = null,
                    Error = new RpcError { Code = RpcCode.ParseError, Message = je.Message }
                }).ConfigureAwait(false);
                continue;
            }

            if (msg?.Method is null) continue;

            // $/cancel is handled inline: it must not queue behind the operation
            // it is trying to cancel.
            if (msg.Method == "$/cancel")
            {
                var p = msg.Params.Deserialize(EngineJson.Default.CancelParams);
                bool ok = p is not null && CancelOperation(p.OpId);
                if (msg.Id is not null)
                {
                    await SendAsync(new RpcMessage
                    {
                        Id = msg.Id,
                        Result = JsonValue.Create(ok)
                    }).ConfigureAwait(false);
                }
                continue;
            }

            _ = DispatchAsync(msg);
        }
    }

    private async Task DispatchAsync(RpcMessage msg)
    {
        var id = msg.Id;
        try
        {
            if (!_handlers.TryGetValue(msg.Method!, out var handler))
                throw new RpcException(ErrorKind.BadRequest, $"Unknown method '{msg.Method}'.");

            var ctx = new RpcContext(this, _shutdown.Token);
            var result = await handler(msg.Params, ctx).ConfigureAwait(false);

            if (id is not null)
                await SendAsync(new RpcMessage { Id = id, Result = result ?? JsonValue.Create(true) }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (id is not null)
                await SendAsync(ErrorFor(id, new RpcException(ErrorKind.Cancelled, "Operation cancelled."))).ConfigureAwait(false);
        }
        catch (RpcException rex)
        {
            if (id is not null) await SendAsync(ErrorFor(id, rex)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (id is not null)
                await SendAsync(ErrorFor(id, new RpcException(ErrorKind.Internal, ex.Message))).ConfigureAwait(false);
        }
    }

    private static RpcMessage ErrorFor(long? id, RpcException ex) => new()
    {
        Id = id,
        Error = new RpcError
        {
            Code = RpcCode.DomainError,
            Message = ex.Message,
            Data = new RpcErrorData
            {
                Kind = ex.Kind,
                Detail = ex.Message,
                Remedy = ex.Remedy,
                Retryable = ex.Retryable,
                Win32 = ex.Win32Code,
            }
        }
    };

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        foreach (var kv in _operations) { try { kv.Value.Cancel(); } catch { /* shutting down */ } }
        await _transport.DisposeAsync().ConfigureAwait(false);
        _shutdown.Dispose();
        _writeGate.Dispose();
    }
}

public static class ParamsExtensions
{
    public static T Require<T>(this JsonNode? node, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        if (node is null) throw new RpcException(ErrorKind.BadRequest, "Missing params.");
        var value = node.Deserialize(info);
        if (value is null) throw new RpcException(ErrorKind.BadRequest, "Params failed to deserialize.");
        return value;
    }

    public static JsonNode? ToNode<T>(this T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        => JsonSerializer.SerializeToNode(value, info);
}
