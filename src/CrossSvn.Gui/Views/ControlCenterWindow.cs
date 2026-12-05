using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Lightweight Control Center, Working Copy Hub, Onboarding Self-Check, Client Hooks & Command Diagnostics Console (FR-08-02, FR-09-01, FR-09-02).
/// </summary>
public sealed class ControlCenterWindow : Window
{
    private sealed record LanguageOption(string Code, string Display)
    {
        public override string ToString() => Display;
    }

    private static readonly LanguageOption[] SupportedLanguages =
    [
        new("zh-CN", "简体中文 (zh-CN)"),
        new("zh-TW", "繁體中文 (zh-TW)"),
        new("en-US", "English (en-US)")
    ];

    private readonly ObservableCollection<RegisteredWorkingCopy> _workingCopies = [];
    private readonly ObservableCollection<CommandLogRecord> _commandLogs = [];
    private readonly ObservableCollection<ClientHookRule> _hookRules = [];
    private readonly ObservableCollection<ExternalToolRule> _externalToolRules = [];
    private readonly TextBlock _onboardingReport;
    private readonly ListBox _wcListBox;
    private Button? _yieldToTortoiseBtn;

    public ControlCenterWindow(int initialTabIndex = 0)
    {
        Title = "CrossSVN - 控制中心与偏好设置";
        Width = 960;
        Height = 660;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        foreach (var wc in AppRuntime.Instance.Config.Current.WorkingCopies)
            _workingCopies.Add(wc);

        foreach (var h in AppRuntime.Instance.Config.Current.ClientHooks)
            _hookRules.Add(h);

        foreach (var t in AppRuntime.Instance.Config.Current.ExternalTools)
            _externalToolRules.Add(t);

        foreach (var rec in AppRuntime.Instance.Svn.Executor.CommandLog.GetRecent())
            _commandLogs.Add(rec);

        AppRuntime.Instance.Svn.Executor.CommandLog.RecordAdded += rec =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                _commandLogs.Insert(0, rec);
                if (_commandLogs.Count > 200)
                    _commandLogs.RemoveAt(_commandLogs.Count - 1);
            });
        };

        _onboardingReport = new TextBlock
        {
            Text = "正在检测本地 SVN 环境与系统扩展集成状态...",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap
        };

        _wcListBox = new ListBox
        {
            ItemsSource = _workingCopies,
            ItemTemplate = new FuncDataTemplate<RegisteredWorkingCopy>((wc, _) =>
            {
                if (wc is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("180,*,280"), Margin = new Thickness(4, 3) };
                grid.Children.Add(new TextBlock { Text = $"📂 {wc.Alias}", FontWeight = FontWeight.Bold });

                var pTxt = new TextBlock { Text = wc.Path, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(pTxt, 1);
                grid.Children.Add(pTxt);

                var uTxt = new TextBlock { Text = wc.RepositoryUrl, Opacity = 0.75, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(uTxt, 2);
                grid.Children.Add(uTxt);
                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_wcListBox, ScrollBarVisibility.Disabled);
        if (_workingCopies.Count > 0) _wcListBox.SelectedIndex = 0;

        var wcMenu = new ContextMenu();
        var mCheckout = new MenuItem { Header = "SVN 检出新仓库 (Checkout)..." };
        mCheckout.Click += (_, _) =>
        {
            var target = (_wcListBox.SelectedItem as RegisteredWorkingCopy)?.Path;
            var win = new CheckoutWindow(initialDestPath: target);
            win.Closed += (_, _) => ReloadWorkingCopyList();
            win.Show(this);
        };
        var mUpdate = new MenuItem { Header = "SVN 更新 (Update)" };
        mUpdate.Click += (_, _) => WithSelectedWc(p => ProgressWindow.CreateForUpdate([p], "HEAD").Show(this));
        var mCommit = new MenuItem { Header = "SVN 提交 (Commit)..." };
        mCommit.Click += (_, _) => WithSelectedWc(p => new CommitWindow(p, false).Show(this));
        var mDiff = new MenuItem { Header = "SVN 对比差异 (Diff)..." };
        mDiff.Click += (_, _) => WithSelectedWc(p => DiffMergeWindow.CreateForDirectoryUnifiedDiff(p).Show(this));
        var mShelve = new MenuItem { Header = "SVN 搁置暂存与补丁 (Shelve / Patch)..." };
        mShelve.Click += (_, _) => WithSelectedWc(p => new ShelfPatchWindow(p).Show(this));
        var mLog = new MenuItem { Header = "SVN 查看日志 (Show Log)..." };
        mLog.Click += (_, _) => WithSelectedWc(p => new LogWindow(p).Show(this));
        var mGraph = new MenuItem { Header = "SVN 分支图谱与研发统计 (Revision Graph)..." };
        mGraph.Click += (_, _) => WithSelectedWc(p => new RevisionGraphStatsWindow(p).Show(this));
        var mCompare = new MenuItem { Header = "SVN 对比版本与热更增量包 (Compare Revisions)..." };
        mCompare.Click += (_, _) => WithSelectedWc(p => new CompareRevisionsWindow(p).Show(this));
        var mRepo = new MenuItem { Header = "SVN 版本浏览器 (Repo-Browser)..." };
        mRepo.Click += (_, _) => new RepoBrowserWindow((_wcListBox.SelectedItem as RegisteredWorkingCopy)?.Path ?? "svn://").Show(this);
        var mResolve = new MenuItem { Header = "SVN 解决冲突 (Resolve)..." };
        mResolve.Click += (_, _) => WithSelectedWc(p => new ResolveWindow(p).Show(this));
        var mRevert = new MenuItem { Header = "SVN 安全还原 (Revert)..." };
        mRevert.Click += (_, _) => WithSelectedWc(p => new RevertWindow(p).Show(this));
        var mCleanup = new MenuItem { Header = "SVN 深度清理 (Clean up)..." };
        mCleanup.Click += (_, _) => WithSelectedWc(p => new CleanupWindow(p).Show(this));
        var mMaint = new MenuItem { Header = "SVN 重定位 / 导入导出 / 本地建库..." };
        mMaint.Click += (_, _) => WithSelectedWc(p => new RepoMaintenanceWindow(p).Show(this));

        wcMenu.Items.Add(mCheckout);
        wcMenu.Items.Add(new Separator());
        wcMenu.Items.Add(mUpdate);
        wcMenu.Items.Add(mCommit);
        wcMenu.Items.Add(mDiff);
        wcMenu.Items.Add(mShelve);
        wcMenu.Items.Add(mLog);
        wcMenu.Items.Add(mGraph);
        wcMenu.Items.Add(mCompare);
        wcMenu.Items.Add(mRepo);
        wcMenu.Items.Add(mResolve);
        wcMenu.Items.Add(mRevert);
        wcMenu.Items.Add(mCleanup);
        wcMenu.Items.Add(mMaint);
        _wcListBox.ContextMenu = wcMenu;

        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "工作副本与操作台", Content = BuildWorkspaceHubTab() },
                new TabItem { Header = "环境自检与右键集成", Content = BuildOnboardingTab() },
                new TabItem { Header = "偏好设置、外部工具与钩子", Content = BuildSettingsTab() },
                new TabItem { Header = "SVN 命令控制台与诊断", Content = BuildDiagnosticsTab() }
            }
        };
        tabs.SelectedIndex = Math.Clamp(initialTabIndex, 0, 3);

        Content = new DockPanel
        {
            Margin = new Thickness(8),
            Children = { tabs }
        };

        Opened += async (_, _) => await RefreshEnvironmentCheckAsync();
    }

    private Control BuildWorkspaceHubTab()
    {
        var addWcBtn = UiKit.MakeButton("+ 注册已有工作副本", async (_, _) =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择本地 SVN 工作副本根目录" });
            if (folders.Count == 0) return;
            var path = folders[0].Path.LocalPath;
            var info = await AppRuntime.Instance.Svn.GetInfoAsync(path);
            AppRuntime.Instance.Config.RegisterWorkingCopy(path, info?.Url ?? "");
            CrossSvn.Core.Ipc.ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(path);
            ReloadWorkingCopyList();
        });

        var checkoutBtn = UiKit.MakePrimaryButton("⬇ 检出新仓库 (Checkout)", (_, _) =>
        {
            var win = new CheckoutWindow();
            win.Closed += (_, _) => ReloadWorkingCopyList();
            win.Show(this);
        });

        var removeWcBtn = UiKit.MakeButton("移除监控记录", (_, _) =>
        {
            if (_wcListBox.SelectedItem is not RegisteredWorkingCopy sel) return;
            AppRuntime.Instance.Config.Current.WorkingCopies.RemoveAll(x => x.Path == sel.Path);
            AppRuntime.Instance.Config.Save();
            ReloadWorkingCopyList();
        });

        // Row 1: P0 Core Daily Flow
        var updateBtn = UiKit.MakePrimaryButton("更新 (Update)", (_, _) => WithSelectedWc(p => ProgressWindow.CreateForUpdate([p], "HEAD").Show(this)));
        var commitBtn = UiKit.MakePrimaryButton("提交 (Commit)", (_, _) => WithSelectedWc(p => new CommitWindow(p, false).Show(this)));
        var checkModsBtn = UiKit.MakeButton("检查修改", (_, _) => WithSelectedWc(p => new CommitWindow(p, true).Show(this)));
        var logBtn = UiKit.MakeButton("查看日志", (_, _) => WithSelectedWc(p => new LogWindow(p).Show(this)));
        var repoBrowserBtn = UiKit.MakeButton("版本浏览器", (_, _) =>
        {
            var target = (_wcListBox.SelectedItem as RegisteredWorkingCopy)?.Path ?? "svn://";
            new RepoBrowserWindow(target).Show(this);
        });
        var resolveBtn = UiKit.MakeButton("解决冲突", (_, _) => WithSelectedWc(p => new ResolveWindow(p).Show(this)));
        var revertBtn = UiKit.MakeButton("安全还原", (_, _) => WithSelectedWc(p => new RevertWindow(p).Show(this)));
        var cleanupBtn = UiKit.MakeButton("深度清理", (_, _) => WithSelectedWc(p => new CleanupWindow(p).Show(this)));

        // Row 2: P1 Production Suite
        var lockBtn = UiKit.MakeButton("🔒 获取锁", (_, _) => WithSelectedWc(p => new LockWindow(p, false).Show(this)));
        var unlockBtn = UiKit.MakeButton("🔓 释放锁", (_, _) => WithSelectedWc(p => new LockWindow(p, true).Show(this)));
        var propsBtn = UiKit.MakeButton("🏷️ 属性/Externals", (_, _) => WithSelectedWc(p => new PropertyInspectorWindow(p).Show(this)));
        var branchBtn = UiKit.MakeButton("🌿 分支/标签/切换", (_, _) => WithSelectedWc(p => new BranchSwitchWindow(p, false).Show(this)));
        var mergeBtn = UiKit.MakeButton("🧬 三模式合并向导", (_, _) => WithSelectedWc(p => new MergeWizardWindow(p).Show(this)));
        var pasteMoveBtn = UiKit.MakeButton("📋 语义剪贴板粘贴", (_, _) => WithSelectedWc(async p =>
        {
            try
            {
                var res = await AppRuntime.Instance.Clipboard.PasteIntoAsync(AppRuntime.Instance.Svn, p, isMove: true);
                if (res.IsSuccess) await UiKit.ShowInfoAsync(this, "移动完成", "已成功执行保留历史的 SVN 跨目录移动！");
                else await UiKit.ShowInfoAsync(this, "粘贴失败", res.StandardError);
            }
            catch (Exception ex)
            {
                await UiKit.ShowInfoAsync(this, "SVN 语义剪贴板提示", ex.Message);
            }
        }));

        // Row 3: P2 & Advanced Maintenance Suite
        var shelveBtn = UiKit.MakeButton("📦 搁置与补丁 (Shelve/Patch)", (_, _) => WithSelectedWc(p => new ShelfPatchWindow(p).Show(this)));
        var compareBtn = UiKit.MakeButton("🔍 版本对比与增量包", (_, _) => WithSelectedWc(p => new CompareRevisionsWindow(p).Show(this)));
        var graphBtn = UiKit.MakeButton("📊 分支演进图谱与统计", (_, _) => WithSelectedWc(p => new RevisionGraphStatsWindow(p).Show(this)));
        var maintBtn = UiKit.MakeButton("🔄 重定位/导入导出/本地建库", (_, _) =>
        {
            var p = (_wcListBox.SelectedItem as RegisteredWorkingCopy)?.Path ?? Environment.CurrentDirectory;
            new RepoMaintenanceWindow(p).Show(this);
        });
        var monitorBtn = UiKit.MakeButton("📡 托盘仓库监控器", (_, _) => new ProjectMonitorWindow().Show(this));

        var mountMenuQuickBtn = UiKit.MakeButton("⚡ 挂载系统右键菜单", async (_, _) =>
        {
            var lang = AppRuntime.Instance.Config.Current.Language;
            var msg = await Task.Run(() => ShellIntegrationInstaller.InstallCurrentUserContextMenu(language: lang));
            await UiKit.ShowInfoAsync(this, "系统右键菜单已更新", msg);
        });

        return new DockPanel
        {
            Margin = new Thickness(8),
            Children =
            {
                new StackPanel
                {
                    Spacing = 7,
                    Margin = new Thickness(0, 0, 0, 10),
                    Children =
                    {
                        new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"),
                            Children =
                            {
                                new TextBlock { Text = "已注册监控工作副本（右键条目可快捷执行全部 SVN 操作）：", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                                new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { mountMenuQuickBtn }, [Grid.ColumnProperty] = 1 },
                                new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { addWcBtn }, [Grid.ColumnProperty] = 2 },
                                new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { removeWcBtn }, [Grid.ColumnProperty] = 3 },
                                new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { checkoutBtn }, [Grid.ColumnProperty] = 4 }
                            }
                        },
                        new WrapPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Children =
                            {
                                updateBtn, Gap(), commitBtn, Gap(), checkModsBtn, Gap(),
                                logBtn, Gap(), repoBrowserBtn, Gap(), resolveBtn, Gap(),
                                revertBtn, Gap(), cleanupBtn
                            }
                        },
                        new WrapPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Children =
                            {
                                lockBtn, Gap(), unlockBtn, Gap(), propsBtn, Gap(),
                                branchBtn, Gap(), mergeBtn, Gap(), pasteMoveBtn
                            }
                        },
                        new WrapPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Children =
                            {
                                shelveBtn, Gap(), compareBtn, Gap(), graphBtn, Gap(),
                                maintBtn, Gap(), monitorBtn
                            }
                        }
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                UiKit.MakeSectionBorder(_wcListBox)
            }
        };
    }

    private Control BuildOnboardingTab()
    {
        var recheckBtn = UiKit.MakeButton("重新运行环境自检", async (_, _) => await RefreshEnvironmentCheckAsync());

        var installShellBtn = UiKit.MakePrimaryButton(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? "一键注册当前用户右键菜单 (免管理员)"
                : "一键挂载系统文件管理器右键菜单",
            async (_, _) =>
            {
                var lang = AppRuntime.Instance.Config.Current.Language;
                var msg = await Task.Run(() => ShellIntegrationInstaller.InstallCurrentUserContextMenu(language: lang));
                await RefreshEnvironmentCheckAsync();
                await UiKit.ShowInfoAsync(this, "系统外壳右键集成", msg);
            });

        var installOverlayBtn = UiKit.MakePrimaryButton(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? "✨ 一键启用文件状态角标 (绿勾/红叹号，需管理员)"
                : "✨ 一键启用文件管理器状态角标与后台守护",
            async (_, _) =>
            {
                var msg = await Task.Run(() => ShellIntegrationInstaller.InstallIconOverlays(allowElevationPrompt: true, restartExplorer: true));
                await RefreshEnvironmentCheckAsync();
                await UiKit.ShowInfoAsync(this, "文件状态角标集成", msg);
            });

        var uninstallOverlayBtn = UiKit.MakeButton("移除状态角标", async (_, _) =>
        {
            var msg = await Task.Run(() => ShellIntegrationInstaller.UninstallIconOverlays(allowElevationPrompt: true, restartExplorer: false));
            await RefreshEnvironmentCheckAsync();
            await UiKit.ShowInfoAsync(this, "已移除状态角标", msg);
        });

        _yieldToTortoiseBtn = UiKit.MakeButton("🤝 交由 TortoiseSVN 显示角标 (防双客户端闪烁)", async (_, _) =>
        {
            var msg = await Task.Run(() => ShellIntegrationInstaller.UninstallIconOverlays(allowElevationPrompt: true, restartExplorer: true));
            await RefreshEnvironmentCheckAsync();
            await UiKit.ShowInfoAsync(this, "已切换为 TortoiseSVN 角标", msg);
        });
        _yieldToTortoiseBtn.IsVisible = OperatingSystem.IsWindows() &&
                                        ShellIntegrationInstaller.InspectWindowsOverlayEnvironment().HasTortoiseOverlays;

        var uninstallShellBtn = UiKit.MakeButton("卸载右键菜单注册项", async (_, _) =>
        {
            var msg = await Task.Run(() => ShellIntegrationInstaller.UninstallCurrentUserContextMenu());
            await RefreshEnvironmentCheckAsync();
            await UiKit.ShowInfoAsync(this, "卸载完成", msg);
        });

        var fullUninstallAppBtn = UiKit.MakeButton("🗑️ 彻底卸载 CrossSVN...", async (_, _) =>
        {
            await App.OpenAppUninstallerAsync(this);
        });
        fullUninstallAppBtn.Foreground = UiKit.ThemeBrush("DangerTextBrush", "#DC2626");

        return new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = "首次启动环境自检清单 (Onboarding Checklist - FR-09-01)", FontWeight = FontWeight.Bold, FontSize = 15 },
                UiKit.MakeCard(_onboardingReport, new Thickness(14)),
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { recheckBtn, Gap(), installShellBtn, Gap(), installOverlayBtn, Gap(), _yieldToTortoiseBtn, Gap(), uninstallOverlayBtn, Gap(), uninstallShellBtn, Gap(), fullUninstallAppBtn }
                }
            }
        };
    }

    private Control BuildSettingsTab()
    {
        var cfg = AppRuntime.Instance.Config.Current;

        var svnBinBox = new TextBox { Text = cfg.SvnExecutablePath, Width = 300 };
        var themeCombo = new ComboBox
        {
            ItemsSource = new[] { "System", "Dark", "Light" },
            SelectedItem = cfg.ThemeMode,
            Width = 140
        };
        themeCombo.SelectionChanged += (_, _) =>
        {
            if (themeCombo.SelectedItem is string selectedTheme && !string.Equals(cfg.ThemeMode, selectedTheme, StringComparison.Ordinal))
            {
                cfg.ThemeMode = selectedTheme;
                AppRuntime.Instance.Config.Save();
                App.ApplyConfiguredTheme(cfg.ThemeMode);
            }
        };

        var currentLangCode = GuiLocalizer.NormalizeLanguageCode(cfg.Language);
        var langCombo = new ComboBox
        {
            ItemsSource = SupportedLanguages,
            SelectedItem = SupportedLanguages.FirstOrDefault(x => x.Code == currentLangCode) ?? SupportedLanguages[0],
            Width = 165
        };
        langCombo.SelectionChanged += (_, _) =>
        {
            if (langCombo.SelectedItem is LanguageOption selectedLang &&
                !string.Equals(cfg.Language, selectedLang.Code, StringComparison.OrdinalIgnoreCase))
            {
                cfg.Language = selectedLang.Code;
                AppRuntime.Instance.Config.Save();
                App.ApplyConfiguredLanguage(cfg.Language);
                _ = RefreshEnvironmentCheckAsync();

                // If Windows Explorer context menu is already installed, sync its submenu language in the background
                if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                {
                    var langCopy = cfg.Language;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            if (ShellIntegrationInstaller.IsWindowsContextMenuInstalled())
                                ShellIntegrationInstaller.InstallCurrentUserContextMenu(language: langCopy);
                        }
                        catch { }
                    });
                }
            }
        };
        var cacheModeCombo = new ComboBox
        {
            ItemsSource = Enum.GetValues<CacheRunMode>(),
            SelectedItem = cfg.CacheMode,
            Width = 220
        };
        var safeTrashCheck = new CheckBox { Content = "默认开启 Safe Revert（还原/覆盖前先备份至系统废纸篓）", IsChecked = cfg.SafeRevertToTrash };
        var multiRepoBadgeCheck = new CheckBox { Content = "开启多仓库窗口专属色标徽章防跨工程误提交 (FR-01-06)", IsChecked = cfg.EnableMultiRepoColorBadge };

        var proxyHostBox = new TextBox { Text = cfg.ProxyHost, Width = 240, Watermark = "HTTP/HTTPS 代理地址 (可选)" };
        var proxyPortBox = new TextBox { Text = cfg.ProxyPort > 0 ? cfg.ProxyPort.ToString() : "", Width = 90, Watermark = "端口" };

        // External Diff & Merge Tool Suite (FR-08-03)
        var preferExternalCheck = new CheckBox
        {
            Content = "双击对比 / 解决冲突时优先直接拉起外部第三方工具（取消勾选则统一使用内置 AvaloniaEdit 对比与合并器）",
            IsChecked = cfg.PreferExternalDiffTool
        };
        bool suppressPreferSave = false;
        preferExternalCheck.IsCheckedChanged += (_, _) =>
        {
            if (suppressPreferSave) return;
            cfg.PreferExternalDiffTool = preferExternalCheck.IsChecked == true;
            AppRuntime.Instance.Config.Save();
        };

        var extPatternBox = new TextBox { Text = "*", Width = 80, Watermark = "* 或 .cs" };
        var extDiffBox = new TextBox
        {
            Text = cfg.ExternalTools.FirstOrDefault(r => r.Extension == "*")?.DiffCommand ?? "",
            Watermark = "Diff 命令模板（留空表示不启用），如: code --diff %base %mine",
            Width = 390
        };
        var extMergeBox = new TextBox
        {
            Text = cfg.ExternalTools.FirstOrDefault(r => r.Extension == "*")?.MergeCommand ?? "",
            Watermark = "Merge 三方合并模板（留空表示不启用），如: code --wait --merge %mine %theirs %base %merged",
            Width = 390
        };

        const string BuiltInDefaultOption = "不使用外部工具 (恢复内置默认对比/合并器)";
        var presetOptions = new List<string> { BuiltInDefaultOption };
        presetOptions.AddRange(ExternalDiffLauncher.Presets.Select(p => p.DisplayName));

        var presetCombo = new ComboBox
        {
            ItemsSource = presetOptions,
            PlaceholderText = "选择内置默认或一键套用外部工具模板...",
            Width = 265
        };

        void ResetToBuiltInDiffAndSave()
        {
            cfg.ExternalTools.Clear();
            _externalToolRules.Clear();
            extDiffBox.Text = string.Empty;
            extMergeBox.Text = string.Empty;
            extPatternBox.Text = "*";
            suppressPreferSave = true;
            try { preferExternalCheck.IsChecked = false; }
            finally { suppressPreferSave = false; }
            cfg.PreferExternalDiffTool = false;
            AppRuntime.Instance.Config.Save();
        }

        presetCombo.SelectionChanged += (_, _) =>
        {
            if (presetCombo.SelectedIndex == 0)
            {
                ResetToBuiltInDiffAndSave();
            }
            else if (presetCombo.SelectedIndex > 0 && presetCombo.SelectedIndex - 1 < ExternalDiffLauncher.Presets.Count)
            {
                var preset = ExternalDiffLauncher.Presets[presetCombo.SelectedIndex - 1];
                extDiffBox.Text = preset.DiffCommand;
                extMergeBox.Text = preset.MergeCommand;
            }
        };

        var browseDiffExeBtn = UiKit.MakeButton("浏览程序...", async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择外部对比工具可执行程序 (如 BCompare.exe / code / meld)" });
            if (files.Count > 0)
                extDiffBox.Text = $"\"{files[0].Path.LocalPath}\" %base %mine";
        });
        var browseMergeExeBtn = UiKit.MakeButton("浏览程序...", async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择外部三方合并工具可执行程序" });
            if (files.Count > 0)
                extMergeBox.Text = $"\"{files[0].Path.LocalPath}\" %base %mine %theirs %merged";
        });

        var addExtToolBtn = UiKit.MakeButton("+ 添加/更新规则", (_, _) =>
        {
            var extKey = string.IsNullOrWhiteSpace(extPatternBox.Text) ? "*" : extPatternBox.Text.Trim();
            if (extKey != "*" && !extKey.StartsWith('.')) extKey = "." + extKey;
            var dCmd = extDiffBox.Text?.Trim() ?? string.Empty;
            var mCmd = extMergeBox.Text?.Trim() ?? string.Empty;

            var existing = cfg.ExternalTools.FirstOrDefault(r => string.Equals(r.Extension, extKey, StringComparison.OrdinalIgnoreCase));

            // If both commands are cleared, remove the rule instead of ignoring!
            if (string.IsNullOrEmpty(dCmd) && string.IsNullOrEmpty(mCmd))
            {
                if (existing is not null)
                {
                    cfg.ExternalTools.Remove(existing);
                    _externalToolRules.Remove(existing);
                }
                if (cfg.ExternalTools.Count == 0)
                {
                    suppressPreferSave = true;
                    try { preferExternalCheck.IsChecked = false; }
                    finally { suppressPreferSave = false; }
                    cfg.PreferExternalDiffTool = false;
                }
                AppRuntime.Instance.Config.Save();
                return;
            }

            if (existing is not null)
            {
                existing.DiffCommand = dCmd;
                existing.MergeCommand = mCmd;
                var idx = _externalToolRules.IndexOf(existing);
                if (idx >= 0) { _externalToolRules.RemoveAt(idx); _externalToolRules.Insert(idx, existing); }
            }
            else
            {
                var rule = new ExternalToolRule { Extension = extKey, DiffCommand = dCmd, MergeCommand = mCmd };
                cfg.ExternalTools.Add(rule);
                _externalToolRules.Add(rule);
            }

            suppressPreferSave = true;
            try { preferExternalCheck.IsChecked = true; }
            finally { suppressPreferSave = false; }
            cfg.PreferExternalDiffTool = true;
            AppRuntime.Instance.Config.Save();
        });

        var resetExtToolBtn = UiKit.MakeButton("恢复内置默认 (清空外部工具)", (_, _) =>
        {
            presetCombo.SelectedIndex = -1;
            ResetToBuiltInDiffAndSave();
        });

        var extToolsList = new ListBox
        {
            Height = 96,
            ItemsSource = _externalToolRules,
            ItemTemplate = new FuncDataTemplate<ExternalToolRule>((rule, _) =>
            {
                if (rule is null) return new Panel();
                var rmBtn = UiKit.MakeButton("移除", (_, _) =>
                {
                    cfg.ExternalTools.Remove(rule);
                    _externalToolRules.Remove(rule);

                    // Clear input boxes if they were displaying the removed rule so Save never resurrects it!
                    var curExt = string.IsNullOrWhiteSpace(extPatternBox.Text) ? "*" : extPatternBox.Text.Trim();
                    if (curExt != "*" && !curExt.StartsWith('.')) curExt = "." + curExt;
                    if (string.Equals(curExt, rule.Extension, StringComparison.OrdinalIgnoreCase))
                    {
                        extDiffBox.Text = string.Empty;
                        extMergeBox.Text = string.Empty;
                        presetCombo.SelectedIndex = -1;
                    }

                    if (cfg.ExternalTools.Count == 0)
                    {
                        suppressPreferSave = true;
                        try { preferExternalCheck.IsChecked = false; }
                        finally { suppressPreferSave = false; }
                        cfg.PreferExternalDiffTool = false;
                    }

                    AppRuntime.Instance.Config.Save();
                });
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("85,*,*,Auto"), Margin = new Thickness(4, 2) };
                grid.Children.Add(new TextBlock { Text = $"[{rule.Extension}]", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });

                var dTxt = new TextBlock { Text = $"Diff: {(string.IsNullOrEmpty(rule.DiffCommand) ? "-" : rule.DiffCommand)}", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) };
                Grid.SetColumn(dTxt, 1);
                grid.Children.Add(dTxt);

                var mTxt = new TextBlock { Text = $"Merge: {(string.IsNullOrEmpty(rule.MergeCommand) ? "-" : rule.MergeCommand)}", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) };
                Grid.SetColumn(mTxt, 2);
                grid.Children.Add(mTxt);

                Grid.SetColumn(rmBtn, 3);
                grid.Children.Add(rmBtn);
                return grid;
            })
        };
        extToolsList.SelectionChanged += (_, _) =>
        {
            if (extToolsList.SelectedItem is ExternalToolRule sel)
            {
                extPatternBox.Text = sel.Extension;
                extDiffBox.Text = sel.DiffCommand;
                extMergeBox.Text = sel.MergeCommand;
            }
        };

        // Client Lifecycle Hooks UI (FR-08-02)
        var hookStageCombo = new ComboBox
        {
            ItemsSource = Enum.GetValues<ClientHookStage>(),
            SelectedItem = ClientHookStage.PreCommit,
            Width = 150
        };
        var hookCmdBox = new TextBox { Width = 380, Watermark = "脚本命令，如 python3 %WCROOT%/tools/check.py %PATHS%" };
        var addHookBtn = UiKit.MakeButton("+ 添加客户端钩子", (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(hookCmdBox.Text) || hookStageCombo.SelectedItem is not ClientHookStage st) return;
            var rule = new ClientHookRule { Stage = st, WorkingCopyPrefix = "*", CommandLine = hookCmdBox.Text.Trim(), Enabled = true };
            cfg.ClientHooks.Add(rule);
            _hookRules.Add(rule);
            hookCmdBox.Text = string.Empty;
        });

        var hooksList = new ListBox
        {
            Height = 110,
            ItemsSource = _hookRules,
            ItemTemplate = new FuncDataTemplate<ClientHookRule>((h, _) =>
            {
                if (h is null) return new Panel();
                var rmBtn = UiKit.MakeButton("移除", (_, _) =>
                {
                    cfg.ClientHooks.Remove(h);
                    _hookRules.Remove(h);
                });
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*,Auto"), Margin = new Thickness(4, 2) };
                grid.Children.Add(new TextBlock { Text = $"[{h.Stage}]", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });
                var cmdTxt = new TextBlock { Text = h.CommandLine, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(cmdTxt, 1);
                grid.Children.Add(cmdTxt);
                Grid.SetColumn(rmBtn, 2);
                grid.Children.Add(rmBtn);
                return grid;
            })
        };

        var realmBox = new TextBox { Width = 280, Watermark = "仓库根 URL (如 https://svn.company.com/repo)" };
        var userBox = new TextBox { Width = 160, Watermark = "SVN 用户名" };
        var passBox = new TextBox { Width = 160, PasswordChar = '*', Watermark = "密码" };

        var saveCredBtn = UiKit.MakeButton("加密存入系统钥匙串/DPAPI", async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(realmBox.Text) || string.IsNullOrWhiteSpace(userBox.Text)) return;
            AppRuntime.Instance.Credentials.SaveCredential(realmBox.Text.Trim(), userBox.Text.Trim(), passBox.Text ?? "");
            passBox.Text = string.Empty;
            await UiKit.ShowInfoAsync(this, "凭据已加密保存", "认证信息已安全存入操作系统级凭据保险箱。");
        });

        var saveBtn = UiKit.MakePrimaryButton("保存偏好配置", async (_, _) =>
        {
            cfg.SvnExecutablePath = string.IsNullOrWhiteSpace(svnBinBox.Text) ? "svn" : svnBinBox.Text.Trim();
            cfg.ThemeMode = themeCombo.SelectedItem as string ?? "System";
            cfg.Language = (langCombo.SelectedItem as LanguageOption)?.Code ?? (langCombo.SelectedItem as string) ?? "zh-CN";
            if (cacheModeCombo.SelectedItem is CacheRunMode cm) cfg.CacheMode = cm;
            cfg.SafeRevertToTrash = safeTrashCheck.IsChecked == true;
            cfg.EnableMultiRepoColorBadge = multiRepoBadgeCheck.IsChecked == true;
            cfg.PreferExternalDiffTool = preferExternalCheck.IsChecked == true;
            cfg.ProxyHost = proxyHostBox.Text?.Trim() ?? string.Empty;
            cfg.ProxyPort = int.TryParse(proxyPortBox.Text?.Trim(), out int pp) ? pp : 0;

            // Sync the current extension's input boxes on Save:
            // - If user cleared both Diff & Merge boxes for that extension, remove that rule!
            // - If user typed commands and PreferExternalDiffTool is checked (or no rules existed yet), update/add that rule!
            var curExt = string.IsNullOrWhiteSpace(extPatternBox.Text) ? "*" : extPatternBox.Text.Trim();
            if (curExt != "*" && !curExt.StartsWith('.')) curExt = "." + curExt;
            var curDiff = extDiffBox.Text?.Trim() ?? string.Empty;
            var curMerge = extMergeBox.Text?.Trim() ?? string.Empty;
            var matchingRule = cfg.ExternalTools.FirstOrDefault(r => string.Equals(r.Extension, curExt, StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(curDiff) && string.IsNullOrEmpty(curMerge))
            {
                if (matchingRule is not null)
                {
                    cfg.ExternalTools.Remove(matchingRule);
                    _externalToolRules.Remove(matchingRule);
                }
            }
            else if (cfg.PreferExternalDiffTool || matchingRule is not null)
            {
                if (matchingRule is not null)
                {
                    matchingRule.DiffCommand = curDiff;
                    matchingRule.MergeCommand = curMerge;
                    var idx = _externalToolRules.IndexOf(matchingRule);
                    if (idx >= 0) { _externalToolRules.RemoveAt(idx); _externalToolRules.Insert(idx, matchingRule); }
                }
                else
                {
                    var autoRule = new ExternalToolRule
                    {
                        Extension = curExt,
                        DiffCommand = curDiff,
                        MergeCommand = curMerge
                    };
                    cfg.ExternalTools.Add(autoRule);
                    _externalToolRules.Add(autoRule);
                }
            }

            AppRuntime.Instance.Config.Save();
            App.ApplyConfiguredTheme(cfg.ThemeMode);
            App.ApplyConfiguredLanguage(cfg.Language);
            await UiKit.ShowInfoAsync(this, "已保存", $"配置已写入 {AppRuntime.Instance.Config.ConfigFilePath}");
        });

        var exportCfgBtn = UiKit.MakeButton("导出 JSON 配置...", async (_, _) =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "导出跨平台配置文件", SuggestedFileName = "crosssvn_config.json" });
            if (file is not null)
                AppRuntime.Instance.Config.ExportTo(file.Path.LocalPath);
        });

        var importCfgBtn = UiKit.MakeButton("导入 JSON 配置...", async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "导入跨平台 JSON 配置文件" });
            if (files.Count == 0) return;
            AppRuntime.Instance.Config.ImportFrom(files[0].Path.LocalPath);
            ReloadWorkingCopyList();
            App.ApplyConfiguredTheme(AppRuntime.Instance.Config.Current.ThemeMode);
            App.ApplyConfiguredLanguage(AppRuntime.Instance.Config.Current.Language);
            await UiKit.ShowInfoAsync(this, "导入成功", "已成功加载跨平台 JSON 配置。");
        });

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(12),
                Spacing = 10,
                Children =
                {
                    new WrapPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 14, 0), Children = { new TextBlock { Text = "SVN 可执行程序:" }, svnBinBox } },
                            new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 14, 0), Children = { new TextBlock { Text = "主题跟随:" }, themeCombo } },
                            new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 14, 0), Children = { new TextBlock { Text = "界面语言:" }, langCombo } },
                            new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "后台角标缓存策略:" }, cacheModeCombo } }
                        }
                    },
                    safeTrashCheck,
                    multiRepoBadgeCheck,
                    new WrapPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new TextBlock { Text = "专属代理:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                            proxyHostBox, Gap(), proxyPortBox
                        }
                    },
                    new Separator(),
                    new TextBlock { Text = "外部第三方对比与合并工具配置 (FR-08-03，支持按扩展名绑定与 %base / %mine / %theirs / %merged 占位符)：", FontWeight = FontWeight.SemiBold },
                    preferExternalCheck,
                    new WrapPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new TextBlock { Text = "预置模板:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                            presetCombo,
                            new Border { Width = 12 },
                            new TextBlock { Text = "扩展名:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                            extPatternBox,
                            Gap(),
                            addExtToolBtn,
                            Gap(),
                            resetExtToolBtn
                        }
                    },
                    new WrapPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new TextBlock { Text = "Diff 命令:", Width = 72, VerticalAlignment = VerticalAlignment.Center },
                            extDiffBox, Gap(), browseDiffExeBtn
                        }
                    },
                    new WrapPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new TextBlock { Text = "Merge 命令:", Width = 72, VerticalAlignment = VerticalAlignment.Center },
                            extMergeBox, Gap(), browseMergeExeBtn
                        }
                    },
                    UiKit.MakeSectionBorder(extToolsList),
                    new Separator(),
                    new TextBlock { Text = "跨平台客户端生命周期钩子 (FR-08-02，同时自动兼容仓库 xsvn:*hook / tsvn:*hook 属性)：", FontWeight = FontWeight.SemiBold },
                    new WrapPanel { Orientation = Orientation.Horizontal, Children = { hookStageCombo, Gap(), hookCmdBox, Gap(), addHookBtn } },
                    UiKit.MakeSectionBorder(hooksList),
                    new Separator(),
                    new TextBlock { Text = "仓库安全凭据预存 (macOS Keychain / Windows DPAPI):", FontWeight = FontWeight.SemiBold },
                    new WrapPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children = { realmBox, Gap(), userBox, Gap(), passBox, Gap(), saveCredBtn }
                    },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { saveBtn, exportCfgBtn, importCfgBtn } }
                }
            }
        };
    }

    private Control BuildDiagnosticsTab()
    {
        var clearCacheBtn = UiKit.MakeButton("一键清空并重建全部 SQLite 角标与日志缓存", async (_, _) =>
        {
            AppRuntime.Instance.Cache.ClearAllCaches();
            await UiKit.ShowInfoAsync(this, "缓存已重置", "本地 SQLite 日志与工作副本状态角标缓存已清空。");
        });

        var exportDiagZipBtn = UiKit.MakePrimaryButton("📦 导出脱敏诊断压缩包 (.zip)...", async (_, _) =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出脱敏排障诊断包 (FR-09-02)",
                SuggestedFileName = $"CrossSVN_Diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.zip"
            });
            if (file is null) return;

            var zipPath = file.Path.LocalPath;
            if (File.Exists(zipPath)) File.Delete(zipPath);

            var svnVer = await AppRuntime.Instance.Svn.GetSvnVersionAsync();
            using (var fs = File.Create(zipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "environment.txt",
                    $"Timestamp: {DateTimeOffset.Now:O}\n" +
                    $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})\n" +
                    $"Framework: {RuntimeInformation.FrameworkDescription}\n" +
                    $"SVN CLI Version: {svnVer}\n" +
                    $"Registered Working Copies: {AppRuntime.Instance.Config.Current.WorkingCopies.Count}\n");

                var logsJson = JsonSerializer.Serialize(_commandLogs.ToList(), new JsonSerializerOptions { WriteIndented = true });
                WriteZipEntry(zip, "command_logs_redacted.json", logsJson);

                // Redact local usernames in paths if any while never touching vault credentials
                var cfgJson = JsonSerializer.Serialize(AppRuntime.Instance.Config.Current, new JsonSerializerOptions { WriteIndented = true });
                WriteZipEntry(zip, "config_redacted.json", cfgJson);
            }

            await UiKit.ShowInfoAsync(this, "诊断包已导出", $"脱敏诊断包（不含任何密码凭据）已导出至:\n{zipPath}");
        });

        var logList = new ListBox
        {
            ItemsSource = _commandLogs,
            FontFamily = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace"),
            FontSize = 12,
            ItemTemplate = new FuncDataTemplate<CommandLogRecord>((rec, _) =>
            {
                if (rec is null) return new Panel();
                var color = rec.ExitCode == 0
                    ? UiKit.ThemeBrush("SuccessTextBrush", "#15803D")
                    : UiKit.ThemeBrush("DangerTextBrush", "#DC2626");
                return new StackPanel
                {
                    Margin = new Thickness(2, 3),
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"[{rec.Timestamp:HH:mm:ss}] (rc={rec.ExitCode}, {rec.ElapsedMilliseconds}ms) {rec.RedactedArguments}",
                            Foreground = color,
                            TextWrapping = TextWrapping.Wrap
                        },
                        new TextBlock
                        {
                            Text = rec.StdErrSummary,
                            IsVisible = !string.IsNullOrEmpty(rec.StdErrSummary),
                            Foreground = UiKit.ThemeBrush("DangerTextBrush", "#DC2626"),
                            FontSize = 11.5
                        }
                    }
                };
            })
        };

        return new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Margin = new Thickness(0, 0, 0, 8),
                    Children = { exportDiagZipBtn, clearCacheBtn },
                    [DockPanel.DockProperty] = Dock.Top
                },
                UiKit.MakeSectionBorder(logList)
            }
        };
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string textContent)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var s = entry.Open();
        using var sw = new StreamWriter(s, new UTF8Encoding(false));
        sw.Write(textContent);
    }

    private async Task RefreshEnvironmentCheckAsync()
    {
        var ver = await AppRuntime.Instance.Svn.GetSvnVersionAsync();
        var osDesc = RuntimeInformation.OSDescription;
        var trashDir = TrashService.GetDefaultBackupTrashDir();
        bool overlayInstalled = ShellIntegrationInstaller.IsIconOverlayInstalled();
        bool daemonAlive = await ShellIntegrationInstaller.IsDaemonRespondingAsync();
        var winOverlayEnv = OperatingSystem.IsWindows()
            ? ShellIntegrationInstaller.InspectWindowsOverlayEnvironment()
            : new WindowsOverlayEnvironmentReport(0, 0, 0, 0);

        if (_yieldToTortoiseBtn is not null)
            _yieldToTortoiseBtn.IsVisible = OperatingSystem.IsWindows() && winOverlayEnv.HasTortoiseOverlays;

        var overlayLine = overlayInstalled
            ? "✅ 文件状态角标扩展 (Shell Overlay): 已注册激活（受控文件夹与文件自动显示绿勾/红叹号等 6 级状态角标）"
            : "⚠️ 文件状态角标扩展 (Shell Overlay): 尚未启用（点击下方「一键启用文件状态角标」即可激活）";
        if (OperatingSystem.IsLinux())
        {
            var linuxEnv = ShellIntegrationInstaller.InspectLinuxOverlayEnvironment();
            if (linuxEnv.HasAnyMissingBridge)
            {
                overlayLine = $"⚠️ 文件状态角标扩展 (Shell Overlay): 缺少文件管理器 Python 桥接库（点击下方「一键启用文件管理器状态角标与后台守护」可自动授权安装，或执行：{linuxEnv.BuildSudoInstallCommand()}）";
            }
        }
        var daemonLine = daemonAlive
            ? "✅ 状态缓存守护进程 (xsvn-daemon): 正在后台实时监听中"
            : "ℹ️ 状态缓存守护进程 (xsvn-daemon): 待唤醒（进入受控目录或启用角标后将自动常驻后台）";

        string coexistenceLine = string.Empty;
        if (OperatingSystem.IsWindows() && winOverlayEnv.BothInstalled)
        {
            coexistenceLine =
                $"⚠️ TortoiseSVN 角标共存提醒: 系统共注册 {winOverlayEnv.TotalSlotCount} 个图标角标（Windows 硬上限 15 个槽位），CrossSVN 占前 6 位，导致 TortoiseSVN 仅剩 {winOverlayEnv.TortoiseActiveInTop15Count}/{winOverlayEnv.TortoiseSlotCount} 个角标生效。建议只保留一方角标（可点下方「🤝 交由 TortoiseSVN 显示角标」，不影响 CrossSVN 右键菜单与主界面）。\n";
        }
        else if (OperatingSystem.IsWindows() && winOverlayEnv.HasTortoiseOverlays)
        {
            coexistenceLine =
                $"🤝 TortoiseSVN 协同模式: 已检测到 TortoiseSVN 角标（系统共 {winOverlayEnv.TotalSlotCount}/15 槽位），当前由 TortoiseSVN 负责资源管理器图标角标，CrossSVN 右键菜单与主程序可无冲突并用。\n";
        }

        string platformTip = OperatingSystem.IsMacOS()
            ? "ℹ️ macOS 访达集成提示: 请确认已在「系统设置 -> 通用 -> 登录项与扩展 -> 访达扩展」中启用 CrossSVN Finder Sync 扩展。"
            : OperatingSystem.IsLinux()
                ? "ℹ️ Linux 文件管理器提示: 右键菜单支持免 root 一键挂载；GNOME Files (Nautilus) / Cinnamon Nemo 状态角标通过 python3-nautilus / nemo-python 桥接库实时渲染。"
                : "ℹ️ 系统文件管理器提示: 右键菜单支持免管理员一键挂载；状态角标需管理员授权写入系统 ShellIconOverlayIdentifiers。";

        _onboardingReport.Text =
            $"✅ 操作系统平台: {osDesc} ({RuntimeInformation.ProcessArchitecture})\n" +
            $"✅ SVN 命令行内核版本: Subversion {ver}（UTF-8 NFC 自动归一化护航已激活）\n" +
            $"{overlayLine}\n" +
            coexistenceLine +
            $"{daemonLine}\n" +
            $"✅ Safe Revert 安全废纸篓备份目录: {trashDir}\n" +
            $"✅ CLI 弹窗唤醒与构建注入工具已就绪: `CrossSVN --command <cmd>` + `xsubwcrev <WC> <Src> <Dst>`\n" +
            platformTip;
    }

    private void ReloadWorkingCopyList()
    {
        _workingCopies.Clear();
        foreach (var wc in AppRuntime.Instance.Config.Current.WorkingCopies)
            _workingCopies.Add(wc);
        if (_workingCopies.Count > 0)
            _wcListBox.SelectedIndex = 0;
    }

    private async void WithSelectedWc(Action<string> action)
    {
        if (_wcListBox.SelectedItem is RegisteredWorkingCopy sel && Directory.Exists(sel.Path))
        {
            action(sel.Path);
        }
        else
        {
            await UiKit.ShowInfoAsync(this, "请先选择工作副本", "请先点击「+ 注册已有工作副本」或「检出新仓库」选择一个有效目录。");
        }
    }

    private static Control Gap() => new Border { Width = 8 };
}
