using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

public enum ConflictPromptAction
{
    CancelRemaining,
    Postpone,
    Resolved
}

public sealed record ConflictPromptOutcome(
    ConflictPromptAction Action,
    ConflictResolutionAccept? AppliedAccept = null,
    bool ApplyToAllRemaining = false);

/// <summary>
/// TortoiseSVN-style Interactive Conflict Resolution Command-Link Dialog (`Text.lua - 编辑文本冲突 - CrossSVN`):
/// Presents all 8 standard conflict actions (`Postpone`, `Accept base`, `Accept incoming`, `Reject incoming`,
/// `Accept incoming for conflicts`, `Reject conflicts`, `Mark as resolved`, and `编辑` 3-way editor),
/// with optional "apply to remaining conflicts" batch support.
/// </summary>
public sealed class ConflictPromptWindow : Window
{
    private readonly SvnConflictItem _item;
    private readonly int _currentIndex;
    private readonly int _totalCount;
    private bool _editorWasLaunched;
    private Button? _markResolvedBtn;
    private TextBlock? _markResolvedSubText;
    private readonly CheckBox _applyAllCheck;

    public ConflictPromptWindow(SvnConflictItem item, int currentIndex = 1, int totalCount = 1)
    {
        _item = item;
        _currentIndex = currentIndex;
        _totalCount = totalCount;

        var fileName = Path.GetFileName(item.FullPath);
        if (string.IsNullOrEmpty(fileName)) fileName = item.FullPath;

        string kindLabel = item.Kind switch
        {
            ConflictKind.Binary => "编辑二进制冲突",
            ConflictKind.Tree => "编辑目录树冲突",
            ConflictKind.Property => "编辑属性冲突",
            _ => "编辑文本冲突"
        };

        string opNoun = string.Equals(item.ConflictOperation, "update", StringComparison.OrdinalIgnoreCase) ? "更新"
            : string.Equals(item.ConflictOperation, "switch", StringComparison.OrdinalIgnoreCase) ? "切换分支"
            : "合并";

        Title = $"{fileName} - {kindLabel} - CrossSVN";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        MinWidth = 480;
        MaxHeight = 760;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var mainHeading = new TextBlock
        {
            Text = $"{opNoun}在文件 {fileName} 中发现的冲突",
            FontSize = 15.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = UiKit.ThemeBrush("AccentRevBrush", "#003399"),
            TextWrapping = TextWrapping.Wrap
        };

        var pathSubtitle = new TextBlock
        {
            Text = item.FullPath,
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 2),
            TextWrapping = TextWrapping.Wrap
        };

        var metaParts = new List<string>();
        if (_totalCount > 1)
            metaParts.Add($"冲突进度: 第 {_currentIndex} / {_totalCount} 个文件");
        if (!string.IsNullOrEmpty(item.RemoteAuthor) || item.RemoteRevision.HasValue)
            metaParts.Add($"传入来源: {item.RemoteAuthor ?? "未知"} (r{item.RemoteRevision})");
        if (item.Kind == ConflictKind.Tree && !string.IsNullOrEmpty(item.TreeConflictDescription))
            metaParts.Add(item.TreeConflictDescription);

        var metaInfo = new TextBlock
        {
            Text = string.Join("  |  ", metaParts),
            FontSize = 11.5,
            Foreground = UiKit.ThemeBrush("MutedTextBrush", "#555555"),
            IsVisible = metaParts.Count > 0,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };

        _applyAllCheck = new CheckBox
        {
            Content = $"对后续剩余 {_totalCount - _currentIndex} 个冲突文件应用相同选择",
            IsChecked = false,
            IsVisible = _totalCount > _currentIndex
        };

        var actionsStack = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 6) };

        // 1. Postpone
        actionsStack.Children.Add(MakeCommandLinkButton(
            title: "Postpone（稍后处理）",
            subtitle: "跳过此冲突并保持未解决状态，稍后在工作副本中手动处理 (Skip this conflict and leave it unresolved)",
            onClick: () => Close(new ConflictPromptOutcome(ConflictPromptAction.Postpone, null, _applyAllCheck.IsChecked == true))));

        // 2. Accept base (applicable to Text & Binary file conflicts)
        if (item.Kind is ConflictKind.Text or ConflictKind.Binary)
        {
            actionsStack.Children.Add(MakeCommandLinkButton(
                title: "Accept base（采用基准版本）",
                subtitle: "丢弃此文件的本地修改和传入修改，恢复为合并前基准版本（原本地修改自动备份至废纸篓）",
                onClick: async () => await ExecuteResolveAndCloseAsync(ConflictResolutionAccept.Base)));
        }

        // 3. Accept incoming (theirs-full)
        if (item.Kind is not ConflictKind.Tree)
        {
            actionsStack.Children.Add(MakeCommandLinkButton(
                title: "Accept incoming（全部采用传入版本）",
                subtitle: "整个文件直接采用传入版本，覆盖本地修改（原本地文件自动备份至废纸篓）",
                onClick: async () => await ExecuteResolveAndCloseAsync(ConflictResolutionAccept.TheirsFull)));
        }

        // 4. Reject incoming (mine-full)
        if (item.Kind is not ConflictKind.Tree)
        {
            actionsStack.Children.Add(MakeCommandLinkButton(
                title: "Reject incoming（拒绝传入修改 / 保留本地版本）",
                subtitle: "拒绝此文件的所有传入修改，完整保留当前工作副本中的本地版本",
                onClick: async () => await ExecuteResolveAndCloseAsync(ConflictResolutionAccept.MineFull)));
        }

        // 5 & 6. Block-level conflict choices (for Text conflicts)
        if (item.Kind == ConflictKind.Text)
        {
            actionsStack.Children.Add(MakeCommandLinkButton(
                title: "Accept incoming for conflicts（仅冲突处采用传入修改）",
                subtitle: "非冲突区域正常合并双方改动，仅在发生冲突的代码块处采用传入版本 (theirs-conflict)",
                onClick: async () => await ExecuteResolveAndCloseAsync(ConflictResolutionAccept.TheirsConflict)));

            actionsStack.Children.Add(MakeCommandLinkButton(
                title: "Reject conflicts（仅冲突处保留本地修改）",
                subtitle: "非冲突区域正常合并传入改动，仅在发生冲突的代码块处保留本地版本 (mine-conflict)",
                onClick: async () => await ExecuteResolveAndCloseAsync(ConflictResolutionAccept.MineConflict)));
        }

        // 7. Mark as resolved (working)
        _markResolvedBtn = MakeCommandLinkButton(
            title: "Mark as resolved（标记为已解决）",
            subtitle: "按工作副本中该文件当前的实际内容直接标记为冲突已解决 (Accept the file as it appears in the working copy)",
            onClick: async () => await ExecuteResolveAndCloseAsync(ConflictResolutionAccept.Working, allowBatch: false),
            subtitleBlock: out _markResolvedSubText);
        actionsStack.Children.Add(_markResolvedBtn);

        // 8. Edit conflicts
        if (item.Kind == ConflictKind.Text)
        {
            actionsStack.Children.Add(MakeCommandLinkButton(
                title: "编辑（编辑文本冲突）",
                subtitle: "打开三方冲突合并器逐处解决文本冲突（若已启用外部合并工具则优先调用外部工具，否则打开内置三方合并器）",
                onClick: async () => await LaunchConflictEditorAsync()));
        }
        else if (item.Kind == ConflictKind.Binary && item.IsImageAsset && !string.IsNullOrEmpty(item.TheirsFile))
        {
            actionsStack.Children.Add(MakeCommandLinkButton(
                title: "对比图片差异（查看冲突图像）",
                subtitle: "打开内置双栏/洋葱皮图像对比器直观查看本地图片与传入图片的像素差异",
                onClick: () =>
                {
                    _editorWasLaunched = true;
                    RefreshMarkResolvedState();
                    new ImageDiffWindow(item.FullPath).Show(this);
                }));
        }

        RefreshMarkResolvedState();
        Activated += (_, _) => RefreshMarkResolvedState();

        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close(new ConflictPromptOutcome(ConflictPromptAction.CancelRemaining)));
        cancelBtn.MinWidth = 82;

        var bottomBar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children =
                {
                    _applyAllCheck,
                    new Border { Child = cancelBtn, [Grid.ColumnProperty] = 1 }
                }
            }
        };
        bottomBar[!Border.BorderBrushProperty] = new DynamicResourceExtension("GroupBoxBorderBrush");
        bottomBar[!Border.BackgroundProperty] = new DynamicResourceExtension("DialogBgBrush");

        var whiteBody = new Border
        {
            Padding = new Thickness(18, 14, 18, 10),
            Child = new StackPanel
            {
                Children =
                {
                    mainHeading,
                    pathSubtitle,
                    metaInfo,
                    actionsStack
                }
            }
        };
        whiteBody[!Border.BackgroundProperty] = new DynamicResourceExtension("InputBgBrush");

        Content = new DockPanel
        {
            Children =
            {
                new Panel { Children = { bottomBar }, [DockPanel.DockProperty] = Dock.Bottom },
                new ScrollViewer
                {
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    Content = whiteBody
                }
            }
        };
    }

    private void RefreshMarkResolvedState()
    {
        if (_markResolvedBtn is null || _markResolvedSubText is null)
            return;

        if (_item.Kind != ConflictKind.Text)
        {
            _markResolvedBtn.IsEnabled = true;
            _markResolvedBtn.Opacity = 1.0;
            return;
        }

        bool hasMarkers = false;
        try
        {
            if (File.Exists(_item.FullPath))
            {
                var content = CrossSvn.Core.Engine.SvnClientService.ReadTextSmartEncoding(_item.FullPath);
                hasMarkers = content.Contains("<<<<<<<", StringComparison.Ordinal) &&
                             content.Contains(">>>>>>>", StringComparison.Ordinal);
            }
        }
        catch
        {
            // Ignore transient lock
        }

        bool canMark = _editorWasLaunched || !hasMarkers;
        _markResolvedBtn.IsEnabled = canMark;
        _markResolvedBtn.Opacity = canMark ? 1.0 : 0.52;
        _markResolvedSubText.Text = canMark
            ? "按工作副本中该文件当前的实际内容直接标记为冲突已解决"
            : "当前文件内仍含未处理的 <<<<<<< 冲突标记（点击下方「编辑」解决后即可启用）";
    }

    private async Task ExecuteResolveAndCloseAsync(ConflictResolutionAccept accept, bool allowBatch = true)
    {
        if (accept == ConflictResolutionAccept.Working && _item.Kind == ConflictKind.Text && File.Exists(_item.FullPath))
        {
            var text = CrossSvn.Core.Engine.SvnClientService.ReadTextSmartEncoding(_item.FullPath);
            if (text.Contains("<<<<<<<", StringComparison.Ordinal))
            {
                await UiKit.ShowInfoAsync(this, "文件中仍存在冲突标记",
                    "检测到工作副本文件中仍然包含 `<<<<<<<` 冲突分隔符，请先在编辑器中清理并保存后再点击「Mark as resolved」。");
                return;
            }
        }

        var res = await AppRuntime.Instance.Svn.ResolveConflictAsync(_item, accept, backupDiscardedToTrash: true);
        if (!res.IsSuccess)
        {
            await UiKit.ShowInfoAsync(this, "解决冲突失败", res.StandardError);
            return;
        }

        Close(new ConflictPromptOutcome(
            ConflictPromptAction.Resolved,
            accept,
            allowBatch && _applyAllCheck.IsChecked == true));
    }

    private async Task LaunchConflictEditorAsync()
    {
        _editorWasLaunched = true;
        RefreshMarkResolvedState();

        AppRuntime.Instance.Config.ReloadIfChangedOnDisk();
        var cfg = AppRuntime.Instance.Config.Current;
        if (cfg.PreferExternalDiffTool &&
            !string.IsNullOrEmpty(_item.BaseFile) &&
            !string.IsNullOrEmpty(_item.MineFile) &&
            !string.IsNullOrEmpty(_item.TheirsFile) &&
            ExternalDiffLauncher.TryLaunchMerge(cfg, _item.FullPath, _item.BaseFile, _item.MineFile, _item.TheirsFile))
        {
            return;
        }

        var mergeWin = DiffMergeWindow.CreateForConflictMerge(_item);
        bool resolvedInsideEditor = false;
        mergeWin.ConflictResolved += () => resolvedInsideEditor = true;
        await mergeWin.ShowDialog(this);

        if (resolvedInsideEditor)
        {
            Close(new ConflictPromptOutcome(ConflictPromptAction.Resolved, ConflictResolutionAccept.Working, false));
        }
        else
        {
            RefreshMarkResolvedState();
        }
    }

    private static Button MakeCommandLinkButton(string title, string subtitle, Func<Task> onClick)
        => MakeCommandLinkButton(title, subtitle, new Action(() => { _ = onClick(); }), out _);

    private static Button MakeCommandLinkButton(string title, string subtitle, Action onClick)
        => MakeCommandLinkButton(title, subtitle, onClick, out _);

    private static Button MakeCommandLinkButton(string title, string subtitle, Func<Task> onClick, out TextBlock subtitleBlock)
        => MakeCommandLinkButton(title, subtitle, new Action(() => { _ = onClick(); }), out subtitleBlock);

    private static Button MakeCommandLinkButton(string title, string subtitle, Action onClick, out TextBlock subtitleBlock)
    {
        var arrow = new TextBlock
        {
            Text = "➔",
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = UiKit.ThemeBrush("AccentRevBrush", "#005A9E"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 8, 0)
        };

        var titleTb = new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = UiKit.ThemeBrush("AccentRevBrush", "#0044AA"),
            TextWrapping = TextWrapping.Wrap
        };

        subtitleBlock = new TextBlock
        {
            Text = subtitle,
            FontSize = 11.5,
            Foreground = UiKit.ThemeBrush("AccentRevBrush", "#005A9E"),
            Opacity = 0.85,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };

        var dock = new DockPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        DockPanel.SetDock(arrow, Dock.Left);
        dock.Children.Add(arrow);
        dock.Children.Add(new StackPanel
        {
            Children = { titleTb, subtitleBlock }
        });

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(10, 7),
            Content = dock
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /// <summary>
    /// Prompts the user sequentially across all unresolved conflicts under <paramref name="targetPath"/>.
    /// Returns true if ALL conflicts under <paramref name="targetPath"/> were resolved.
    /// </summary>
    public static async Task<bool> PromptAllConflictsAsync(Window owner, string targetPath)
    {
        var conflicts = (await AppRuntime.Instance.Svn.GetConflictsAsync(targetPath)).ToList();
        if (conflicts.Count == 0)
            return true;

        ConflictResolutionAccept? batchAccept = null;
        bool batchPostpone = false;

        for (int i = 0; i < conflicts.Count; i++)
        {
            var current = conflicts[i];
            if (batchPostpone)
                continue;

            if (batchAccept.HasValue)
            {
                await AppRuntime.Instance.Svn.ResolveConflictAsync(current, batchAccept.Value, backupDiscardedToTrash: true);
                continue;
            }

            var dlg = new ConflictPromptWindow(current, currentIndex: i + 1, totalCount: conflicts.Count);
            var outcome = await dlg.ShowDialog<ConflictPromptOutcome?>(owner);

            if (outcome is null || outcome.Action == ConflictPromptAction.CancelRemaining)
                break;

            if (outcome.Action == ConflictPromptAction.Postpone)
            {
                if (outcome.ApplyToAllRemaining)
                    batchPostpone = true;
                continue;
            }

            if (outcome.Action == ConflictPromptAction.Resolved && outcome.ApplyToAllRemaining && outcome.AppliedAccept.HasValue)
            {
                batchAccept = outcome.AppliedAccept.Value;
            }
        }

        var remaining = await AppRuntime.Instance.Svn.GetConflictsAsync(targetPath);
        return remaining.Count == 0;
    }
}
