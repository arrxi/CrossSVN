using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CrossSvn.Core.Cache;
using CrossSvn.Core.Cli;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Diff;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;
using CrossSvn.Gui.Views;

namespace CrossSvn.Gui.Services;

public enum BannerTone
{
    Info,
    Warning,
    Success
}

public interface IBatchCheckableRow : INotifyPropertyChanged
{
    bool IsChecked { get; set; }
    bool CanBatchCheck => true;
}

public abstract class BatchCheckableRowBase : IBatchCheckableRow
{
    private bool _isChecked;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public virtual bool CanBatchCheck => true;

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Shared singleton services for the GUI DialogHost process.
/// </summary>
public sealed class AppRuntime
{
    public static AppRuntime Instance { get; } = new();

    public ClientConfigService Config { get; }
    public CredentialStore Credentials { get; }
    public SvnClientService Svn { get; }
    public SqliteCacheService Cache { get; }
    public SemanticClipboardService Clipboard { get; }

    private AppRuntime()
    {
        Config = new ClientConfigService();
        Credentials = new CredentialStore(Config.ConfigDirectory);
        var executor = new SvnExecutor(Config, Credentials)
        {
            CredentialPromptHandler = PromptCredentialsOnUiThreadAsync
        };
        Svn = new SvnClientService(Config, executor);
        Cache = new SqliteCacheService();
        Clipboard = new SemanticClipboardService(Config.ConfigDirectory);
    }

    private static async Task<SvnCredentialPromptResult?> PromptCredentialsOnUiThreadAsync(
        SvnCredentialRequest request,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested ||
            Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return null;
        }

        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dlg = new AuthPromptWindow(request);
            var owner = desktop.Windows.LastOrDefault(w => w.IsActive && w.IsVisible)
                        ?? desktop.Windows.LastOrDefault(w => w.IsVisible)
                        ?? desktop.MainWindow;

            if (owner is not null && owner.IsVisible)
                return await dlg.ShowDialog<SvnCredentialPromptResult?>(owner);

            var tcs = new TaskCompletionSource<SvnCredentialPromptResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            dlg.Closed += (_, _) => tcs.TrySetResult(dlg.Result);
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.Show();
            return await tcs.Task;
        });
    }
}

public static class DialogRouter
{
    public static Window CreateWindow(CliLaunchOptions options)
    {
        return options.Command switch
        {
            GuiCommandKind.Checkout => new CheckoutWindow(options.Url, options.PrimaryPath),
            GuiCommandKind.Update => ProgressWindow.CreateForUpdate(options.Paths.Count > 0 ? options.Paths : [Environment.CurrentDirectory], options.Revision ?? "HEAD", options.CloseOnEnd),
            GuiCommandKind.Commit => new CommitWindow(options.PrimaryPath, checkModsOnly: false),
            GuiCommandKind.Add => ProgressWindow.CreateForAdd(options.Paths.Count > 0 ? options.Paths : [Environment.CurrentDirectory], options.CloseOnEnd),
            GuiCommandKind.UndoAdd => ProgressWindow.CreateForUndoAdd(options.Paths.Count > 0 ? options.Paths : [Environment.CurrentDirectory], options.CloseOnEnd),
            GuiCommandKind.Ignore => new AddIgnoreWindow(options.Paths.Count > 0 ? options.Paths : [Environment.CurrentDirectory]),
            GuiCommandKind.CheckModifications => new CommitWindow(options.PrimaryPath, checkModsOnly: true),
            GuiCommandKind.ShowLog => new LogWindow(options.Url ?? options.PrimaryPath),
            GuiCommandKind.RepoBrowser => new RepoBrowserWindow(options.Url ?? options.PrimaryPath, options.Revision ?? "HEAD"),
            GuiCommandKind.Resolve => new ResolveWindow(options.PrimaryPath),
            GuiCommandKind.Cleanup => new CleanupWindow(options.PrimaryPath),
            GuiCommandKind.Revert => new RevertWindow(options.PrimaryPath),
            GuiCommandKind.Diff => OpenCliDiffWindow(options),
            GuiCommandKind.DiffWithLeft => OpenMissingLeftSelectionPromptWindow(options.PrimaryPath),
            GuiCommandKind.GetLock => new LockWindow(options.PrimaryPath, isUnlockMode: false),
            GuiCommandKind.ReleaseLock => new LockWindow(options.PrimaryPath, isUnlockMode: true),
            GuiCommandKind.Properties => new PropertyInspectorWindow(options.PrimaryPath),
            GuiCommandKind.Blame => new BlameWindow(options.Url ?? options.PrimaryPath, options.Revision ?? "HEAD"),
            GuiCommandKind.BranchTag => new BranchSwitchWindow(options.PrimaryPath, initialSwitchTab: false),
            GuiCommandKind.Switch => new BranchSwitchWindow(options.PrimaryPath, initialSwitchTab: true),
            GuiCommandKind.Merge => new MergeWizardWindow(options.PrimaryPath),
            GuiCommandKind.Shelve => new ShelveWindow(options.PrimaryPath),
            GuiCommandKind.Unshelve => new UnshelveWindow(options.PrimaryPath),
            GuiCommandKind.CreatePatch => new CreatePatchWindow(options.PrimaryPath),
            GuiCommandKind.ApplyPatch => new ApplyPatchWindow(options.PrimaryPath),
            GuiCommandKind.CompareRevisions => new CompareRevisionsWindow(options.Url ?? options.PrimaryPath, options.Revision, options.Revision2),
            GuiCommandKind.RevisionGraph => new RevisionGraphStatsWindow(options.Url ?? options.PrimaryPath),
            GuiCommandKind.ProjectMonitor => new ProjectMonitorWindow(),
            GuiCommandKind.RepoMaintenance => new RepoMaintenanceWindow(options.PrimaryPath),
            GuiCommandKind.Settings => new ControlCenterWindow(initialTabIndex: 2),
            GuiCommandKind.SetupWizard => new SetupWizardWindow(options.Paths.Count > 0 ? options.Paths[0] : string.Empty, isUninstallMode: false),
            GuiCommandKind.UninstallWizard => new SetupWizardWindow(options.Paths.Count > 0 ? options.Paths[0] : string.Empty, isUninstallMode: true),
            _ => new ControlCenterWindow()
        };
    }

    /// <summary>
    /// Automatically dispatches files via <see cref="DiffMergeEngine.SniffModality"/> (PRD Section 2):
    /// - Binary images (.png/.jpg/.webp/.bmp/.tga/...) -&gt; <see cref="ImageDiffWindow"/>
    /// - Binary Excel workbooks (.xlsx/.xls) -&gt; <see cref="TableDiffWindow"/>
    /// - Binary / 8KB null-byte files (.dll/.bundle/.fbx/.bin/...) -&gt; <see cref="BinaryHexDiffWindow"/>
    /// - All text-based files (including .csv/.tsv/.cs/.lua/.json/.xml/.txt) -&gt; <see cref="DiffMergeWindow"/>
    /// </summary>
    public static Window OpenCliDiffWindow(CliLaunchOptions options)
    {
        if (options.Paths.Count >= 2 && File.Exists(options.Paths[0]) && File.Exists(options.Paths[1]))
            return OpenTwoFilesDiffWindow(options.Paths[0], options.Paths[1]);

        if (Directory.Exists(options.PrimaryPath))
            return DiffMergeWindow.CreateForDirectoryUnifiedDiff(options.PrimaryPath, options.Revision, options.Revision2);

        return OpenSmartDiffWindow(options.PrimaryPath, options.Revision, options.Revision2);
    }

    private static Window OpenMissingLeftSelectionPromptWindow(string rightCandidate)
    {
        return DiffMergeWindow.CreateForPatchPreview(
            "# 尚未选择左侧对比文件\n" +
            "# 使用方法 A（同目录直接框选）：在资源管理器同时选中 2 个文件 -> 右键 -> CrossSVN ->「SVN 对比差异 (Diff)...」即可直接互比。\n" +
            "# 使用方法 B（跨目录两步对比）：先在第 1 个文件上右键 -> CrossSVN ->「设为左侧对比文件」，再到第 2 个文件上右键 ->「与已选左侧文件对比...」。\n" +
            $"# 当前右侧文件: {rightCandidate}\n",
            "双文件对比提示");
    }

    public static Window OpenTwoFilesDiffWindow(string leftFilePath, string rightFilePath)
    {
        var leftMod = DiffMergeEngine.SniffModality(leftFilePath);
        var rightMod = DiffMergeEngine.SniffModality(rightFilePath);

        if (leftMod == DetectedFileModality.Image && rightMod == DetectedFileModality.Image)
            return ImageDiffWindow.CreateForTwoLocalFiles(leftFilePath, rightFilePath);

        if (leftMod == DetectedFileModality.Spreadsheet && rightMod == DetectedFileModality.Spreadsheet)
            return TableDiffWindow.CreateForTwoLocalFiles(leftFilePath, rightFilePath);

        if (leftMod == DetectedFileModality.Binary || rightMod == DetectedFileModality.Binary ||
            leftMod != rightMod)
        {
            // Note: if one is .xlsx/image and the other isn't, BinaryHexDiffWindow safely compares raw bytes without crashing
            if ((leftMod == DetectedFileModality.Text && rightMod == DetectedFileModality.Text) == false &&
                (leftMod is DetectedFileModality.Binary or DetectedFileModality.Image or DetectedFileModality.Spreadsheet ||
                 rightMod is DetectedFileModality.Binary or DetectedFileModality.Image or DetectedFileModality.Spreadsheet))
            {
                return BinaryHexDiffWindow.CreateForTwoLocalFiles(leftFilePath, rightFilePath);
            }
        }

        return DiffMergeWindow.CreateForTwoLocalFiles(leftFilePath, rightFilePath);
    }

    public static async Task OpenOrLaunchTwoFilesDiffAsync(
        Window? owner,
        string leftFilePath,
        string rightFilePath,
        bool forceExternal = false)
    {
        AppRuntime.Instance.Config.ReloadIfChangedOnDisk();
        var cfg = AppRuntime.Instance.Config.Current;
        bool useExternal = (forceExternal || cfg.PreferExternalDiffTool) &&
                           ExternalDiffLauncher.HasDiffRule(cfg, rightFilePath);

        if (useExternal)
        {
            var launched = ExternalDiffLauncher.TryLaunchDiff(
                cfg,
                rightFilePath,
                leftFilePath,
                rightFilePath,
                $"{Path.GetFileName(leftFilePath)} ({leftFilePath})",
                $"{Path.GetFileName(rightFilePath)} ({rightFilePath})");
            if (launched) return;

            if (forceExternal && owner is not null)
            {
                await UiKit.ShowInfoAsync(owner, "外部工具启动失败",
                    "无法启动已配置的外部对比工具，请检查「控制中心 -> 偏好设置 -> 外部第三方对比与合并工具」。");
                return;
            }
        }
        else if (forceExternal && owner is not null)
        {
            await UiKit.ShowInfoAsync(owner, "尚未配置外部对比工具",
                "请先前往「控制中心 -> 偏好设置 -> 外部第三方对比与合并工具」选择 VS Code / Beyond Compare / Meld 或自定义命令模板。");
            return;
        }

        var win = OpenTwoFilesDiffWindow(leftFilePath, rightFilePath);
        if (owner is not null) win.Show(owner);
        else win.Show();
    }

    public static async Task<bool> TryLaunchPreferredExternalDiffFromCliAsync(CliLaunchOptions options)
    {
        if (options.Command != GuiCommandKind.Diff)
            return false;

        AppRuntime.Instance.Config.ReloadIfChangedOnDisk();
        var cfg = AppRuntime.Instance.Config.Current;
        if (!cfg.PreferExternalDiffTool)
            return false;

        if (options.Paths.Count >= 2 && File.Exists(options.Paths[0]) && File.Exists(options.Paths[1]))
        {
            if (!ExternalDiffLauncher.HasDiffRule(cfg, options.Paths[1]))
                return false;
            return ExternalDiffLauncher.TryLaunchDiff(
                cfg,
                options.Paths[1],
                options.Paths[0],
                options.Paths[1],
                $"{Path.GetFileName(options.Paths[0])} ({options.Paths[0]})",
                $"{Path.GetFileName(options.Paths[1])} ({options.Paths[1]})");
        }

        if (options.Paths.Count != 1)
            return false;

        var target = options.PrimaryPath;
        if (Directory.Exists(target) || !ExternalDiffLauncher.HasDiffRule(cfg, target))
            return false;

        return await TryLaunchExternalDiffForPathAsync(target, options.Revision, options.Revision2);
    }

    public static Window OpenSmartDiffWindow(string pathOrUrl, string? leftRev = null, string? rightRev = null)
    {
        return DiffMergeEngine.SniffModality(pathOrUrl) switch
        {
            DetectedFileModality.Image => new ImageDiffWindow(pathOrUrl, leftRev, rightRev),
            DetectedFileModality.Spreadsheet => new TableDiffWindow(pathOrUrl, leftRev, rightRev),
            DetectedFileModality.Binary => new BinaryHexDiffWindow(pathOrUrl, leftRev, rightRev),
            _ => DiffMergeWindow.CreateForPathDiff(pathOrUrl, leftRev, rightRev)
        };
    }

    /// <summary>
    /// Opens diff using the user's configured external third-party tool when enabled (FR-08-03),
    /// automatically exporting BASE / historical revisions to temp files while keeping WORKING file live-editable.
    /// Falls back cleanly to built-in AvaloniaEdit / ImageDiff / TableDiff if no rule matches or launch fails.
    /// </summary>
    public static async Task OpenOrLaunchDiffAsync(
        Window? owner,
        string pathOrUrl,
        string? leftRev = null,
        string? rightRev = null,
        bool forceExternal = false)
    {
        AppRuntime.Instance.Config.ReloadIfChangedOnDisk();
        var cfg = AppRuntime.Instance.Config.Current;
        bool isLocalDirectory = Directory.Exists(pathOrUrl);
        bool useExternal = !isLocalDirectory &&
                           (forceExternal || cfg.PreferExternalDiffTool) &&
                           ExternalDiffLauncher.HasDiffRule(cfg, pathOrUrl);

        if (useExternal)
        {
            var launched = await TryLaunchExternalDiffForPathAsync(pathOrUrl, leftRev, rightRev);
            if (launched) return;

            if (forceExternal && owner is not null)
            {
                await UiKit.ShowInfoAsync(owner, "外部工具启动失败",
                    "无法启动已配置的外部对比工具，请检查「控制中心 -> 偏好设置 -> 外部第三方对比与合并工具」中的程序路径或命令模板。");
                return;
            }
        }
        else if (forceExternal && owner is not null)
        {
            await UiKit.ShowInfoAsync(owner, "尚未配置外部对比工具",
                "请先前往「控制中心 -> 偏好设置 -> 外部第三方对比与合并工具」选择 VS Code / Beyond Compare / Meld 或自定义命令模板。");
            return;
        }

        var win = OpenSmartDiffWindow(pathOrUrl, leftRev, rightRev);
        if (owner is not null) win.Show(owner);
        else win.Show();
    }

    private static async Task<bool> TryLaunchExternalDiffForPathAsync(string pathOrUrl, string? leftRev, string? rightRev)
    {
        try
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "CrossSvn_ExtDiff");
            Directory.CreateDirectory(tempDir);
            var safeName = Path.GetFileName(Uri.UnescapeDataString(pathOrUrl));
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "file.txt";
            var token = Guid.NewGuid().ToString("N")[..8];

            string baseFile;
            string mineFile;
            string baseTitle;
            string mineTitle;

            if (string.IsNullOrEmpty(leftRev) && string.IsNullOrEmpty(rightRev))
            {
                baseFile = Path.Combine(tempDir, $"{token}_BASE_{safeName}");
                if (SvnClientService.TryResolveLocalWcPristineFilePath(pathOrUrl, out var pristine, out var noBase))
                {
                    if (!noBase && !string.IsNullOrEmpty(pristine) && File.Exists(pristine))
                        File.Copy(pristine, baseFile, overwrite: true);
                    else
                        await File.WriteAllTextAsync(baseFile, string.Empty);
                }
                else
                {
                    var (ok, _) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, "BASE", baseFile, "BASE");
                    if (!ok) await File.WriteAllTextAsync(baseFile, string.Empty);
                }

                // Point directly to live working file so edits in Beyond Compare / VS Code save straight to WC!
                mineFile = File.Exists(pathOrUrl) ? pathOrUrl : Path.Combine(tempDir, $"{token}_WORKING_{safeName}");
                if (!File.Exists(mineFile)) await File.WriteAllTextAsync(mineFile, string.Empty);
                baseTitle = $"{safeName} (BASE)";
                mineTitle = $"{safeName} (Working Copy)";
            }
            else
            {
                var r1 = leftRev ?? "PREV";
                var r2 = rightRev ?? "HEAD";
                var peg = string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) ? "BASE" : r2;

                baseFile = Path.Combine(tempDir, $"{token}_r{r1}_{safeName}");
                var (ok1, _) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, r1, baseFile, peg);
                if (!ok1) await File.WriteAllTextAsync(baseFile, string.Empty);

                if (string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) && File.Exists(pathOrUrl))
                {
                    mineFile = pathOrUrl;
                }
                else
                {
                    mineFile = Path.Combine(tempDir, $"{token}_r{r2}_{safeName}");
                    var (ok2, _) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, r2, mineFile, peg);
                    if (!ok2) await File.WriteAllTextAsync(mineFile, string.Empty);
                }

                baseTitle = $"{safeName} (r{r1})";
                mineTitle = $"{safeName} (r{r2})";
            }

            return ExternalDiffLauncher.TryLaunchDiff(
                AppRuntime.Instance.Config.Current,
                pathOrUrl,
                baseFile,
                mineFile,
                baseTitle,
                mineTitle);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// High-contrast theme-aware semantic colors & reusable UI helpers supporting Light & Dark themes (NFR #5).
/// </summary>
public static class UiKit
{
    public static IBrush ThemeBrush(string resourceKey, string fallbackHex = "#64748B")
    {
        var app = Application.Current;
        if (app is not null && app.TryFindResource(resourceKey, app.ActualThemeVariant, out var val) && val is IBrush brush)
            return brush;
        return SolidColorBrush.Parse(fallbackHex);
    }

    public static string StatusBrushKey(SvnItemStatus status) => status switch
    {
        SvnItemStatus.Conflicted => "DangerTextBrush",
        SvnItemStatus.Modified or SvnItemStatus.Replaced => "AccentRevBrush",
        SvnItemStatus.Added => "SuccessTextBrush",
        SvnItemStatus.Deleted or SvnItemStatus.Missing => "WarnTextBrush",
        SvnItemStatus.Unversioned or SvnItemStatus.Ignored => "UnversionedTextBrush",
        SvnItemStatus.Normal => "PrimaryTextBrush",
        _ => "PrimaryTextBrush"
    };

    /// <summary>
    /// Orders versioned files first, followed by unversioned files, and ignored files last.
    /// </summary>
    public static int StatusSortRank(SvnItemStatus status) => status switch
    {
        SvnItemStatus.Unversioned => 1,
        SvnItemStatus.Ignored => 2,
        _ => 0
    };

    public static void ApplyStatusForeground(TextBlock tb, SvnItemStatus status)
    {
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(StatusBrushKey(status));
    }

    public static (string FgKey, string BgKey, string BorderKey) StatusBadgePalette(SvnItemStatus status) => status switch
    {
        SvnItemStatus.Conflicted => ("DangerTextBrush", "StatusDangerBgBrush", "StatusDangerBorderBrush"),
        SvnItemStatus.Modified or SvnItemStatus.Replaced => ("AccentRevBrush", "StatusAccentBgBrush", "StatusAccentBorderBrush"),
        SvnItemStatus.Added => ("SuccessTextBrush", "StatusSuccessBgBrush", "StatusSuccessBorderBrush"),
        SvnItemStatus.Deleted or SvnItemStatus.Missing => ("WarnTextBrush", "StatusWarnBgBrush", "StatusWarnBorderBrush"),
        SvnItemStatus.Unversioned or SvnItemStatus.Ignored => ("UnversionedTextBrush", "StatusMutedBgBrush", "StatusMutedBorderBrush"),
        _ => ("PrimaryTextBrush", "StatusMutedBgBrush", "StatusMutedBorderBrush")
    };

    public static (string FgKey, string BgKey, string BorderKey) ActionBadgePalette(string? svnAction, bool isConflictOrError = false, bool isRelated = true)
    {
        if (!isRelated)
            return ("MutedTextBrush", "StatusMutedBgBrush", "StatusMutedBorderBrush");
        if (isConflictOrError)
            return ("DangerTextBrush", "StatusDangerBgBrush", "StatusDangerBorderBrush");

        return svnAction switch
        {
            "A" or "Added" or "added" or "Merged" or "已增加" or "已合并" => ("SuccessTextBrush", "StatusSuccessBgBrush", "StatusSuccessBorderBrush"),
            "D" or "Deleted" or "deleted" or "Deleting" or "已删除" => ("DangerTextBrush", "StatusDangerBgBrush", "StatusDangerBorderBrush"),
            "R" or "Replaced" or "replaced" or "已替换" => ("WarnTextBrush", "StatusWarnBgBrush", "StatusWarnBorderBrush"),
            _ => ("AccentRevBrush", "StatusAccentBgBrush", "StatusAccentBorderBrush")
        };
    }

    public static Border CreateStatusBadge(string text, string fgKey, string bgKey, string borderKey, double fontSize = 11)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(fgKey);

        var pill = new Border
        {
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5, 0.5),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = label
        };
        pill[!Border.BackgroundProperty] = new DynamicResourceExtension(bgKey);
        pill[!Border.BorderBrushProperty] = new DynamicResourceExtension(borderKey);
        return pill;
    }

    public static Border CreateStatusBadge(SvnItemStatus status, string? customText = null)
    {
        var (fg, bg, bd) = StatusBadgePalette(status);
        return CreateStatusBadge(customText ?? status.ToString(), fg, bg, bd);
    }

    public static Border CreateActionBadge(string? svnAction, string? customText = null, bool isConflictOrError = false, bool isRelated = true)
    {
        var (fg, bg, bd) = ActionBadgePalette(svnAction, isConflictOrError, isRelated);
        return CreateStatusBadge(customText ?? (svnAction ?? string.Empty), fg, bg, bd);
    }

    public static Control CreateFileTypeIcon(string path, bool isDirectory = false, double size = 15)
        => FileTypeIconProvider.CreateIconControl(path, isDirectory, size);

    public static TextBlock CreateStatusPathText(string displayPath, string fgBrushKey, double fontSize = 12.5, bool semiBold = false)
    {
        var tb = new TextBlock
        {
            Text = displayPath,
            FontSize = fontSize,
            FontWeight = semiBold ? FontWeight.SemiBold : FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(fgBrushKey);
        return tb;
    }

    public static DockPanel CreateIconPathPanel(
        string displayPath,
        string fgBrushKey,
        string iconLookupPath,
        bool isDirectory,
        double fontSize = 12.5,
        bool semiBold = false,
        double opacity = 1.0)
    {
        var panel = new DockPanel
        {
            LastChildFill = true,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = opacity
        };
        var icon = CreateFileTypeIcon(iconLookupPath, isDirectory);
        DockPanel.SetDock(icon, Dock.Left);
        panel.Children.Add(icon);
        panel.Children.Add(CreateStatusPathText(displayPath, fgBrushKey, fontSize, semiBold));
        return panel;
    }

    public static IBrush StatusBrush(SvnItemStatus status) => status switch
    {
        SvnItemStatus.Conflicted => ThemeBrush("DangerTextBrush", "#B91C1C"),
        SvnItemStatus.Modified or SvnItemStatus.Replaced => ThemeBrush("AccentRevBrush", "#1D4ED8"),
        SvnItemStatus.Added => ThemeBrush("SuccessTextBrush", "#15803D"),
        SvnItemStatus.Deleted or SvnItemStatus.Missing => ThemeBrush("WarnTextBrush", "#B45309"),
        SvnItemStatus.Unversioned or SvnItemStatus.Ignored => ThemeBrush("UnversionedTextBrush", "#64748B"),
        SvnItemStatus.Normal => ThemeBrush("PrimaryTextBrush", "#111827"),
        _ => ThemeBrush("PrimaryTextBrush", "#111827")
    };

    /// <summary>
    /// Promotes <paramref name="nextWindow"/> to <c>desktop.MainWindow</c> if <paramref name="closingWindow"/> currently holds it,
    /// shows <paramref name="nextWindow"/> as an independent top-level window (never owned by <paramref name="closingWindow"/>),
    /// and then safely closes <paramref name="closingWindow"/> without triggering premature process shutdown!
    /// </summary>
    public static void ShowStandaloneAndClose(Window nextWindow, Window closingWindow)
    {
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop &&
            ReferenceEquals(desktop.MainWindow, closingWindow))
        {
            desktop.MainWindow = nextWindow;
        }
        nextWindow.Show();
        closingWindow.Close();
    }

    public static Button MakePrimaryButton(string text, EventHandler<Avalonia.Interactivity.RoutedEventArgs> onClick)
    {
        var btn = new Button
        {
            Content = text,
            Classes = { "tsvn-primary" },
            Padding = new Thickness(12, 2),
            MinWidth = 78,
            CornerRadius = new CornerRadius(1)
        };
        btn.Click += onClick;
        return btn;
    }

    public static Button MakeButton(string text, EventHandler<Avalonia.Interactivity.RoutedEventArgs> onClick)
    {
        var btn = new Button
        {
            Content = text,
            Padding = new Thickness(10, 2),
            CornerRadius = new CornerRadius(1)
        };
        btn.Click += onClick;
        return btn;
    }

    public static Button MakeLinkButton(string text, EventHandler<Avalonia.Interactivity.RoutedEventArgs> onClick, bool bold = true)
    {
        var btn = new Button
        {
            Content = text,
            Classes = { "tsvn-link" },
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            FontSize = 12
        };
        btn.Click += onClick;
        return btn;
    }

    /// <summary>
    /// Classic TortoiseSVN / Win32 GroupBox with a crisp 1px border and inset top-left caption.
    /// </summary>
    public static Grid MakeGroupBox(string header, Control child, Thickness? padding = null, Thickness? margin = null)
    {
        var frame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1),
            Margin = new Thickness(0, 8, 0, 0),
            Padding = padding ?? new Thickness(8, 12, 8, 8),
            Child = child
        };
        frame[!Border.BorderBrushProperty] = new DynamicResourceExtension("GroupBoxBorderBrush");

        var titleBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(4, 0),
            Child = new TextBlock
            {
                Text = header,
                FontSize = 12,
                FontWeight = FontWeight.Normal
            }
        };
        titleBadge[!Border.BackgroundProperty] = new DynamicResourceExtension("DialogBgBrush");

        return new Grid
        {
            Margin = margin ?? default,
            Children = { frame, titleBadge }
        };
    }

    public static Border MakeCard(Control child, Thickness? padding = null, Thickness? margin = null)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1),
            Padding = padding ?? new Thickness(8),
            Margin = margin ?? default,
            Child = child
        };
        border[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBgBrush");
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardBorderBrush");
        return border;
    }

    public static Border MakeSectionBorder(Control child, Thickness? padding = null, Thickness? margin = null)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            Padding = padding ?? default,
            Margin = margin ?? default,
            Child = child
        };
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardBorderBrush");
        return border;
    }

    public static Border MakeBanner(string text, BannerTone tone = BannerTone.Info)
    {
        var (bgKey, borderKey, fgKey) = tone switch
        {
            BannerTone.Warning => ("WarnBannerBgBrush", "WarnBannerBorderBrush", "WarnBannerFgBrush"),
            BannerTone.Success => ("SuccessBannerBgBrush", "SuccessBannerBorderBrush", "SuccessBannerFgBrush"),
            _ => ("InfoBannerBgBrush", "InfoBannerBorderBrush", "InfoBannerFgBrush")
        };

        var tb = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(fgKey);

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1),
            Padding = new Thickness(8, 4),
            Child = tb
        };
        border[!Border.BackgroundProperty] = new DynamicResourceExtension(bgKey);
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension(borderKey);
        return border;
    }

    public static async Task<string?> PromptTextAsync(Window owner, string title, string label, string defaultValue = "")
    {
        var tcs = new TaskCompletionSource<string?>();
        var tb = new TextBox { Text = defaultValue, Width = 420, Margin = new Thickness(0, 8, 0, 14) };

        var dlg = new Window
        {
            Title = title,
            Width = 470,
            Height = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var okBtn = MakePrimaryButton("确定", (_, _) =>
        {
            tcs.TrySetResult(tb.Text);
            dlg.Close();
        });
        var cancelBtn = MakeButton("取消", (_, _) =>
        {
            tcs.TrySetResult(null);
            dlg.Close();
        });

        dlg.Closed += (_, _) => tcs.TrySetResult(null);

        dlg.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock { Text = label, FontWeight = FontWeight.Medium },
                tb,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelBtn, okBtn }
                }
            }
        };

        await dlg.ShowDialog(owner);
        return await tcs.Task;
    }

    public static async Task<bool> ConfirmAsync(
        Window owner,
        string title,
        string message,
        string confirmText = "确定",
        string cancelText = "取消")
    {
        var tcs = new TaskCompletionSource<bool>();
        var dlg = new Window
        {
            Title = title,
            Width = 480,
            Height = 210,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var okBtn = MakePrimaryButton(confirmText, (_, _) =>
        {
            tcs.TrySetResult(true);
            dlg.Close();
        });
        var cancelBtn = MakeButton(cancelText, (_, _) =>
        {
            tcs.TrySetResult(false);
            dlg.Close();
        });

        dlg.Closed += (_, _) => tcs.TrySetResult(false);

        dlg.Content = new DockPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { okBtn, cancelBtn },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new ScrollViewer
                {
                    Margin = new Thickness(0, 0, 0, 12),
                    Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
                }
            }
        };

        await dlg.ShowDialog(owner);
        return await tcs.Task;
    }

    public static void OpenFileDefault(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) return;

        if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(fullPath) { UseShellExecute = true });
        }
        else if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX))
        {
            var psi = new System.Diagnostics.ProcessStartInfo("open") { UseShellExecute = false };
            psi.ArgumentList.Add(fullPath);
            System.Diagnostics.Process.Start(psi);
        }
        else
        {
            var psi = new System.Diagnostics.ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(fullPath);
            System.Diagnostics.Process.Start(psi);
        }
    }

    public static async Task OpenFileWithDialogAsync(Window owner, string fullPath)
    {
        if (!File.Exists(fullPath)) return;

        if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("rundll32.exe")
            {
                Arguments = $"shell32.dll,OpenAs_RunDLL {Path.GetFullPath(fullPath)}",
                UseShellExecute = false
            });
            return;
        }

        var picked = await owner.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "选择用于打开该文件的应用程序"
        });
        if (picked.Count == 0) return;

        var appPath = picked[0].Path.LocalPath;
        if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX) &&
            appPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            var psi = new System.Diagnostics.ProcessStartInfo("open") { UseShellExecute = false };
            psi.ArgumentList.Add("-a");
            psi.ArgumentList.Add(appPath);
            psi.ArgumentList.Add(fullPath);
            System.Diagnostics.Process.Start(psi);
        }
        else
        {
            var psi = new System.Diagnostics.ProcessStartInfo(appPath) { UseShellExecute = false };
            psi.ArgumentList.Add(fullPath);
            System.Diagnostics.Process.Start(psi);
        }
    }

    public static void RevealInFileExplorer(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        bool exists = File.Exists(normalized) || Directory.Exists(normalized);

        string? existingDir = Directory.Exists(normalized) ? normalized : Path.GetDirectoryName(normalized);
        while (!string.IsNullOrEmpty(existingDir) && !Directory.Exists(existingDir))
            existingDir = Path.GetDirectoryName(existingDir);

        if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
        {
            if (exists)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
                {
                    Arguments = $"/select,\"{normalized}\"",
                    UseShellExecute = false
                });
            }
            else if (!string.IsNullOrEmpty(existingDir))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(existingDir) { UseShellExecute = true });
            }
        }
        else if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX))
        {
            var psi = new System.Diagnostics.ProcessStartInfo("open") { UseShellExecute = false };
            if (exists)
            {
                psi.ArgumentList.Add("-R");
                psi.ArgumentList.Add(normalized);
            }
            else if (!string.IsNullOrEmpty(existingDir))
            {
                psi.ArgumentList.Add(existingDir);
            }
            else return;
            System.Diagnostics.Process.Start(psi);
        }
        else if (!string.IsNullOrEmpty(existingDir))
        {
            var psi = new System.Diagnostics.ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(existingDir);
            System.Diagnostics.Process.Start(psi);
        }
    }

    public static async Task ShowInfoAsync(Window owner, string title, string message)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 480,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var closeBtn = MakePrimaryButton("知道了", (_, _) => dlg.Close());
        dlg.Content = new DockPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { closeBtn },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new ScrollViewer
                {
                    Margin = new Thickness(0, 0, 0, 12),
                    Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
                }
            }
        };
        await dlg.ShowDialog(owner);
        return;
    }

    public static async Task<(bool Confirmed, bool OptionChecked)> ConfirmWithOptionAsync(
        Window owner,
        string title,
        string message,
        string optionLabel,
        bool defaultOptionChecked = false,
        string confirmText = "确定",
        string cancelText = "取消")
    {
        var tcs = new TaskCompletionSource<(bool, bool)>();
        var optCheck = new CheckBox
        {
            Content = optionLabel,
            IsChecked = defaultOptionChecked,
            Margin = new Thickness(0, 8, 0, 10)
        };

        var dlg = new Window
        {
            Title = title,
            Width = 500,
            Height = 240,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var okBtn = MakePrimaryButton(confirmText, (_, _) =>
        {
            tcs.TrySetResult((true, optCheck.IsChecked == true));
            dlg.Close();
        });
        var cancelBtn = MakeButton(cancelText, (_, _) =>
        {
            tcs.TrySetResult((false, false));
            dlg.Close();
        });
        dlg.Closed += (_, _) => tcs.TrySetResult((false, false));

        dlg.Content = new DockPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        optCheck,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Spacing = 8,
                            Children = { okBtn, cancelBtn }
                        }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new ScrollViewer
                {
                    Margin = new Thickness(0, 0, 0, 6),
                    Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
                }
            }
        };

        await dlg.ShowDialog(owner);
        return await tcs.Task;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    /// <summary>
    /// Configures a ListBox for multi-selection (Shift/Ctrl/Ctrl+A) and Spacebar batch checkbox toggling.
    /// </summary>
    public static void EnableBatchCheckListBox<TRow>(ListBox listBox, Action? onCheckedChanged = null)
        where TRow : class, IBatchCheckableRow
    {
        listBox.SelectionMode = SelectionMode.Multiple;
        listBox.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Space || listBox.SelectedItems is null) return;
            var eligible = listBox.SelectedItems.OfType<TRow>().Where(r => r.CanBatchCheck).ToList();
            if (eligible.Count == 0) return;

            bool targetState = eligible.Any(r => !r.IsChecked);
            foreach (var r in eligible)
                r.IsChecked = targetState;

            onCheckedChanged?.Invoke();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Creates a CheckBox bound to <typeparamref name="TRow"/> where checking/unchecking one item inside a multi-selection
    /// automatically checks/unchecks ALL selected items in <paramref name="listBox"/> while preserving the multi-selection.
    /// </summary>
    public static CheckBox CreateBatchCheckBox<TRow>(
        ListBox listBox,
        TRow row,
        Action? onCheckedChanged = null,
        object? content = null)
        where TRow : class, IBatchCheckableRow
    {
        var cb = new CheckBox
        {
            IsChecked = row.IsChecked,
            IsEnabled = row.CanBatchCheck,
            Content = content,
            MinHeight = 14,
            Height = 16,
            MinWidth = 14,
            Padding = new Thickness(content is null ? 0 : 4, 0, 0, 0),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        bool syncingFromModel = false;
        PropertyChangedEventHandler propHandler = (_, args) =>
        {
            if (args.PropertyName == nameof(IBatchCheckableRow.IsChecked))
            {
                syncingFromModel = true;
                try { cb.IsChecked = row.IsChecked; }
                finally { syncingFromModel = false; }
            }
        };

        cb.AttachedToVisualTree += (_, _) =>
        {
            syncingFromModel = true;
            try { cb.IsChecked = row.IsChecked; }
            finally { syncingFromModel = false; }
            row.PropertyChanged -= propHandler;
            row.PropertyChanged += propHandler;
        };
        cb.DetachedFromVisualTree += (_, _) => row.PropertyChanged -= propHandler;

        List<TRow>? capturedMultiSelection = null;
        cb.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(cb).Properties.IsLeftButtonPressed && listBox.SelectedItems is { Count: > 1 } sel)
            {
                var typed = sel.OfType<TRow>().ToList();
                capturedMultiSelection = (typed.Count > 1 && typed.Contains(row)) ? typed : null;
            }
            else
            {
                capturedMultiSelection = null;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        cb.Click += (_, _) =>
        {
            if (syncingFromModel) return;
            bool targetState = cb.IsChecked == true;
            row.IsChecked = targetState;

            var batch = capturedMultiSelection;
            capturedMultiSelection = null;

            if (batch is null && listBox.SelectedItems is { Count: > 1 } currentSel)
            {
                var typed = currentSel.OfType<TRow>().ToList();
                if (typed.Count > 1 && typed.Contains(row))
                    batch = typed;
            }

            if (batch is { Count: > 1 })
            {
                foreach (var peer in batch)
                {
                    if (peer.CanBatchCheck)
                        peer.IsChecked = targetState;
                }

                // Keep all rows in the multi-selection highlighted so the user can toggle them again effortlessly
                if (listBox.SelectedItems is not null)
                {
                    var currentSet = listBox.SelectedItems.OfType<TRow>().ToHashSet();
                    if (currentSet.Count != batch.Count || !batch.All(currentSet.Contains))
                    {
                        listBox.SelectedItems.Clear();
                        foreach (var peer in batch)
                            listBox.SelectedItems.Add(peer);
                    }
                }
            }
            else
            {
                listBox.SelectedItem = row;
            }

            onCheckedChanged?.Invoke();
        };

        return cb;
    }
}
