using System.Runtime.CompilerServices;
using M2M.Engine.Rpc;

namespace M2M.Engine.Scanning;

/// <summary>
/// The complete scanned tree lives here, in the engine, for the lifetime of the
/// scan. The UI never receives it.
///
/// Layout: struct-of-arrays over parallel <see cref="List{T}"/> buffers indexed by
/// node id. A 1M-file volume costs roughly 1M * (8+8+8+4+4+4+1) plus the name
/// strings -- about 40-60 MB, which is acceptable. The alternative (a class per
/// node) would be 1M object headers and a GC that walks them; under NativeAOT's
/// server GC that is the difference between a scan that stays responsive and one
/// that stalls in gen2.
///
/// Children are kept as a linked list (firstChild / nextSibling) rather than a
/// List-per-directory: it avoids a million tiny list allocations and lets a
/// worker append under a single lock without resizing anything.
/// </summary>
public sealed class NodeStore
{
    private const int InitialCapacity = 1 << 16;

    private readonly object _growLock = new();

    private string[] _name = new string[InitialCapacity];
    private long[] _parent = new long[InitialCapacity];
    private long[] _firstChild = new long[InitialCapacity];
    private long[] _nextSibling = new long[InitialCapacity];
    private long[] _lastChild = new long[InitialCapacity];
    private long[] _allocBytes = new long[InitialCapacity];       // own + subtree, on-disk
    private long[] _logicalBytes = new long[InitialCapacity];
    private long[] _fileCount = new long[InitialCapacity];
    private int[] _childCount = new int[InitialCapacity];
    private long[] _modified = new long[InitialCapacity];         // FILETIME ticks
    private byte[] _flags = new byte[InitialCapacity];

    private const byte FlagDirectory = 1;
    private const byte FlagDenied = 2;
    private const byte FlagReparse = 4;

    private int _count;

    /// <summary>Per-node spin lock striping. 1024 stripes is enough contention relief for 16 workers.</summary>
    private readonly object[] _stripes = CreateStripes(1024);

    public string ScanId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string RootPath { get; private set; } = "";
    public long RootId { get; private set; } = -1;
    public int ClusterBytes { get; set; } = 4096;

    private static object[] CreateStripes(int n)
    {
        var a = new object[n];
        for (int i = 0; i < n; i++) a[i] = new object();
        return a;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private object StripeFor(long id) => _stripes[(int)(id & 1023)];

    public int Count => Volatile.Read(ref _count);

    public long CreateRoot(string path)
    {
        RootPath = path;
        RootId = Add(path, -1, isDirectory: true);
        return RootId;
    }

    public long Add(string name, long parent, bool isDirectory, long alloc = 0, long logical = 0,
                    long modified = 0, bool denied = false, bool reparse = false)
    {
        long id;
        lock (_growLock)
        {
            if (_count == _name.Length) Grow();
            id = _count++;
        }

        _name[id] = name;
        _parent[id] = parent;
        _firstChild[id] = -1;
        _nextSibling[id] = -1;
        _lastChild[id] = -1;
        _allocBytes[id] = alloc;
        _logicalBytes[id] = logical;
        _fileCount[id] = isDirectory ? 0 : 1;
        _childCount[id] = 0;
        _modified[id] = modified;

        byte f = 0;
        if (isDirectory) f |= FlagDirectory;
        if (denied) f |= FlagDenied;
        if (reparse) f |= FlagReparse;
        _flags[id] = f;

        if (parent >= 0) Link(parent, id);
        return id;
    }

    private void Link(long parent, long child)
    {
        lock (StripeFor(parent))
        {
            if (_firstChild[parent] < 0) _firstChild[parent] = child;
            else _nextSibling[_lastChild[parent]] = child;
            _lastChild[parent] = child;
            _childCount[parent]++;
        }
    }

    private void Grow()
    {
        int n = _name.Length * 2;
        Array.Resize(ref _name, n);
        Array.Resize(ref _parent, n);
        Array.Resize(ref _firstChild, n);
        Array.Resize(ref _nextSibling, n);
        Array.Resize(ref _lastChild, n);
        Array.Resize(ref _allocBytes, n);
        Array.Resize(ref _logicalBytes, n);
        Array.Resize(ref _fileCount, n);
        Array.Resize(ref _childCount, n);
        Array.Resize(ref _modified, n);
        Array.Resize(ref _flags, n);
    }

    /// <summary>
    /// Rolls a completed directory's own totals up the ancestor chain. Called once
    /// per directory when its enumeration finishes, so each node's aggregate is
    /// correct-so-far at every instant -- which is exactly what progressive
    /// rendering needs. Returns the ancestors touched so the scanner can report
    /// them as dirty.
    /// </summary>
    public void RollUp(long from, long alloc, long logical, long files, List<long>? touched = null)
    {
        long cur = _parent[from];
        while (cur >= 0)
        {
            lock (StripeFor(cur))
            {
                _allocBytes[cur] += alloc;
                _logicalBytes[cur] += logical;
                _fileCount[cur] += files;
            }
            touched?.Add(cur);
            cur = _parent[cur];
        }

        lock (StripeFor(from))
        {
            _allocBytes[from] += alloc;
            _logicalBytes[from] += logical;
            _fileCount[from] += files;
        }
        touched?.Add(from);
    }

    public void MarkDenied(long id) { lock (StripeFor(id)) _flags[id] |= FlagDenied; }

    public bool IsDirectory(long id) => (_flags[id] & FlagDirectory) != 0;
    public string NameOf(long id) => _name[id];
    public long ParentOf(long id) => _parent[id];
    public long AllocOf(long id) => Volatile.Read(ref _allocBytes[id]);

    public bool Exists(long id) => id >= 0 && id < Count;

    public string PathOf(long id)
    {
        if (!Exists(id)) throw new RpcException(ErrorKind.NotFound, $"Node {id} is not in scan {ScanId}.");
        var parts = new List<string>(16);
        long cur = id;
        while (cur > 0)
        {
            parts.Add(_name[cur]);
            cur = _parent[cur];
        }
        parts.Add(RootPath.TrimEnd('\\'));
        parts.Reverse();
        return string.Join('\\', parts);
    }

    public List<NodeDto> Breadcrumb(long id)
    {
        var chain = new List<long>();
        long cur = id;
        while (cur >= 0) { chain.Add(cur); cur = _parent[cur]; }
        chain.Reverse();
        return chain.Select(ToDto).ToList();
    }

    public NodeDto ToDto(long id) => new()
    {
        Id = id,
        Name = id == RootId ? RootPath : _name[id],
        IsDirectory = IsDirectory(id),
        AllocBytes = Volatile.Read(ref _allocBytes[id]),
        LogicalBytes = Volatile.Read(ref _logicalBytes[id]),
        ChildCount = Volatile.Read(ref _childCount[id]),
        FileCount = Volatile.Read(ref _fileCount[id]),
        Category = FileCategory.For(_name[id], IsDirectory(id)),
        Denied = (_flags[id] & FlagDenied) != 0,
        ModifiedUtc = _modified[id] > 0 ? DateTime.FromFileTimeUtc(_modified[id]).ToString("O") : null,
    };

    /// <summary>
    /// The paging primitive. Materialises only the requested window.
    ///
    /// Cost note: sorting a directory's children is O(k log k) in the number of
    /// children of THAT directory, not of the tree. Even pathological folders
    /// (100k siblings) sort in a few milliseconds, and the result is then sliced.
    /// This is the whole reason the tree can stay engine-side.
    /// </summary>
    public ChildrenResult Children(long nodeId, int offset, int limit, string sort, double tailFraction)
    {
        if (!Exists(nodeId)) throw new RpcException(ErrorKind.NotFound, $"Node {nodeId} not found.");
        if (limit is < 1 or > 2000) limit = 200;
        if (offset < 0) offset = 0;

        var ids = new List<long>(Math.Max(16, Volatile.Read(ref _childCount[nodeId])));
        lock (StripeFor(nodeId))
        {
            for (long c = _firstChild[nodeId]; c >= 0; c = _nextSibling[c]) ids.Add(c);
        }

        Comparison<long> cmp = sort switch
        {
            "name"  => (a, b) => string.Compare(_name[a], _name[b], StringComparison.OrdinalIgnoreCase),
            "count" => (a, b) => Volatile.Read(ref _fileCount[b]).CompareTo(Volatile.Read(ref _fileCount[a])),
            _       => (a, b) => Volatile.Read(ref _allocBytes[b]).CompareTo(Volatile.Read(ref _allocBytes[a])),
        };
        ids.Sort(cmp);

        var items = new List<NodeDto>(Math.Min(limit, ids.Count));
        int total = ids.Count;

        // Tail collapsing: a treemap tile smaller than a few pixels is noise. The
        // engine folds them into one synthetic "N smaller items" node so the UI
        // renders a clean canvas and the byte total still adds up.
        if (tailFraction > 0 && offset == 0)
        {
            long parentAlloc = Math.Max(1, Volatile.Read(ref _allocBytes[nodeId]));
            long cutoff = (long)(parentAlloc * tailFraction);
            long tailBytes = 0, tailFiles = 0;
            int tailCount = 0;
            foreach (var id in ids)
            {
                long a = Volatile.Read(ref _allocBytes[id]);
                if (a >= cutoff && items.Count < limit) { items.Add(ToDto(id)); }
                else { tailBytes += a; tailFiles += Volatile.Read(ref _fileCount[id]); tailCount++; }
            }
            if (tailCount > 0)
            {
                items.Add(new NodeDto
                {
                    Id = -1,
                    Name = tailCount == 1 ? "1 smaller item" : $"{tailCount:N0} smaller items",
                    IsDirectory = false,
                    AllocBytes = tailBytes,
                    LogicalBytes = tailBytes,
                    FileCount = tailFiles,
                    Category = "aggregate",
                    Synthetic = true,
                });
            }
        }
        else
        {
            for (int i = offset; i < ids.Count && items.Count < limit; i++) items.Add(ToDto(ids[i]));
        }

        return new ChildrenResult
        {
            ScanId = ScanId,
            NodeId = nodeId,
            Path = PathOf(nodeId),
            TotalChildren = total,
            Offset = offset,
            Complete = offset + items.Count >= total,
            Items = items,
        };
    }
}

/// <summary>
/// Extension-to-bucket mapping used only for treemap colour. Kept as a table
/// rather than a switch so adding a bucket is a data edit.
/// </summary>
public static class FileCategory
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"]="image", [".jpeg"]="image", [".png"]="image", [".gif"]="image", [".heic"]="image",
        [".webp"]="image", [".bmp"]="image", [".tiff"]="image", [".raw"]="image", [".svg"]="image",
        [".mp4"]="video", [".mkv"]="video", [".mov"]="video", [".avi"]="video", [".webm"]="video", [".wmv"]="video",
        [".mp3"]="audio", [".flac"]="audio", [".wav"]="audio", [".m4a"]="audio", [".aac"]="audio", [".ogg"]="audio",
        [".pdf"]="document", [".doc"]="document", [".docx"]="document", [".xls"]="document", [".xlsx"]="document",
        [".ppt"]="document", [".pptx"]="document", [".txt"]="document", [".md"]="document", [".epub"]="document",
        [".zip"]="archive", [".rar"]="archive", [".7z"]="archive", [".tar"]="archive", [".gz"]="archive", [".iso"]="archive",
        [".exe"]="binary", [".dll"]="binary", [".sys"]="binary", [".msi"]="binary", [".cab"]="binary", [".pdb"]="binary",
        [".dart"]="code", [".cs"]="code", [".js"]="code", [".ts"]="code", [".py"]="code", [".java"]="code",
        [".kt"]="code", [".cpp"]="code", [".h"]="code", [".json"]="code", [".xml"]="code", [".yaml"]="code",
        [".vhd"]="vm", [".vhdx"]="vm", [".vmdk"]="vm", [".vdi"]="vm",
        [".tmp"]="temp", [".log"]="temp", [".bak"]="temp", [".cache"]="temp", [".dmp"]="temp",
    };

    public static string For(string name, bool isDirectory)
    {
        if (isDirectory) return "folder";
        int dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1) return "other";
        return Map.TryGetValue(name[dot..], out var c) ? c : "other";
    }
}
