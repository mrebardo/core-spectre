using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace CoreSpectre.Services;

[Flags]
internal enum DiskEntryFlags : byte
{
    None = 0,
    Directory = 1,
    Excluded = 2,
    Incomplete = 4,
    UnknownAllocation = 8,
    HardLinkCounted = 16,
    IncompleteListing = 32
}

internal readonly record struct DiskScanEntry(int Id, int ParentId, string Name, long LogicalBytes,
    long AllocatedBytes, long FileCount, DiskEntryFlags Flags)
{
    [JsonIgnore]
    public bool IsDirectory => (Flags & DiskEntryFlags.Directory) != 0;
}

internal sealed record DiskScanSummary(string Root, uint VolumeSerial, DateTimeOffset CapturedUtc,
    long SkippedEntries, long UnknownAllocations);

internal readonly record struct DiskLiveEntry(string Name, long LogicalBytes, long AllocatedBytes, long FileCount, bool IsDirectory, bool IsDone);

internal readonly record struct DiskScanProgress(long Directories, long Files, long ScannedBytes = 0, long TotalExpectedBytes = 0, DiskLiveEntry[]? LiveEntries = null);

internal sealed class DiskScanIndex
{
    private readonly DiskScanEntry[] _entries;
    private readonly int[] _firstChild;
    private readonly int[] _nextSibling;

    public DiskScanIndex(DiskScanSummary summary, List<DiskScanEntry> entries)
    {
        Summary = summary;
        _entries = new DiskScanEntry[entries.Count];
        _firstChild = new int[entries.Count];
        _nextSibling = new int[entries.Count];
        Array.Fill(_firstChild, -1);
        Array.Fill(_nextSibling, -1);
        foreach (var entry in entries)
        {
            if ((uint)entry.Id >= entries.Count || _entries[entry.Id].Name != null || string.IsNullOrEmpty(entry.Name) ||
                entry.LogicalBytes < 0 || entry.AllocatedBytes < 0 || entry.FileCount < 0)
                throw new InvalidDataException("Invalid disk scan entry.");
            _entries[entry.Id] = entry;
        }

        if (_entries.Length == 0 || !_entries[0].IsDirectory || _entries[0].ParentId != -1 ||
            !string.Equals(_entries[0].Name, summary.Root, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid disk scan root.");

        for (int id = _entries.Length - 1; id > 0; id--)
        {
            var entry = _entries[id];
            int parent = entry.ParentId;
            if ((uint)parent >= id || !_entries[parent].IsDirectory || entry.Name is "." or ".." ||
                entry.Name.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
                throw new InvalidDataException("Invalid disk scan hierarchy.");
            _nextSibling[id] = _firstChild[parent];
            _firstChild[parent] = id;
        }
    }

    public DiskScanSummary Summary { get; }
    public int Count => _entries.Length;
    public DiskScanEntry this[int id] => _entries[id];
    public bool HasChildren(int id) => _firstChild[id] >= 0;

    public IEnumerable<int> Children(int id)
    {
        for (int child = _firstChild[id]; child >= 0; child = _nextSibling[child])
            yield return child;
    }

    public string RelativePath(int id)
    {
        if (id == 0) return "";
        var parts = new Stack<string>();
        while (id != 0)
        {
            parts.Push(_entries[id].Name);
            id = _entries[id].ParentId;
        }
        return string.Join('\\', parts);
    }

    public string FullPath(int id) => Path.Combine(Summary.Root, RelativePath(id));
}

internal static class DiskAnalysisService
{
    private const int FileCompressionInfo = 8;
    private const int FileAttributeTagInfo = 9;
    private const int FileIdBothDirectoryInfo = 10;
    private const int FileFullDirectoryInfo = 14;
    private const int ErrorNoMoreFiles = 18;
    private const uint ListDirectory = 1;
    private const uint ReadAttributes = 0x80;
    private const uint NoFollow = 0x00200000 | 0x02000000; // OPEN_REPARSE_POINT | BACKUP_SEMANTICS
    private const FileAttributes ExcludedAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline |
        (FileAttributes)0x00440000; // RecallOnOpen | RecallOnDataAccess

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenPath(string path, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, IntPtr buffer, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(string root, IntPtr label, uint labelLength, out uint serial,
        out uint maximumComponentLength, out uint fileSystemFlags, StringBuilder fileSystem, uint fileSystemLength);

    private sealed class DirectoryWork(int id, DirectoryWork? parent, string path, string name)
    {
        public readonly int Id = id;
        public readonly DirectoryWork? Parent = parent;
        public readonly string Path = path;
        public readonly string Name = name;
        public readonly DirectoryWork? TopBranch = parent == null ? null : parent.Id == 0 ? null : parent.TopBranch ?? parent;
        public long LogicalBytes, AllocatedBytes, FileCount;
        public long LiveLogicalBytes, LiveAllocatedBytes, LiveFileCount;
        public DiskEntryFlags Flags = DiskEntryFlags.Directory;
        public bool Visited;
        public bool IsDone;

        public void Add(DiskScanEntry entry)
        {
            LogicalBytes += entry.LogicalBytes;
            AllocatedBytes += entry.AllocatedBytes;
            FileCount += entry.FileCount;
            Flags |= entry.Flags & (DiskEntryFlags.Incomplete | DiskEntryFlags.UnknownAllocation);
        }
    }

    public static string NormalizeLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("Select an absolute path on a local drive.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static DiskScanSummary Scan(string root, Action<DiskScanEntry> accept, Action<DiskScanProgress>? report,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        root = NormalizeLocalPath(root);
        string volume = Path.GetPathRoot(root)!;
        if (new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Select a local fixed or removable drive.");

        // Validate every component of an explicitly selected folder before opening it.
        for (string? ancestor = root; ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(ancestor);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & ExcludedAttributes) != 0)
                throw new IOException("Select a directory that is not a link or offline location.");
        }

        var fileSystem = new StringBuilder(32);
        if (!GetVolumeInformation(volume, IntPtr.Zero, 0, out uint serial, out _, out _, fileSystem, (uint)fileSystem.Capacity))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        bool ntfs = fileSystem.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase);
        long totalExpectedBytes = 0;
        if (string.Equals(root, Path.TrimEndingDirectorySeparator(volume), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var di = new DriveInfo(volume);
                if (di.IsReady) totalExpectedBytes = Math.Max(0, di.TotalSize - di.AvailableFreeSpace);
            }
            catch { }
        }
        report?.Invoke(default);
        var knownFiles = ntfs ? new HashSet<ulong>() : null;
        int classId = ntfs ? FileIdBothDirectoryInfo : FileFullDirectoryInfo;
        int nameOffset = ntfs ? 104 : 68; // FILE_ID_BOTH_DIR_INFO / FILE_FULL_DIR_INFO
        int nextId = 1;
        long dirs = 0, files = 0, skipped = 0, unknown = 0, scannedBytes = 0;
        long lastProgress = Stopwatch.GetTimestamp();
        var topDirectories = new List<DirectoryWork>();
        var rootFiles = new List<DiskScanEntry>();
        var buffer = new byte[64 * 1024];
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        var pending = new Stack<DirectoryWork>();
        pending.Push(new DirectoryWork(0, null, root, root));
        try
        {
            IntPtr address = pin.AddrOfPinnedObject();
            while (pending.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (current.Visited)
                {
                    current.IsDone = true;
                    var entry = new DiskScanEntry(current.Id, current.Parent?.Id ?? -1, current.Name,
                        current.LogicalBytes, current.AllocatedBytes, current.FileCount, current.Flags);
                    current.Parent?.Add(entry);
                    accept(entry);
                    if (current.Parent?.Id == 0) ReportProgress(force: true);
                    continue;
                }

                current.Visited = true;
                pending.Push(current);
                dirs++;
                ReportProgress();
                using var directory = Open(current.Path, ListDirectory | ReadAttributes);
                int failure = directory.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
                if (!directory.IsInvalid && !GetFileInformationByHandleEx(directory, FileAttributeTagInfo, address, 8))
                    failure = Marshal.GetLastPInvokeError();
                if (failure == 0)
                {
                    var actual = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                    if ((actual & FileAttributes.Directory) == 0 || (actual & ExcludedAttributes) != 0) failure = 5;
                }
                if (failure == 0)
                {
                    // Compression queries use a separate buffer so they cannot replace a pending directory batch.
                    while (GetFileInformationByHandleEx(directory, classId, address, (uint)buffer.Length))
                    {
                        int offset = 0;
                        do
                        {
                            var row = buffer.AsSpan(offset);
                            int advance = BinaryPrimitives.ReadInt32LittleEndian(row);
                            int recordLength = advance == 0 ? row.Length : advance;
                            if (recordLength < nameOffset || recordLength > row.Length || (advance != 0 && (advance % 8 != 0 || row.Length - advance < nameOffset)))
                                throw new InvalidDataException("Invalid Windows directory record.");
                            int nameLength = BinaryPrimitives.ReadInt32LittleEndian(row[60..]);
                            if (nameLength <= 0 || nameLength % 2 != 0 || nameLength > recordLength - nameOffset)
                                throw new InvalidDataException("Invalid Windows directory name.");
                            string name = Encoding.Unicode.GetString(row.Slice(nameOffset, nameLength));
                            if (name is not ("." or ".."))
                            {
                                var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(row[56..]);
                                long length = BinaryPrimitives.ReadInt64LittleEndian(row[40..]);
                                long allocation = BinaryPrimitives.ReadInt64LittleEndian(row[48..]);
                                ulong fileId = ntfs ? BinaryPrimitives.ReadUInt64LittleEndian(row[96..]) : 0;
                                AddEntry(current, name, attributes, length, allocation, fileId);
                            }
                            if (advance == 0) break;
                            offset += advance;
                        } while (true);
                    }
                    failure = Marshal.GetLastPInvokeError();
                }

                if (failure != ErrorNoMoreFiles)
                {
                    if (current.Id == 0 && current.FileCount == 0 && pending.Peek() == current)
                        throw new Win32Exception(failure);
                    current.Flags |= DiskEntryFlags.Incomplete | DiskEntryFlags.IncompleteListing;
                    skipped++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            ReportProgress(force: true);
            return new DiskScanSummary(root, serial, DateTimeOffset.UtcNow, skipped, unknown);
        }
        finally { pin.Free(); }

        void AddEntry(DirectoryWork parent, string name, FileAttributes attrs, long length, long allocation, ulong id)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name.IndexOfAny(['\\', '/', ':', '\0']) >= 0) throw new InvalidDataException("Invalid local entry name.");
            bool isDirectory = (attrs & FileAttributes.Directory) != 0;
            int index = checked(nextId++);
            if ((attrs & ExcludedAttributes) != 0)
            {
                skipped++;
                accept(new DiskScanEntry(index, parent.Id, name, 0, 0, 0, DiskEntryFlags.Excluded |
                    (isDirectory ? DiskEntryFlags.Directory : DiskEntryFlags.None)));
                return;
            }
            if (isDirectory)
            {
                var childDir = new DirectoryWork(index, parent, Path.Combine(parent.Path, name), name);
                if (parent.Id == 0) topDirectories.Add(childDir);
                pending.Push(childDir);
                return;
            }

            var flags = DiskEntryFlags.None;
            if (knownFiles != null && id is not (0 or ulong.MaxValue) && !knownFiles.Add(id))
            {
                allocation = 0;
                flags = DiskEntryFlags.HardLinkCounted;
            }
            else if ((attrs & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0)
            {
                allocation = GetCompressedAllocation(Path.Combine(parent.Path, name));
            }
            if (allocation < 0)
            {
                unknown++;
                flags |= DiskEntryFlags.UnknownAllocation;
            }
            var leaf = new DiskScanEntry(index, parent.Id, name, Math.Max(0, length), Math.Max(0, allocation), 1, flags);
            parent.Add(leaf);
            accept(leaf);
            files++;
            scannedBytes += leaf.LogicalBytes;
            if (parent.Id == 0)
            {
                rootFiles.Add(leaf);
            }
            else
            {
                var branch = parent.TopBranch ?? parent;
                branch.LiveLogicalBytes += leaf.LogicalBytes;
                branch.LiveAllocatedBytes += leaf.AllocatedBytes;
                branch.LiveFileCount++;
            }
            ReportProgress();
        }

        void ReportProgress(bool force = false)
        {
            if (report == null) return;
            if (!force && Stopwatch.GetElapsedTime(lastProgress).TotalMilliseconds < 400) return;
            lastProgress = Stopwatch.GetTimestamp();
            DiskLiveEntry[]? live = null;
            if (topDirectories.Count > 0 || rootFiles.Count > 0)
            {
                var items = new List<DiskLiveEntry>(topDirectories.Count + rootFiles.Count);
                foreach (var d in topDirectories)
                {
                    if (d.LiveLogicalBytes > 0 || d.LiveFileCount > 0 || d.IsDone)
                    {
                        items.Add(new DiskLiveEntry(d.Name, d.LiveLogicalBytes, d.LiveAllocatedBytes, d.LiveFileCount, true, d.IsDone));
                    }
                }
                foreach (var f in rootFiles)
                {
                    items.Add(new DiskLiveEntry(f.Name, f.LogicalBytes, f.AllocatedBytes, 1, false, true));
                }
                items.Sort((a, b) => b.LogicalBytes.CompareTo(a.LogicalBytes));
                if (items.Count > 60) items.RemoveRange(60, items.Count - 60);
                live = items.ToArray();
            }
            report(new DiskScanProgress(dirs, files, scannedBytes, totalExpectedBytes, live));
        }
    }

    private static SafeFileHandle Open(string path, uint access) =>
        OpenPath(@"\\?\" + path, access, 7, IntPtr.Zero, 3, NoFollow, IntPtr.Zero);

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CompressionInformation
    {
        [FieldOffset(0)] public long CompressedSize;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadCompressionInformation(SafeFileHandle handle, int infoClass,
        out CompressionInformation information, uint size);

    private static long GetCompressedAllocation(string path)
    {
        using var file = Open(path, ReadAttributes);
        return !file.IsInvalid && ReadCompressionInformation(file, FileCompressionInfo, out var info, 16)
            ? info.CompressedSize : -1;
    }
}
