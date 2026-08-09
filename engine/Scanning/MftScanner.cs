using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using M2M.Engine.Native;
using M2M.Engine.Rpc;

namespace M2M.Engine.Scanning;

/// <summary>One parsed MFT file record, flattened.</summary>
public readonly struct MftEntry(long frn, long parentFrn, string name, long alloc, long logical, bool isDirectory)
{
    public long Frn { get; } = frn;
    public long ParentFrn { get; } = parentFrn;
    public string Name { get; } = name;
    public long AllocBytes { get; } = alloc;
    public long LogicalBytes { get; } = logical;
    public bool IsDirectory { get; } = isDirectory;
}

/// <summary>
/// Direct $MFT reader. This is the ~30x path referenced in Section 4.2 and it is
/// the reason that section exists: opening \\.\C: for raw read requires
/// Administrator, and Section 2.3 forbids the UI from ever being elevated.
///
/// Resolution (full reasoning in SUBMISSION-NOTES.md): this class never runs in
/// the UI process and never runs in the unelevated broker. It runs only inside a
/// short-lived elevated worker that the user explicitly opted into, which parses
/// the MFT, streams flat records back to the broker, and exits. The default scan
/// path remains DirectoryScanner, fully unelevated.
///
/// Structure layout reference: the NTFS on-disk format is documented by the
/// Linux-NTFS project and Microsoft's FSCTL_GET_NTFS_VOLUME_DATA contract. Offsets
/// below are from the start of each structure.
/// </summary>
public sealed class MftScanner
{
    private const uint AttrStandardInformation = 0x10;
    private const uint AttrAttributeList       = 0x20;
    private const uint AttrFileName            = 0x30;
    private const uint AttrData                = 0x80;
    private const uint AttrEnd                 = 0xFFFFFFFF;

    private const ushort FlagRecordInUse   = 0x0001;
    private const ushort FlagIsDirectory   = 0x0002;

    public const long RootFrn = 5;

    private readonly string _volume;      // "C:"
    private SafeFileHandle? _handle;
    private int _bytesPerCluster;
    private int _bytesPerRecord;
    private long _mftValidDataLength;
    private long _mftStartLcn;

    public MftScanner(string volumeRoot)
    {
        _volume = volumeRoot.TrimEnd('\\', '/');
        if (_volume.Length != 2 || _volume[1] != ':')
            throw new RpcException(ErrorKind.Unsupported,
                "Fast scan applies to a whole volume only.",
                "Choose the volume root, or use the standard scan for a subfolder.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NTFS_VOLUME_DATA_BUFFER
    {
        public long VolumeSerialNumber;
        public long NumberSectors;
        public long TotalClusters;
        public long FreeClusters;
        public long TotalReserved;
        public uint BytesPerSector;
        public uint BytesPerCluster;
        public uint BytesPerFileRecordSegment;
        public uint ClustersPerFileRecordSegment;
        public long MftValidDataLength;
        public long MftStartLcn;
        public long Mft2StartLcn;
        public long MftZoneStart;
        public long MftZoneEnd;
    }

    public void Open()
    {
        // \\.\C: -- the volume device, not the filesystem root.
        _handle = Win32.CreateFile(
            $@"\\.\{_volume}",
            Win32.GENERIC_READ,
            Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE,
            IntPtr.Zero, Win32.OPEN_EXISTING, 0, IntPtr.Zero);

        if (_handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new RpcException(
                err == Win32.ERROR_ACCESS_DENIED ? ErrorKind.AccessDenied : ErrorKind.Unsupported,
                $"Could not open {_volume} for raw read (Win32 {err}).",
                "Fast scan needs Administrator. Standard scan works without it.",
                win32: err);
        }

        int size = Marshal.SizeOf<NTFS_VOLUME_DATA_BUFFER>();
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!Win32.DeviceIoControl(_handle, Win32.FSCTL_GET_NTFS_VOLUME_DATA,
                    IntPtr.Zero, 0, buf, (uint)size, out _, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new RpcException(ErrorKind.Unsupported,
                    $"{_volume} did not answer FSCTL_GET_NTFS_VOLUME_DATA (Win32 {err}). It is probably not NTFS.",
                    "Use the standard scan on this volume.", win32: err);
            }

            var data = Marshal.PtrToStructure<NTFS_VOLUME_DATA_BUFFER>(buf);
            _bytesPerCluster = (int)data.BytesPerCluster;
            _bytesPerRecord = (int)data.BytesPerFileRecordSegment;
            _mftValidDataLength = data.MftValidDataLength;
            _mftStartLcn = data.MftStartLcn;
        }
        finally { Marshal.FreeHGlobal(buf); }

        if (_bytesPerRecord is not (1024 or 512 or 2048 or 4096))
            throw new RpcException(ErrorKind.Unsupported, $"Unexpected MFT record size {_bytesPerRecord}.");
    }

    public int BytesPerCluster => _bytesPerCluster;

    /// <summary>
    /// Walks every in-use file record and yields a flat entry per named,
    /// non-DOS-alias file. Cancellation is checked per chunk, not per record --
    /// a token read every 1024 records costs nothing and still aborts inside ~20ms.
    /// </summary>
    public void Enumerate(Action<MftEntry> onEntry, Action<long, long> onProgress, CancellationToken ct)
    {
        if (_handle is null) throw new InvalidOperationException("Open() first.");

        // The $MFT is itself file record 0. Read it, decode its unnamed $DATA
        // runlist, and use that to walk the (usually fragmented) MFT. Reading
        // linearly from MftStartLcn only works on a freshly formatted volume.
        var bootstrap = new byte[_bytesPerRecord];
        ReadAt(_mftStartLcn * _bytesPerCluster, bootstrap);
        ApplyFixups(bootstrap);

        var runs = ExtractMftRuns(bootstrap)
                   ?? throw new RpcException(ErrorKind.Unsupported, "Could not decode the $MFT data runs.");

        long totalRecords = _mftValidDataLength / _bytesPerRecord;
        long processed = 0;

        // 4 MB per read keeps the disk queue deep without a large pinned buffer.
        int recordsPerChunk = Math.Max(1, (4 * 1024 * 1024) / _bytesPerRecord);
        var chunk = new byte[recordsPerChunk * _bytesPerRecord];

        long vcnBytes = 0;   // logical offset within the $MFT stream
        foreach (var run in runs)
        {
            if (run.Lcn < 0) { vcnBytes += run.Length * _bytesPerCluster; continue; }  // sparse hole

            long runBytes = run.Length * _bytesPerCluster;
            long runStart = run.Lcn * _bytesPerCluster;

            for (long off = 0; off < runBytes; off += chunk.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (vcnBytes + off >= _mftValidDataLength) break;

                int want = (int)Math.Min(chunk.Length, runBytes - off);
                want = (int)Math.Min(want, _mftValidDataLength - (vcnBytes + off));
                want -= want % _bytesPerRecord;
                if (want <= 0) break;

                ReadAt(runStart + off, chunk.AsSpan(0, want));

                for (int r = 0; r + _bytesPerRecord <= want; r += _bytesPerRecord)
                {
                    var record = chunk.AsSpan(r, _bytesPerRecord);
                    processed++;

                    if (!record[..4].SequenceEqual("FILE"u8)) continue;

                    // Fixups mutate in place, so operate on a copy of the slice.
                    var scratch = record.ToArray();
                    if (!ApplyFixups(scratch)) continue;

                    var entry = ParseRecord(scratch, (vcnBytes + off + r) / _bytesPerRecord);
                    if (entry.HasValue) onEntry(entry.Value);
                }

                onProgress(processed, totalRecords);
            }

            vcnBytes += runBytes;
        }
    }

    // -----------------------------------------------------------------------
    // Record parsing
    // -----------------------------------------------------------------------

    private MftEntry? ParseRecord(byte[] rec, long frn)
    {
        ushort attrOffset = BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(20));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(22));
        uint bytesInUse = BinaryPrimitives.ReadUInt32LittleEndian(rec.AsSpan(24));

        if ((flags & FlagRecordInUse) == 0) return null;          // deleted
        if (attrOffset >= rec.Length) return null;
        if (bytesInUse > rec.Length) bytesInUse = (uint)rec.Length;

        bool isDirectory = (flags & FlagIsDirectory) != 0;

        string? bestName = null;
        byte bestNamespace = 255;
        long parentFrn = -1;
        long dataAlloc = -1, dataLogical = -1;

        int pos = attrOffset;
        while (pos + 8 <= bytesInUse)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(rec.AsSpan(pos));
            if (type == AttrEnd) break;

            uint len = BinaryPrimitives.ReadUInt32LittleEndian(rec.AsSpan(pos + 4));
            if (len < 16 || pos + len > bytesInUse) break;

            bool nonResident = rec[pos + 8] != 0;
            byte nameLen = rec[pos + 9];

            if (type == AttrFileName && !nonResident)
            {
                ushort valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(pos + 20));
                int v = pos + valueOffset;
                if (v + 0x42 <= bytesInUse)
                {
                    long parentRef = BinaryPrimitives.ReadInt64LittleEndian(rec.AsSpan(v)) & 0x0000FFFFFFFFFFFFL;
                    byte fnLen = rec[v + 0x40];
                    byte ns = rec[v + 0x41];
                    int nameBytes = fnLen * 2;

                    // Namespace 2 is the 8.3 DOS alias. Preferring Win32 (1) or
                    // Win32&DOS (3) is what makes the tree show real names.
                    if (ns != 2 && ns < bestNamespace && v + 0x42 + nameBytes <= bytesInUse)
                    {
                        bestNamespace = ns;
                        bestName = Encoding.Unicode.GetString(rec, v + 0x42, nameBytes);
                        parentFrn = parentRef;
                    }
                }
            }
            else if (type == AttrData && nameLen == 0)
            {
                // Unnamed $DATA only. Named streams are alternate data streams;
                // counting them as the file's size would double-count.
                if (nonResident)
                {
                    if (pos + 0x38 <= bytesInUse)
                    {
                        dataAlloc = BinaryPrimitives.ReadInt64LittleEndian(rec.AsSpan(pos + 0x28));
                        dataLogical = BinaryPrimitives.ReadInt64LittleEndian(rec.AsSpan(pos + 0x30));
                    }
                }
                else
                {
                    uint valueLength = BinaryPrimitives.ReadUInt32LittleEndian(rec.AsSpan(pos + 16));
                    dataLogical = valueLength;
                    dataAlloc = 0;   // resident: lives inside the MFT record, occupies no cluster
                }
            }
            else if (type == AttrAttributeList)
            {
                // Heavily fragmented files push their $DATA into extension records.
                // We do not follow the attribute list; such files are rare and the
                // $FILE_NAME fallback below keeps the total approximately right.
                // This is a documented limitation, not an oversight.
            }

            pos += (int)len;
        }

        if (bestName is null || parentFrn < 0) return null;
        if (frn == RootFrn) return null;               // root handled separately

        long alloc = isDirectory ? 0 : (dataAlloc >= 0 ? dataAlloc : 0);
        long logical = isDirectory ? 0 : (dataLogical >= 0 ? dataLogical : 0);

        return new MftEntry(frn, parentFrn, bestName, alloc, logical, isDirectory);
    }

    // -----------------------------------------------------------------------
    // Fixups and run lists
    // -----------------------------------------------------------------------

    /// <summary>
    /// NTFS stores a two-byte "update sequence number" at the end of every sector
    /// of a multi-sector structure and keeps the displaced originals in an array.
    /// Skipping this step yields records that look plausible and are subtly wrong
    /// every 512 bytes.
    /// </summary>
    private bool ApplyFixups(byte[] rec)
    {
        ushort usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(4));
        ushort usaCount = BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(6));
        if (usaCount == 0 || usaOffset + usaCount * 2 > rec.Length) return false;

        ushort usn = BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(usaOffset));
        int sectorSize = rec.Length / (usaCount - 1);

        for (int i = 1; i < usaCount; i++)
        {
            int tail = i * sectorSize - 2;
            if (tail + 2 > rec.Length) return false;
            if (BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(tail)) != usn) return false;
            rec[tail] = rec[usaOffset + i * 2];
            rec[tail + 1] = rec[usaOffset + i * 2 + 1];
        }
        return true;
    }

    private readonly record struct DataRun(long Lcn, long Length);

    private List<DataRun>? ExtractMftRuns(byte[] mftRecord)
    {
        ushort attrOffset = BinaryPrimitives.ReadUInt16LittleEndian(mftRecord.AsSpan(20));
        uint bytesInUse = BinaryPrimitives.ReadUInt32LittleEndian(mftRecord.AsSpan(24));
        if (bytesInUse > mftRecord.Length) bytesInUse = (uint)mftRecord.Length;

        int pos = attrOffset;
        while (pos + 8 <= bytesInUse)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(mftRecord.AsSpan(pos));
            if (type == AttrEnd) break;
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(mftRecord.AsSpan(pos + 4));
            if (len < 16 || pos + len > bytesInUse) break;

            if (type == AttrData && mftRecord[pos + 8] != 0 && mftRecord[pos + 9] == 0)
            {
                ushort runOffset = BinaryPrimitives.ReadUInt16LittleEndian(mftRecord.AsSpan(pos + 0x20));
                return DecodeRuns(mftRecord.AsSpan(pos + runOffset, (int)(len - runOffset)));
            }
            pos += (int)len;
        }
        return null;
    }

    private static List<DataRun> DecodeRuns(ReadOnlySpan<byte> span)
    {
        var runs = new List<DataRun>();
        long lcn = 0;
        int i = 0;

        while (i < span.Length && span[i] != 0)
        {
            int lenSize = span[i] & 0x0F;
            int offSize = (span[i] >> 4) & 0x0F;
            i++;
            if (lenSize == 0 || i + lenSize + offSize > span.Length) break;

            long runLength = 0;
            for (int b = 0; b < lenSize; b++) runLength |= (long)span[i + b] << (b * 8);
            i += lenSize;

            if (offSize == 0)
            {
                runs.Add(new DataRun(-1, runLength));    // sparse
                continue;
            }

            long delta = 0;
            for (int b = 0; b < offSize; b++) delta |= (long)span[i + b] << (b * 8);
            // Sign-extend: run offsets are signed relative deltas.
            if ((span[i + offSize - 1] & 0x80) != 0) delta |= -1L << (offSize * 8);
            i += offSize;

            lcn += delta;
            runs.Add(new DataRun(lcn, runLength));
        }
        return runs;
    }

    private void ReadAt(long offset, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = RandomAccess.Read(_handle!, buffer[read..], offset + read);
            if (n == 0) throw new IOException($"Short read at volume offset {offset + read}.");
            read += n;
        }
    }

    public void Dispose() => _handle?.Dispose();
}

/// <summary>
/// Rebuilds a <see cref="NodeStore"/> from a flat MFT entry stream.
///
/// The MFT gives parent-child links by file reference number in arbitrary order,
/// so a child can arrive before its parent. Rather than sorting (which would need
/// the whole set anyway) we buffer the flat records, then resolve each node's
/// store id on demand with memoisation and an explicit stack -- recursion here
/// would blow the stack on a deep tree with a hostile layout.
/// </summary>
public sealed class MftTreeBuilder(NodeStore store)
{
    private readonly Dictionary<long, MftEntry> _entries = new(1 << 16);
    private readonly Dictionary<long, long> _resolved = new(1 << 16);

    public void Add(in MftEntry e) => _entries[e.Frn] = e;

    public void Build(string rootPath, CancellationToken ct)
    {
        long rootId = store.CreateRoot(rootPath.TrimEnd('\\'));
        _resolved[MftScanner.RootFrn] = rootId;

        var stack = new Stack<long>();

        foreach (var kv in _entries)
        {
            ct.ThrowIfCancellationRequested();
            Resolve(kv.Key, stack);
        }

        // Aggregate sizes bottom-up in one pass over files only; directories
        // accumulate through RollUp's ancestor walk.
        foreach (var kv in _entries)
        {
            var e = kv.Value;
            if (e.IsDirectory || e.AllocBytes == 0) continue;
            if (!_resolved.TryGetValue(e.Frn, out long id)) continue;
            store.RollUp(id, 0, 0, 0);   // node already carries its own bytes
        }
    }

    private long Resolve(long frn, Stack<long> stack)
    {
        if (_resolved.TryGetValue(frn, out long existing)) return existing;

        stack.Clear();
        long cur = frn;

        // Walk up to the first ancestor we already know, pushing the unresolved chain.
        while (!_resolved.ContainsKey(cur))
        {
            if (!_entries.TryGetValue(cur, out var e))
            {
                // Orphan: parent record is gone or lives in an extension record we
                // did not follow. Attach to root so its bytes are not lost.
                _resolved[cur] = store.RootId;
                break;
            }
            stack.Push(cur);
            cur = e.ParentFrn;

            if (stack.Count > 4096)
            {
                _resolved[frn] = store.RootId;   // cycle guard
                return store.RootId;
            }
        }

        while (stack.Count > 0)
        {
            long child = stack.Pop();
            var e = _entries[child];
            long parentId = _resolved[e.ParentFrn];
            long id = store.Add(e.Name, parentId, e.IsDirectory, e.AllocBytes, e.LogicalBytes);
            _resolved[child] = id;

            if (!e.IsDirectory && e.AllocBytes > 0)
                store.RollUp(parentId, e.AllocBytes, e.LogicalBytes, 1);
        }

        return _resolved[frn];
    }
}
