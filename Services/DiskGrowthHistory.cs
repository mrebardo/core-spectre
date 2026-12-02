using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CoreSpectre.Services;

internal readonly record struct DiskGrowthEntry(int Id, long IncreaseBytes);
internal sealed record DiskGrowthResult(DateTimeOffset? BaselineUtc, IReadOnlyList<DiskGrowthEntry> Entries);

internal static class DiskGrowthHistory
{
    internal const int MaxLookbackMinutes = 90 * 24 * 60;
    private const int RetainedSnapshots = 32;
    private const string DefaultDirectory = @"D:\CoreSpectre.DiskSnapshots";
    private const string Prefix = "sample-";
    private const string Extension = ".json.gz";

    private readonly record struct FolderSample(long Bytes, bool Incomplete, bool IncompleteListing);
    private sealed record Snapshot(string Root, uint VolumeSerial, DateTimeOffset CapturedUtc,
        Dictionary<string, FolderSample> Folders);

    public static DiskGrowthResult Evaluate(DiskScanIndex index, int lookbackMinutes, bool save,
        CancellationToken cancellationToken, string historyDirectory = DefaultDirectory)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = DiskAnalysisService.NormalizeLocalPath(historyDirectory);
        if (!Directory.Exists(Path.GetPathRoot(path)))
            throw new IOException("Disk scan history requires drive D:.");
        string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{index.Summary.VolumeSerial:X8}:{index.Summary.Root.ToUpperInvariant()}"))));
        string directory = Path.Combine(path, scope);
        EnsureNotLinked(path);
        EnsureNotLinked(directory);

        var summary = index.Summary;
        var cutoff = summary.CapturedUtc.AddMinutes(-Math.Clamp(lookbackMinutes, 1, MaxLookbackMinutes));
        Snapshot? baseline = null;
        if (Directory.Exists(directory))
        {
            foreach (var file in ListSnapshots(directory).Where(file => file.Ticks <= cutoff.UtcTicks))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var stream = new GZipStream(File.OpenRead(file.Path), CompressionMode.Decompress);
                    var candidate = JsonSerializer.Deserialize<Snapshot>(stream);
                    if (candidate?.Folders != null && candidate.CapturedUtc.UtcTicks == file.Ticks &&
                        candidate.VolumeSerial == summary.VolumeSerial &&
                        string.Equals(candidate.Root, summary.Root, StringComparison.OrdinalIgnoreCase))
                    {
                        baseline = candidate;
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    Logger.Debug($"Could not read disk snapshot: {ex.Message}");
                }
            }
        }

        var changes = new List<DiskGrowthEntry>();
        if (save || baseline != null)
        {
            var folders = save ? new Dictionary<string, FolderSample>(StringComparer.Ordinal) : null;
            for (int id = 0; id < index.Count; id++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = index[id];
                if (!entry.IsDirectory || (entry.Flags & DiskEntryFlags.Excluded) != 0) continue;
                string relative = index.RelativePath(id);
                var sample = new FolderSample(entry.LogicalBytes, (entry.Flags & DiskEntryFlags.Incomplete) != 0,
                    (entry.Flags & DiskEntryFlags.IncompleteListing) != 0);
                folders?.Add(relative, sample);
                if (baseline != null && !sample.IncompleteListing &&
                    TryGetPreviousBytes(relative, baseline.Folders, out long previous) && previous >= 0 && sample.Bytes > previous)
                    changes.Add(new DiskGrowthEntry(id, sample.Bytes - previous));
            }
            if (folders != null)
                Save(directory, new Snapshot(summary.Root, summary.VolumeSerial, summary.CapturedUtc, folders), cancellationToken);
        }

        changes.Sort((a, b) => b.IncreaseBytes.CompareTo(a.IncreaseBytes));
        return new DiskGrowthResult(baseline?.CapturedUtc, changes);
    }

    private static bool TryGetPreviousBytes(string relative, Dictionary<string, FolderSample> baseline, out long bytes)
    {
        bytes = 0;
        if (baseline.TryGetValue(relative, out var exact))
        {
            bytes = exact.Bytes;
            return !exact.IncompleteListing;
        }
        // An absent child is new only when its closest existing ancestor was actually listed.
        while (relative.Length > 0)
        {
            int separator = relative.LastIndexOf('\\');
            relative = separator < 0 ? "" : relative[..separator];
            if (baseline.TryGetValue(relative, out var ancestor)) return !ancestor.IncompleteListing;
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
