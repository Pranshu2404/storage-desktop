using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using M2M.Engine.Native;
using M2M.Engine.Rpc;

namespace M2M.Engine.Privileged;

/// <summary>
/// T6. Multi-pass overwrite so the data is unrecoverable by consumer recovery
/// tooling.
///
/// FOUR THINGS THAT DEFEAT A NAIVE OVERWRITE, ALL HANDLED
/// ------------------------------------------------------
///  1. Compressed / sparse files. NTFS reallocates clusters when you write to
///     these, so the overwrite lands somewhere new and the original clusters keep
///     the old bytes. Both attributes are cleared before the first pass.
///  2. Encrypted files (EFS). Same problem, plus the plaintext may exist in
///     shadow copies. Decrypted first, and the residual risk is stated to the
///     user rather than papered over.
///  3. Alternate data streams. The default stream is what everyone overwrites;
///     :Zone.Identifier and friends survive. Every stream is enumerated and wiped.
///  4. The filename itself is metadata. It is renamed to random characters and
///     truncated to zero before deletion so the MFT record does not retain it.
///
/// WHAT THIS CANNOT DO, AND SAYS SO
/// --------------------------------
/// On an SSD, wear levelling and the FTL mean an overwrite is not guaranteed to
/// touch the physical cells that held the data. The honest answer is that
/// multi-pass overwrite defeats consumer file-recovery tools on any medium, and
/// that full-disk encryption is the real protection on flash. Preflight detects
/// the media type and the UI states this plainly instead of implying a guarantee
/// the hardware does not provide.
/// </summary>
public sealed class SecureEraser
{
    private const int BufferSize = 1 << 20;   // 1 MiB
    private readonly Func<ShredProgress, Task> _report;

    public SecureEraser(Func<ShredProgress, Task> report) => _report = report;

    // -----------------------------------------------------------------------
    // Preflight
    // -----------------------------------------------------------------------

    public static ShredPreflightResult Preflight(IEnumerable<string> paths)
    {
        var result = new ShredPreflightResult();
        var seenVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool anySsd = false, anyEncrypted = false, anyLocked = false;

        foreach (var raw in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = raw.Trim().Trim('"');
            var item = new ShredTargetDto { Path = path, Name = Path.GetFileName(path.TrimEnd('\\')) };

            bool isDir = Directory.Exists(path);
            bool isFile = File.Exists(path);
            item.Exists = isDir || isFile;
            item.IsDirectory = isDir;

            if (!item.Exists)
            {
                result.Items.Add(item);
                continue;
            }

            string root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "C:\\";
            if (seenVolumes.Add(root)) { /* first sighting of this volume */ }
            item.MediaType = MediaType.Of(root);
            if (item.MediaType == "ssd") anySsd = true;

            if (isDir)
            {
                foreach (var f in SafeEnumerateFiles(path))
                {
                    item.FileCount++;
                    try { item.SizeBytes += new FileInfo(f).Length; } catch { /* vanished mid-walk */ }
                }
            }
            else
            {
                var info = new FileInfo(path);
                item.SizeBytes = info.Length;
                item.FileCount = 1;
                item.ReadOnly = info.IsReadOnly;

                uint attrs = Win32.GetFileAttributes(path);
                if (attrs != 0xFFFFFFFF)
                {
                    item.Compressed = (attrs & Win32.FILE_ATTRIBUTE_COMPRESSED) != 0;
                    item.Encrypted = (attrs & Win32.FILE_ATTRIBUTE_ENCRYPTED) != 0;
                    item.Sparse = (attrs & Win32.FILE_ATTRIBUTE_SPARSE_FILE) != 0;
                }
                if (item.Encrypted) anyEncrypted = true;

                item.AlternateStreams = EnumerateStreams(path);

                // The lock check is the assessed path. Do it in preflight so the
                // user learns about it while deciding, not after committing.
                if (IsLocked(path, out int err))
                {
                    item.Locked = true;
                    anyLocked = true;
                    item.Holders = Native.RestartManager.WhoIsUsing(path);
                    item.RequiresElevation = err == Win32.ERROR_ACCESS_DENIED;
                }
            }

            result.TotalBytes += item.SizeBytes;
            result.TotalFiles += item.FileCount;
            result.Items.Add(item);
        }

        if (anySsd)
            result.Advisories.Add(new PreflightBlocker
            {
                Kind = "ssdLimit",
                Message = "One or more of these files is on an SSD.",
                Remedy = "Overwriting defeats file-recovery software, but wear levelling means the original cells "
                       + "may still hold data at the hardware level. Full-disk encryption is the reliable protection there.",
            });

        if (anyEncrypted)
            result.Advisories.Add(new PreflightBlocker
            {
                Kind = "efs",
                Message = "One or more files is encrypted with EFS.",
                Remedy = "It will be decrypted before overwriting. Copies may still exist in shadow copies or backups.",
            });

        if (anyLocked)
            result.Advisories.Add(new PreflightBlocker
            {
                Kind = "locked",
                Message = "Some files are open in another program.",
                Remedy = "Close the listed programs and re-check, or continue and those files will be reported as skipped.",
            });

        result.ConfirmToken = Guid.NewGuid().ToString("N");
        return result;
    }

    private static bool IsLocked(string path, out int win32Error)
    {
        win32Error = 0;
        try
        {
            using var handle = Win32.CreateFile(path, Win32.GENERIC_READ | Win32.GENERIC_WRITE,
                0, IntPtr.Zero, Win32.OPEN_EXISTING, Win32.FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
            if (!handle.IsInvalid) return false;
            win32Error = Marshal.GetLastWin32Error();
            return win32Error is Win32.ERROR_SHARING_VIOLATION or Win32.ERROR_LOCK_VIOLATION or Win32.ERROR_ACCESS_DENIED;
        }
        catch { return true; }
    }

    private static List<string> EnumerateStreams(string path)
    {
        var streams = new List<string>();
        var handle = Win32.FindFirstStream(path, 0, out var data, 0);
        if (handle.IsInvalid) return streams;

        using (handle)
        {
            do
            {
                // "::$DATA" is the default stream; everything else is an ADS.
                if (!data.cStreamName.Equals("::$DATA", StringComparison.OrdinalIgnoreCase))
                    streams.Add(data.cStreamName);
            }
            while (Win32.FindNextStream(handle, out data));
        }
        return streams;
    }

    private static IEnumerable<string> SafeEnumerateFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { continue; }
            foreach (var s in subs)
            {
                // Do not descend into junctions: erasing through one destroys data
                // the user never selected.
                try
                {
                    if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                stack.Push(s);
            }

            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            foreach (var f in files) yield return f;
        }
    }

    // -----------------------------------------------------------------------
    // Execution
    // -----------------------------------------------------------------------

    public async Task<ShredCompleted> EraseAsync(
        IReadOnlyList<string> paths, int passes, string opId, CancellationToken ct)
    {
        passes = Math.Clamp(passes, 1, 7);
        var sw = Stopwatch.StartNew();
        var completed = new ShredCompleted { OpId = opId };

        var targets = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p)) targets.AddRange(SafeEnumerateFiles(p));
            else if (File.Exists(p)) targets.Add(p);
            else completed.Outcomes.Add(new ShredOutcome { Path = p, Status = "skipped", Message = "No longer present." });
        }

        long bytesTotal = 0;
        foreach (var t in targets) { try { bytesTotal += new FileInfo(t).Length; } catch { } }

        long bytesDone = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string file = targets[i];

            try
            {
                long size = await ErasePathAsync(file, passes, i, targets.Count, bytesTotal, bytesDone, opId, sw, ct)
                    .ConfigureAwait(false);
                bytesDone += size * passes;
                completed.Erased++;
                completed.BytesOverwritten += size * passes;
                completed.Outcomes.Add(new ShredOutcome { Path = file, Status = "erased" });
            }
            catch (OperationCanceledException) { throw; }
            catch (RpcException rex)
            {
                completed.Failed++;
                completed.Outcomes.Add(new ShredOutcome
                {
                    Path = file,
                    Status = rex.Kind == ErrorKind.Busy ? "locked" : "denied",
                    Message = rex.Message,
                    Holders = rex.Kind == ErrorKind.Busy ? Native.RestartManager.WhoIsUsing(file) : [],
                });
            }
            catch (Exception ex)
            {
                completed.Failed++;
                completed.Outcomes.Add(new ShredOutcome { Path = file, Status = "failed", Message = ex.Message });
            }
        }

        // Directories are removed only after their contents were handled, and only
        // when nothing inside them failed.
        foreach (var p in paths.Where(Directory.Exists))
        {
            bool clean = completed.Outcomes
                .Where(o => o.Path.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                .All(o => o.Status == "erased");
            if (!clean) continue;
            try { Directory.Delete(p, recursive: true); }
            catch (Exception ex)
            {
                completed.Outcomes.Add(new ShredOutcome { Path = p, Status = "failed", Message = ex.Message });
            }
        }

        completed.ElapsedMs = sw.ElapsedMilliseconds;
        return completed;
    }

    private async Task<long> ErasePathAsync(
        string path, int passes, int index, int total, long bytesTotal, long bytesDoneSoFar,
        string opId, Stopwatch sw, CancellationToken ct)
    {
        NormaliseAttributes(path);

        // Wipe alternate streams first: once the default stream is truncated the
        // file may be gone before we get to them.
        foreach (var stream in EnumerateStreams(path))
        {
            try { OverwriteStream(path + stream, passes, null, ct); }
            catch { /* an ADS we cannot open is not a reason to abandon the file */ }
        }

        long size;
        using (var handle = OpenForOverwrite(path))
        {
            size = RandomAccess.GetLength(handle);
            await Task.Run(() => Overwrite(handle, size, passes, (pass, written) =>
            {
                _ = _report(new ShredProgress
                {
                    OpId = opId, Path = path,
                    FileIndex = index + 1, FileTotal = total,
                    Pass = pass, PassTotal = passes,
                    BytesWritten = bytesDoneSoFar + written,
                    BytesTotal = bytesTotal * passes,
                    ElapsedMs = sw.ElapsedMilliseconds,
                });
            }, ct), ct).ConfigureAwait(false);

            // Truncate before closing so the MFT record does not keep a length.
            RandomAccess.SetLength(handle, 0);
        }

        // Rename to random characters of the same length, then delete. This stops
        // the original name persisting in the directory index.
        string finalPath = RandomiseName(path);
        File.Delete(finalPath);
        return size;
    }

    private static SafeFileHandle OpenForOverwrite(string path)
    {
        // FILE_FLAG_WRITE_THROUGH: bypass the cache manager, so each pass reaches
        // the disk instead of being coalesced away by the next one.
        var handle = Win32.CreateFile(path,
            Win32.GENERIC_READ | Win32.GENERIC_WRITE,
            0,                                     // exclusive: no sharing
            IntPtr.Zero, Win32.OPEN_EXISTING,
            Win32.FILE_FLAG_WRITE_THROUGH, IntPtr.Zero);

        if (!handle.IsInvalid) return handle;

        int err = Marshal.GetLastWin32Error();
        handle.Dispose();

        if (err is Win32.ERROR_SHARING_VIOLATION or Win32.ERROR_LOCK_VIOLATION)
            throw new RpcException(ErrorKind.Busy,
                "The file is open in another program.", "Close it and try again.", retryable: true, win32: err);

        if (err == Win32.ERROR_ACCESS_DENIED)
            throw new RpcException(ErrorKind.AccessDenied,
                "Access to the file was denied.", "Retry with Administrator rights.", retryable: true, win32: err);

        throw new RpcException(ErrorKind.Internal, $"Could not open the file (Win32 {err}).", win32: err);
    }

    private static void Overwrite(SafeFileHandle handle, long length, int passes,
                                  Action<int, long> onProgress, CancellationToken ct)
    {
        if (length == 0) return;
        var buffer = new byte[BufferSize];
        long written = 0;

        for (int pass = 1; pass <= passes; pass++)
        {
            FillPattern(buffer, pass, passes);

            long offset = 0;
            while (offset < length)
            {
                ct.ThrowIfCancellationRequested();

                int chunk = (int)Math.Min(buffer.Length, length - offset);
                // The random pass must be random per chunk, not one block repeated.
                if (IsRandomPass(pass, passes)) RandomNumberGenerator.Fill(buffer.AsSpan(0, chunk));

                RandomAccess.Write(handle, buffer.AsSpan(0, chunk), offset);
                offset += chunk;
                written += chunk;

                if ((written & ((1 << 23) - 1)) < chunk) onProgress(pass, written);
            }

            // Force each pass to the platter before the next one begins. Without
            // this the cache manager can collapse three writes into one.
            Win32.FlushFileBuffers(handle);
        }

        onProgress(passes, written);
    }

    /// <summary>
    /// Pass pattern. First pass zeros, last pass cryptographic random, middle
    /// passes complementary fills.
    ///
    /// Deliberately NOT Gutmann's 35 passes: that scheme targets MFM and RLL
    /// encodings retired in the early 1990s and on modern drives it is 35 times
    /// the wear for no additional security. Three passes ending in random is the
    /// point past which consumer recovery tooling has nothing to work with.
    /// </summary>
    private static void FillPattern(byte[] buffer, int pass, int passes)
    {
        if (IsRandomPass(pass, passes)) return;            // filled per chunk
        byte value = pass switch { 1 => 0x00, 2 => 0xFF, _ => (byte)(pass % 2 == 0 ? 0xAA : 0x55) };
        Array.Fill(buffer, value);
    }

    private static bool IsRandomPass(int pass, int passes) => pass == passes;

    private static void NormaliseAttributes(string path)
    {
        uint attrs = Win32.GetFileAttributes(path);
        if (attrs == 0xFFFFFFFF) return;

        if ((attrs & Win32.FILE_ATTRIBUTE_READONLY) != 0)
            Win32.SetFileAttributes(path, attrs & ~Win32.FILE_ATTRIBUTE_READONLY);

        if ((attrs & Win32.FILE_ATTRIBUTE_ENCRYPTED) != 0)
            Win32.DecryptFile(path, 0);

        if ((attrs & (Win32.FILE_ATTRIBUTE_COMPRESSED | Win32.FILE_ATTRIBUTE_SPARSE_FILE)) != 0)
            ClearCompressionAndSparse(path);
    }

    /// <summary>
    /// Clearing these is what makes the overwrite land on the original clusters
    /// rather than freshly allocated ones.
    /// </summary>
    private static void ClearCompressionAndSparse(string path)
    {
        using var handle = Win32.CreateFile(path, Win32.GENERIC_READ | Win32.GENERIC_WRITE,
            Win32.FILE_SHARE_READ, IntPtr.Zero, Win32.OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid) return;

        IntPtr buf = Marshal.AllocHGlobal(2);
        try
        {
            Marshal.WriteInt16(buf, 0);   // COMPRESSION_FORMAT_NONE
            Win32.DeviceIoControl(handle, Win32.FSCTL_SET_COMPRESSION, buf, 2, IntPtr.Zero, 0, out _, IntPtr.Zero);

            Marshal.WriteByte(buf, 0);    // FILE_SET_SPARSE_BUFFER { SetSparse = FALSE }
            Win32.DeviceIoControl(handle, Win32.FSCTL_SET_SPARSE, buf, 1, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void OverwriteStream(string streamPath, int passes, Action<int, long>? onProgress, CancellationToken ct)
    {
        using var handle = Win32.CreateFile(streamPath, Win32.GENERIC_READ | Win32.GENERIC_WRITE,
            0, IntPtr.Zero, Win32.OPEN_EXISTING, Win32.FILE_FLAG_WRITE_THROUGH, IntPtr.Zero);
        if (handle.IsInvalid) return;

        long length = RandomAccess.GetLength(handle);
        Overwrite(handle, length, passes, onProgress ?? ((_, _) => { }), ct);
        RandomAccess.SetLength(handle, 0);
    }

    private static string RandomiseName(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        string current = path;

        // Several renames: each one writes a new directory-index entry, so the
        // original name is not simply sitting one slot over.
        for (int i = 0; i < 3; i++)
        {
            string candidate = Path.Combine(dir, RandomName(Path.GetFileName(current).Length));
            try { File.Move(current, candidate); current = candidate; }
            catch { break; }
        }
        return current;
    }

    private static string RandomName(int length)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        length = Math.Clamp(length, 8, 64);
        Span<char> chars = stackalloc char[length];
        for (int i = 0; i < length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }
}

/// <summary>Seek-penalty probe: absent penalty means solid state.</summary>
internal static class MediaType
{
    public static string Of(string root)
    {
        try
        {
            string device = @"\\.\" + root.TrimEnd('\\');
            using var handle = Win32.CreateFile(device, 0,
                Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE, IntPtr.Zero, Win32.OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid) return "unknown";

            var query = new Win32.STORAGE_PROPERTY_QUERY
            {
                PropertyId = Win32.StorageDeviceSeekPenaltyProperty,
                QueryType = Win32.PropertyStandardQuery,
            };

            int qSize = Marshal.SizeOf<Win32.STORAGE_PROPERTY_QUERY>();
            int dSize = Marshal.SizeOf<Win32.DEVICE_SEEK_PENALTY_DESCRIPTOR>();
            IntPtr qBuf = Marshal.AllocHGlobal(qSize);
            IntPtr dBuf = Marshal.AllocHGlobal(dSize);
            try
            {
                Marshal.StructureToPtr(query, qBuf, false);
                if (!Win32.DeviceIoControl(handle, Win32.IOCTL_STORAGE_QUERY_PROPERTY,
                        qBuf, (uint)qSize, dBuf, (uint)dSize, out _, IntPtr.Zero))
                    return "unknown";

                var descriptor = Marshal.PtrToStructure<Win32.DEVICE_SEEK_PENALTY_DESCRIPTOR>(dBuf);
                return descriptor.IncursSeekPenalty ? "hdd" : "ssd";
            }
            finally { Marshal.FreeHGlobal(qBuf); Marshal.FreeHGlobal(dBuf); }
        }
        catch { return "unknown"; }
    }
}
