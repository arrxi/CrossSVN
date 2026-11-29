using System.Text;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Engine;

// Cross-platform TortoiseSVN SubWCRev replacement CLI (`xsubwcrev`, FR-07-05 P2).
// Usage: xsubwcrev <WorkingCopyPath> [SrcVersionFile] [DstVersionFile] [-n] [-m] [-d] [-f] [-q]

Console.OutputEncoding = Encoding.UTF8;

var positional = new List<string>();
bool failIfModified = false;   // -n
bool failIfMixed = false;      // -m
bool failIfDstExists = false;  // -d
bool includeFolders = false;   // -f
bool quiet = false;            // -q

foreach (var arg in args)
{
    if (arg.StartsWith('-') && arg.Length >= 2)
    {
        foreach (var flag in arg[1..].ToLowerInvariant())
        {
            switch (flag)
            {
                case 'n': failIfModified = true; break;
                case 'm': failIfMixed = true; break;
                case 'd': failIfDstExists = true; break;
                case 'f': includeFolders = true; break;
                case 'q': quiet = true; break;
            }
        }
    }
    else
    {
        positional.Add(arg);
    }
}

if (positional.Count == 0)
{
    Console.WriteLine("xsubwcrev - CrossSVN 构建流水线版本宏注入工具 (兼容 TortoiseSVN SubWCRev)");
    Console.WriteLine("用法: xsubwcrev <WorkingCopyPath> [SrcTemplateFile] [DstOutputFile] [-n] [-m] [-d] [-f] [-q]");
    Console.WriteLine("支持宏: $WCREV$, $WCRANGE$, $WCDATE$, $WCDATE=%Y-%m-%d$, $WCNOW$, $WCURL$, $WCMODS?T:F$, $WCMIXED?T:F$, $WCINSVN?T:F$");
    return 1;
}

var wcPath = Path.GetFullPath(positional[0]);
string? srcFile = positional.Count >= 2 ? Path.GetFullPath(positional[1]) : null;
string? dstFile = positional.Count >= 3 ? Path.GetFullPath(positional[2]) : null;

if (failIfDstExists && !string.IsNullOrEmpty(dstFile) && File.Exists(dstFile))
{
    Console.Error.WriteLine($"xsubwcrev 错误: 目标文件已存在 (-d): {dstFile}");
    return 9;
}

var config = new ClientConfigService();
var creds = new CredentialStore(config.ConfigDirectory);
var svn = new SvnClientService(config, new SvnExecutor(config, creds));

var snap = await SubWcRevEngine.ScanWorkingCopyAsync(svn, wcPath, includeFolders);
if (!snap.IsInSvn)
{
    Console.Error.WriteLine($"xsubwcrev 错误: 路径不是有效的 SVN 工作副本: {wcPath}");
    return 6;
}

if (!quiet)
{
    Console.WriteLine($"xsubwcrev: {wcPath}");
    Console.WriteLine($"  最后提交版本 ($WCREV$): {snap.MaxCommitRev}");
    Console.WriteLine($"  工作副本区间 ($WCRANGE$): {snap.RevisionRange}");
    Console.WriteLine($"  本地存在修改 ($WCMODS$): {(snap.HasModifications ? "是" : "否")}");
    Console.WriteLine($"  混合版本号   ($WCMIXED$): {(snap.IsMixedRevisions ? "是" : "否")}");
}

if (failIfModified && snap.HasModifications)
{
    Console.Error.WriteLine("xsubwcrev 错误: 工作副本包含未提交本地修改 (-n)。");
    return 7;
}

if (failIfMixed && snap.IsMixedRevisions)
{
    Console.Error.WriteLine($"xsubwcrev 错误: 工作副本存在混合版本号 {snap.RevisionRange} (-m)。");
    return 8;
}

if (!string.IsNullOrEmpty(srcFile) && !string.IsNullOrEmpty(dstFile))
{
    if (!File.Exists(srcFile))
    {
        Console.Error.WriteLine($"xsubwcrev 错误: 模板文件不存在: {srcFile}");
        return 2;
    }

    var rawBytes = await File.ReadAllBytesAsync(srcFile);
    bool hadBom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
    var template = SvnClientService.ReadTextSmartEncoding(srcFile);
    var rendered = SubWcRevEngine.SubstituteTemplate(template, snap);

    Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
    await File.WriteAllTextAsync(dstFile, rendered, new UTF8Encoding(hadBom));

    if (!quiet)
        Console.WriteLine($"  已生成目标文件: {dstFile}");
}

return 0;
