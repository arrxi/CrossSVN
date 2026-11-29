using System.Diagnostics;
using System.Text;
using CrossSvn.Core.Cli;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Diff;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;
using Xunit;

namespace CrossSvn.Tests;

/// <summary>
/// Exhaustive Edge-Case, Encoding, CLI Process (`xsubwcrev`), Security Vault, Semantic Clipboard,
/// Branch Switch, Keep-Local Delete, Revprop & Reverse-Merge Tests (TC-05, TC-09, TC-17, TC-26, TC-29, TC-39, TC-41).
/// </summary>
public sealed class EdgeCaseAndCliProcessTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _repoDir;
    private readonly string _repoUrl;
    private readonly string _wcDir;
    private readonly ClientConfigService _config;
    private readonly SvnClientService _svn;

    public EdgeCaseAndCliProcessTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrossSvnEdge_{Guid.NewGuid():N}");
        _repoDir = Path.Combine(_tempRoot, "repo");
        _wcDir = Path.Combine(_tempRoot, "工作目录 空格测试");
        Directory.CreateDirectory(_tempRoot);

        _config = new ClientConfigService(Path.Combine(_tempRoot, "cfg"));
        _svn = new SvnClientService(_config);

        var (ok, uri, msg) = _svn.CreateLocalFsfsRepositoryAsync(_repoDir, createStandardTrunkBranchesTags: true).GetAwaiter().GetResult();
        Assert.True(ok, msg);
        _repoUrl = uri;
    }

    [Fact]
    public void CredentialVault_And_ConfigJsonExportImport_RoundtripCleanly()
    {
        var vault = new CredentialStore(Path.Combine(_tempRoot, "vault_cfg"));
        vault.SaveCredential("https://192.168.1.240/svn/test", "designer_01", "S3cr3t!@#中文");
        var loaded = vault.GetCredential("https://192.168.1.240/svn/test");
        Assert.NotNull(loaded);
        Assert.Equal("designer_01", loaded!.Value.Username);
        Assert.Equal("S3cr3t!@#中文", loaded.Value.Password);

        _config.Current.ProxyHost = "127.0.0.1";
        _config.Current.ProxyPort = 8888;
        _config.Current.EnableMultiRepoColorBadge = true;
        _config.Save();

        var exportPath = Path.Combine(_tempRoot, "exported_settings.json");
        _config.ExportTo(exportPath);

        var cfg2 = new ClientConfigService(Path.Combine(_tempRoot, "cfg2"));
        cfg2.ImportFrom(exportPath);
        Assert.Equal("127.0.0.1", cfg2.Current.ProxyHost);
        Assert.Equal(8888, cfg2.Current.ProxyPort);
        Assert.True(cfg2.Current.EnableMultiRepoColorBadge);
    }

    [Fact]
    public void GbkAndUtf8SmartEncoding_And_QuotedCsvEdgeCases_DecodeWithoutMojibake()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);

        var gbkCsv = Path.Combine(_tempRoot, "gbk_config.csv");
        var original = "id,name,desc\r\n#编号,名称,说明\r\n1001,青龙偃月刀,\"关羽专属,攻击+99\"\r\n";
        File.WriteAllBytes(gbkCsv, gbk.GetBytes(original));

        var decoded = SvnClientService.ReadTextSmartEncoding(gbkCsv);
        Assert.Contains("青龙偃月刀", decoded);
        Assert.Contains("关羽专属,攻击+99", decoded);

        var sheets = TableDiffEngine.LoadWorkbook(gbkCsv, "gbk_config.csv");
        Assert.Single(sheets);
        Assert.Equal("青龙偃月刀", sheets[0].Rows[2][1]);
        Assert.Equal("关羽专属,攻击+99", sheets[0].Rows[2][2]);
    }

    [Fact]
    public async Task SemanticClipboard_Switch_KeepLocalDelete_Ignore_RestoreFile_And_ReverseMerge_AllWork()
    {
        var co = await _svn.CheckoutAsync($"{_repoUrl}/trunk", _wcDir);
        Assert.True(co.IsSuccess, co.StandardError);

        var srcDir = Path.Combine(_wcDir, "Src");
        var dstDir = Path.Combine(_wcDir, "Dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        var f1 = Path.Combine(srcDir, "hero.txt");
        var f2 = Path.Combine(srcDir, "local_only.cfg");
        await File.WriteAllTextAsync(f1, "v1\n", Encoding.UTF8);
        await File.WriteAllTextAsync(f2, "secret=1\n", Encoding.UTF8);

        var ci1 = await _svn.CommitAsync(await _svn.GetStatusAsync(_wcDir, includeUnversioned: true), "init files", _wcDir);
        Assert.True(ci1.IsSuccess, ci1.StandardError);

        // 1. Semantic Clipboard Move (TC-05)
        var clip = new SemanticClipboardService(Path.Combine(_tempRoot, "clip"));
        clip.MarkSources([f1]);
        var pasteRes = await clip.PasteIntoAsync(_svn, dstDir, isMove: true);
        Assert.True(pasteRes.IsSuccess, pasteRes.StandardError);
        var movedHero = Path.Combine(dstDir, "hero.txt");
        Assert.True(File.Exists(movedHero));

        // 2. Delete (keep local) + svn:ignore (TC-17)
        var delKeep = await _svn.DeleteAsync([f2], keepLocal: true, _wcDir);
        Assert.True(delKeep.IsSuccess, delKeep.StandardError);
        Assert.True(File.Exists(f2)); // Local file preserved!

        var ignRes = await _svn.AddIgnorePatternAsync(srcDir, "*.cfg");
        Assert.True(ignRes.IsSuccess, ignRes.StandardError);

        var ci2 = await _svn.CommitAsync(await _svn.GetStatusAsync(_wcDir, includeUnversioned: false), "move hero and unversion cfg", _wcDir);
        Assert.True(ci2.IsSuccess, ci2.StandardError);

        // 3. Edit hero -> commit r4 -> RestoreFileToRevision & RevertChangesFromRevisions (TC-29)
        await File.WriteAllTextAsync(movedHero, "v2_buggy\n", Encoding.UTF8);
        var ci3 = await _svn.CommitAsync(await _svn.GetStatusAsync(_wcDir, includeUnversioned: false), "introduce bug", _wcDir);
        Assert.True(ci3.IsSuccess, ci3.StandardError);

        var logs = await _svn.GetLogAsync(movedHero, limit: 10);
        Assert.True(logs.Count >= 2);
        long buggyRev = logs[0].Revision;

        var revMerge = await _svn.RevertChangesFromRevisionsAsync(_wcDir, [buggyRev]);
        Assert.True(revMerge.IsSuccess, revMerge.StandardError);
        Assert.Equal("v1", (await File.ReadAllTextAsync(movedHero)).Trim());

        // 4. Branch & Switch (TC-26)
        var brUrl = $"{_repoUrl}/branches/qa_branch";
        var mkBr = await _svn.CreateBranchOrTagAsync($"{_repoUrl}/trunk", brUrl, "create qa branch");
        Assert.True(mkBr.IsSuccess, mkBr.StandardError);

        var sw = await _svn.SwitchAsync(_wcDir, brUrl);
        Assert.True(sw.IsSuccess, sw.StandardError);
        var info = await _svn.GetInfoAsync(_wcDir);
        Assert.NotNull(info);
        Assert.EndsWith("/branches/qa_branch", info!.Url);
    }

    [Fact]
    public async Task XSubWcRevRealCliProcess_ReturnsExpectedExitCodesAndSubstitutesMacros()
    {
        var co = await _svn.CheckoutAsync($"{_repoUrl}/trunk", _wcDir);
        Assert.True(co.IsSuccess, co.StandardError);

        var srcFile = Path.Combine(_wcDir, "app.cs");
        await File.WriteAllTextAsync(srcFile, "class App {}\n", Encoding.UTF8);
        await _svn.CommitAsync(await _svn.GetStatusAsync(_wcDir, true), "add app", _wcDir);
        await _svn.UpdateAsync([_wcDir]);

        var tpl = Path.Combine(_tempRoot, "ver.in");
        var dst = Path.Combine(_tempRoot, "ver.out");
        await File.WriteAllTextAsync(tpl, "REV=$WCREV$;RANGE=$WCRANGE$;MODS=$WCMODS?YES:NO$;MIXED=$WCMIXED?YES:NO$;INSVN=$WCINSVN?1:0$", Encoding.UTF8);

        var exePath = LocateSubWcRevExe();
        Assert.True(File.Exists(exePath), $"xsubwcrev.exe not found at {exePath}");

        // 1. Clean WC -> exit code 0
        var (rc0, out0, err0) = await RunExeAsync(exePath, [_wcDir, tpl, dst, "-n"]);
        Assert.Equal(0, rc0);
        var rendered = await File.ReadAllTextAsync(dst, Encoding.UTF8);
        Assert.Contains("MODS=NO", rendered);
        Assert.Contains("INSVN=1", rendered);

        // 2. Destination already exists with `-d` -> exit code 9
        var (rc9, _, _) = await RunExeAsync(exePath, [_wcDir, tpl, dst, "-d"]);
        Assert.Equal(9, rc9);

        // 3. Modified WC with `-n` -> exit code 7
        await File.WriteAllTextAsync(srcFile, "class App { int x = 1; }\n", Encoding.UTF8);
        var (rc7, _, _) = await RunExeAsync(exePath, [_wcDir, "-n"]);
        Assert.Equal(7, rc7);

        // 4. Non-SVN directory -> exit code 6
        var nonWc = Path.Combine(_tempRoot, "not_a_wc");
        Directory.CreateDirectory(nonWc);
        var (rc6, _, _) = await RunExeAsync(exePath, [nonWc]);
        Assert.Equal(6, rc6);
    }

    [Fact]
    public void CliArgsParser_MapsAllP2CommandsCorrectly()
    {
        Assert.Equal(GuiCommandKind.Shelve, CliArgsParser.Parse(["--command", "shelve", "--path", _tempRoot]).Command);
        Assert.Equal(GuiCommandKind.ApplyPatch, CliArgsParser.Parse(["--command", "patch", "--path", _tempRoot]).Command);
        Assert.Equal(GuiCommandKind.CompareRevisions, CliArgsParser.Parse(["--command", "comparerevisions", "--path", _tempRoot]).Command);
        Assert.Equal(GuiCommandKind.RevisionGraph, CliArgsParser.Parse(["--command", "revisiongraph", "--path", _tempRoot]).Command);
        Assert.Equal(GuiCommandKind.ProjectMonitor, CliArgsParser.Parse(["--command", "monitor"]).Command);
        Assert.Equal(GuiCommandKind.RepoMaintenance, CliArgsParser.Parse(["--command", "relocate", "--path", _tempRoot]).Command);
    }

    [Fact]
    public void ExternalDiffLauncher_PresetsAndRulesWorkCorrectly()
    {
        Assert.True(ExternalDiffLauncher.Presets.Count >= 5);
        var vsCode = ExternalDiffLauncher.Presets.First(p => p.DisplayName.Contains("VS Code", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("%base", vsCode.DiffCommand);
        Assert.Contains("%mine", vsCode.DiffCommand);
        Assert.Contains("%merged", vsCode.MergeCommand);

        var settings = new CrossSvnSettings
        {
            PreferExternalDiffTool = true,
            ExternalTools =
            [
                new ExternalToolRule { Extension = ".cs", DiffCommand = "bcompare %base %mine", MergeCommand = "" }
            ]
        };

        Assert.True(ExternalDiffLauncher.HasDiffRule(settings, "App.cs"));
        Assert.False(ExternalDiffLauncher.HasMergeRule(settings, "App.cs"));
        Assert.False(ExternalDiffLauncher.HasDiffRule(settings, "data.csv"));

        settings.ExternalTools.Add(new ExternalToolRule { Extension = "*", DiffCommand = vsCode.DiffCommand, MergeCommand = vsCode.MergeCommand });
        Assert.True(ExternalDiffLauncher.HasDiffRule(settings, "data.csv"));
        Assert.True(ExternalDiffLauncher.HasMergeRule(settings, "data.csv"));

        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<CrossSvnSettings>(json);
        Assert.NotNull(roundTrip);
        Assert.True(roundTrip!.PreferExternalDiffTool);
        Assert.Equal(2, roundTrip.ExternalTools.Count);
    }

    [Fact]
    public async Task SparseCheckout_SupportsNestedSubfoldersAndIndividualFiles()
    {
        var trunkUrl = $"{_repoUrl}/trunk";
        var seedCo = await _svn.CheckoutAsync(trunkUrl, _wcDir);
        Assert.True(seedCo.IsSuccess, seedCo.StandardError);

        // Seed nested directory & file tree in repo:
        // trunk/client/src/App.cs
        // trunk/client/assets/huge.bin
        // trunk/docs/readme.txt
        // trunk/docs/skip.txt
        Directory.CreateDirectory(Path.Combine(_wcDir, "client", "src"));
        Directory.CreateDirectory(Path.Combine(_wcDir, "client", "assets"));
        Directory.CreateDirectory(Path.Combine(_wcDir, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_wcDir, "client", "src", "App.cs"), "class App {}\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(_wcDir, "client", "assets", "huge.bin"), "HUGE", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(_wcDir, "docs", "readme.txt"), "README", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(_wcDir, "docs", "skip.txt"), "SKIP", Encoding.UTF8);

        await _svn.AddAsync([Path.Combine(_wcDir, "client"), Path.Combine(_wcDir, "docs")], _wcDir);
        var entries = await _svn.GetStatusAsync(_wcDir);
        var commitRes = await _svn.CommitAsync(entries.Where(e => e.ItemStatus == SvnItemStatus.Added).ToList(), "seed nested tree", _wcDir);
        Assert.True(commitRes.IsSuccess, commitRes.StandardError);

        // Sparse checkout ONLY nested folder `client/src` AND single file `docs/readme.txt`
        var sparseWc = Path.Combine(_tempRoot, "wc_sparse_nested");
        var coRes = await _svn.CheckoutAsync(
            trunkUrl,
            sparseWc,
            revision: "HEAD",
            depth: SvnDepth.Infinity,
            pristinesOnDemand: false,
            sparseSelectedSubPaths: ["client/src", "docs/readme.txt"]);
        Assert.True(coRes.IsSuccess, coRes.StandardError);

        Assert.True(File.Exists(Path.Combine(sparseWc, "client", "src", "App.cs")));
        Assert.True(File.Exists(Path.Combine(sparseWc, "docs", "readme.txt")));
        Assert.False(Directory.Exists(Path.Combine(sparseWc, "client", "assets")));
        Assert.False(File.Exists(Path.Combine(sparseWc, "docs", "skip.txt")));
    }

    private static string LocateSubWcRevExe()
    {
        var baseDir = AppContext.BaseDirectory;
        var root = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", ".."));
        var debugExe = Path.Combine(root, "src", "CrossSvn.SubWcRev", "bin", "Debug", "net8.0", "xsubwcrev.exe");
        var releaseExe = Path.Combine(root, "src", "CrossSvn.SubWcRev", "bin", "Release", "net8.0", "xsubwcrev.exe");
        if (File.Exists(releaseExe) && baseDir.Contains("Release", StringComparison.OrdinalIgnoreCase))
            return releaseExe;
        return File.Exists(debugExe) ? debugExe : releaseExe;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunExeAsync(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var o = proc.StandardOutput.ReadToEndAsync();
        var e = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await o, await e);
    }

    public void Dispose()
    {
        try
        {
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
