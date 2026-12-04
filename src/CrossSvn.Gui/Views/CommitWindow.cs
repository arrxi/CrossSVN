using System.Collections.ObjectModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Enhanced Commit & Check for Modifications Window (FR-03-01, FR-03-03, FR-03-04).
/// Includes virtualized status list, remote repository preview (`svn status -u`),
/// `tsvn:logminsize` & `tsvn:logtemplate`, `bugtraq:` Issue ID box, recent 20 messages,
/// and cross-platform pre-commit lint (junk filter, Switched warning, `.sh` CRLF / executable auto-fix).
/// </summary>
public sealed class CommitWindow : Window
{
    public sealed class SelectableStatusRow : BatchCheckableRowBase
    {
        public required SvnStatusEntry Entry { get; init; }
        public bool RestoreAfterCommit { get; set; }
        public string? PreCommitSnapshotFile { get; set; }
    }

    private readonly string _workingCopyPath;
    private readonly bool _checkModsOnly;
    private readonly ObservableCollection<SelectableStatusRow> _visibleRows = [];
    private List<SelectableStatusRow> _allRows = [];
    private bool _hasLoadedOnce;
    private TsvnFolderRules _folderRules = new();
    private string _repoUuid = string.Empty;
    private string _wcRootPath = string.Empty;
    private readonly HashSet<string> _extraDroppedPaths = new(StringComparer.OrdinalIgnoreCase);
    private Point? _dragStartPoint;
    private SelectableStatusRow? _dragPressedRow;
    private bool _isPointerDownForDrag;
    private bool _isDraggingOut;

    private readonly TextEditor _messageBox;
    private CompletionWindow? _completionWindow;
    private readonly TextBlock _repoUrlLabel;
    private readonly TextBox _bugIdBox;
    private readonly StackPanel _bugPanel;
    private readonly TextBlock _charCountLabel;
    private readonly TextBox _filterBox;
    private readonly CheckBox _showUnversionedCheck;
    private readonly CheckBox _showIgnoredCheck;
    private readonly StackPanel _warningsContainer;
    private readonly Button _commitBtn;
    private readonly TextBlock _summaryFooter;

    public CommitWindow(string workingCopyPath, bool checkModsOnly = false)
    {
        _workingCopyPath = Path.GetFullPath(workingCopyPath);
        _checkModsOnly = checkModsOnly;

        Title = checkModsOnly
            ? $"{_workingCopyPath} - 检查修改 - CrossSVN"
            : $"{_workingCopyPath} - 提交 - CrossSVN";
        Width = 840;
        Height = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _repoUrlLabel = new TextBlock
        {
            Text = _workingCopyPath,
            FontWeight = FontWeight.Bold,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _messageBox = CodeEditorKit.CreateEditor("commit.md", isReadOnly: false, showLineNumbers: false, enableSearchPanel: false, wordWrap: true);
        _messageBox.Height = 94;
        _messageBox.FontSize = 12;
        _messageBox.Options.HighlightCurrentLine = false;
        _messageBox.TextChanged += (_, _) => ValidateCommitReady();
        _messageBox.TextArea.TextEntered += (_, e) =>
        {
            if (e.Text == "@")
                ShowFileNameCompletionPopup(removeTriggerChar: true);
        };
        _messageBox.TextArea.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Space && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                ShowFileNameCompletionPopup(removeTriggerChar: false);
                e.Handled = true;
            }
        };

        _bugIdBox = new TextBox { Width = 150, Watermark = "例如: PROJ-1024" };
        _bugPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            IsVisible = false,
            Children =
            {
                new TextBlock { Text = "Bug-ID:", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold },
                _bugIdBox
            }
        };

        _charCountLabel = new TextBlock { FontSize = 11, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center };

        var recentCombo = new ComboBox
        {
            ItemsSource = AppRuntime.Instance.Config.Current.RecentCommitMessages,
            PlaceholderText = "最近信息(R)",
            Width = 220
        };
        recentCombo.SelectionChanged += (_, _) =>
        {
            if (recentCombo.SelectedItem is string msg)
                _messageBox.Text = msg;
        };

        _filterBox = new TextBox { Width = 145, Watermark = "过滤文件名/后缀..." };
        _filterBox.TextChanged += (_, _) => ApplyFilter();

        _showUnversionedCheck = new CheckBox { Content = "显示无版本控制的文件(U)", IsChecked = true };
        _showUnversionedCheck.IsCheckedChanged += async (_, _) => await ReloadStatusAsync(checkRemote: false);

        _showIgnoredCheck = new CheckBox { Content = "显示忽略项", IsChecked = false };
        _showIgnoredCheck.IsCheckedChanged += async (_, _) => await ReloadStatusAsync(checkRemote: false);

        var checkRemoteBtn = UiKit.MakeButton("检查远端仓库", async (_, _) => await ReloadStatusAsync(checkRemote: true));
        var refreshBtn = UiKit.MakeButton("刷新", async (_, _) => await ReloadStatusAsync(checkRemote: false));

        var selAllLink = UiKit.MakeLinkButton("全部(A)", (_, _) => SetAllSelection(true));
        var selNoneLink = UiKit.MakeLinkButton("无(N)", (_, _) => SetAllSelection(false));
        var selUnverLink = UiKit.MakeLinkButton("无版本控制", (_, _) => SetSelectionByPredicate(r => r.Entry.ItemStatus == SvnItemStatus.Unversioned));
        var selVerLink = UiKit.MakeLinkButton("已经版本控制", (_, _) => SetSelectionByPredicate(r => r.Entry.ItemStatus != SvnItemStatus.Unversioned && r.Entry.ItemStatus != SvnItemStatus.Ignored));
        var selAddedLink = UiKit.MakeLinkButton("已增加", (_, _) => SetSelectionByPredicate(r => r.Entry.ItemStatus == SvnItemStatus.Added), bold: false);
        var selDeletedLink = UiKit.MakeLinkButton("已删除", (_, _) => SetSelectionByPredicate(r => r.Entry.ItemStatus is SvnItemStatus.Deleted or SvnItemStatus.Missing), bold: false);
        var selModifiedLink = UiKit.MakeLinkButton("已修改", (_, _) => SetSelectionByPredicate(r => r.Entry.ItemStatus is SvnItemStatus.Modified or SvnItemStatus.Replaced), bold: false);

        _warningsContainer = new StackPanel { Spacing = 4, Margin = new Thickness(0, 2) };

        var listHeaderGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,120"),
            Margin = new Thickness(8, 5)
        };
        AddHeader(listHeaderGrid, 0, "路径");
        AddHeader(listHeaderGrid, 1, "状态");

        var listHeaderBar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = listHeaderGrid
        };
        listHeaderBar[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("ListHeaderBgBrush");
        listHeaderBar[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("ListHeaderBorderBrush");

        ListBox? listBox = null;
        listBox = new ListBox
        {
            ItemsSource = _visibleRows,
            SelectionMode = SelectionMode.Multiple,
            ItemTemplate = new FuncDataTemplate<SelectableStatusRow>((row, _) =>
            {
                if (row is null) return new Panel();
                var grid = new Grid
                {
                    Background = Brushes.Transparent,
                    ColumnDefinitions = new ColumnDefinitions("*,120"),
                    Margin = new Thickness(2, 0)
                };

                var cb = UiKit.CreateBatchCheckBox(listBox!, row, ValidateCommitReady);
                bool isDir = row.Entry.IsMacOsPackage || Directory.Exists(row.Entry.FullPath);
                var fileIcon = UiKit.CreateFileTypeIcon(row.Entry.FullPath, isDir);
                var displayPath = row.Entry.IsMacOsPackage ? $"📦 {row.Entry.RelativePath}" : row.Entry.RelativePath;
                var pathTxt = UiKit.CreateStatusPathText(
                    displayPath,
                    UiKit.StatusBrushKey(row.Entry.ItemStatus),
                    fontSize: 12.5,
                    semiBold: row.Entry.ItemStatus == SvnItemStatus.Conflicted);
                ToolTip.SetTip(pathTxt, row.Entry.FullPath);

                var pathCell = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 8, 0) };
                DockPanel.SetDock(cb, Dock.Left);
                DockPanel.SetDock(fileIcon, Dock.Left);
                pathCell.Children.Add(cb);
                pathCell.Children.Add(fileIcon);
                pathCell.Children.Add(pathTxt);
                grid.Children.Add(pathCell);

                var statusBadge = UiKit.CreateStatusBadge(row.Entry.ItemStatus);
                Grid.SetColumn(statusBadge, 1);
                grid.Children.Add(statusBadge);

                grid.ContextRequested += (_, _) => EnsureRowSelectedOnRightClick(listBox!, row);
                grid.ContextMenu = BuildRowContextMenu(listBox, row);

                return grid;
            })
        };

        UiKit.EnableBatchCheckListBox<SelectableStatusRow>(listBox, ValidateCommitReady);
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);
        listBox.DoubleTapped += async (_, _) =>
        {
            if (listBox.SelectedItem is SelectableStatusRow row &&
                (File.Exists(row.Entry.FullPath) || Directory.Exists(row.Entry.FullPath)))
            {
                await DialogRouter.OpenOrLaunchDiffAsync(this, row.Entry.FullPath);
            }
        };

        _summaryFooter = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        _commitBtn = UiKit.MakePrimaryButton("确定(O)", (_, _) => ExecuteCommit());
        _commitBtn.IsVisible = !_checkModsOnly;

        var showLogBtn = UiKit.MakeButton("显示日志(G)", (_, _) => new LogWindow(_workingCopyPath).Show(this));
        var openShelveBtn = UiKit.MakeButton("搁置...", (_, _) =>
        {
            var win = new ShelveWindow(_workingCopyPath);
            win.Closed += async (_, _) => await ReloadStatusAsync(false);
            win.Show(this);
        });
        var openRevertBtn = UiKit.MakeButton("还原...", (_, _) => new RevertWindow(_workingCopyPath).Show(this));
        var openResolveBtn = UiKit.MakeButton("冲突解决...", (_, _) => new ResolveWindow(_workingCopyPath).Show(this));
        var closeBtn = UiKit.MakeButton("取消", (_, _) => Close());
        closeBtn.MinWidth = 76;

        var root = new DockPanel { Margin = new Thickness(10) };

        // TortoiseSVN Top Target URL Header
        var topTargetPanel = new StackPanel
        {
            Spacing = 1,
            Margin = new Thickness(0, 0, 0, 4),
            Children =
            {
                new TextBlock { Text = _checkModsOnly ? "检查目标:" : "提交至:", FontSize = 12 },
                _repoUrlLabel
            }
        };
        DockPanel.SetDock(topTargetPanel, Dock.Top);
        root.Children.Add(topTargetPanel);

        if (!_checkModsOnly)
        {
            var msgContent = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
                        Children =
                        {
                            recentCombo,
                            new StackPanel { Margin = new Thickness(8, 0, 0, 0), Children = { _bugPanel }, [Grid.ColumnProperty] = 1 },
                            new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { _charCountLabel }, [Grid.ColumnProperty] = 2 }
                        }
                    },
                    UiKit.MakeSectionBorder(_messageBox)
                }
            };
            var msgGroup = UiKit.MakeGroupBox("信息:", msgContent, margin: new Thickness(0, 0, 0, 6));
            DockPanel.SetDock(msgGroup, Dock.Top);
            root.Children.Add(msgGroup);
        }

        // Bottom Button Bar (TortoiseSVN style: auxiliary left, Show Log + OK + Cancel right)
        var bottomButtons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { openShelveBtn, openRevertBtn, openResolveBtn }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { showLogBtn, _commitBtn, closeBtn },
                    [Grid.ColumnProperty] = 1
                }
            }
        };
        DockPanel.SetDock(bottomButtons, Dock.Bottom);
        root.Children.Add(bottomButtons);

        // TortoiseSVN Options + Summary Footer row under the changes group
        var optionsFooterRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 12,
                    Children = { _showUnversionedCheck, _showIgnoredCheck }
                },
                new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { _summaryFooter },
                    [Grid.ColumnProperty] = 1
                }
            }
        };
        DockPanel.SetDock(optionsFooterRow, Dock.Bottom);
        root.Children.Add(optionsFooterRow);

        // Changes GroupBox (TortoiseSVN "变更列表 (双击文件查看差异):")
        var quickSelectBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 4),
            Children =
            {
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = "选中:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) },
                        selAllLink,
                        selNoneLink,
                        selUnverLink,
                        selVerLink,
                        selAddedLink,
                        selDeletedLink,
                        selModifiedLink
                    }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children = { _filterBox, checkRemoteBtn, refreshBtn },
                    [Grid.ColumnProperty] = 1
                }
            }
        };

        var listFrameInner = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(listHeaderBar, Dock.Top);
        listFrameInner.Children.Add(listHeaderBar);
        listFrameInner.Children.Add(listBox);
        var listFrame = UiKit.MakeSectionBorder(listFrameInner);

        WireFileListDragAndDrop(listBox, listFrame);

        var changesDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(quickSelectBar, Dock.Top);
        changesDock.Children.Add(quickSelectBar);
        DockPanel.SetDock(_warningsContainer, Dock.Top);
        changesDock.Children.Add(_warningsContainer);
        changesDock.Children.Add(listFrame);

        var changesGroup = UiKit.MakeGroupBox("变更列表 (双击查看差异，支持拖入/拖出文件):", changesDock);
        root.Children.Add(changesGroup);
        Content = root;

        Opened += async (_, _) =>
        {
            var info = await AppRuntime.Instance.Svn.GetInfoAsync(_workingCopyPath);
            if (info is not null)
            {
                if (!string.IsNullOrEmpty(info.Url))
                    _repoUrlLabel.Text = info.Url;
                _repoUuid = info.RepositoryUuid;
                _wcRootPath = !string.IsNullOrEmpty(info.WorkingCopyRoot)
                    ? Path.GetFullPath(info.WorkingCopyRoot)
                    : Path.GetFullPath(_workingCopyPath);
            }

            _folderRules = await AppRuntime.Instance.Svn.GetFolderRulesAsync(_workingCopyPath);
            if (!string.IsNullOrEmpty(_folderRules.LogTemplate) && string.IsNullOrEmpty(_messageBox.Text))
                _messageBox.Text = _folderRules.LogTemplate;
            if (!string.IsNullOrEmpty(_folderRules.BugtraqMessage) || !string.IsNullOrEmpty(_folderRules.BugtraqUrl))
                _bugPanel.IsVisible = true;

            await ReloadStatusAsync(checkRemote: false);
        };
    }

    private async Task ReloadStatusAsync(bool checkRemote)
    {
        try
        {
            var scanned = await AppRuntime.Instance.Svn.GetStatusAsync(
                _workingCopyPath,
                includeUnversioned: _showUnversionedCheck.IsChecked == true,
                includeIgnored: _showIgnoredCheck.IsChecked == true,
                checkRemoteRepository: checkRemote);

            var entries = new List<SvnStatusEntry>(scanned);
            if (_extraDroppedPaths.Count > 0)
            {
                var seenPaths = new HashSet<string>(
                    entries.Select(e => Path.GetFullPath(e.FullPath)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var extraPath in _extraDroppedPaths.ToList())
                {
                    if (!File.Exists(extraPath) && !Directory.Exists(extraPath))
                    {
                        _extraDroppedPaths.Remove(extraPath);
                        continue;
                    }
                    if (seenPaths.Contains(extraPath))
                        continue;

                    var extraEntries = await AppRuntime.Instance.Svn.GetStatusAsync(
                        extraPath,
                        includeUnversioned: true,
                        includeIgnored: false,
                        checkRemoteRepository: checkRemote);

                    foreach (var ee in extraEntries)
                    {
                        var full = Path.GetFullPath(ee.FullPath);
                        if (seenPaths.Add(full))
                            entries.Add(NormalizeEntryRelativePath(ee));
                    }
                }
            }

            Dictionary<string, SelectableStatusRow>? prevByPath = null;
            if (_hasLoadedOnce)
            {
                prevByPath = new Dictionary<string, SelectableStatusRow>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in _allRows)
                {
                    var key = Path.GetFullPath(r.Entry.FullPath);
                    // On Windows, case-only renames or Missing+Unversioned pairs can emit two entries with the same
                    // case-insensitive path; keep the first (versioned) entry instead of throwing duplicate key errors.
                    prevByPath.TryAdd(key, r);
                }
            }

            _allRows = entries
                .Where(e => checkRemote
                    ? (e.ItemStatus != SvnItemStatus.Normal || e.PropsStatus != SvnItemStatus.None || e.HasRemoteChange || e.IsSwitched)
                    : (e.ItemStatus != SvnItemStatus.Normal || e.PropsStatus != SvnItemStatus.None || e.IsSwitched))
                .OrderBy(e => UiKit.StatusSortRank(e.ItemStatus))
                .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
                .Select(e =>
                {
                    bool defaultCheck = !e.IsSystemJunk &&
                                        !string.Equals(e.Changelist, "ignore-on-commit", StringComparison.OrdinalIgnoreCase) &&
                                        e.ItemStatus is SvnItemStatus.Modified or SvnItemStatus.Added or SvnItemStatus.Deleted or SvnItemStatus.Replaced;

                    if (prevByPath is not null && prevByPath.TryGetValue(Path.GetFullPath(e.FullPath), out var prev))
                    {
                        bool becameAdded = prev.Entry.ItemStatus is SvnItemStatus.Unversioned or SvnItemStatus.Ignored &&
                                           e.ItemStatus == SvnItemStatus.Added;
                        bool becameUnversioned = prev.Entry.ItemStatus == SvnItemStatus.Added &&
                                                 e.ItemStatus is SvnItemStatus.Unversioned or SvnItemStatus.Ignored;

                        bool checkState = becameAdded
                            ? !e.IsSystemJunk
                            : (becameUnversioned ? false : prev.IsChecked);

                        return new SelectableStatusRow
                        {
                            Entry = e,
                            IsChecked = checkState,
                            RestoreAfterCommit = prev.RestoreAfterCommit,
                            PreCommitSnapshotFile = prev.PreCommitSnapshotFile
                        };
                    }

                    return new SelectableStatusRow
                    {
                        Entry = e,
                        IsChecked = defaultCheck
                    };
                })
                .ToList();

            _hasLoadedOnce = true;

            RenderPreCommitLint(entries);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "状态扫描失败", ex.Message);
        }
    }

    private void RenderPreCommitLint(IReadOnlyList<SvnStatusEntry> entries)
    {
        _warningsContainer.Children.Clear();
        var warnings = PreCommitLintService.Inspect(entries);
        foreach (var w in warnings.Take(3))
        {
            var panel = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            panel.Children.Add(UiKit.MakeBanner(w.Message, BannerTone.Warning));
            if (w.CanAutoFix)
            {
                var fixBtn = UiKit.MakeButton("一键修复", async (_, _) =>
                {
                    if (w.Code == "SCRIPT_CRLF")
                        PreCommitLintService.ConvertCrLfToLf(w.FilePath);
                    else if (w.Code == "SCRIPT_EXEC_PROP")
                    {
                        await AppRuntime.Instance.Svn.AddAsync([w.FilePath], _workingCopyPath);
                        await AppRuntime.Instance.Svn.SetPropertyAsync(w.FilePath, "svn:executable", "*");
                    }
                    await ReloadStatusAsync(false);
                });
                fixBtn.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(fixBtn, 1);
                panel.Children.Add(fixBtn);
            }
            _warningsContainer.Children.Add(panel);
        }
    }

    private void ApplyFilter()
    {
        var q = _filterBox.Text?.Trim() ?? string.Empty;
        _visibleRows.Clear();
        foreach (var r in _allRows)
        {
            if (string.IsNullOrEmpty(q) ||
                r.Entry.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Entry.Extension.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _visibleRows.Add(r);
            }
        }
        ValidateCommitReady();
    }

    private void SetAllSelection(bool selected)
    {
        foreach (var row in _visibleRows)
        {
            if (selected && row.Entry.IsSystemJunk) continue;
            row.IsChecked = selected;
        }
        ValidateCommitReady();
    }

    private void SetSelectionByPredicate(Func<SelectableStatusRow, bool> predicate)
    {
        foreach (var row in _visibleRows)
            row.IsChecked = predicate(row) && !row.Entry.IsSystemJunk;
        ValidateCommitReady();
    }

    private void ValidateCommitReady()
    {
        int selectedCount = _allRows.Count(r => r.IsChecked);
        bool anyConflict = _allRows.Any(r => r.IsChecked && r.Entry.HasAnyConflict);
        int msgLen = (_messageBox.Text ?? string.Empty).Trim().Length;
        int minRequired = _folderRules.LogMinSize;

        _charCountLabel.Text = minRequired > 0
            ? $"字数: {msgLen}/{minRequired}（输入 @ 或 Ctrl+Space 补全文件名）"
            : $"字数: {msgLen}（输入 @ 或 Ctrl+Space 补全文件名）";

        _summaryFooter.Text = $"选择了 {selectedCount} 个文件，共有 {_allRows.Count} 个文件";
        _commitBtn.IsEnabled = selectedCount > 0 && !anyConflict && msgLen >= minRequired;
    }

    private async void ExecuteCommit()
    {
        var selectedRows = _allRows.Where(r => r.IsChecked).ToList();
        var selected = selectedRows.Select(r => r.Entry).ToList();
        if (selected.Count == 0) return;

        var finalMessage = (_messageBox.Text ?? string.Empty).Trim();
        var bugId = (_bugIdBox.Text ?? string.Empty).Trim();

        if (_folderRules.BugtraqWarnIfNoIssue && string.IsNullOrEmpty(bugId))
        {
            await UiKit.ShowInfoAsync(this, "未填写工单号提醒", "当前仓库配置了 bugtraq:warnifnoissue，建议补充关联 Bug-ID / 工单号后再提交。");
        }

        if (!string.IsNullOrEmpty(bugId))
        {
            var pattern = !string.IsNullOrEmpty(_folderRules.BugtraqMessage)
                ? _folderRules.BugtraqMessage.Replace("%BUGID%", bugId)
                : $"Issue: {bugId}";
            finalMessage = $"{pattern}\n{finalMessage}".Trim();
        }

        // Capture `Restore after commit` snapshot pairs (FR-03-07)
        var restorePairs = selectedRows
            .Where(r => r.RestoreAfterCommit && !string.IsNullOrEmpty(r.PreCommitSnapshotFile) && File.Exists(r.PreCommitSnapshotFile))
            .Select(r => (TargetPath: r.Entry.FullPath, SnapshotPath: r.PreCommitSnapshotFile!))
            .ToList();

        var progWin = new ProgressWindow(
            $"提交 {selected.Count} 个变更项",
            _workingCopyPath,
            async (prog, ct) =>
            {
                var res = await AppRuntime.Instance.Svn.CommitAsync(selected, finalMessage, _workingCopyPath, prog, ct);
                if (res.IsSuccess && restorePairs.Count > 0)
                {
                    foreach (var (target, snap) in restorePairs)
                    {
                        try
                        {
                            File.Copy(snap, target, overwrite: true);
                            File.Delete(snap);
                        }
                        catch
                        {
                            // Keep snapshot in temp if target was locked
                        }
                    }
                }
                return res;
            });
        UiKit.ShowStandaloneAndClose(progWin, this);
    }

    private void ShowFileNameCompletionPopup(bool removeTriggerChar)
    {
        var candidates = _allRows
            .Select(r => r.Entry.RelativePath.Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0) return;

        _completionWindow = new CompletionWindow(_messageBox.TextArea);
        if (removeTriggerChar && _completionWindow.StartOffset > 0)
            _completionWindow.StartOffset -= 1;

        var data = _completionWindow.CompletionList.CompletionData;
        foreach (var path in candidates)
            data.Add(new FilePathCompletionData(Path.GetFileName(path), path));

        _completionWindow.Show();
        _completionWindow.Closed += (_, _) => _completionWindow = null;
    }

    private sealed class FilePathCompletionData(string fileName, string relativePath) : ICompletionData
    {
        public IImage? Image => null;
        public string Text => fileName;
        public object Content => $"{fileName}   ({relativePath})";
        public object Description => $"插入改动文件路径: {relativePath}";
        public double Priority => 0;

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        {
            textArea.Document.Replace(completionSegment, relativePath);
        }
    }

    public ContextMenu CreateContextMenuForRow(SelectableStatusRow row, ListBox? listBox = null)
        => BuildRowContextMenu(listBox, row);

    private static void EnsureRowSelectedOnRightClick(ListBox listBox, SelectableStatusRow row)
    {
        if (listBox.SelectedItems is null)
        {
            listBox.SelectedItem = row;
            return;
        }

        if (!listBox.SelectedItems.Contains(row))
        {
            listBox.SelectedItems.Clear();
            listBox.SelectedItems.Add(row);
        }
    }

    private static List<SelectableStatusRow> GetContextTargetRows(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        if (listBox?.SelectedItems is { Count: > 1 } sel)
        {
            var typed = sel.OfType<SelectableStatusRow>().ToList();
            if (typed.Contains(clickedRow))
                return typed;
        }

        if (listBox is not null)
            listBox.SelectedItem = clickedRow;

        return [clickedRow];
    }

    private ContextMenu BuildRowContextMenu(ListBox? listBox, SelectableStatusRow row)
    {
        var menu = new ContextMenu();
        menu.Opening += (_, _) =>
        {
            // Dynamically show/hide "对比所选两个文件" at the top of the menu whenever 2 files are multi-selected
            while (menu.Items.Count > 0 && menu.Items[0] is Control topCtrl && Equals(topCtrl.Tag, "TwoFilePairDiff"))
                menu.Items.RemoveAt(0);

            if (listBox?.SelectedItems is { Count: 2 } selTwo)
            {
                var pair = selTwo.OfType<SelectableStatusRow>().ToList();
                if (pair.Count == 2 &&
                    pair.Contains(row) &&
                    File.Exists(pair[0].Entry.FullPath) &&
                    File.Exists(pair[1].Entry.FullPath))
                {
                    var pLeft = pair[0].Entry.FullPath;
                    var pRight = pair[1].Entry.FullPath;
                    var pairItem = new MenuItem
                    {
                        Header = "对比所选两个文件",
                        Tag = "TwoFilePairDiff"
                    };
                    pairItem.Click += async (_, _) => await DialogRouter.OpenOrLaunchTwoFilesDiffAsync(this, pLeft, pRight);
                    var sep = new Separator { Tag = "TwoFilePairDiff" };
                    menu.Items.Insert(0, sep);
                    menu.Items.Insert(0, pairItem);
                }
            }
        };

        var fullPath = row.Entry.FullPath;
        bool isFileOnDisk = File.Exists(fullPath);
        bool existsOnDisk = isFileOnDisk || Directory.Exists(fullPath);
        bool canDiff = existsOnDisk || row.Entry.ItemStatus is SvnItemStatus.Deleted or SvnItemStatus.Missing;

        MenuItem MakeCompareWithBaseItem()
        {
            var item = new MenuItem { Header = "与基础版本比较", IsEnabled = canDiff };
            item.Click += async (_, _) => await DialogRouter.OpenOrLaunchDiffAsync(this, fullPath);
            return item;
        }

        MenuItem MakeOpenItem()
        {
            var item = new MenuItem { Header = "打开", IsEnabled = existsOnDisk };
            item.Click += (_, _) => UiKit.OpenFileDefault(fullPath);
            return item;
        }

        MenuItem MakeOpenWithItem()
        {
            var item = new MenuItem { Header = "打开方式", IsEnabled = isFileOnDisk };
            item.Click += async (_, _) => await UiKit.OpenFileWithDialogAsync(this, fullPath);
            return item;
        }

        MenuItem MakeExploreItem()
        {
            var item = new MenuItem { Header = "浏览" };
            item.Click += (_, _) => UiKit.RevealInFileExplorer(fullPath);
            return item;
        }

        MenuItem MakeExportItem()
        {
            var item = new MenuItem { Header = "导出" };
            item.Click += async (_, _) => await ExportRowsAsync(listBox, row);
            return item;
        }

        MenuItem MakeShelveItem()
        {
            var item = new MenuItem { Header = "贮藏" };
            item.Click += (_, _) => OpenShelveForRows(listBox, row);
            return item;
        }

        MenuItem MakeCreatePatchItem()
        {
            var item = new MenuItem { Header = "创建补丁" };
            item.Click += async (_, _) => await CreatePatchForRowsAsync(listBox, row);
            return item;
        }

        MenuItem MakeCopyToClipboardItem()
        {
            var item = new MenuItem { Header = "复制到剪贴板" };
            item.Click += async (_, _) => await CopyPathsToClipboardAsync(listBox, row);
            return item;
        }

        // 1. 没有经受版本控制的文件 (Unversioned / Ignored)
        if (row.Entry.ItemStatus is SvnItemStatus.Unversioned or SvnItemStatus.Ignored)
        {
            var deleteUnverItem = new MenuItem { Header = "删除", IsEnabled = existsOnDisk };
            deleteUnverItem.Click += async (_, _) => await DeleteUnversionedRowsAsync(listBox, row);

            var addItem = new MenuItem { Header = "加入" };
            addItem.Click += async (_, _) => await AddUnversionedRowsAsync(listBox, row);

            var ignoreItem = BuildAddToIgnoreSubmenu(listBox, row);

            menu.Items.Add(MakeOpenItem());
            menu.Items.Add(MakeOpenWithItem());
            menu.Items.Add(MakeExploreItem());
            menu.Items.Add(deleteUnverItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(addItem);
            menu.Items.Add(ignoreItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeCopyToClipboardItem());
            return menu;
        }

        // 2. 没有经受版本控制但是加入后的文件 (Added)
        if (row.Entry.ItemStatus == SvnItemStatus.Added)
        {
            var undoAddItem = new MenuItem { Header = "撤销添加" };
            undoAddItem.Click += async (_, _) => await UndoAddRowsAsync(listBox, row);

            menu.Items.Add(MakeCompareWithBaseItem());
            menu.Items.Add(new Separator());
            menu.Items.Add(undoAddItem);
            menu.Items.Add(MakeExportItem());
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeOpenItem());
            menu.Items.Add(MakeOpenWithItem());
            menu.Items.Add(MakeExploreItem());
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeShelveItem());
            menu.Items.Add(MakeCreatePatchItem());
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeCopyToClipboardItem());
            return menu;
        }

        // 3. 受到版本控制的文件 (Versioned)
        if (row.Entry.HasAnyConflict)
        {
            var resolveConflictItem = new MenuItem { Header = "编辑冲突" };
            resolveConflictItem.Click += async (_, _) =>
            {
                var ci = await AppRuntime.Instance.Svn.GetSingleConflictItemAsync(fullPath);
                if (ci is not null)
                {
                    var dlg = new ConflictPromptWindow(ci, 1, 1);
                    await dlg.ShowDialog<ConflictPromptOutcome?>(this);
                    await ReloadStatusAsync(false);
                }
            };
            menu.Items.Add(resolveConflictItem);
            menu.Items.Add(new Separator());
        }

        var revertItem = new MenuItem { Header = "SVN 还原" };
        revertItem.Click += async (_, _) => await RevertVersionedRowsAsync(listBox, row);

        var updateItem = new MenuItem { Header = "更新" };
        updateItem.Click += (_, _) => UpdateVersionedRows(listBox, row);

        var showLogItem = new MenuItem { Header = "显示日志" };
        showLogItem.Click += (_, _) => new LogWindow(fullPath).Show(this);

        var blameItem = new MenuItem { Header = "追溯", IsEnabled = !Directory.Exists(fullPath) };
        blameItem.Click += (_, _) => new BlameOptionsWindow(fullPath).Show(this);

        var deleteVerItem = new MenuItem { Header = "删除" };
        deleteVerItem.Click += async (_, _) => await DeleteVersionedRowsAsync(listBox, row);

        var getLockItem = new MenuItem { Header = "获取锁定", IsEnabled = !Directory.Exists(fullPath) };
        getLockItem.Click += (_, _) => OpenLockForRows(listBox, row);

        menu.Items.Add(MakeCompareWithBaseItem());
        menu.Items.Add(new Separator());
        menu.Items.Add(revertItem);
        menu.Items.Add(MakeExportItem());
        menu.Items.Add(updateItem);
        menu.Items.Add(showLogItem);
        menu.Items.Add(blameItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeOpenItem());
        menu.Items.Add(MakeOpenWithItem());
        menu.Items.Add(MakeExploreItem());
        menu.Items.Add(deleteVerItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(getLockItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeShelveItem());
        menu.Items.Add(MakeCreatePatchItem());
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCopyToClipboardItem());

        return menu;
    }

    private MenuItem BuildAddToIgnoreSubmenu(ListBox? listBox, SelectableStatusRow row)
    {
        var ignoreRoot = new MenuItem { Header = "增加到忽略列表" };
        var trimmed = row.Entry.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        var ext = Directory.Exists(trimmed) ? string.Empty : Path.GetExtension(trimmed);

        var byNameItem = new MenuItem { Header = name };
        byNameItem.Click += async (_, _) => await AddIgnoreForRowsAsync(GetContextTargetRows(listBox, row), byExtension: false, recursiveGlobal: false);
        ignoreRoot.Items.Add(byNameItem);

        if (!string.IsNullOrEmpty(ext))
        {
            var byExtItem = new MenuItem { Header = $"*{ext}" };
            byExtItem.Click += async (_, _) => await AddIgnoreForRowsAsync(GetContextTargetRows(listBox, row), byExtension: true, recursiveGlobal: false);
            ignoreRoot.Items.Add(byExtItem);
        }

        var byNameRecItem = new MenuItem { Header = $"{name} (递归)" };
        byNameRecItem.Click += async (_, _) => await AddIgnoreForRowsAsync(GetContextTargetRows(listBox, row), byExtension: false, recursiveGlobal: true);
        ignoreRoot.Items.Add(byNameRecItem);

        if (!string.IsNullOrEmpty(ext))
        {
            var byExtRecItem = new MenuItem { Header = $"*{ext} (递归)" };
            byExtRecItem.Click += async (_, _) => await AddIgnoreForRowsAsync(GetContextTargetRows(listBox, row), byExtension: true, recursiveGlobal: true);
            ignoreRoot.Items.Add(byExtRecItem);
        }

        return ignoreRoot;
    }

    private async Task RevertVersionedRowsAsync(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var targets = GetContextTargetRows(listBox, clickedRow)
            .Select(r => r.Entry)
            .Where(e => e.ItemStatus is not SvnItemStatus.Unversioned and not SvnItemStatus.Ignored)
            .ToList();
        if (targets.Count == 0) return;

        bool confirmed = await UiKit.ConfirmAsync(
            this,
            "SVN 还原",
            $"确定要将选中的 {targets.Count} 个项目还原至基础版本吗？\n（本地改动默认会先备份至回收站/安全恢复目录）");
        if (!confirmed) return;

        var (res, _) = await AppRuntime.Instance.Svn.SafeRevertAsync(
            targets,
            backupModifiedToTrash: AppRuntime.Instance.Config.Current.SafeRevertToTrash);
        if (!res.IsSuccess)
            await UiKit.ShowInfoAsync(this, "还原失败", res.StandardError);

        await ReloadStatusAsync(false);
    }

    private async Task UndoAddRowsAsync(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var targets = GetContextTargetRows(listBox, clickedRow)
            .Where(r => r.Entry.ItemStatus == SvnItemStatus.Added)
            .Select(r => r.Entry.FullPath)
            .ToList();
        if (targets.Count == 0)
            targets = [clickedRow.Entry.FullPath];

        var res = await AppRuntime.Instance.Svn.UndoAddAsync(targets, _workingCopyPath);
        if (!res.IsSuccess)
            await UiKit.ShowInfoAsync(this, "撤销添加失败", res.StandardError);

        await ReloadStatusAsync(false);
    }

    private async Task AddUnversionedRowsAsync(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var targets = GetContextTargetRows(listBox, clickedRow)
            .Where(r => r.Entry.ItemStatus is SvnItemStatus.Unversioned or SvnItemStatus.Ignored)
            .Select(r => r.Entry.FullPath)
            .ToList();
        if (targets.Count == 0)
            targets = [clickedRow.Entry.FullPath];

        var res = await AppRuntime.Instance.Svn.AddAsync(targets, _workingCopyPath);
        if (!res.IsSuccess)
            await UiKit.ShowInfoAsync(this, "加入版本控制失败", res.StandardError);

        await ReloadStatusAsync(false);
    }

    private async Task AddIgnoreForRowsAsync(IReadOnlyList<SelectableStatusRow> rows, bool byExtension, bool recursiveGlobal)
    {
        var unversionedPaths = _allRows
            .Where(r => r.Entry.ItemStatus == SvnItemStatus.Unversioned)
            .Select(r => Path.GetFullPath(r.Entry.FullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string? lastError = null;
        var appliedOps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in rows.Where(x => x.Entry.ItemStatus is SvnItemStatus.Unversioned or SvnItemStatus.Ignored))
        {
            var trimmed = Path.GetFullPath(r.Entry.FullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var dir = Path.GetDirectoryName(trimmed) ?? _workingCopyPath;
            string pattern;

            if (byExtension)
            {
                var ext = Directory.Exists(trimmed) ? string.Empty : Path.GetExtension(trimmed);
                pattern = !string.IsNullOrEmpty(ext) ? $"*{ext}" : Path.GetFileName(trimmed);
            }
            else
            {
                pattern = Path.GetFileName(trimmed);
            }

            // If immediate parent folder itself is an unversioned folder, walk up to the nearest versioned ancestor
            while (unversionedPaths.Contains(dir) &&
                   !string.Equals(dir, _workingCopyPath, StringComparison.OrdinalIgnoreCase))
            {
                if (!byExtension)
                    pattern = Path.GetFileName(dir);
                dir = Path.GetDirectoryName(dir) ?? _workingCopyPath;
            }

            var opKey = $"{dir}|{pattern}|{recursiveGlobal}";
            if (!appliedOps.Add(opKey)) continue;

            var res = await AppRuntime.Instance.Svn.AddIgnorePatternAsync(
                dir,
                pattern,
                recursive: false,
                useGlobalIgnoresProp: recursiveGlobal);
            if (!res.IsSuccess)
                lastError = res.StandardError;
        }

        if (!string.IsNullOrEmpty(lastError))
            await UiKit.ShowInfoAsync(this, "添加忽略项提示", lastError);

        await ReloadStatusAsync(false);
    }

    private async Task ExportRowsAsync(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var targets = GetContextTargetRows(listBox, clickedRow);
        if (targets.Count == 0) return;

        try
        {
            if (targets.Count == 1 && !Directory.Exists(targets[0].Entry.FullPath))
            {
                var srcPath = targets[0].Entry.FullPath;
                var saveFile = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "导出文件",
                    SuggestedFileName = Path.GetFileName(srcPath)
                });
                if (saveFile is null) return;

                var dstPath = saveFile.Path.LocalPath;
                Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);

                if (File.Exists(srcPath))
                {
                    await using var srcStream = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    await using var dstStream = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    await srcStream.CopyToAsync(dstStream);
                }
                else
                {
                    var (ok, err) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(srcPath, "BASE", dstPath, "BASE");
                    if (!ok)
                    {
                        await UiKit.ShowInfoAsync(this, "导出失败", err ?? "无法从工作副本基底导出该文件。");
                        return;
                    }
                }
                return;
            }

            var pickedFolders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择导出目标文件夹"
            });
            if (pickedFolders.Count == 0) return;

            var destRoot = pickedFolders[0].Path.LocalPath;
            foreach (var row in targets)
            {
                var src = row.Entry.FullPath;
                var rel = !string.IsNullOrEmpty(row.Entry.RelativePath)
                    ? row.Entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)
                    : Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var dst = targets.Count == 1 && Directory.Exists(src)
                    ? Path.Combine(destRoot, Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                    : Path.Combine(destRoot, rel);

                if (File.Exists(src))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    await using var srcStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    await using var dstStream = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
                    await srcStream.CopyToAsync(dstStream);
                }
                else if (Directory.Exists(src))
                {
                    CopyCleanDirectoryWithoutDotSvn(src, dst);
                }
                else
                {
                    await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(src, "BASE", dst, "BASE");
                }
            }
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "导出失败", ex.Message);
        }
    }

    private static void CopyCleanDirectoryWithoutDotSvn(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (name.Equals(".svn", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(destDir, name), overwrite: true);
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(sub);
            if (name.Equals(".svn", StringComparison.OrdinalIgnoreCase)) continue;
            CopyCleanDirectoryWithoutDotSvn(sub, Path.Combine(destDir, name));
        }
    }

    private void UpdateVersionedRows(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var paths = GetContextTargetRows(listBox, clickedRow)
            .Where(r => r.Entry.ItemStatus is not SvnItemStatus.Unversioned and not SvnItemStatus.Ignored and not SvnItemStatus.Added)
            .Select(r => r.Entry.FullPath)
            .ToList();
        if (paths.Count == 0)
            paths = [clickedRow.Entry.FullPath];

        var progWin = ProgressWindow.CreateForUpdate(paths, "HEAD");
        progWin.Closed += async (_, _) => await ReloadStatusAsync(false);
        progWin.Show(this);
    }

    private async Task DeleteVersionedRowsAsync(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var targets = GetContextTargetRows(listBox, clickedRow)
            .Where(r => r.Entry.ItemStatus is not SvnItemStatus.Unversioned and not SvnItemStatus.Ignored)
            .Select(r => r.Entry)
            .ToList();
        if (targets.Count == 0) return;

        var (confirmed, keepLocal) = await UiKit.ConfirmWithOptionAsync(
            this,
            "确认删除",
            $"确定要删除选中的 {targets.Count} 个受控项目吗？\n（默认会先移入系统回收站备份，并在 SVN 中标记删除）",
            "保留本地文件（仅退出版本控制 --keep-local）",
            defaultOptionChecked: false);
        if (!confirmed) return;

        if (!keepLocal)
        {
            foreach (var item in targets)
            {
                if (File.Exists(item.FullPath) || Directory.Exists(item.FullPath))
                    TrashService.BackupOrTrash(item.FullPath, keepSourceForSvnRevert: true);
            }
        }

        var paths = targets.Select(t => t.FullPath).ToList();
        var res = await AppRuntime.Instance.Svn.DeleteAsync(paths, keepLocal: keepLocal, _workingCopyPath);
        if (!res.IsSuccess)
            await UiKit.ShowInfoAsync(this, "删除失败", res.StandardError);

        await ReloadStatusAsync(false);
    }

    private async Task DeleteUnversionedRowsAsync(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var targets = GetContextTargetRows(listBox, clickedRow)
            .Where(r => r.Entry.ItemStatus is SvnItemStatus.Unversioned or SvnItemStatus.Ignored)
            .Select(r => r.Entry.FullPath)
            .ToList();
        if (targets.Count == 0) return;

        bool confirmed = await UiKit.ConfirmAsync(
            this,
            "确认删除",
            $"确定要将选中的 {targets.Count} 个未受控文件移入回收站删除吗？");
        if (!confirmed) return;

        foreach (var p in targets)
        {
            if (File.Exists(p) || Directory.Exists(p))
                TrashService.BackupOrTrash(p, keepSourceForSvnRevert: false);
        }

        await ReloadStatusAsync(false);
    }

    private void OpenLockForRows(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var entries = GetContextTargetRows(listBox, clickedRow)
            .Select(r => r.Entry)
            .Where(e => e.ItemStatus is not SvnItemStatus.Unversioned and not SvnItemStatus.Ignored and not SvnItemStatus.Added &&
                        !Directory.Exists(e.FullPath))
            .ToList();

        var lockWin = entries.Count > 1
            ? new LockWindow(_workingCopyPath, isUnlockMode: false, explicitEntries: entries)
            : new LockWindow(clickedRow.Entry.FullPath, isUnlockMode: false);
        lockWin.Closed += async (_, _) => await ReloadStatusAsync(false);
        lockWin.Show(this);
    }

    private void OpenShelveForRows(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var paths = GetContextTargetRows(listBox, clickedRow)
            .Select(r => r.Entry.FullPath)
            .ToList();
        var win = new ShelveWindow(_workingCopyPath, preselectedPaths: paths);
        win.Closed += async (_, _) => await ReloadStatusAsync(false);
        win.Show(this);
    }

    private async Task CreatePatchForRowsAsync(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        var paths = GetContextTargetRows(listBox, clickedRow)
            .Select(r => r.Entry.FullPath)
            .ToList();
        if (paths.Count == 0) return;

        var suggested = paths.Count == 1
            ? $"{Path.GetFileNameWithoutExtension(paths[0])}.patch"
            : $"changes_{DateTime.Now:yyyyMMdd_HHmm}.patch";

        var saveFile = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "创建补丁文件",
            DefaultExtension = "patch",
            SuggestedFileName = suggested,
            FileTypeChoices =
            [
                new FilePickerFileType("Unified Diff Patch (*.patch;*.diff)") { Patterns = ["*.patch", "*.diff"] },
                new FilePickerFileType("All Files (*.*)") { Patterns = ["*.*"] }
            ]
        });
        if (saveFile is null) return;

        var diff = await AppRuntime.Instance.Svn.Shelves.CreateUnifiedPatchAsync(_workingCopyPath, paths);
        await File.WriteAllTextAsync(saveFile.Path.LocalPath, diff, new UTF8Encoding(false));
    }

    private async Task CopyPathsToClipboardAsync(ListBox? listBox, SelectableStatusRow clickedRow)
    {
        if (Clipboard is null) return;
        var targets = GetContextTargetRows(listBox, clickedRow);
        var text = string.Join(Environment.NewLine, targets.Select(r => r.Entry.FullPath));
        await Clipboard.SetTextAsync(text);
    }

    private void WireFileListDragAndDrop(ListBox listBox, Border listFrame)
    {
        // 1. Drag OUT from CommitWindow's file list (into another CommitWindow, Explorer/Finder, or editor)
        listBox.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(listBox).Properties.IsLeftButtonPressed)
            {
                _dragStartPoint = null;
                _dragPressedRow = null;
                _isPointerDownForDrag = false;
                return;
            }

            if (e.Source is Visual src &&
                (src.FindAncestorOfType<CheckBox>() is not null ||
                 src.FindAncestorOfType<ScrollBar>() is not null))
            {
                _dragStartPoint = null;
                _dragPressedRow = null;
                _isPointerDownForDrag = false;
                return;
            }

            _dragStartPoint = e.GetPosition(listBox);
            _dragPressedRow = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>()?.DataContext as SelectableStatusRow;
            _isPointerDownForDrag = true;
        }, RoutingStrategies.Tunnel);

        listBox.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            _dragStartPoint = null;
            _dragPressedRow = null;
            _isPointerDownForDrag = false;
        }, RoutingStrategies.Tunnel);

        listBox.PointerMoved += async (_, e) =>
        {
            if (!_dragStartPoint.HasValue || !_isPointerDownForDrag || _isDraggingOut)
                return;

            if (!e.GetCurrentPoint(listBox).Properties.IsLeftButtonPressed)
            {
                _dragStartPoint = null;
                _dragPressedRow = null;
                _isPointerDownForDrag = false;
                return;
            }

            var pos = e.GetPosition(listBox);
            if (Math.Abs(pos.X - _dragStartPoint.Value.X) < 6 &&
                Math.Abs(pos.Y - _dragStartPoint.Value.Y) < 6)
            {
                return;
            }

            var selectedRows = listBox.SelectedItems?.OfType<SelectableStatusRow>().ToList() ?? [];
            if (_dragPressedRow is not null && !selectedRows.Contains(_dragPressedRow))
            {
                selectedRows = [_dragPressedRow];
            }
            else if (selectedRows.Count == 0 && _dragPressedRow is not null)
            {
                selectedRows.Add(_dragPressedRow);
            }

            var existingPaths = selectedRows
                .Select(r => Path.GetFullPath(r.Entry.FullPath))
                .Where(p => File.Exists(p) || Directory.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (existingPaths.Count == 0)
            {
                _dragStartPoint = null;
                _dragPressedRow = null;
                _isPointerDownForDrag = false;
                return;
            }

            _isDraggingOut = true;
            _dragStartPoint = null;
            _dragPressedRow = null;
            try
            {
                var storageItems = new List<IStorageItem>(existingPaths.Count);
                foreach (var p in existingPaths)
                {
                    if (Directory.Exists(p))
                    {
                        var folder = await StorageProvider.TryGetFolderFromPathAsync(p);
                        if (folder is not null) storageItems.Add(folder);
                    }
                    else if (File.Exists(p))
                    {
                        var file = await StorageProvider.TryGetFileFromPathAsync(p);
                        if (file is not null) storageItems.Add(file);
                    }
                }

                if (storageItems.Count == 0 || !_isPointerDownForDrag)
                    return;

                var data = new DataObject();
                data.Set(DataFormats.Files, storageItems);
                data.Set(DataFormats.Text, string.Join(Environment.NewLine, existingPaths));
                await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
            }
            catch
            {
                // Ignore platform drag cancellation errors
            }
            finally
            {
                _isDraggingOut = false;
                _isPointerDownForDrag = false;
            }
        };

        // 2. Drop INTO CommitWindow's file list (from Explorer/Finder or another CommitWindow)
        DragDrop.SetAllowDrop(listFrame, true);
        DragDrop.SetAllowDrop(listBox, true);

        void SetDropHighlight(bool active)
        {
            listFrame.BorderThickness = active ? new Thickness(2) : new Thickness(1);
            listFrame[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                active ? "WinPrimaryBorderBrush" : "CardBorderBrush");
        }

        listFrame.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            // Prevent dropping back onto the same CommitWindow that initiated the drag
            if (!_isDraggingOut && e.Data.Contains(DataFormats.Files))
            {
                e.DragEffects = DragDropEffects.Copy;
                SetDropHighlight(true);
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
                SetDropHighlight(false);
            }
            e.Handled = true;
        });

        listFrame.AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDropHighlight(false));

        listFrame.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            SetDropHighlight(false);
            e.Handled = true;

            if (_isDraggingOut)
                return;

            var files = e.Data.GetFiles();
            if (files is null) return;

            var localPaths = files
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Path.GetFullPath(p!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (localPaths.Count > 0)
                await HandleDroppedPathsAsync(localPaths, listBox);
        });
    }

    private async Task HandleDroppedPathsAsync(IReadOnlyList<string> droppedPaths, ListBox listBox)
    {
        int addedOrCheckedCount = 0;
        int autoAddedToSvnCount = 0;
        int skippedDiffRepo = 0;
        int skippedNotInWc = 0;
        int skippedClean = 0;
        string? firstHighlightedPath = null;

        try
        {
            var rowByFullPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _allRows.Count; i++)
                rowByFullPath.TryAdd(Path.GetFullPath(_allRows[i].Entry.FullPath), i);

            foreach (var rawPath in droppedPaths)
            {
                if (!File.Exists(rawPath) && !Directory.Exists(rawPath))
                    continue;

                var info = await TryGetNearestVersionedInfoAsync(rawPath);
                if (info is null)
                {
                    skippedNotInWc++;
                    continue;
                }

                if (!string.IsNullOrEmpty(_repoUuid) &&
                    !string.IsNullOrEmpty(info.RepositoryUuid) &&
                    !string.Equals(_repoUuid, info.RepositoryUuid, StringComparison.OrdinalIgnoreCase))
                {
                    skippedDiffRepo++;
                    continue;
                }

                var scanned = await AppRuntime.Instance.Svn.GetStatusAsync(rawPath, includeUnversioned: true, includeIgnored: false);

                // Automatically `svn add` dropped unversioned files/folders so they are ready to commit
                var unversionedPaths = scanned
                    .Where(e => e.ItemStatus == SvnItemStatus.Unversioned)
                    .Select(e => Path.GetFullPath(e.FullPath))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (unversionedPaths.Count == 0 && scanned.Count == 0 &&
                    !string.Equals(Path.GetFullPath(info.Path), rawPath, StringComparison.OrdinalIgnoreCase))
                {
                    // Single unversioned file inside a versioned folder when svn status returned empty
                    unversionedPaths.Add(rawPath);
                }

                if (unversionedPaths.Count > 0)
                {
                    var addWorkDir = Directory.Exists(info.Path)
                        ? info.Path
                        : (Path.GetDirectoryName(info.Path) ?? (Directory.Exists(_workingCopyPath) ? _workingCopyPath : Path.GetDirectoryName(_workingCopyPath) ?? _workingCopyPath));
                    var addRes = await AppRuntime.Instance.Svn.AddAsync(unversionedPaths, addWorkDir);
                    if (addRes.IsSuccess)
                    {
                        autoAddedToSvnCount += unversionedPaths.Count;
                        CrossSvn.Core.Ipc.ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(addWorkDir);
                        scanned = await AppRuntime.Instance.Svn.GetStatusAsync(rawPath, includeUnversioned: true, includeIgnored: false);
                    }
                }

                var actionable = scanned
                    .Where(e => e.ItemStatus != SvnItemStatus.Normal || e.PropsStatus != SvnItemStatus.None || e.IsSwitched)
                    .ToList();

                if (actionable.Count == 0)
                {
                    skippedClean++;
                    continue;
                }

                foreach (var entry in actionable)
                {
                    var normEntry = NormalizeEntryRelativePath(entry);
                    var full = Path.GetFullPath(normEntry.FullPath);
                    if (!IsPathUnderDirectory(full, _workingCopyPath))
                        _extraDroppedPaths.Add(full);

                    if (rowByFullPath.TryGetValue(full, out int existingIdx))
                    {
                        var existing = _allRows[existingIdx];
                        _allRows[existingIdx] = new SelectableStatusRow
                        {
                            Entry = normEntry,
                            IsChecked = true,
                            RestoreAfterCommit = existing.RestoreAfterCommit,
                            PreCommitSnapshotFile = existing.PreCommitSnapshotFile
                        };
                    }
                    else
                    {
                        rowByFullPath[full] = _allRows.Count;
                        _allRows.Add(new SelectableStatusRow
                        {
                            Entry = normEntry,
                            IsChecked = true
                        });
                    }

                    firstHighlightedPath ??= full;
                    addedOrCheckedCount++;
                }
            }

            if (addedOrCheckedCount > 0)
            {
                _allRows = _allRows
                    .OrderBy(r => UiKit.StatusSortRank(r.Entry.ItemStatus))
                    .ThenBy(r => r.Entry.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                ApplyFilter();

                if (firstHighlightedPath is not null)
                {
                    var targetRow = _visibleRows.FirstOrDefault(r =>
                        string.Equals(Path.GetFullPath(r.Entry.FullPath), firstHighlightedPath, StringComparison.OrdinalIgnoreCase));
                    if (targetRow is not null)
                    {
                        listBox.SelectedItem = targetRow;
                        listBox.ScrollIntoView(targetRow);
                    }
                }

                if (autoAddedToSvnCount > 0)
                {
                    _summaryFooter.Text = $"已拖入 {addedOrCheckedCount} 项（其中 {autoAddedToSvnCount} 项未受控文件已自动加入版本控制） · {_summaryFooter.Text}";
                }
            }
            else if (skippedDiffRepo > 0 || skippedNotInWc > 0 || skippedClean > 0)
            {
                var reasons = new List<string>();
                if (skippedDiffRepo > 0) reasons.Add($"{skippedDiffRepo} 项属于其他 SVN 仓库（无法跨仓库原子提交）");
                if (skippedNotInWc > 0) reasons.Add($"{skippedNotInWc} 项不在 SVN 工作副本目录中");
                if (skippedClean > 0) reasons.Add($"{skippedClean} 项当前没有本地修改");
                await UiKit.ShowInfoAsync(this, "拖入的文件无可提交变更", string.Join("\n", reasons));
            }
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "处理拖入文件失败", ex.Message);
        }
    }

    private async Task<SvnInfo?> TryGetNearestVersionedInfoAsync(string fullPath)
    {
        var cur = fullPath;
        while (!string.IsNullOrEmpty(cur))
        {
            var info = await AppRuntime.Instance.Svn.GetInfoAsync(cur);
            if (info is not null && !string.IsNullOrEmpty(info.RepositoryRoot))
                return info;

            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                break;
            cur = parent;
        }
        return null;
    }

    private SvnStatusEntry NormalizeEntryRelativePath(SvnStatusEntry entry)
    {
        var full = Path.GetFullPath(entry.FullPath);
        var baseDir = Directory.Exists(_workingCopyPath)
            ? Path.GetFullPath(_workingCopyPath)
            : (Path.GetDirectoryName(Path.GetFullPath(_workingCopyPath)) ?? Path.GetFullPath(_workingCopyPath));

        string rel;
        if (IsPathUnderDirectory(full, baseDir))
            rel = Path.GetRelativePath(baseDir, full);
        else if (!string.IsNullOrEmpty(_wcRootPath) && IsPathUnderDirectory(full, _wcRootPath))
            rel = Path.GetRelativePath(_wcRootPath, full);
        else
            rel = full;

        if (string.IsNullOrEmpty(rel) || rel == ".")
            rel = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        return entry with { RelativePath = rel };
    }

    private static bool IsPathUnderDirectory(string candidatePath, string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return false;
        var normDir = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normCand = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normCand, normDir, StringComparison.OrdinalIgnoreCase) ||
               normCand.StartsWith(normDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddHeader(Grid grid, int col, string text)
    {
        var tb = new TextBlock { Text = text, FontWeight = FontWeight.Bold, FontSize = 12, Opacity = 0.8 };
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }
}
