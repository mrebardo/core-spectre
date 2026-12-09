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
    long SkippedEntries, long UnknownAllocations, IReadOnlyList<string>? Roots = null);

internal readonly record struct DiskLiveEntry(string Name, long LogicalBytes, long AllocatedBytes, long FileCount, bool IsDirectory, bool IsDone);

internal readonly record struct DiskScanProgress(long Directories, long Files, long ScannedBytes = 0, long TotalExpectedBytes = 0, DiskLiveEntry[]? LiveEntries = null);

internal sealed class DiskScanIndex
{
    private readonly DiskScanEntry[] _entries;
    private readonly int[] _firstChild;
    private readonly int[] _nextSibling;
    private readonly Dictionary<int, string>? _rootPaths;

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

        if (summary.Roots is { Count: > 0 } roots)
        {
            _rootPaths = new Dictionary<int, string>(roots.Count);
            int idx = 0;
            foreach (int childId in Children(0))
            {
                if (idx < roots.Count) _rootPaths[childId] = roots[idx++];
            }
        }
    }

    public DiskScanSummary Summary { get; }
    public bool IsMultiRoot => Summary.Roots != null;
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

    public string FullPath(int id)
    {
        if (id == 0 || _rootPaths == null) return Path.Combine(Summary.Root, RelativePath(id));
        var parts = new Stack<string>();
        int cur = id;
        while (cur > 0)
        {
            if (_rootPaths.TryGetValue(cur, out string? rootPath))
                return parts.Count == 0 ? rootPath : Path.Combine(rootPath, Path.Combine(parts.ToArray()));
            parts.Push(_entries[cur].Name);
            cur = _entries[cur].ParentId;
        }
        return Summary.Root;
    }

    public DiskScanIndex WithoutDeleted(IReadOnlySet<int> deletedIds, out Dictionary<int, int> idRemap)
    {
        idRemap = new Dictionary<int, int>(_entries.Length) { [0] = 0 };
        if (deletedIds.Count == 0)
        {
            for (int i = 1; i < _entries.Length; i++) idRemap[i] = i;
            return this;
        }

        var updated = (DiskScanEntry[])_entries.Clone();
        foreach (int id in DiskScanResults.FilterTopLevelIds(this, deletedIds))
        {
            if (id <= 0 || id >= updated.Length) continue;
            var removed = updated[id];
            for (int p = removed.ParentId; p >= 0; p = updated[p].ParentId)
            {
                var anc = updated[p];
                updated[p] = anc with
                {
                    LogicalBytes = Math.Max(0, anc.LogicalBytes - removed.LogicalBytes),
                    AllocatedBytes = Math.Max(0, anc.AllocatedBytes - removed.AllocatedBytes),
                    FileCount = Math.Max(0, anc.FileCount - removed.FileCount)
                };
            }
        }

        var kept = new List<DiskScanEntry>(_entries.Length) { updated[0] };
        for (int id = 1; id < updated.Length; id++)
        {
            var entry = updated[id];
            if (deletedIds.Contains(id) || !idRemap.TryGetValue(entry.ParentId, out int newParent))
                continue;
            int newId = kept.Count;
            idRemap[id] = newId;
            kept.Add(entry with { Id = newId, ParentId = newParent });
        }

        DiskScanSummary nextSummary = Summary;
        if (_rootPaths != null)
        {
            var survivingRoots = new List<string>(_rootPaths.Count);
            foreach (int childId in Children(0))
            {
                if (!deletedIds.Contains(childId) && _rootPaths.TryGetValue(childId, out string? rp))
                    survivingRoots.Add(rp);
            }
            nextSummary = Summary with { Roots = survivingRoots };
        }

        return new DiskScanIndex(nextSummary, kept);
    }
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

    public static List<string> NormalizeAndDeduplicateRoots(IEnumerable<string> rawPaths)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in rawPaths)
        {
            string clean = NormalizeLocalPath(raw);
            string volume = Path.GetPathRoot(clean)!;
            if (new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable))
                throw new IOException("Select a local fixed or removable drive.");
            if (seen.Add(clean)) normalized.Add(clean);
        }

        if (normalized.Count <= 1) return normalized;

        // Drop any folder already covered by a selected ancestor so nothing is scanned or counted twice.
        var topLevel = new List<string>(normalized.Count);
        foreach (string candidate in normalized)
        {
            bool covered = false;
            foreach (string other in normalized)
            {
                if (string.Equals(candidate, other, StringComparison.OrdinalIgnoreCase)) continue;
                string prefix = other.EndsWith('\\') ? other : other + '\\';
                if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) topLevel.Add(candidate);
        }
        return topLevel;
    }

    public static DiskScanSummary Scan(string root, Action<DiskScanEntry> accept, Action<DiskScanProgress>? report,
        CancellationToken cancellationToken) =>
        ScanMany([root], accept, report, cancellationToken);

    public static DiskScanSummary ScanMany(IReadOnlyList<string> rawRoots, Action<DiskScanEntry> accept,
        Action<DiskScanProgress>? report, CancellationToken cancellationToken, bool isEn = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var roots = NormalizeAndDeduplicateRoots(rawRoots);
        if (roots.Count == 0) throw new ArgumentException("Select at least one local folder.", nameof(rawRoots));

        var volumes = new Dictionary<string, (uint Serial, bool Ntfs, HashSet<ulong>? KnownFiles)>(StringComparer.OrdinalIgnoreCase);
        foreach (string rootPath in roots)
        {
            // Validate every component of an explicitly selected folder before opening it.
            for (string? ancestor = rootPath; ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(ancestor);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & ExcludedAttributes) != 0)
                    throw new IOException("Select a directory that is not a link or offline location.");
            }

            string volume = Path.GetPathRoot(rootPath)!;
            if (!volumes.ContainsKey(volume))
            {
                var fileSystem = new StringBuilder(32);
                if (!GetVolumeInformation(volume, IntPtr.Zero, 0, out uint serial, out _, out _, fileSystem, (uint)fileSystem.Capacity))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                bool isNtfs = fileSystem.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase);
                volumes[volume] = (serial, isNtfs, isNtfs ? new HashSet<ulong>() : null);
            }
        }

        bool multi = roots.Count > 1;
        string summaryRoot = multi
            ? (isEn ? $"Selected folders ({roots.Count})" : $"Выбранные папки ({roots.Count})")
            : roots[0];
        uint primarySerial = volumes[Path.GetPathRoot(roots[0])!].Serial;

        long totalExpectedBytes = 0;
        if (!multi)
        {
            string volume = Path.GetPathRoot(roots[0])!;
            if (string.Equals(roots[0], Path.TrimEndingDirectorySeparator(volume), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var di = new DriveInfo(volume);
                    if (di.IsReady) totalExpectedBytes = Math.Max(0, di.TotalSize - di.AvailableFreeSpace);
                }
                catch { }
            }
        }
        report?.Invoke(default);

        int nextId = 1;
        long dirs = 0, files = 0, skipped = 0, unknown = 0, scannedBytes = 0;
        long lastProgress = Stopwatch.GetTimestamp();
        var topDirectories = new List<DirectoryWork>();
        var rootFiles = new List<DiskScanEntry>();
        var buffer = new byte[64 * 1024];
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        var pending = new Stack<DirectoryWork>();
        if (multi)
        {
            var virtualRoot = new DirectoryWork(0, null, summaryRoot, summaryRoot) { Visited = true };
            pending.Push(virtualRoot);
            var branchNodes = new List<DirectoryWork>(roots.Count);
            foreach (string r in roots)
            {
                string displayName = Path.GetFileName(r);
                if (string.IsNullOrEmpty(displayName)) displayName = r.TrimEnd('\\', ':');
                var branch = new DirectoryWork(nextId++, virtualRoot, r, displayName);
                topDirectories.Add(branch);
                branchNodes.Add(branch);
            }
            for (int i = branchNodes.Count - 1; i >= 0; i--) pending.Push(branchNodes[i]);
        }
        else
        {
            pending.Push(new DirectoryWork(0, null, roots[0], roots[0]));
        }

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

                string volKey = Path.GetPathRoot(current.Path)!;
                var (_, ntfs, knownFiles) = volumes[volKey];
                int classId = ntfs ? FileIdBothDirectoryInfo : FileFullDirectoryInfo;
                int nameOffset = ntfs ? 104 : 68; // FILE_ID_BOTH_DIR_INFO / FILE_FULL_DIR_INFO

                current.Visited = true;
                pending.Push(current);
                dirs++;
                ReportProgress();
                using var directory = Open(current.Path, ListDirectory | ReadAttributes);
                int failure = directory.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
                FileAttributes? fallbackAttributes = null;
                if (!directory.IsInvalid && !GetFileInformationByHandleEx(directory, FileAttributeTagInfo, address, 8))
                {
                    failure = Marshal.GetLastPInvokeError();
                    // FAT32/exFAT drivers do not implement FileAttributeTagInfo and answer with
                    // ERROR_INVALID_FUNCTION (1), ERROR_NOT_SUPPORTED (50) or ERROR_INVALID_PARAMETER (87).
                    // On those volumes read the directory attributes by path instead of failing the scan.
                    if (!ntfs && failure is 1 or 50 or 87)
                    {
                        try
                        {
                            fallbackAttributes = File.GetAttributes(current.Path);
                            failure = 0;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            failure = 5;
                        }
                    }
                }
                if (failure == 0)
                {
                    var actual = fallbackAttributes ?? (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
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
                                AddEntry(current, name, attributes, length, allocation, fileId, knownFiles);
                            }
                            if (advance == 0) break;
                            offset += advance;
                        } while (true);
                    }
                    failure = Marshal.GetLastPInvokeError();
                }

                if (failure != ErrorNoMoreFiles)
                {
                    if ((current.Id == 0 || (multi && current.Parent?.Id == 0 && roots.Count == 1)) &&
                        current.FileCount == 0 && pending.Peek() == current)
                        throw new Win32Exception(failure);
                    current.Flags |= DiskEntryFlags.Incomplete | DiskEntryFlags.IncompleteListing;
                    skipped++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            ReportProgress(force: true);
            return new DiskScanSummary(summaryRoot, primarySerial, DateTimeOffset.UtcNow, skipped, unknown,
                multi ? roots.ToArray() : null);
        }
        finally { pin.Free(); }

        void AddEntry(DirectoryWork parent, string name, FileAttributes attrs, long length, long allocation, ulong id, HashSet<ulong>? knownFiles)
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
