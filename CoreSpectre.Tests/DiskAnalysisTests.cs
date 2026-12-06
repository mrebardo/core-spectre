using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CoreSpectre.Services;
using Microsoft.Win32.SafeHandles;

namespace CoreSpectre.Tests;

public class DiskAnalysisTests
{
    [Fact]
    public void Scan_AggregatesNestedFilesAcrossNativeBatches()
    {
        using var fixture = new DirectoryFixture();
        string nested = Directory.CreateDirectory(Path.Combine(fixture.Path, "данные")).FullName;
        Directory.CreateDirectory(Path.Combine(fixture.Path, "empty"));
        const int count = 400;
        for (int i = 0; i < count; i++)
            File.WriteAllText(Path.Combine(nested, $"{i:D4}-{new string('я', 115)}.txt"), "xy");
        var random = new byte[4096];
        new Random(33).NextBytes(random);
        File.WriteAllBytes(Path.Combine(fixture.Path, "root.dat"), random);

        var index = Scan(fixture.Path);
        Assert.Equal(count + 4, index.Count);
        Assert.Equal(0, index.Summary.SkippedEntries);
        Assert.Equal(0, index.Summary.UnknownAllocations);
        Assert.Equal(count + 1, index[0].FileCount);
        Assert.Equal(random.Length + count * 2, index[0].LogicalBytes);
        Assert.True(index[0].AllocatedBytes >= random.Length);
        int folder = Assert.Single(index.Children(0), id => index[id].Name == "данные");
        Assert.Equal(count, index.Children(folder).Count());
        Assert.Equal(count * 2, index[folder].LogicalBytes);
        Assert.Equal(nested, index.FullPath(folder));
    }

    [Fact]
    public void Scan_CountsNtfsHardLinkAllocationOnce()
    {
        using var fixture = new DirectoryFixture();
        if (!new DriveInfo(Path.GetPathRoot(fixture.Path)!).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return;
        string original = Path.Combine(fixture.Path, "original.bin");
        string alias = Path.Combine(fixture.Path, "alias.bin");
        var contents = new byte[8192];
        new Random(42).NextBytes(contents);
        File.WriteAllBytes(original, contents);
        long before = Scan(fixture.Path)[0].AllocatedBytes;
        Assert.True(CreateHardLink(alias, original, IntPtr.Zero));

        var index = Scan(fixture.Path);
        Assert.Equal(2 * contents.Length, index[0].LogicalBytes);
        Assert.Equal(before, index[0].AllocatedBytes);
        Assert.Single(index.Children(0), id => (index[id].Flags & DiskEntryFlags.HardLinkCounted) != 0);
    }

    [Fact]
    public void Scan_DistinguishesSparseAllocationFromLogicalSize()
    {
        using var fixture = new DirectoryFixture();
        if (!new DriveInfo(Path.GetPathRoot(fixture.Path)!).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return;
        const long logicalBytes = 8 * 1024 * 1024;
        string path = Path.Combine(fixture.Path, "sparse.bin");
        using (var file = File.Create(path))
        {
            Assert.True(DeviceIoControl(file.SafeFileHandle, 0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero));
            file.SetLength(logicalBytes);
            var data = new byte[4096];
            new Random(55).NextBytes(data);
            file.Position = 0;
            file.Write(data);
            file.Flush(flushToDisk: true);
        }

        uint low = GetCompressedFileSize(path, out uint high);
        Assert.NotEqual(uint.MaxValue, low); // The fixture's allocation is well below 4 GiB.
        long expectedAllocation = ((long)high << 32) | low;
        Assert.InRange(expectedAllocation, 1, logicalBytes - 1);

        var index = Scan(fixture.Path);
        var entry = index[Assert.Single(index.Children(0))];
        Assert.Equal(logicalBytes, entry.LogicalBytes);
        Assert.True(entry.AllocatedBytes == expectedAllocation,
            $"Win32 expected {expectedAllocation}, scanner returned {entry.AllocatedBytes}, flags: {entry.Flags}.");
        Assert.Equal(entry.AllocatedBytes, index[0].AllocatedBytes);
    }

    [Fact]
    public void Scan_ObservesCancellationInsideEnumeration()
    {
        using var fixture = new DirectoryFixture();
        File.WriteAllText(Path.Combine(fixture.Path, "first.txt"), "a");
        File.WriteAllText(Path.Combine(fixture.Path, "second.txt"), "b");
        using var cts = new CancellationTokenSource();
        int accepted = 0;
        Assert.Throws<OperationCanceledException>(() => DiskAnalysisService.Scan(fixture.Path, _ =>
        {
            accepted++;
            cts.Cancel();
        }, null, cts.Token));
        Assert.Equal(1, accepted);
    }

    [Fact]
    public void Growth_UsesNearestOldEnoughSnapshot_AndSeparatesVolumes()
    {
        using var fixture = new DirectoryFixture();
        var now = new DateTimeOffset(2026, 11, 28, 17, 0, 0, TimeSpan.Zero);
        var oldest = Snapshot(1, now.AddHours(-3), 10, null);
        var best = Snapshot(1, now.AddHours(-2), 30, null);
        var recent = Snapshot(1, now.AddMinutes(-5), 80, null);
        var foreign = Snapshot(2, now.AddHours(-1), 99, null);
        foreach (var index in new[] { oldest, best, recent, foreign })
            DiskGrowthHistory.Evaluate(index, 60, save: true, CancellationToken.None, fixture.Path);

        var result = DiskGrowthHistory.Evaluate(Snapshot(1, now, 100, 4), 60, save: true, CancellationToken.None, fixture.Path);
        Assert.Equal(best.Summary.CapturedUtc, result.BaselineUtc);
        Assert.Contains(new DiskGrowthEntry(1, 70), result.Entries);
        Assert.Contains(new DiskGrowthEntry(2, 4), result.Entries);
        Assert.Null(DiskGrowthHistory.Evaluate(Snapshot(3, now, 100, null), 60, save: false, CancellationToken.None, fixture.Path).BaselineUtc);

        DiskScanIndex Snapshot(uint serial, DateTimeOffset time, long known, long? added)
        {
            var entries = new List<DiskScanEntry>
            {
                new(0, -1, fixture.Path, known + (added ?? 0), 0, 0, DiskEntryFlags.Directory),
                new(1, 0, "known", known, 0, 0, DiskEntryFlags.Directory)
            };
            if (added is { } size) entries.Add(new(2, 0, "new", size, 0, 0, DiskEntryFlags.Directory));
            return new DiskScanIndex(new DiskScanSummary(fixture.Path, serial, time, 0, 0), entries);
        }
    }

    [Fact]
    public void Growth_DoesNotClaimNewFolderWhenBaselineDirectoryWasNotListed()
    {
        using var fixture = new DirectoryFixture();
        var time = new DateTimeOffset(2026, 11, 28, 17, 0, 0, TimeSpan.Zero);
        var summary = new DiskScanSummary(fixture.Path, 9, time.AddHours(-2), 1, 0);
        var baseline = new DiskScanIndex(summary,
            [new(0, -1, fixture.Path, 10, 0, 0, DiskEntryFlags.Directory | DiskEntryFlags.Incomplete | DiskEntryFlags.IncompleteListing),
             new(1, 0, "known", 10, 0, 0, DiskEntryFlags.Directory)]);
        DiskGrowthHistory.Evaluate(baseline, 60, save: true, CancellationToken.None, fixture.Path);
        var current = new DiskScanIndex(summary with { CapturedUtc = time, SkippedEntries = 0 },
            [new(0, -1, fixture.Path, 84, 0, 0, DiskEntryFlags.Directory),
             new(1, 0, "known", 20, 0, 0, DiskEntryFlags.Directory),
             new(2, 0, "previously unseen", 64, 0, 0, DiskEntryFlags.Directory)]);

        var result = DiskGrowthHistory.Evaluate(current, 60, save: false, CancellationToken.None, fixture.Path);
        Assert.Equal(new DiskGrowthEntry(1, 10), Assert.Single(result.Entries));
    }

    [Fact]
    public void ResultQueries_KeepBranchesIntactAndFindLargestFiles()
    {
        var index = new DiskScanIndex(new DiskScanSummary(@"D:\", 1, DateTimeOffset.UnixEpoch, 0, 0),
            [new(0, -1, @"D:\", 42, 44, 3, DiskEntryFlags.Directory),
             new(1, 0, "archives", 33, 40, 2, DiskEntryFlags.Directory),
             new(2, 0, "side.csv", 9, 4, 1, DiskEntryFlags.None),
             new(3, 1, "data.tmp", 15, 20, 1, DiskEntryFlags.None),
             new(4, 1, "backup.bin", 18, 20, 1, DiskEntryFlags.None)]);

        int[] Query(DiskScanMode mode, string search, params int[] expanded) => DiskScanResults.Query(index, mode,
            DiskScanSort.Logical, true, search, expanded.ToHashSet(), null, CancellationToken.None).Select(row => row.Id).ToArray();
        Assert.Equal(new[] { 0, 1, 2 }, Query(DiskScanMode.Tree, "", 0));
        Assert.Equal(new[] { 0, 1, 4, 3, 2 }, Query(DiskScanMode.Tree, "", 0, 1));
        Assert.Equal(new[] { 4 }, Query(DiskScanMode.Tree, "BACKUP"));
        Assert.Equal(new[] { 4, 3, 2 }, Query(DiskScanMode.Largest, ""));
    }

    [Fact]
    public void Treemap_FillsViewportInProportionToMeasuredSizes()
    {
        var tiles = DiskScanResults.Layout([new(1, 60), new(2, 30), new(-1, 10)], 400, 200);
        Assert.Equal(3, tiles.Count);
        foreach (var tile in tiles)
        {
            Assert.Equal(800 * tile.Item.Size, tile.Width * tile.Height, 8);
            Assert.True(tile.X >= 0 && tile.Y >= 0 && tile.X + tile.Width <= 400 && tile.Y + tile.Height <= 200);
        }
    }

    private static DiskScanIndex Scan(string path)
    {
        var entries = new List<DiskScanEntry>();
        var summary = DiskAnalysisService.Scan(path, entries.Add, null, CancellationToken.None);
        return new DiskScanIndex(summary, entries);
    }

    [Fact]
    public void Search_FindsAnActualFileByNameMaskAndCopiedPath()
    {
        using var fixture = new DirectoryFixture();
        string folder = Directory.CreateDirectory(Path.Combine(fixture.Path, "Замеры диска")).FullName;
        string file = Path.Combine(folder, "Отчёт-03.ZIP");
        File.WriteAllText(file, "test archive");
        File.WriteAllText(Path.Combine(fixture.Path, "other.txt"), "text");
        var index = Scan(fixture.Path);

        foreach (string query in new[] { "отчёт", "*.zip", "Отчёт-??.zip", @"Замеры диска\отчёт-03.zip", $"\"{file}\"" })
        {
            var rows = DiskScanResults.Query(index, DiskScanMode.Tree, DiskScanSort.Name, false, query,
                new HashSet<int>(), null, CancellationToken.None);
            Assert.True(rows.Count == 1 && index.FullPath(rows[0].Id) == file, $"Query '{query}': {rows.Count} matching rows.");
        }
    }

    [Fact]
    public async Task ScanWorker_ReturnsAResultOrAnExplicitPermissionErrorOverTheActualPipe()
    {
        using var fixture = new DirectoryFixture();
        File.WriteAllText(Path.Combine(fixture.Path, "example.txt"), "1234");
        bool elevated = StorageService.IsAdministrator();
        string name = $"CoreSpectre_Elev_{Guid.NewGuid():N}";
        using var server = StorageService.CreateSecurePipeServer(name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var worker = StorageService.RunElevatedWorkerAsync(name);
        try
        {
            await server.WaitForConnectionAsync(timeout.Token);
            var job = new ElevatedCleanupJob(true, false, false, false, false, false, false, false, [],
                Action: "disk_scan", AnalysisRoot: fixture.Path);
            await server.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(job) + "\n"), timeout.Token);
            using var reader = new StreamReader(server, Encoding.UTF8, false, leaveOpen: true);
            var entries = new List<DiskScanEntry>();
            DiskScanSummary? summary = null;
            string? error = null;
            while (await reader.ReadLineAsync(timeout.Token) is { } frame)
            {
                string payload = Encoding.UTF8.GetString(Convert.FromBase64String(frame[4..]));
                if (frame.StartsWith("DAT:", StringComparison.Ordinal)) entries.AddRange(JsonSerializer.Deserialize<DiskScanEntry[]>(payload)!);
                else if (frame.StartsWith("RES:", StringComparison.Ordinal)) { summary = JsonSerializer.Deserialize<DiskScanSummary>(payload); break; }
                else if (frame.StartsWith("ERR:", StringComparison.Ordinal)) { error = payload; break; }
            }
            if (elevated)
            {
                Assert.NotNull(summary);
                Assert.Null(error);
                Assert.Equal(4, new DiskScanIndex(summary, entries)[0].LogicalBytes);
            }
            else
            {
                Assert.NotNull(error);
                Assert.Contains("administrator", error, StringComparison.OrdinalIgnoreCase);
                Assert.Null(summary);
                Assert.Empty(entries);
            }
        }
        finally
        {
            server.Dispose();
            await worker.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void FilterTopLevelIds_And_SumLogicalBytes_AvoidsDoubleCountingNestedItems()
    {
        var index = new DiskScanIndex(new DiskScanSummary(@"D:\", 1, DateTimeOffset.UnixEpoch, 0, 0),
            [new(0, -1, @"D:\", 42, 44, 3, DiskEntryFlags.Directory),
             new(1, 0, "archives", 33, 40, 2, DiskEntryFlags.Directory),
             new(2, 0, "side.csv", 9, 4, 1, DiskEntryFlags.None),
             new(3, 1, "data.tmp", 15, 20, 1, DiskEntryFlags.None),
             new(4, 1, "backup.bin", 18, 20, 1, DiskEntryFlags.None)]);

        var top = DiskScanResults.FilterTopLevelIds(index, [1, 3, 4, 2]);
        Assert.Equal([1, 2], top.OrderBy(id => id).ToArray());
        Assert.Equal(42, DiskScanResults.SumLogicalBytes(index, [1, 3, 4, 2]));
    }

    [Fact]
    public void WithoutDeleted_SubtractsSizesOnceAndRemapsIds()
    {
        var index = new DiskScanIndex(new DiskScanSummary(@"D:\", 1, DateTimeOffset.UnixEpoch, 0, 0),
            [new(0, -1, @"D:\", 42, 44, 3, DiskEntryFlags.Directory),
             new(1, 0, "archives", 33, 40, 2, DiskEntryFlags.Directory),
             new(2, 0, "side.csv", 9, 4, 1, DiskEntryFlags.None),
             new(3, 1, "data.tmp", 15, 20, 1, DiskEntryFlags.None),
             new(4, 1, "backup.bin", 18, 20, 1, DiskEntryFlags.None)]);

        var pruned = index.WithoutDeleted(new HashSet<int>([1, 4]), out var remap);
        Assert.Equal(2, pruned.Count);
        Assert.Equal(9, pruned[0].LogicalBytes);
        Assert.Equal(4, pruned[0].AllocatedBytes);
        Assert.Equal(1, pruned[0].FileCount);
        Assert.True(remap.TryGetValue(2, out int mappedSide));
        Assert.Equal("side.csv", pruned[mappedSide].Name);
        Assert.False(remap.ContainsKey(1));
        Assert.False(remap.ContainsKey(4));
    }

    [Fact]
    public void ScanMany_ScansMultipleFolders_DeduplicatesNested_AndResolvesFullPathsAndDeletion()
    {
        using var fixture = new DirectoryFixture();
        string alpha = Directory.CreateDirectory(Path.Combine(fixture.Path, "Alpha")).FullName;
        string alphaSub = Directory.CreateDirectory(Path.Combine(alpha, "Sub")).FullName;
        string beta = Directory.CreateDirectory(Path.Combine(fixture.Path, "Beta")).FullName;
        string fileA = Path.Combine(alphaSub, "a.bin");
        string fileB = Path.Combine(beta, "b.bin");
        File.WriteAllBytes(fileA, new byte[120]);
        File.WriteAllBytes(fileB, new byte[80]);

        var entries = new List<DiskScanEntry>();
        var summary = DiskAnalysisService.ScanMany([alpha, beta, alphaSub], entries.Add, null, CancellationToken.None, isEn: true);
        var index = new DiskScanIndex(summary, entries);

        Assert.True(index.IsMultiRoot);
        Assert.Equal([alpha, beta], index.Summary.Roots);
        Assert.Equal(200, index[0].LogicalBytes);
        Assert.Equal(2, index[0].FileCount);

        var fileARow = DiskScanResults.Query(index, DiskScanMode.Tree, DiskScanSort.Name, false, "a.bin", new HashSet<int>(), null, CancellationToken.None);
        var fileBRow = DiskScanResults.Query(index, DiskScanMode.Tree, DiskScanSort.Name, false, "b.bin", new HashSet<int>(), null, CancellationToken.None);
        Assert.Equal(fileA, index.FullPath(Assert.Single(fileARow).Id));
        Assert.Equal(fileB, index.FullPath(Assert.Single(fileBRow).Id));

        // Removing the first scanned root keeps Beta intact and updates Summary.Roots
        int alphaId = index.Children(0).First();
        var pruned = index.WithoutDeleted(new HashSet<int>([alphaId]), out _);
        Assert.True(pruned.IsMultiRoot);
        Assert.Equal([beta], pruned.Summary.Roots);
        Assert.Equal(80, pruned[0].LogicalBytes);
        var remainingB = DiskScanResults.Query(pruned, DiskScanMode.Tree, DiskScanSort.Name, false, "b.bin", new HashSet<int>(), null, CancellationToken.None);
        Assert.Equal(fileB, pruned.FullPath(Assert.Single(remainingB).Id));
    }

    [Fact]
    public void GrowthWithFallback_UsesEarliestRecentSnapshot_AndSupportsExplicitBaselineAndMultiRoot()
    {
        using var fixture = new DirectoryFixture();
        var t0 = new DateTimeOffset(2026, 12, 3, 17, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(5);
        var t2 = t0.AddMinutes(10);

        var s0 = MakeSingle(t0, 100);
        var s1 = MakeSingle(t1, 150);
        var s2 = MakeSingle(t2, 260);

        DiskGrowthHistory.SaveSnapshot(s0, CancellationToken.None, fixture.Path);
        DiskGrowthHistory.SaveSnapshot(s1, CancellationToken.None, fixture.Path);

        // Asking for 24h lookback when snapshots are only 5-10m old falls back cleanly to t0.
        var fallback = DiskGrowthHistory.EvaluateWithFallback(s2, 24 * 60, null, save: false, CancellationToken.None, fixture.Path);
        Assert.True(fallback.FallbackToAvailable);
        Assert.Equal(t0, fallback.BaselineUtc);
        Assert.Equal(2, fallback.PastSnapshotCount);
        Assert.Contains(new DiskGrowthEntry(1, 160), fallback.Entries);

        // Explicit snapshot baseline allows comparing against s1 directly.
        var available = DiskGrowthHistory.ListAvailableSnapshots(s2, CancellationToken.None, fixture.Path);
        Assert.Equal([t1, t0], available.Select(x => x.CapturedUtc).ToArray());
        var explicitResult = DiskGrowthHistory.EvaluateWithFallback(s2, 24 * 60, available[0].Ticks, save: false, CancellationToken.None, fixture.Path);
        Assert.False(explicitResult.FallbackToAvailable);
        Assert.Equal(t1, explicitResult.BaselineUtc);
        Assert.Contains(new DiskGrowthEntry(1, 110), explicitResult.Entries);

        // Multi-root snapshots with identically named subfolders under separate roots do not collide.
        string[] roots = [@"D:\Alpha", @"D:\Beta"];
        var m0 = MakeMulti(t0, 50, 10);
        var m1 = MakeMulti(t1, 120, 10);
        DiskGrowthHistory.SaveSnapshot(m0, CancellationToken.None, fixture.Path);
        var multiGrowth = DiskGrowthHistory.EvaluateWithFallback(m1, 24 * 60, null, save: false, CancellationToken.None, fixture.Path);
        Assert.True(multiGrowth.FallbackToAvailable);
        Assert.Contains(new DiskGrowthEntry(3, 70), multiGrowth.Entries);
        Assert.DoesNotContain(multiGrowth.Entries, e => e.Id == 4);

        DiskScanIndex MakeSingle(DateTimeOffset time, long bytes) => new(
            new DiskScanSummary(fixture.Path, 7, time, 0, 0),
            [new(0, -1, fixture.Path, bytes, bytes, 1, DiskEntryFlags.Directory),
             new(1, 0, "logs", bytes, bytes, 1, DiskEntryFlags.Directory)]);

        DiskScanIndex MakeMulti(DateTimeOffset time, long alphaSubBytes, long betaSubBytes) => new(
            new DiskScanSummary("Selected folders (2)", 7, time, 0, 0, roots),
            [new(0, -1, "Selected folders (2)", alphaSubBytes + betaSubBytes, alphaSubBytes + betaSubBytes, 2, DiskEntryFlags.Directory),
             new(1, 0, "Alpha", alphaSubBytes, alphaSubBytes, 1, DiskEntryFlags.Directory),
             new(2, 0, "Beta", betaSubBytes, betaSubBytes, 1, DiskEntryFlags.Directory),
             new(3, 1, "Sub", alphaSubBytes, alphaSubBytes, 1, DiskEntryFlags.Directory),
             new(4, 2, "Sub", betaSubBytes, betaSubBytes, 1, DiskEntryFlags.Directory)]);
    }

    private sealed class DirectoryFixture : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(AppContext.BaseDirectory,
            $"disk-analysis-test-{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFile, IntPtr security);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint command, IntPtr input, uint inputSize,
        IntPtr output, uint outputSize, out uint bytes, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSize(string path, out uint high);
}
