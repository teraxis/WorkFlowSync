using System.Globalization;
using System.Text;
using WorkFlowSync.Core.Config;
using WorkFlowSync.Core.Model;
using WorkFlowSync.Core.Scanning;
using WorkFlowSync.Core.State;

namespace WorkFlowSync.Core.Execution;

/// <summary>
/// Rebinds recorded copied_mtime values for Active entries to observed target timestamps when
/// file sizes match (e.g. after moving a target folder between cloud drives where mtime shifted).
/// Never modifies source, target files, first_seen, Tombstone, or LocalModified entries.
/// </summary>
public static class TargetRebind
{
    public sealed record Row(
        string Path,
        long? Size,
        DateTimeOffset? RecordedMtimeUtc,
        DateTimeOffset? TargetMtimeUtc,
        string Action,
        string? Detail = null);

    public sealed class Plan : IDisposable
    {
        public required string Pair { get; init; }
        public required string TargetRoot { get; init; }
        public List<Row> Rows { get; } = new();
        internal List<(string RelativePath, long ExpectedSize, DateTimeOffset TargetMtimeUtc, Row Row)> Updates { get; } = new();

        public int RebindFiles => Updates.Count;
        public long RebindBytes => Updates.Sum(u => u.ExpectedSize);
        public int AlreadyMatched { get; internal set; }
        public int SizeMismatches { get; internal set; }
        public int MissingOnTarget { get; internal set; }
        public int SkippedNonActive { get; internal set; }
        public int ActionCount => Updates.Count;
        public int Conflicts => SizeMismatches;

        public void Dispose()
        {
            Rows.Clear();
            Updates.Clear();
        }
    }

    public static Plan Prepare(FolderPair pair, SyncConfig config, StateStore store,
        IProgress<RepairProgress>? progress = null)
    {
        if (pair.FreeUpSpaceAfterCopy && !CloudFiles.IsSyncRoot(pair.Target))
            throw new IOException("Waiting for OneDrive / Files On-Demand target");

        var state = store.Load(pair.Name);
        progress?.Report(new RepairProgress("scan_target"));
        var target = new TreeScanner(config.ScanBufferSize, config.ScanParallelism, LinkMode.Skip,
            new ExcludeMatcher(pair.Exclude)).Scan(pair.Target);
        if (target.Warnings.Any(w => w.Contains("cannot list", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Target rebind stopped because a target directory could not be scanned completely");

        progress?.Report(new RepairProgress("build"));
        return Build(pair.Name, pair.Target, target.Entries, state, progress);
    }

    public static Plan Build(string pair, string targetRoot,
        IReadOnlyDictionary<string, ScanEntry> target,
        IReadOnlyDictionary<string, StateEntry> state,
        IProgress<RepairProgress>? progress = null)
    {
        var plan = new Plan { Pair = pair, TargetRoot = targetRoot };
        var processed = 0;

        foreach (var entry in state.Values.OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            if (++processed % 5000 == 0)
                progress?.Report(new RepairProgress("build", processed, state.Count));

            if (entry.Kind != EntryKind.File) continue;

            if (entry.Status != EntryStatus.Active)
            {
                plan.SkippedNonActive++;
                continue;
            }

            if (entry.CopiedSize is not { } recordedSize) continue;

            var physicalPath = entry.TargetPath ?? entry.RelativePath;
            if (!target.TryGetValue(physicalPath, out var observed) || observed.Kind != EntryKind.File)
            {
                plan.MissingOnTarget++;
                plan.Rows.Add(new Row(physicalPath, recordedSize, entry.CopiedMtimeUtc, null, "missing", "File is absent on target"));
                continue;
            }

            if (observed.Size != recordedSize)
            {
                plan.SizeMismatches++;
                plan.Rows.Add(new Row(physicalPath, observed.Size, entry.CopiedMtimeUtc, observed.MtimeUtc, "conflict",
                    $"Target size ({observed.Size}) differs from recorded size ({recordedSize})"));
                continue;
            }

            if (entry.CopiedMtimeUtc is { } recordedMtime &&
                Math.Abs((observed.MtimeUtc - recordedMtime).TotalSeconds) <= 2)
            {
                plan.AlreadyMatched++;
                continue;
            }

            var row = new Row(physicalPath, recordedSize, entry.CopiedMtimeUtc, observed.MtimeUtc, "rebind",
                "Update recorded copied_mtime to match target");
            plan.Rows.Add(row);
            plan.Updates.Add((entry.RelativePath, recordedSize, observed.MtimeUtc, row));
        }

        progress?.Report(new RepairProgress("build", state.Count, state.Count));
        return plan;
    }

    public static int Execute(Plan plan, StateStore store,
        IProgress<RepairProgress>? progress = null, Action<Row>? completed = null)
    {
        var total = plan.Updates.Count;
        if (total == 0)
        {
            progress?.Report(new RepairProgress("apply", 0, 0));
            return 0;
        }

        var updated = store.UpdateCopiedMtime(
            plan.Pair,
            plan.Updates.Select(u => (u.RelativePath, u.TargetMtimeUtc)),
            done => progress?.Report(new RepairProgress("apply", done, total)));

        if (completed is not null)
        {
            foreach (var u in plan.Updates)
                completed(u.Row);
        }

        progress?.Report(new RepairProgress("apply", total, total));
        return updated;
    }

    public static void WriteCsv(Plan plan, string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var w = new StreamWriter(path, false, new UTF8Encoding(true));
        w.WriteLine("path,size,recorded_mtime_utc,target_mtime_utc,action,detail");
        foreach (var r in plan.Rows)
        {
            var size = r.Size?.ToString(CultureInfo.InvariantCulture) ?? "";
            var rec = r.RecordedMtimeUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "";
            var tgt = r.TargetMtimeUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "";
            w.WriteLine($"{Csv(r.Path)},{size},{rec},{tgt},{Csv(r.Action)},{Csv(r.Detail ?? "")}");
        }
    }

    private static string Csv(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
}
