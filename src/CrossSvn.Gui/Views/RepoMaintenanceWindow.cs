using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Repository Relocation, WC Upgrade / Unversion, Clean Export, In-Place Import & Local FSFS Repo Creator (FR-02-05, FR-02-06 P1).
/// </summary>
public sealed class RepoMaintenanceWindow : Window
{
    private readonly string _initialPath;
    private readonly TextBox _wcPathBox;
    private readonly TextBox _fromUrlBox;
    private readonly TextBox _toUrlBox;
    private readonly CheckBox _relocateIgnoreExtCheck;

    public RepoMaintenanceWindow(string initialPath)
    {
        _initialPath = Directory.Exists(initialPath)
            ? Path.GetFullPath(initialPath)
            : (Path.GetDirectoryName(Path.GetFullPath(initialPath)) ?? Environment.CurrentDirectory);

        Title = $"CrossSVN - 仓库重定位、导入导出与维护工具箱 - {_initialPath}";
        Width = 900;
        Height = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _wcPathBox = new TextBox { Text = _initialPath, Width = 520 };
        _fromUrlBox = new TextBox { Width = 520, Watermark = "旧服务器根 URL (自动探测)..." };
        _toUrlBox = new TextBox { Width = 520, Watermark = "新服务器根 URL (如 https://new-svn.company.com/svn/repo)..." };
        _relocateIgnoreExtCheck = new CheckBox { Content = "忽略 svn:externals 外部引用 (--ignore-externals)", IsChecked = false };

        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "🔄 重定位 / 升级 / 脱离控制 (Relocate & WC)", Content = BuildRelocateTab() },
                new TabItem { Header = "📤 纯净脱壳导出 (SVN Export)", Content = BuildExportTab() },
                new TabItem { Header = "📥 导入与原地导入 (SVN Import)", Content = BuildImportTab() },
                new TabItem { Header = "🏗️ 创建本地 FSFS 仓库 (svnadmin)", Content = BuildCreateRepoTab() }
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(14),
            Children = { tabs }
        };

        Opened += async (_, _) => await ProbeCurrentWcUrlAsync();
    }

    private Control BuildRelocateTab()
    {
        var relocateBtn = UiKit.MakePrimaryButton("🔄 执行仓库重定位 (SVN Relocate)", async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_fromUrlBox.Text) || string.IsNullOrWhiteSpace(_toUrlBox.Text))
            {
                await UiKit.ShowInfoAsync(this, "参数不完整", "请填写原 URL 前缀与新服务器 URL 前缀。");
                return;
            }
            var res = await AppRuntime.Instance.Svn.RelocateAsync(
                _wcPathBox.Text!.Trim(),
                _fromUrlBox.Text.Trim(),
                _toUrlBox.Text.Trim(),
                _relocateIgnoreExtCheck.IsChecked == true);

            await UiKit.ShowInfoAsync(this, res.IsSuccess ? "重定位成功" : "重定位失败",
                res.IsSuccess ? $"工作副本已成功重定位至:\n{_toUrlBox.Text.Trim()}" : res.StandardError);
            if (res.IsSuccess) await ProbeCurrentWcUrlAsync();
        });

        var upgradeBtn = UiKit.MakeButton("⬆️ 升级工作副本元数据格式 (SVN Upgrade)", async (_, _) =>
        {
            var res = await AppRuntime.Instance.Svn.UpgradeWorkingCopyAsync(_wcPathBox.Text!.Trim());
            await UiKit.ShowInfoAsync(this, res.IsSuccess ? "升级完成" : "升级提示",
                res.IsSuccess ? "工作副本数据库已升级至当前 SVN 格式。" : res.StandardError);
        });

        var unversionBtn = UiKit.MakeButton("✂️ 脱离版本控制 (移除 .svn 至废纸篓但保留全部文件)", async (_, _) =>
        {
            int count = AppRuntime.Instance.Svn.UnversionWorkingCopy(_wcPathBox.Text!.Trim(), backupDotSvnToTrash: true);
            await UiKit.ShowInfoAsync(this, "已脱离 SVN 控制", $"已安全移除 {count} 个 `.svn` 元数据目录（已移入废纸篓备份），所有本地工作文件 100% 完整保留！");
        });

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(10),
                Spacing = 14,
                Children =
                {
                    UiKit.MakeCard(new StackPanel
                    {
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock { Text = "1. 仓库迁移重定位 (Relocate — 服务器更换 IP / 域名 / HTTPS 协议)：", FontWeight = FontWeight.Bold },
                            new TextBlock { Text = "目标工作副本目录:" },
                            _wcPathBox,
                            new TextBlock { Text = "原仓库 URL 前缀 (From URL):" },
                            _fromUrlBox,
                            new TextBlock { Text = "新仓库 URL 前缀 (To URL):" },
                            _toUrlBox,
                            _relocateIgnoreExtCheck,
                            new StackPanel { Orientation = Orientation.Horizontal, Children = { relocateBtn } }
                        }
                    }),
                    UiKit.MakeCard(new StackPanel
                    {
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock { Text = "2. 工作副本元数据升级与无损脱壳：", FontWeight = FontWeight.Bold },
                            new WrapPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Children = { upgradeBtn, new Border { Width = 10 }, unversionBtn }
                            }
                        }
                    })
                }
            }
        };
    }

    private Control BuildExportTab()
    {
        var srcBox = new TextBox { Text = _initialPath, Width = 540, Watermark = "本地工作副本目录或远端仓库 URL..." };
        var dstBox = new TextBox { Width = 540, Watermark = "纯净发布包输出目录（不含 .svn）..." };
        var revBox = new TextBox { Text = "HEAD", Width = 120 };
        var includeUnverCheck = new CheckBox { Content = "同时复制本地未受控私有文件 (Unversioned)", IsChecked = false };

        var pickDstBtn = UiKit.MakeButton("选择导出目录...", async (_, _) =>
        {
            var f = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择纯净导出输出目录" });
            if (f.Count > 0) dstBox.Text = f[0].Path.LocalPath;
        });

        var runExportBtn = UiKit.MakePrimaryButton("📤 开始纯净导出 (SVN Export)", (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(srcBox.Text) || string.IsNullOrWhiteSpace(dstBox.Text)) return;
            var progWin = new ProgressWindow(
                "SVN 纯净导出 (剥离 .svn)",
                dstBox.Text.Trim(),
                (prog, ct) => AppRuntime.Instance.Svn.ExportCleanTreeAsync(
                    srcBox.Text.Trim(),
                    dstBox.Text.Trim(),
                    revBox.Text?.Trim() ?? "HEAD",
                    includeUnverCheck.IsChecked == true,
                    prog,
                    ct));
            progWin.Show(this);
        });

        return new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "导出源（本地工作副本路径 或 远端仓库 URL）：", FontWeight = FontWeight.SemiBold },
                srcBox,
                new TextBlock { Text = "导出目标文件夹：", FontWeight = FontWeight.SemiBold },
                new WrapPanel { Orientation = Orientation.Horizontal, Children = { dstBox, new Border { Width = 8 }, pickDstBtn } },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = "指定 Revision:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                        revBox,
                        new Border { Width = 16 },
                        includeUnverCheck
                    }
                },
                new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0), Children = { runExportBtn } }
            }
        };
    }

    private Control BuildImportTab()
    {
        var localDirBox = new TextBox { Text = _initialPath, Width = 540 };
        var remoteUrlBox = new TextBox { Width = 540, Watermark = "目标远端 URL (如 https://svn.company.com/svn/proj/trunk)..." };
        var msgBox = new TextBox { Text = "Initial import via CrossSVN", Width = 540 };
        var inPlaceCheck = new CheckBox
        {
            Content = "原地导入（In-Place Import：上传后直接将当前本地文件夹转为受控工作副本，无需重新检出）",
            IsChecked = true
        };

        var runImportBtn = UiKit.MakePrimaryButton("📥 执行导入", (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(localDirBox.Text) || string.IsNullOrWhiteSpace(remoteUrlBox.Text)) return;
            var local = localDirBox.Text.Trim();
            var remote = remoteUrlBox.Text.Trim();
            var msg = string.IsNullOrWhiteSpace(msgBox.Text) ? "Initial import" : msgBox.Text.Trim();
            bool inPlace = inPlaceCheck.IsChecked == true;

            var progWin = new ProgressWindow(
                inPlace ? "SVN 原地导入并转换工作副本" : "SVN 导入至远端仓库",
                local,
                (prog, ct) => inPlace
                    ? AppRuntime.Instance.Svn.InPlaceImportAsync(local, remote, msg, prog, ct)
                    : AppRuntime.Instance.Svn.ImportToRemoteAsync(local, remote, msg, prog, ct));
            progWin.Show(this);
        });

        return new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "待上传本地目录：", FontWeight = FontWeight.SemiBold },
                localDirBox,
                new TextBlock { Text = "远端目标仓库 URL：", FontWeight = FontWeight.SemiBold },
                remoteUrlBox,
                new TextBlock { Text = "提交日志备注：", FontWeight = FontWeight.SemiBold },
                msgBox,
                inPlaceCheck,
                new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0), Children = { runImportBtn } }
            }
        };
    }

    private Control BuildCreateRepoTab()
    {
        var repoDirBox = new TextBox { Width = 520, Watermark = "选择本地空文件夹用于创建 FSFS 文件型仓库..." };
        var stdLayoutCheck = new CheckBox { Content = "创建后自动初始化标准 trunk / branches / tags 目录结构", IsChecked = true };
        var resultBox = new TextBox { IsReadOnly = true, AcceptsReturn = true, Height = 120, Watermark = "创建成功后此处将显示 file:/// 仓库地址..." };

        var pickDirBtn = UiKit.MakeButton("选择文件夹...", async (_, _) =>
        {
            var f = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择本地新建 FSFS 仓库目录" });
            if (f.Count > 0) repoDirBox.Text = f[0].Path.LocalPath;
        });

        string? lastCreatedUri = null;
        var openRepoBrowserBtn = UiKit.MakeButton("在版本浏览器打开", (_, _) =>
        {
            if (!string.IsNullOrEmpty(lastCreatedUri))
                new RepoBrowserWindow(lastCreatedUri).Show(this);
        });
        openRepoBrowserBtn.IsEnabled = false;

        var createBtn = UiKit.MakePrimaryButton("🏗️ 一键创建本地 FSFS 仓库", async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(repoDirBox.Text)) return;
            var (ok, uri, msg) = await AppRuntime.Instance.Svn.CreateLocalFsfsRepositoryAsync(
                repoDirBox.Text.Trim(),
                stdLayoutCheck.IsChecked == true);
            resultBox.Text = msg;
            if (ok)
            {
                lastCreatedUri = uri;
                openRepoBrowserBtn.IsEnabled = true;
            }
        });

        return new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "本地 FSFS 测试/个人仓库目录（无需架设服务端即可通过 file:/// 检出提交）：", FontWeight = FontWeight.SemiBold },
                new WrapPanel { Orientation = Orientation.Horizontal, Children = { repoDirBox, new Border { Width = 8 }, pickDirBtn } },
                stdLayoutCheck,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { createBtn, openRepoBrowserBtn } },
                resultBox
            }
        };
    }

    private async Task ProbeCurrentWcUrlAsync()
    {
        var info = await AppRuntime.Instance.Svn.GetInfoAsync(_initialPath);
        if (info is not null && !string.IsNullOrEmpty(info.RepositoryRoot))
        {
            _fromUrlBox.Text = info.RepositoryRoot;
            if (string.IsNullOrEmpty(_toUrlBox.Text))
                _toUrlBox.Text = info.RepositoryRoot;
        }
    }
}
