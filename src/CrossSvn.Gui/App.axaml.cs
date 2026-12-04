using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using CrossSvn.Gui.Services;
using CrossSvn.Gui.Views;

namespace CrossSvn.Gui;

public partial class App : Application
{
    private static readonly string[] RepoBadgePalette =
    [
        "#2563EB", "#16A34A", "#9333EA", "#EA580C",
        "#0891B2", "#DB2777", "#CA8A04", "#DC2626"
    ];

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        GuiLocalizer.Initialize();

        // Automatically attach matching feature icons + Multi-Repo Visual Color Badge + Live UI Localization
        Window.WindowOpenedEvent.AddClassHandler<Window>((win, _) =>
        {
            if (win.Icon is null)
            {
                var origTitle = GuiLocalizer.GetOriginalTitle(win);
                var iconName = win switch
                {
                    CheckoutWindow => "checkout",
                    ProgressWindow => origTitle.Contains("撤销添加", StringComparison.Ordinal) || origTitle.Contains("Undo Add", StringComparison.OrdinalIgnoreCase)
                        ? "revert"
                        : (origTitle.Contains("添加", StringComparison.Ordinal) || origTitle.Contains("Add", StringComparison.OrdinalIgnoreCase) ? "commit" : "update"),
                    AddIgnoreWindow => "properties",
                    CommitWindow => origTitle.Contains("检查修改", StringComparison.Ordinal) ? "repostatus" : "commit",
                    LogWindow => "log",
                    RepoBrowserWindow => "repobrowser",
                    ResolveWindow or ConflictPromptWindow => "resolve",
                    RevertWindow => "revert",
                    CleanupWindow => "cleanup",
                    LockWindow or AuthPromptWindow => origTitle.Contains("释放", StringComparison.Ordinal) ? "unlock" : "lock",
                    BranchSwitchWindow => "branch",
                    MergeWizardWindow => "merge",
                    MergeLogPickerWindow => "log",
                    RepoUrlPickerWindow => "repobrowser",
                    PropertyInspectorWindow => "properties",
                    BlameWindow or BlameOptionsWindow or BlameProgressWindow => "blame",
                    ShelfPatchWindow or ShelveWindow => "shelve",
                    UnshelveWindow => "unshelve",
                    CreatePatchWindow => "createpatch",
                    ApplyPatchWindow => "applypatch",
                    RevisionGraphStatsWindow => "graph",
                    ProjectMonitorWindow => "monitor",
                    RepoMaintenanceWindow => "relocate",
                    CompareRevisionsWindow or DiffMergeWindow or ImageDiffWindow or TableDiffWindow or BinaryHexDiffWindow or UnsavedChangesPromptWindow => "repostatus",
                    _ => "app"
                };

                var (repoTag, badgeColor) = ResolveRepoIdentityBadge(win, origTitle);
                if (!string.IsNullOrEmpty(repoTag) && !string.IsNullOrEmpty(origTitle) && !origTitle.StartsWith("[●", StringComparison.Ordinal))
                {
                    GuiLocalizer.SetOriginalTitle(win, $"[● {repoTag}] {origTitle}");
                }

                win.Icon = BuildWindowIconWithOptionalBadge(iconName, badgeColor)
                           ?? LoadEmbeddedIcon(iconName)
                           ?? LoadEmbeddedIcon("app");
            }

            GuiLocalizer.RegisterAndLocalizeWindow(win);
        });
    }

    private static (string? RepoTag, Color? BadgeColor) ResolveRepoIdentityBadge(Window win, string? rawTitle = null)
    {
        if (win is SetupWizardWindow or AuthPromptWindow)
            return (null, null);

        var cfg = AppRuntime.Instance.Config.Current;
        if (!cfg.EnableMultiRepoColorBadge || win is ControlCenterWindow or ProjectMonitorWindow)
            return (null, null);

        var title = rawTitle ?? GuiLocalizer.GetOriginalTitle(win);
        var matchedWc = cfg.WorkingCopies
            .OrderByDescending(w => w.Path.Length)
            .FirstOrDefault(w =>
                (!string.IsNullOrEmpty(w.Path) && title.Contains(w.Path, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(w.RepositoryUrl) && title.Contains(w.RepositoryUrl, StringComparison.OrdinalIgnoreCase)));

        string? identityKey = null;
        string? shortAlias = null;

        if (matchedWc is not null)
        {
            identityKey = !string.IsNullOrEmpty(matchedWc.RepositoryUrl) ? matchedWc.RepositoryUrl : matchedWc.Path;
            shortAlias = matchedWc.Alias;
        }
        else
        {
            var dashIdx = title.LastIndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0 && dashIdx + 3 < title.Length)
            {
                var tail = title[(dashIdx + 3)..].Trim();
                if (tail.Contains(Path.DirectorySeparatorChar) || tail.Contains("://", StringComparison.Ordinal))
                {
                    identityKey = tail;
                    shortAlias = Path.GetFileName(tail.TrimEnd('/', '\\'));
                }
            }
        }

        if (string.IsNullOrEmpty(identityKey))
            return (null, null);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identityKey.ToLowerInvariant()));
        var hex = RepoBadgePalette[hash[0] % RepoBadgePalette.Length];
        return (string.IsNullOrEmpty(shortAlias) ? "Repo" : shortAlias, Color.Parse(hex));
    }

    private static WindowIcon? BuildWindowIconWithOptionalBadge(string iconName, Color? badgeColor)
    {
        if (badgeColor is null)
            return LoadEmbeddedIcon(iconName);

        try
        {
            var asmName = typeof(App).Assembly.GetName().Name ?? "CrossSVN";
            var uri = new Uri($"avares://{asmName}/Assets/Icons/{iconName}.ico");
            if (!AssetLoader.Exists(uri))
                uri = new Uri($"avares://{asmName}/Assets/Icons/app.ico");
            if (!AssetLoader.Exists(uri))
                return null;

            using var stream = AssetLoader.Open(uri);
            using var baseBmp = new Bitmap(stream);

            var host = new Grid
            {
                Width = 32,
                Height = 32,
                Children =
                {
                    new Image { Source = baseBmp, Width = 32, Height = 32 },
                    new Border
                    {
                        Width = 12,
                        Height = 12,
                        CornerRadius = new CornerRadius(6),
                        Background = new SolidColorBrush(badgeColor.Value),
                        BorderBrush = Brushes.White,
                        BorderThickness = new Thickness(1.8),
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom
                    }
                }
            };
            host.Measure(new Size(32, 32));
            host.Arrange(new Rect(0, 0, 32, 32));

            using var rtb = new RenderTargetBitmap(new PixelSize(32, 32), new Vector(96, 96));
            rtb.Render(host);
            using var ms = new MemoryStream();
            rtb.Save(ms);
            ms.Position = 0;
            return new WindowIcon(ms);
        }
        catch
        {
            return LoadEmbeddedIcon(iconName);
        }
    }

    private static WindowIcon? LoadEmbeddedIcon(string name)
    {
        try
        {
            var asmName = typeof(App).Assembly.GetName().Name ?? "CrossSVN";
            var uri = new Uri($"avares://{asmName}/Assets/Icons/{name}.ico");
            if (AssetLoader.Exists(uri))
            {
                using var stream = AssetLoader.Open(uri);
                return new WindowIcon(stream);
            }
        }
        catch
        {
        }
        return null;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        bool isInstallerMode = Program.LaunchOptions.Command is CrossSvn.Core.Cli.GuiCommandKind.SetupWizard
            or CrossSvn.Core.Cli.GuiCommandKind.UninstallWizard;

        if (!isInstallerMode)
        {
            CodeEditorKit.WarmUpInBackground();
            ApplyConfiguredTheme(AppRuntime.Instance.Config.Current.ThemeMode);
            ApplyConfiguredLanguage(AppRuntime.Instance.Config.Current.Language);
            RefreshMacOsApplicationMenu();
            RefreshTrayIconState();
            ProjectMonitorService.Instance.StartOrUpdateTimer();
            _ = Task.Run(() => CrossSvn.Core.Platform.ShellIntegrationInstaller.EnsureBackgroundDaemonRunning());
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Program.LaunchOptions.Command == CrossSvn.Core.Cli.GuiCommandKind.Diff &&
                DialogRouter.TryLaunchPreferredExternalDiffFromCliAsync(Program.LaunchOptions).GetAwaiter().GetResult())
            {
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown(0));
            }
            else
            {
                desktop.MainWindow = DialogRouter.CreateWindow(Program.LaunchOptions);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static void RefreshTrayIconState()
    {
        if (Current is null) return;
        bool enableTray = AppRuntime.Instance.Config.Current.EnableTrayMonitor;

        if (Current.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = enableTray ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnLastWindowClose;
        }

        if (!enableTray)
        {
            TrayIcon.SetIcons(Current, []);
            return;
        }

        var openMonitorItem = new NativeMenuItem(GuiLocalizer.T("打开仓库监控器 (Project Monitor)"));
        openMonitorItem.Click += (_, _) => new ProjectMonitorWindow().Show();

        var pollNowItem = new NativeMenuItem(GuiLocalizer.T("立即轮询检查远端新提交"));
        pollNowItem.Click += async (_, _) => await ProjectMonitorService.Instance.PollAllTargetsOnceAsync(notifyDesktop: true);

        var openHubItem = new NativeMenuItem(GuiLocalizer.T("打开 CrossSVN 控制中心"));
        openHubItem.Click += (_, _) => new ControlCenterWindow().Show();

        var uninstallTrayItem = new NativeMenuItem(GuiLocalizer.T("卸载 CrossSVN..."));
        uninstallTrayItem.Click += async (_, _) => await OpenAppUninstallerAsync();

        var quitItem = new NativeMenuItem(GuiLocalizer.T("退出 CrossSVN 托盘常驻"));
        quitItem.Click += (_, _) =>
        {
            if (Current.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
                life.Shutdown();
        };

        var menu = new NativeMenu
        {
            Items =
            {
                openMonitorItem,
                pollNowItem,
                openHubItem,
                new NativeMenuItemSeparator(),
                uninstallTrayItem,
                quitItem
            }
        };

        var tray = new TrayIcon
        {
            Icon = LoadEmbeddedIcon("monitor") ?? LoadEmbeddedIcon("app"),
            ToolTipText = GuiLocalizer.T("CrossSVN 仓库后台监控器 (点击菜单查看动态)"),
            Menu = menu
        };
        tray.Clicked += (_, _) => new ProjectMonitorWindow().Show();

        TrayIcon.SetIcons(Current, [tray]);
    }

    public static void ApplyConfiguredLanguage(string? language)
    {
        GuiLocalizer.SetLanguage(language);
        RefreshMacOsApplicationMenu();
        RefreshTrayIconState();
    }

    public static void RefreshMacOsApplicationMenu()
    {
        if (Current is null || !OperatingSystem.IsMacOS()) return;

        var openHub = new NativeMenuItem(GuiLocalizer.T("打开 CrossSVN 控制中心"));
        openHub.Click += (_, _) => new ControlCenterWindow().Show();

        var openSettings = new NativeMenuItem(GuiLocalizer.T("偏好设置..."));
        openSettings.Click += (_, _) => new ControlCenterWindow(initialTabIndex: 2).Show();

        var uninstallItem = new NativeMenuItem(GuiLocalizer.T("卸载 CrossSVN..."));
        uninstallItem.Click += async (_, _) => await OpenAppUninstallerAsync();

        NativeMenu.SetMenu(Current, new NativeMenu
        {
            Items =
            {
                openHub,
                openSettings,
                new NativeMenuItemSeparator(),
                uninstallItem
            }
        });
    }

    public static async Task OpenAppUninstallerAsync(Window? ownerWindow = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            var wiz = new SetupWizardWindow(string.Empty, isUninstallMode: true);
            if (ownerWindow is not null && ownerWindow.IsVisible)
                await wiz.ShowDialog(ownerWindow);
            else
                wiz.Show();
            return;
        }

        var uninsExe = Path.Combine(AppContext.BaseDirectory, "Uninstall-CrossSVN.exe");
        if (File.Exists(uninsExe))
        {
            try
            {
                Process.Start(new ProcessStartInfo(uninsExe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetTempPath()
                });
                if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
                    life.Shutdown(0);
                return;
            }
            catch { }
        }

        await Task.Run(() =>
        {
            CrossSvn.Core.Platform.ShellIntegrationInstaller.UninstallCurrentUserContextMenu();
            CrossSvn.Core.Platform.ShellIntegrationInstaller.UninstallIconOverlays(allowElevationPrompt: true, restartExplorer: false);
        });

        if (ownerWindow is not null)
        {
            await UiKit.ShowInfoAsync(
                ownerWindow,
                "已移除系统集成",
                $"已清理当前用户的资源管理器右键菜单与状态角标注册项。\n当前程序为免安装便携目录（{AppContext.BaseDirectory}），关闭软件后直接删除该文件夹即可。");
        }
    }

    public static void ApplyConfiguredTheme(string mode)
    {
        if (Current is null) return;
        Current.RequestedThemeVariant = mode switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }
}
