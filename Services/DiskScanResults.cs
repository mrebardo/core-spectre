using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Text;

namespace CoreSpectre.Services;

internal enum DiskScanMode { Tree, Largest, Map, Growth }
internal enum DiskScanSort { Name, Logical, Allocated, Files, Share, Growth }

internal readonly record struct DiskResultRow(int Id, int Depth = 0, long? Increase = null);
internal readonly record struct DiskMapItem(int Id, long Size); // -1 = remaining entries
internal readonly record struct DiskMapTile(DiskMapItem Item, double X, double Y, double Width, double Height);

internal static class DiskScanResults
{
    public static List<DiskResultRow> Query(DiskScanIndex index, DiskScanMode mode, DiskScanSort sort,
        bool descending, string search, IReadOnlySet<int> expanded, DiskGrowthResult? growth, CancellationToken token)
    {
        search = search.Trim().Trim('"').Replace('/', '\\');
        if (search.Length > 3) search = search.TrimEnd('\\');
        bool byPath = search.Contains('\\');
        bool wildcard = search.AsSpan().IndexOfAny('*', '?') >= 0;
        string pattern = wildcard && byPath && !Path.IsPathFullyQualified(search) ? "*\\" + search.TrimStart('\\') : search;
        if (mode == DiskScanMode.Growth)
        {
            var rows = growth?.Entries.Where(row => Matches(row.Id)).Select(row => new DiskResultRow(row.Id, Increase: row.IncreaseBytes)) ?? [];
            return Sort(rows).ToList();
        }

        if (mode == DiskScanMode.Largest)
        {
            var largest = AllMatches().Where(row => !index[row.Id].IsDirectory && index[row.Id].LogicalBytes > 0)
                .OrderByDescending(row => index[row.Id].LogicalBytes).Take(100);
            return Sort(largest).ToList();
        }

        if (search.Length != 0) return Sort(AllMatches()).ToList();

        var visible = new List<DiskResultRow>();
        var pending = new Stack<DiskResultRow>();
        pending.Push(new DiskResultRow(0));
        while (pending.TryPop(out var row))
        {
            token.ThrowIfCancellationRequested();
            visible.Add(row);
            if (!expanded.Contains(row.Id)) continue;
            var children = Sort(index.Children(row.Id).Select(id => new DiskResultRow(id, row.Depth + 1))).ToArray();
            for (int i = children.Length - 1; i >= 0; i--) pending.Push(children[i]);
        }
        return visible;

        bool Matches(int id)
        {
            if (search.Length == 0) return true;
            string candidate = byPath ? index.FullPath(id) : index[id].Name;
            return wildcard ? FileSystemName.MatchesSimpleExpression(pattern, candidate, ignoreCase: true)
                : candidate.Contains(search, StringComparison.OrdinalIgnoreCase);
        }

        IEnumerable<DiskResultRow> AllMatches()
        {
            for (int id = 0; id < index.Count; id++)
            {
                token.ThrowIfCancellationRequested();
                if (Matches(id)) yield return new DiskResultRow(id);
            }
        }

        IEnumerable<DiskResultRow> Sort(IEnumerable<DiskResultRow> rows)
        {
            var order = sort == DiskScanSort.Name
                ? descending ? rows.OrderByDescending(row => index[row.Id].Name, StringComparer.CurrentCultureIgnoreCase)
                    : rows.OrderBy(row => index[row.Id].Name, StringComparer.CurrentCultureIgnoreCase)
                : descending ? rows.OrderByDescending(Metric) : rows.OrderBy(Metric);
            return order.ThenBy(row => index[row.Id].Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(row => row.Id);
        }

        double Metric(DiskResultRow row) => sort switch
        {
            DiskScanSort.Allocated => index[row.Id].AllocatedBytes,
            DiskScanSort.Files => index[row.Id].FileCount,
            DiskScanSort.Share => Share(index, row.Id),
            DiskScanSort.Growth => row.Increase ?? 0,
            _ => index[row.Id].LogicalBytes
        };
    }

    public static List<int> FilterTopLevelIds(DiskScanIndex index, IEnumerable<int> ids)
    {
        var selected = new HashSet<int>();
        foreach (int id in ids)
        {
            if ((uint)id < (uint)index.Count) selected.Add(id);
        }

        var result = new List<int>(selected.Count);
        foreach (int id in selected)
        {
            bool hasSelectedAncestor = false;
            for (int p = index[id].ParentId; p >= 0; p = index[p].ParentId)
            {
                if (selected.Contains(p))
                {
                    hasSelectedAncestor = true;
                    break;
                }
            }
            if (!hasSelectedAncestor) result.Add(id);
        }
        return result;
    }

    public static long SumLogicalBytes(DiskScanIndex index, IEnumerable<int> ids)
    {
        long total = 0;
        foreach (int id in FilterTopLevelIds(index, ids))
        {
            total += index[id].LogicalBytes;
        }
        return total;
    }

    public static double Share(DiskScanIndex index, int id)
    {
        long bytes = index[id].LogicalBytes;
        long total = id == 0 ? bytes : index[index[id].ParentId].LogicalBytes;
        return total > 0 ? (double)bytes / total : 0;
    }

    public static List<DiskMapItem> MapItems(DiskScanIndex index, int folder, DiskScanSort sort, CancellationToken token)
    {
        const int displayed = 30;
        long total = 0;
        var best = new PriorityQueue<DiskMapItem, long>();
        foreach (int id in index.Children(folder))
        {
            token.ThrowIfCancellationRequested();
            long size = sort == DiskScanSort.Allocated ? index[id].AllocatedBytes : index[id].LogicalBytes;
            if (size <= 0) continue;
            total += size;
            var item = new DiskMapItem(id, size);
            if (best.Count < displayed) best.Enqueue(item, size);
            else best.EnqueueDequeue(item, size);
        }
        var items = best.UnorderedItems.Select(x => x.Element).OrderByDescending(x => x.Size).ToList();
        long other = total - items.Sum(x => x.Size);
        if (other > 0) items.Add(new DiskMapItem(-1, other));
        return items;
    }

    public static List<DiskMapTile> Layout(IReadOnlyList<DiskMapItem> items, double width, double height)
    {
        var tiles = new List<DiskMapTile>(items.Count);
        if (items.Count == 0 || width <= 0 || height <= 0) return tiles;
        Split(0, items.Count, items.Sum(item => item.Size), 0, 0, width, height);
        return tiles;

        void Split(int start, int end, long sum, double x, double y, double w, double h)
        {
            if (end - start == 1)
            {
                tiles.Add(new DiskMapTile(items[start], x, y, w, h));
                return;
            }
            int pivot = start + 1;
            long part = items[start].Size;
            while (pivot < end - 1 && part + items[pivot].Size / 2.0 < sum / 2.0)
                part += items[pivot++].Size;
            double fraction = (double)part / sum;
            if (w >= h)
            {
                double cut = w * fraction;
                Split(start, pivot, part, x, y, cut, h);
                Split(pivot, end, sum - part, x + cut, y, w - cut, h);
            }
            else
            {
                double cut = h * fraction;
                Split(start, pivot, part, x, y, w, cut);
                Split(pivot, end, sum - part, x, y + cut, w, h - cut);
            }
        }
    }

    public static void ExportCsv(DiskScanIndex index, DiskGrowthResult? growth, string destination, bool english, CancellationToken token)
    {
        string path = DiskAnalysisService.NormalizeLocalPath(destination);
        string? directory = StorageService.ResolveDirectoryPath(Path.GetDirectoryName(path) ?? "");
        if (!path.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase) || directory == null ||
            !directory.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Save the report to drive D:.");
        string temporary = Path.Combine(directory, $".corespectre-{Guid.NewGuid():N}.tmp");
        var increases = growth?.Entries.ToDictionary(entry => entry.Id, entry => entry.IncreaseBytes);
        try
        {
            using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
            {
                writer.WriteLine(english ? "Path,Type,Logical bytes,Allocated bytes,Files,Parent share (%),Growth bytes,Status"
                    : "Путь,Тип,Логических байтов,Занято байтов,Файлов,Доля родителя (%),Прирост байтов,Состояние");
                for (int id = 0; id < index.Count; id++)
                {
                    token.ThrowIfCancellationRequested();
                    var node = index[id];
                    string type = node.IsDirectory ? (english ? "Folder" : "Папка") : (english ? "File" : "Файл");
                    string escapedPath = index.FullPath(id).Replace("\"", "\"\"");
                    string increase = increases != null && increases.TryGetValue(id, out long value) ? value.ToString(CultureInfo.InvariantCulture) : "";
                    string status = node.Flags.ToString().Replace(",", " |", StringComparison.Ordinal);
                    writer.WriteLine(FormattableString.Invariant($"\"{escapedPath}\",{type},{node.LogicalBytes},{node.AllocatedBytes},{node.FileCount},{Share(index, id) * 100:0.##},{increase},{status}"));
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Debug(ex.Message); }
        }
    }
}
