using System.Collections.Concurrent;
using System.Diagnostics;
using M2M.Engine.Native;

namespace M2M.Engine.Scanning;

public sealed class ScanStats
{
    public long Dirs;
    public long Files;
    public long Bytes;
    public long Denied;
    public string? CurrentPath;
}

/// <summary>
/// The unelevated scan path (default -- see SUBMISSION-NOTES for the elevation
/// decision).
///
/// Three things carry the performance:
///
///  1. FindFirstFileExW with FindExInfoBasic + FIND_FIRST_EX_LARGE_FETCH. Basic
///     skips the 8.3 alternate-name resolution, LARGE_FETCH batches directory
///     reads. Together they are worth roughly 25-35% over Directory.EnumerateX
///     on a cold tree, and .NET's own enumerator will not emit the attributes we
///     need for allocation sizing without a second stat per file.
///
///  2. A work-stealing queue of directories rather than recursion. Depth-first
///     recursion on one thread leaves the disk queue empty; NTFS metadata reads
///     parallelise well because they are mostly cached B-tree lookups after the
///     first touch. Worker count is capped at ProcessorCount because past that
///     point the MFT lock becomes the bottleneck and throughput regresses.
///
///  3. Allocation size is computed from the enumerated attributes, not by
///     reopening each file. GetCompressedFileSizeW is only called for files
///     actually flagged compressed or sparse -- calling it per file would add a
///     syscall to every one of a million entries for a value we can derive.
/// </summary>
public sealed class DirectoryScanner
{
    private readonly NodeStore _store;
    private readonly ScanStats _stats;
    private readonly ConcurrentBag<long> _dirty = new();
    private readonly int _clusterBytes;

    public DirectoryScanner(NodeStore store, ScanStats stats)
    {
        _store = store;
        _stats = stats;
        _clusterBytes = Math.Max(512, store.ClusterBytes);
    }

    public List<long> DrainDirty()
    {
        var list = new List<long>();
        while (_dirty.TryTake(out long id)) list.Add(id);
        // Deduplicate; hot ancestors (the root above all) appear on every roll-up.
        return list.Distinct().Take(4000).ToList();
    }

    public void Run(string rootPath, CancellationToken ct)
    {
        long rootId = _store.CreateRoot(rootPath.TrimEnd('\\'));

        var queue = new ConcurrentQueue<(long Id, string Path)>();
        queue.Enqueue((rootId, rootPath.TrimEnd('\\')));

        int workers = Math.Clamp(Environment.ProcessorCount, 2, 16);
        int active = 0;
        var idle = new ManualResetEventSlim(false);
        var threads = new Thread[workers];

        for (int i = 0; i < workers; i++)
        {
            threads[i] = new Thread(() => Worker(queue, ref active, idle, ct), 512 * 1024)
            {
                IsBackground = true,
                Name = $"m2m-scan-{i}",
                // Below normal so a scan never makes the machine feel slow. The
                // user did not ask us to compete with their foreground work.
                Priority = ThreadPriority.BelowNormal,
            };
            threads[i].Start();
        }

        foreach (var t in threads) t.Join();
    }

    private void Worker(ConcurrentQueue<(long Id, string Path)> queue, ref int active,
                        ManualResetEventSlim idle, CancellationToken ct)
    {
        var spin = new SpinWait();
        while (true)
        {
            if (ct.IsCancellationRequested) return;

            if (queue.TryDequeue(out var item))
            {
                Interlocked.Increment(ref active);
                try { ScanDirectory(item.Id, item.Path, queue, ct); }
                finally { Interlocked.Decrement(ref active); }
                spin.Reset();
                continue;
            }

            // Queue empty. If nobody is producing, the scan is done. Cancellation
            // must stop the work, not hide it -- so we poll the token here too.
            if (Volatile.Read(ref active) == 0 && queue.IsEmpty) return;

            if (spin.NextSpinWillYield) Thread.Sleep(1); else spin.SpinOnce();
        }
    }

    private void ScanDirectory(long dirId, string dirPath, ConcurrentQueue<(long, string)> queue, CancellationToken ct)
    {
        long localAlloc = 0, localLogical = 0, localFiles = 0;

        // \\?\ prefix lifts MAX_PATH. Applied here rather than at the call site so
        // deep trees (node_modules, anyone) do not silently truncate.
        string search = Prefixed(dirPath) + "\\*";

        var handle = Win32.FindFirstFileEx(
            search,
            Win32.FINDEX_INFO_LEVELS.FindExInfoBasic,
            out var find,
            Win32.FINDEX_SEARCH_OPS.FindExSearchNameMatch,
            IntPtr.Zero,
            Win32.FIND_FIRST_EX_LARGE_FETCH);

        if (handle.IsInvalid)
        {
            int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            if (err is Win32.ERROR_ACCESS_DENIED)
            {
                _store.MarkDenied(dirId);
                Interlocked.Increment(ref _stats.Denied);
            }
            Interlocked.Increment(ref _stats.Dirs);
            return;
        }

        using (handle)
        {
            do
            {
                if (ct.IsCancellationRequested) return;

                string name = find.cFileName;
                if (name is "." or "..") continue;

                bool isDir = (find.dwFileAttributes & Win32.FILE_ATTRIBUTE_DIRECTORY) != 0;
                bool isReparse = (find.dwFileAttributes & Win32.FILE_ATTRIBUTE_REPARSE_POINT) != 0;

                // Reparse points are recorded but never traversed. Following them
                // double-counts (a junction to C:\Users under C:\Documents and
                // Settings) and can loop forever. This is the single most common
                // source of wrong totals in naive disk tools.
                if (isReparse)
                {
                    _store.Add(name, dirId, isDir, 0, 0, ToFileTime(find.ftLastWriteTime), reparse: true);
                    continue;
                }

                if (isDir)
                {
                    long childId = _store.Add(name, dirId, true, 0, 0, ToFileTime(find.ftLastWriteTime));
                    queue.Enqueue((childId, dirPath + "\\" + name));
                }
                else
                {
                    long logical = ((long)find.nFileSizeHigh << 32) | find.nFileSizeLow;
                    long alloc = AllocationOf(dirPath, name, find.dwFileAttributes, logical);

                    _store.Add(name, dirId, false, alloc, logical, ToFileTime(find.ftLastWriteTime));
                    localAlloc += alloc;
                    localLogical += logical;
                    localFiles++;
                }
            }
            while (Win32.FindNextFile(handle, out find));
        }

        Interlocked.Add(ref _stats.Files, localFiles);
        Interlocked.Add(ref _stats.Bytes, localAlloc);
        Interlocked.Increment(ref _stats.Dirs);
        Volatile.Write(ref _stats.CurrentPath, dirPath);

        if (localAlloc > 0 || localFiles > 0)
        {
            var touched = new List<long>(8);
            _store.RollUp(dirId, localAlloc, localLogical, localFiles, touched);
            foreach (var id in touched) _dirty.Add(id);
        }
        else
        {
            _dirty.Add(dirId);
        }
    }

    /// <summary>
    /// "Sizes accurate to actual on-disk allocation."
    ///
    /// For an ordinary file that is the logical length rounded up to the cluster
    /// size -- computed arithmetically, no syscall. Compressed and sparse files
    /// break that relationship, so those (and only those) get a
    /// GetCompressedFileSizeW call, which returns the real allocated bytes.
    ///
    /// A zero-length file occupies zero clusters on NTFS: it is resident inside
    /// its MFT record. Rounding it up to one cluster would inflate a tree with
    /// many empty files by gigabytes.
    /// </summary>
    private long AllocationOf(string dirPath, string name, uint attributes, long logical)
    {
        bool odd = (attributes & (Win32.FILE_ATTRIBUTE_COMPRESSED | Win32.FILE_ATTRIBUTE_SPARSE_FILE)) != 0;
        if (odd)
        {
            uint low = Win32.GetCompressedFileSize(Prefixed(dirPath) + "\\" + name, out uint high);
            if (low != 0xFFFFFFFF || System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 0)
                return ((long)high << 32) | low;
            // Fall through to the arithmetic estimate if the call failed.
        }

        if (logical == 0) return 0;
        long clusters = (logical + _clusterBytes - 1) / _clusterBytes;
        return clusters * _clusterBytes;
    }

    private static string Prefixed(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    private static long ToFileTime(System.Runtime.InteropServices.ComTypes.FILETIME ft)
        => ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
}
