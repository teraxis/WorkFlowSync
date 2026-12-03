using System.Text;
using System.Text.RegularExpressions;
using WorkFlowSync.Core.Config;
using WorkFlowSync.Core.Model;
using WorkFlowSync.Core.Planning;
using WorkFlowSync.Core.Scanning;
using WorkFlowSync.Core.State;

namespace WorkFlowSync.Core.Execution;

public sealed record RepairProgress(string Stage, int Completed = 0, int Total = 0);

/// <summary>Plans same-root target moves from observed files and recorded source identities.</summary>
public static class TargetRepair
{
    public sealed record Row(string OldPath, string NewPath, string Action, string? Detail = null);

    public static bool IsCleanupAction(string action) => action.StartsWith("recycle-", StringComparison.Ordinal);

    public sealed class Plan : IDisposable
    {
        public required string Pair { get; init; }
        public required string TargetRoot { get; init; }
        public required int MaxPathLength { get; init; }
        public bool IncludeDuplicateCleanup { get; set; }
        public List<Row> Rows { get; } = new();
        internal List<(Row Row, string Source, StateEntry State)> Work { get; } = new();
        public int ActionCount => Work.Count(w => IncludeDuplicateCleanup || !IsCleanupAction(w.Row.Action)) +
            (IncludeDuplicateCleanup ? Rows.Count(r => r.Action is "recycle-cloud-duplicate" or "recycle-empty-directory") : 0);
        public bool SkippedCleanupNeedsRepair => !IncludeDuplicateCleanup && Rows.Any(r =>
            IsCleanupAction(r.Action) &&
            (Path.Combine(TargetRoot, r.OldPath).Length > MaxPathLength ||
             PathShortener.HasInvalidOrLongSegment(r.OldPath) ||
             r.OldPath.Split('\\', '/').Any(segment => segment.EndsWith('.'))));
        public int Conflicts => Rows.Count(r => r.Action is "conflict" or "missing" or "untracked");
        public int SourceFileCount { get; internal set; }
        public int SourceEntryCount { get; internal set; }
        public int MappingFailures { get; internal set; }
        public bool HasWidespreadMappingFailures => MappingFailures >= 100 &&
            MappingFailures * 5L > SourceEntryCount;
        public int CheckedPaths { get; internal set; }
        public int TooLongPaths { get; internal set; }
        public int DuplicatePaths { get; internal set; }
        public int ShortHashes { get; internal set; }
        public int KeepFiles { get; internal set; }
        public long KeepBytes { get; internal set; }
        public int RenameFiles => Work.Count(w => w.State.Kind == EntryKind.File &&
            w.Row.Action is "move" or "move-retained" or "move-target-only");
        public long RenameBytes => Work.Where(w => w.State.Kind == EntryKind.File &&
            w.Row.Action is "move" or "move-retained" or "move-target-only")
            .Sum(w => w.State.CopiedSize ?? 0);
        public int RecycleFiles => Work.Count(w => w.State.Kind == EntryKind.File &&
            w.Row.Action is "recycle-duplicate" or "recycle-duplicate-state" or "recycle-duplicate-untracked" or "recycle-duplicate-retained") +
            Rows.Count(r => r.Action == "recycle-cloud-duplicate");
        public long RecycleBytes => Work.Where(w => w.State.Kind == EntryKind.File &&
            w.Row.Action is "recycle-duplicate" or "recycle-duplicate-state" or "recycle-duplicate-untracked" or "recycle-duplicate-retained")
            .Sum(w => w.State.CopiedSize ?? 0);

        public void Dispose()
        {
            Rows.Clear();
            Work.Clear();
        }
    }

    public static Plan Prepare(FolderPair pair, SyncConfig config, StateStore store,
        IProgress<RepairProgress>? progress = null)
    {
        if (pair.Mode != SyncMode.Mirror || !pair.ShortenLongPaths)
            throw new InvalidOperationException("Target repair requires a mirror pair with shortening enabled");
        if (pair.FreeUpSpaceAfterCopy && !CloudFiles.IsSyncRoot(pair.Target))
            throw new IOException("Waiting for OneDrive / Files On-Demand target");
        var state = store.Load(pair.Name);
        bool TombstoneDir(string rel) => state.TryGetValue(rel, out var e) &&
            e.Kind == EntryKind.Directory && e.Status == EntryStatus.Tombstone;
        progress?.Report(new RepairProgress("scan_source"));
        var source = new TreeScanner(config.ScanBufferSize, config.ScanParallelism, pair.Links,
            new ExcludeMatcher(pair.Exclude), TombstoneDir).Scan(pair.Source);
        progress?.Report(new RepairProgress("scan_target"));
        var target = new TreeScanner(config.ScanBufferSize, config.ScanParallelism, LinkMode.Skip,
            new ExcludeMatcher(pair.Exclude)).Scan(pair.Target);
        if (source.Warnings.Any(w => w.Contains("cannot list", StringComparison.OrdinalIgnoreCase)) ||
            target.Warnings.Any(w => w.Contains("cannot list", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Repair stopped because a directory could not be scanned completely");
        progress?.Report(new RepairProgress("build"));
        return Build(pair.Name, pair.Target, PathLimits.Effective(pair.Target, pair.MaxPathLength),
            source.Entries, target.Entries, state, progress);
    }

    public static Plan PrepareLegacyRecovery(FolderPair pair, SyncConfig config, StateStore store,
        IProgress<RepairProgress>? progress = null)
    {
        if (pair.Mode != SyncMode.Mirror || !pair.ShortenLongPaths)
            throw new InvalidOperationException("Legacy hash recovery requires a mirror pair with shortening enabled");
        if (pair.FreeUpSpaceAfterCopy && !CloudFiles.IsSyncRoot(pair.Target))
            throw new IOException("Waiting for OneDrive / Files On-Demand target");
        var state = store.Load(pair.Name);
        bool TombstoneDir(string rel) => state.TryGetValue(rel, out var e) &&
            e.Kind == EntryKind.Directory && e.Status == EntryStatus.Tombstone;
        progress?.Report(new RepairProgress("scan_source"));
        var source = new TreeScanner(config.ScanBufferSize, config.ScanParallelism, pair.Links,
            new ExcludeMatcher(pair.Exclude), TombstoneDir).Scan(pair.Source);
        progress?.Report(new RepairProgress("scan_target"));
        var target = new TreeScanner(config.ScanBufferSize, config.ScanParallelism, LinkMode.Skip,
            new ExcludeMatcher(pair.Exclude)).Scan(pair.Target);
        if (source.Warnings.Any(w => w.Contains("cannot list", StringComparison.OrdinalIgnoreCase)) ||
            target.Warnings.Any(w => w.Contains("cannot list", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Repair stopped because a directory could not be scanned completely");
        progress?.Report(new RepairProgress("build"));
        return BuildLegacyRecovery(pair.Name, pair.Target, PathLimits.Effective(pair.Target, pair.MaxPathLength),
            source.Entries, target.Entries, state, progress);
    }

    public static Plan Build(string pair, string targetRoot, int limit,
        IReadOnlyDictionary<string, ScanEntry> source,
        IReadOnlyDictionary<string, ScanEntry> target,
        IReadOnlyDictionary<string, StateEntry> state,
        IProgress<RepairProgress>? progress = null)
    {
        var plan = new Plan
        {
            Pair = pair,
            TargetRoot = Path.GetFullPath(targetRoot),
            MaxPathLength = limit,
            SourceFileCount = source.Values.Count(e => e.Kind == EntryKind.File),
            SourceEntryCount = source.Count
        };
        bool NeedsShortening(string path) => Path.Combine(targetRoot, path).Length > limit ||
            PathShortener.HasInvalidOrLongSegment(path) ||
            path.Split('\\', '/').Any(segment => segment.EndsWith('.'));

        var canonical = PathShortener.MapEntries(source, targetRoot, true, limit, null, null,
            out var mappedToSource, (path, detail) => plan.Rows.Add(new Row(path, "", "conflict", detail)));
        plan.MappingFailures = plan.Rows.Count;
        plan.CheckedPaths = canonical.Count;
        plan.TooLongPaths = canonical.Keys.Count(p => Path.Combine(targetRoot, p).Length > limit ||
            p.Split('\\', '/').Any(s => s.EndsWith(' ') || s.EndsWith('.')));
        const string shortHashPattern = @"_#[0-9a-f]{1,7}(?:\.|\\|$)";
        plan.ShortHashes = canonical.Keys.Count(p =>
            Regex.IsMatch(p, shortHashPattern, RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(mappedToSource.GetValueOrDefault(p) ?? p, shortHashPattern,
                RegexOptions.IgnoreCase));
        plan.DuplicatePaths = canonical.Count - canonical.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (plan.TooLongPaths != 0 || plan.ShortHashes != 0 || plan.DuplicatePaths != 0)
            throw new InvalidOperationException("Repair canonical path self-check failed");
        var sourceToCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var targetFilesBySize = target.Where(kvp => kvp.Value.Kind == EntryKind.File)
            .GroupBy(kvp => kvp.Value.Size).ToDictionary(g => g.Key, g => g.ToList());
        var tombstonedSources = state.Values.Where(e => e.Status == EntryStatus.Tombstone)
            .Select(e => e.RemoteId ?? e.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourceFilesBySignature = source.Where(kvp => kvp.Value.Kind == EntryKind.File &&
                !tombstonedSources.Contains(kvp.Key))
            .GroupBy(kvp => FileSignature(kvp.Key, kvp.Value.Size))
            .ToDictionary(g => g.Key, g => g.ToList());
        foreach (var path in canonical.Keys)
            sourceToCanonical[mappedToSource.GetValueOrDefault(path) ?? path] = path;

        var tracked = new HashSet<string>(state.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var e in state.Values)
        {
            if (!string.IsNullOrEmpty(e.TargetPath)) tracked.Add(e.TargetPath);
        }
        foreach (var c in canonical.Keys)
        {
            tracked.Add(c);
        }

        var targetOnlyFiles = target.Where(kvp => kvp.Value.Kind == EntryKind.File &&
                !tracked.Contains(kvp.Key) && NeedsShortening(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
        var targetOnlyFailures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var shortenedTargetOnly = PathShortener.MapEntries(targetOnlyFiles, targetRoot, true, limit,
            null, null, out var targetOnlyOwners,
            (path, reason) => targetOnlyFailures[path] = reason);
        var targetOnlyDestinations = shortenedTargetOnly.Keys.ToDictionary(
            path => targetOnlyOwners.GetValueOrDefault(path) ?? path,
            path => path, StringComparer.OrdinalIgnoreCase);
        var retainedSources = state.Values.Where(entry => entry.Kind == EntryKind.File &&
                entry.Status != EntryStatus.Tombstone &&
                NeedsShortening(entry.TargetPath ?? entry.RelativePath) &&
                !sourceToCanonical.ContainsKey(entry.RemoteId ?? entry.RelativePath))
            .Select(entry => entry.RemoteId ?? entry.RelativePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(path => path,
                path => new ScanEntry { RelativePath = path, Kind = EntryKind.File },
                StringComparer.OrdinalIgnoreCase);
        var retainedFailures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var shortenedRetained = PathShortener.MapEntries(retainedSources, targetRoot, true, limit,
            null, null, out var retainedOwners,
            (path, reason) => retainedFailures[path] = reason);
        var retainedDestinations = shortenedRetained.Keys.ToDictionary(
            path => retainedOwners.GetValueOrDefault(path) ?? path,
            path => path, StringComparer.OrdinalIgnoreCase);

        var plannedDestinations = new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase);
        var plannedBySource = new Dictionary<string, (string Destination, StateEntry Entry)>(StringComparer.OrdinalIgnoreCase);
        var activeBySource = new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in state.Values)
        {
            if (e.Kind == EntryKind.File && e.Status == EntryStatus.Active)
                activeBySource.TryAdd(e.RemoteId ?? e.RelativePath, e);
        }
        var processed = 0;
        foreach (var entry in state.Values.OrderBy(e => e.Kind == EntryKind.Directory ? 2 : e.Status == EntryStatus.Active ? 0 : 1)
                     .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            if (++processed % 5000 == 0)
                progress?.Report(new RepairProgress("build", processed, state.Count));
            var sourcePath = entry.RemoteId ?? entry.RelativePath;
            var oldPath = entry.TargetPath ?? entry.RelativePath;

            var hasCanonical = sourceToCanonical.TryGetValue(sourcePath, out var mappedPath);
            if (entry.Status != EntryStatus.Active || !hasCanonical)
            {
                if (entry.Kind != EntryKind.File || entry.Status == EntryStatus.Tombstone ||
                    !NeedsShortening(oldPath)) continue;
                string retainedDestination;
                if (hasCanonical)
                    retainedDestination = mappedPath!;
                else if (!retainedDestinations.TryGetValue(sourcePath, out retainedDestination!))
                {
                    plan.Rows.Add(new Row(oldPath, "", "conflict",
                        retainedFailures.GetValueOrDefault(sourcePath) ?? "Retained copy cannot be shortened"));
                    continue;
                }
                if (oldPath.Equals(retainedDestination, StringComparison.OrdinalIgnoreCase)) continue;
                if (!target.TryGetValue(oldPath, out var retainedOld) || retainedOld.Kind != EntryKind.File)
                {
                    plan.Rows.Add(new Row(oldPath, retainedDestination, "missing", "Retained copy is absent"));
                    continue;
                }
                var canonicalSource = mappedToSource.GetValueOrDefault(retainedDestination);
                var destinationBlocked = target.ContainsKey(retainedDestination) ||
                    plannedDestinations.ContainsKey(retainedDestination) ||
                    (canonicalSource is not null &&
                     !canonicalSource.Equals(sourcePath, StringComparison.OrdinalIgnoreCase)) ||
                    state.ContainsKey(retainedDestination);
                var verification = entry with
                {
                    CopiedSize = retainedOld.Size,
                    CopiedMtimeUtc = retainedOld.MtimeUtc
                };
                if (destinationBlocked)
                {
                    var activeOwner = plannedDestinations.GetValueOrDefault(retainedDestination);
                    var activeDestPath = retainedDestination;
                    if (activeOwner is null && plannedBySource.TryGetValue(sourcePath, out var plannedTwin))
                    {
                        activeOwner = plannedTwin.Entry;
                        activeDestPath = plannedTwin.Destination;
                    }
                    if (activeOwner is null && state.TryGetValue(retainedDestination, out var existingDest))
                        activeOwner = existingDest;
                    if (activeOwner is null && hasCanonical && activeBySource.TryGetValue(sourcePath, out var activeTwin) &&
                        string.Equals(activeTwin.TargetPath ?? activeTwin.RelativePath, retainedDestination, StringComparison.OrdinalIgnoreCase))
                        activeOwner = activeTwin;

                    var isSameSourceActiveTwin = activeOwner is not null &&
                        activeOwner.Status == EntryStatus.Active &&
                        string.Equals(activeOwner.RemoteId ?? activeOwner.RelativePath, sourcePath, StringComparison.OrdinalIgnoreCase) &&
                        activeOwner.CopiedSize == retainedOld.Size &&
                        (plannedDestinations.ContainsKey(activeDestPath) || target.ContainsKey(activeDestPath));

                    if (isSameSourceActiveTwin)
                    {
                        var dupRow = new Row(oldPath, activeDestPath, "recycle-duplicate-retained", "duplicate of canonical active copy");
                        plan.Rows.Add(dupRow);
                        plan.Work.Add((dupRow, sourcePath, verification));
                        continue;
                    }

                    if (TryFindUniqueShortPath(targetRoot, retainedDestination, limit,
                            candidate => target.ContainsKey(candidate) ||
                                         plannedDestinations.ContainsKey(candidate) ||
                                         state.ContainsKey(candidate) ||
                                         mappedToSource.ContainsKey(candidate),
                            out var uniqueRetained))
                    {
                        var uniqueRow = new Row(oldPath, uniqueRetained, "move-retained", "preserve recorded copy");
                        plan.Rows.Add(uniqueRow);
                        plan.Work.Add((uniqueRow, sourcePath, verification));
                        plannedDestinations[uniqueRetained] = entry;
                        tracked.Add(uniqueRetained);
                        continue;
                    }

                    plan.Rows.Add(new Row(oldPath, retainedDestination, "conflict", "Retained destination is occupied or reserved"));
                    continue;
                }
                var retainedRow = new Row(oldPath, retainedDestination, "move-retained", "preserve recorded copy");
                plan.Rows.Add(retainedRow);
                plan.Work.Add((retainedRow, sourcePath, verification));
                plannedDestinations[retainedDestination] = entry;
                continue;
            }

            var newPath = mappedPath!;

            if (oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            target.TryGetValue(oldPath, out var observedOld);
            target.TryGetValue(newPath, out var observedNew);

            if (observedOld is null && observedNew is null && entry.Kind == EntryKind.File)
            {
                var oldDir = Path.GetDirectoryName(oldPath);
                var newDir = Path.GetDirectoryName(newPath);
                var oldName = Path.GetFileName(oldPath);
                var oldStem = Path.GetFileNameWithoutExtension(oldPath);

                var candidate = targetFilesBySize.GetValueOrDefault(entry.CopiedSize ?? -1)?.FirstOrDefault(kvp =>
                    Matches(kvp.Value, entry) &&
                    !tracked.Contains(kvp.Key) &&
                    (Path.GetFileName(kvp.Key).Equals(oldName, StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileNameWithoutExtension(kvp.Key).Equals(oldStem, StringComparison.OrdinalIgnoreCase) ||
                     kvp.Key.StartsWith(oldPath, StringComparison.OrdinalIgnoreCase) ||
                     (oldDir is not null && (string.Equals(Path.GetDirectoryName(kvp.Key), oldDir, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(Path.GetDirectoryName(kvp.Key), newDir, StringComparison.OrdinalIgnoreCase))))).Key;
                if (candidate is not null)
                {
                    observedOld = target[candidate];
                    oldPath = candidate;
                }
            }

            string action;
            string? detail = null;
            var destinationOwner = plannedDestinations.GetValueOrDefault(newPath);
            if (destinationOwner is null && state.TryGetValue(newPath, out var existingOwner))
                destinationOwner = existingOwner;
            var sameOwner = destinationOwner is not null &&
                string.Equals(destinationOwner.RemoteId ?? destinationOwner.RelativePath, sourcePath, StringComparison.OrdinalIgnoreCase);
            if (destinationOwner is not null && !sameOwner)
            {
                // If this entry already has a valid short non-hashed target path on disk, keep it
                // in place instead of failing or repeatedly incrementing numeric suffixes.
                if (entry.Kind == EntryKind.File && observedOld is not null && !NeedsShortening(oldPath) &&
                    !Regex.IsMatch(oldPath, @"_#[0-9a-f]{4,64}(?:\.|\\|$)", RegexOptions.IgnoreCase))
                {
                    plannedDestinations[oldPath] = entry;
                    plannedBySource[sourcePath] = (oldPath, entry);
                    continue;
                }
                if (entry.Kind == EntryKind.File && observedOld is not null && Matches(observedOld, entry) &&
                    TryFindUniqueShortPath(targetRoot, newPath, limit,
                        candidate => target.ContainsKey(candidate) ||
                                     plannedDestinations.ContainsKey(candidate) ||
                                     state.ContainsKey(candidate) ||
                                     mappedToSource.ContainsKey(candidate),
                        out var resolvedPath))
                {
                    newPath = resolvedPath;
                    action = "move";
                }
                else
                {
                    action = "conflict";
                    detail = "Canonical destination belongs to another source";
                }
            }
            else if (entry.Kind == EntryKind.Directory)
            {
                action = observedOld is null ? (observedNew is not null || sameOwner ? "drop-duplicate-directory-state" : "map-directory") :
                    sameOwner ? "drop-duplicate-directory-state" : "map-directory";
            }
            else if (observedOld is not null && !Matches(observedOld, entry))
            {
                action = "conflict";
                detail = "Recorded copy differs from target";
            }
            else if (observedNew is not null && !Matches(observedNew, entry))
            {
                action = "conflict";
                detail = "Canonical destination contains different file";
            }
            else if (sameOwner)
            {
                action = observedOld is null ? "drop-stale-state" :
                    observedNew is not null || plannedDestinations.ContainsKey(newPath)
                        ? "recycle-duplicate-state" : "conflict";
                if (action == "conflict") detail = "Canonical copy is absent; duplicate cannot be verified";
            }
            else if (observedOld is null)
            {
                action = observedNew is null ? "missing" : "adopt-existing";
            }
            else
            {
                action = observedNew is null ? "move" : "recycle-duplicate";
            }
            var row = new Row(oldPath, newPath, action, detail);
            plan.Rows.Add(row);
            if (action is "move" or "recycle-duplicate" or "adopt-existing" or "map-directory" or
                "recycle-duplicate-state" or "drop-stale-state" or "drop-duplicate-directory-state")
                plan.Work.Add((row, sourcePath, entry));
            if (action is "move" or "recycle-duplicate" or "adopt-existing" or "map-directory")
            {
                plannedDestinations[newPath] = entry;
                if (entry.Kind == EntryKind.File && entry.Status == EntryStatus.Active)
                    plannedBySource[sourcePath] = (newPath, entry);
            }
            if (observedNew is not null && action is ("recycle-duplicate" or "adopt-existing"))
                tracked.Add(newPath);
        }

        HashSet<string>? plannedRemovedFiles = null;
        HashSet<string>? remainingDirectories = null;
        HashSet<string>? trackedFileDirectories = null;
        foreach (var (path, item) in target.OrderBy(kvp => kvp.Value.Kind == EntryKind.Directory ? 1 : 0))
        {
            if (tracked.Contains(path)) continue;
            if (Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;

            if (item.Kind == EntryKind.File)
            {
                var dupMatch = Regex.Match(path, @"^(.*) \(\d+\)(\.[^.\\]*)$");
                if (dupMatch.Success)
                {
                    var orig = dupMatch.Groups[1].Value + dupMatch.Groups[2].Value;
                    if (target.TryGetValue(orig, out var origItem) && origItem.Kind == EntryKind.File &&
                        origItem.Size == item.Size &&
                        Math.Abs((origItem.MtimeUtc - item.MtimeUtc).TotalSeconds) <= 2)
                    {
                        plan.Rows.Add(new Row(path, "", "recycle-cloud-duplicate", "cloud duplicate"));
                        continue;
                    }
                }

                var exactSourceCopy = source.TryGetValue(path, out var exactSource) &&
                    exactSource.Kind == EntryKind.File && !tombstonedSources.Contains(path) &&
                    exactSource.Size == item.Size &&
                    Math.Abs((exactSource.MtimeUtc - item.MtimeUtc).TotalSeconds) <= 2;
                if (exactSourceCopy || Regex.IsMatch(path, "_#[0-9a-f]{4,64}(?:\\.|\\\\|$)"))
                {
                    var matches = exactSourceCopy ? Array.Empty<KeyValuePair<string, ScanEntry>>() :
                        sourceFilesBySignature.GetValueOrDefault(FileSignature(path, item.Size))?.Where(s =>
                        Math.Abs((s.Value.MtimeUtc - item.MtimeUtc).TotalSeconds) <= 2 &&
                        LooksLikeShortenedCopy(path, s.Key)).Take(2).ToArray() ?? Array.Empty<KeyValuePair<string, ScanEntry>>();
                    if (matches.Length > 1)
                    {
                        plan.Rows.Add(new Row(path, "", "conflict", "Legacy copy matches multiple source files"));
                        continue;
                    }
                    var matchedSource = exactSourceCopy ? path : matches.Length == 1 ? matches[0].Key : null;

                    if (matchedSource is not null && sourceToCanonical.TryGetValue(matchedSource, out var canonPath))
                    {
                        var fakeEntry = new StateEntry
                        {
                            PairName = pair,
                            RelativePath = matchedSource,
                            TargetPath = path,
                            RemoteId = matchedSource,
                            Kind = EntryKind.File,
                            Status = EntryStatus.Active,
                            FirstSeenUtc = item.MtimeUtc,
                            LastSeenUtc = item.MtimeUtc,
                            SourceSize = item.Size,
                            SourceMtimeUtc = item.MtimeUtc,
                            CopiedSize = item.Size,
                            CopiedMtimeUtc = item.MtimeUtc,
                        };

                        if (canonPath.Equals(path, StringComparison.OrdinalIgnoreCase))
                        {
                            var row = new Row(path, canonPath, "adopt-existing", "adopt-untracked");
                            plan.Rows.Add(row);
                            plan.Work.Add((row, matchedSource, fakeEntry));
                            tracked.Add(path);
                            continue;
                        }
                        else if (target.TryGetValue(canonPath, out var present) && !Matches(present, fakeEntry))
                        {
                            plan.Rows.Add(new Row(path, canonPath, "conflict", "Canonical destination differs from legacy copy"));
                            continue;
                        }
                        else if (plannedDestinations.TryGetValue(canonPath, out var planned) &&
                                 (planned.CopiedSize != fakeEntry.CopiedSize ||
                                  planned.CopiedMtimeUtc is not { } plannedTime ||
                                  Math.Abs((plannedTime - item.MtimeUtc).TotalSeconds) > 2))
                        {
                            plan.Rows.Add(new Row(path, canonPath, "conflict", "Planned canonical copy differs from legacy copy"));
                            continue;
                        }
                        else if (target.ContainsKey(canonPath) || plannedDestinations.ContainsKey(canonPath))
                        {
                            var row = new Row(path, canonPath, "recycle-duplicate-untracked", "matched source metadata and name");
                            plan.Rows.Add(row);
                            plan.Work.Add((row, matchedSource, fakeEntry));
                            tracked.Add(path);
                            continue;
                        }
                        else
                        {
                            var row = new Row(path, canonPath, "move", "adopt-untracked");
                            plan.Rows.Add(row);
                            plan.Work.Add((row, matchedSource, fakeEntry));
                            tracked.Add(path);
                            tracked.Add(canonPath);
                            plannedDestinations[canonPath] = fakeEntry;
                            continue;
                        }
                    }
                }

                if (targetOnlyDestinations.TryGetValue(path, out var destination))
                {
                    bool IsTargetOnlyBlocked(string candidate)
                    {
                        if (tracked.Contains(candidate) || target.ContainsKey(candidate) ||
                            plannedDestinations.ContainsKey(candidate))
                            return true;
                        var parent = Path.GetDirectoryName(candidate);
                        while (!string.IsNullOrEmpty(parent))
                        {
                            if (target.TryGetValue(parent, out var existingParent) &&
                                existingParent.Kind != EntryKind.Directory)
                                return true;
                            parent = Path.GetDirectoryName(parent);
                        }
                        return false;
                    }
                    if (IsTargetOnlyBlocked(destination) &&
                        (source.ContainsKey(path) ||
                         !TryFindUniqueShortPath(targetRoot, destination, limit, IsTargetOnlyBlocked, out destination!)))
                    {
                        plan.Rows.Add(new Row(path, destination ?? targetOnlyDestinations[path], "conflict",
                            "Target-only destination is already occupied or reserved"));
                        continue;
                    }

                    var recorded = new StateEntry
                    {
                        PairName = pair,
                        RelativePath = path,
                        TargetPath = path,
                        Kind = EntryKind.File,
                        Status = EntryStatus.Active,
                        FirstSeenUtc = item.MtimeUtc,
                        CopiedSize = item.Size,
                        CopiedMtimeUtc = item.MtimeUtc
                    };
                    var row = new Row(path, destination, "move-target-only", "shorten target-only file");
                    plan.Rows.Add(row);
                    plan.Work.Add((row, path, recorded));
                    tracked.Add(path);
                    plannedDestinations[destination] = recorded;
                    continue;
                }
                if (targetOnlyFailures.TryGetValue(path, out var reason))
                {
                    plan.Rows.Add(new Row(path, "", "conflict", reason));
                    continue;
                }
            }
            else if (item.Kind == EntryKind.Directory)
            {
                plannedRemovedFiles ??= plan.Work.Where(w => w.State.Kind == EntryKind.File &&
                    w.Row.Action is "move" or "move-retained" or "move-target-only" or "recycle-duplicate" or
                        "recycle-duplicate-state" or "recycle-duplicate-untracked" or "recycle-duplicate-retained")
                    .Select(w => w.Row.OldPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (remainingDirectories is null)
                {
                    remainingDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    trackedFileDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in target.Where(kvp => kvp.Value.Kind == EntryKind.File &&
                                 !plannedRemovedFiles.Contains(kvp.Key) &&
                                 !Path.GetFileName(kvp.Key).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                    {
                        var parent = Path.GetDirectoryName(file.Key);
                        while (!string.IsNullOrEmpty(parent))
                        {
                            remainingDirectories.Add(parent);
                            if (tracked.Contains(file.Key)) trackedFileDirectories.Add(parent);
                            parent = Path.GetDirectoryName(parent);
                        }
                    }
                }
                // Only generated hash variants belong to repair. An unrelated empty target folder
                // may be user-created and must remain untouched.
                if (!remainingDirectories.Contains(path))
                {
                    if (Regex.IsMatch(Path.GetFileName(path), @"_#[0-9a-f]{4,64}$", RegexOptions.IgnoreCase))
                        plan.Rows.Add(new Row(path, "", "recycle-empty-directory", "empty directory"));
                    continue;
                }
                // A directory containing a retained, recorded copy is part of that copy's
                // physical path. Source deletion does not make the parent an orphan.
                if (trackedFileDirectories!.Contains(path)) continue;
            }

            if (!NeedsShortening(path)) continue;
            plan.Rows.Add(new Row(path, "", "untracked", item.Kind.ToString()));
        }
        var touched = plan.Work.Where(w => w.State.Kind == EntryKind.File)
            .Select(w => w.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = source.Where(kvp => kvp.Value.Kind == EntryKind.File && !touched.Contains(kvp.Key) &&
            sourceToCanonical.TryGetValue(kvp.Key, out var canonicalPath) &&
            target.TryGetValue(canonicalPath, out var observed) && observed.Kind == EntryKind.File &&
            observed.Size == kvp.Value.Size).ToList();
        plan.KeepFiles = kept.Count;
        plan.KeepBytes = kept.Sum(kvp => kvp.Value.Size);
        progress?.Report(new RepairProgress("build", state.Count, state.Count));
        return plan;
    }

    public static void Execute(Plan plan, StateStore store,
        IProgress<RepairProgress>? progress = null, Action<Row>? completed = null)
    {
        if (plan.HasWidespreadMappingFailures)
            throw new InvalidOperationException("Repair plan has widespread path-mapping failures; no changes were applied");
        if (plan.IncludeDuplicateCleanup && !RecycleBin.IsAvailableFor(plan.TargetRoot))
            throw new InvalidOperationException("Target repair requires a local Recycle Bin");

        var total = plan.ActionCount;
        var done = 0;
        void Report(Row row)
        {
            completed?.Invoke(row);
            if (++done % 50 == 0 || done == total)
                progress?.Report(new RepairProgress("apply", done, total));
        }

        // Execute moves and state updates first so canonical copies are in place before any
        // opt-in duplicate recycling verifies and removes duplicates.
        var orderedFileWork = plan.Work.Where(w => w.State.Kind == EntryKind.File &&
                     (plan.IncludeDuplicateCleanup || !IsCleanupAction(w.Row.Action)))
            .OrderBy(w => IsCleanupAction(w.Row.Action) ? 1 : 0);

        foreach (var (row, source, recorded) in orderedFileWork)
        {
            var oldFull = Path.Combine(plan.TargetRoot, row.OldPath);
            var newFull = Path.Combine(plan.TargetRoot, row.NewPath);
            if (row.Action is "move" or "move-retained" or "move-target-only")
            {
                if (!Matches(new FileInfo(FsPath(oldFull)), recorded))
                    throw new IOException($"Repair source changed after planning: {oldFull}");
                Directory.CreateDirectory(FsPath(Path.GetDirectoryName(newFull)!));
                if (File.Exists(FsPath(newFull)))
                    throw new IOException($"Repair destination appeared after planning: {newFull}");
                File.Move(FsPath(oldFull), FsPath(newFull));
                if (row.Action == "move-target-only")
                {
                    Report(row);
                    continue;
                }
                try
                {
                    if (row.Detail == "adopt-untracked")
                        store.Upsert(new[] { recorded with { RelativePath = row.NewPath,
                            TargetPath = row.NewPath, RemoteId = source } });
                    else
                        store.RelocateTarget(plan.Pair, row.OldPath, row.NewPath, source);
                }
                catch
                {
                    File.Move(FsPath(newFull), FsPath(oldFull));
                    throw;
                }
            }
            else if (row.Action is "recycle-duplicate" or "recycle-duplicate-state" or "recycle-duplicate-untracked")
            {
                // Recheck metadata immediately before removal; neither an unrelated file nor a changed
                // placeholder may be removed based on an earlier scan.
                var old = new FileInfo(FsPath(oldFull));
                var newer = new FileInfo(FsPath(newFull));
                if (!Matches(old, recorded) || !Matches(newer, recorded) || old.Length != newer.Length ||
                    Math.Abs((old.LastWriteTimeUtc - newer.LastWriteTimeUtc).TotalSeconds) > 2)
                    throw new IOException($"Repair duplicate changed after planning: {oldFull}");
                RecycleLongPath(plan.TargetRoot, oldFull, directory: false);
                if (row.Action != "recycle-duplicate-untracked")
                {
                    if (row.Action == "recycle-duplicate-state")
                        store.Delete(plan.Pair, new[] { row.OldPath });
                    else
                        store.RelocateTarget(plan.Pair, row.OldPath, row.NewPath, source);
                }
            }
            else if (row.Action == "recycle-duplicate-retained")
            {
                // Retained (LocalModified) duplicate of an Active canonical copy: recheck metadata
                // and verify byte-for-byte content equality before sending to the Recycle Bin.
                var old = new FileInfo(FsPath(oldFull));
                var newer = new FileInfo(FsPath(newFull));
                if (!Matches(old, recorded) || !newer.Exists || old.Length != newer.Length)
                    throw new IOException($"Repair retained duplicate changed after planning: {oldFull}");
                var isPlaceholder = CloudFiles.IsPlaceholder(old.Attributes) || CloudFiles.IsPlaceholder(newer.Attributes);
                if (isPlaceholder)
                {
                    if (Math.Abs((old.LastWriteTimeUtc - newer.LastWriteTimeUtc).TotalSeconds) > 2)
                        throw new IOException($"Cannot verify cloud placeholder duplicate without hydration: {oldFull}");
                }
                else if (!FilesHaveIdenticalContent(FsPath(oldFull), FsPath(newFull)))
                {
                    throw new IOException($"Retained duplicate content differs from canonical copy: {oldFull}");
                }
                RecycleLongPath(plan.TargetRoot, oldFull, directory: false);
                store.Delete(plan.Pair, new[] { row.OldPath });
            }
            else if (row.Action == "drop-stale-state")
                store.Delete(plan.Pair, new[] { row.OldPath });
            else if (row.Action == "adopt-existing")
            {
                if (!File.Exists(FsPath(newFull)) || !Matches(new FileInfo(FsPath(newFull)), recorded))
                    throw new IOException($"Repair destination disappeared after planning: {newFull}");
                if (row.Detail == "adopt-untracked")
                    store.Upsert(new[] { recorded with { RelativePath = row.NewPath,
                        TargetPath = row.NewPath, RemoteId = source } });
                else
                    store.RelocateTarget(plan.Pair, row.OldPath, row.NewPath, source);
            }
            Report(row);
        }

        foreach (var (row, source, _) in plan.Work.Where(w => w.State.Kind == EntryKind.Directory)
                     .OrderBy(w => w.Row.OldPath.Length))
        {
            if (row.Action == "drop-duplicate-directory-state")
            {
                store.Delete(plan.Pair, new[] { row.OldPath });
                Report(row);
                continue;
            }
            var newFull = Path.Combine(plan.TargetRoot, row.NewPath);
            Directory.CreateDirectory(FsPath(newFull));
            store.RelocateTarget(plan.Pair, row.OldPath, row.NewPath, source);
            Report(row);
        }

        foreach (var row in plan.Work.Where(w => plan.IncludeDuplicateCleanup && w.State.Kind == EntryKind.Directory)
                     .OrderByDescending(w => w.Row.OldPath.Length).Select(w => w.Row))
        {
            var oldFull = Path.Combine(plan.TargetRoot, row.OldPath);
            if (Directory.Exists(FsPath(oldFull)) && !Directory.EnumerateFileSystemEntries(FsPath(oldFull)).Any())
                RecycleLongPath(plan.TargetRoot, oldFull, directory: true);
        }

        foreach (var row in plan.Rows.Where(r => plan.IncludeDuplicateCleanup && r.Action == "recycle-cloud-duplicate"))
        {
            var oldFull = Path.Combine(plan.TargetRoot, row.OldPath);
            if (File.Exists(FsPath(oldFull)))
            {
                var match = Regex.Match(row.OldPath, @"^(.*) \(\d+\)(\.[^.\\]*)$");
                var original = Path.Combine(plan.TargetRoot, match.Groups[1].Value + match.Groups[2].Value);
                var oldInfo = new FileInfo(FsPath(oldFull));
                var originalInfo = new FileInfo(FsPath(original));
                if (!match.Success || !originalInfo.Exists || oldInfo.Length != originalInfo.Length ||
                    Math.Abs((oldInfo.LastWriteTimeUtc - originalInfo.LastWriteTimeUtc).TotalSeconds) > 2)
                    throw new IOException($"Repair duplicate changed after planning: {oldFull}");
                RecycleLongPath(plan.TargetRoot, oldFull, directory: false);
            }
            Report(row);
        }

        foreach (var row in plan.Rows.Where(r => plan.IncludeDuplicateCleanup && r.Action == "recycle-empty-directory")
                     .OrderByDescending(r => r.OldPath.Length))
        {
            var oldFull = Path.Combine(plan.TargetRoot, row.OldPath);
            if (Directory.Exists(FsPath(oldFull)))
            {
                var entries = Directory.EnumerateFileSystemEntries(FsPath(oldFull)).ToList();
                if (entries.All(e => Path.GetFileName(e).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var e in entries)
                        RecycleLongPath(plan.TargetRoot, e, directory: false);
                }
                if (!Directory.EnumerateFileSystemEntries(FsPath(oldFull)).Any())
                    RecycleLongPath(plan.TargetRoot, oldFull, directory: true);
            }
            Report(row);
        }

        if (plan.Conflicts == 0 && !plan.SkippedCleanupNeedsRepair)
            store.ClearRepairRequired(plan.Pair);
    }

    public static bool HasLegacyHash(string targetPath, string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return false;
        const string pattern = @"_#[0-9a-f]{4,64}(?:\.|\\|/|$)";
        if (!Regex.IsMatch(targetPath, pattern, RegexOptions.IgnoreCase))
            return false;

        if (sourcePath is not null && Regex.IsMatch(sourcePath, pattern, RegexOptions.IgnoreCase))
        {
            var targetSegments = targetPath.Split('\\', '/');
            var sourceSegments = sourcePath.Split('\\', '/');
            var allIdentical = true;
            for (var i = 0; i < targetSegments.Length; i++)
            {
                var tSeg = targetSegments[i];
                if (Regex.IsMatch(tSeg, @"_#[0-9a-f]{4,64}(?:\.|$)", RegexOptions.IgnoreCase))
                {
                    if (i >= sourceSegments.Length || !string.Equals(tSeg, sourceSegments[i], StringComparison.OrdinalIgnoreCase))
                    {
                        allIdentical = false;
                        break;
                    }
                }
            }
            if (allIdentical) return false;
        }
        return true;
    }

    public static Plan BuildLegacyRecovery(
        string pair,
        string targetRoot,
        int limit,
        IReadOnlyDictionary<string, ScanEntry> source,
        IReadOnlyDictionary<string, ScanEntry> target,
        IReadOnlyDictionary<string, StateEntry> state,
        IProgress<RepairProgress>? progress = null)
    {
        var plan = new Plan
        {
            Pair = pair,
            TargetRoot = Path.GetFullPath(targetRoot),
            MaxPathLength = limit,
            SourceFileCount = source.Values.Count(e => e.Kind == EntryKind.File),
            SourceEntryCount = source.Count,
            IncludeDuplicateCleanup = false
        };

        var canonical = PathShortener.MapEntries(source, targetRoot, true, limit, null, null,
            out var mappedToSource, (path, detail) => plan.Rows.Add(new Row(path, "", "conflict", detail)));
        plan.MappingFailures = plan.Rows.Count;
        plan.CheckedPaths = canonical.Count;
        plan.TooLongPaths = canonical.Keys.Count(p => Path.Combine(targetRoot, p).Length > limit ||
            p.Split('\\', '/').Any(s => s.EndsWith(' ') || s.EndsWith('.')));
        plan.DuplicatePaths = canonical.Count - canonical.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (plan.TooLongPaths != 0 || plan.DuplicatePaths != 0)
            throw new InvalidOperationException("Repair canonical path self-check failed");

        var sourceToCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in canonical.Keys)
            sourceToCanonical[mappedToSource.GetValueOrDefault(path) ?? path] = path;

        var plannedDestinations = new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase);
        var processed = 0;

        foreach (var entry in state.Values.OrderBy(e => e.Kind == EntryKind.Directory ? 0 : 1)
                     .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            if (++processed % 5000 == 0)
                progress?.Report(new RepairProgress("build", processed, state.Count));

            var sourcePath = entry.RemoteId ?? entry.RelativePath;
            var oldPath = entry.TargetPath ?? entry.RelativePath;

            if (!HasLegacyHash(oldPath, sourcePath))
                continue;

            if (entry.Status == EntryStatus.Tombstone)
                continue;

            if (entry.Status == EntryStatus.LocalModified)
            {
                plan.Rows.Add(new Row(oldPath, "", "conflict", "Local-modified entry cannot be renamed safely"));
                continue;
            }

            if (entry.Status != EntryStatus.Active)
            {
                plan.Rows.Add(new Row(oldPath, "", "conflict", $"Status conflict: {entry.Status}"));
                continue;
            }

            if (!sourceToCanonical.TryGetValue(sourcePath, out var newPath))
            {
                plan.Rows.Add(new Row(oldPath, "", "conflict", "Source entry is missing from source tree"));
                continue;
            }

            if (oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!target.TryGetValue(oldPath, out var observedOld))
            {
                plan.Rows.Add(new Row(oldPath, newPath, "conflict", "Recorded copy is absent from target disk"));
                continue;
            }

            if (entry.Kind == EntryKind.File && !Matches(observedOld, entry))
            {
                plan.Rows.Add(new Row(oldPath, newPath, "conflict", "Recorded copy differs from target disk"));
                continue;
            }

            if (entry.Kind == EntryKind.Directory && observedOld.Kind != EntryKind.Directory)
            {
                plan.Rows.Add(new Row(oldPath, newPath, "conflict", "Recorded directory is not a directory on target disk"));
                continue;
            }

            var fullNew = Path.Combine(targetRoot, newPath);
            var fullRoot = Path.GetFullPath(targetRoot).TrimEnd('\\', '/');
            var fullNewNormalized = Path.GetFullPath(fullNew);
            if (!fullNewNormalized.StartsWith(fullRoot + "\\", StringComparison.OrdinalIgnoreCase) &&
                !fullNewNormalized.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                plan.Rows.Add(new Row(oldPath, newPath, "conflict", "Target path escapes target root"));
                continue;
            }

            if (fullNew.Length > limit || PathShortener.HasInvalidOrLongSegment(newPath))
            {
                plan.Rows.Add(new Row(oldPath, newPath, "conflict", "Target path exceeds limit or has invalid segment"));
                continue;
            }

            if (target.TryGetValue(newPath, out _) && !string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
            {
                plan.Rows.Add(new Row(oldPath, newPath, "conflict", "Destination already exists on target disk"));
                continue;
            }

            if (plannedDestinations.TryGetValue(newPath, out _))
            {
                plan.Rows.Add(new Row(oldPath, newPath, "conflict", "Destination is reserved by another item"));
                continue;
            }

            if (state.TryGetValue(newPath, out var existingOwner) &&
                !string.Equals(existingOwner.RemoteId ?? existingOwner.RelativePath, sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                plan.Rows.Add(new Row(oldPath, newPath, "conflict", "Destination belongs to another tracked source"));
                continue;
            }

            var row = new Row(oldPath, newPath, "move", "migrate-legacy-hash");
            plan.Rows.Add(row);
            plan.Work.Add((row, sourcePath, entry));
            plannedDestinations[newPath] = entry;
        }

        return plan;
    }

    public static void ExecuteLegacyRecovery(Plan plan, StateStore store,
        IProgress<RepairProgress>? progress = null, Action<Row>? completed = null)
    {
        if (plan.HasWidespreadMappingFailures)
            throw new InvalidOperationException("Repair plan has widespread path-mapping failures; no changes were applied");

        var total = plan.ActionCount;
        var done = 0;
        void Report(Row row)
        {
            completed?.Invoke(row);
            if (++done % 50 == 0 || done == total)
                progress?.Report(new RepairProgress("apply", done, total));
        }

        var physicalDirMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string ResolvePhysicalPath(string relativePath)
        {
            var current = relativePath;
            foreach (var (oldDir, newDir) in physicalDirMap.OrderByDescending(kv => kv.Key.Length))
            {
                if (current.Equals(oldDir, StringComparison.OrdinalIgnoreCase))
                    return newDir;
                if (current.StartsWith(oldDir + "\\", StringComparison.OrdinalIgnoreCase))
                    return newDir + current.Substring(oldDir.Length);
            }
            return current;
        }

        // 1. Move all files first
        foreach (var (row, source, recorded) in plan.Work.Where(w => w.State.Kind == EntryKind.File))
        {
            var actualOld = ResolvePhysicalPath(row.OldPath);
            var oldFull = Path.Combine(plan.TargetRoot, actualOld);
            var newFull = Path.Combine(plan.TargetRoot, row.NewPath);

            var fi = new FileInfo(FsPath(oldFull));
            if (!Matches(fi, recorded))
                throw new IOException($"Repair source changed after planning: {oldFull}");

            Directory.CreateDirectory(FsPath(Path.GetDirectoryName(newFull)!));
            if (File.Exists(FsPath(newFull)))
                throw new IOException($"Repair destination appeared after planning: {newFull}");

            File.Move(FsPath(oldFull), FsPath(newFull));
            try
            {
                store.RelocateTarget(plan.Pair, row.OldPath, row.NewPath, source);
            }
            catch
            {
                File.Move(FsPath(newFull), FsPath(oldFull));
                throw;
            }
            Report(row);
        }

        // 2. Relocate directories in state and ensure target directory exists
        foreach (var (row, source, _) in plan.Work.Where(w => w.State.Kind == EntryKind.Directory)
                     .OrderBy(w => w.Row.OldPath.Length))
        {
            var newFull = Path.Combine(plan.TargetRoot, row.NewPath);
            Directory.CreateDirectory(FsPath(newFull));
            store.RelocateTarget(plan.Pair, row.OldPath, row.NewPath, source);
            Report(row);
        }

        // 3. Clean up empty old directories from deepest to shallowest
        foreach (var (row, _, _) in plan.Work.Where(w => w.State.Kind == EntryKind.Directory)
                     .OrderByDescending(w => w.Row.OldPath.Length))
        {
            var actualOld = ResolvePhysicalPath(row.OldPath);
            var oldFull = Path.Combine(plan.TargetRoot, actualOld);
            var newFull = Path.Combine(plan.TargetRoot, row.NewPath);
            if (Directory.Exists(FsPath(oldFull)) &&
                !string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase) &&
                !Directory.EnumerateFileSystemEntries(FsPath(oldFull)).Any())
            {
                if (RecycleBin.IsAvailableFor(plan.TargetRoot))
                    RecycleLongPath(plan.TargetRoot, oldFull, directory: true);
                else
                    Directory.Delete(FsPath(oldFull));
            }
        }
    }

    public static void WriteCsv(Plan plan, string reportPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        using var writer = new StreamWriter(reportPath, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine("old_path,new_path,action,detail");
        foreach (var row in plan.Rows)
            writer.WriteLine(string.Join(",", Csv(row.OldPath), Csv(row.NewPath),
                Csv(!plan.IncludeDuplicateCleanup && IsCleanupAction(row.Action) ? "skip-" + row.Action : row.Action),
                Csv(row.Detail ?? "")));
    }

    private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static bool LooksLikeShortenedCopy(string targetPath, string sourcePath)
    {
        var targetParts = targetPath.Split('\\', '/');
        var sourceParts = sourcePath.Split('\\', '/');
        if (targetParts.Length != sourceParts.Length) return false;
        for (var i = 0; i < targetParts.Length; i++)
        {
            var targetPart = targetParts[i];
            var sourcePart = sourceParts[i];
            var tag = Regex.Match(targetPart, @"_#[0-9a-f]{4,64}(?=\.|$)", RegexOptions.IgnoreCase);
            if (!tag.Success)
            {
                if (!targetPart.Equals(sourcePart, StringComparison.OrdinalIgnoreCase)) return false;
                continue;
            }
            var prefix = targetPart[..tag.Index];
            if (!sourcePart.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            if (i == targetParts.Length - 1 &&
                !Path.GetExtension(targetPart).Equals(Path.GetExtension(sourcePart),
                    StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static (long Size, int Depth, string Extension, string Prefix) FileSignature(string path, long size)
    {
        var name = Path.GetFileName(path);
        return (size, path.Count(c => c is '\\' or '/') + 1,
            Path.GetExtension(name).ToLowerInvariant(),
            name[..Math.Min(3, name.Length)].ToLowerInvariant());
    }

    private static bool TryFindUniqueShortPath(string targetRoot, string desiredRelativePath, int limit,
        Func<string, bool> isOccupied, out string uniqueRelativePath)
    {
        uniqueRelativePath = desiredRelativePath;
        var dir = Path.GetDirectoryName(desiredRelativePath) ?? "";
        var fileName = Path.GetFileName(desiredRelativePath);
        var ext = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var parentFull = string.IsNullOrEmpty(dir) ? targetRoot.TrimEnd('\\', '/') : Path.Combine(targetRoot, dir);
        var maxNameChars = limit - parentFull.Length - 1;
        if (maxNameChars <= ext.Length + 4) return false;

        for (var n = 2; n <= 999; n++)
        {
            var suffix = $" ({n})";
            var maxStemChars = maxNameChars - ext.Length - suffix.Length;
            if (maxStemChars < 1) return false;

            var trimmedStem = stem.Length > maxStemChars ? stem[..maxStemChars] : stem;
            var maxStemBytes = PathShortener.MaxSegmentUtf8Bytes -
                Encoding.UTF8.GetByteCount(suffix) - Encoding.UTF8.GetByteCount(ext);
            if (maxStemBytes < 1) return false;

            trimmedStem = PathShortener.TruncateToUtf8Bytes(trimmedStem, maxStemBytes).TrimEnd(' ', '.');
            if (trimmedStem.Length == 0) trimmedStem = "_";

            var candidateName = trimmedStem + suffix + ext;
            if (candidateName.EndsWith('.') || candidateName.EndsWith(' ')) continue;
            var candidate = string.IsNullOrEmpty(dir) ? candidateName : Path.Combine(dir, candidateName);
            if (Path.Combine(targetRoot, candidate).Length > limit || PathShortener.HasInvalidOrLongSegment(candidate))
                continue;
            if (!isOccupied(candidate))
            {
                uniqueRelativePath = candidate;
                return true;
            }
        }
        return false;
    }

    private static bool FilesHaveIdenticalContent(string pathA, string pathB)
    {
        using var a = new FileStream(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
        using var b = new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
        if (a.Length != b.Length) return false;
        var bufA = new byte[65536];
        var bufB = new byte[65536];
        while (true)
        {
            var readA = ReadFull(a, bufA);
            var readB = ReadFull(b, bufB);
            if (readA != readB) return false;
            if (readA == 0) return true;
            if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readB))) return false;
        }
    }

    private static int ReadFull(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static bool Matches(ScanEntry actual, StateEntry recorded) =>
        actual.Kind == EntryKind.File && actual.Size == recorded.CopiedSize &&
        recorded.CopiedMtimeUtc is { } mtime &&
        Math.Abs((actual.MtimeUtc - mtime).TotalSeconds) <= 2;

    private static bool Matches(FileInfo actual, StateEntry recorded) =>
        actual.Exists && actual.Length == recorded.CopiedSize &&
        recorded.CopiedMtimeUtc is { } mtime &&
        Math.Abs((actual.LastWriteTimeUtc - mtime.UtcDateTime).TotalSeconds) <= 2;

    private static string FsPath(string fullPath)
    {
        if (!OperatingSystem.IsWindows() || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)) return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    private static void RecycleLongPath(string targetRoot, string oldPath, bool directory)
    {
        // SHFileOperation rejects \\?\ extended-length prefixes (returns 0x7C / DE_INVALIDFILES)
        // and is limited by MAX_PATH. Strip the prefix first; if the normalized path still
        // exceeds MAX_PATH, move it to a short temporary name inside the same sync root.
        var normalized = StripExtendedPrefix(oldPath);
        if (normalized.Length < 259)
        {
            RecycleBin.Send(normalized);
            return;
        }
        var temporary = Path.Combine(StripExtendedPrefix(targetRoot), ".wfs-repair-" + Guid.NewGuid().ToString("N"));
        if (directory) Directory.Move(FsPath(normalized), FsPath(temporary));
        else File.Move(FsPath(normalized), FsPath(temporary));
        try { RecycleBin.Send(temporary); }
        catch
        {
            if (directory) Directory.Move(FsPath(temporary), FsPath(normalized));
            else File.Move(FsPath(temporary), FsPath(normalized));
            throw;
        }
    }
}
