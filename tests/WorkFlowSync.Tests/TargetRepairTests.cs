using WorkFlowSync.Core.Execution;
using WorkFlowSync.Core.Model;
using WorkFlowSync.Core.Planning;
using WorkFlowSync.Core.Scanning;
using WorkFlowSync.Core.State;

namespace WorkFlowSync.Tests;

public sealed class TargetRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-repair-" + Guid.NewGuid().ToString("N"));

    public TargetRepairTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Repair_previews_moving_a_safe_length_legacy_hash_copy_to_a_readable_name()
    {
        var original = new string('С', 70) + ".pdf";
        var legacy = "ССС_#12345678.pdf";
        var now = DateTimeOffset.UtcNow;
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = now }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [legacy] = new() { RelativePath = legacy, Kind = EntryKind.File, Size = 5, MtimeUtc = now }
        };
        var state = new Dictionary<string, StateEntry>
        {
            [legacy] = new()
            {
                PairName = "pair",
                RelativePath = legacy,
                TargetPath = legacy,
                RemoteId = original,
                Kind = EntryKind.File,
                Status = EntryStatus.Active,
                FirstSeenUtc = now,
                CopiedSize = 5,
                CopiedMtimeUtc = now
            }
        };

        var plan = TargetRepair.Build("pair", _root, _root.Length + 40, source, target, state);
        var move = Assert.Single(plan.Rows, row => row.Action == "move");

        Assert.Equal(legacy, move.OldPath);
        Assert.DoesNotContain("_#", move.NewPath);
        Assert.True(Path.Combine(_root, move.NewPath).Length <= _root.Length + 40);
    }

    [Fact]
    public void Unmappable_file_becomes_a_plan_conflict_without_hiding_safe_work()
    {
        var targetRoot = @"C:\" + new string('R', 230);
        var safe = "ok";
        var impossible = new string('L', 80) + ".xlsx";
        var source = new Dictionary<string, ScanEntry>
        {
            [safe] = new() { RelativePath = safe, Kind = EntryKind.File },
            [impossible] = new() { RelativePath = impossible, Kind = EntryKind.File },
        };

        var plan = TargetRepair.Build("pair", targetRoot, 240, source,
            new Dictionary<string, ScanEntry>(), new Dictionary<string, StateEntry>());

        Assert.Equal(1, plan.Conflicts);
        Assert.Contains(plan.Rows, row => row.Action == "conflict" && row.OldPath == impossible);
        Assert.Equal(1, plan.CheckedPaths);
        Assert.Equal(0, plan.TooLongPaths);
        Assert.Equal(0, plan.ShortHashes);
    }

    [Fact]
    public void Deep_tree_does_not_mark_short_root_as_unmappable()
    {
        var targetRoot = @"C:\" + new string('R', 62);
        var directories = Enumerable.Range(1, 10).Select(i => $"folder_{i:D2}_long_name").ToArray();
        var deepFile = string.Join("\\", directories) + "\\document.txt";
        var source = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i <= directories.Length; i++)
        {
            var path = string.Join("\\", directories.Take(i));
            source[path] = new ScanEntry { RelativePath = path, Kind = EntryKind.Directory };
        }
        source[deepFile] = new ScanEntry { RelativePath = deepFile, Kind = EntryKind.File };

        var plan = TargetRepair.Build("pair", targetRoot, 240, source,
            new Dictionary<string, ScanEntry>(), new Dictionary<string, StateEntry>());

        Assert.DoesNotContain(plan.Rows, r => r.Action == "conflict" && r.OldPath == directories[0]);
        Assert.Equal(0, plan.Conflicts);
        Assert.Equal(source.Count, plan.CheckedPaths);
        Assert.Equal(0, plan.TooLongPaths);
    }

    [Fact]
    public void Impossible_deep_branch_does_not_hide_a_safe_sibling()
    {
        var targetRoot = @"C:\" + new string('R', 62);
        var source = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["Root"] = new() { RelativePath = "Root", Kind = EntryKind.Directory },
            ["Root\\safe.txt"] = new() { RelativePath = "Root\\safe.txt", Kind = EntryKind.File }
        };
        var dir = "Root";
        for (var i = 0; i < 12; i++)
        {
            dir += $"\\very_long_folder_{i:D2}";
            source[dir] = new ScanEntry { RelativePath = dir, Kind = EntryKind.Directory };
        }
        source[dir + "\\deep.txt"] = new ScanEntry { RelativePath = dir + "\\deep.txt", Kind = EntryKind.File };

        var plan = TargetRepair.Build("pair", targetRoot, 150, source,
            new Dictionary<string, ScanEntry>(), new Dictionary<string, StateEntry>());

        Assert.Contains(plan.Rows, r => r.Action == "conflict" && r.OldPath.EndsWith("deep.txt"));
        Assert.DoesNotContain(plan.Rows, r => r.Action == "conflict" && r.OldPath == "Root");
        Assert.Equal(0, plan.TooLongPaths);
        Assert.False(plan.HasWidespreadMappingFailures);
    }

    [Fact]
    public void Many_deep_branches_do_not_create_a_cascade_of_root_conflicts()
    {
        var source = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase);
        for (var branch = 0; branch < 51; branch++)
        {
            var path = $"root_{branch:D2}";
            source[path] = new ScanEntry { RelativePath = path, Kind = EntryKind.Directory };
            for (var depth = 0; depth < 9; depth++)
            {
                path += $"\\nested_folder_{depth:D2}";
                source[path] = new ScanEntry { RelativePath = path, Kind = EntryKind.Directory };
            }
            path += "\\document.txt";
            source[path] = new ScanEntry { RelativePath = path, Kind = EntryKind.File };
        }

        var plan = TargetRepair.Build("pair", @"C:\" + new string('R', 62), 240, source,
            new Dictionary<string, ScanEntry>(), new Dictionary<string, StateEntry>());

        Assert.Equal(0, plan.MappingFailures);
        Assert.Equal(source.Count, plan.CheckedPaths);
        Assert.Equal(0, plan.TooLongPaths);
    }

    [Fact]
    public void Widespread_mapping_failures_block_repair_before_any_write()
    {
        var targetRoot = @"C:\" + new string('R', 230);
        var source = Enumerable.Range(0, 101).ToDictionary(i => $"long-file-{i:D3}.txt",
            i => new ScanEntry { RelativePath = $"long-file-{i:D3}.txt", Kind = EntryKind.File });
        var plan = TargetRepair.Build("pair", targetRoot, 240, source,
            new Dictionary<string, ScanEntry>(), new Dictionary<string, StateEntry>());

        Assert.True(plan.HasWidespreadMappingFailures);
        Assert.Equal(101, plan.MappingFailures);
        using var store = new StateStore(Path.Combine(_root, "guard-state.db"));
        Assert.Throws<InvalidOperationException>(() => TargetRepair.Execute(plan, store));
        Assert.Empty(store.Load("pair"));
    }

    [Fact]
    public void Untracked_legacy_hash_copy_is_recycled_after_tracked_copy_moves()
    {
        var original = new string('C', 100) + ".txt";
        var legacy = "CCC_#12345678.txt";
        var now = DateTimeOffset.UtcNow;
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new()
            {
                RelativePath = original,
                Kind = EntryKind.File,
                Size = 5,
                MtimeUtc = now
            }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new()
            {
                RelativePath = original,
                Kind = EntryKind.File,
                Size = 5,
                MtimeUtc = now
            },
            [legacy] = new()
            {
                RelativePath = legacy,
                Kind = EntryKind.File,
                Size = 5,
                MtimeUtc = now
            },
        };
        var state = new Dictionary<string, StateEntry>
        {
            [original] = new()
            {
                PairName = "pair",
                RelativePath = original,
                TargetPath = original,
                Kind = EntryKind.File,
                FirstSeenUtc = now,
                CopiedSize = 5,
                CopiedMtimeUtc = now
            }
        };

        var plan = TargetRepair.Build("pair", _root, _root.Length + 40, source, target, state);
        Assert.Single(plan.Rows, r => r.Action == "move");
        Assert.Single(plan.Rows, r => r.Action == "recycle-duplicate-untracked");
        Assert.Equal(0, plan.Conflicts);
        Assert.Equal(1, plan.RecycleFiles);
    }

    [Fact]
    public void Fifty_four_files_reuse_existing_full_copies_and_recycle_old_hash_variants()
    {
        var targetRoot = @"C:\" + new string('R', 62);
        var ancestor = string.Join("\\", new string('A', 17), new string('B', 70),
            new string('C', 19), new string('D', 19));
        var fullDir = ancestor + "\\" + new string('E', 56);
        var oldDir = ancestor + "\\EEE_#123456";
        var now = DateTimeOffset.UtcNow;
        var source = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase);
        var target = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [fullDir] = new() { RelativePath = fullDir, Kind = EntryKind.Directory },
            [oldDir] = new() { RelativePath = oldDir, Kind = EntryKind.Directory },
        };
        var state = new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 54; i++)
        {
            var name = new string('F', 41) + $"_{2017 + i / 12:D4}_{i % 12 + 1:D2}.xlsx";
            var original = fullDir + "\\" + name;
            var legacy = oldDir + "\\FFF_#" + i.ToString("x8") + ".xlsx";
            source[original] = new ScanEntry
            {
                RelativePath = original,
                Kind = EntryKind.File,
                Size = 1000 + i,
                MtimeUtc = now
            };
            target[original] = new ScanEntry
            {
                RelativePath = original,
                Kind = EntryKind.File,
                Size = 1000 + i,
                MtimeUtc = now
            };
            target[legacy] = new ScanEntry
            {
                RelativePath = legacy,
                Kind = EntryKind.File,
                Size = 1000 + i,
                MtimeUtc = now
            };
            state[original] = new StateEntry
            {
                PairName = "pair",
                RelativePath = original,
                TargetPath = original,
                Kind = EntryKind.File,
                FirstSeenUtc = now,
                CopiedSize = 1000 + i,
                CopiedMtimeUtc = now
            };
        }

        var plan = TargetRepair.Build("pair", targetRoot, 240, source, target, state);
        Assert.Equal(54, plan.RenameFiles);
        Assert.Equal(54, plan.RecycleFiles);
        Assert.Single(plan.Rows, r => r.Action == "recycle-empty-directory" && r.OldPath == oldDir);
        Assert.DoesNotContain(plan.Rows, r => r.Action == "recycle-empty-directory" && r.OldPath == fullDir);
        Assert.Equal(0, plan.Conflicts);
        Assert.Equal(0, plan.TooLongPaths);
        Assert.Equal(0, plan.ShortHashes);
    }

    [Fact]
    public void Ambiguous_legacy_copy_is_reported_without_recycling()
    {
        var now = DateTimeOffset.UtcNow;
        var names = new[] { new string('A', 100) + "1.txt", new string('A', 100) + "2.txt" };
        var source = names.ToDictionary(n => n, n => new ScanEntry
        {
            RelativePath = n,
            Kind = EntryKind.File,
            Size = 7,
            MtimeUtc = now
        });
        var legacy = "AAA_#12345678.txt";
        var target = new Dictionary<string, ScanEntry>
        {
            [legacy] = new()
            {
                RelativePath = legacy,
                Kind = EntryKind.File,
                Size = 7,
                MtimeUtc = now
            }
        };

        var plan = TargetRepair.Build("pair", _root, _root.Length + 40, source, target,
            new Dictionary<string, StateEntry>());

        Assert.Contains(plan.Rows, r => r.Action == "conflict" && r.OldPath == legacy);
        Assert.Equal(0, plan.RecycleFiles);
    }

    [Fact]
    public void Dry_run_plan_does_not_change_target_or_state_and_apply_moves_without_copying()
    {
        var targetRoot = Path.Combine(_root, "target");
        Directory.CreateDirectory(targetRoot);
        var original = new string('A', 100) + ".txt";
        var oldFile = Path.Combine(targetRoot, original);
        File.WriteAllText(oldFile, "seven");
        var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(oldFile), TimeSpan.Zero);
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = mtime }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = mtime }
        };
        using var store = new StateStore(Path.Combine(_root, "state.db"));
        store.Upsert(new[] { new StateEntry
        {
            PairName = "pair", RelativePath = original, TargetPath = original,
            Kind = EntryKind.File, FirstSeenUtc = mtime, LastSeenUtc = mtime,
            CopiedSize = 5, CopiedMtimeUtc = mtime,
        } });

        var plan = TargetRepair.Build("pair", targetRoot, targetRoot.Length + 40, source, target, store.Load("pair"));
        var row = Assert.Single(plan.Rows);
        Assert.Equal("move", row.Action);
        Assert.True(File.Exists(oldFile));
        Assert.Equal(original, store.Load("pair")[original].TargetPath);

        TargetRepair.Execute(plan, store);
        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(Path.Combine(targetRoot, row.NewPath)));
        var relocated = Assert.Single(store.Load("pair"));
        Assert.Equal(row.NewPath, relocated.Value.TargetPath);
        Assert.Equal(original, relocated.Value.RemoteId);
        Assert.Equal(mtime.ToUnixTimeMilliseconds(), relocated.Value.FirstSeenUtc.ToUnixTimeMilliseconds());
    }

    [Fact]
    public void Different_destination_metadata_is_reported_and_never_scheduled_for_removal()
    {
        var original = new string('B', 100) + ".txt";
        var canonical = PathShortener.MapEntries(
            new Dictionary<string, ScanEntry> { [original] = new() { RelativePath = original, Kind = EntryKind.File } },
            _root, true, _root.Length + 40, null, null, out _).Keys.Single();
        var now = DateTimeOffset.UtcNow;
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = now },
            [canonical] = new() { RelativePath = canonical, Kind = EntryKind.File, Size = 8, MtimeUtc = now },
        };
        var state = new Dictionary<string, StateEntry>
        {
            [original] = new()
            {
                PairName = "pair",
                RelativePath = original,
                Kind = EntryKind.File,
                FirstSeenUtc = now,
                CopiedSize = 5,
                CopiedMtimeUtc = now
            }
        };

        var plan = TargetRepair.Build("pair", _root, _root.Length + 40, source, target, state);
        Assert.Contains(plan.Rows, r => r.Action == "conflict" && r.OldPath == original);
        Assert.Equal(0, plan.ActionCount);
    }

    [Fact]
    public void Two_legacy_copies_of_one_source_do_not_schedule_two_moves_to_one_destination()
    {
        var original = new string('C', 100) + ".txt";
        var variant = "old_#12345678.txt";
        var now = DateTimeOffset.UtcNow;
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = now },
            [variant] = new() { RelativePath = variant, Kind = EntryKind.File, Size = 5, MtimeUtc = now },
        };
        var state = new Dictionary<string, StateEntry>
        {
            [original] = new()
            {
                PairName = "pair",
                RelativePath = original,
                Kind = EntryKind.File,
                FirstSeenUtc = now,
                CopiedSize = 5,
                CopiedMtimeUtc = now
            },
            [variant] = new()
            {
                PairName = "pair",
                RelativePath = variant,
                RemoteId = original,
                Kind = EntryKind.File,
                FirstSeenUtc = now,
                CopiedSize = 5,
                CopiedMtimeUtc = now
            },
        };

        var plan = TargetRepair.Build("pair", _root, _root.Length + 40, source, target, state);
        Assert.Equal(1, plan.ActionCount);
        Assert.Single(plan.Rows, r => r.Action == "move");
        Assert.Single(plan.Rows, r => r.Action == "recycle-duplicate-state");
        plan.IncludeDuplicateCleanup = true;
        Assert.Equal(2, plan.ActionCount);
        Assert.Equal(0, plan.Conflicts);
    }

    [Fact]
    public void Default_repair_moves_long_target_file_but_leaves_duplicate_and_its_state_untouched()
    {
        var targetRoot = Path.Combine(_root, "cleanup-opt-in");
        Directory.CreateDirectory(targetRoot);
        var sourcePath = new string('C', 90) + ".txt";
        var targetOnly = new string('U', 90) + ".txt";
        var oldDuplicate = "CCC_#12345678.txt";
        var source = new Dictionary<string, ScanEntry>
        {
            [sourcePath] = new() { RelativePath = sourcePath, Kind = EntryKind.File }
        };
        var mapped = PathShortener.MapEntries(source, targetRoot, true, targetRoot.Length + 45,
            null, null, out _);
        var canonical = Assert.Single(mapped.Keys);
        File.WriteAllText(Path.Combine(targetRoot, canonical), "known");
        File.WriteAllText(Path.Combine(targetRoot, oldDuplicate), "known");
        File.WriteAllText(Path.Combine(targetRoot, targetOnly), "other");
        ScanEntry Observe(string path) => new()
        {
            RelativePath = path,
            Kind = EntryKind.File,
            Size = new FileInfo(Path.Combine(targetRoot, path)).Length,
            MtimeUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(targetRoot, path)), TimeSpan.Zero)
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [canonical] = Observe(canonical),
            [oldDuplicate] = Observe(oldDuplicate),
            [targetOnly] = Observe(targetOnly)
        };
        using var store = new StateStore(Path.Combine(_root, "cleanup-opt-in.db"));
        store.Upsert(new[] { canonical, oldDuplicate }.Select(path => new StateEntry
        {
            PairName = "pair",
            RelativePath = path,
            TargetPath = path,
            RemoteId = sourcePath,
            Kind = EntryKind.File,
            Status = EntryStatus.Active,
            FirstSeenUtc = target[path].MtimeUtc,
            CopiedSize = target[path].Size,
            CopiedMtimeUtc = target[path].MtimeUtc
        }));

        var plan = TargetRepair.Build("pair", targetRoot, targetRoot.Length + 45,
            source, target, store.Load("pair"));
        Assert.Single(plan.Rows, r => r.Action == "recycle-duplicate-state");
        var move = Assert.Single(plan.Rows, r => r.Action == "move-target-only");
        Assert.False(plan.IncludeDuplicateCleanup);
        Assert.Equal(1, plan.ActionCount);
        var report = Path.Combine(_root, "cleanup-opt-in.csv");
        TargetRepair.WriteCsv(plan, report);
        Assert.Contains("skip-recycle-duplicate-state", File.ReadAllText(report));
        TargetRepair.Execute(plan, store);
        Assert.True(File.Exists(Path.Combine(targetRoot, oldDuplicate)));
        Assert.True(File.Exists(Path.Combine(targetRoot, canonical)));
        Assert.Equal("other", File.ReadAllText(Path.Combine(targetRoot, move.NewPath)));
        Assert.Equal(2, store.Load("pair").Count);
    }

    [Fact]
    public void Missing_canonical_copy_is_not_planned_as_duplicate_recycle()
    {
        var sourcePath = new string('C', 90) + ".txt";
        var oldDuplicate = "CCC_#12345678.txt";
        var source = new Dictionary<string, ScanEntry>
        {
            [sourcePath] = new() { RelativePath = sourcePath, Kind = EntryKind.File }
        };
        var mapped = PathShortener.MapEntries(source, _root, true, _root.Length + 45,
            null, null, out _);
        var canonical = Assert.Single(mapped.Keys);
        var now = DateTimeOffset.UtcNow;
        var state = new Dictionary<string, StateEntry>
        {
            [canonical] = new()
            {
                PairName = "pair",
                RelativePath = canonical,
                RemoteId = sourcePath,
                Kind = EntryKind.File,
                Status = EntryStatus.Active,
                FirstSeenUtc = now,
                CopiedSize = 5,
                CopiedMtimeUtc = now
            },
            [oldDuplicate] = new()
            {
                PairName = "pair",
                RelativePath = oldDuplicate,
                RemoteId = sourcePath,
                Kind = EntryKind.File,
                Status = EntryStatus.Active,
                FirstSeenUtc = now,
                CopiedSize = 5,
                CopiedMtimeUtc = now
            }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [oldDuplicate] = new() { RelativePath = oldDuplicate, Kind = EntryKind.File, Size = 5, MtimeUtc = now }
        };

        var plan = TargetRepair.Build("pair", _root, _root.Length + 45, source, target, state);
        Assert.DoesNotContain(plan.Rows, r => TargetRepair.IsCleanupAction(r.Action));
        Assert.Contains(plan.Rows, r => r.OldPath == oldDuplicate && r.Action == "conflict");
    }

    [Fact]
    public void Apply_moves_a_legacy_path_longer_than_windows_max_path()
    {
        var targetRoot = Path.Combine(_root, "long-target");
        var first = new string('P', 80);
        var second = Path.Combine(first, new string('Q', 80));
        var original = Path.Combine(second, new string('R', 90) + ".txt");
        var oldFull = Path.Combine(targetRoot, original);
        Directory.CreateDirectory(Path.GetDirectoryName(oldFull)!);
        File.WriteAllText(@"\\?\" + oldFull, "long");
        Assert.True(oldFull.Length > 259);
        var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(@"\\?\" + oldFull), TimeSpan.Zero);
        var source = new Dictionary<string, ScanEntry>
        {
            [first] = new() { RelativePath = first, Kind = EntryKind.Directory },
            [second] = new() { RelativePath = second, Kind = EntryKind.Directory },
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 4, MtimeUtc = mtime },
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 4, MtimeUtc = mtime }
        };
        using var store = new StateStore(Path.Combine(_root, "long-state.db"));
        store.Upsert(new[] { new StateEntry
        {
            PairName = "pair", RelativePath = original, Kind = EntryKind.File,
            FirstSeenUtc = mtime, CopiedSize = 4, CopiedMtimeUtc = mtime,
        } });
        var plan = TargetRepair.Build("pair", targetRoot, 200, source, target, store.Load("pair"));
        var move = Assert.Single(plan.Rows, r => r.Action == "move");
        TargetRepair.Execute(plan, store);
        Assert.False(File.Exists(@"\\?\" + oldFull));
        Assert.True(File.Exists(Path.Combine(targetRoot, move.NewPath)));
    }

    [Fact]
    public void Tombstone_remains_final_even_if_matching_file_is_physically_present()
    {
        var original = "VeryLongFolder_#1234\\test_doc.docx";
        var now = DateTimeOffset.UtcNow;
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 10, MtimeUtc = now }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 10, MtimeUtc = now }
        };
        var targetRoot = Path.Combine(_root, "revive-target");
        Directory.CreateDirectory(targetRoot);
        var oldFull = Path.Combine(targetRoot, original);
        Directory.CreateDirectory(Path.GetDirectoryName(oldFull)!);
        File.WriteAllText(oldFull, "0123456789");
        File.SetLastWriteTimeUtc(oldFull, now.UtcDateTime);

        using var store = new StateStore(Path.Combine(_root, "revive-state.db"));
        store.Upsert(new[] { new StateEntry
        {
            PairName = "pair", RelativePath = original, TargetPath = original,
            Status = EntryStatus.Tombstone, Kind = EntryKind.File,
            FirstSeenUtc = now, LastSeenUtc = now,
            CopiedSize = 10, CopiedMtimeUtc = now
        } });

        var plan = TargetRepair.Build("pair", targetRoot, 200, source, target, store.Load("pair"));
        Assert.DoesNotContain(plan.Rows, r =>
            (r.Action is "move" or "adopt-existing") && r.OldPath == original);
        Assert.Equal(0, plan.ActionCount);
        Assert.Equal(EntryStatus.Tombstone, Assert.Single(store.Load("pair").Values).Status);
    }

    [Fact]
    public void Untracked_legacy_variant_cannot_revive_a_tombstoned_source()
    {
        var now = DateTimeOffset.UtcNow;
        var original = "CCC" + new string('C', 100) + ".txt";
        var legacy = "CCC_#12345678.txt";
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = now }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [legacy] = new() { RelativePath = legacy, Kind = EntryKind.File, Size = 5, MtimeUtc = now }
        };
        var state = new Dictionary<string, StateEntry>
        {
            [original] = new()
            {
                PairName = "pair",
                RelativePath = original,
                TargetPath = original,
                Status = EntryStatus.Tombstone,
                Kind = EntryKind.File,
                FirstSeenUtc = now,
                CopiedSize = 5,
                CopiedMtimeUtc = now
            }
        };

        var plan = TargetRepair.Build("pair", _root, _root.Length + 40, source, target, state);

        Assert.Equal(0, plan.ActionCount);
        Assert.DoesNotContain(plan.Rows, row => row.Action is "move" or "adopt-existing");
    }

    [Fact]
    public void Empty_variant_folder_is_scheduled_for_recycle_and_not_untracked()
    {
        var targetRoot = Path.Combine(_root, "empty-target");
        Directory.CreateDirectory(targetRoot);
        var variantDir = "LongFolder_#123456";
        var source = new Dictionary<string, ScanEntry>();
        var target = new Dictionary<string, ScanEntry>
        {
            [variantDir] = new() { RelativePath = variantDir, Kind = EntryKind.Directory }
        };
        var state = new Dictionary<string, StateEntry>();

        var plan = TargetRepair.Build("pair", targetRoot, 200, source, target, state);
        var row = Assert.Single(plan.Rows);
        Assert.Equal("recycle-empty-directory", row.Action);
        Assert.Equal(0, plan.Conflicts);
    }

    [Fact]
    public void Untracked_empty_folder_without_generated_hash_is_preserved()
    {
        var source = new Dictionary<string, ScanEntry>();
        var target = new Dictionary<string, ScanEntry>
        {
            ["Personal notes"] = new() { RelativePath = "Personal notes", Kind = EntryKind.Directory }
        };

        var plan = TargetRepair.Build("pair", _root, 200, source, target,
            new Dictionary<string, StateEntry>());

        Assert.Equal(0, plan.ActionCount);
        Assert.DoesNotContain(plan.Rows, row => row.Action == "recycle-empty-directory");
    }

    [Fact]
    public void Parent_of_retained_copy_is_not_reported_as_untracked()
    {
        var directory = "Legacy_#12345678";
        var file = directory + "\\retained.txt";
        var now = DateTimeOffset.UtcNow;
        var target = new Dictionary<string, ScanEntry>
        {
            [directory] = new() { RelativePath = directory, Kind = EntryKind.Directory },
            [file] = new() { RelativePath = file, Kind = EntryKind.File, Size = 4, MtimeUtc = now }
        };
        var state = new Dictionary<string, StateEntry>
        {
            [file] = new()
            {
                PairName = "pair",
                RelativePath = file,
                Kind = EntryKind.File,
                Status = EntryStatus.Active,
                FirstSeenUtc = now,
                CopiedSize = 4,
                CopiedMtimeUtc = now
            }
        };

        var plan = TargetRepair.Build("pair", _root, 200,
            new Dictionary<string, ScanEntry>(), target, state);

        Assert.DoesNotContain(plan.Rows, row => row.OldPath == directory && row.Action == "untracked");
        Assert.Equal(0, plan.Conflicts);
    }

    [Fact]
    public void Overlong_target_only_file_is_shortened_without_claiming_a_source_or_state_entry()
    {
        var targetRoot = Path.Combine(_root, "target-only");
        Directory.CreateDirectory(targetRoot);
        var original = new string('L', 90) + ".txt";
        var oldFull = Path.Combine(targetRoot, original);
        File.WriteAllText(oldFull, "local");
        var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(oldFull), TimeSpan.Zero);
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = mtime }
        };
        using var store = new StateStore(Path.Combine(_root, "target-only-state.db"));

        var plan = TargetRepair.Build("pair", targetRoot, targetRoot.Length + 45,
            new Dictionary<string, ScanEntry>(), target, store.Load("pair"));

        var row = Assert.Single(plan.Rows);
        Assert.Equal("move-target-only", row.Action);
        Assert.Equal(0, plan.Conflicts);
        Assert.True(Path.Combine(targetRoot, row.NewPath).Length <= targetRoot.Length + 45);
        TargetRepair.Execute(plan, store);
        Assert.False(File.Exists(oldFull));
        Assert.Equal("local", File.ReadAllText(Path.Combine(targetRoot, row.NewPath)));
        Assert.Empty(store.Load("pair"));
        var nextTarget = new Dictionary<string, ScanEntry>
        {
            [row.NewPath] = new()
            {
                RelativePath = row.NewPath,
                Kind = EntryKind.File,
                Size = 5,
                MtimeUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(targetRoot, row.NewPath)), TimeSpan.Zero)
            }
        };
        var nextPlan = TargetRepair.Build("pair", targetRoot, targetRoot.Length + 45,
            new Dictionary<string, ScanEntry>(), nextTarget, store.Load("pair"));
        Assert.Empty(nextPlan.Rows);
    }

    [Fact]
    public void Target_only_file_beyond_windows_max_path_is_moved_with_extended_paths()
    {
        var targetRoot = Path.Combine(_root, "target-only-deep");
        Directory.CreateDirectory(targetRoot);
        var original = Path.Combine(new string('A', 80), new string('B', 80), new string('C', 90) + ".txt");
        var oldFull = Path.Combine(targetRoot, original);
        Directory.CreateDirectory(@"\\?\" + Path.GetDirectoryName(oldFull)!);
        File.WriteAllText(@"\\?\" + oldFull, "deep");
        var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(@"\\?\" + oldFull), TimeSpan.Zero);
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 4, MtimeUtc = mtime }
        };
        using var store = new StateStore(Path.Combine(_root, "target-only-deep-state.db"));

        var plan = TargetRepair.Build("pair", targetRoot, 240,
            new Dictionary<string, ScanEntry>(), target, store.Load("pair"));

        var row = Assert.Single(plan.Rows);
        Assert.Equal("move-target-only", row.Action);
        Assert.True(oldFull.Length > 259);
        TargetRepair.Execute(plan, store);
        Assert.False(File.Exists(@"\\?\" + oldFull));
        Assert.Equal("deep", File.ReadAllText(Path.Combine(targetRoot, row.NewPath)));
        Assert.Empty(store.Load("pair"));
    }

    [Fact]
    public void Safe_length_target_only_hash_copy_is_left_alone()
    {
        var path = "legacy_#12345678.txt";
        var target = new Dictionary<string, ScanEntry>
        {
            [path] = new() { RelativePath = path, Kind = EntryKind.File }
        };

        var plan = TargetRepair.Build("pair", _root, 200,
            new Dictionary<string, ScanEntry>(), target, new Dictionary<string, StateEntry>());

        Assert.Empty(plan.Rows);
        Assert.Equal(0, plan.Conflicts);
    }

    [Fact]
    public void Target_only_move_cannot_claim_a_canonical_source_destination()
    {
        var original = new string('L', 90) + ".txt";
        var now = DateTimeOffset.UtcNow;
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 10, MtimeUtc = now }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = now }
        };

        var plan = TargetRepair.Build("pair", _root, _root.Length + 45, source, target,
            new Dictionary<string, StateEntry>());

        Assert.Contains(plan.Rows, row => row.OldPath == original && row.Action == "conflict");
        Assert.Equal(0, plan.ActionCount);
    }

    [Fact]
    public void Exact_long_source_copy_without_state_is_adopted_and_shortened()
    {
        var targetRoot = Path.Combine(_root, "adopt-long");
        Directory.CreateDirectory(targetRoot);
        var original = new string('S', 90) + ".txt";
        var oldFull = Path.Combine(targetRoot, original);
        File.WriteAllText(oldFull, "known");
        var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(oldFull), TimeSpan.Zero);
        var source = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = mtime }
        };
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = mtime }
        };
        using var store = new StateStore(Path.Combine(_root, "adopt-long-state.db"));

        var plan = TargetRepair.Build("pair", targetRoot, targetRoot.Length + 45,
            source, target, store.Load("pair"));

        var row = Assert.Single(plan.Rows);
        Assert.Equal("move", row.Action);
        Assert.Equal("adopt-untracked", row.Detail);
        TargetRepair.Execute(plan, store);
        Assert.False(File.Exists(oldFull));
        Assert.True(File.Exists(Path.Combine(targetRoot, row.NewPath)));
        Assert.Equal(original, Assert.Single(store.Load("pair").Values).RemoteId);
    }

    [Fact]
    public void Retained_copy_whose_source_disappeared_is_shortened_without_losing_state()
    {
        var targetRoot = Path.Combine(_root, "retained-long");
        Directory.CreateDirectory(targetRoot);
        var original = new string('R', 90) + ".txt";
        var oldFull = Path.Combine(targetRoot, original);
        File.WriteAllText(oldFull, "saved");
        var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(oldFull), TimeSpan.Zero);
        var firstSeen = mtime.AddDays(-10);
        var target = new Dictionary<string, ScanEntry>
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 5, MtimeUtc = mtime }
        };
        using var store = new StateStore(Path.Combine(_root, "retained-long-state.db"));
        store.Upsert(new[] { new StateEntry
        {
            PairName = "pair", RelativePath = original, TargetPath = original,
            Kind = EntryKind.File, Status = EntryStatus.Active,
            FirstSeenUtc = firstSeen, CopiedSize = 5, CopiedMtimeUtc = mtime
        } });

        var plan = TargetRepair.Build("pair", targetRoot, targetRoot.Length + 45,
            new Dictionary<string, ScanEntry>(), target, store.Load("pair"));

        var row = Assert.Single(plan.Rows);
        Assert.Equal("move-retained", row.Action);
        TargetRepair.Execute(plan, store);
        Assert.False(File.Exists(oldFull));
        Assert.Equal("saved", File.ReadAllText(Path.Combine(targetRoot, row.NewPath)));
        var retained = Assert.Single(store.Load("pair").Values);
        Assert.Equal(original, retained.RemoteId);
        Assert.Equal(firstSeen.ToUnixTimeMilliseconds(), retained.FirstSeenUtc.ToUnixTimeMilliseconds());
        Assert.Equal(EntryStatus.Active, retained.Status);
    }

    [Fact]
    public void Cloud_duplicate_parenthesized_copy_is_recycled()
    {
        var targetRoot = Path.Combine(_root, "cloud-dup-target");
        Directory.CreateDirectory(targetRoot);
        var orig = "doc_#1234.pdf";
        var dup = "doc_#1234 (1).pdf";
        var now = DateTimeOffset.UtcNow;
        var source = new Dictionary<string, ScanEntry>();
        var target = new Dictionary<string, ScanEntry>
        {
            [orig] = new() { RelativePath = orig, Kind = EntryKind.File, Size = 20, MtimeUtc = now },
            [dup] = new() { RelativePath = dup, Kind = EntryKind.File, Size = 20, MtimeUtc = now }
        };
        var state = new Dictionary<string, StateEntry>
        {
            [orig] = new() { PairName = "pair", RelativePath = orig, Kind = EntryKind.File, FirstSeenUtc = now, CopiedSize = 20, CopiedMtimeUtc = now }
        };

        var plan = TargetRepair.Build("pair", targetRoot, 200, source, target, state);
        Assert.Contains(plan.Rows, r => r.Action == "recycle-cloud-duplicate" && r.OldPath == dup);
        Assert.Equal(0, plan.Conflicts);
    }

    [Fact]
    public void Retained_duplicate_of_active_canonical_copy_is_opt_in_recycled_after_content_check()
    {
        var targetRoot = Path.Combine(_root, "retained-twin");
        Directory.CreateDirectory(targetRoot);
        var original = new string('D', 80) + ".pdf";
        var hashed = new string('D', 20) + "_#0ff57710.pdf";
        var activeFull = Path.Combine(targetRoot, hashed);
        var twinFull = Path.Combine(targetRoot, original);
        File.WriteAllText(activeFull, "identical-pdf-bytes");
        File.WriteAllText(twinFull, "identical-pdf-bytes");
        var activeTime = new DateTime(2026, 10, 29, 15, 0, 0, DateTimeKind.Utc);
        var twinTime = new DateTime(2026, 10, 26, 17, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(activeFull, activeTime);
        File.SetLastWriteTimeUtc(twinFull, twinTime);

        var source = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 19, MtimeUtc = twinTime }
        };
        var target = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [hashed] = new() { RelativePath = hashed, Kind = EntryKind.File, Size = 19, MtimeUtc = activeTime },
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 19, MtimeUtc = twinTime }
        };
        using var store = new StateStore(Path.Combine(_root, "retained-twin.db"));
        store.Upsert(new[]
        {
            new StateEntry
            {
                PairName = "pair", RelativePath = hashed, TargetPath = hashed, RemoteId = original,
                Kind = EntryKind.File, Status = EntryStatus.Active, FirstSeenUtc = twinTime,
                CopiedSize = 19, CopiedMtimeUtc = activeTime
            },
            new StateEntry
            {
                PairName = "pair", RelativePath = original, TargetPath = original, RemoteId = null,
                Kind = EntryKind.File, Status = EntryStatus.LocalModified, FirstSeenUtc = twinTime,
                CopiedSize = 19, CopiedMtimeUtc = twinTime
            }
        });

        var plan = TargetRepair.Build("pair", targetRoot, targetRoot.Length + 45, source, target, store.Load("pair"));
        Assert.Equal(0, plan.Conflicts);
        var moveRow = Assert.Single(plan.Rows, r => r.Action == "move" && r.OldPath == hashed);
        Assert.Single(plan.Rows, r => r.Action == "recycle-duplicate-retained" && r.OldPath == original);
        Assert.Equal(1, plan.RecycleFiles);

        plan.IncludeDuplicateCleanup = true;
        TargetRepair.Execute(plan, store);

        Assert.False(File.Exists(activeFull));
        Assert.False(File.Exists(twinFull));
        Assert.True(File.Exists(Path.Combine(targetRoot, moveRow.NewPath)));
        var remaining = Assert.Single(store.Load("pair").Values);
        Assert.Equal(EntryStatus.Active, remaining.Status);
        Assert.Equal(moveRow.NewPath, remaining.RelativePath);
    }

    [Fact]
    public void Retained_duplicate_with_different_content_same_size_is_not_recycled()
    {
        var targetRoot = Path.Combine(_root, "retained-diff");
        Directory.CreateDirectory(targetRoot);
        var original = new string('E', 80) + ".pdf";
        var hashed = new string('E', 20) + "_#12345678.pdf";
        var activeFull = Path.Combine(targetRoot, hashed);
        var twinFull = Path.Combine(targetRoot, original);
        File.WriteAllText(activeFull, "content-version-AAA");
        File.WriteAllText(twinFull, "content-version-BBB");
        var activeTime = new DateTime(2026, 10, 29, 15, 0, 0, DateTimeKind.Utc);
        var twinTime = new DateTime(2026, 10, 26, 17, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(activeFull, activeTime);
        File.SetLastWriteTimeUtc(twinFull, twinTime);

        var source = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 19, MtimeUtc = twinTime }
        };
        var target = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [hashed] = new() { RelativePath = hashed, Kind = EntryKind.File, Size = 19, MtimeUtc = activeTime },
            [original] = new() { RelativePath = original, Kind = EntryKind.File, Size = 19, MtimeUtc = twinTime }
        };
        using var store = new StateStore(Path.Combine(_root, "retained-diff.db"));
        store.Upsert(new[]
        {
            new StateEntry
            {
                PairName = "pair", RelativePath = hashed, TargetPath = hashed, RemoteId = original,
                Kind = EntryKind.File, Status = EntryStatus.Active, FirstSeenUtc = twinTime,
                CopiedSize = 19, CopiedMtimeUtc = activeTime
            },
            new StateEntry
            {
                PairName = "pair", RelativePath = original, TargetPath = original, RemoteId = null,
                Kind = EntryKind.File, Status = EntryStatus.LocalModified, FirstSeenUtc = twinTime,
                CopiedSize = 19, CopiedMtimeUtc = twinTime
            }
        });

        var plan = TargetRepair.Build("pair", targetRoot, targetRoot.Length + 45, source, target, store.Load("pair"));
        plan.IncludeDuplicateCleanup = true;
        Assert.Throws<IOException>(() => TargetRepair.Execute(plan, store));
        Assert.True(File.Exists(twinFull));
    }

    [Fact]
    public void Target_only_file_not_in_source_resolves_short_name_collision_with_numeric_suffix()
    {
        var targetRoot = Path.Combine(_root, "target-only-collision");
        Directory.CreateDirectory(targetRoot);
        var limit = targetRoot.Length + 40;
        var longOnly = new string('T', 70) + " (2).pdf";
        var existingShort = PathShortener.ShortenFilePath(targetRoot, longOnly, limit);
        var now = DateTimeOffset.UtcNow;

        var target = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [existingShort] = new() { RelativePath = existingShort, Kind = EntryKind.File, Size = 10, MtimeUtc = now },
            [longOnly] = new() { RelativePath = longOnly, Kind = EntryKind.File, Size = 20, MtimeUtc = now }
        };

        var plan = TargetRepair.Build("pair", targetRoot, limit,
            new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase), target,
            new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(0, plan.Conflicts);
        var row = Assert.Single(plan.Rows, r => r.Action == "move-target-only" && r.OldPath == longOnly);
        Assert.NotEqual(existingShort, row.NewPath);
        Assert.Contains("(2)", row.NewPath);
        Assert.True(Path.Combine(targetRoot, row.NewPath).Length <= limit);
    }

    [Fact]
    public void Already_short_non_hashed_collision_entry_stays_in_place_without_conflict()
    {
        var targetRoot = Path.Combine(_root, "stable-collision");
        Directory.CreateDirectory(targetRoot);
        var limit = targetRoot.Length + 40;
        var baseSource = new string('K', 34) + ".p7s";
        var siblingSource = new string('K', 34) + " (2).p7s";
        var resolvedTarget = new string('K', 26) + " (3).p7s";
        var now = DateTimeOffset.UtcNow;

        var source = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [baseSource] = new() { RelativePath = baseSource, Kind = EntryKind.File, Size = 100, MtimeUtc = now },
            [siblingSource] = new() { RelativePath = siblingSource, Kind = EntryKind.File, Size = 100, MtimeUtc = now }
        };
        var target = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [baseSource] = new() { RelativePath = baseSource, Kind = EntryKind.File, Size = 100, MtimeUtc = now },
            [resolvedTarget] = new() { RelativePath = resolvedTarget, Kind = EntryKind.File, Size = 100, MtimeUtc = now.AddMinutes(5) }
        };
        var state = new Dictionary<string, StateEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [baseSource] = new()
            {
                PairName = "pair", RelativePath = baseSource, TargetPath = baseSource,
                Kind = EntryKind.File, Status = EntryStatus.Active, FirstSeenUtc = now,
                CopiedSize = 100, CopiedMtimeUtc = now
            },
            [resolvedTarget] = new()
            {
                PairName = "pair", RelativePath = resolvedTarget, TargetPath = resolvedTarget, RemoteId = siblingSource,
                Kind = EntryKind.File, Status = EntryStatus.Active, FirstSeenUtc = now,
                CopiedSize = 100, CopiedMtimeUtc = now
            }
        };

        var plan = TargetRepair.Build("pair", targetRoot, limit, source, target, state);

        Assert.Equal(0, plan.Conflicts);
        Assert.DoesNotContain(plan.Rows, r => r.OldPath == resolvedTarget);
    }

    [Fact]
    public void Empty_hashed_directory_containing_desktop_ini_is_recycled_without_extended_prefix_error()
    {
        var targetRoot = Path.Combine(_root, "empty-desktop-ini");
        var hashedDir = "folder_#994557";
        var fullDir = Path.Combine(targetRoot, hashedDir);
        Directory.CreateDirectory(fullDir);
        File.WriteAllText(Path.Combine(fullDir, "desktop.ini"), "[.ShellClassInfo]\r\n");

        var now = DateTimeOffset.UtcNow;
        var target = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [hashedDir] = new() { RelativePath = hashedDir, Kind = EntryKind.Directory, MtimeUtc = now }
        };
        using var store = new StateStore(Path.Combine(_root, "empty-desktop-ini.db"));
        store.SetMeta("repair_required:pair", "1");

        var plan = TargetRepair.Build("pair", targetRoot, 240,
            new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase), target, store.Load("pair"));
        Assert.Equal(0, plan.Conflicts);
        Assert.Single(plan.Rows, r => r.Action == "recycle-empty-directory" && r.OldPath == hashedDir);

        plan.IncludeDuplicateCleanup = true;
        TargetRepair.Execute(plan, store);

        Assert.False(Directory.Exists(fullDir));
        Assert.Equal("0", store.GetMeta("repair_required:pair"));
    }
}
