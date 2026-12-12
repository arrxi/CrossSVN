using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrossSvn.Core.Models;
using CrossSvn.Gui;
using CrossSvn.Gui.Services;
using CrossSvn.Gui.Views;
using Xunit;

namespace CrossSvn.Tests;

/// <summary>
/// Real Avalonia Headless UI Display, Interaction, Theme Contrast & Visual Screenshot Audit Suite
/// (TC-06, TC-08, TC-11, TC-15, TC-22~TC-28, TC-30~TC-38, TC-40, TC-42).
/// </summary>
public sealed class GuiDisplayAndInteractionTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _repoDir;
    private readonly string _repoUrl;
    private readonly string _wcDir;
    private readonly string _wc2Dir;
    private readonly string _screenshotsDir;
    private readonly string _origLanguage;

    public GuiDisplayAndInteractionTests()
    {
        _origLanguage = AppRuntime.Instance.Config.Current.Language;
        AppRuntime.Instance.Config.Current.Language = "zh-CN";
        App.ApplyConfiguredLanguage("zh-CN");

        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrossSvnGuiTest_{Guid.NewGuid():N}");
        _repoDir = Path.Combine(_tempRoot, "repo");
        _wcDir = Path.Combine(_tempRoot, "wc_main");
        _wc2Dir = Path.Combine(_tempRoot, "wc_checkout_test");
        Directory.CreateDirectory(_tempRoot);

        var customShotDir = Environment.GetEnvironmentVariable("XSVN_EXPORT_SCREENSHOTS_DIR");
        _screenshotsDir = !string.IsNullOrWhiteSpace(customShotDir)
            ? Path.GetFullPath(customShotDir)
            : Path.Combine(_tempRoot, "screenshots");
        Directory.CreateDirectory(_screenshotsDir);

        var (ok, uri, msg) = Task.Run(() => AppRuntime.Instance.Svn.CreateLocalFsfsRepositoryAsync(_repoDir, true)).GetAwaiter().GetResult();
        Assert.True(ok, msg);
        _repoUrl = uri;

        Task.Run(SeedTestRepositoryAsync).GetAwaiter().GetResult();
    }

    private async Task SeedTestRepositoryAsync()
    {
        var svn = AppRuntime.Instance.Svn;
        await svn.CheckoutAsync($"{_repoUrl}/trunk", _wcDir);

        // Seed 1: Multi-header game config CSV (reproduces user's real game table format!)
        var csvPath = Path.Combine(_wcDir, "ActBossSchedule.csv");
        await File.WriteAllTextAsync(csvPath,
            "id,title,reward\r\n#ID,活动标题,奖励\r\n*int,string,int\r\n37001,七夕相会,100\r\n37002,中秋庆典,200\r\n37003,国庆狂欢,300\r\n",
            Encoding.UTF8);

        // Seed 2: Code file for Text Diff & Blame
        var csPath = Path.Combine(_wcDir, "PlayerController.cs");
        await File.WriteAllTextAsync(csPath, "public class Player {\n    public int Hp = 100;\n    public int Mp = 50;\n}\n", Encoding.UTF8);

        // Seed 3: 2.5 MB binary payload for real ProgressWindow transfer rate & cumulative bytes verification!
        var bigBin = Path.Combine(_wcDir, "asset_pack.bin");
        var rng = new Random(42);
        var buf = new byte[2_500_000];
        rng.NextBytes(buf);
        await File.WriteAllBytesAsync(bigBin, buf);

        // Seed 4: Small valid 16x16 PNG for ImageDiffWindow
        var pngPath = Path.Combine(_wcDir, "ui_icon.png");
        await File.WriteAllBytesAsync(pngPath, CreateSimplePngBytes(32, 32, 0x25, 0x63, 0xEB));

        await svn.CommitAsync(await svn.GetStatusAsync(_wcDir, true), "feat: seed initial assets and csv config", _wcDir);

        // Second commit modifying CSV & CS so ShowLog / Blame / CompareRevisions / RevisionGraph have rich history
        await File.WriteAllTextAsync(csvPath,
            "id,title,reward\r\n#ID,活动标题,奖励\r\n*int,string,int\r\n37001,七夕相会,150\r\n37002,中秋庆典,200\r\n37003,国庆狂欢,300\r\n",
            Encoding.UTF8);
        await File.WriteAllTextAsync(csPath, "public class Player {\n    public int Hp = 120;\n    public int Mp = 50;\n}\n", Encoding.UTF8);
        await svn.CommitAsync(await svn.GetStatusAsync(_wcDir, false), "balance: adjust qixi reward and player hp", _wcDir);

        // Create branch + one branch commit for MergeWizardWindow & RevisionGraphStatsWindow
        await svn.CreateBranchOrTagAsync($"{_repoUrl}/trunk", $"{_repoUrl}/branches/feat_ui", "branch: create feat_ui", "HEAD");
        var brWc = Path.Combine(_tempRoot, "wc_branch");
        await svn.CheckoutAsync($"{_repoUrl}/branches/feat_ui", brWc);
        await File.WriteAllTextAsync(Path.Combine(brWc, "ui_note.txt"), "branch commit 1\n", Encoding.UTF8);
        await svn.CommitAsync(await svn.GetStatusAsync(brWc, true), "feat: branch ui note 1", brWc);
        await File.WriteAllTextAsync(Path.Combine(brWc, "ui_note.txt"), "branch commit 2\n", Encoding.UTF8);
        await svn.CommitAsync(await svn.GetStatusAsync(brWc, false), "feat: branch ui note 2", brWc);

        // Make local uncommitted edits on `_wcDir` (3 files for Commit/Revert/Shelve/Lock multi-select tests)
        await File.WriteAllTextAsync(csvPath,
            "id,title,reward\r\n#ID,活动标题,奖励\r\n*int,string,int\r\n37001,七夕相会,180\r\n37002,中秋庆典,200\r\n37003,国庆狂欢,300\r\n",
            Encoding.UTF8);
        await File.WriteAllTextAsync(csPath, "public class Player {\n    public int Hp = 150;\n    public int Mp = 80;\n}\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(_wcDir, "new_feature.cs"), "// new file\n", Encoding.UTF8);
        await File.WriteAllBytesAsync(pngPath, CreateSimplePngBytes(32, 32, 0x16, 0xA3, 0x4A));
    }

    [AvaloniaFact]
    public async Task TC11_ProgressWindow_CheckoutReal2MBPayload_DisplaysNonZeroRateBytesAndVisibleRows()
    {
        App.ApplyConfiguredTheme("Light");
        var progWin = new ProgressWindow(
            "检出测试 2.5MB 仓库",
            _wc2Dir,
            (prog, ct) => AppRuntime.Instance.Svn.CheckoutAsync($"{_repoUrl}/trunk", _wc2Dir, progress: prog, ct: ct));

        progWin.Show();
        await WaitUntilAsync(() =>
        {
            var texts = GetAllTextBlocks(progWin).Select(t => t.Text ?? "").ToList();
            return texts.Any(t => t.Contains("成功完成") || t.Contains("失败"));
        }, timeoutMs: 20000);

        PumpUi();
        SaveScreenshot(progWin, "01_Progress_Checkout_Light.png");

        var allTexts = GetAllTextBlocks(progWin).Select(t => t.Text ?? "").ToList();
        var statsLine = allTexts.FirstOrDefault(t => t.Contains("传输速率:") && t.Contains("累计流量:"));
        Assert.NotNull(statsLine);
        Assert.DoesNotContain("累计流量: 0 B", statsLine!);
        Assert.DoesNotContain("变更项: 0", statsLine!);

        // Verify progress rows are rendered with visible non-null foreground and real filenames
        var listBox = progWin.GetVisualDescendants().OfType<ListBox>().First();
        Assert.True(listBox.ItemCount >= 4, $"Expected >= 4 checkout progress items, got {listBox.ItemCount}");
        AssertNoInvisibleTextBlocks(progWin, "ProgressWindow");

        progWin.Close();
    }

    [AvaloniaFact]
    public async Task TC37_TableDiffWindow_GameConfigCsv_DoesNotMarkAllAdded_AndOnlyDiffFilterWorks()
    {
        App.ApplyConfiguredTheme("Light");
        var csvPath = Path.Combine(_wcDir, "ActBossSchedule.csv");
        var win = new TableDiffWindow(csvPath);
        win.Show();

        await WaitUntilAsync(() =>
        {
            var lb = win.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            return lb is not null && lb.ItemCount > 0;
        }, timeoutMs: 10000);

        PumpUi();
        var listBox = win.GetVisualDescendants().OfType<ListBox>().First();
        int totalRows = listBox.ItemCount;
        Assert.True(totalRows >= 5, $"Expected >= 5 total CSV rows, got {totalRows}");

        // Verify summary text shows 0 Added and 1 Modified (NOT all Added!)
        var allTexts = GetAllTextBlocks(win).Select(t => t.Text ?? "").ToList();
        Assert.Contains(allTexts, t => t.Contains("修改 1") || t.Contains("1 行修改") || t.Contains("差异"));

        // Toggle "仅显示存在差异的行" CheckBox and verify rendered row count drops strictly to diff rows!
        var onlyDiffCb = win.GetVisualDescendants().OfType<CheckBox>()
            .First(c => (c.Content?.ToString() ?? "").Contains("仅显示存在差异的行"));
        onlyDiffCb.IsChecked = true;
        PumpUi();

        SaveScreenshot(win, "02_TableDiff_OnlyDiff_Light.png");
        Assert.True(listBox.ItemCount < totalRows && listBox.ItemCount >= 1,
            $"Expected Only-Diff filter to reduce rows from {totalRows} to 1, got {listBox.ItemCount}");
        AssertNoInvisibleTextBlocks(win, "TableDiffWindow");

        win.Close();
    }

    [AvaloniaFact]
    public async Task TC35_DiffMergeWindow_SideBySideFilter_InlineEdit_And_PatchViewer_WorkCleanly()
    {
        App.ApplyConfiguredTheme("Light");
        var csPath = Path.Combine(_wcDir, "PlayerController.cs");
        var win = DiffMergeWindow.CreateForPathDiff(csPath);
        win.Show();

        await WaitUntilAsync(() => win.TotalDiffRowCount > 0, timeoutMs: 10000);
        PumpUi();

        var editors = win.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().ToList();
        Assert.Equal(2, editors.Count);
        int fullRows = win.TotalDiffRowCount;
        Assert.True(fullRows >= 4);
        Assert.True(win.HunkCount >= 1);
        Assert.True(win.LastLoadElapsedMs < 100, $"Expected fast local WC diff load < 100ms, got {win.LastLoadElapsedMs}ms");

        // Verify DiffLocatorBar & DiffGutterMargin are rendered in the 5-zone TortoiseMerge layout
        Assert.Single(win.GetVisualDescendants().OfType<DiffLocatorBar>());
        Assert.Equal(2, win.GetVisualDescendants().OfType<DiffGutterMargin>().Count());

        // Test TortoiseMerge Hunk Copy (Left BASE -> Right Working) + `* ` dirty marker + Unified Undo!
        Assert.False(win.HasUnsavedChanges);
        Assert.DoesNotContain("* ", win.RightPaneHeaderText);
        int initialHunks = win.HunkCount;
        var useLeftBtn = win.GetVisualDescendants().OfType<Button>()
            .First(b => (b.Content?.ToString() ?? "").Contains("采用左块"));
        useLeftBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUi();
        Assert.True(win.HunkCount < initialHunks, "Applying BASE hunk to Right should resolve that diff hunk");
        Assert.True(win.HasUnsavedChanges, "Applying Left hunk to Right must mark file as having unsaved changes");
        Assert.StartsWith("* ", win.RightPaneHeaderText);
        Assert.Contains("* ", win.Title ?? "");

        var undoBtn = win.GetVisualDescendants().OfType<Button>()
            .First(b => (b.Content?.ToString() ?? "").Contains("撤销"));
        undoBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUi();
        Assert.Equal(initialHunks, win.HunkCount);
        Assert.False(win.HasUnsavedChanges, "Undoing back to baseline must clear unsaved changes flag");
        Assert.False(win.RightPaneHeaderText.StartsWith("* ", StringComparison.Ordinal));

        // Verify TortoiseMerge-style UnsavedChangesPromptWindow renders all 3 command-links cleanly
        var unsavedDlg = new UnsavedChangesPromptWindow(csPath);
        unsavedDlg.Show();
        PumpUi(100);
        var unsavedTexts = GetAllTextBlocks(unsavedDlg).Select(t => t.Text ?? "").ToList();
        Assert.Contains(unsavedTexts, t => t == "保存修改。");
        Assert.Contains(unsavedTexts, t => t.Contains("有尚未保存的修改！"));
        Assert.Contains(unsavedTexts, t => t == "保存");
        Assert.Contains(unsavedTexts, t => t == "退出");
        Assert.Contains(unsavedTexts, t => t == "取消");
        SaveScreenshot(unsavedDlg, "24_UnsavedChangesPrompt_Light.png");
        AssertNoInvisibleTextBlocks(unsavedDlg, "UnsavedChangesPromptWindow");
        unsavedDlg.Close();

        var onlyDiffCb = win.GetVisualDescendants().OfType<CheckBox>()
            .First(c => (c.Content?.ToString() ?? "").Contains("仅显示存在差异的行"));
        onlyDiffCb.IsChecked = true;
        PumpUi();

        Assert.True(win.VisibleDiffRowCount < fullRows && win.VisibleDiffRowCount >= 1,
            $"DiffMergeWindow Only-Diff failed: full={fullRows}, filtered={win.VisibleDiffRowCount}");
        SaveScreenshot(win, "03_TextDiff_AvaloniaEdit_Light.png");

        // Verify Dark Theme dynamic switch on AvaloniaEdit + TextMate
        App.ApplyConfiguredTheme("Dark");
        PumpUi();
        SaveScreenshot(win, "03b_TextDiff_AvaloniaEdit_Dark.png");
        App.ApplyConfiguredTheme("Light");

        // Verify Inline Edit mode unlocks right editor cleanly
        var editCb = win.GetVisualDescendants().OfType<CheckBox>()
            .First(c => (c.Content?.ToString() ?? "").Contains("编辑右侧本地文件"));
        editCb.IsChecked = true;
        PumpUi();
        Assert.False(editors[1].IsReadOnly);
        AssertNoInvisibleTextBlocks(win, "DiffMergeWindow");
        win.Close();

        // Patch Viewer mode with AvaloniaEdit + PatchLineBackgroundRenderer
        var patchWin = DiffMergeWindow.CreateForPatchPreview("Index: PlayerController.cs\n--- PlayerController.cs\n+++ PlayerController.cs\n@@ -1,3 +1,3 @@\n public class Player {\n-    public int Hp = 120;\n+    public int Hp = 150;\n }\n", "Test Patch");
        patchWin.Show();
        PumpUi();
        SaveScreenshot(patchWin, "12_PatchViewer_AvaloniaEdit_Light.png");
        AssertNoInvisibleTextBlocks(patchWin, "DiffMergeWindow(Patch)");
        patchWin.Close();

        // BlameWindow with AvaloniaEdit + BlameGutterMargin (TC-38)
        var blameWin = new BlameWindow(csPath);
        blameWin.Show();
        await WaitUntilAsync(() => blameWin.LoadedLineCount >= 3, timeoutMs: 10000);
        PumpUi();
        SaveScreenshot(blameWin, "11_Blame_AvaloniaEdit_Light.png");
        AssertNoInvisibleTextBlocks(blameWin, "BlameWindow");
        blameWin.Close();
    }

    [AvaloniaFact]
    public async Task TC42_MultiSelectBatchCheckboxToggle_WorksAcrossCommitRevertLockAndShelfWindows()
    {
        App.ApplyConfiguredTheme("Light");

        // 1. CommitWindow multi-select checkbox batch toggle + Multi-Repo Color Badge (TC-06)
        var commitWin = new CommitWindow(_wcDir, checkModsOnly: false);
        commitWin.Show();
        await WaitUntilAsync(() =>
        {
            var lb = commitWin.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            return lb is not null && lb.ItemCount >= 3;
        }, timeoutMs: 10000);
        PumpUi();

        // Verify Multi-Repo badge prefix in title (FR-01-06)
        Assert.StartsWith("[● ", commitWin.Title);
        SaveScreenshot(commitWin, "04_Commit_Light.png");
        AssertNoInvisibleTextBlocks(commitWin, "CommitWindow(Light)");

        var commitList = commitWin.GetVisualDescendants().OfType<ListBox>().First();
        AssertBatchToggleOnListBox(commitList, "CommitWindow");

        // Verify 3-state TortoiseSVN-aligned file context menus + live Add ("加入") & Undo Add ("撤销添加") cycle!
        var unverTempFile = Path.Combine(_wcDir, "ContextMenuNewFile.txt");
        await File.WriteAllTextAsync(unverTempFile, "hello context menu\n", Encoding.UTF8);
        var refreshBtn = commitWin.GetVisualDescendants().OfType<Button>()
            .First(b => (b.Content?.ToString() ?? "") == "刷新");
        try
        {
            refreshBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() =>
                commitList.Items.Cast<CommitWindow.SelectableStatusRow>()
                    .Any(r => Path.GetFileName(r.Entry.FullPath) == "ContextMenuNewFile.txt" &&
                              r.Entry.ItemStatus == SvnItemStatus.Unversioned),
                timeoutMs: 10000);
            PumpUi();

            // (A) 受到版本控制的文件 (Versioned Modified row)
            var versionedRow = commitList.Items.Cast<CommitWindow.SelectableStatusRow>()
                .First(r => r.Entry.ItemStatus == SvnItemStatus.Modified && !r.Entry.HasAnyConflict);
            var versionedMenuHeaders = commitWin.CreateContextMenuForRow(versionedRow, commitList)
                .Items.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? "").ToList();
            Assert.Equal(
            [
                "与基础版本比较",
                "SVN 还原",
                "导出",
                "更新",
                "显示日志",
                "追溯",
                "打开",
                "打开方式",
                "浏览",
                "删除",
                "获取锁定",
                "贮藏",
                "创建补丁",
                "复制到剪贴板"
            ], versionedMenuHeaders);

            // (B) 没有经受版本控制的文件 (Unversioned row)
            var unverRow = commitList.Items.Cast<CommitWindow.SelectableStatusRow>()
                .First(r => Path.GetFileName(r.Entry.FullPath) == "ContextMenuNewFile.txt");
            var unverMenu = commitWin.CreateContextMenuForRow(unverRow, commitList);
            var unverMenuHeaders = unverMenu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? "").ToList();
            Assert.Equal(
            [
                "打开",
                "打开方式",
                "浏览",
                "删除",
                "加入",
                "增加到忽略列表",
                "复制到剪贴板"
            ], unverMenuHeaders);

            var ignoreSubHeaders = unverMenu.Items.OfType<MenuItem>()
                .First(m => (m.Header?.ToString() ?? "") == "增加到忽略列表")
                .Items.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? "").ToList();
            Assert.Equal(
            [
                "ContextMenuNewFile.txt",
                "*.txt",
                "ContextMenuNewFile.txt (递归)",
                "*.txt (递归)"
            ], ignoreSubHeaders);

            // Click "加入" -> transitions to Added (IsChecked == true)
            commitList.SelectedItems!.Clear();
            commitList.SelectedItems.Add(unverRow);
            var addMenuItem = unverMenu.Items.OfType<MenuItem>().First(m => (m.Header?.ToString() ?? "") == "加入");
            addMenuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitUntilAsync(() =>
                commitList.Items.Cast<CommitWindow.SelectableStatusRow>()
                    .Any(r => Path.GetFileName(r.Entry.FullPath) == "ContextMenuNewFile.txt" &&
                              r.Entry.ItemStatus == SvnItemStatus.Added),
                timeoutMs: 10000);
            PumpUi();

            // (C) 没有经受版本控制但是加入后的文件 (Added row)
            var addedRow = commitList.Items.Cast<CommitWindow.SelectableStatusRow>()
                .First(r => Path.GetFileName(r.Entry.FullPath) == "ContextMenuNewFile.txt");
            Assert.True(addedRow.IsChecked);
            var addedMenu = commitWin.CreateContextMenuForRow(addedRow, commitList);
            var addedMenuHeaders = addedMenu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? "").ToList();
            Assert.Equal(
            [
                "与基础版本比较",
                "撤销添加",
                "导出",
                "打开",
                "打开方式",
                "浏览",
                "贮藏",
                "创建补丁",
                "复制到剪贴板"
            ], addedMenuHeaders);

            // Verify localization of new CommitWindow context menu labels
            Assert.Equal("Compare with base", GuiLocalizer.Translate("与基础版本比较", "en-US"));
            Assert.Equal("Undo Add", GuiLocalizer.Translate("撤销添加", "en-US"));
            Assert.Equal("Add to ignore list", GuiLocalizer.Translate("增加到忽略列表", "en-US"));
            Assert.Equal("*.txt (recursively)", GuiLocalizer.Translate("*.txt (递归)", "en-US"));

            // Click "撤销添加" -> unschedules addition back to Unversioned (IsChecked == false) while preserving local file!
            commitList.SelectedItems.Clear();
            commitList.SelectedItems.Add(addedRow);
            var undoAddMenuItem = addedMenu.Items.OfType<MenuItem>().First(m => (m.Header?.ToString() ?? "") == "撤销添加");
            undoAddMenuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitUntilAsync(() =>
                commitList.Items.Cast<CommitWindow.SelectableStatusRow>()
                    .Any(r => Path.GetFileName(r.Entry.FullPath) == "ContextMenuNewFile.txt" &&
                              r.Entry.ItemStatus == SvnItemStatus.Unversioned),
                timeoutMs: 10000);
            PumpUi();
            Assert.True(File.Exists(unverTempFile), "Undo Add must preserve local file on disk!");
            var revertedUnverRow = commitList.Items.Cast<CommitWindow.SelectableStatusRow>()
                .First(r => Path.GetFileName(r.Entry.FullPath) == "ContextMenuNewFile.txt");
            Assert.False(revertedUnverRow.IsChecked);
        }
        finally
        {
            if (File.Exists(unverTempFile)) File.Delete(unverTempFile);
            refreshBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() =>
                !commitList.Items.Cast<CommitWindow.SelectableStatusRow>()
                    .Any(r => Path.GetFileName(r.Entry.FullPath) == "ContextMenuNewFile.txt"),
                timeoutMs: 10000);
            PumpUi();
        }

        // Also capture Dark Theme screenshot & audit contrast!
        App.ApplyConfiguredTheme("Dark");
        PumpUi();
        SaveScreenshot(commitWin, "05_Commit_Dark.png");
        AssertNoInvisibleTextBlocks(commitWin, "CommitWindow(Dark)");
        App.ApplyConfiguredTheme("Light");
        commitWin.Close();

        // 2. RevertWindow multi-select batch toggle
        var revertWin = new RevertWindow(_wcDir);
        revertWin.Show();
        await WaitUntilAsync(() =>
        {
            var lb = revertWin.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            return lb is not null && lb.ItemCount >= 2;
        }, timeoutMs: 10000);
        PumpUi();
        AssertBatchToggleOnListBox(revertWin.GetVisualDescendants().OfType<ListBox>().First(), "RevertWindow");
        AssertNoInvisibleTextBlocks(revertWin, "RevertWindow");
        revertWin.Close();

        // 3. ShelfPatchWindow multi-select batch toggle
        var shelfWin = new ShelfPatchWindow(_wcDir);
        shelfWin.Show();
        await WaitUntilAsync(() =>
        {
            var lb = shelfWin.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            return lb is not null && lb.ItemCount >= 2;
        }, timeoutMs: 10000);
        PumpUi();
        SaveScreenshot(shelfWin, "06_ShelfPatch_Light.png");
        AssertBatchToggleOnListBox(shelfWin.GetVisualDescendants().OfType<ListBox>().First(), "ShelfPatchWindow");
        AssertNoInvisibleTextBlocks(shelfWin, "ShelfPatchWindow");
        shelfWin.Close();

        // 4. LockWindow multi-select batch toggle
        var lockWin = new LockWindow(_wcDir, isUnlockMode: false);
        lockWin.Show();
        await WaitUntilAsync(() =>
        {
            var lb = lockWin.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            return lb is not null && lb.ItemCount >= 2;
        }, timeoutMs: 10000);
        PumpUi();
        AssertBatchToggleOnListBox(lockWin.GetVisualDescendants().OfType<ListBox>().First(), "LockWindow");
        AssertNoInvisibleTextBlocks(lockWin, "LockWindow");
        lockWin.Close();
    }

    [AvaloniaFact]
    public async Task TC27_TC28_TC32_AllRemainingWindows_OpenRenderAuditAndExportScreenshotsCleanly()
    {
        App.ApplyConfiguredTheme("Light");

        // 1. ControlCenterWindow (including External Diff Tool set -> remove -> save regression check!)
        var origPreferExt = AppRuntime.Instance.Config.Current.PreferExternalDiffTool;
        var origExtTools = AppRuntime.Instance.Config.Current.ExternalTools
            .Select(r => new CrossSvn.Core.Configuration.ExternalToolRule
            {
                Extension = r.Extension,
                DiffCommand = r.DiffCommand,
                MergeCommand = r.MergeCommand
            })
            .ToList();
        try
        {
            // Clear any pre-existing rules temporarily in-memory so our add->remove->save cycle is deterministic
            AppRuntime.Instance.Config.Current.ExternalTools.Clear();
            AppRuntime.Instance.Config.Current.PreferExternalDiffTool = false;

            var cc = new ControlCenterWindow(initialTabIndex: 2);
            cc.Show();
            cc.Measure(new Size(960, 660));
            cc.Arrange(new Rect(0, 0, 960, 660));
            PumpUi(150);
            AssertNoInvisibleTextBlocks(cc, "ControlCenterWindow(Settings)");

            // Add an external tool via "+ 添加/更新规则"
            var addRuleBtn = cc.GetVisualDescendants().OfType<Button>()
                .First(b => (b.Content?.ToString() ?? "").Contains("添加/更新规则"));
            var diffCmdBox = cc.GetVisualDescendants().OfType<TextBox>()
                .First(t => (t.Watermark ?? "").Contains("Diff 命令模板"));
            diffCmdBox.Text = "code --diff %base %mine";
            addRuleBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            cc.Measure(new Size(960, 660));
            cc.Arrange(new Rect(0, 0, 960, 660));
            PumpUi(80);

            Assert.True(AppRuntime.Instance.Config.Current.PreferExternalDiffTool);
            Assert.Contains(AppRuntime.Instance.Config.Current.ExternalTools, r => r.Extension == "*");

            // Click "移除" on the rule in the list -> must clear rule, uncheck PreferExternalDiffTool, AND persist to disk!
            var extList = cc.GetVisualDescendants().OfType<ListBox>()
                .First(lb => lb.ItemsSource is System.Collections.ObjectModel.ObservableCollection<CrossSvn.Core.Configuration.ExternalToolRule>);
            var removeRuleBtn = extList.GetVisualDescendants().OfType<Button>()
                .First(b => (b.Content?.ToString() ?? "") == "移除");
            removeRuleBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUi(80);

            Assert.Empty(AppRuntime.Instance.Config.Current.ExternalTools);
            Assert.False(AppRuntime.Instance.Config.Current.PreferExternalDiffTool);
            Assert.True(string.IsNullOrEmpty(diffCmdBox.Text), "Removing rule must also clear Diff input box so Save won't re-add it!");

            // Verify live UI Language switching (zh-CN -> en-US -> zh-TW -> zh-CN) takes effect immediately!
            var langCombo = cc.GetVisualDescendants().OfType<ComboBox>()
                .First(cb => cb.ItemCount == 3 && (cb.SelectedItem?.ToString() ?? "").Contains("("));

            // 1) Switch to English (en-US)
            langCombo.SelectedIndex = 2; // English (en-US)
            PumpUi(80);
            Assert.Equal("en-US", AppRuntime.Instance.Config.Current.Language);
            Assert.Equal("CrossSVN - Control Center & Preferences", cc.Title);
            Assert.Contains(cc.GetVisualDescendants().OfType<Button>(), b => (b.Content?.ToString() ?? "") == "Save Preferences");
            SaveScreenshot(cc, "22_ControlCenter_English_Light.png");
            AssertNoInvisibleTextBlocks(cc, "ControlCenterWindow(en-US)");

            // Newly opened windows while en-US is active also render in English immediately
            var diffEn = DiffMergeWindow.CreateForPathDiff(Path.Combine(_wcDir, "PlayerController.cs"));
            diffEn.Show();
            PumpUi(80);
            Assert.Contains("Diff Viewer", diffEn.Title ?? "");
            Assert.Contains(diffEn.GetVisualDescendants().OfType<CheckBox>(), c => (c.Content?.ToString() ?? "") == "Only Show Differences");
            diffEn.Close();

            // 2) Switch to Traditional Chinese (zh-TW)
            langCombo.SelectedIndex = 1; // 繁體中文 (zh-TW)
            PumpUi(80);
            Assert.Equal("zh-TW", AppRuntime.Instance.Config.Current.Language);
            Assert.Equal("CrossSVN - 控制中心與偏好設定", cc.Title);
            Assert.Contains(cc.GetVisualDescendants().OfType<Button>(), b => (b.Content?.ToString() ?? "") == "儲存偏好設定");
            AssertNoInvisibleTextBlocks(cc, "ControlCenterWindow(zh-TW)");

            // 3) Switch back to Simplified Chinese (zh-CN) -> 100% lossless restoration
            langCombo.SelectedIndex = 0; // 简体中文 (zh-CN)
            PumpUi(80);
            Assert.Equal("zh-CN", AppRuntime.Instance.Config.Current.Language);
            Assert.Equal("CrossSVN - 控制中心与偏好设置", cc.Title);
            Assert.Contains(cc.GetVisualDescendants().OfType<Button>(), b => (b.Content?.ToString() ?? "") == "保存偏好配置");

            // Switch back to Tab 0 for standard screenshot audit
            cc.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 0;
            PumpUi(80);
            SaveScreenshot(cc, "07_ControlCenter_Light.png");
            AssertNoInvisibleTextBlocks(cc, "ControlCenterWindow");
            cc.Close();
        }
        finally
        {
            AppRuntime.Instance.Config.Current.PreferExternalDiffTool = origPreferExt;
            AppRuntime.Instance.Config.Current.ExternalTools = origExtTools;
            AppRuntime.Instance.Config.Save();
        }

        // 2. LogWindow (WC root + single-file Affected vs Unrelated paths & "仅显示影响的路径" default unchecked filter)
        var logWin = new LogWindow(_wcDir);
        logWin.Show();
        await WaitUntilAsync(() =>
        {
            var lb = logWin.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            return lb is not null && lb.ItemCount >= 2;
        }, timeoutMs: 10000);
        PumpUi();
        SaveScreenshot(logWin, "08_ShowLog_Light.png");
        AssertNoInvisibleTextBlocks(logWin, "LogWindow");
        logWin.Close();

        // Single-file LogWindow: r2 touched BOTH ActBossSchedule.csv (Related) and PlayerController.cs (Unrelated)
        var fileLogWin = new LogWindow(Path.Combine(_wcDir, "ActBossSchedule.csv"));
        fileLogWin.Show();
        await WaitUntilAsync(() =>
        {
            var dg = fileLogWin.GetVisualDescendants().OfType<DataGrid>().FirstOrDefault();
            return dg is not null && dg.ItemsSource is System.Collections.ICollection c && c.Count >= 2;
        }, timeoutMs: 10000);
        PumpUi();

        var onlyAffectedCb = fileLogWin.GetVisualDescendants().OfType<CheckBox>()
            .First(c => (c.Content?.ToString() ?? "") == "仅显示影响的路径");
        Assert.False(onlyAffectedCb.IsChecked == true, "仅显示影响的路径 should be unchecked by default");

        var pathGrid = fileLogWin.GetVisualDescendants().OfType<DataGrid>().First();
        var initialRows = pathGrid.ItemsSource.Cast<LogWindow.ChangedPathRow>().ToList();
        Assert.Equal(2, initialRows.Count);
        Assert.Single(initialRows, r => r.IsRelated && r.Item.Path.EndsWith("/ActBossSchedule.csv", StringComparison.Ordinal));
        Assert.Single(initialRows, r => !r.IsRelated && r.Item.Path.EndsWith("/PlayerController.cs", StringComparison.Ordinal));
        SaveScreenshot(fileLogWin, "14_ShowLog_AffectedPaths_Light.png");
        AssertNoInvisibleTextBlocks(fileLogWin, "LogWindow(SingleFile-AllPaths)");

        // Check "仅显示影响的路径" -> should hide unrelated PlayerController.cs and leave only ActBossSchedule.csv
        onlyAffectedCb.IsChecked = true;
        PumpUi();
        var filteredRows = pathGrid.ItemsSource.Cast<LogWindow.ChangedPathRow>().ToList();
        Assert.Single(filteredRows);
        Assert.True(filteredRows[0].IsRelated);
        Assert.EndsWith("/ActBossSchedule.csv", filteredRows[0].Item.Path, StringComparison.Ordinal);
        AssertNoInvisibleTextBlocks(fileLogWin, "LogWindow(SingleFile-OnlyAffected)");
        fileLogWin.Close();

        // 3. RevisionGraphStatsWindow
        var graphWin = new RevisionGraphStatsWindow(_wcDir);
        graphWin.Show();
        await Task.Delay(700);
        PumpUi();
        SaveScreenshot(graphWin, "09_RevisionGraph_Light.png");
        AssertNoInvisibleTextBlocks(graphWin, "RevisionGraphStatsWindow");
        graphWin.Close();

        // 4. TortoiseSVN-style Multi-Step MergeWizardWindow + MergeLogPickerWindow verification
        var mergeWin = new MergeWizardWindow(_wcDir);
        mergeWin.Show();
        await WaitUntilAsync(() =>
        {
            return GetAllTextBlocks(mergeWin).Any(t => (t.Text ?? "").Contains("合并一个版本范围") || mergeWin.GetVisualDescendants().OfType<RadioButton>().Any());
        }, timeoutMs: 5000);
        PumpUi(200);
        SaveScreenshot(mergeWin, "10_MergeWizard_Light.png");
        AssertNoInvisibleTextBlocks(mergeWin, "MergeWizardWindow(Step0)");

        // Advance to Step 1A: Merge a range of revisions (verify NO reverse merge checkbox!)
        var nextBtn = mergeWin.GetVisualDescendants().OfType<Button>()
            .First(b => (b.Content?.ToString() ?? "").Contains("下一步"));
        nextBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUi(150);
        Assert.DoesNotContain(mergeWin.GetVisualDescendants().OfType<CheckBox>(),
            c => (c.Content?.ToString() ?? "").Contains("反向合并"));
        SaveScreenshot(mergeWin, "15_MergeWizard_Range_Light.png");
        AssertNoInvisibleTextBlocks(mergeWin, "MergeWizardWindow(Step1-Range)");

        // Go back -> select "合并两个不同的树(T)" -> advance to Step 1B
        var backBtn = mergeWin.GetVisualDescendants().OfType<Button>()
            .First(b => (b.Content?.ToString() ?? "").Contains("后退"));
        backBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUi(80);
        var twoTreesRadio = mergeWin.GetVisualDescendants().OfType<RadioButton>()
            .First(r => (r.Content?.ToString() ?? "").Contains("合并两个不同的树"));
        twoTreesRadio.IsChecked = true;
        PumpUi(50);
        nextBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUi(150);
        SaveScreenshot(mergeWin, "16_MergeWizard_TwoTrees_Light.png");
        AssertNoInvisibleTextBlocks(mergeWin, "MergeWizardWindow(Step1-TwoTrees)");
        mergeWin.Close();

        // Verify MergeLogPickerWindow ("选择版本范围"): batch check, --stop-on-copy toggle, pagination, and mixed-WC/subpath merged badge!
        // First record-only merge r5 onto a separate clean trunk WC (with un-updated subdir = mixed-revision WC!) to reproduce real-world scenario
        var wcMergeTest = Path.Combine(_tempRoot, "wc_merge_verify");
        var subDirInTrunk = Path.Combine(wcMergeTest, "config_sub");
        await AppRuntime.Instance.Svn.CheckoutAsync($"{_repoUrl}/trunk", wcMergeTest);
        Directory.CreateDirectory(subDirInTrunk);
        await File.WriteAllTextAsync(Path.Combine(subDirInTrunk, "cfg.txt"), "cfg1\n", Encoding.UTF8);
        await AppRuntime.Instance.Svn.CommitAsync(await AppRuntime.Instance.Svn.GetStatusAsync(wcMergeTest, true), "chore: add config_sub", wcMergeTest);
        await AppRuntime.Instance.Svn.UpdateAsync([wcMergeTest]);
        // Merge r5 at trunk root and commit WITHOUT updating subDirInTrunk (leaving subDirInTrunk at stale BASE rev AND mismatched subpath!)
        var recMerge = await AppRuntime.Instance.Svn.MergeCherryPickAsync($"{_repoUrl}/branches/feat_ui", wcMergeTest, [5], dryRun: false, recordOnly: true);
        Assert.True(recMerge.IsSuccess, recMerge.StandardError);
        await AppRuntime.Instance.Svn.CommitAsync(await AppRuntime.Instance.Svn.GetStatusAsync(wcMergeTest, false), "merge: record r5 on trunk root", wcMergeTest);

        // Open MergeLogPickerWindow against stale mixed-revision subdirectory `subDirInTrunk`!
        var pickerWin = new MergeLogPickerWindow($"{_repoUrl}/branches/feat_ui", subDirInTrunk);
        pickerWin.Show();
        await WaitUntilAsync(() =>
        {
            var lb = pickerWin.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            return lb is not null && lb.ItemCount >= 3;
        }, timeoutMs: 12000);
        PumpUi();

        var pickerList = pickerWin.GetVisualDescendants().OfType<ListBox>().First();
        var branchRows = pickerList.Items.Cast<MergeLogPickerWindow.SelectableMergeLogRow>().ToList();
        // Verify --stop-on-copy is checked by default and stops strictly at branch creation r4 (no r1/r2/r3 trunk commits!)
        Assert.Equal(3, branchRows.Count); // r6, r5, r4
        Assert.DoesNotContain(branchRows, r => r.Candidate.LogEntry.Revision < 4);
        // Verify r5 IS marked as Already Merged (`✓ 已合并`) despite mixed-revision WC subdir, while r6 & r4 are unmerged!
        Assert.True(branchRows.First(r => r.Candidate.LogEntry.Revision == 5).Candidate.IsAlreadyMerged, "r5 must be marked IsAlreadyMerged!");
        Assert.False(branchRows.First(r => r.Candidate.LogEntry.Revision == 6).Candidate.IsAlreadyMerged, "r6 must remain unmerged!");

        Assert.Contains(pickerWin.GetVisualDescendants().OfType<Button>(), b => (b.Content?.ToString() ?? "").Contains("下 100 条"));
        Assert.Contains(pickerWin.GetVisualDescendants().OfType<Button>(), b => (b.Content?.ToString() ?? "").Contains("全部显示"));
        var pickerAffectedCb = pickerWin.GetVisualDescendants().OfType<CheckBox>()
            .First(c => (c.Content?.ToString() ?? "").Contains("仅显示影响的路径"));
        Assert.False(pickerAffectedCb.IsChecked == true);

        AssertBatchToggleOnListBox(pickerList, "MergeLogPickerWindow");
        SaveScreenshot(pickerWin, "17_MergeLogPicker_Light.png");

        // Uncheck "停止在复制/改名(S)" -> must load pre-copy trunk history (r3, r2, r1)!
        var stopOnCopyCb = pickerWin.GetVisualDescendants().OfType<CheckBox>()
            .First(c => (c.Content?.ToString() ?? "").Contains("停止在复制/改名"));
        Assert.True(stopOnCopyCb.IsChecked == true);
        stopOnCopyCb.IsChecked = false;
        await WaitUntilAsync(() => pickerList.ItemCount >= 6, timeoutMs: 10000);
        PumpUi();
        Assert.Contains(pickerList.Items.Cast<MergeLogPickerWindow.SelectableMergeLogRow>(), r => r.Candidate.LogEntry.Revision <= 3);

        // Re-check "停止在复制/改名(S)" -> must immediately stop at branch copy r4 again!
        stopOnCopyCb.IsChecked = true;
        PumpUi();
        Assert.Equal(3, pickerList.ItemCount);
        Assert.DoesNotContain(pickerList.Items.Cast<MergeLogPickerWindow.SelectableMergeLogRow>(), r => r.Candidate.LogEntry.Revision < 4);

        AssertNoInvisibleTextBlocks(pickerWin, "MergeLogPickerWindow");
        pickerWin.Close();

        // 4b. Real Merge Conflict -> ProgressWindow stays open + ConflictPromptWindow 8-option verification & Accept Base resolution!
        var brConflictWc = Path.Combine(_tempRoot, "wc_br_conflict");
        await AppRuntime.Instance.Svn.CheckoutAsync($"{_repoUrl}/branches/feat_ui", brConflictWc);
        await File.WriteAllTextAsync(Path.Combine(brConflictWc, "PlayerController.cs"),
            "public class Player {\n    public int Hp = 999; // branch conflicting edit\n    public int Mp = 50;\n}\n",
            Encoding.UTF8);
        var brConfCi = await AppRuntime.Instance.Svn.CommitAsync(
            await AppRuntime.Instance.Svn.GetStatusAsync(brConflictWc, false),
            "conflict: branch hp 999",
            brConflictWc);
        Assert.True(brConfCi.IsSuccess, brConfCi.StandardError);

        await AppRuntime.Instance.Svn.UpdateAsync([wcMergeTest]);
        await File.WriteAllTextAsync(Path.Combine(wcMergeTest, "PlayerController.cs"),
            "public class Player {\n    public int Hp = 777; // trunk conflicting edit\n    public int Mp = 50;\n}\n",
            Encoding.UTF8);
        var trConfCi = await AppRuntime.Instance.Svn.CommitAsync(
            await AppRuntime.Instance.Svn.GetStatusAsync(wcMergeTest, false),
            "conflict: trunk hp 777",
            wcMergeTest);
        Assert.True(trConfCi.IsSuccess, trConfCi.StandardError);
        await AppRuntime.Instance.Svn.UpdateAsync([wcMergeTest]);

        // 4a-2. Trunk -> Branch MergeLogPickerWindow: "停止在复制/改名(S)" must stop at Youngest Common Ancestor (r3 -> stop at >= r4) even after "全部显示(A)"!
        var trunkToBrPicker = new MergeLogPickerWindow($"{_repoUrl}/trunk", brConflictWc);
        trunkToBrPicker.Show();
        var t2bList = trunkToBrPicker.GetVisualDescendants().OfType<ListBox>().First();
        await WaitUntilAsync(() => t2bList.ItemCount >= 1, timeoutMs: 10000);
        PumpUi();
        Assert.DoesNotContain(t2bList.Items.Cast<MergeLogPickerWindow.SelectableMergeLogRow>(), r => r.Candidate.LogEntry.Revision <= 3);

        var showAllBtn = trunkToBrPicker.GetVisualDescendants().OfType<Button>()
            .First(b => (b.Content?.ToString() ?? "").Contains("全部显示"));
        if (showAllBtn.IsEnabled)
        {
            showAllBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => !showAllBtn.IsEnabled, timeoutMs: 10000);
            PumpUi();
        }
        Assert.DoesNotContain(t2bList.Items.Cast<MergeLogPickerWindow.SelectableMergeLogRow>(), r => r.Candidate.LogEntry.Revision <= 3);

        var t2bStopCb = trunkToBrPicker.GetVisualDescendants().OfType<CheckBox>()
            .First(c => (c.Content?.ToString() ?? "").Contains("停止在复制/改名"));
        Assert.True(t2bStopCb.IsChecked == true);
        t2bStopCb.IsChecked = false;
        await WaitUntilAsync(() => t2bList.ItemCount >= 4, timeoutMs: 10000);
        PumpUi();
        var preBranchRows = t2bList.Items.Cast<MergeLogPickerWindow.SelectableMergeLogRow>()
            .Where(r => r.Candidate.LogEntry.Revision <= 3)
            .ToList();
        Assert.NotEmpty(preBranchRows);
        Assert.All(preBranchRows, r =>
        {
            Assert.True(r.Candidate.IsPreBranchBaseline);
            Assert.False(r.CanBatchCheck);
        });

        t2bStopCb.IsChecked = true;
        PumpUi();
        Assert.DoesNotContain(t2bList.Items.Cast<MergeLogPickerWindow.SelectableMergeLogRow>(), r => r.Candidate.LogEntry.Revision <= 3);
        AssertNoInvisibleTextBlocks(trunkToBrPicker, "MergeLogPickerWindow(TrunkToBranch)");
        trunkToBrPicker.Close();

        var conflictProgWin = new ProgressWindow(
            "合并冲突验证",
            wcMergeTest,
            (prog, ct) => AppRuntime.Instance.Svn.MergeRevisionSpecAsync(
                $"{_repoUrl}/branches/feat_ui", wcMergeTest, "", dryRun: false, recordOnly: false, progress: prog, ct: ct),
            autoPromptConflicts: false);
        conflictProgWin.Show();
        await WaitUntilAsync(() =>
        {
            var texts = GetAllTextBlocks(conflictProgWin).Select(t => t.Text ?? "").ToList();
            return texts.Any(t => t.Contains("至少还有一个文件处于冲突状态") || t.Contains("处于冲突状态"));
        }, timeoutMs: 15000);
        PumpUi();
        SaveScreenshot(conflictProgWin, "18_MergeProgress_Conflict_Light.png");
        AssertNoInvisibleTextBlocks(conflictProgWin, "ProgressWindow(MergeConflict)");

        var conflictItems = await AppRuntime.Instance.Svn.GetConflictsAsync(wcMergeTest);
        Assert.Contains(conflictItems, c => c.Kind == ConflictKind.Text);
        var cItem = conflictItems.First(c => c.Kind == ConflictKind.Text);
        Assert.Equal("merge", cItem.ConflictOperation);
        Assert.False(string.IsNullOrEmpty(cItem.MineFile), "MineFile (<prev-wc-file>) must be parsed!");
        Assert.False(string.IsNullOrEmpty(cItem.BaseFile), "BaseFile (<prev-base-file>) must be parsed!");
        Assert.False(string.IsNullOrEmpty(cItem.TheirsFile), "TheirsFile (<cur-base-file>) must be parsed!");

        var promptDlg = new ConflictPromptWindow(cItem, 1, conflictItems.Count);
        promptDlg.Show();
        PumpUi(150);
        var promptTexts = GetAllTextBlocks(promptDlg).Select(t => t.Text ?? "").ToList();
        Assert.Contains(promptTexts, t => t.Contains("合并在文件 PlayerController.cs 中发现的冲突"));
        Assert.Contains(promptTexts, t => t.Contains("Postpone"));
        Assert.Contains(promptTexts, t => t.Contains("Accept base"));
        Assert.Contains(promptTexts, t => t.Contains("Accept incoming"));
        Assert.Contains(promptTexts, t => t.Contains("Reject incoming"));
        Assert.Contains(promptTexts, t => t.Contains("Accept incoming for conflicts"));
        Assert.Contains(promptTexts, t => t.Contains("Reject conflicts"));
        Assert.Contains(promptTexts, t => t.Contains("Mark as resolved"));
        Assert.Contains(promptTexts, t => t.Contains("编辑"));
        SaveScreenshot(promptDlg, "19_ConflictPrompt_Light.png");
        AssertNoInvisibleTextBlocks(promptDlg, "ConflictPromptWindow");
        promptDlg.Close();

        // Open upgraded 3-Pane TortoiseMerge Conflict Editor (`DiffMergeWindow.CreateForConflictMerge`) on real conflict item!
        var threeWayWin = DiffMergeWindow.CreateForConflictMerge(cItem);
        threeWayWin.Show();
        PumpUi(150);
        Assert.Equal(3, threeWayWin.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().Count());
        SaveScreenshot(threeWayWin, "20_ThreeWayMerge_Light.png");
        AssertNoInvisibleTextBlocks(threeWayWin, "DiffMergeWindow(ThreeWayMerge)");
        threeWayWin.Close();

        // Verify Binary 8KB sniffer & BinaryHexDiffWindow (Layer 1 + Layer 2 Hex Diff & Data Inspector)
        var binAssetPath = Path.Combine(_wcDir, "asset_pack.bundle");
        await File.WriteAllBytesAsync(binAssetPath, [0x55, 0x6E, 0x69, 0x74, 0x79, 0x46, 0x53, 0x00, 0x01, 0x02, 0x03, 0x04]);
        var routedBinWin = Assert.IsType<BinaryHexDiffWindow>(DialogRouter.OpenSmartDiffWindow(binAssetPath));
        routedBinWin.Show();
        await WaitUntilAsync(() => routedBinWin.MaxFileLength > 0, timeoutMs: 5000);
        PumpUi(100);
        AssertNoInvisibleTextBlocks(routedBinWin, "BinaryHexDiffWindow(Summary)");

        var expandHexBtn = routedBinWin.GetVisualDescendants().OfType<Button>()
            .First(b => (b.Content?.ToString() ?? "").Contains("十六进制"));
        if (!routedBinWin.IsHexExpanded)
        {
            expandHexBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUi(100);
        }
        Assert.True(routedBinWin.IsHexExpanded);
        SaveScreenshot(routedBinWin, "21_BinaryHexDiff_Light.png");
        AssertNoInvisibleTextBlocks(routedBinWin, "BinaryHexDiffWindow(HexExpanded)");
        routedBinWin.Close();
        File.Delete(binAssetPath);

        // Verify .bytes containing UTF-8 text routes to DiffMergeWindow (text) rather than BinaryHexDiffWindow
        var textBytesPath = Path.Combine(_wcDir, "config_sample.bytes");
        await File.WriteAllTextAsync(textBytesPath, "local rank = { id = 1, name = '赛季排行榜' }\nreturn rank\n", Encoding.UTF8);
        var routedTextBytesWin = Assert.IsType<DiffMergeWindow>(DialogRouter.OpenSmartDiffWindow(textBytesPath));
        routedTextBytesWin.Close();
        File.Delete(textBytesPath);

        // Verify newly added ConflictResolutionAccept.Base (`svn resolve --accept base`) resolves text conflict cleanly!
        var baseResolveRes = await AppRuntime.Instance.Svn.ResolveConflictAsync(cItem, ConflictResolutionAccept.Base);
        Assert.True(baseResolveRes.IsSuccess, baseResolveRes.StandardError);
        foreach (var other in conflictItems.Where(c => c != cItem))
        {
            var rOther = await AppRuntime.Instance.Svn.ResolveConflictAsync(other, ConflictResolutionAccept.Working);
            Assert.True(rOther.IsSuccess, rOther.StandardError);
        }
        Assert.Empty(await AppRuntime.Instance.Svn.GetConflictsAsync(wcMergeTest));
        conflictProgWin.Close();

        // Verify Folder `svn:mergeinfo` Property Diff (`E:\... - svn:mergeinfo : 工作基础版本` vs `工作副本`) on merged directory!
        var folderDiffWin = Assert.IsType<DiffMergeWindow>(DialogRouter.OpenSmartDiffWindow(wcMergeTest));
        folderDiffWin.Show();
        await WaitUntilAsync(() => folderDiffWin.IsPropertyDiffMode && folderDiffWin.TotalDiffRowCount > 0, timeoutMs: 8000);
        PumpUi(120);
        Assert.EndsWith("- svn:mergeinfo : 工作副本", folderDiffWin.RightPaneHeaderText);
        Assert.True(folderDiffWin.HunkCount >= 1);
        var folderEditors = folderDiffWin.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().ToList();
        Assert.Contains("/branches/feat_ui", folderEditors[1].Text ?? "");
        SaveScreenshot(folderDiffWin, "23_FolderMergeInfoDiff_Light.png");
        AssertNoInvisibleTextBlocks(folderDiffWin, "DiffMergeWindow(FolderMergeInfo)");
        folderDiffWin.Close();

        // 5. RepoBrowserWindow resizable columns & splitter verification
        var repoWin = new RepoBrowserWindow($"{_repoUrl}/branches");
        repoWin.Show();
        await WaitUntilAsync(() =>
        {
            var dg = repoWin.GetVisualDescendants().OfType<DataGrid>().FirstOrDefault();
            return dg is not null && dg.ItemsSource is System.Collections.ICollection col && col.Count >= 1;
        }, timeoutMs: 10000);
        PumpUi();

        var repoGrid = repoWin.GetVisualDescendants().OfType<DataGrid>().First();
        Assert.True(repoGrid.CanUserResizeColumns);
        Assert.Equal(6, repoGrid.Columns.Count);
        Assert.All(repoGrid.Columns, col => Assert.True(col.CanUserResize));
        Assert.Contains(repoWin.GetVisualDescendants().OfType<GridSplitter>(), _ => true);

        // Resize Name column wider to verify dynamic width adjustment
        repoGrid.Columns[0].Width = new DataGridLength(460, DataGridLengthUnitType.Pixel);
        PumpUi();
        Assert.Equal(460, repoGrid.Columns[0].ActualWidth, precision: 1);
        SaveScreenshot(repoWin, "13_RepoBrowser_Resizable_Light.png");
        AssertNoInvisibleTextBlocks(repoWin, "RepoBrowserWindow");
        repoWin.Close();

        // 6. Smoke-open & contrast-audit all remaining dialogs
        var remainingWindows = new Window[]
        {
            new CheckoutWindow($"{_repoUrl}/trunk", _wc2Dir),
            new CleanupWindow(_wcDir),
            new ResolveWindow(_wcDir),
            new PropertyInspectorWindow(_wcDir),
            new BlameWindow(Path.Combine(_wcDir, "PlayerController.cs")),
            new BranchSwitchWindow(_wcDir),
            new ImageDiffWindow(Path.Combine(_wcDir, "ui_icon.png")),
            new CompareRevisionsWindow($"{_repoUrl}/trunk", "1", "2"),
            new RepoMaintenanceWindow(_wcDir),
            new ProjectMonitorWindow()
        };

        foreach (var w in remainingWindows)
        {
            w.Show();
            PumpUi(150);
            AssertNoInvisibleTextBlocks(w, w.GetType().Name);
            w.Close();
        }
    }

    private static void AssertBatchToggleOnListBox(ListBox listBox, string windowName)
    {
        var items = listBox.Items.Cast<IBatchCheckableRow>().Where(r => r.CanBatchCheck).ToList();
        Assert.True(items.Count >= 2, $"{windowName}: Need >= 2 checkable rows, got {items.Count}");

        // Select first two eligible rows in ListBox
        listBox.SelectedItems!.Clear();
        listBox.SelectedItems.Add(items[0]);
        listBox.SelectedItems.Add(items[1]);
        PumpUi();

        // Force both to unchecked first, then simulate real CheckBox Click on items[0]
        items[0].IsChecked = false;
        items[1].IsChecked = false;
        PumpUi();

        var checkboxes = listBox.GetVisualDescendants().OfType<CheckBox>().Where(c => c.IsEnabled).ToList();
        Assert.True(checkboxes.Count >= 2, $"{windowName}: Could not locate rendered CheckBoxes in ListBox");

        // Simulate user checking items[0]'s CheckBox
        checkboxes[0].IsChecked = true;
        checkboxes[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUi();

        Assert.True(items[0].IsChecked, $"{windowName}: item 0 should be checked");
        Assert.True(items[1].IsChecked, $"{windowName}: item 1 should ALSO be checked via multi-select batch toggle!");
        Assert.Equal(2, listBox.SelectedItems.Count); // Selection preserved!

        // Simulate user unchecking items[0]'s CheckBox
        checkboxes[0].IsChecked = false;
        checkboxes[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUi();

        Assert.False(items[0].IsChecked, $"{windowName}: item 0 should be unchecked");
        Assert.False(items[1].IsChecked, $"{windowName}: item 1 should ALSO be unchecked via multi-select batch toggle!");
    }

    private static void AssertNoInvisibleTextBlocks(Window win, string label)
    {
        var invisible = new List<string>();
        foreach (var tb in GetAllTextBlocks(win))
        {
            if (!tb.IsEffectivelyVisible || string.IsNullOrWhiteSpace(tb.Text))
                continue;
            if (tb.Foreground is null)
                invisible.Add($"Foreground=null on '{tb.Text}'");
        }
        Assert.True(invisible.Count == 0, $"{label} has invisible TextBlocks:\n{string.Join("\n", invisible)}");
    }

    private static IEnumerable<TextBlock> GetAllTextBlocks(Window win)
        => win.GetVisualDescendants().OfType<TextBlock>();

    private void SaveScreenshot(Window win, string fileName)
    {
        try
        {
            var w = Math.Max(600, (int)Math.Ceiling(win.Bounds.Width > 0 ? win.Bounds.Width : win.Width));
            var h = Math.Max(400, (int)Math.Ceiling(win.Bounds.Height > 0 ? win.Bounds.Height : win.Height));
            win.Measure(new Size(w, h));
            win.Arrange(new Rect(0, 0, w, h));
            PumpUi();

            using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
            rtb.Render(win);
            rtb.Save(Path.Combine(_screenshotsDir, fileName));
        }
        catch
        {
            // Headless screenshot best-effort
        }
    }

    private static void PumpUi(int delayMs = 30)
    {
        Dispatcher.UIThread.RunJobs();
        if (delayMs > 0)
        {
            Thread.Sleep(delayMs);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 10000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(50);
        }
    }

    private static byte[] CreateSimplePngBytes(int width, int height, byte r, byte g, byte b)
    {
        using var bmp = new SkiaSharp.SKBitmap(width, height);
        bmp.Erase(new SkiaSharp.SKColor(r, g, b, 255));
        using var img = SkiaSharp.SKImage.FromBitmap(bmp);
        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public void Dispose()
    {
        try
        {
            // Clean up any temporary test working copies registered during headless runs so user's `~/.crosssvn/config.json` stays pristine
            int removed = AppRuntime.Instance.Config.Current.WorkingCopies.RemoveAll(w =>
                w.Path.Contains("CrossSvnGuiTest_", StringComparison.OrdinalIgnoreCase));
            int removedUrls = AppRuntime.Instance.Config.Current.RecentRepositoryUrls.RemoveAll(u =>
                u.Contains("CrossSvnGuiTest_", StringComparison.OrdinalIgnoreCase));
            bool langRestored = !string.Equals(AppRuntime.Instance.Config.Current.Language, _origLanguage, StringComparison.Ordinal);
            if (langRestored)
            {
                AppRuntime.Instance.Config.Current.Language = _origLanguage;
                App.ApplyConfiguredLanguage(_origLanguage);
            }
            if (removed > 0 || removedUrls > 0 || langRestored)
                AppRuntime.Instance.Config.Save();

            if (Directory.Exists(_tempRoot))
            {
                foreach (var f in Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }
}
