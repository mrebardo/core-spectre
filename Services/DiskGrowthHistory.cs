using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CoreSpectre.Services;

internal readonly record struct DiskGrowthEntry(int Id, long IncreaseBytes);
internal readonly record struct DiskSnapshotEntry(long Ticks, DateTimeOffset CapturedUtc);
internal sealed record DiskGrowthResult(DateTimeOffset? BaselineUtc, IReadOnlyList<DiskGrowthEntry> Entries,
    bool FallbackToAvailable = false, int PastSnapshotCount = 0);

internal static class DiskGrowthHistory
{
    internal const int MaxLookbackMinutes = 90 * 24 * 60;
    private const int RetainedSnapshots = 32;
    internal const string DefaultDirectory = @"D:\CoreSpectre.DiskSnapshots";
    private const string Prefix = "sample-";
    private const string Extension = ".json.gz";

    private readonly record struct FolderSample(long Bytes, bool Incomplete, bool IncompleteListing);
    private sealed record Snapshot(string Root, uint VolumeSerial, DateTimeOffset CapturedUtc,
        Dictionary<string, FolderSample> Folders, IReadOnlyList<string>? Roots = null);

    public static DiskGrowthResult Evaluate(DiskScanIndex index, int lookbackMinutes, bool save,
        CancellationToken cancellationToken, string historyDirectory = DefaultDirectory) =>
        EvaluateCore(index, lookbackMinutes, explicitBaselineTicks: null, allowFallback: false, save, cancellationToken, historyDirectory);

    public static DiskGrowthResult EvaluateWithFallback(DiskScanIndex index, int lookbackMinutes, long? explicitBaselineTicks,
        bool save, CancellationToken cancellationToken, string historyDirectory = DefaultDirectory) =>
        EvaluateCore(index, lookbackMinutes, explicitBaselineTicks, allowFallback: true, save, cancellationToken, historyDirectory);

    public static void SaveSnapshot(DiskScanIndex index, CancellationToken cancellationToken, string historyDirectory = DefaultDirectory)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string directory = PrepareScopeDirectory(index, historyDirectory);
        var folders = BuildFolderMap(index, cancellationToken);
        Save(directory, new Snapshot(index.Summary.Root, index.Summary.VolumeSerial, index.Summary.CapturedUtc, folders, index.Summary.Roots), cancellationToken);
    }

    public static List<DiskSnapshotEntry> ListAvailableSnapshots(DiskScanIndex index, CancellationToken cancellationToken,
        string historyDirectory = DefaultDirectory)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string directory = PrepareScopeDirectory(index, historyDirectory);
        if (!Directory.Exists(directory)) return [];

        var summary = index.Summary;
        var results = new List<DiskSnapshotEntry>();
        foreach (var file in ListSnapshots(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Ticks >= summary.CapturedUtc.UtcTicks) continue;
            var candidate = TryLoadSnapshot(file.Path, file.Ticks, summary);
            if (candidate != null) results.Add(new DiskSnapshotEntry(file.Ticks, candidate.CapturedUtc));
        }
        return results;
    }

    private static DiskGrowthResult EvaluateCore(DiskScanIndex index, int lookbackMinutes, long? explicitBaselineTicks,
        bool allowFallback, bool save, CancellationToken cancellationToken, string historyDirectory)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string directory = PrepareScopeDirectory(index, historyDirectory);

        var summary = index.Summary;
        var cutoff = summary.CapturedUtc.AddMinutes(-Math.Clamp(lookbackMinutes, 1, MaxLookbackMinutes));
        Snapshot? baseline = null;
        bool usedFallback = false;
        int pastCount = 0;
        if (Directory.Exists(directory))
        {
            var pastFiles = ListSnapshots(directory)
                .Where(file => file.Ticks < summary.CapturedUtc.UtcTicks)
                .ToList();
            pastCount = pastFiles.Count;

            if (explicitBaselineTicks is { } exactTicks)
            {
                foreach (var file in pastFiles.Where(file => file.Ticks == exactTicks))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    baseline = TryLoadSnapshot(file.Path, file.Ticks, summary);
                    if (baseline != null) break;
                }
            }
            else
            {
                foreach (var file in pastFiles.Where(file => file.Ticks <= cutoff.UtcTicks))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    baseline = TryLoadSnapshot(file.Path, file.Ticks, summary);
                    if (baseline != null) break;
                }

                // When the user asks for e.g. 24h but only fresher snapshots exist, fall back to the earliest valid scan.
                if (baseline == null && allowFallback)
                {
                    for (int i = pastFiles.Count - 1; i >= 0; i--)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        baseline = TryLoadSnapshot(pastFiles[i].Path, pastFiles[i].Ticks, summary);
                        if (baseline != null)
                        {
                            usedFallback = true;
                            break;
                        }
                    }
                }
            }
        }

        var changes = new List<DiskGrowthEntry>();
        if (save || baseline != null)
        {
            bool multiRoot = index.IsMultiRoot;
            var folders = save ? new Dictionary<string, FolderSample>(multiRoot ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) : null;
            for (int id = 0; id < index.Count; id++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = index[id];
                if (!entry.IsDirectory || (entry.Flags & DiskEntryFlags.Excluded) != 0) continue;
                string key = GetSampleKey(index, id);
                var sample = new FolderSample(entry.LogicalBytes, (entry.Flags & DiskEntryFlags.Incomplete) != 0,
                    (entry.Flags & DiskEntryFlags.IncompleteListing) != 0);
                folders?.TryAdd(key, sample);
                if (baseline != null && !sample.IncompleteListing &&
                    TryGetPreviousBytes(key, multiRoot, baseline.Folders, out long previous) && previous >= 0 && sample.Bytes > previous)
                    changes.Add(new DiskGrowthEntry(id, sample.Bytes - previous));
            }
            if (folders != null)
                Save(directory, new Snapshot(summary.Root, summary.VolumeSerial, summary.CapturedUtc, folders, summary.Roots), cancellationToken);
        }

        changes.Sort((a, b) => b.IncreaseBytes.CompareTo(a.IncreaseBytes));
        return new DiskGrowthResult(baseline?.CapturedUtc, changes, usedFallback, pastCount);
    }

    private static Dictionary<string, FolderSample> BuildFolderMap(DiskScanIndex index, CancellationToken cancellationToken)
    {
        var folders = new Dictionary<string, FolderSample>(index.IsMultiRoot ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (int id = 0; id < index.Count; id++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = index[id];
            if (!entry.IsDirectory || (entry.Flags & DiskEntryFlags.Excluded) != 0) continue;
            folders.TryAdd(GetSampleKey(index, id), new FolderSample(entry.LogicalBytes,
                (entry.Flags & DiskEntryFlags.Incomplete) != 0,
                (entry.Flags & DiskEntryFlags.IncompleteListing) != 0));
        }
        return folders;
    }

    private static string GetSampleKey(DiskScanIndex index, int id) =>
        index.IsMultiRoot ? (id == 0 ? "" : index.FullPath(id)) : index.RelativePath(id);

    private static string PrepareScopeDirectory(DiskScanIndex index, string historyDirectory)
    {
        string path = DiskAnalysisService.NormalizeLocalPath(historyDirectory);
        if (!Directory.Exists(Path.GetPathRoot(path)))
            throw new IOException("Disk scan history requires drive D:.");
        string scopeInput = index.Summary.Roots is { Count: > 0 } roots
            ? FormattableString.Invariant($"{index.Summary.VolumeSerial:X8}:{string.Join('|', roots.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).Select(r => r.ToUpperInvariant()))}")
            : FormattableString.Invariant($"{index.Summary.VolumeSerial:X8}:{index.Summary.Root.ToUpperInvariant()}");
        string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scopeInput)));
        string directory = Path.Combine(path, scope);
        EnsureNotLinked(path);
        EnsureNotLinked(directory);
        return directory;
    }

    private static Snapshot? TryLoadSnapshot(string filePath, long expectedTicks, DiskScanSummary summary)
    {
        try
        {
            using var stream = new GZipStream(File.OpenRead(filePath), CompressionMode.Decompress);
            var candidate = JsonSerializer.Deserialize<Snapshot>(stream);
            if (candidate?.Folders == null || candidate.CapturedUtc.UtcTicks != expectedTicks ||
                candidate.VolumeSerial != summary.VolumeSerial)
                return null;
            bool sameScope = summary.Roots != null
                ? candidate.Roots != null && candidate.Roots.OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(summary.Roots.OrderBy(r => r, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)
                : candidate.Roots == null && string.Equals(candidate.Root, summary.Root, StringComparison.OrdinalIgnoreCase);
            return sameScope ? candidate : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Logger.Debug($"Could not read disk snapshot: {ex.Message}");
        }
        return null;
    }

    private static bool TryGetPreviousBytes(string key, bool multiRoot, Dictionary<string, FolderSample> baseline, out long bytes)
    {
        bytes = 0;
        if (baseline.TryGetValue(key, out var exact))
        {
            bytes = exact.Bytes;
            return !exact.IncompleteListing;
        }
        // An absent child is new only when its closest existing ancestor was actually listed.
        string current = key;
        while (current.Length > 0)
        {
            if (multiRoot)
            {
                string? parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent)) return false;
                current = parent;
            }
            else
            {
                int separator = current.LastIndexOf('\\');
                current = separator < 0 ? "" : current[..separator];
            }
            if (baseline.TryGetValue(current, out var ancestor)) return !ancestor.IncompleteListing;
        }
        return false;
    }

    private static IEnumerable<(string Path, long Ticks)> ListSnapshots(string directory)
    {
        return Directory.EnumerateFiles(directory, Prefix + "*" + Extension)
            .Select(path =>
            {
                string name = Path.GetFileName(path);
                return (Path: path, Ticks: name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(Extension, StringComparison.Ordinal) &&
                    name.Length > Prefix.Length + Extension.Length && long.TryParse(name.AsSpan(Prefix.Length, name.Length - Prefix.Length - Extension.Length),
                    NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ? ticks : -1);
            })
            .Where(file => file.Ticks > 0 && (File.GetAttributes(file.Path) & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(file => file.Ticks);
    }

    private static void Save(string directory, Snapshot snapshot, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, FormattableString.Invariant($"{Prefix}{snapshot.CapturedUtc.UtcTicks:D19}{Extension}"));
        string pending = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new GZipStream(new FileStream(pending, FileMode.CreateNew), CompressionLevel.Fastest))
                JsonSerializer.Serialize(stream, snapshot);
            token.ThrowIfCancellationRequested();
            File.Move(pending, file, overwrite: true);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Debug(ex.Message); }
        }

        foreach (var obsolete in ListSnapshots(directory).Skip(RetainedSnapshots))
        {
            try { File.Delete(obsolete.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Debug(ex.Message); }
        }
    }

    private static void EnsureNotLinked(string path)
    {
        for (string? component = path; component != null; component = Path.GetDirectoryName(component))
        {
            if (Directory.Exists(component) && (File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Disk scan history cannot be written through a directory link.");
        }
    }
}
