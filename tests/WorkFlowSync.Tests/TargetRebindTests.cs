using WorkFlowSync.Core;
using WorkFlowSync.Core.Config;
using WorkFlowSync.Core.Execution;
using WorkFlowSync.Core.Logging;
using WorkFlowSync.Core.Model;
using WorkFlowSync.Core.Planning;
using WorkFlowSync.Core.Scanning;
using WorkFlowSync.Core.State;
using Xunit;

namespace WorkFlowSync.Tests;

public sealed class TargetRebindTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-rebind-" + Guid.NewGuid().ToString("N"));

    public TargetRebindTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Build_ClassifiesActiveShiftedMatchedMismatchMissingAndNonActive()
    {
        var tOld = new DateTimeOffset(2026, 10, 18, 10, 0, 0, TimeSpan.Zero);
        var tNew = new DateTimeOffset(2026, 10, 29, 15, 0, 0, TimeSpan.Zero);

        var state = new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["shifted.pdf"] = FileEntry("shifted.pdf", EntryStatus.Active, 100, tOld),
            ["short_#12345678.pdf"] = FileEntry("short_#12345678.pdf", EntryStatus.Active, 200, tOld,
                targetPath: "short_#12345678.pdf", remoteId: "very_long_original.pdf"),
            ["matched.pdf"] = FileEntry("matched.pdf", EntryStatus.Active, 300, tOld),
            ["size_changed.pdf"] = FileEntry("size_changed.pdf", EntryStatus.Active, 400, tOld),
            ["missing.pdf"] = FileEntry("missing.pdf", EntryStatus.Active, 500, tOld),
            ["deleted.pdf"] = FileEntry("deleted.pdf", EntryStatus.Tombstone, 600, tOld),
            ["edited.pdf"] = FileEntry("edited.pdf", EntryStatus.LocalModified, 700, tOld),
            ["folder"] = new StateEntry
            {
                PairName = "p",
                RelativePath = "folder",
                Kind = EntryKind.Directory,
                Status = EntryStatus.Active,
                FirstSeenUtc = tOld,
                LastSeenUtc = tOld,
            },
        };

        var target = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["shifted.pdf"] = ScanFile("shifted.pdf", 100, tNew),
            ["short_#12345678.pdf"] = ScanFile("short_#12345678.pdf", 200, tNew),
            ["matched.pdf"] = ScanFile("matched.pdf", 300, tOld.AddSeconds(1)),
            ["size_changed.pdf"] = ScanFile("size_changed.pdf", 405, tNew),
            ["deleted.pdf"] = ScanFile("deleted.pdf", 600, tNew),
            ["edited.pdf"] = ScanFile("edited.pdf", 700, tNew),
        };

        using var plan = TargetRebind.Build("p", _root, target, state);

        Assert.Equal(2, plan.RebindFiles);
        Assert.Equal(300, plan.RebindBytes);
        Assert.Equal(1, plan.AlreadyMatched);
        Assert.Equal(1, plan.SizeMismatches);
        Assert.Equal(1, plan.MissingOnTarget);
        Assert.Equal(2, plan.SkippedNonActive);
        Assert.Contains(plan.Rows, r => r.Path == "shifted.pdf" && r.Action == "rebind");
        Assert.Contains(plan.Rows, r => r.Path == "short_#12345678.pdf" && r.Action == "rebind");
        Assert.Contains(plan.Rows, r => r.Path == "size_changed.pdf" && r.Action == "conflict");
        Assert.Contains(plan.Rows, r => r.Path == "missing.pdf" && r.Action == "missing");
    }

    [Fact]
    public void Execute_UpdatesOnlyCopiedMtimeForActiveAndPreservesInvariants()
    {
        var dbPath = Path.Combine(_root, "state.db");
        var firstSeen = new DateTimeOffset(2025, 1, 10, 8, 0, 0, TimeSpan.Zero);
        var srcMtime = new DateTimeOffset(2026, 10, 18, 10, 0, 0, TimeSpan.Zero);
        var newTargetMtime = new DateTimeOffset(2026, 10, 29, 15, 26, 5, TimeSpan.Zero);

        using (var store = new StateStore(dbPath))
        {
            store.Upsert(new[]
            {
                new StateEntry
                {
                    PairName = "p",
                    RelativePath = "doc.pdf",
                    TargetPath = "doc.pdf",
                    RemoteId = "orig_doc.pdf",
                    Kind = EntryKind.File,
                    Status = EntryStatus.Active,
                    FirstSeenUtc = firstSeen,
                    LastSeenUtc = srcMtime,
                    SourceSize = 1234,
                    SourceMtimeUtc = srcMtime,
                    CopiedSize = 1234,
                    CopiedMtimeUtc = srcMtime,
                },
                FileEntry("tomb.pdf", EntryStatus.Tombstone, 500, srcMtime, firstSeen),
                FileEntry("local.pdf", EntryStatus.LocalModified, 600, srcMtime, firstSeen),
            });

            var state = store.Load("p");
            var target = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["doc.pdf"] = ScanFile("doc.pdf", 1234, newTargetMtime),
                ["tomb.pdf"] = ScanFile("tomb.pdf", 500, newTargetMtime),
                ["local.pdf"] = ScanFile("local.pdf", 600, newTargetMtime),
            };

            using var plan = TargetRebind.Build("p", _root, target, state);
            var updated = TargetRebind.Execute(plan, store);
            Assert.Equal(1, updated);
        }

        using (var store = new StateStore(dbPath, readOnly: true))
        {
            var reloaded = store.Load("p");
            var doc = reloaded["doc.pdf"];
            Assert.Equal(EntryStatus.Active, doc.Status);
            Assert.Equal(firstSeen, doc.FirstSeenUtc);
            Assert.Equal(srcMtime, doc.SourceMtimeUtc);
            Assert.Equal(1234, doc.CopiedSize);
            Assert.Equal(newTargetMtime, doc.CopiedMtimeUtc);
            Assert.Equal("orig_doc.pdf", doc.RemoteId);

            Assert.Equal(EntryStatus.Tombstone, reloaded["tomb.pdf"].Status);
            Assert.Equal(srcMtime, reloaded["tomb.pdf"].CopiedMtimeUtc);
            Assert.Equal(EntryStatus.LocalModified, reloaded["local.pdf"].Status);
            Assert.Equal(srcMtime, reloaded["local.pdf"].CopiedMtimeUtc);
        }
    }

    [Fact]
    public void EndToEnd_RebindPreventsFalseLocalModifiedAndRepairConflicts()
    {
        var source = Path.Combine(_root, "src");
        var target = Path.Combine(_root, "dst");
        var configPath = Path.Combine(_root, "config.json");
        var statePath = Path.Combine(_root, "state.db");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);

        var fileName = "sample.pdf";
        var content = new byte[512];
        new Random(42).NextBytes(content);
        File.WriteAllBytes(Path.Combine(source, fileName), content);
        var origTime = new DateTime(2026, 10, 18, 10, 17, 30, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(source, fileName), origTime);

        var pair = new FolderPair
        {
            Name = "MovedPair",
            Enabled = true,
            Source = source,
            Target = target,
            Mode = SyncMode.Mirror,
            ShortenLongPaths = false,
        };
        var cfg = new SyncConfig
        {
            Pairs = new List<FolderPair> { pair },
            StatePath = statePath,
            LogPath = Path.Combine(_root, "logs"),
        };
        ConfigFile.Save(cfg, configPath);

        var log = new MemorySyncLog();
        // 1. Initial sync copies file and records origTime.
        var pass1 = new SyncRunner(cfg, configPath, log).Run(dryRun: false, forceBackfill: false, CancellationToken.None);
        Assert.Equal(0, pass1.Errors);
        Assert.Equal(1, pass1.Pairs[0].Execution!.FilesCopied);

        // 2. Simulate moving target to another cloud drive where mtime shifts by 11 days.
        var shiftedTime = origTime.AddDays(11);
        File.SetLastWriteTimeUtc(Path.Combine(target, fileName), shiftedTime);

        // Pause pair before running rebind.
        pair.Enabled = false;
        ConfigFile.Save(cfg, configPath);

        var runner = new RepairRunner(pair, cfg, configPath, statePath, log);
        using (var rebindPlan = runner.PrepareTargetRebind())
        {
            Assert.Equal(1, rebindPlan.RebindFiles);
            Assert.Equal(0, rebindPlan.SizeMismatches);

            var csvPath = Path.Combine(_root, "rebind.csv");
            TargetRebind.WriteCsv(rebindPlan, csvPath);
            var csvText = File.ReadAllText(csvPath);
            Assert.Contains("path,size,recorded_mtime_utc,target_mtime_utc,action,detail", csvText);
            Assert.Contains("sample.pdf", csvText);
            Assert.Contains("\"rebind\"", csvText);

            var updated = runner.ApplyTargetRebind(rebindPlan);
            Assert.Equal(1, updated);
        }

        // 3. Resume pair and run sync: file must stay Active/unchanged, NOT LocalModified.
        pair.Enabled = true;
        ConfigFile.Save(cfg, configPath);

        var pass2 = new SyncRunner(cfg, configPath, log).Run(dryRun: false, forceBackfill: false, CancellationToken.None);
        Assert.Equal(0, pass2.Errors);
        Assert.Equal(0, pass2.Pairs[0].Plan!.LocalModified);
        Assert.Equal(1, pass2.Pairs[0].Plan!.Unchanged);
    }

    private static StateEntry FileEntry(string path, EntryStatus status, long size, DateTimeOffset mtime,
        DateTimeOffset? firstSeen = null, string? targetPath = null, string? remoteId = null) => new()
    {
        PairName = "p",
        RelativePath = path,
        TargetPath = targetPath ?? path,
        RemoteId = remoteId,
        Kind = EntryKind.File,
        Status = status,
        FirstSeenUtc = firstSeen ?? mtime,
        LastSeenUtc = mtime,
        SourceSize = size,
        SourceMtimeUtc = mtime,
        CopiedSize = size,
        CopiedMtimeUtc = mtime,
    };

    private static ScanEntry ScanFile(string path, long size, DateTimeOffset mtime) => new()
    {
        RelativePath = path,
        Kind = EntryKind.File,
        Size = size,
        MtimeUtc = mtime,
        CtimeUtc = mtime,
    };
}
