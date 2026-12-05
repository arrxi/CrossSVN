using System.Diagnostics;
using System.Text;
using CrossSvn.Core.Cache;
using CrossSvn.Core.Cli;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Diff;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Ipc;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;
using Xunit;

namespace CrossSvn.Tests;

public sealed class CrossSvnEndToEndTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _repoDir;
    private readonly string _repoUrl;
    private readonly string _wc1Dir;
    private readonly string _wc2Dir;
    private readonly string _trashDir;
    private readonly ClientConfigService _config;
    private readonly SvnClientService _svn;
    private readonly SqliteCacheService _cache;

    public CrossSvnEndToEndTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrossSvnTests_{Guid.NewGuid():N}");
        _repoDir = Path.Combine(_tempRoot, "repo");
        _wc1Dir = Path.Combine(_tempRoot, "wc1");
        _wc2Dir = Path.Combine(_tempRoot, "新建文件夹_wc2");
        _trashDir = Path.Combine(_tempRoot, "trash");

        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_trashDir);

        CreateLocalTestRepository(_repoDir);
        _repoUrl = new Uri(_repoDir).AbsoluteUri;

        _config = new ClientConfigService(Path.Combine(_tempRoot, "config"));
        _svn = new SvnClientService(_config);
        _cache = new SqliteCacheService(Path.Combine(_tempRoot, "cache"));
    }

    private static void CreateLocalTestRepository(string repoPath)
    {
        var psi = new ProcessStartInfo("svnadmin")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("create");
        psi.ArgumentList.Add(repoPath);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public void CliArgsParser_SupportsStandardAndTortoiseLegacyAndUriFormats()
    {
        var modern = CliArgsParser.Parse(["--command", "repobrowser", "--path", _tempRoot, "--rev", "42", "--close-on-end", "2"]);
        Assert.Equal(GuiCommandKind.RepoBrowser, modern.Command);
        Assert.Equal(Path.GetFullPath(_tempRoot), modern.PrimaryPath);
        Assert.Equal("42", modern.Revision);
        Assert.Equal(2, modern.CloseOnEnd);

        var legacy = CliArgsParser.Parse(["/command:commit", $"/path:{_wc1Dir}*{_wc2Dir}", "/closeonend:1"]);
        Assert.Equal(GuiCommandKind.Commit, legacy.Command);
        Assert.Equal(2, legacy.Paths.Count);
        Assert.Equal(1, legacy.CloseOnEnd);

        var uri = CliArgsParser.Parse([$"tsvncmd:command:resolve?path={Uri.EscapeDataString(_tempRoot)}&closeonend=3"]);
        Assert.Equal(GuiCommandKind.Resolve, uri.Command);
        Assert.Equal(3, uri.CloseOnEnd);
    }

    [Fact]
    public void DiffAndThreeWayMergeEngine_ResolvesConflictChunksCleanly()
    {
        var diffRows = DiffMergeEngine.ComputeSideBySideDiff(
            "line1\nold_val = 10;\nline3",
            "line1\nnew_val = 20;\nline3\nline4");

        Assert.Equal(4, diffRows.Count);
        Assert.Equal(DiffLineKind.Unchanged, diffRows[0].Kind);
        Assert.Equal(DiffLineKind.Modified, diffRows[1].Kind);
        Assert.Equal(DiffLineKind.Added, diffRows[3].Kind);

        var conflictedText = """
            header
            <<<<<<< .mine
            int hp = 200;
            =======
            int hp = 150;
            >>>>>>> .r2
            footer
            """;
        var chunks = DiffMergeEngine.ParseWorkingCopyConflictMarkers(conflictedText);
        Assert.Equal(3, chunks.Count);
        Assert.True(chunks[1].IsConflict);

        chunks[1].Choice = MergeChunkChoice.AcceptMine;
        var merged = DiffMergeEngine.RenderMergedDocument(chunks, "\n");
        Assert.Equal("header\nint hp = 200;\nfooter", merged);
    }

    [Fact]
    public async Task FullP0Workflow_RepoBrowser_SparseCheckout_Commit_LogCache_SafeRevert_Cleanup_ConflictResolve()
    {
        // 1. Repo-Browser (P0): Create remote trunk & modules without local working copy
        var mkdirTrunk = await _svn.MakeRemoteDirAsync($"{_repoUrl}/trunk/Client", "Init trunk/Client");
        Assert.True(mkdirTrunk.IsSuccess, mkdirTrunk.StandardError);
        var mkdirArt = await _svn.MakeRemoteDirAsync($"{_repoUrl}/trunk/ArtHeavy", "Init trunk/ArtHeavy");
        Assert.True(mkdirArt.IsSuccess, mkdirArt.StandardError);

        var rootList = await _svn.ListRemoteAsync($"{_repoUrl}/trunk");
        Assert.Equal(2, rootList.Count);
        Assert.Contains(rootList, e => e.Name == "Client" && e.IsDirectory);

        // 2. Sparse Checkout (FR-02-01 P0): Checkout ONLY `Client`, skipping `ArtHeavy`
        var sparseCo = await _svn.CheckoutAsync(
            $"{_repoUrl}/trunk",
            _wc1Dir,
            sparseSelectedSubPaths: ["Client"]);
        Assert.True(sparseCo.IsSuccess, sparseCo.StandardError);
        Assert.True(Directory.Exists(Path.Combine(_wc1Dir, "Client")));
        Assert.False(Directory.Exists(Path.Combine(_wc1Dir, "ArtHeavy")));

        // 3. UTF-8 NFD -> NFC Normalization + Pre-Commit Lint + Commit (FR-03-01 P0)
        // Simulate macOS NFD filename ("Cafe\u0301_Config@2x.txt" -> also tests `@` peg escaping!)
        var nfdFileName = "Cafe\u0301_Config@2x.txt";
        var rawFilePath = Path.Combine(_wc1Dir, "Client", nfdFileName);
        await File.WriteAllTextAsync(rawFilePath, "version = 1\nmax_players = 8\n", Encoding.UTF8);

        // Also drop a macOS AppleDouble `._*` junk file (not filtered by SVN default ignores!) to verify system junk auto-exclusion
        await File.WriteAllTextAsync(Path.Combine(_wc1Dir, "Client", "._Hero.prefab"), "junk");

        var initialStatus = await _svn.GetStatusAsync(_wc1Dir, includeUnversioned: true);
        var warnings = PreCommitLintService.Inspect(initialStatus);
        Assert.Contains(warnings, w => w.Code == "SYS_JUNK");

        var commitTargets = initialStatus.Where(s => !s.IsSystemJunk).ToList();
        var commitRes = await _svn.CommitAsync(commitTargets, "feat: add initial config file", _wc1Dir);
        Assert.True(commitRes.IsSuccess, commitRes.StandardError);

        var nfcExpectedPath = Path.Combine(_wc1Dir, "Client", nfdFileName.Normalize(NormalizationForm.FormC));
        Assert.True(File.Exists(nfcExpectedPath));

        // 4. Show Log + SQLite Local Cache + Discrete Export (FR-05-01 & FR-05-02 P0)
        var logs = await _svn.GetLogAsync($"{_repoUrl}/trunk", limit: 50);
        Assert.True(logs.Count >= 3);
        _cache.UpsertLogs(_repoUrl, logs);

        var summary = _cache.GetLogCacheSummary(_repoUrl);
        Assert.Equal(logs.Count, summary.CachedRevisionCount);

        var cachedHits = _cache.QueryCachedLogs(_repoUrl, searchQuery: "initial config");
        Assert.Single(cachedHits);

        var exportDir = Path.Combine(_tempRoot, "patch_export");
        int exportedCount = await _svn.ExportChangedFilesFromRevisionsAsync(_repoUrl, cachedHits, exportDir);
        Assert.Equal(1, exportedCount);

        // 5. Safe Revert (FR-03-02 P0): Modify tracked file, revert it, verify original modified content is preserved in Trash!
        await File.WriteAllTextAsync(nfcExpectedPath, "PRECIOUS UNCOMMITTED WORK\n", Encoding.UTF8);
        var dirtyStatus = await _svn.GetStatusAsync(_wc1Dir, includeUnversioned: false);
        Assert.Single(dirtyStatus);

        var (revRes, backups) = await _svn.SafeRevertAsync(dirtyStatus, backupModifiedToTrash: true, customTrashDirectory: _trashDir);
        Assert.True(revRes.IsSuccess, revRes.StandardError);
        Assert.Single(backups);
        Assert.Contains("PRECIOUS UNCOMMITTED WORK", await File.ReadAllTextAsync(backups[0]));
        Assert.Contains("version = 1", await File.ReadAllTextAsync(nfcExpectedPath));

        // 6. Clean up (FR-02-03 P0): Clean unversioned files safely into Trash
        var tempUntracked = Path.Combine(_wc1Dir, "Client", "scratch.tmp");
        await File.WriteAllTextAsync(tempUntracked, "temp data");
        var cleanRes = await _svn.CleanupAsync(
            _wc1Dir,
            breakLocks: true,
            vacuumPristines: true,
            deleteUnversioned: true,
            moveDeletedToTrash: true,
            customTrashDir: _trashDir);
        Assert.True(cleanRes.IsSuccess, cleanRes.StandardError);
        Assert.False(File.Exists(tempUntracked));

        // 7. Conflict Detection & Resolve + Verify Checkout Transfer Rate & Cumulative Bytes > 0 on Chinese Dir!
        var coProgressEvents = new List<SvnProgressEvent>();
        var syncProgress = new SyncProgress(coProgressEvents.Add);
        var co2 = await _svn.CheckoutAsync($"{_repoUrl}/trunk/Client", _wc2Dir, progress: syncProgress);
        Assert.True(co2.IsSuccess, co2.StandardError);
        Assert.Contains(coProgressEvents, e => e.Action == "Added" && e.Path.Contains("Config@2x.txt"));
        Assert.True(coProgressEvents.Max(e => e.CumulativeBytes) > 0, "Expected CumulativeBytes > 0 during checkout");
        Assert.True(coProgressEvents.Max(e => e.TransferRateBytesPerSec) > 0, "Expected TransferRateBytesPerSec > 0 during checkout");

        var wc2File = Path.Combine(_wc2Dir, Path.GetFileName(nfcExpectedPath));
        await File.WriteAllTextAsync(wc2File, "version = 2_from_teammate\nmax_players = 16\n", Encoding.UTF8);
        var wc2Status = await _svn.GetStatusAsync(_wc2Dir, includeUnversioned: false);
        var ci2 = await _svn.CommitAsync(wc2Status, "chore: teammate updates config", _wc2Dir);
        Assert.True(ci2.IsSuccess, ci2.StandardError);

        // Modify same lines locally in wc1 and update to trigger conflict
        await File.WriteAllTextAsync(nfcExpectedPath, "version = 2_my_local_change\nmax_players = 32\n", Encoding.UTF8);
        await _svn.UpdateAsync([_wc1Dir]);

        var conflicts = await _svn.GetConflictsAsync(_wc1Dir);
        Assert.Single(conflicts);
        Assert.Equal("chore: teammate updates config", conflicts[0].RemoteCommitMessage);

        // Resolve accepting TheirsFull while backing up local version to Trash!
        var resolveRes = await _svn.ResolveConflictAsync(conflicts[0], ConflictResolutionAccept.TheirsFull, backupDiscardedToTrash: true, customTrashDir: _trashDir);
        Assert.True(resolveRes.IsSuccess, resolveRes.StandardError);
        Assert.Empty(await _svn.GetConflictsAsync(_wc1Dir));
        Assert.Contains("2_from_teammate", await File.ReadAllTextAsync(nfcExpectedPath));

        // 8. CacheDaemon IPC Contract Roundtrip (PRD Section 6)
        var customEndpoint = $"CrossSvnTestPipe_{Guid.NewGuid():N}";
        await File.WriteAllTextAsync(nfcExpectedPath, "modified for badge test\n", Encoding.UTF8);

        await using var daemon = new CacheDaemonServer(_config, _svn, _cache, customEndpoint);
        daemon.Start();
        await daemon.RegisterAndRefreshWorkingCopyAsync(_wc1Dir);

        var badgeResp = await ShellIpcClient.SendAsync(new IpcEnvelope
        {
            Event = "RequestBadges",
            Params = new IpcRequestParams { Paths = [_wc1Dir, nfcExpectedPath] }
        }, timeoutMs: 500, customEndpoint: customEndpoint);

        Assert.NotNull(badgeResp?.Badges);
        Assert.Equal("MODIFIED", badgeResp!.Badges![_wc1Dir]); // Parent directory upward propagation (FR-01-02)!
        Assert.Equal("MODIFIED", badgeResp.Badges[nfcExpectedPath]);

        var menuResp = await ShellIpcClient.SendAsync(new IpcEnvelope
        {
            Method = "BuildContextMenu",
            Params = new IpcRequestParams { SelectedPaths = [_wc1Dir], Platform = "macos" }
        }, timeoutMs: 500, customEndpoint: customEndpoint);

        Assert.NotNull(menuResp?.TopItems);
        Assert.Contains("commit", menuResp!.TopItems!);
        Assert.DoesNotContain("checkout", menuResp.TopItems!);
        Assert.DoesNotContain("checkout", menuResp.SubmenuItems!);
        Assert.Contains("repo_browser", menuResp.SubmenuItems!);
    }

    [Fact]
    public async Task DynamicContextMenu_TortoiseStyleOptionB_FiltersByTargetState_And_SupportsAddAndIgnore()
    {
        // Verify CLI parser maps new `add`, `undoadd`, and `ignore` commands accurately
        Assert.Equal(CrossSvn.Core.Cli.GuiCommandKind.Add, CrossSvn.Core.Cli.CliArgsParser.Parse(["--command", "add", "--path", _tempRoot]).Command);
        Assert.Equal(CrossSvn.Core.Cli.GuiCommandKind.UndoAdd, CrossSvn.Core.Cli.CliArgsParser.Parse(["--command", "undoadd", "--path", _tempRoot]).Command);
        Assert.Equal(CrossSvn.Core.Cli.GuiCommandKind.Ignore, CrossSvn.Core.Cli.CliArgsParser.Parse(["--command", "ignore", "--path", _tempRoot]).Command);

        var wcMenu = Path.Combine(_tempRoot, "wc_dynamic_menu");
        Assert.True((await _svn.CheckoutAsync(_repoUrl, wcMenu)).IsSuccess);

        var cleanFile = Path.Combine(wcMenu, "CleanDoc.txt");
        var modFile = Path.Combine(wcMenu, "ModifiedDoc.txt");
        var addedFile = Path.Combine(wcMenu, "NewlyAdded.txt");
        var unversionedFile = Path.Combine(wcMenu, "UntrackedDraft.log");

        await File.WriteAllTextAsync(cleanFile, "clean v1\n", Encoding.UTF8);
        await File.WriteAllTextAsync(modFile, "mod v1\n", Encoding.UTF8);
        Assert.True((await _svn.AddAsync([cleanFile, modFile], wcMenu)).IsSuccess);
        Assert.True((await _svn.CommitAsync(await _svn.GetStatusAsync(wcMenu, false), "init clean & mod", wcMenu)).IsSuccess);

        await File.WriteAllTextAsync(modFile, "mod v2 changed\n", Encoding.UTF8);
        await File.WriteAllTextAsync(addedFile, "scheduled add\n", Encoding.UTF8);
        Assert.True((await _svn.AddAsync([addedFile], wcMenu)).IsSuccess);
        await File.WriteAllTextAsync(unversionedFile, "temp log\n", Encoding.UTF8);

        var nonWcDir = Path.Combine(_tempRoot, "plain_non_svn_folder");
        Directory.CreateDirectory(nonWcDir);
        var plainFile1 = Path.Combine(nonWcDir, "left.json");
        var plainFile2 = Path.Combine(nonWcDir, "right.json");
        await File.WriteAllTextAsync(plainFile1, "{\"a\":1}\n", Encoding.UTF8);
        await File.WriteAllTextAsync(plainFile2, "{\"a\":2}\n", Encoding.UTF8);

        var cfg = new ClientConfigService(Path.Combine(_tempRoot, "menu_cfg.json"));
        await using var daemon = new CacheDaemonServer(cfg, _svn, _cache, $"CrossSvnMenuPipe_{Guid.NewGuid():N}");
        await daemon.RefreshWorkingCopyCacheAsync(wcMenu);

        IpcEnvelope QueryMenu(params string[] selected) =>
            daemon.ProcessMessage(new IpcEnvelope
            {
                Method = "BuildContextMenu",
                Params = new IpcRequestParams { SelectedPaths = selected.ToList(), Platform = "windows" }
            })!;

        // S0: `.svn` internal path -> completely hidden
        var dotSvnMenu = QueryMenu(Path.Combine(wcMenu, ".svn", "wc.db"));
        Assert.Empty(dotSvnMenu.TopItems!);
        Assert.Empty(dotSvnMenu.SubmenuItems!);

        // S1: Non-WC folder -> Checkout on top, NO update/commit/revert
        var s1 = QueryMenu(nonWcDir);
        Assert.Equal(["checkout"], s1.TopItems);
        Assert.DoesNotContain("update", s1.SubmenuItems!);
        Assert.DoesNotContain("commit", s1.SubmenuItems!);
        Assert.Contains("repo_browser", s1.SubmenuItems!);

        // S2 + 2-File Multi-Select outside WC -> Diff Selected 2 Files on top!
        var twoPlain = QueryMenu(plainFile1, plainFile2);
        Assert.Equal(["diff"], twoPlain.TopItems);

        // S3: Unversioned file inside WC -> Add, Ignore, Commit on top; NO Checkout, NO Blame, NO ShowLog
        var s3 = QueryMenu(unversionedFile);
        Assert.Equal(["add", "ignore", "commit"], s3.TopItems);
        Assert.DoesNotContain("checkout", s3.SubmenuItems!);
        Assert.DoesNotContain("show_log", s3.SubmenuItems!);
        Assert.DoesNotContain("blame", s3.SubmenuItems!);

        // S4: Tracked folder -> Update & Commit on top, NEVER Checkout!
        var s4 = QueryMenu(wcMenu);
        Assert.Equal(["update", "commit"], s4.TopItems);
        Assert.DoesNotContain("checkout", s4.TopItems!);
        Assert.DoesNotContain("checkout", s4.SubmenuItems!);

        // S5: Clean tracked file -> Update & ShowLog on top; NO Commit, NO Revert, NO Checkout, NO ReleaseLock
        var s5 = QueryMenu(cleanFile);
        Assert.Equal(["update", "show_log"], s5.TopItems);
        Assert.DoesNotContain("commit", s5.SubmenuItems!);
        Assert.DoesNotContain("revert", s5.SubmenuItems!);
        Assert.DoesNotContain("release_lock", s5.SubmenuItems!);
        Assert.Contains("get_lock", s5.SubmenuItems!);
        Assert.Contains("blame", s5.SubmenuItems!);

        // S6a: Modified tracked file -> Diff, Commit, Revert on top
        var s6a = QueryMenu(modFile);
        Assert.Equal(["diff", "commit", "revert"], s6a.TopItems);

        // S6b: Newly Added uncommitted file -> Commit + Undo Add on top (NOT Revert!); NO ShowLog / Blame / Update
        var s6b = QueryMenu(addedFile);
        Assert.Equal(["commit", "undoadd"], s6b.TopItems);
        Assert.DoesNotContain("revert", s6b.SubmenuItems!);
        Assert.DoesNotContain("show_log", s6b.SubmenuItems!);
        Assert.DoesNotContain("blame", s6b.SubmenuItems!);
        Assert.DoesNotContain("update", s6b.SubmenuItems!);

        // Tracked directory containing an Added child exposes `undoadd` in CrossSVN submenu alongside `revert`
        Assert.Contains("undoadd", s4.SubmenuItems!);

        // Verify UndoAddOnlyAddedEntriesAsync on wcMenu unschedules ONLY `addedFile` while keeping it on disk AND leaving `modFile` modified!
        var undoRes = await _svn.UndoAddOnlyAddedEntriesAsync([wcMenu], wcMenu);
        Assert.True(undoRes.IsSuccess, undoRes.StandardError);
        Assert.True(File.Exists(addedFile));
        Assert.Equal("mod v2 changed\n", await File.ReadAllTextAsync(modFile, Encoding.UTF8));

        await daemon.RefreshWorkingCopyCacheAsync(wcMenu);
        var afterUndoMenu = QueryMenu(addedFile);
        Assert.Equal(["add", "ignore", "commit"], afterUndoMenu.TopItems);
    }

    [Fact]
    public void SpreadsheetTableDiffEngine_NativelyParsesXlsxAndCsvByPrimaryKey()
    {
        var xlsxLeft = Path.Combine(_tempRoot, "items_v1.xlsx");
        var xlsxRight = Path.Combine(_tempRoot, "items_v2.xlsx");

        CreateMinimalXlsx(xlsxLeft, "Items",
        [
            ["ItemId", "Name", "Atk"],
            ["1001", "IronSword", "50"],
            ["1002", "OldShield", "20"]
        ]);

        CreateMinimalXlsx(xlsxRight, "Items",
        [
            ["ItemId", "Name", "Atk"],
            ["1001", "IronSword", "85"],
            ["1003", "MagicBow", "120"]
        ]);

        var wbLeft = TableDiffEngine.LoadWorkbook(xlsxLeft);
        var wbRight = TableDiffEngine.LoadWorkbook(xlsxRight);
        Assert.Single(wbLeft);
        Assert.Equal("Items", wbRight[0].Name);

        var diff = TableDiffEngine.CompareSheets(wbLeft[0], wbRight[0], keyColumnIndex: 0);
        Assert.Equal(1, diff.AddedCount);    // 1003 added
        Assert.Equal(1, diff.RemovedCount);  // 1002 removed
        Assert.Equal(1, diff.ModifiedCount); // 1001 Atk 50 -> 85
        Assert.Contains(diff.Rows, r => r.Kind == DiffLineKind.Modified && r.Cells[2].DisplayText == "50 → 85");

        // Also verify unchanged rows are marked Unchanged (not Added!) and multi-header blank-key rows align cleanly
        var xlsxV2Same = Path.Combine(_tempRoot, "items_v2_copy.xlsx");
        CreateMinimalXlsx(xlsxV2Same, "Items",
        [
            ["ItemId", "Name", "Atk"],
            ["", "策划注释行", ""],
            ["1001", "IronSword", "85"],
            ["1003", "MagicBow", "120"]
        ]);
        var xlsxV3Minor = Path.Combine(_tempRoot, "items_v3.xlsx");
        CreateMinimalXlsx(xlsxV3Minor, "Items",
        [
            ["ItemId", "Name", "Atk"],
            ["", "策划注释行", ""],
            ["1001", "IronSword", "90"],
            ["1003", "MagicBow", "120"]
        ]);

        var diffMinor = TableDiffEngine.CompareSheets(
            TableDiffEngine.LoadWorkbook(xlsxV2Same)[0],
            TableDiffEngine.LoadWorkbook(xlsxV3Minor)[0],
            keyColumnIndex: 0);
        Assert.Equal(0, diffMinor.AddedCount);
        Assert.Equal(0, diffMinor.RemovedCount);
        Assert.Equal(1, diffMinor.ModifiedCount);
        Assert.Equal(2, diffMinor.Rows.Count(r => r.Kind == DiffLineKind.Unchanged));

        // Verify CSV temp files with distinct random temp names (`xsvn_tblL_*.csv` vs `xsvn_tblR_*.csv`) match sheets & filter Unchanged rows!
        var tmpCsvLeft = Path.Combine(_tempRoot, "xsvn_tblL_random111.csv");
        var tmpCsvRight = Path.Combine(_tempRoot, "xsvn_tblR_random222.csv");
        File.WriteAllText(tmpCsvLeft,
            "id,title,bg\r\n#ID,标题,背景\r\n*int,string,string[3]\r\n37001,七夕相会,\"[\"\"a\"\",\"\"b\"\"]\"\r\n37002,中秋庆典,\"[\"\"c\"\"]\"\r\n",
            Encoding.UTF8);
        File.WriteAllText(tmpCsvRight,
            "id,title,bg\r\n#ID,标题,背景\r\n*int,string,string[3]\r\n37001,七夕相会,\"[\"\"a\"\",\"\"b_new\"\"]\"\r\n37002,中秋庆典,\"[\"\"c\"\"]\"\r\n",
            Encoding.UTF8);

        var csvWbL = TableDiffEngine.LoadWorkbook(tmpCsvLeft, "ActBossSchedule.csv");
        var csvWbR = TableDiffEngine.LoadWorkbook(tmpCsvRight, "ActBossSchedule.csv");
        Assert.Equal(csvWbL[0].Name, csvWbR[0].Name);

        var csvDiff = TableDiffEngine.CompareSheets(csvWbL[0], csvWbR[0], keyColumnIndex: 0);
        Assert.Equal(0, csvDiff.AddedCount);
        Assert.Equal(0, csvDiff.RemovedCount);
        Assert.Equal(1, csvDiff.ModifiedCount);
        Assert.Equal(3, csvDiff.Rows.Count(r => r.Kind == DiffLineKind.Unchanged));
    }

    [Fact]
    public async Task P1Workflow_AutoProps_ExclusiveLock_Blame_BranchPinExternals_MergeInfo_And_RepairMove()
    {
        // Setup standard trunk/branches structure
        await _svn.MakeRemoteDirAsync($"{_repoUrl}/trunk", "init trunk");
        await _svn.MakeRemoteDirAsync($"{_repoUrl}/branches", "init branches");
        await _svn.CheckoutAsync($"{_repoUrl}/trunk", _wc1Dir);

        // 1. Structured Property Form & `tsvn:autoprops` + `svn:externals` parser (Module 1)
        var parsedExt = SvnExternalItem.ParseAll("-r 12 https://svn.example.com/common@15 Libs/Common");
        Assert.Single(parsedExt);
        Assert.Equal("12", parsedExt[0].PinnedRevision);
        Assert.Equal("15", parsedExt[0].PegRevision);
        Assert.Equal("Libs/Common", parsedExt[0].LocalSubPath);

        var setPropRes = await _svn.SetPropertyAsync(_wc1Dir, "tsvn:autoprops", "*.png = svn:needs-lock=*\n");
        Assert.True(setPropRes.IsSuccess, setPropRes.StandardError);
        var heroPng = Path.Combine(_wc1Dir, "hero.png");
        await File.WriteAllBytesAsync(heroPng, [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02]);
        var codeFile = Path.Combine(_wc1Dir, "battle.cs");
        await File.WriteAllTextAsync(codeFile, "int dmg = 10;\nint crit = 2;\n", Encoding.UTF8);

        var addRes = await _svn.AddAsync([heroPng, codeFile], _wc1Dir);
        Assert.True(addRes.IsSuccess, addRes.StandardError);

        // Verify `tsvn:autoprops` automatically attached `svn:needs-lock` to `hero.png`!
        var pngProps = await _svn.GetPropertiesAsync(heroPng);
        Assert.True(pngProps.ContainsKey("svn:needs-lock"));

        var st1 = await _svn.GetStatusAsync(_wc1Dir, includeUnversioned: false);
        var ci1 = await _svn.CommitAsync(st1, "feat: add hero texture and battle script", _wc1Dir);
        Assert.True(ci1.IsSuccess, ci1.StandardError);

        // Exclusive Lock -> Unlock roundtrip (FR-06-01)
        var lockRes = await _svn.LockFilesAsync([heroPng], "美术正在修改贴图");
        Assert.True(lockRes.IsSuccess, lockRes.StandardError);
        var lockedInfo = await _svn.GetInfoAsync(heroPng);
        Assert.False(string.IsNullOrEmpty(lockedInfo?.LockOwner));

        var unlockRes = await _svn.UnlockFilesAsync([heroPng]);
        Assert.True(unlockRes.IsSuccess, unlockRes.StandardError);

        // 2. Blame Line-by-Line Annotation (Module 2 - FR-07-04)
        await File.WriteAllTextAsync(codeFile, "int dmg = 10;\nint crit = 5;\n", Encoding.UTF8);
        var st2 = await _svn.GetStatusAsync(_wc1Dir, includeUnversioned: false);
        await _svn.CommitAsync(st2, "balance: increase crit multiplier", _wc1Dir);

        var blameLines = await _svn.GetBlameAsync(codeFile);
        Assert.Equal(2, blameLines.Count);
        Assert.NotEqual(blameLines[0].Revision, blameLines[1].Revision);
        Assert.Equal("balance: increase crit multiplier", blameLines[1].CommitMessage);

        // 3. Branch Creation + Cherry-pick Merge + `svn:mergeinfo` graying + Dry-run (Module 3 - FR-04-02~04)
        var branchUrl = $"{_repoUrl}/branches/feat_v2";
        var brRes = await _svn.CreateBranchOrTagAsync($"{_repoUrl}/trunk", branchUrl, "branch: create feat_v2", "HEAD", pinExternals: true);
        Assert.True(brRes.IsSuccess, brRes.StandardError);

        await _svn.CheckoutAsync(branchUrl, _wc2Dir);
        var brCode = Path.Combine(_wc2Dir, "battle.cs");
        await File.WriteAllTextAsync(brCode, "int dmg = 99;\nint crit = 5;\n", Encoding.UTF8);
        var brCommit = await _svn.CommitAsync(await _svn.GetStatusAsync(_wc2Dir, false), "feat: boost damage on branch", _wc2Dir);
        Assert.True(brCommit.IsSuccess, brCommit.StandardError);

        await _svn.UpdateAsync([_wc1Dir]);
        var beforeCandidates = await _svn.GetMergeCandidatesAsync(branchUrl, _wc1Dir);
        var eligible = beforeCandidates.First(c => c.LogEntry.Message.Contains("boost damage"));
        Assert.False(eligible.IsAlreadyMerged);

        // Dry-run preview must NOT modify local working file!
        var dryRes = await _svn.MergeCherryPickAsync(branchUrl, _wc1Dir, [eligible.LogEntry.Revision], dryRun: true);
        Assert.True(dryRes.IsSuccess, dryRes.StandardError);
        Assert.Contains("dmg = 10", await File.ReadAllTextAsync(codeFile));

        // Real cherry-pick merge updates file AND marks revision as already merged in `GetMergeCandidatesAsync`!
        var mergeRes = await _svn.MergeCherryPickAsync(branchUrl, _wc1Dir, [eligible.LogEntry.Revision], dryRun: false);
        Assert.True(mergeRes.IsSuccess, mergeRes.StandardError);
        Assert.Contains("dmg = 99", await File.ReadAllTextAsync(codeFile));

        var afterCandidates = await _svn.GetMergeCandidatesAsync(branchUrl, _wc1Dir);
        Assert.True(afterCandidates.First(c => c.LogEntry.Revision == eligible.LogEntry.Revision).IsAlreadyMerged);

        await _svn.CommitAsync(await _svn.GetStatusAsync(_wc1Dir, false), "merge: cherry-pick branch boost", _wc1Dir);

        // 4. Repair Move Lineage (FR-03-05): Simulate OS rename + edit -> Missing + Unversioned -> RepairMove!
        var renamedPath = Path.Combine(_wc1Dir, "combat_core.cs");
        File.Move(codeFile, renamedPath);
        await File.WriteAllTextAsync(renamedPath, "int dmg = 120; // edited after OS rename\n", Encoding.UTF8);

        var brokenStatus = await _svn.GetStatusAsync(_wc1Dir, includeUnversioned: true);
        Assert.Contains(brokenStatus, s => s.ItemStatus == SvnItemStatus.Missing);
        Assert.Contains(brokenStatus, s => s.ItemStatus == SvnItemStatus.Unversioned);

        var repairRes = await _svn.RepairMoveOrCopyAsync(codeFile, renamedPath, isCopy: false);
        Assert.True(repairRes.IsSuccess, repairRes.StandardError);

        var repairedStatus = await _svn.GetStatusAsync(_wc1Dir, includeUnversioned: true);
        Assert.Contains(repairedStatus, s => s.FullPath == renamedPath && s.ItemStatus == SvnItemStatus.Added && s.IsCopied);
        Assert.Contains("edited after OS rename", await File.ReadAllTextAsync(renamedPath));
    }

    [Fact]
    public async Task P2CompleteSuite_Shelving_Patch_Changelist_CompareRevs_GraphSvg_SubWcRev_ClientHooks_And_Maintenance()
    {
        // 1. Create standalone FSFS repository with standard trunk/branches/tags (FR-02-06)
        var fsfsRepoDir = Path.Combine(_tempRoot, "fsfs_p2_repo");
        var (createdOk, repoUri, _) = await _svn.CreateLocalFsfsRepositoryAsync(fsfsRepoDir, createStandardTrunkBranchesTags: true);
        Assert.True(createdOk);

        // 2. In-Place Import a local project directory directly into `trunk` (FR-02-05)
        var projDir = Path.Combine(_tempRoot, "inplace_proj");
        Directory.CreateDirectory(projDir);
        var verTplFile = Path.Combine(projDir, "Version.h.in");
        await File.WriteAllTextAsync(verTplFile, "#define BUILD_REV $WCREV$\n#define DIRTY \"$WCMODS?MODIFIED:CLEAN$\"\n", Encoding.UTF8);
        var logicFile = Path.Combine(projDir, "game_logic.cs");
        await File.WriteAllTextAsync(logicFile, "int level = 1;\n", Encoding.UTF8);

        var inPlaceRes = await _svn.InPlaceImportAsync(projDir, $"{repoUri}/trunk", "feat: initial in-place import");
        Assert.True(inPlaceRes.IsSuccess, inPlaceRes.StandardError);

        // 3. Changelist (`ignore-on-commit`) + Shelving & Unshelving lossless roundtrip (FR-03-06, FR-03-08)
        await File.WriteAllTextAsync(logicFile, "int level = 50; // WIP feature\n", Encoding.UTF8);
        var binAsset = Path.Combine(projDir, "icon.bin");
        await File.WriteAllBytesAsync(binAsset, [0xDE, 0xAD, 0xBE, 0xEF, 0x42]);

        var clRes = await _svn.SetChangelistAsync([logicFile], "ignore-on-commit", projDir);
        Assert.True(clRes.IsSuccess, clRes.StandardError);
        var clStatus = await _svn.GetStatusAsync(projDir, includeUnversioned: true);
        Assert.Contains(clStatus, s => s.FullPath == logicFile && s.Changelist == "ignore-on-commit");

        var shelf = await _svn.Shelves.CreateShelfAsync(projDir, "wip-level50", "暂存新关卡与二进制图标", clStatus, revertWorkingCopyAfterShelve: true);
        Assert.Equal("wip-level50", shelf.Name);
        Assert.Contains("level = 1;", await File.ReadAllTextAsync(logicFile));
        Assert.False(File.Exists(binAsset));

        int restoredCount = await _svn.Shelves.UnshelveAsync(projDir, "wip-level50", keepShelfSnapshot: false);
        Assert.Equal(2, restoredCount);
        Assert.Contains("level = 50;", await File.ReadAllTextAsync(logicFile));
        Assert.Equal([0xDE, 0xAD, 0xBE, 0xEF, 0x42], await File.ReadAllBytesAsync(binAsset));
        Assert.Empty(_svn.Shelves.ListShelves(projDir));

        // 4. Unified Diff Patch Generation & `svn patch` Application (FR-03-08)
        var patchContent = await _svn.Shelves.CreateUnifiedPatchAsync(projDir, [logicFile]);
        Assert.Contains("+int level = 50;", patchContent);
        var patchFile = Path.Combine(_tempRoot, "level50.patch");
        await File.WriteAllTextAsync(patchFile, patchContent, new UTF8Encoding(false));

        var trackedOnly = (await _svn.GetStatusAsync(projDir, includeUnversioned: false)).ToList();
        await _svn.SafeRevertAsync(trackedOnly, backupModifiedToTrash: false);
        Assert.Contains("level = 1;", await File.ReadAllTextAsync(logicFile));

        var applyPatchRes = await _svn.Shelves.ApplyUnifiedPatchAsync(projDir, patchFile, dryRun: false);
        Assert.True(applyPatchRes.IsSuccess, applyPatchRes.StandardError);
        Assert.Contains("level = 50;", await File.ReadAllTextAsync(logicFile));

        // 5. Client Lifecycle Hook blocking non-zero exit code & passing zero exit code (FR-08-02)
        _config.Current.ClientHooks.Add(new ClientHookRule
        {
            Stage = ClientHookStage.PreCommit,
            WorkingCopyPrefix = projDir,
            CommandLine = "exit 2",
            Enabled = true
        });
        var blockedCi = await _svn.CommitAsync(await _svn.GetStatusAsync(projDir, includeUnversioned: true), "feat: try commit while blocked", projDir);
        Assert.False(blockedCi.IsSuccess);
        Assert.Contains("PreCommit", blockedCi.StandardError);

        _config.Current.ClientHooks.Clear();
        var okCi = await _svn.CommitAsync(await _svn.GetStatusAsync(projDir, includeUnversioned: true), "feat: commit level 50 and binary icon", projDir);
        Assert.True(okCi.IsSuccess, okCi.StandardError);

        // 6. Branch + Compare Two Revisions + Incremental Hotfix Package Export + Revision Graph SVG & Statistics (FR-05-04, FR-05-05)
        await _svn.CreateBranchOrTagAsync($"{repoUri}/trunk", $"{repoUri}/branches/release_1_0", "branch: release 1.0", "HEAD");
        var diffSummary = await _svn.CompareRevisionsSummarizeAsync($"{repoUri}/trunk", "2", null, "3");
        Assert.Contains(diffSummary, d => d.PathOrUrl.EndsWith("game_logic.cs") && d.ItemStatus == "modified");
        Assert.Contains(diffSummary, d => d.PathOrUrl.EndsWith("icon.bin") && d.ItemStatus == "added");

        var hotfixOut = Path.Combine(_tempRoot, "hotfix_pkg");
        int hotfixExported = await _svn.ExportDiffSummaryPackageAsync($"{repoUri}/trunk", "3", diffSummary, hotfixOut);
        Assert.Equal(2, hotfixExported);
        Assert.True(File.Exists(Path.Combine(hotfixOut, "game_logic.cs")));
        Assert.True(File.Exists(Path.Combine(hotfixOut, "icon.bin")));

        var allLogs = await _svn.GetLogAsync(repoUri, "HEAD", "1", limit: 100);
        var graph = RevisionGraphEngine.BuildGraph(allLogs);
        Assert.Contains("trunk", graph.Lanes);
        Assert.Contains("branches/release_1_0", graph.Lanes);
        Assert.Contains(graph.Edges, e => e.IsCrossBranchCopy);

        var svg = RevisionGraphEngine.ExportToSvg(graph);
        Assert.Contains("<svg", svg);
        Assert.Contains("branches/release_1_0", svg);

        var stats = RevisionGraphEngine.ComputeStatistics(allLogs);
        Assert.True(stats.TotalCommits >= 3);
        Assert.NotEmpty(stats.ByAuthor);
        Assert.NotEmpty(stats.ByWeek);

        // 7. SubWCRev Macro Substitution + `.subwcrevignore` (FR-07-05)
        await _svn.UpdateAsync([projDir]);
        await File.WriteAllTextAsync(Path.Combine(projDir, ".subwcrevignore"), "ignored_local.cfg\n", Encoding.UTF8);
        var snapClean = await SubWcRevEngine.ScanWorkingCopyAsync(_svn, projDir);
        Assert.True(snapClean.IsInSvn);
        Assert.False(snapClean.HasModifications);

        var renderedHeader = SubWcRevEngine.SubstituteTemplate(await File.ReadAllTextAsync(verTplFile), snapClean);
        Assert.Contains($"#define BUILD_REV {snapClean.MaxCommitRev}", renderedHeader);
        Assert.Contains("#define DIRTY \"CLEAN\"", renderedHeader);

        // 8. Clean Export & Unversion Working Copy (FR-02-05, FR-02-06)
        var cleanExportDir = Path.Combine(_tempRoot, "clean_release");
        var expRes = await _svn.ExportCleanTreeAsync(projDir, cleanExportDir);
        Assert.True(expRes.IsSuccess, expRes.StandardError);
        Assert.False(Directory.Exists(Path.Combine(cleanExportDir, ".svn")));
        Assert.True(File.Exists(Path.Combine(cleanExportDir, "game_logic.cs")));

        int removedSvnDirs = _svn.UnversionWorkingCopy(projDir, backupDotSvnToTrash: false);
        Assert.True(removedSvnDirs >= 1);
        Assert.False(Directory.Exists(Path.Combine(projDir, ".svn")));
        Assert.True(File.Exists(logicFile));
    }

    private static void CreateMinimalXlsx(string path, string sheetName, string[][] rows)
    {
        using var fs = File.Create(path);
        using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create);

        void WriteEntry(string name, string xml)
        {
            var e = zip.CreateEntry(name);
            using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            w.Write(xml);
        }

        WriteEntry("xl/workbook.xml", $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"
                      xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets><sheet name="{sheetName}" sheetId="1" r:id="rId1"/></sheets>
            </workbook>
            """);

        WriteEntry("xl/_rels/workbook.xml.rels", """
            <?xml version="1.0" encoding="UTF-8"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """);

        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""");
        for (int r = 0; r < rows.Length; r++)
        {
            sb.Append($"<row r=\"{r + 1}\">");
            for (int c = 0; c < rows[r].Length; c++)
            {
                char colLetter = (char)('A' + c);
                sb.Append($"<c r=\"{colLetter}{r + 1}\" t=\"inlineStr\"><is><t>{System.Security.SecurityElement.Escape(rows[r][c])}</t></is></c>");
            }
            sb.Append("</row>");
        }
        sb.Append("</sheetData></worksheet>");
        WriteEntry("xl/worksheets/sheet1.xml", sb.ToString());
    }

    [Fact]
    public async Task TC45_DiffMergeEngine_PatienceMyersLargeFile_Diff3_LosslessEncoding_And_FastPristine_WorkCleanly()
    {
        // 1. 10,000-line Patience + Myers diff completes rapidly with exact hunk count
        var leftBig = new StringBuilder();
        var rightBig = new StringBuilder();
        for (int i = 1; i <= 10_000; i++)
        {
            leftBig.AppendLine($"public int Prop_{i} => {i};");
            rightBig.AppendLine(i == 2500 || i == 7500 ? $"public int Prop_{i} => {i * 10};" : $"public int Prop_{i} => {i};");
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (rows, hunks) = DiffMergeEngine.ComputeAlignedDiffWithHunks(leftBig.ToString(), rightBig.ToString());
        sw.Stop();
        Assert.Equal(2, hunks.Count);
        Assert.Equal(10_001, rows.Count); // 10,000 lines + trailing newline empty line
        Assert.True(sw.ElapsedMilliseconds < 500, $"10k-line diff took {sw.ElapsedMilliseconds}ms, expected < 500ms");

        // Context folding collapses unchanged regions around the 2 hunks cleanly
        var collapsed = DiffMergeEngine.FilterOrCollapseRows(rows, collapseUnchanged: true, contextLines: 3);
        Assert.True(collapsed.Count < 30, $"Expected collapsed rows < 30, got {collapsed.Count}");
        Assert.Contains(collapsed, r => r.LeftState == LineState.CollapsedSeparator && r.CollapsedCount > 2000);

        // 2. 4-level WhitespaceCompareMode verification
        var wsLeft = "int a = 1;   \nint   b = 2;\n";
        var wsRight = "int a = 1;\nint b = 2;\n";
        var (_, hCompareAll) = DiffMergeEngine.ComputeAlignedDiffWithHunks(wsLeft, wsRight, new DiffOptions(WhitespaceMode: WhitespaceCompareMode.CompareAll));
        var (_, hIgnoreTrail) = DiffMergeEngine.ComputeAlignedDiffWithHunks(wsLeft, wsRight, new DiffOptions(WhitespaceMode: WhitespaceCompareMode.IgnoreTrailingWhitespace));
        var (_, hIgnoreAmt) = DiffMergeEngine.ComputeAlignedDiffWithHunks(wsLeft, wsRight, new DiffOptions(WhitespaceMode: WhitespaceCompareMode.IgnoreWhitespaceAmount));
        Assert.Single(hCompareAll);
        Assert.Single(hIgnoreTrail); // line 1 trailing ignored, line 2 internal whitespace still differs
        Assert.Empty(hIgnoreAmt);    // both trailing & amount ignored -> 0 hunks

        // 3. Diff3 3-Way Merge: non-overlapping edits auto-merge, identical edits deduplicate, overlapping divergent edits conflict
        var baseTxt = "line1\nctxA\nline2\nctxB\nline3\nctxC\nline5";
        var theirsTxt = "line1_theirs\nctxA\nline2\nctxB\nBOTH_SAME\nctxC\nCONFLICT_THEIRS";
        var mineTxt = "line1\nctxA\nline2_mine\nctxB\nBOTH_SAME\nctxC\nCONFLICT_MINE";

        var mergeChunks = DiffMergeEngine.ComputeThreeWayMerge(baseTxt, theirsTxt, mineTxt);
        Assert.Single(mergeChunks, c => c.IsConflict);
        var renderedBefore = DiffMergeEngine.RenderMergedDocument(mergeChunks);
        Assert.Contains("line1_theirs", renderedBefore);
        Assert.Contains("line2_mine", renderedBefore);
        Assert.Contains("BOTH_SAME", renderedBefore);
        Assert.Contains("<<<<<<<", renderedBefore);

        mergeChunks.First(c => c.IsConflict).Choice = MergeChunkChoice.AcceptBothTheirsFirst;
        var renderedAfter = DiffMergeEngine.RenderMergedDocument(mergeChunks);
        Assert.DoesNotContain("<<<<<<<", renderedAfter);
        Assert.Contains("CONFLICT_THEIRS\nCONFLICT_MINE", renderedAfter);

        // 4. Lossless Encoding & EOL preservation (UTF-8 BOM + CRLF & .bak backup) + 8KB Binary Sniffer
        var encFile = Path.Combine(_tempRoot, "utf8bom_crlf.lua");
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var originalBytes = utf8Bom.GetPreamble().Concat(utf8Bom.GetBytes("local x = '中文'\r\nreturn x\r\n")).ToArray();
        await File.WriteAllBytesAsync(encFile, originalBytes);

        Assert.Equal(DetectedFileModality.Text, DiffMergeEngine.SniffModality(encFile));
        var (_, prof) = DiffMergeEngine.ReadFileWithMetadata(encFile);
        Assert.Equal("UTF-8 BOM", prof.DisplayName);
        Assert.Equal("CRLF", prof.LineEndingLabel);

        await DiffMergeEngine.WriteFilePreservingProfileAsync(encFile, "local x = '已保存'\nreturn x\n", prof, createBackup: true);
        Assert.True(File.Exists(encFile + ".bak"));
        var savedBytes = await File.ReadAllBytesAsync(encFile);
        Assert.True(savedBytes[0] == 0xEF && savedBytes[1] == 0xBB && savedBytes[2] == 0xBF, "UTF-8 BOM must be preserved");
        Assert.Contains("\r\n", Encoding.UTF8.GetString(savedBytes, 3, savedBytes.Length - 3));

        var binFile = Path.Combine(_tempRoot, "custom.dat");
        await File.WriteAllBytesAsync(binFile, [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00]);
        Assert.Equal(DetectedFileModality.Binary, DiffMergeEngine.SniffModality(binFile));

        var textBytesFile = Path.Combine(_tempRoot, "unity_lua.bytes");
        await File.WriteAllTextAsync(textBytesFile, "local view = 'USlgSeasonLcViewRank'\nreturn view\n", Encoding.UTF8);
        Assert.Equal(DetectedFileModality.Text, DiffMergeEngine.SniffModality(textBytesFile));

        var binBytesFile = Path.Combine(_tempRoot, "unity_proto.bytes");
        await File.WriteAllBytesAsync(binBytesFile, [0x0A, 0x04, 0x00, 0x01, 0xFF, 0xFE, 0x00, 0x02]);
        Assert.Equal(DetectedFileModality.Binary, DiffMergeEngine.SniffModality(binBytesFile));

        // 5. Fast zero-process `.svn/wc.db` -> `.svn/pristine` local diff verification (< 80ms)
        var wcFast = Path.Combine(_tempRoot, "wc_fast_diff");
        var coRes = await _svn.CheckoutAsync(_repoUrl, wcFast);
        Assert.True(coRes.IsSuccess, coRes.StandardError);
        var targetLocal = Path.Combine(wcFast, "FastService.cs");
        await File.WriteAllTextAsync(targetLocal, "public class FastService {\n    public int Version => 1;\n}\n");
        Assert.True((await _svn.AddAsync([targetLocal])).IsSuccess);
        var ciRes = await _svn.CommitAsync(await _svn.GetStatusAsync(wcFast, false), "seed FastService.cs", wcFast);
        Assert.True(ciRes.IsSuccess, ciRes.StandardError);

        await File.AppendAllTextAsync(targetLocal, "// fast local diff edit\n");

        bool fastOk = _svn.TryLoadLocalDiffFast(targetLocal, out var fastPair);
        Assert.True(fastOk, "TryLoadLocalDiffFast should succeed via .svn/wc.db pristine lookup");
        Assert.NotNull(fastPair);
        Assert.True(fastPair!.UsedFastLocalPath);
        Assert.True(fastPair.LoadElapsedMs < 80, $"Expected fast local diff < 80ms, got {fastPair.LoadElapsedMs}ms");
        Assert.Contains("fast local diff edit", fastPair.RightText);
        Assert.DoesNotContain("fast local diff edit", fastPair.LeftText);
    }

    [Fact]
    public async Task CacheDaemon_ConcurrentPipeBurst_ColdAsyncSeed_WatcherFilter_And_OverlaySlotDiagnostics()
    {
        // 1. Verify FileSystemWatcher .svn internal churn filter (prevents TSVNCache / svn status WAL feedback loops)
        Assert.True(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\.svn"));
        Assert.True(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\.svn\tmp\svn-9A1B"));
        Assert.True(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\.svn\pristine\12\1234abcd.svn-base"));
        Assert.True(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\.svn\wc.db-wal"));
        Assert.True(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\.svn\wc.db-shm"));
        Assert.True(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\.svn\wc.db-journal"));
        Assert.True(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\.svn\lock"));
        Assert.False(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\.svn\wc.db"));
        Assert.False(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\src\PlayerController.cs"));
        Assert.False(CacheDaemonServer.ShouldIgnoreWatcherPath(@"E:\Repo\scripts\svn_helper.lua"));

        // 2. Verify Windows 11/10 ShellIconOverlayIdentifiers slot priority with 9-space CrossSVN + .WorkspaceExt + OneDrive + TortoiseSVN
        var sampleRegistryKeys = new[]
        {
            "         1CrossSVN_Conflicted", "         2CrossSVN_Modified", "         3CrossSVN_Added",
            "         4CrossSVN_Deleted", "         5CrossSVN_Locked", "         6CrossSVN_Normal",
            "  OneDrive1", "  OneDrive2", "  OneDrive3", "  OneDrive4", "  OneDrive5", "  OneDrive6", "  OneDrive7",
            "  Tortoise1Normal", "  Tortoise2Modified", "  Tortoise3Conflict", "  Tortoise4Locked",
            "  Tortoise5ReadOnly", "  Tortoise6Deleted", "  Tortoise7Added", "  Tortoise8Ignored", "  Tortoise9Unversioned",
            "EnhancedStorageShell", "Offline Files"
        };
        var slotReport = CrossSvn.Core.Platform.ShellIntegrationInstaller.AnalyzeOverlaySubKeyNames(sampleRegistryKeys);
        Assert.Equal(24, slotReport.TotalSlotCount);
        Assert.Equal(6, slotReport.CrossSvnSlotCount);
        Assert.Equal(6, slotReport.CrossSvnActiveInTop11Count);
        Assert.Equal(9, slotReport.TortoiseSlotCount);
        Assert.Equal(2, slotReport.TortoiseActiveInTop15Count);
        Assert.True(slotReport.BothInstalled);
        Assert.True(slotReport.ExceedsWindowsSlotLimit);

        // Verify Windows 11 11-slot hard cutoff scenario with \t\t\tIDM + 6-space .WorkspaceExt0..6: all 6 CrossSVN slots stay in top 11!
        var win11CrowdedKeys = new[]
        {
            "\t\t\tIDM Shell Extension",
            "      .WorkspaceExt0", "      .WorkspaceExt1", "      .WorkspaceExt2", "      .WorkspaceExt3",
            "      .WorkspaceExt4", "      .WorkspaceExt5", "      .WorkspaceExt6",
            "         1CrossSVN_Conflicted", "         2CrossSVN_Modified", "         3CrossSVN_Added",
            "         4CrossSVN_Deleted", "         5CrossSVN_Locked", "         6CrossSVN_Normal"
        };
        var win11Report = CrossSvn.Core.Platform.ShellIntegrationInstaller.AnalyzeOverlaySubKeyNames(win11CrowdedKeys);
        Assert.Equal(6, win11Report.CrossSvnActiveInTop11Count);

        // 3. Verify cold WC non-blocking PENDING response -> background wc.db seed -> 24-way concurrent Named Pipe burst
        var wcCold = Path.Combine(_tempRoot, "wc_cold_burst");
        Assert.True((await _svn.CheckoutAsync(_repoUrl, wcCold)).IsSuccess);

        var trackedClean = Path.Combine(wcCold, "CleanConfig.json");
        await File.WriteAllTextAsync(trackedClean, "{\"ok\":true}\n", Encoding.UTF8);
        Assert.True((await _svn.AddAsync([trackedClean])).IsSuccess);
        var commitClean = await _svn.CommitAsync(await _svn.GetStatusAsync(wcCold, false), "feat: add CleanConfig.json", wcCold);
        Assert.True(commitClean.IsSuccess, commitClean.StandardError);

        var unversionedArtifact = Path.Combine(wcCold, "TempBuild.bin");
        await File.WriteAllTextAsync(unversionedArtifact, "unversioned", Encoding.UTF8);

        var burstEndpoint = $"CrossSvnBurstPipe_{Guid.NewGuid():N}";
        var freshCfg = new ClientConfigService(Path.Combine(_tempRoot, "burst_cfg.json"));
        await using var daemon = new CacheDaemonServer(freshCfg, _svn, _cache, burstEndpoint);
        daemon.Start();

        // Cold query before WC is registered: must respond immediately with PENDING (never stalling IPC)
        var coldResp = daemon.ProcessMessage(new IpcEnvelope
        {
            Event = "RequestBadges",
            Params = new IpcRequestParams { Paths = [trackedClean] }
        });
        Assert.NotNull(coldResp?.Badges);
        Assert.True(
            coldResp!.Badges!.TryGetValue(trackedClean, out var firstToken) &&
            firstToken is "PENDING" or "NORMAL",
            $"Unexpected initial badge token: {firstToken}");

        // Wait briefly for background wc.db seed to mark WC ready
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var probe = await ShellIpcClient.SendAsync(new IpcEnvelope
            {
                Event = "RequestBadges",
                Params = new IpcRequestParams { Paths = [trackedClean] }
            }, timeoutMs: 300, customEndpoint: burstEndpoint);

            if (probe?.Badges is not null &&
                probe.Badges.TryGetValue(trackedClean, out var tok) &&
                tok == "NORMAL")
            {
                break;
            }
            await Task.Delay(40);
        }

        // Fire 24 parallel IPC client connections simultaneously against the 8-way NamedPipe listener pool
        var burstTasks = Enumerable.Range(0, 24).Select(_ => ShellIpcClient.SendAsync(new IpcEnvelope
        {
            Event = "RequestBadges",
            Params = new IpcRequestParams { Paths = [wcCold, trackedClean, unversionedArtifact] }
        }, timeoutMs: 500, customEndpoint: burstEndpoint)).ToArray();

        var burstResults = await Task.WhenAll(burstTasks);
        foreach (var r in burstResults)
        {
            Assert.NotNull(r?.Badges);
            Assert.Equal("NORMAL", r!.Badges![trackedClean]);
            Assert.Equal("NORMAL", r.Badges[wcCold]);
            Assert.False(r.Badges.ContainsKey(unversionedArtifact)); // Unversioned fast-path -> NONE (omitted)
        }

        // 4. Verify Explorer 2-file multi-select diff coalescer (merges 2 per-file invocations into [fileA, fileB])
        var fileA = Path.Combine(_tempRoot, "PairLeft.cs");
        var fileB = Path.Combine(_tempRoot, "PairRight.cs");
        var fileC = Path.Combine(_tempRoot, "PairExtra.cs");
        await File.WriteAllTextAsync(fileA, "int x = 1;\n", Encoding.UTF8);
        await File.WriteAllTextAsync(fileB, "int x = 2;\n", Encoding.UTF8);
        await File.WriteAllTextAsync(fileC, "int x = 3;\n", Encoding.UTF8);

        var coalesceTag = $"TestTag_{Guid.NewGuid():N}";
        var leaderTask = Task.Run(() =>
        {
            var opts = CrossSvn.Core.Cli.CliArgsParser.Parse(["--command", "diff", "--path", fileA]);
            bool keepRunning = CrossSvn.Gui.MultiSelectDiffCoalescer.TryCoalesceExplorerSelection(ref opts, coalesceTag, collectWindowMs: 400);
            return (keepRunning, opts);
        });

        await Task.Delay(35);
        var followerTask = Task.Run(() =>
        {
            var opts = CrossSvn.Core.Cli.CliArgsParser.Parse(["--command", "diff", "--path", fileB]);
            bool keepRunning = CrossSvn.Gui.MultiSelectDiffCoalescer.TryCoalesceExplorerSelection(ref opts, coalesceTag, collectWindowMs: 400);
            return (keepRunning, opts);
        });

        var (leaderAlive, leaderOpts) = await leaderTask;
        var (followerAlive, _) = await followerTask;
        Assert.True(leaderAlive);
        Assert.False(followerAlive); // 2nd Explorer process hands off its path and exits cleanly!
        Assert.Equal(2, leaderOpts.Paths.Count);
        Assert.Equal(Path.GetFullPath(fileA), leaderOpts.Paths[0]);
        Assert.Equal(Path.GetFullPath(fileB), leaderOpts.Paths[1]);

        // 3rd simultaneous file in same batch is suppressed cleanly
        var thirdOpts = CrossSvn.Core.Cli.CliArgsParser.Parse(["--command", "diff", "--path", fileC]);
        Assert.False(CrossSvn.Gui.MultiSelectDiffCoalescer.TryCoalesceExplorerSelection(ref thirdOpts, coalesceTag, collectWindowMs: 400));

        // Cross-folder 2-step "Select Left" -> "Compare with Left" state persistence
        var stateDir = Path.Combine(_tempRoot, "diff_left_state");
        CrossSvn.Gui.MultiSelectDiffCoalescer.SaveSelectedLeftFile(fileA, stateDir);
        Assert.Equal(Path.GetFullPath(fileA), CrossSvn.Gui.MultiSelectDiffCoalescer.TryLoadSelectedLeftFile(stateDir));
    }

    [Fact]
    public async Task ShellIpcClient_SyncOverAsyncUnderBlockingSynchronizationContext_NeverDeadlocks()
    {
        var customEndpoint = OperatingSystem.IsWindows()
            ? $"CrossSvnSyncCtxPipe_{Guid.NewGuid():N}"
            : Path.Combine(_tempRoot, "sync_ctx_ipc.sock");

        await using var daemon = new CacheDaemonServer(_config, _svn, _cache, customEndpoint);
        daemon.Start();
        await Task.Delay(50);

        // Simulate a single-threaded UI SynchronizationContext whose thread is blocked on .GetAwaiter().GetResult().
        // Without ConfigureAwait(false), SendAsync deadlocks permanently when resuming on the blocked UI thread.
        var done = new TaskCompletionSource<IpcEnvelope?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            var prev = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new BlockingSingleThreadSyncContext());
                var resp = ShellIpcClient.SendAsync(new IpcEnvelope
                {
                    Event = "RequestBadges",
                    Params = new IpcRequestParams { Paths = [] }
                }, timeoutMs: 500, customEndpoint: customEndpoint).GetAwaiter().GetResult();
                done.TrySetResult(resp);
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prev);
            }
        })
        { IsBackground = true };

        uiThread.Start();
        var completed = await Task.WhenAny(done.Task, Task.Delay(3000));
        Assert.Same(done.Task, completed);
        var result = await done.Task;
        Assert.NotNull(result);
        Assert.Equal("PushBadges", result!.Event);
    }

    private sealed class BlockingSingleThreadSyncContext : SynchronizationContext
    {
        // Deliberately never pumps posted callbacks while the calling thread is blocked,
        // faithfully reproducing a deadlocked UI SynchronizationContext if ConfigureAwait(false) is missing.
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    [Fact]
    public void LinuxNemoMenuInstaller_GeneratesActionsAndCascadingSubmenu_AndUninstallPreservesUserEntries()
    {
        var fakeHome = Path.Combine(_tempRoot, "fake_nemo_home");
        var nemoCfg = Path.Combine(fakeHome, ".config", "nemo");
        Directory.CreateDirectory(nemoCfg);

        var treePath = Path.Combine(nemoCfg, "actions-tree.json");
        File.WriteAllText(treePath, """
            {
              "toplevel": [
                {
                  "uuid": "user_custom.nemo_action",
                  "type": "action",
                  "user-label": null,
                  "user-icon": null,
                  "accelerator": null
                }
              ]
            }
            """, Encoding.UTF8);

        ShellIntegrationInstaller.InstallLinuxNemoMenus(fakeHome, "/opt/crosssvn/CrossSVN", "zh-CN");

        var actionsDir = Path.Combine(fakeHome, ".local", "share", "nemo", "actions");
        Assert.True(File.Exists(Path.Combine(actionsDir, "crosssvn_invoke.sh")));
        Assert.True(File.Exists(Path.Combine(actionsDir, "crosssvn_00_checkout.nemo_action")));
        Assert.True(File.Exists(Path.Combine(actionsDir, "crosssvn_01_update.nemo_action")));
        Assert.True(File.Exists(Path.Combine(actionsDir, "crosssvn_03a_diff_left.nemo_action")));

        var treeJson = File.ReadAllText(treePath, Encoding.UTF8);
        Assert.Contains("\"crosssvn_submenu\"", treeJson);
        Assert.Contains("\"user-label\": \"CrossSVN\"", treeJson);
        Assert.Contains("\"crosssvn_01_update.nemo_action\"", treeJson);
        Assert.Contains("\"user_custom.nemo_action\"", treeJson);

        ShellIntegrationInstaller.UninstallLinuxNemoMenus(fakeHome);

        Assert.False(File.Exists(Path.Combine(actionsDir, "crosssvn_invoke.sh")));
        Assert.False(File.Exists(Path.Combine(actionsDir, "crosssvn_01_update.nemo_action")));
        var afterUninstall = File.ReadAllText(treePath, Encoding.UTF8);
        Assert.DoesNotContain("crosssvn_submenu", afterUninstall);
        Assert.DoesNotContain("crosssvn_01_update.nemo_action", afterUninstall);
        Assert.Contains("\"user_custom.nemo_action\"", afterUninstall);
    }

    [Fact]
    public async Task Checkout_PromptsForCredentials_OnFirstUse_And_OnInsufficientPermissions()
    {
        // 1. Verify CredentialStore hierarchical URL/origin matching & IsAuthenticationFailure detection
        var vault = new CredentialStore(Path.Combine(_tempRoot, "auth_vault_check"));
        vault.SaveCredential("https://svn.example.com:8443/repos/game/trunk", "alice", "secretA");
        Assert.Equal(("alice", "secretA"), vault.GetCredential("https://svn.example.com:8443/repos/game/trunk"));
        Assert.Equal(("alice", "secretA"), vault.GetCredential("https://svn.example.com:8443/repos/game/branches/dev"));

        // Per-path override wins over origin fallback
        vault.SaveCredential("https://svn.example.com:8443/repos/secret", "bob", "secretB");
        Assert.Equal(("bob", "secretB"), vault.GetCredential("https://svn.example.com:8443/repos/secret/sub"));
        Assert.Equal(("alice", "secretA"), vault.GetCredential("https://svn.example.com:8443/repos/game/trunk"));

        Assert.True(new SvnCommandResult(1, "", "svn: E175013: Access to '/repos/secret' forbidden", 10).IsAuthenticationFailure);
        Assert.True(new SvnCommandResult(1, "", "svn: E215004: No more credentials or we tried too many times.", 10).IsAuthenticationFailure);
        Assert.True(new SvnCommandResult(1, "", "svn: E170001: Authorization failed", 10).IsAuthenticationFailure);
        Assert.True(new SvnCommandResult(1, "", "svn: E220001: Unreadable path", 10).IsAuthenticationFailure);

        // 2. Real svnserve authentication & permission-denied end-to-end Checkout test
        var confDir = Path.Combine(_repoDir, "conf");
        await File.WriteAllTextAsync(Path.Combine(confDir, "svnserve.conf"),
            "[general]\nanon-access = none\nauth-access = write\npassword-db = passwd\nauthz-db = authz\nrealm = CrossSVN Test Realm\n",
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(confDir, "passwd"),
            "[users]\nnoperm = wrong_role_pass\nadmin = right_admin_pass\n",
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(confDir, "authz"),
            "[/]\nadmin = rw\nnoperm =\n",
            new UTF8Encoding(false));

        // Pick an ephemeral free localhost TCP port
        int port;
        using (var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            tcp.Start();
            port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
        }

        var svnservePsi = new ProcessStartInfo("svnserve")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        svnservePsi.ArgumentList.Add("-d");
        svnservePsi.ArgumentList.Add("--foreground");
        svnservePsi.ArgumentList.Add("-r");
        svnservePsi.ArgumentList.Add(_tempRoot);
        svnservePsi.ArgumentList.Add("--listen-host");
        svnservePsi.ArgumentList.Add("127.0.0.1");
        svnservePsi.ArgumentList.Add("--listen-port");
        svnservePsi.ArgumentList.Add(port.ToString());

        using var serverProc = Process.Start(svnservePsi);
        Assert.NotNull(serverProc);
        try
        {
            await Task.Delay(250);
            var svnServeUrl = $"svn://127.0.0.1:{port}/repo";

            // Scenario A: First-time checkout (empty vault) -> prompts user -> succeeds & saves credentials
            var cfgA = new ClientConfigService(Path.Combine(_tempRoot, "cfg_auth_a"));
            var credsA = new CredentialStore(cfgA.ConfigDirectory);
            var promptsA = new List<SvnCredentialRequest>();
            var execA = new SvnExecutor(cfgA, credsA)
            {
                CredentialPromptHandler = (req, _) =>
                {
                    promptsA.Add(req);
                    return Task.FromResult<SvnCredentialPromptResult?>(new("admin", "right_admin_pass", SaveCredentials: true));
                }
            };
            var svnA = new SvnClientService(cfgA, execA);
            var wcA = Path.Combine(_tempRoot, "wc_auth_first");
            var resA = await svnA.CheckoutAsync(svnServeUrl, wcA);
            Assert.True(resA.IsSuccess, resA.StandardError);
            Assert.Single(promptsA);
            Assert.Equal(("admin", "right_admin_pass"), credsA.GetCredential(svnServeUrl));

            // Scenario B: Cached account has NO permission (`noperm`) -> prompts user with SuggestedUsername="noperm" -> switches to `admin` & succeeds
            var cfgB = new ClientConfigService(Path.Combine(_tempRoot, "cfg_auth_b"));
            var credsB = new CredentialStore(cfgB.ConfigDirectory);
            credsB.SaveCredential(svnServeUrl, "noperm", "wrong_role_pass");
            var promptsB = new List<SvnCredentialRequest>();
            var execB = new SvnExecutor(cfgB, credsB)
            {
                CredentialPromptHandler = (req, _) =>
                {
                    promptsB.Add(req);
                    return Task.FromResult<SvnCredentialPromptResult?>(new("admin", "right_admin_pass", SaveCredentials: true));
                }
            };
            var svnB = new SvnClientService(cfgB, execB);
            var wcB = Path.Combine(_tempRoot, "wc_auth_noperm");
            var resB = await svnB.CheckoutAsync(svnServeUrl, wcB);
            Assert.True(resB.IsSuccess, resB.StandardError);
            Assert.Single(promptsB);
            Assert.Equal("noperm", promptsB[0].SuggestedUsername);
            Assert.Equal(("admin", "right_admin_pass"), credsB.GetCredential(svnServeUrl));

            // Scenario C: User cancels prompt -> returns auth failure cleanly without infinite loop
            var cfgC = new ClientConfigService(Path.Combine(_tempRoot, "cfg_auth_c"));
            var credsC = new CredentialStore(cfgC.ConfigDirectory);
            int promptCountC = 0;
            var execC = new SvnExecutor(cfgC, credsC)
            {
                CredentialPromptHandler = (_, _) =>
                {
                    promptCountC++;
                    return Task.FromResult<SvnCredentialPromptResult?>(null);
                }
            };
            var svnC = new SvnClientService(cfgC, execC);
            var resC = await svnC.CheckoutAsync(svnServeUrl, Path.Combine(_tempRoot, "wc_auth_cancel"));
            Assert.False(resC.IsSuccess);
            Assert.True(resC.IsAuthenticationFailure);
            Assert.Equal(1, promptCountC);
        }
        finally
        {
            try { if (!serverProc!.HasExited) serverProc.Kill(entireProcessTree: true); } catch { }
        }
    }

    [Fact]
    public async Task CacheDaemon_ObserveNonWcAncestorOrSubdir_NeverWipesTrackedBadges()
    {
        await _svn.MakeRemoteDirAsync($"{_repoUrl}/trunk/images", "init images");
        var co = await _svn.CheckoutAsync($"{_repoUrl}/trunk", _wc1Dir);
        Assert.True(co.IsSuccess, co.StandardError);

        var imgDir = Path.Combine(_wc1Dir, "images");
        var cleanFile = Path.Combine(imgDir, "clean.svg");
        await File.WriteAllTextAsync(cleanFile, "<svg/>", Encoding.UTF8);
        await _svn.CommitAsync(await _svn.GetStatusAsync(_wc1Dir, includeUnversioned: true), "add clean svg", _wc1Dir);

        var addedFile = Path.Combine(imgDir, "new_item.txt");
        await File.WriteAllTextAsync(addedFile, "hello", Encoding.UTF8);
        await _svn.AddAsync([addedFile], imgDir);

        var customEndpoint = OperatingSystem.IsWindows()
            ? $"CrossSvnBadgeGuardPipe_{Guid.NewGuid():N}"
            : Path.Combine(_tempRoot, "badge_guard.sock");

        await using var daemon = new CacheDaemonServer(_config, _svn, _cache, customEndpoint);
        daemon.Start();
        await daemon.RegisterAndRefreshWorkingCopyAsync(_wc1Dir);

        // 1. Observing a non-WC ancestor directory (like $HOME or _tempRoot) MUST be ignored and NEVER wipe WC badges
        await daemon.RegisterAndRefreshWorkingCopyAsync(_tempRoot);

        // 2. Observing a WC subdirectory (images/) MUST resolve to _wc1Dir and preserve cleanFile's NORMAL badge!
        await daemon.RegisterAndRefreshWorkingCopyAsync(imgDir);

        var resp = await ShellIpcClient.SendAsync(new IpcEnvelope
        {
            Event = "RequestBadges",
            Params = new IpcRequestParams { Paths = [_wc1Dir, imgDir, cleanFile, addedFile] }
        }, timeoutMs: 500, customEndpoint: customEndpoint);

        Assert.NotNull(resp?.Badges);
        Assert.Equal("ADDED", resp!.Badges![_wc1Dir]);
        Assert.Equal("ADDED", resp.Badges[imgDir]);
        Assert.Equal("NORMAL", resp.Badges[cleanFile]);
        Assert.Equal("ADDED", resp.Badges[addedFile]);
    }

    [Fact]
    public void LinuxOverlayEnvironment_DetectsBridgeSoAndBuildsTailoredSudoCommands()
    {
        // Ubuntu 26.04 GNOME Desktop (Nautilus installed, Nemo not installed, python3-nautilus missing)
        var ubuntuGnomeMissing = new LinuxOverlayEnvironmentReport(
            HasNautilus: true,
            HasNemo: false,
            HasNautilusScript: true,
            HasNemoScript: true,
            HasNautilusPythonBridge: false,
            HasNemoPythonBridge: false,
            PackageManager: "apt");

        Assert.True(ubuntuGnomeMissing.HasAnyMissingBridge);
        Assert.False(ubuntuGnomeMissing.IsEffectiveOverlayReady);
        Assert.Equal(
            "sudo apt update && sudo apt install -y python3-nautilus && nautilus -q",
            ubuntuGnomeMissing.BuildSudoInstallCommand());
        Assert.Equal(
            "apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y python3-nautilus",
            ubuntuGnomeMissing.BuildElevatedInstallShellScript());

        // Cinnamon / Linux Mint (Nemo installed, nemo-python missing)
        var mintCinnamonMissing = new LinuxOverlayEnvironmentReport(
            HasNautilus: false,
            HasNemo: true,
            HasNautilusScript: true,
            HasNemoScript: true,
            HasNautilusPythonBridge: false,
            HasNemoPythonBridge: false,
            PackageManager: "apt");

        Assert.Equal(
            "sudo apt update && sudo apt install -y nemo-python && nemo -q",
            mintCinnamonMissing.BuildSudoInstallCommand());

        // Verify multiarch libnautilus-python.so scanning (e.g. /usr/lib/x86_64-linux-gnu/nautilus/extensions-4/libnautilus-python.so)
        var fakeHome = Path.Combine(_tempRoot, "fake_ubuntu2604_home");
        var fakeLibRoot = Path.Combine(_tempRoot, "fake_usr_lib");
        var nautPyDir = Path.Combine(fakeHome, ".local", "share", "nautilus-python", "extensions");
        Directory.CreateDirectory(nautPyDir);
        File.WriteAllText(Path.Combine(nautPyDir, "crosssvn_nautilus.py"), "# stub\n");

        var envBeforeSo = ShellIntegrationInstaller.InspectLinuxOverlayEnvironment(fakeHome, [fakeLibRoot]);
        Assert.True(envBeforeSo.HasNautilusScript);
        Assert.False(envBeforeSo.HasNautilusPythonBridge);

        var multiarchExtDir = Path.Combine(fakeLibRoot, "x86_64-linux-gnu", "nautilus", "extensions-4");
        Directory.CreateDirectory(multiarchExtDir);
        File.WriteAllBytes(Path.Combine(multiarchExtDir, "libnautilus-python.so"), [0x7F, (byte)'E', (byte)'L', (byte)'F']);

        var envAfterSo = ShellIntegrationInstaller.InspectLinuxOverlayEnvironment(fakeHome, [fakeLibRoot]);
        Assert.True(envAfterSo.HasNautilusPythonBridge);
    }

    [Fact]
    public void UnixEasyUninstall_DesktopAction_SafetyGuard_And_MacTrashSelfCleanup()
    {
        // 1. Verify Linux .desktop entry contains localized right-click [Desktop Action Uninstall]
        var desktopText = CrossSvn.Gui.Views.SetupWizardWindow.BuildLinuxDesktopEntry(
            "/opt/crosssvn/CrossSVN",
            "/opt/crosssvn/app.png",
            "/opt/crosssvn");
        Assert.Contains("Actions=Uninstall;", desktopText);
        Assert.Contains("[Desktop Action Uninstall]", desktopText);
        Assert.Contains("Name[zh_CN]=卸载 CrossSVN", desktopText);
        Assert.Contains("--command uninstall-wizard --path \"/opt/crosssvn\"", desktopText);

        // 2. Verify uninstall directory safety fence blocks system/user roots while allowing CrossSVN directories
        var realHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(CrossSvn.Gui.Views.SetupWizardWindow.IsSafeInstallDirectoryToRemove(realHome));
        Assert.False(CrossSvn.Gui.Views.SetupWizardWindow.IsSafeInstallDirectoryToRemove(Path.Combine(realHome, "Desktop")));
        Assert.True(CrossSvn.Gui.Views.SetupWizardWindow.IsSafeInstallDirectoryToRemove(Path.Combine(_tempRoot, "CrossSVN")));
        Assert.True(CrossSvn.Gui.Views.SetupWizardWindow.IsSafeInstallDirectoryToRemove(Path.Combine(_tempRoot, "CrossSVN.app")));

        // 3. Verify macOS Drag-to-Trash detection & orphaned user artifact auto-cleanup
        var fakeMacHome = Path.Combine(_tempRoot, "fake_mac_home");
        var launchAgentsDir = Path.Combine(fakeMacHome, "Library", "LaunchAgents");
        var crossSvnDataDir = Path.Combine(fakeMacHome, ".crosssvn");
        Directory.CreateDirectory(launchAgentsDir);
        Directory.CreateDirectory(crossSvnDataDir);

        var plistPath = Path.Combine(launchAgentsDir, "io.crosssvn.daemon.plist");
        var sockPath = Path.Combine(crossSvnDataDir, "ipc.sock");
        var keepConfigPath = Path.Combine(crossSvnDataDir, "config.json");
        File.WriteAllText(plistPath, "<plist/>");
        File.WriteAllText(sockPath, "");
        File.WriteAllText(keepConfigPath, "{}");

        // Path inside ~/.Trash -> immediately detected as trashed
        Assert.True(ShellIntegrationInstaller.IsUnixInstallRemovedOrTrashed(
            "/Users/demo/.Trash/CrossSVN.app/Contents/MacOS/xsvn-daemon",
            fakeMacHome,
            simulateMacPlatform: true));

        // Missing original ~/Downloads path while moved into ~/Applications/CrossSVN.app -> NOT uninstalled!
        var movedDaemonPath = Path.Combine(fakeMacHome, "Applications", "CrossSVN.app", "Contents", "MacOS", "xsvn-daemon");
        Directory.CreateDirectory(Path.GetDirectoryName(movedDaemonPath)!);
        File.WriteAllBytes(movedDaemonPath, [0xCF, 0xFA, 0xED, 0xFE]);
        Assert.False(ShellIntegrationInstaller.IsUnixInstallRemovedOrTrashed(
            Path.Combine(fakeMacHome, "Downloads", "CrossSVN.app", "Contents", "MacOS", "xsvn-daemon"),
            fakeMacHome,
            simulateMacPlatform: true));

        // Once ~/Applications/CrossSVN.app is also deleted/trashed -> detected as uninstalled & auto-cleans plist/sock while preserving config.json!
        File.Delete(movedDaemonPath);
        Assert.True(ShellIntegrationInstaller.IsUnixInstallRemovedOrTrashed(
            movedDaemonPath,
            fakeMacHome,
            simulateMacPlatform: true));

        ShellIntegrationInstaller.CleanupOrphanedUnixUserArtifacts(fakeMacHome);
        Assert.False(File.Exists(plistPath));
        Assert.False(File.Exists(sockPath));
        Assert.True(File.Exists(keepConfigPath));
    }

    private sealed class SyncProgress(Action<SvnProgressEvent> onReport) : IProgress<SvnProgressEvent>
    {
        public void Report(SvnProgressEvent value) => onReport(value);
    }

    public void Dispose()
    {
        _cache.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                foreach (var f in Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp folder cleanup lock on Windows.
        }
    }
}
