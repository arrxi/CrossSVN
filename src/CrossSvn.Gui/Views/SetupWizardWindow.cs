using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CrossSvn.Core.Platform;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Cross-platform Avalonia Graphical Setup &amp; Uninstaller Wizard for Linux (.run) and macOS bundles.
/// Aligns with Windows <c>CrossSvn.Setup</c> experience (target directory, desktop/menu shortcuts,
/// file manager context menus, user PATH symlinks, SVN CLI check, live progress, and launch on completion).
/// </summary>
public sealed class SetupWizardWindow : Window
{
    private const string AppName = "CrossSVN";
    private readonly string _sourceOrTargetPath;
    private readonly bool _isUninstallMode;
    private readonly bool _isMac;

    private readonly StackPanel _pageConfig = new() { Spacing = 10 };
    private readonly StackPanel _pageProgress = new() { Spacing = 10, IsVisible = false };
    private readonly StackPanel _pageFinish = new() { Spacing = 12, IsVisible = false };

    private readonly TextBox _dirBox = new();
    private readonly TextBlock _spaceText = new() { FontSize = 11.5 };
    private readonly CheckBox _chkAppMenu = new() { IsChecked = true };
    private readonly CheckBox _chkDesktop = new() { IsChecked = true };
    private readonly CheckBox _chkFileManagerMenu = new() { IsChecked = true };
    private readonly CheckBox _chkUserPath = new() { IsChecked = true };

    private readonly TextBlock _progressTitle = new() { FontWeight = FontWeight.SemiBold, FontSize = 13 };
    private readonly TextBlock _progressDetail = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progressBar = new() { Minimum = 0, Maximum = 100, Height = 18 };
    private readonly TextBox _logBox = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        Height = 175,
        FontFamily = new FontFamily("Consolas, Menlo, Monospace"),
        FontSize = 11.5,
        TextWrapping = TextWrapping.NoWrap
    };

    private readonly TextBlock _finishSummary = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
    private readonly CheckBox _chkLaunchNow = new()
    {
        Content = "立即启动 CrossSVN",
        IsChecked = true,
        FontWeight = FontWeight.SemiBold
    };

    private Button _btnPrimary = null!;
    private Button _btnCancel = null!;

    private int _step; // 0 = config/confirm, 1 = running, 2 = finished
    private bool _isBusy;
    private readonly long _payloadBytes;

    public SetupWizardWindow(string sourceOrTargetPath, bool isUninstallMode)
    {
        _isUninstallMode = isUninstallMode;
        _isMac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        _sourceOrTargetPath = ResolveInitialSourceOrTarget(sourceOrTargetPath, isUninstallMode);
        _payloadBytes = !isUninstallMode ? ComputeDirectorySizeSafe(_sourceOrTargetPath) : 0;

        var version = GetAppVersion();
        Title = isUninstallMode ? $"卸载 {AppName}" : $"{AppName} v{version} 安装向导";
        Width = isUninstallMode ? 540 : 640;
        Height = isUninstallMode ? 315 : 475;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        Content = isUninstallMode ? BuildUninstallLayout(version) : BuildInstallLayout(version);
        if (!isUninstallMode)
            UpdateDiskSpaceInfo();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_isBusy)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private Control BuildHeader(string title, string subtitle)
    {
        Bitmap? logo = null;
        try
        {
            var asmName = typeof(App).Assembly.GetName().Name ?? "CrossSVN";
            var uri = new Uri($"avares://{asmName}/Assets/Icons/app.png");
            if (AssetLoader.Exists(uri))
            {
                using var s = AssetLoader.Open(uri);
                logo = new Bitmap(s);
            }
        }
        catch { }

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*")
        };

        if (logo is not null)
        {
            row.Children.Add(new Image
            {
                Source = logo,
                Width = 42,
                Height = 42,
                Margin = new Thickness(0, 0, 14, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var textCol = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 1,
            Children =
            {
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.Bold },
                new TextBlock
                {
                    Text = subtitle,
                    FontSize = 12,
                    Foreground = UiKit.ThemeBrush("MutedTextBrush", "#64748B")
                }
            }
        };
        row.Children.Add(textCol);

        var border = new Border
        {
            Padding = new Thickness(20, 14),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#E2E8F0"),
            Child = row
        };
        return border;
    }

    private Control BuildInstallLayout(string version)
    {
        _dirBox.Text = GetDefaultInstallDirectory();
        _dirBox.TextChanged += (_, _) => UpdateDiskSpaceInfo();

        var browseBtn = UiKit.MakeButton("浏览...", async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择 CrossSVN 安装目录",
                AllowMultiple = false
            });
            if (picked.Count > 0)
            {
                var chosen = picked[0].Path.LocalPath;
                if (!string.IsNullOrWhiteSpace(chosen))
                {
                    if (_isMac && !chosen.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                        chosen = Path.Combine(chosen, "CrossSVN.app");
                    else if (!_isMac && !chosen.EndsWith("CrossSVN", StringComparison.OrdinalIgnoreCase) &&
                             !chosen.EndsWith("crosssvn", StringComparison.OrdinalIgnoreCase))
                        chosen = Path.Combine(chosen, AppName);
                    _dirBox.Text = chosen;
                }
            }
        });

        browseBtn.Margin = new Thickness(8, 0, 0, 0);
        var dirRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                _dirBox,
                new ControlHost(browseBtn, 1)
            }
        };

        _chkAppMenu.Content = _isMac
            ? "注册 macOS 启动台与 URI 协议 (tsvncmd / xsvncmd)"
            : "创建系统应用程序菜单入口与图标 (~/.local/share/applications)";
        _chkDesktop.Content = _isMac
            ? "在桌面创建 CrossSVN 快捷替身 (~/Desktop/CrossSVN)"
            : "创建桌面快捷方式 (CrossSVN.desktop)";
        _chkFileManagerMenu.Content = _isMac
            ? "集成访达原生动态右键菜单与状态角标扩展 (FinderSync)"
            : "集成文件管理器右键菜单 (GNOME Nautilus / Cinnamon Nemo / KDE Dolphin)";
        _chkUserPath.Content = "将命令行工具链入当前用户 PATH (~/.local/bin: CrossSVN / xsubwcrev)";

        bool hasSvn = DetectSvnCli(out var svnVer);
        var svnHint = hasSvn
            ? $"✓ 环境自检通过：已检测到本地 Subversion 命令行内核 (v{svnVer})，安装后可开箱即用。"
            : (_isMac
                ? "ℹ 提示：未检测到 svn 命令，安装后建议执行 brew install subversion 或在客户端「偏好设置」指定路径。"
                : "ℹ 提示：未检测到 svn 命令，建议执行 sudo apt/dnf/pacman install subversion 或在「偏好设置」指定路径。");
        var envBanner = UiKit.MakeBanner(svnHint, hasSvn ? BannerTone.Success : BannerTone.Warning);

        _spaceText.Foreground = UiKit.ThemeBrush("MutedTextBrush", "#64748B");

        _pageConfig.Children.Add(new TextBlock
        {
            Text = "目标安装位置（默认安装至当前用户目录，免 root / 管理员权限）：",
            FontWeight = FontWeight.SemiBold
        });
        _pageConfig.Children.Add(dirRow);
        _pageConfig.Children.Add(_spaceText);
        _pageConfig.Children.Add(new TextBlock
        {
            Text = "附加安装选项：",
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 6, 0, 0)
        });
        _pageConfig.Children.Add(new StackPanel
        {
            Spacing = 7,
            Margin = new Thickness(4, 0, 0, 4),
            Children = { _chkAppMenu, _chkDesktop, _chkFileManagerMenu, _chkUserPath }
        });
        _pageConfig.Children.Add(envBanner);

        // Page 1: Progress
        _progressTitle.Text = "正在安装 CrossSVN，请稍候...";
        _progressDetail.Text = "准备释放程序文件...";
        _pageProgress.Children.Add(_progressTitle);
        _pageProgress.Children.Add(_progressDetail);
        _pageProgress.Children.Add(_progressBar);
        _pageProgress.Children.Add(_logBox);

        // Page 2: Finish
        _pageFinish.Children.Add(new TextBlock
        {
            Text = "✓ CrossSVN 已成功安装到您的计算机！",
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Foreground = UiKit.ThemeBrush("SuccessTextBrush", "#15803D"),
            Margin = new Thickness(0, 6, 0, 4)
        });
        _pageFinish.Children.Add(_finishSummary);
        _pageFinish.Children.Add(_chkLaunchNow);

        _btnPrimary = UiKit.MakePrimaryButton("立即安装", OnInstallPrimaryClick);
        _btnPrimary.Padding = new Thickness(18, 6);
        _btnCancel = UiKit.MakeButton("取消", (_, _) => Close());
        _btnCancel.Padding = new Thickness(14, 6);

        var footer = new Border
        {
            Padding = new Thickness(20, 12),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#E2E8F0"),
            [DockPanel.DockProperty] = Dock.Bottom,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 10,
                Children = { _btnPrimary, _btnCancel }
            }
        };

        var header = BuildHeader(
            $"欢迎安装 {AppName} v{version}",
            "现代化跨平台 SVN 客户端 · 内置全模态对比与三方冲突合并器");
        header[DockPanel.DockProperty] = Dock.Top;

        var body = new Panel
        {
            Margin = new Thickness(20, 14),
            Children = { _pageConfig, _pageProgress, _pageFinish }
        };

        return new DockPanel
        {
            Children = { header, footer, body }
        };
    }

    private Control BuildUninstallLayout(string version)
    {
        var statusText = new TextBlock
        {
            Text = $"即将从以下位置卸载 {AppName}，并清理桌面快捷方式、右键菜单、状态角标及命令行软链：\n{_sourceOrTargetPath}\n（您的本地 SVN 工作副本代码绝不会被修改或删除）",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        };

        var purgeDataCheck = new CheckBox
        {
            Content = "同时清理个人配置、已存凭据与本地 SQLite 缓存 (~/.crosssvn)",
            IsChecked = false
        };

        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 16, IsVisible = false };

        _btnCancel = UiKit.MakeButton("取消", (_, _) => Close());
        _btnCancel.Padding = new Thickness(14, 6);

        _btnPrimary = UiKit.MakePrimaryButton("确认卸载", async (_, _) =>
        {
            if (_step == 2)
            {
                if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime life)
                    life.Shutdown(0);
                else
                    Close();
                return;
            }

            _isBusy = true;
            _btnPrimary.IsEnabled = false;
            _btnCancel.IsEnabled = false;
            purgeDataCheck.IsEnabled = false;
            bar.IsVisible = true;
            bool purgeUserData = purgeDataCheck.IsChecked == true;

            try
            {
                var summaryMsg = await Task.Run(() => PerformUninstall(_sourceOrTargetPath, purgeUserData, (pct, msg) =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        bar.Value = pct;
                        statusText.Text = msg;
                    });
                }));

                _isBusy = false;
                _step = 2;
                bar.Value = 100;
                purgeDataCheck.IsVisible = false;
                statusText.Text = summaryMsg;
                _btnPrimary.Content = "完成并退出";
                _btnPrimary.IsEnabled = true;
                _btnCancel.IsVisible = false;
            }
            catch (Exception ex)
            {
                _isBusy = false;
                _btnPrimary.IsEnabled = true;
                _btnCancel.IsEnabled = true;
                purgeDataCheck.IsEnabled = true;
                await UiKit.ShowInfoAsync(this, "卸载未完成", ex.Message);
            }
        });
        _btnPrimary.Padding = new Thickness(16, 6);

        var header = BuildHeader($"卸载 {AppName} v{version}", "一键移除应用程序组件、后台守护与系统外壳菜单集成");
        header[DockPanel.DockProperty] = Dock.Top;

        var footer = new Border
        {
            Padding = new Thickness(20, 12),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#E2E8F0"),
            [DockPanel.DockProperty] = Dock.Bottom,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 10,
                Children = { _btnPrimary, _btnCancel }
            }
        };

        var body = new StackPanel
        {
            Margin = new Thickness(20, 14),
            Spacing = 12,
            Children = { statusText, purgeDataCheck, bar }
        };

        return new DockPanel { Children = { header, footer, body } };
    }

    private async void OnInstallPrimaryClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_step == 0)
        {
            var targetDir = (_dirBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                await UiKit.ShowInfoAsync(this, "提示", "请选择有效的目标安装目录。");
                return;
            }

            _step = 1;
            _isBusy = true;
            _pageConfig.IsVisible = false;
            _pageProgress.IsVisible = true;
            _btnPrimary.IsEnabled = false;
            _btnCancel.IsEnabled = false;

            bool optAppMenu = _chkAppMenu.IsChecked == true;
            bool optDesktop = _chkDesktop.IsChecked == true;
            bool optFileMgr = _chkFileManagerMenu.IsChecked == true;
            bool optPath = _chkUserPath.IsChecked == true;

            int lastBucket = -1;
            void ReportProgress(int pct, string msg)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _progressBar.Value = Math.Clamp(pct, 0, 100);
                    _progressDetail.Text = msg;
                    if (pct >= 82 || pct <= 8 || pct / 15 != lastBucket)
                    {
                        lastBucket = pct / 15;
                        _logBox.Text = (_logBox.Text ?? string.Empty) + $"[{pct,3}%] {msg}\n";
                        _logBox.CaretIndex = _logBox.Text.Length;
                    }
                });
            }

            try
            {
                await Task.Run(() => PerformInstall(
                    _sourceOrTargetPath,
                    targetDir,
                    optAppMenu,
                    optDesktop,
                    optFileMgr,
                    optPath,
                    ReportProgress));

                _isBusy = false;
                _step = 2;
                _pageProgress.IsVisible = false;
                _pageFinish.IsVisible = true;

                var fullTarget = Path.GetFullPath(targetDir);
                var uninsCmd = _isMac
                    ? Path.Combine(fullTarget, "Contents", "MacOS", "uninstall-crosssvn")
                    : Path.Combine(fullTarget, "uninstall-crosssvn");

                string linuxBridgeHint = string.Empty;
                if (!_isMac && optFileMgr)
                {
                    var linuxEnv = ShellIntegrationInstaller.InspectLinuxOverlayEnvironment();
                    if (linuxEnv.HasAnyMissingBridge)
                    {
                        linuxBridgeHint = $"• 启用实时状态角标：可在软件「环境自检」页一键授权安装，或终端执行：\n  {linuxEnv.BuildSudoInstallCommand()}\n";
                    }
                }

                _finishSummary.Text =
                    $"安装位置：{fullTarget}\n\n" +
                    (_isMac
                        ? "• 现在可在「应用程序」启动 CrossSVN，或在访达右键「服务 (Services)」中使用 SVN 菜单；\n"
                        : "• 现在可在系统应用菜单启动 CrossSVN，或在文件管理器右键菜单中使用 SVN 功能；\n") +
                    linuxBridgeHint +
                    $"• 如需卸载，可随时运行：{uninsCmd}";

                _btnPrimary.Content = "完成";
                _btnPrimary.IsEnabled = true;
                _btnCancel.IsVisible = false;
            }
            catch (Exception ex)
            {
                _isBusy = false;
                _step = 0;
                _pageProgress.IsVisible = false;
                _pageConfig.IsVisible = true;
                _btnPrimary.IsEnabled = true;
                _btnCancel.IsEnabled = true;
                await UiKit.ShowInfoAsync(this, "安装失败", $"安装过程中发生错误：\n{ex.Message}");
            }
        }
        else if (_step == 2)
        {
            if (_chkLaunchNow.IsChecked == true)
                LaunchInstalledApp(Path.GetFullPath((_dirBox.Text ?? string.Empty).Trim()));
            Close();
        }
    }

    private void PerformInstall(
        string sourceRoot,
        string rawTargetDir,
        bool createAppMenu,
        bool createDesktopShortcut,
        bool registerFileManagerMenu,
        bool addToUserPath,
        Action<int, string> report)
    {
        var targetDir = Path.GetFullPath(rawTargetDir);
        report(4, "正在检查运行中的旧版本进程...");
        StopOtherProcessesInTarget(targetDir);

        string payloadSource = sourceRoot;
        if (_isMac && !payloadSource.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            var candidateBundle = Path.Combine(sourceRoot, "CrossSVN.app");
            if (Directory.Exists(candidateBundle))
                payloadSource = candidateBundle;
        }

        if (!Directory.Exists(payloadSource))
            throw new DirectoryNotFoundException($"未找到安装包源目录: {payloadSource}");

        report(8, $"正在准备安装目录: {targetDir}");
        Directory.CreateDirectory(targetDir);

        var allFiles = Directory.GetFiles(payloadSource, "*", SearchOption.AllDirectories);
        int total = Math.Max(1, allFiles.Length);
        for (int i = 0; i < allFiles.Length; i++)
        {
            var srcFile = allFiles[i];
            var rel = Path.GetRelativePath(payloadSource, srcFile);
            var dstFile = Path.Combine(targetDir, rel);
            var dstParent = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(dstParent))
                Directory.CreateDirectory(dstParent);

            File.Copy(srcFile, dstFile, overwrite: true);

            var fileName = Path.GetFileName(dstFile);
            if (fileName is "CrossSVN" or "xsvn-gui" or "xsvn-daemon" or "xsubwcrev" ||
                fileName.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".command", StringComparison.OrdinalIgnoreCase))
            {
                SetExecutableBitSafe(dstFile);
            }

            int pct = 10 + (int)Math.Round((i + 1) * 68.0 / total);
            report(pct, $"正在安装文件 ({i + 1}/{total}): {rel}");
        }

        var binDir = _isMac ? Path.Combine(targetDir, "Contents", "MacOS") : targetDir;
        TryDeleteLinkOrFile(Path.Combine(binDir, "xsvn-gui"));
        var guiExe = Path.Combine(binDir, "CrossSVN");
        var daemonExe = Path.Combine(binDir, "xsvn-daemon");
        var subWcRevExe = Path.Combine(binDir, "xsubwcrev");
        SetExecutableBitSafe(guiExe);
        SetExecutableBitSafe(daemonExe);
        SetExecutableBitSafe(subWcRevExe);

        report(82, "正在生成卸载工具 (uninstall-crosssvn)...");
        WriteStandaloneUninstallerScript(binDir, targetDir);

        if (_isMac)
        {
            report(86, "正在解除 macOS Gatekeeper 隔离属性并刷新签名...");
            RunToolSilent("/usr/bin/xattr", ["-cr", targetDir]);
            RunToolSilent("/usr/bin/codesign", ["--force", "--deep", "--sign", "-", targetDir]);

            if (createAppMenu)
            {
                RunToolSilent(
                    "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister",
                    ["-f", targetDir]);
            }

            if (createDesktopShortcut)
            {
                var desktopDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
                if (Directory.Exists(desktopDir))
                {
                    var linkPath = Path.Combine(desktopDir, "CrossSVN.app");
                    TryCreateOrReplaceSymlink(linkPath, targetDir);
                }
            }
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var iconPng = Path.Combine(targetDir, "app.png");
            var desktopEntry = BuildLinuxDesktopEntry(guiExe, iconPng, targetDir);

            if (createAppMenu)
            {
                report(86, "正在注册系统应用程序菜单图标...");
                var appsDir = Path.Combine(home, ".local", "share", "applications");
                Directory.CreateDirectory(appsDir);
                var desktopFile = Path.Combine(appsDir, "crosssvn.desktop");
                File.WriteAllText(desktopFile, desktopEntry, new UTF8Encoding(false));
                SetExecutableBitSafe(desktopFile);
                RunToolSilent("update-desktop-database", [appsDir]);
            }

            if (createDesktopShortcut)
            {
                report(90, "正在创建桌面快捷方式...");
                var desktopDir = ResolveLinuxDesktopDir(home);
                if (Directory.Exists(desktopDir))
                {
                    var deskShortcut = Path.Combine(desktopDir, "CrossSVN.desktop");
                    File.WriteAllText(deskShortcut, desktopEntry, new UTF8Encoding(false));
                    SetExecutableBitSafe(deskShortcut);
                    RunToolSilent("gio", ["set", deskShortcut, "metadata::trusted", "true"]);
                }
            }
        }

        if (registerFileManagerMenu)
        {
            report(94, "正在集成文件管理器右键菜单与状态角标扩展...");
            ShellIntegrationInstaller.InstallCurrentUserContextMenu(guiExe);
            ShellIntegrationInstaller.InstallIconOverlays(binDir, allowElevationPrompt: false, restartExplorer: false, startDaemon: false);
        }
        else
        {
            ShellIntegrationInstaller.ConfigureDaemonAutostart(binDir, enable: true);
            ShellIntegrationInstaller.EnsureBackgroundDaemonRunning(binDir);
        }

        if (addToUserPath)
        {
            report(97, "正在配置 ~/.local/bin 命令行工具与 PATH...");
            ConfigureUnixUserPathSymlinks(binDir, install: true);
        }

        report(100, "安装完成！");
    }

    private string PerformUninstall(string rawInstallDir, bool purgeUserData, Action<int, string> report)
    {
        var installDir = Path.GetFullPath(rawInstallDir);
        report(12, "正在停止运行中的后台守护进程...");
        StopOtherProcessesInTarget(installDir);
        StopCurrentUserDaemonsSafe();

        report(32, "正在移除文件管理器右键菜单与状态角标扩展...");
        ShellIntegrationInstaller.UninstallCurrentUserContextMenu();
        var binDir = _isMac ? Path.Combine(installDir, "Contents", "MacOS") : installDir;
        ShellIntegrationInstaller.UninstallIconOverlays(binDir, allowElevationPrompt: false);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        report(50, "正在清理桌面与应用菜单快捷方式...");
        if (_isMac)
        {
            TryDeleteLinkOrFile(Path.Combine(home, "Desktop", "CrossSVN.app"));
        }
        else
        {
            TryDeleteLinkOrFile(Path.Combine(home, ".local", "share", "applications", "crosssvn.desktop"));
            TryDeleteLinkOrFile(Path.Combine(home, "Desktop", "CrossSVN.desktop"));
            TryDeleteLinkOrFile(Path.Combine(home, "桌面", "CrossSVN.desktop"));
            var deskDir = ResolveLinuxDesktopDir(home);
            TryDeleteLinkOrFile(Path.Combine(deskDir, "CrossSVN.desktop"));
        }

        report(65, "正在移除用户命令行软链...");
        ConfigureUnixUserPathSymlinks(binDir, install: false);

        if (IsInsideSourceRepositoryBuildDir(installDir))
        {
            if (purgeUserData)
                PurgeCrossSvnUserDataDir(home);
            ReloadLinuxFileManagersAfterUninstall();
            report(100, "已完成扩展清理！");
            return $"✓ 已清理右键菜单、状态角标、后台自启与快捷方式！\n（检测到当前运行于源码开发构建目录 {installDir}，已自动保护源码构建目录不被删除）";
        }

        if (!IsSafeInstallDirectoryToRemove(installDir))
        {
            throw new InvalidOperationException($"安全保护已拦截目录删除：目标路径 \"{installDir}\" 不是独立的 CrossSVN 安装目录。");
        }

        if (_isMac)
        {
            report(82, "正在移除 macOS 应用程序包与系统命令行软链...");
            UninstallMacOsApplicationBundle(installDir);
        }
        else if (IsLinuxDebPackageInstalledAt(installDir))
        {
            report(82, "正在请求管理员授权卸载系统软件包 (crosssvn)...");
            UninstallLinuxDebSystemPackage();
        }
        else
        {
            report(85, "正在移除应用程序安装目录...");
            UninstallLinuxDirectoryInstall(installDir);
        }

        if (!_isMac)
            ReloadLinuxFileManagersAfterUninstall();

        if (purgeUserData)
        {
            report(95, "正在清理 ~/.crosssvn 个人配置与本地缓存...");
            PurgeCrossSvnUserDataDir(home);
        }
        else
        {
            TryDeleteLinkOrFile(Path.Combine(home, ".crosssvn", "ipc.sock"));
            TryDeleteLinkOrFile(Path.Combine(home, ".crosssvn", "ipc.port"));
        }

        report(100, "卸载已完成！");
        return purgeUserData
            ? "✓ CrossSVN 及个人配置缓存 (~/.crosssvn) 已从您的计算机彻底卸载。"
            : "✓ CrossSVN 已从您的计算机成功卸载（已为您保留本地工作副本与 ~/.crosssvn 配置）。";
    }

    private static void WriteStandaloneUninstallerScript(string binDir, string installDir)
    {
        var uninsPath = Path.Combine(binDir, "uninstall-crosssvn");
        var escapedDir = installDir.Replace("'", "'\\''");
        var script = $$"""
            #!/usr/bin/env bash
            set -e
            INSTALL_DIR='{{escapedDir}}'
            GUI_BIN="$INSTALL_DIR{{(RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "/Contents/MacOS/CrossSVN" : "/CrossSVN")}}"
            DAEMON_BIN="$INSTALL_DIR{{(RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "/Contents/MacOS/xsvn-daemon" : "/xsvn-daemon")}}"

            if [ "${1:-}" != "--silent" ] && [ "${1:-}" != "-q" ] && [ -x "$GUI_BIN" ]; then
                if [ "$(uname -s)" = "Darwin" ] || [ -n "${DISPLAY:-}" ] || [ -n "${WAYLAND_DISPLAY:-}" ]; then
                    exec "$GUI_BIN" --command uninstall-wizard --path "$INSTALL_DIR"
                fi
            fi

            echo "==> 正在卸载 CrossSVN ($INSTALL_DIR)..."
            [ -x "$DAEMON_BIN" ] && "$DAEMON_BIN" --uninstall-menu >/dev/null 2>&1 || true
            [ -x "$DAEMON_BIN" ] && "$DAEMON_BIN" --uninstall-overlays "$INSTALL_DIR" >/dev/null 2>&1 || true
            pkill -f "$DAEMON_BIN" >/dev/null 2>&1 || true
            rm -f "$HOME/.local/bin/CrossSVN" "$HOME/.local/bin/crosssvn" "$HOME/.local/bin/xsvn-gui" "$HOME/.local/bin/xsvn-daemon" "$HOME/.local/bin/xsubwcrev" "$HOME/.local/bin/crosssvn-uninstall"
            rm -f "$HOME/.local/share/applications/crosssvn.desktop" "$HOME/Desktop/CrossSVN.desktop" "$HOME/桌面/CrossSVN.desktop" "$HOME/Desktop/CrossSVN.app"
            rm -f "$HOME/.crosssvn/ipc.sock" "$HOME/.crosssvn/ipc.port" 2>/dev/null || true
            if [ "${1:-}" = "--purge" ] || [ "${2:-}" = "--purge" ]; then
                rm -rf "$HOME/.crosssvn" 2>/dev/null || true
            fi
            ( sleep 1; rm -rf "$INSTALL_DIR" ) >/dev/null 2>&1 &
            echo "✓ CrossSVN 卸载完成！"
            """.Replace("\r\n", "\n");

        File.WriteAllText(uninsPath, script, new UTF8Encoding(false));
        SetExecutableBitSafe(uninsPath);
    }

    private static void ConfigureUnixUserPathSymlinks(string binDir, bool install)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localBin = Path.Combine(home, ".local", "bin");

        if (!install)
        {
            foreach (var name in new[] { "CrossSVN", "crosssvn", "xsvn-gui", "xsvn-daemon", "xsubwcrev", "crosssvn-uninstall" })
                TryDeleteLinkOrFile(Path.Combine(localBin, name));
            return;
        }

        Directory.CreateDirectory(localBin);
        TryDeleteLinkOrFile(Path.Combine(localBin, "xsvn-gui"));
        TryCreateOrReplaceSymlink(Path.Combine(localBin, "CrossSVN"), Path.Combine(binDir, "CrossSVN"));
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            TryCreateOrReplaceSymlink(Path.Combine(localBin, "crosssvn"), Path.Combine(binDir, "CrossSVN"));
        TryCreateOrReplaceSymlink(Path.Combine(localBin, "xsvn-daemon"), Path.Combine(binDir, "xsvn-daemon"));
        TryCreateOrReplaceSymlink(Path.Combine(localBin, "xsubwcrev"), Path.Combine(binDir, "xsubwcrev"));
        TryCreateOrReplaceSymlink(Path.Combine(localBin, "crosssvn-uninstall"), Path.Combine(binDir, "uninstall-crosssvn"));

        const string exportLine = "export PATH=\"$HOME/.local/bin:$PATH\"";
        foreach (var rcName in RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                     ? new[] { ".zprofile", ".zshrc" }
                     : new[] { ".profile", ".bashrc" })
        {
            try
            {
                var rcPath = Path.Combine(home, rcName);
                var existing = File.Exists(rcPath) ? File.ReadAllText(rcPath, Encoding.UTF8) : string.Empty;
                if (!existing.Contains(".local/bin", StringComparison.Ordinal))
                {
                    var append = (existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : string.Empty) +
                                 "# Added by CrossSVN Setup\n" + exportLine + "\n";
                    File.AppendAllText(rcPath, append, new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }

    private static void ScheduleDeferredDirectoryCleanup(string installDir)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        try
        {
            var escaped = installDir.Replace("'", "'\\''");
            var psi = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath()
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"sleep 1; rm -rf '{escaped}' >/dev/null 2>&1");
            Process.Start(psi);
        }
        catch { }
    }

    private void LaunchInstalledApp(string targetDir)
    {
        try
        {
            if (_isMac)
            {
                var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                psi.ArgumentList.Add("-a");
                psi.ArgumentList.Add(targetDir);
                Process.Start(psi);
            }
            else
            {
                var guiExe = Path.Combine(targetDir, "CrossSVN");
                if (File.Exists(guiExe))
                {
                    var psi = new ProcessStartInfo("/bin/sh")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = targetDir
                    };
                    var escaped = guiExe.Replace("'", "'\\''");
                    psi.ArgumentList.Add("-c");
                    psi.ArgumentList.Add($"if command -v setsid >/dev/null 2>&1; then setsid '{escaped}' </dev/null >/dev/null 2>&1 & else nohup '{escaped}' </dev/null >/dev/null 2>&1 & fi");
                    Process.Start(psi);
                }
            }
        }
        catch { }
    }

    private void UpdateDiskSpaceInfo()
    {
        var estBytes = _payloadBytes > 0 ? _payloadBytes : 115L * 1024 * 1024;
        var reqMb = $"{estBytes / (1024.0 * 1024.0):F1} MB";
        string freeText = string.Empty;
        try
        {
            var probe = (_dirBox.Text ?? string.Empty).Trim();
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
                probe = Path.GetDirectoryName(probe) ?? string.Empty;

            if (!string.IsNullOrEmpty(probe))
            {
                var drive = new DriveInfo(probe);
                if (drive.IsReady)
                    freeText = $"   |   当前分区可用空间: {drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0):F1} GB";
            }
        }
        catch { }

        _spaceText.Text = $"预计占用磁盘空间: 约 {reqMb}{freeText}";
    }

    private string GetDefaultInstallDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (_isMac)
        {
            if (IsDirectoryWritable("/Applications"))
                return "/Applications/CrossSVN.app";
            return Path.Combine(home, "Applications", "CrossSVN.app");
        }

        if (string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            return "/opt/CrossSVN";

        return Path.Combine(home, ".local", "share", "CrossSVN");
    }

    private static string ResolveInitialSourceOrTarget(string rawPath, bool isUninstallMode)
    {
        if (!string.IsNullOrWhiteSpace(rawPath) && Directory.Exists(rawPath))
        {
            var candidate = Path.GetFullPath(rawPath);
            if (!isUninstallMode || IsSafeInstallDirectoryToRemove(candidate))
                return candidate;
        }

        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (isUninstallMode && RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // .../CrossSVN.app/Contents/MacOS -> .../CrossSVN.app
            var contents = Path.GetDirectoryName(baseDir);
            var bundle = contents is not null ? Path.GetDirectoryName(contents) : null;
            if (!string.IsNullOrEmpty(bundle) && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                return bundle;
        }
        return baseDir;
    }

    public static bool IsSafeInstallDirectoryToRemove(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        var norm = Path.GetFullPath(rawPath).TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(norm))
            return false;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('/', '\\');
        string[] forbiddenExact =
        [
            "/", "/usr", "/usr/bin", "/usr/local", "/usr/local/bin", "/usr/share",
            "/bin", "/sbin", "/etc", "/var", "/opt", "/tmp", "/home", "/Users",
            "/Applications", "/System", "/Library",
            home,
            $"{home}/Desktop", $"{home}/桌面", $"{home}/Applications", $"{home}/.local", $"{home}/.local/share"
        ];
        foreach (var f in forbiddenExact)
        {
            if (!string.IsNullOrEmpty(f) && string.Equals(norm, f, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var leaf = Path.GetFileName(norm);
        if (leaf.Contains("crosssvn", StringComparison.OrdinalIgnoreCase))
            return true;

        return File.Exists(Path.Combine(norm, "CrossSVN")) ||
               File.Exists(Path.Combine(norm, "Contents", "MacOS", "CrossSVN"));
    }

    private static bool IsInsideSourceRepositoryBuildDir(string dir)
    {
        try
        {
            var probe = dir;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(probe); i++)
            {
                if (File.Exists(Path.Combine(probe, "CrossSvn.sln")) ||
                    File.Exists(Path.Combine(probe, "CrossSvn.Gui.csproj")))
                    return true;
                probe = Path.GetDirectoryName(probe);
            }
        }
        catch { }
        return false;
    }

    private static bool IsLinuxDebPackageInstalledAt(string installDir)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return false;
        var norm = installDir.TrimEnd('/');
        return string.Equals(norm, "/opt/crosssvn", StringComparison.OrdinalIgnoreCase) &&
               File.Exists("/var/lib/dpkg/info/crosssvn.list");
    }

    private static void UninstallLinuxDebSystemPackage()
    {
        const string purgeCmd = "DEBIAN_FRONTEND=noninteractive apt-get purge -y crosssvn || dpkg --purge crosssvn";
        int exitCode = RunUnixElevatedShell(purgeCmd);
        if (exitCode != 0 && File.Exists("/var/lib/dpkg/info/crosssvn.list"))
        {
            throw new InvalidOperationException(
                "未完成管理员密码授权，系统软件包 (crosssvn) 尚未移除。\n" +
                "请重新点击「确认卸载」并在系统弹窗中输入管理员密码，或在终端执行：\nsudo apt purge -y crosssvn");
        }
    }

    private static void UninstallLinuxDirectoryInstall(string installDir)
    {
        var parentDir = Path.GetDirectoryName(installDir) ?? "/";
        if (ShellIntegrationInstaller.IsCurrentProcessElevated() ||
            (IsDirectoryWritable(parentDir) && (!Directory.Exists(installDir) || IsDirectoryWritable(installDir))))
        {
            ScheduleDeferredDirectoryCleanup(installDir);
            return;
        }

        var escaped = installDir.Replace("'", "'\\''");
        int rc = RunUnixElevatedShell($"rm -rf '{escaped}'");
        if (rc != 0 && Directory.Exists(installDir))
        {
            throw new InvalidOperationException(
                $"未完成管理员授权，目录 {installDir} 尚未移除。\n请重试并输入管理员密码，或在终端执行：sudo rm -rf \"{installDir}\"");
        }
    }

    private static void UninstallMacOsApplicationBundle(string appBundleDir)
    {
        string[] usrLocalBins =
        [
            "/usr/local/bin/CrossSVN", "/usr/local/bin/crosssvn", "/usr/local/bin/xsvn-gui",
            "/usr/local/bin/xsvn-daemon", "/usr/local/bin/xsubwcrev", "/usr/local/bin/crosssvn-uninstall"
        ];
        bool hasUsrLocalLinks = usrLocalBins.Any(p => File.Exists(p) || new FileInfo(p).LinkTarget is not null);
        bool hasPkgReceipt = HasMacOsPkgReceipt("io.crosssvn.desktop");
        var parentDir = Path.GetDirectoryName(appBundleDir) ?? "/Applications";
        bool canWriteDirectly = IsDirectoryWritable(parentDir) && (!Directory.Exists(appBundleDir) || IsDirectoryWritable(appBundleDir));

        if (canWriteDirectly && !hasPkgReceipt && (!hasUsrLocalLinks || IsDirectoryWritable("/usr/local/bin")))
        {
            foreach (var link in usrLocalBins)
                TryDeleteLinkOrFile(link);
            ScheduleDeferredDirectoryCleanup(appBundleDir);
            return;
        }

        var escapedBundle = appBundleDir.Replace("'", "'\\''");
        var shellCmd =
            "rm -f /usr/local/bin/CrossSVN /usr/local/bin/crosssvn /usr/local/bin/xsvn-gui /usr/local/bin/xsvn-daemon /usr/local/bin/xsubwcrev /usr/local/bin/crosssvn-uninstall; " +
            "pkgutil --forget io.crosssvn.desktop >/dev/null 2>&1 || true; " +
            $"rm -rf '{escapedBundle}'";
        var appleScriptEscaped = shellCmd.Replace("\\", "\\\\").Replace("\"", "\\\"");

        var psi = new ProcessStartInfo("/usr/bin/osascript")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add($"do shell script \"{appleScriptEscaped}\" with administrator privileges");
        using var proc = Process.Start(psi);
        proc?.WaitForExit(120_000);
        if (proc?.ExitCode != 0 && Directory.Exists(appBundleDir))
        {
            throw new InvalidOperationException(
                $"未完成 macOS 管理员密码授权，应用程序 ({appBundleDir}) 尚未移除。\n您也可以直接将访达「应用程序」中的 CrossSVN 拖入废纸篓完成卸载。");
        }
    }

    private static bool HasMacOsPkgReceipt(string pkgId)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return false;
        try
        {
            var psi = new ProcessStartInfo("/usr/sbin/pkgutil")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("--pkg-info");
            psi.ArgumentList.Add(pkgId);
            using var p = Process.Start(psi);
            p?.WaitForExit(2000);
            return p?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static int RunUnixElevatedShell(string shellCommand)
    {
        try
        {
            ProcessStartInfo psi;
            if (ShellIntegrationInstaller.IsCurrentProcessElevated())
            {
                psi = new ProcessStartInfo("/bin/sh")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(shellCommand);
            }
            else
            {
                psi = new ProcessStartInfo("pkexec")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("/bin/sh");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(shellCommand);
            }
            using var p = Process.Start(psi);
            if (p is null) return -1;
            p.WaitForExit(180_000);
            return p.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static void StopCurrentUserDaemonsSafe()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        try
        {
            foreach (var p in Process.GetProcessesByName("xsvn-daemon"))
            {
                using (p)
                {
                    if (p.Id == Environment.ProcessId) continue;
                    try { p.Kill(); p.WaitForExit(1500); } catch { }
                }
            }
        }
        catch { }
    }

    private static void ReloadLinuxFileManagersAfterUninstall()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        RunToolSilent("nautilus", ["-q"]);
        RunToolSilent("nemo", ["-q"]);
    }

    private static void PurgeCrossSvnUserDataDir(string home)
    {
        try { AppRuntime.Instance.Cache.Dispose(); } catch { }
        try
        {
            var dataDir = Path.Combine(home, ".crosssvn");
            if (Directory.Exists(dataDir))
                Directory.Delete(dataDir, recursive: true);
        }
        catch { }
    }

    private static bool DetectSvnCli(out string version)
    {
        version = string.Empty;
        foreach (var bin in new[] { "svn", "/opt/homebrew/bin/svn", "/usr/local/bin/svn", "/usr/bin/svn" })
        {
            try
            {
                var psi = new ProcessStartInfo(bin)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("--version");
                psi.ArgumentList.Add("--quiet");
                using var p = Process.Start(psi);
                if (p is null) continue;
                var outStr = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(1500);
                if (p.ExitCode == 0 && !string.IsNullOrEmpty(outStr))
                {
                    version = outStr;
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    public static string BuildLinuxDesktopEntry(string guiExePath, string iconPath, string? installDir = null)
    {
        var uninsExec = !string.IsNullOrWhiteSpace(installDir)
            ? $"\"{guiExePath}\" --command uninstall-wizard --path \"{installDir}\""
            : $"\"{guiExePath}\" --command uninstall-wizard";

        return $"""
            [Desktop Entry]
            Version=1.0
            Name=CrossSVN
            Comment=Cross-Platform Graphical SVN Client
            Exec="{guiExePath}" %U
            Icon={iconPath}
            Terminal=false
            Type=Application
            Categories=Development;RevisionControl;
            MimeType=x-scheme-handler/tsvncmd;x-scheme-handler/xsvncmd;
            StartupWMClass=CrossSVN
            Actions=Uninstall;

            [Desktop Action Uninstall]
            Name=Uninstall CrossSVN
            Name[zh_CN]=卸载 CrossSVN
            Name[zh_TW]=解除安裝 CrossSVN
            Exec={uninsExec}
            Icon=user-trash
            """.Replace("\r\n", "\n") + "\n";
    }

    private static string ResolveLinuxDesktopDir(string home)
    {
        var cnDesktop = Path.Combine(home, "桌面");
        var enDesktop = Path.Combine(home, "Desktop");
        if (Directory.Exists(enDesktop)) return enDesktop;
        if (Directory.Exists(cnDesktop)) return cnDesktop;
        return enDesktop;
    }

    private static void StopOtherProcessesInTarget(string targetDir)
    {
        if (!Directory.Exists(targetDir)) return;
        var norm = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        int selfPid = Environment.ProcessId;

        foreach (var name in new[] { "CrossSVN", "xsvn-gui", "xsvn-daemon", "xsubwcrev" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    using (p)
                    {
                        if (p.Id == selfPid) continue;
                        try
                        {
                            var mod = p.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(mod) &&
                                Path.GetFullPath(mod).StartsWith(norm, StringComparison.Ordinal))
                            {
                                p.Kill();
                                p.WaitForExit(2000);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }
    }

    private static void SetExecutableBitSafe(string path)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !File.Exists(path)) return;
        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch { }
    }

    private static void TryCreateOrReplaceSymlink(string linkPath, string targetPath)
    {
        try
        {
            TryDeleteLinkOrFile(linkPath);
            File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch { }
    }

    private static void TryDeleteLinkOrFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null || info.Exists)
            {
                info.Delete();
                return;
            }
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null)
                dirInfo.Delete();
        }
        catch { }
    }

    private static void RunToolSilent(string fileName, IReadOnlyList<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            p?.WaitForExit(4000);
        }
        catch { }
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            var probe = Path.Combine(dir, $".xsvn_probe_{Guid.NewGuid():N}");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static long ComputeDirectorySizeSafe(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            long sum = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch
        {
            return 0;
        }
    }

    private static string GetAppVersion()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "0.1.0";
    }

    private sealed class ControlHost : Decorator
    {
        public ControlHost(Control child, int column)
        {
            Child = child;
            Grid.SetColumn(this, column);
        }
    }
}
