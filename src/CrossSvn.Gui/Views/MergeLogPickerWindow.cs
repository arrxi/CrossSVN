using System.Collections;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// TortoiseSVN-style "Select Revision Range" Log Picker Dialog for Merge Wizard (`image-2.png`):
/// - Clearly distinguishes already-merged (`✓ 已合并`, grayed out) vs unmerged (`● 未合并`, high-contrast) revisions via `svn:mergeinfo`
/// - Supports `下 100 条(N)` pagination, `全部显示(A)` full history load, and `重新整理` refresh
/// - 3-pane layout: Checkable revisions list + Full commit message + Changed paths with `仅显示影响的路径(F)` (default unchecked)
/// - Supports both multi-revision range selection (Mode 1) and single-revision selection (Mode 2 Two-Trees)
/// </summary>
public sealed class MergeLogPickerWindow : Window
{
    public sealed class SelectableMergeLogRow : BatchCheckableRowBase
    {
        public required MergeCandidateRevision Candidate { get; init; }
        public bool AllowCheck { get; init; } = true;
        public override bool CanBatchCheck => AllowCheck && !Candidate.IsAlreadyMerged && !Candidate.IsPreBranchBaseline;

        public string ActionSummary
        {
            get
            {
                var actions = Candidate.LogEntry.ChangedPaths
                    .Select(p => p.Action)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(a => a)
                    .ToList();
                return actions.Count > 0 ? string.Join("", actions) : "M";
            }
        }
    }

    public sealed record PickerChangedPathRow(
        long Revision,
        SvnChangedPath Item,
        bool IsRelated);

    private readonly string _sourceUrl;
    private readonly string? _targetWcPath;
    private readonly bool _singleRevisionMode;
    private readonly HashSet<long> _preCheckedRevs = [];
    private SvnClientService.MergedRevisionLookup _mergedLookup = new();
    private string _repoRootUrl = string.Empty;
    private string _sourceRepoRelPath = string.Empty;
    private readonly Dictionary<long, string> _targetPathByRevision = [];
    private long? _copyBoundaryRevision;
    private bool _reachedBranchCopyEnd;
    private bool _reachedRepoRev1;
    private bool _isLoading;
    private CancellationTokenSource? _loadCts;

    private readonly List<SelectableMergeLogRow> _allRows = [];
    private readonly ObservableCollection<SelectableMergeLogRow> _visibleRows = [];
    private List<PickerChangedPathRow> _allSelectedRevPaths = [];
    private readonly ObservableCollection<PickerChangedPathRow> _visiblePaths = [];

    private readonly TextBox _filterBox;
    private readonly CalendarDatePicker _fromDatePicker;
    private readonly CalendarDatePicker _toDatePicker;
    private readonly ProgressBar _loadingBar;
    private readonly ListBox _revListBox;
    private readonly TextBox _messageDetailBox;
    private readonly DataGrid _pathsGrid;
    private readonly TextBlock _bottomSummaryText;
    private readonly CheckBox _onlyAffectedPathsCheck;
    private readonly CheckBox _stopOnCopyCheck;
    private readonly CheckBox _hideMergedCheck;
    private readonly Button _showAllBtn;
    private readonly Button _next100Btn;
    private readonly Button _refreshBtn;
    private bool _suppressStopOnCopyEvent;

    public MergeLogPickerWindow(
        string sourceUrl,
        string? targetWorkingCopyPath = null,
        string? initialRevisionSpec = null,
        bool singleRevisionMode = false)
    {
        _sourceUrl = sourceUrl.Trim().TrimEnd('/');
        _targetWcPath = targetWorkingCopyPath;
        _singleRevisionMode = singleRevisionMode;

        foreach (var r in ParseInitialRevisions(initialRevisionSpec))
            _preCheckedRevs.Add(r);

        Title = singleRevisionMode
            ? $"{_sourceUrl} - 选择版本 - CrossSVN"
            : $"{_sourceUrl} - 选择版本范围 - CrossSVN";
        Width = 1040;
        Height = 720;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _filterBox = new TextBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Watermark = "过滤 信息、路径、作者、版本号..."
        };
        _filterBox.TextChanged += (_, _) => ApplyRevisionFilter();

        _fromDatePicker = new CalendarDatePicker
        {
            Width = 128,
            Watermark = "年/月/日"
        };
        _fromDatePicker.SelectedDateChanged += (_, _) => ApplyRevisionFilter();

        _toDatePicker = new CalendarDatePicker
        {
            Width = 128,
            Watermark = "年/月/日"
        };
        _toDatePicker.SelectedDateChanged += (_, _) => ApplyRevisionFilter();

        var clearDatesBtn = UiKit.MakeLinkButton("清空日期", (_, _) =>
        {
            _fromDatePicker.SelectedDate = null;
            _toDatePicker.SelectedDate = null;
        }, bold: false);

        var topFilterGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto"),
            Margin = new Thickness(0, 0, 0, 6),
            Children =
            {
                _filterBox,
                new TextBlock { Text = "起始:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0), [Grid.ColumnProperty] = 1 },
                new Border { Child = _fromDatePicker, [Grid.ColumnProperty] = 2 },
                new TextBlock { Text = "结束:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0), [Grid.ColumnProperty] = 3 },
                new Border { Child = _toDatePicker, [Grid.ColumnProperty] = 4 },
                new Border { Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = clearDatesBtn, [Grid.ColumnProperty] = 5 }
            }
        };

        _loadingBar = new ProgressBar
        {
            IsIndeterminate = true,
            Height = 3,
            IsVisible = false,
            Margin = new Thickness(0, 0, 0, 4)
        };

        // Top Pane Header + Virtualized Revision List
        var revHeaderGrid = new Grid
        {
            ColumnDefinitions = _singleRevisionMode
                ? new ColumnDefinitions("82,115,115,145,*")
                : new ColumnDefinitions("30,82,120,115,145,*"),
            Margin = new Thickness(6, 3)
        };
        int cIdx = 0;
        if (!_singleRevisionMode)
            AddHeaderCell(revHeaderGrid, cIdx++, "");
        AddHeaderCell(revHeaderGrid, cIdx++, "版本");
        AddHeaderCell(revHeaderGrid, cIdx++, _targetWcPath is not null ? "合并状态 / 操作" : "操作");
        AddHeaderCell(revHeaderGrid, cIdx++, "作者");
        AddHeaderCell(revHeaderGrid, cIdx++, "日期");
        AddHeaderCell(revHeaderGrid, cIdx, "信息");

        var revHeaderBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = revHeaderGrid
        };
        revHeaderBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("ListHeaderBgBrush");
        revHeaderBorder[!Border.BorderBrushProperty] = new DynamicResourceExtension("ListHeaderBorderBrush");

        _revListBox = new ListBox
        {
            ItemsSource = _visibleRows,
            SelectionMode = _singleRevisionMode ? SelectionMode.Single : SelectionMode.Multiple,
            ItemTemplate = new FuncDataTemplate<SelectableMergeLogRow>((row, _) => BuildRevisionRowVisual(row))
        };
        if (!_singleRevisionMode)
            UiKit.EnableBatchCheckListBox<SelectableMergeLogRow>(_revListBox, UpdateBottomSummary);
        ScrollViewer.SetHorizontalScrollBarVisibility(_revListBox, ScrollBarVisibility.Disabled);
        _revListBox.SelectionChanged += (_, _) => OnRevisionSelectionChanged();
        _revListBox.DoubleTapped += (_, _) =>
        {
            if (_singleRevisionMode && _revListBox.SelectedItem is SelectableMergeLogRow sel)
                Close(sel.Candidate.LogEntry.Revision.ToString());
        };

        // Middle Pane: Full Commit Message
        _messageDetailBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Watermark = "选择上方版本记录查看完整提交备注..."
        };

        // Bottom Pane: Changed Paths Grid
        _pathsGrid = BuildChangedPathsGrid();

        // Bottom Status & Checkboxes & Buttons (matching image-2.png!)
        _bottomSummaryText = new TextBlock
        {
            Text = "正在读取分支提交日志...",
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 4, 0, 4)
        };

        _onlyAffectedPathsCheck = new CheckBox
        {
            Content = "仅显示影响的路径(F)",
            IsChecked = false
        };
        _onlyAffectedPathsCheck.IsCheckedChanged += (_, _) => RefreshChangedPathsView();

        _stopOnCopyCheck = new CheckBox
        {
            Content = "停止在复制/改名(S)",
            IsChecked = true
        };
        _stopOnCopyCheck.IsCheckedChanged += async (_, _) =>
        {
            if (_suppressStopOnCopyEvent) return;
            var stopBound = GetEffectiveStopBoundaryRevision();
            if (_stopOnCopyCheck.IsChecked == true && stopBound.HasValue && _allRows.Count > 0)
            {
                // Immediately filter out already-loaded revisions older than the branch/copy point!
                UpdatePaginationButtons();
                ApplyRevisionFilter();
                return;
            }
            if (_stopOnCopyCheck.IsChecked != true && _allRows.Count > 0)
            {
                // Keep post-branch revisions already in memory and immediately fetch pre-branch history below minLoaded!
                _reachedBranchCopyEnd = false;
                ApplyRevisionFilter();
                UpdatePaginationButtons();
                long minExisting = _allRows.Min(r => r.Candidate.LogEntry.Revision);
                if (!stopBound.HasValue || minExisting >= stopBound.Value)
                {
                    await FetchNextBatchAsync(100);
                }
                return;
            }
            await ReloadFromHeadAsync(limit: Math.Max(100, _allRows.Count));
        };

        _hideMergedCheck = new CheckBox
        {
            Content = "隐藏已合并版本",
            IsChecked = false,
            IsVisible = !string.IsNullOrEmpty(_targetWcPath)
        };
        _hideMergedCheck.IsCheckedChanged += (_, _) => ApplyRevisionFilter();

        _showAllBtn = UiKit.MakeButton("全部显示(A)", async (_, _) => await FetchAllRemainingAsync());
        _showAllBtn.MinWidth = 96;

        _next100Btn = UiKit.MakeButton("下 100 条(N)", async (_, _) => await FetchNextBatchAsync(100));
        _next100Btn.MinWidth = 96;

        _refreshBtn = UiKit.MakeButton("重新整理", async (_, _) => await ReloadFromHeadAsync(limit: 100));
        _refreshBtn.MinWidth = 84;

        var okBtn = UiKit.MakePrimaryButton("确定(O)", (_, _) => ConfirmSelectionAndClose());
        okBtn.MinWidth = 84;

        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close(null));
        cancelBtn.MinWidth = 84;

        var checkAllUnmergedLink = UiKit.MakeLinkButton("全选未合并项", (_, _) => SetAllVisibleUnmergedChecked(true), bold: false);
        var clearCheckedLink = UiKit.MakeLinkButton("清空勾选", (_, _) => SetAllVisibleUnmergedChecked(false), bold: false);

        var optionsStack = new StackPanel
        {
            Spacing = 3,
            Children =
            {
                _onlyAffectedPathsCheck,
                _stopOnCopyCheck,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 12,
                    Children =
                    {
                        _hideMergedCheck,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            IsVisible = !_singleRevisionMode,
                            Children = { checkAllUnmergedLink, clearCheckedLink }
                        }
                    }
                }
            }
        };

        var bottomButtonsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { _showAllBtn, _next100Btn, _refreshBtn }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { okBtn, cancelBtn },
                    [Grid.ColumnProperty] = 2
                }
            }
        };

        var topPane = UiKit.MakeSectionBorder(
            new DockPanel
            {
                Children =
                {
                    new Panel { Children = { revHeaderBorder }, [DockPanel.DockProperty] = Dock.Top },
                    _revListBox
                }
            });

        var splitter1 = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Rows,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(splitter1, 1);

        var midPane = UiKit.MakeSectionBorder(_messageDetailBox);
        Grid.SetRow(midPane, 2);

        var splitter2 = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Rows,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(splitter2, 3);

        var botPane = UiKit.MakeSectionBorder(_pathsGrid);
        Grid.SetRow(botPane, 4);

        var threePaneGrid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(2.2, GridUnitType.Star) { MinHeight = 110 },
                new RowDefinition(5, GridUnitType.Pixel),
                new RowDefinition(0.95, GridUnitType.Star) { MinHeight = 55 },
                new RowDefinition(5, GridUnitType.Pixel),
                new RowDefinition(1.35, GridUnitType.Star) { MinHeight = 85 }
            },
            Children =
            {
                topPane,
                splitter1,
                midPane,
                splitter2,
                botPane
            }
        };

        var footerDock = new StackPanel
        {
            Margin = new Thickness(0, 4, 0, 0),
            Children =
            {
                _bottomSummaryText,
                optionsStack,
                bottomButtonsGrid
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                new StackPanel { Children = { topFilterGrid, _loadingBar }, [DockPanel.DockProperty] = Dock.Top },
                new Panel { Children = { footerDock }, [DockPanel.DockProperty] = Dock.Bottom },
                threePaneGrid
            }
        };

        Opened += async (_, _) => await InitializeAndLoadAsync();
    }

    private Control BuildRevisionRowVisual(SelectableMergeLogRow? row)
    {
        if (row is null) return new Panel();
        bool merged = row.Candidate.IsAlreadyMerged && !string.IsNullOrEmpty(_targetWcPath);
        bool preBranch = row.Candidate.IsPreBranchBaseline && !string.IsNullOrEmpty(_targetWcPath);
        bool dimmed = merged || preBranch;
        var log = row.Candidate.LogEntry;

        var grid = new Grid
        {
            ColumnDefinitions = _singleRevisionMode
                ? new ColumnDefinitions("82,115,115,145,*")
                : new ColumnDefinitions("30,82,120,115,145,*"),
            Opacity = dimmed ? 0.48 : 1.0,
            Margin = new Thickness(2, 0)
        };

        int col = 0;
        if (!_singleRevisionMode)
        {
            var cb = UiKit.CreateBatchCheckBox(_revListBox, row, UpdateBottomSummary);
            cb.IsEnabled = !dimmed;
            cb.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(cb, col++);
            grid.Children.Add(cb);
        }

        var revTxt = new TextBlock
        {
            Text = log.Revision.ToString(),
            FontWeight = dimmed ? FontWeight.Normal : FontWeight.SemiBold,
            TextDecorations = merged ? TextDecorations.Strikethrough : null,
            Foreground = dimmed
                ? UiKit.ThemeBrush("MutedTextBrush", "#64748B")
                : UiKit.ThemeBrush("AccentRevBrush", "#0044AA"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0)
        };
        Grid.SetColumn(revTxt, col++);
        grid.Children.Add(revTxt);

        string statusBadgeText = string.IsNullOrEmpty(_targetWcPath)
            ? $"[{row.ActionSummary}]"
            : (merged
                ? $"✓ 已合并 [{row.ActionSummary}]"
                : (preBranch ? $"○ 分支基线 [{row.ActionSummary}]" : $"● 未合并 [{row.ActionSummary}]"));
        var statusBadgeLabel = new TextBlock
        {
            Text = statusBadgeText,
            FontSize = 11.5,
            FontWeight = dimmed ? FontWeight.Normal : FontWeight.SemiBold,
            Foreground = dimmed
                ? UiKit.ThemeBrush("MutedTextBrush", "#64748B")
                : UiKit.ThemeBrush("SuccessTextBrush", "#15803D"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var statusPill = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(4, 0),
            Margin = new Thickness(0, 1, 6, 1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Background = dimmed
                ? UiKit.ThemeBrush("CardBgBrush", "#F1F5F9")
                : UiKit.ThemeBrush("SuccessBannerBgBrush", "#ECFDF5"),
            BorderThickness = new Thickness(1),
            BorderBrush = dimmed
                ? UiKit.ThemeBrush("ListHeaderBorderBrush", "#CBD5E1")
                : UiKit.ThemeBrush("SuccessBannerBorderBrush", "#34D399"),
            Child = statusBadgeLabel
        };
        Grid.SetColumn(statusPill, col++);
        grid.Children.Add(statusPill);

        var authorTxt = new TextBlock
        {
            Text = log.Author,
            Foreground = dimmed
                ? UiKit.ThemeBrush("MutedTextBrush", "#64748B")
                : UiKit.ThemeBrush("PrimaryTextBrush", "#111111"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 0, 6, 0)
        };
        Grid.SetColumn(authorTxt, col++);
        grid.Children.Add(authorTxt);

        var dateTxt = new TextBlock
        {
            Text = log.Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            Foreground = UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 6, 0)
        };
        Grid.SetColumn(dateTxt, col++);
        grid.Children.Add(dateTxt);

        var singleMsg = log.Message.Replace("\r", "").Replace("\n", " ");
        var msgTxt = new TextBlock
        {
            Text = singleMsg,
            Foreground = dimmed
                ? UiKit.ThemeBrush("MutedTextBrush", "#64748B")
                : UiKit.ThemeBrush("PrimaryTextBrush", "#111111"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(msgTxt, col);
        grid.Children.Add(msgTxt);

        var mergeTip = merged
            ? "（已合入当前工作副本）"
            : (preBranch ? "（拉分支前的共同祖先提交）" : (!string.IsNullOrEmpty(_targetWcPath) ? "（尚未合入）" : ""));
        ToolTip.SetTip(grid, $"[r{log.Revision}] {log.Author} {mergeTip}\n{log.Message}");

        if (!_singleRevisionMode)
        {
            var menu = new ContextMenu();
            var mCheck = new MenuItem { Header = "勾选所选未合并版本 (Space)" };
            mCheck.Click += (_, _) => SetHighlightedRowsChecked(true);
            var mUncheck = new MenuItem { Header = "取消勾选所选版本" };
            mUncheck.Click += (_, _) => SetHighlightedRowsChecked(false);
            var mDiff = new MenuItem { Header = $"查看 r{log.Revision} 整次提交补丁 (Unified Diff)" };
            mDiff.Click += async (_, _) =>
            {
                var diffText = await AppRuntime.Instance.Svn.GetUnifiedDiffAsync(_sourceUrl, log.Revision.ToString());
                DiffMergeWindow.CreateForPatchPreview(
                    string.IsNullOrEmpty(diffText) ? "(无文本差异)" : diffText,
                    $"r{log.Revision} Unified Diff").Show(this);
            };
            menu.Items.Add(mCheck);
            menu.Items.Add(mUncheck);
            menu.Items.Add(new Separator());
            menu.Items.Add(mDiff);
            grid.ContextMenu = menu;
        }

        return grid;
    }

    private DataGrid BuildChangedPathsGrid()
    {
        var grid = new DataGrid
        {
            ItemsSource = _visiblePaths,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserResizeColumns = true,
            CanUserReorderColumns = false,
            CanUserSortColumns = true,
            SelectionMode = DataGridSelectionMode.Single,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Vertical,
            BorderThickness = new Thickness(0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        grid.Columns.Add(MakePathColumn(
            header: "路径",
            width: 560,
            minWidth: 150,
            comparer: new PathComparer((a, b) =>
            {
                var relCmp = b.IsRelated.CompareTo(a.IsRelated);
                return relCmp != 0 ? relCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Item.Path, b.Item.Path);
            }),
            cellBuilder: row =>
            {
                var tb = new TextBlock
                {
                    Text = row.Item.Path,
                    Foreground = row.IsRelated
                        ? UiKit.ThemeBrush("PrimaryTextBrush", "#111111")
                        : UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
                    FontWeight = row.IsRelated ? FontWeight.Medium : FontWeight.Normal,
                    Opacity = row.IsRelated ? 1.0 : 0.58,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTip.SetTip(tb, row.Item.Path);
                return AttachPathContextMenu(tb, grid, row);
            }));

        grid.Columns.Add(MakePathColumn(
            header: "操作",
            width: 82,
            minWidth: 58,
            comparer: new PathComparer((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Item.Action, b.Item.Action)),
            cellBuilder: row =>
            {
                var label = row.Item.Action switch
                {
                    "A" => "已增加",
                    "D" => "已删除",
                    "R" => "已替换",
                    _ => "已修改"
                };
                IBrush fg = !row.IsRelated
                    ? UiKit.ThemeBrush("MutedTextBrush", "#64748B")
                    : row.Item.Action switch
                    {
                        "A" => UiKit.ThemeBrush("SuccessTextBrush", "#15803D"),
                        "D" => UiKit.ThemeBrush("DangerTextBrush", "#DC2626"),
                        "R" => UiKit.ThemeBrush("WarnTextBrush", "#B45309"),
                        _ => UiKit.ThemeBrush("AccentRevBrush", "#0044AA")
                    };
                var tb = new TextBlock
                {
                    Text = label,
                    Foreground = fg,
                    FontWeight = row.IsRelated ? FontWeight.Medium : FontWeight.Normal,
                    Opacity = row.IsRelated ? 1.0 : 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                return AttachPathContextMenu(tb, grid, row);
            }));

        grid.Columns.Add(MakePathColumn(
            header: "相关性",
            width: 88,
            minWidth: 62,
            comparer: new PathComparer((a, b) => b.IsRelated.CompareTo(a.IsRelated)),
            cellBuilder: row =>
            {
                var tb = new TextBlock
                {
                    Text = row.IsRelated ? "● 相关" : "○ 不相关",
                    Foreground = row.IsRelated
                        ? UiKit.ThemeBrush("SuccessTextBrush", "#15803D")
                        : UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
                    Opacity = row.IsRelated ? 1.0 : 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                return AttachPathContextMenu(tb, grid, row);
            }));

        grid.Columns.Add(MakePathColumn(
            header: "从路径复制",
            width: 190,
            minWidth: 75,
            comparer: new PathComparer((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Item.CopyFromPath ?? "", b.Item.CopyFromPath ?? "")),
            cellBuilder: row =>
            {
                var tb = new TextBlock
                {
                    Text = row.Item.CopyFromPath ?? string.Empty,
                    Foreground = UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
                    Opacity = row.IsRelated ? 0.9 : 0.55,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                if (!string.IsNullOrEmpty(row.Item.CopyFromPath))
                    ToolTip.SetTip(tb, row.Item.CopyFromPath);
                return AttachPathContextMenu(tb, grid, row);
            }));

        grid.Columns.Add(MakePathColumn(
            header: "版本",
            width: 78,
            minWidth: 55,
            comparer: new PathComparer((a, b) => Nullable.Compare(a.Item.CopyFromRevision, b.Item.CopyFromRevision)),
            cellBuilder: row => AttachPathContextMenu(new TextBlock
            {
                Text = row.Item.CopyFromRevision?.ToString() ?? string.Empty,
                Foreground = UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0)
            }, grid, row)));

        grid.DoubleTapped += async (_, ev) =>
        {
            var src = ev.Source as Visual;
            if (src?.FindAncestorOfType<DataGridColumnHeader>() is not null)
                return;
            if (src?.FindAncestorOfType<DataGridRow>() is null)
                return;

            if (grid.SelectedItem is PickerChangedPathRow row)
                await OpenPathDiffAsync(row, forceExternal: false);
        };

        return grid;
    }

    private Control AttachPathContextMenu(TextBlock cellText, DataGrid grid, PickerChangedPathRow row)
    {
        var host = new Border
        {
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = cellText
        };

        var menu = new ContextMenu();
        var diffItem = new MenuItem { Header = "对比上一版本改动 (Diff)" };
        diffItem.Click += async (_, _) =>
        {
            grid.SelectedItem = row;
            await OpenPathDiffAsync(row, forceExternal: false);
        };

        var extDiffItem = new MenuItem { Header = "🔧 用外部第三方工具对比 (External Diff)" };
        extDiffItem.Click += async (_, _) =>
        {
            grid.SelectedItem = row;
            await OpenPathDiffAsync(row, forceExternal: true);
        };

        var copyItem = new MenuItem { Header = "复制路径" };
        copyItem.Click += async (_, _) =>
        {
            if (Clipboard is not null)
                await Clipboard.SetTextAsync(row.Item.Path);
        };

        menu.Items.Add(diffItem);
        menu.Items.Add(extDiffItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(copyItem);
        host.ContextMenu = menu;
        return host;
    }

    private async Task OpenPathDiffAsync(PickerChangedPathRow row, bool forceExternal)
    {
        if (string.IsNullOrEmpty(_repoRootUrl)) return;
        var fullUrl = $"{_repoRootUrl.TrimEnd('/')}/{row.Item.Path.TrimStart('/')}";
        var prevRev = row.Item.Action == "A" && string.IsNullOrEmpty(row.Item.CopyFromPath)
            ? "EMPTY"
            : (row.Revision - 1).ToString();
        await DialogRouter.OpenOrLaunchDiffAsync(this, fullUrl, prevRev, row.Revision.ToString(), forceExternal);
    }

    private async Task InitializeAndLoadAsync()
    {
        try
        {
            var info = await AppRuntime.Instance.Svn.GetInfoAsync(_sourceUrl);
            if (info is not null)
            {
                _repoRootUrl = info.RepositoryRoot;
                if (!string.IsNullOrWhiteSpace(info.RelativeUrl))
                {
                    var rel = info.RelativeUrl.Trim();
                    if (rel.StartsWith('^')) rel = rel[1..];
                    _sourceRepoRelPath = NormalizeRepoPath(Uri.UnescapeDataString(rel));
                }
            }
        }
        catch
        {
            // Fallback handled in ReloadFromHeadAsync
        }

        await ReloadFromHeadAsync(limit: 100);
    }

    /// <summary>
    /// Computes the earliest revision allowed when `停止在复制/改名(S)` is checked:
    /// Takes the maximum of:
    /// 1) `_copyBoundaryRevision`: the copy/rename revision of `_sourceUrl` itself (e.g. when merging Branch -&gt; Trunk), and
    /// 2) `YoungestCommonAncestorRev + 1`: the first commit strictly after the branch split point (e.g. when merging Trunk -&gt; Branch!).
    /// </summary>
    private long? GetEffectiveStopBoundaryRevision()
    {
        long? ycaNext = _mergedLookup.YoungestCommonAncestorRev is > 0
            ? _mergedLookup.YoungestCommonAncestorRev.Value + 1
            : null;
        if (_copyBoundaryRevision.HasValue && ycaNext.HasValue)
            return Math.Max(_copyBoundaryRevision.Value, ycaNext.Value);
        return _copyBoundaryRevision ?? ycaNext;
    }

    private bool IsAtEndOfHistory()
    {
        if (_reachedRepoRev1) return true;
        if (_stopOnCopyCheck.IsChecked == true)
        {
            if (_reachedBranchCopyEnd) return true;
            var stopBound = GetEffectiveStopBoundaryRevision();
            if (stopBound.HasValue && _allRows.Count > 0 && _allRows.Min(r => r.Candidate.LogEntry.Revision) <= stopBound.Value)
                return true;
        }
        return false;
    }

    private async Task EnsureSourceInfoLoadedAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_sourceRepoRelPath)) return;
        var info = await AppRuntime.Instance.Svn.GetInfoAsync(_sourceUrl, ct: ct);
        if (info is not null)
        {
            _repoRootUrl = info.RepositoryRoot;
            if (!string.IsNullOrWhiteSpace(info.RelativeUrl))
            {
                var rel = info.RelativeUrl.Trim();
                if (rel.StartsWith('^')) rel = rel[1..];
                _sourceRepoRelPath = NormalizeRepoPath(Uri.UnescapeDataString(rel));
            }
            else if (!string.IsNullOrWhiteSpace(info.Url) &&
                     !string.IsNullOrWhiteSpace(info.RepositoryRoot) &&
                     info.Url.StartsWith(info.RepositoryRoot, StringComparison.OrdinalIgnoreCase))
            {
                _sourceRepoRelPath = NormalizeRepoPath(Uri.UnescapeDataString(info.Url[info.RepositoryRoot.Length..]));
            }
        }
    }

    private async Task ReloadFromHeadAsync(int limit)
    {
        // Cancel any in-flight load so toggling --stop-on-copy or clicking Refresh is NEVER ignored!
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        SetLoadingState(true, $"正在从远端读取 {_sourceUrl} 的提交历史并比对合并记录...");

        try
        {
            foreach (var r in _allRows.Where(x => x.IsChecked))
                _preCheckedRevs.Add(r.Candidate.LogEntry.Revision);

            await EnsureSourceInfoLoadedAsync(ct);
            if (ct.IsCancellationRequested) return;

            bool stopOnCopy = _stopOnCopyCheck.IsChecked == true;
            var mergedLookup = !string.IsNullOrEmpty(_targetWcPath)
                ? await AppRuntime.Instance.Svn.GetMergedRevisionLookupAsync(_sourceUrl, _targetWcPath, ct)
                : new SvnClientService.MergedRevisionLookup();

            if (ct.IsCancellationRequested) return;
            _mergedLookup = mergedLookup;
            _reachedBranchCopyEnd = false;
            _reachedRepoRev1 = false;

            string effectiveEnd = (stopOnCopy && _mergedLookup.YoungestCommonAncestorRev is > 0)
                ? (_mergedLookup.YoungestCommonAncestorRev.Value + 1).ToString()
                : "1";

            var batch = await AppRuntime.Instance.Svn.GetMergeCandidatesAsync(
                _sourceUrl,
                _targetWcPath ?? Environment.CurrentDirectory,
                limit: limit,
                ct: ct,
                startRev: "HEAD",
                endRev: effectiveEnd,
                stopOnCopy: stopOnCopy,
                cachedMergedLookup: _mergedLookup);

            if (ct.IsCancellationRequested) return;

            _allRows.Clear();
            AppendCandidates(batch);
            RebuildHistoricalTargetPaths();

            bool hitShortBatch = limit == 0 || batch.Count < limit;
            if (stopOnCopy)
            {
                var stopBound = GetEffectiveStopBoundaryRevision();
                _reachedBranchCopyEnd = hitShortBatch ||
                                        (stopBound.HasValue && _allRows.Count > 0 && _allRows.Min(x => x.Candidate.LogEntry.Revision) <= stopBound.Value);
            }
            else
            {
                _reachedRepoRev1 = hitShortBatch;
            }

            if (_allRows.Count > 0 && _allRows.Min(x => x.Candidate.LogEntry.Revision) <= 1)
                _reachedRepoRev1 = true;

            UpdatePaginationButtons();
            ApplyRevisionFilter();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer reload
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            _bottomSummaryText.Text = $"读取日志失败: {ex.Message}";
            await UiKit.ShowInfoAsync(this, "读取分支日志失败", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
                SetLoadingState(false);
        }
    }

    public async Task FetchNextBatchAsync(int batchSize = 100)
    {
        if (_isLoading || IsAtEndOfHistory()) return;
        if (_allRows.Count == 0)
        {
            await ReloadFromHeadAsync(batchSize);
            return;
        }

        bool stopOnCopy = _stopOnCopyCheck.IsChecked == true;
        var stopBound = GetEffectiveStopBoundaryRevision();
        var relevantRows = stopOnCopy && stopBound.HasValue
            ? _allRows.Where(r => r.Candidate.LogEntry.Revision >= stopBound.Value).ToList()
            : _allRows;
        long minLoaded = relevantRows.Count > 0
            ? relevantRows.Min(r => r.Candidate.LogEntry.Revision)
            : _allRows.Min(r => r.Candidate.LogEntry.Revision);

        if (minLoaded <= 1 || (stopOnCopy && stopBound.HasValue && minLoaded <= stopBound.Value))
        {
            if (minLoaded <= 1) _reachedRepoRev1 = true;
            else _reachedBranchCopyEnd = true;
            UpdatePaginationButtons();
            UpdateBottomSummary();
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        string effectiveEnd = (stopOnCopy && stopBound.HasValue) ? stopBound.Value.ToString() : "1";

        // Start AT minLoaded (with batchSize + 1) instead of minLoaded - 1 so `--stop-on-copy` NEVER skips a copy commit at minLoaded!
        SetLoadingState(true, $"正在继续向后加载 {batchSize} 条历史记录（自 r{minLoaded} 起）...");
        try
        {
            var batch = await AppRuntime.Instance.Svn.GetMergeCandidatesAsync(
                _sourceUrl,
                _targetWcPath ?? Environment.CurrentDirectory,
                limit: batchSize + 1,
                ct: ct,
                startRev: minLoaded.ToString(),
                endRev: effectiveEnd,
                stopOnCopy: stopOnCopy,
                cachedMergedLookup: _mergedLookup);

            if (ct.IsCancellationRequested) return;

            int added = AppendCandidates(batch);
            RebuildHistoricalTargetPaths();

            var updatedBound = GetEffectiveStopBoundaryRevision();
            if (added == 0 || batch.Count < batchSize + 1 ||
                (stopOnCopy && updatedBound.HasValue && _allRows.Min(r => r.Candidate.LogEntry.Revision) <= updatedBound.Value))
            {
                if (stopOnCopy) _reachedBranchCopyEnd = true;
                else _reachedRepoRev1 = true;
            }
            if (_allRows.Min(r => r.Candidate.LogEntry.Revision) <= 1)
                _reachedRepoRev1 = true;

            UpdatePaginationButtons();
            ApplyRevisionFilter();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            if (ex.Message.Contains("E195012", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("Unable to find repository location", StringComparison.OrdinalIgnoreCase))
            {
                if (stopOnCopy) _reachedBranchCopyEnd = true;
                else _reachedRepoRev1 = true;
                UpdatePaginationButtons();
                UpdateBottomSummary();
            }
            else
            {
                await UiKit.ShowInfoAsync(this, "加载更多日志失败", ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
                SetLoadingState(false);
        }
    }

    public async Task FetchAllRemainingAsync()
    {
        if (_isLoading || IsAtEndOfHistory()) return;
        if (_allRows.Count == 0)
        {
            await ReloadFromHeadAsync(limit: 0);
            return;
        }

        bool stopOnCopy = _stopOnCopyCheck.IsChecked == true;
        var stopBound = GetEffectiveStopBoundaryRevision();
        long minLoaded = (stopOnCopy && stopBound.HasValue && _allRows.Any(r => r.Candidate.LogEntry.Revision >= stopBound.Value))
            ? _allRows.Where(r => r.Candidate.LogEntry.Revision >= stopBound.Value).Min(r => r.Candidate.LogEntry.Revision)
            : _allRows.Min(r => r.Candidate.LogEntry.Revision);
        if (minLoaded <= 1 || (stopOnCopy && stopBound.HasValue && minLoaded <= stopBound.Value))
        {
            if (minLoaded <= 1) _reachedRepoRev1 = true;
            else _reachedBranchCopyEnd = true;
            UpdatePaginationButtons();
            UpdateBottomSummary();
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        string effectiveEnd = (stopOnCopy && stopBound.HasValue) ? stopBound.Value.ToString() : "1";

        SetLoadingState(true, $"正在加载自 r{minLoaded} 起的全部剩余历史记录...");
        try
        {
            var batch = await AppRuntime.Instance.Svn.GetMergeCandidatesAsync(
                _sourceUrl,
                _targetWcPath ?? Environment.CurrentDirectory,
                limit: 0,
                ct: ct,
                startRev: minLoaded.ToString(),
                endRev: effectiveEnd,
                stopOnCopy: stopOnCopy,
                cachedMergedLookup: _mergedLookup);

            if (ct.IsCancellationRequested) return;

            AppendCandidates(batch);
            if (stopOnCopy) _reachedBranchCopyEnd = true;
            else _reachedRepoRev1 = true;
            if (_allRows.Min(r => r.Candidate.LogEntry.Revision) <= 1)
                _reachedRepoRev1 = true;

            RebuildHistoricalTargetPaths();
            UpdatePaginationButtons();
            ApplyRevisionFilter();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            if (ex.Message.Contains("E195012", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("Unable to find repository location", StringComparison.OrdinalIgnoreCase))
            {
                if (stopOnCopy) _reachedBranchCopyEnd = true;
                else _reachedRepoRev1 = true;
                UpdatePaginationButtons();
                UpdateBottomSummary();
            }
            else
            {
                await UiKit.ShowInfoAsync(this, "加载全部日志失败", ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
                SetLoadingState(false);
        }
    }

    private int AppendCandidates(IReadOnlyList<MergeCandidateRevision> batch)
    {
        var existingRevs = _allRows.Select(r => r.Candidate.LogEntry.Revision).ToHashSet();
        int added = 0;
        foreach (var cand in batch)
        {
            if (!existingRevs.Add(cand.LogEntry.Revision))
                continue;

            bool isPreChecked = !_singleRevisionMode && !cand.IsAlreadyMerged && _preCheckedRevs.Contains(cand.LogEntry.Revision);
            _allRows.Add(new SelectableMergeLogRow
            {
                Candidate = cand,
                AllowCheck = !_singleRevisionMode,
                IsChecked = isPreChecked
            });
            added++;
        }
        return added;
    }

    private void RebuildHistoricalTargetPaths()
    {
        _targetPathByRevision.Clear();
        _copyBoundaryRevision = null;
        if (string.IsNullOrEmpty(_sourceRepoRelPath)) return;

        var currentTarget = _sourceRepoRelPath;
        foreach (var row in _allRows.OrderByDescending(r => r.Candidate.LogEntry.Revision))
        {
            var entry = row.Candidate.LogEntry;
            _targetPathByRevision[entry.Revision] = currentTarget;
            if (currentTarget == "/") continue;

            SvnChangedPath? matchingCopy = null;
            foreach (var cp in entry.ChangedPaths)
            {
                if (string.IsNullOrEmpty(cp.CopyFromPath)) continue;
                var normPath = NormalizeRepoPath(cp.Path);
                if (string.Equals(normPath, currentTarget, StringComparison.Ordinal) ||
                    IsAncestorPath(normPath, currentTarget))
                {
                    if (matchingCopy is null || normPath.Length > NormalizeRepoPath(matchingCopy.Path).Length)
                        matchingCopy = cp;
                }
            }

            if (matchingCopy is not null)
            {
                // Record the FIRST (most recent) copy/rename boundary encountered from HEAD downward
                _copyBoundaryRevision ??= entry.Revision;

                var normSrc = NormalizeRepoPath(matchingCopy.Path);
                var normCopyFrom = NormalizeRepoPath(matchingCopy.CopyFromPath);
                if (string.Equals(normSrc, currentTarget, StringComparison.Ordinal))
                {
                    currentTarget = normCopyFrom;
                }
                else
                {
                    var suffix = currentTarget[normSrc.Length..];
                    currentTarget = normCopyFrom == "/" ? suffix : normCopyFrom + suffix;
                }
            }
        }
    }

    private void ApplyRevisionFilter()
    {
        var q = (_filterBox.Text ?? string.Empty).Trim();
        bool hideMerged = _hideMergedCheck.IsChecked == true && !string.IsNullOrEmpty(_targetWcPath);
        bool stopOnCopy = _stopOnCopyCheck.IsChecked == true;
        DateTime? fromDate = _fromDatePicker.SelectedDate?.Date;
        DateTime? toDate = _toDatePicker.SelectedDate?.Date.AddDays(1).AddTicks(-1);

        var prevSelectedRev = (_revListBox.SelectedItem as SelectableMergeLogRow)?.Candidate.LogEntry.Revision;

        var stopBound = GetEffectiveStopBoundaryRevision();

        _visibleRows.Clear();
        foreach (var row in _allRows.OrderByDescending(r => r.Candidate.LogEntry.Revision))
        {
            var log = row.Candidate.LogEntry;

            // Strictly enforce --stop-on-copy & YCA branch split boundary even if pre-branch revisions were previously loaded into memory!
            if (stopOnCopy && stopBound.HasValue && log.Revision < stopBound.Value)
                continue;

            if (hideMerged && row.Candidate.IsAlreadyMerged)
                continue;
            var localDt = log.Date.ToLocalTime().DateTime;
            if (fromDate.HasValue && localDt < fromDate.Value)
                continue;
            if (toDate.HasValue && localDt > toDate.Value)
                continue;

            if (!string.IsNullOrEmpty(q))
            {
                bool hit = log.Revision.ToString().Contains(q, StringComparison.OrdinalIgnoreCase) ||
                           log.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                           log.Message.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                           log.ChangedPaths.Any(p => p.Path.Contains(q, StringComparison.OrdinalIgnoreCase));
                if (!hit) continue;
            }

            _visibleRows.Add(row);
        }

        if (_visibleRows.Count > 0)
        {
            var match = prevSelectedRev.HasValue
                ? _visibleRows.FirstOrDefault(r => r.Candidate.LogEntry.Revision == prevSelectedRev.Value)
                : null;
            _revListBox.SelectedItem = match ?? _visibleRows[0];
        }
        else
        {
            OnRevisionSelectionChanged();
        }

        UpdateBottomSummary();
    }

    private void OnRevisionSelectionChanged()
    {
        var selectedRows = _revListBox.SelectedItems?.OfType<SelectableMergeLogRow>()
            .OrderByDescending(r => r.Candidate.LogEntry.Revision)
            .ToList() ?? [];

        if (selectedRows.Count == 0 && _revListBox.SelectedItem is SelectableMergeLogRow single)
            selectedRows.Add(single);

        if (selectedRows.Count == 0)
        {
            _messageDetailBox.Text = string.Empty;
            _allSelectedRevPaths = [];
            RefreshChangedPathsView();
            return;
        }

        if (selectedRows.Count == 1)
        {
            var log = selectedRows[0].Candidate.LogEntry;
            _messageDetailBox.Text = log.Message;
        }
        else
        {
            _messageDetailBox.Text = string.Join(
                "\n\n────────────────────────────────────────\n\n",
                selectedRows.Select(s => $"[r{s.Candidate.LogEntry.Revision}] {s.Candidate.LogEntry.Author}:\n{s.Candidate.LogEntry.Message}"));
        }

        var pathRows = new List<PickerChangedPathRow>();
        foreach (var r in selectedRows)
        {
            var log = r.Candidate.LogEntry;
            var effectiveTarget = _targetPathByRevision.GetValueOrDefault(log.Revision, _sourceRepoRelPath);
            foreach (var cp in log.ChangedPaths)
            {
                bool related = LogWindow.IsChangedPathRelated(cp, effectiveTarget);
                pathRows.Add(new PickerChangedPathRow(log.Revision, cp, related));
            }
        }

        _allSelectedRevPaths = pathRows
            .OrderByDescending(p => p.IsRelated)
            .ThenBy(p => p.Item.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        RefreshChangedPathsView();
    }

    private void RefreshChangedPathsView()
    {
        _visiblePaths.Clear();
        bool onlyAffected = _onlyAffectedPathsCheck.IsChecked == true;
        foreach (var p in _allSelectedRevPaths)
        {
            if (onlyAffected && !p.IsRelated)
                continue;
            _visiblePaths.Add(p);
        }
        UpdateBottomSummary();
    }

    private void UpdateBottomSummary()
    {
        if (_allRows.Count == 0)
        {
            if (!_isLoading)
                _bottomSummaryText.Text = "未查询到可显示的提交记录。";
            return;
        }

        var stopBound = GetEffectiveStopBoundaryRevision();
        var activePool = (_stopOnCopyCheck.IsChecked == true && stopBound.HasValue)
            ? _allRows.Where(r => r.Candidate.LogEntry.Revision >= stopBound.Value).ToList()
            : _allRows;

        if (activePool.Count == 0)
        {
            if (!_isLoading)
            {
                _bottomSummaryText.Text = _stopOnCopyCheck.IsChecked == true
                    ? "自拉取分支以来尚无新提交记录（取消勾选「停止在复制/改名」可查看分支前的完整历史列表）。"
                    : "未查询到可显示的提交记录。";
            }
            return;
        }

        long minRev = _visibleRows.Count > 0 ? _visibleRows.Min(r => r.Candidate.LogEntry.Revision) : activePool.Min(r => r.Candidate.LogEntry.Revision);
        long maxRev = _visibleRows.Count > 0 ? _visibleRows.Max(r => r.Candidate.LogEntry.Revision) : activePool.Max(r => r.Candidate.LogEntry.Revision);
        int mergedCount = activePool.Count(r => r.Candidate.IsAlreadyMerged);
        int preBranchCount = activePool.Count(r => !r.Candidate.IsAlreadyMerged && r.Candidate.IsPreBranchBaseline);
        int unmergedCount = activePool.Count - mergedCount - preBranchCount;
        int checkedCount = _singleRevisionMode
            ? (_revListBox.SelectedItem is SelectableMergeLogRow ? 1 : 0)
            : activePool.Count(r => r.IsChecked);

        string mergeStat = !string.IsNullOrEmpty(_targetWcPath)
            ? $"（未合并 {unmergedCount} 个，已合并 {mergedCount} 个）"
            : string.Empty;
        string endTag = string.Empty;
        if (IsAtEndOfHistory())
        {
            endTag = (_stopOnCopyCheck.IsChecked == true && !_reachedRepoRev1)
                ? " [已在分支/复制起点停止，取消勾选可查看更早历史]"
                : " [已到底]";
        }

        _bottomSummaryText.Text =
            $"正在显示 {_visibleRows.Count} / 已加载 {activePool.Count} 个版本，介于版本 {minRev} 到版本 {maxRev} 之间{mergeStat}{endTag} —— 选中了 {checkedCount} 个版本，显示 {_visiblePaths.Count} 个改变的路径。";
    }

    private void UpdatePaginationButtons()
    {
        bool atEnd = IsAtEndOfHistory();
        _next100Btn.IsEnabled = !_isLoading && !atEnd;
        _showAllBtn.IsEnabled = !_isLoading && !atEnd;
        _refreshBtn.IsEnabled = !_isLoading;
    }

    private void SetLoadingState(bool loading, string? statusMsg = null)
    {
        _isLoading = loading;
        _loadingBar.IsVisible = loading;
        if (!string.IsNullOrEmpty(statusMsg))
            _bottomSummaryText.Text = statusMsg;
        UpdatePaginationButtons();
    }

    private void SetHighlightedRowsChecked(bool isChecked)
    {
        var sel = _revListBox.SelectedItems?.OfType<SelectableMergeLogRow>().ToList() ?? [];
        foreach (var r in sel)
        {
            if (r.CanBatchCheck)
                r.IsChecked = isChecked;
        }
        UpdateBottomSummary();
    }

    private void SetAllVisibleUnmergedChecked(bool isChecked)
    {
        foreach (var r in _visibleRows)
        {
            if (r.CanBatchCheck)
                r.IsChecked = isChecked;
        }
        UpdateBottomSummary();
    }

    private void ConfirmSelectionAndClose()
    {
        if (_singleRevisionMode)
        {
            if (_revListBox.SelectedItem is SelectableMergeLogRow sel)
                Close(sel.Candidate.LogEntry.Revision.ToString());
            else
                Close(null);
            return;
        }

        var checkedRevs = _allRows
            .Where(r => r.IsChecked)
            .Select(r => r.Candidate.LogEntry.Revision)
            .ToList();

        // Convenience fallback: if user highlighted unmerged row(s) without ticking checkbox and clicked OK
        if (checkedRevs.Count == 0 && _revListBox.SelectedItems is { Count: > 0 } highlighted)
        {
            checkedRevs = highlighted
                .OfType<SelectableMergeLogRow>()
                .Where(r => !r.Candidate.IsAlreadyMerged)
                .Select(r => r.Candidate.LogEntry.Revision)
                .ToList();
        }

        var spec = SvnClientService.FormatCompactRevisionRanges(checkedRevs);
        Close(spec);
    }

    public void SuppressStopOnCopyReloadAndSet(bool value)
    {
        _suppressStopOnCopyEvent = true;
        try { _stopOnCopyCheck.IsChecked = value; }
        finally { _suppressStopOnCopyEvent = false; }
    }

    private static List<long> ParseInitialRevisions(string? spec)
    {
        var list = new List<long>();
        if (string.IsNullOrWhiteSpace(spec)) return list;

        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var atIdx = part.IndexOf('@');
            var clean = (atIdx > 0 ? part[..atIdx] : part).Trim().TrimStart('r');
            var dash = clean.IndexOf('-');
            if (dash > 0 &&
                long.TryParse(clean[..dash], out long a) &&
                long.TryParse(clean[(dash + 1)..], out long b) &&
                Math.Abs(b - a) <= 5000)
            {
                for (long r = Math.Min(a, b); r <= Math.Max(a, b); r++)
                    list.Add(r);
            }
            else if (long.TryParse(clean, out long single))
            {
                list.Add(single);
            }
        }
        return list;
    }

    private static DataGridTemplateColumn MakePathColumn(
        string header,
        double width,
        double minWidth,
        IComparer comparer,
        Func<PickerChangedPathRow, Control> cellBuilder)
    {
        return new DataGridTemplateColumn
        {
            Header = header,
            Width = new DataGridLength(width, DataGridLengthUnitType.Pixel),
            MinWidth = minWidth,
            CanUserResize = true,
            CanUserSort = true,
            CustomSortComparer = comparer,
            CellTemplate = new FuncDataTemplate<PickerChangedPathRow>((r, _) => r is null ? new Panel() : cellBuilder(r))
        };
    }

    private sealed class PathComparer(Comparison<PickerChangedPathRow> comparison) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is not PickerChangedPathRow a) return -1;
            if (y is not PickerChangedPathRow b) return 1;
            return comparison(a, b);
        }
    }

    private static void AddHeaderCell(Grid grid, int col, string title)
    {
        var tb = new TextBlock
        {
            Text = title,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    private static string NormalizeRepoPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var p = path.Trim().Replace('\\', '/');
        if (!p.StartsWith('/')) p = "/" + p;
        if (p.Length > 1) p = p.TrimEnd('/');
        return p;
    }

    private static bool IsAncestorPath(string ancestor, string child)
    {
        if (ancestor == "/") return child.Length > 1 && child.StartsWith('/');
        return child.Length > ancestor.Length &&
               child.StartsWith(ancestor, StringComparison.Ordinal) &&
               child[ancestor.Length] == '/';
    }
}

/// <summary>
/// Lightweight TortoiseSVN-style Remote URL Folder Picker modal (`...` button in Merge / Branch / Switch dialogs).
/// </summary>
public sealed class RepoUrlPickerWindow : Window
{
    public sealed class UrlNode
    {
        public required string Name { get; init; }
        public required string FullUrl { get; init; }
        public bool IsPlaceholder { get; init; }
        public bool IsLoaded { get; set; }
        public ObservableCollection<UrlNode> Children { get; } = [];
    }

    private readonly string _initialUrl;
    private readonly ObservableCollection<UrlNode> _roots = [];
    private readonly TextBox _urlBox;
    private readonly TreeView _treeView;
    private readonly TextBlock _statusLabel;

    public RepoUrlPickerWindow(string initialUrl)
    {
        _initialUrl = initialUrl.Trim().TrimEnd('/');
        Title = "选择版本库 URL - CrossSVN";
        Width = 660;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _urlBox = new TextBox { Text = _initialUrl, HorizontalAlignment = HorizontalAlignment.Stretch };
        var goBtn = UiKit.MakeButton("前往", async (_, _) => await LoadRootAsync(_urlBox.Text ?? string.Empty));

        _statusLabel = new TextBlock { Text = "正在连接版本库...", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

        _treeView = new TreeView
        {
            ItemsSource = _roots,
            ItemTemplate = new FuncTreeDataTemplate<UrlNode>(
                (node, _) =>
                {
                    if (node is null) return new Panel();
                    return new TextBlock
                    {
                        Text = node.IsPlaceholder ? node.Name : $"📁 {node.Name}",
                        FontStyle = node.IsPlaceholder ? FontStyle.Italic : FontStyle.Normal,
                        Opacity = node.IsPlaceholder ? 0.65 : 1.0,
                        Margin = new Thickness(2, 1)
                    };
                },
                node => node.Children)
        };

        _treeView.AddHandler(TreeViewItem.ExpandedEvent, async (_, e) =>
        {
            if (e.Source is TreeViewItem { DataContext: UrlNode node } && !node.IsLoaded && !node.IsPlaceholder)
                await ExpandFolderNodeAsync(node);
        });

        _treeView.SelectionChanged += (_, _) =>
        {
            if (_treeView.SelectedItem is UrlNode sel && !sel.IsPlaceholder)
                _urlBox.Text = sel.FullUrl;
        };

        _treeView.DoubleTapped += (_, _) =>
        {
            if (_treeView.SelectedItem is UrlNode sel && !sel.IsPlaceholder)
                Close(sel.FullUrl);
        };

        var okBtn = UiKit.MakePrimaryButton("确定(O)", (_, _) => Close(_urlBox.Text?.Trim()));
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close(null));

        Content = new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                    Margin = new Thickness(0, 0, 0, 8),
                    Children =
                    {
                        new TextBlock { Text = "URL:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                        new Border { Child = _urlBox, [Grid.ColumnProperty] = 1 },
                        new Border { Margin = new Thickness(6, 0, 0, 0), Child = goBtn, [Grid.ColumnProperty] = 2 }
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Margin = new Thickness(0, 8, 0, 0),
                    Children =
                    {
                        _statusLabel,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { okBtn, cancelBtn },
                            [Grid.ColumnProperty] = 1
                        }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                UiKit.MakeSectionBorder(_treeView)
            }
        };

        Opened += async (_, _) => await LoadRootAsync(_initialUrl);
    }

    private async Task LoadRootAsync(string rawUrl)
    {
        var url = rawUrl.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(url)) return;

        try
        {
            _statusLabel.Text = "正在读取版本库根目录...";
            var info = await AppRuntime.Instance.Svn.GetInfoAsync(url);
            var rootUrl = !string.IsNullOrEmpty(info?.RepositoryRoot) ? info.RepositoryRoot.TrimEnd('/') : url;

            _roots.Clear();
            var rootNode = new UrlNode { Name = rootUrl, FullUrl = rootUrl };
            rootNode.Children.Add(new UrlNode { Name = "正在加载...", FullUrl = "", IsPlaceholder = true });
            _roots.Add(rootNode);

            await ExpandFolderNodeAsync(rootNode);
            _statusLabel.Text = "双击目录或选中后点击确定";
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"读取失败: {ex.Message}";
        }
    }

    private async Task ExpandFolderNodeAsync(UrlNode node)
    {
        node.IsLoaded = true;
        try
        {
            var entries = await AppRuntime.Instance.Svn.ListRemoteAsync(node.FullUrl, "HEAD");
            node.Children.Clear();
            foreach (var dir in entries.Where(e => e.IsDirectory))
            {
                var child = new UrlNode { Name = dir.Name, FullUrl = dir.FullUrl };
                child.Children.Add(new UrlNode { Name = "正在加载...", FullUrl = "", IsPlaceholder = true });
                node.Children.Add(child);
            }
        }
        catch (Exception ex)
        {
            node.Children.Clear();
            node.Children.Add(new UrlNode { Name = $"加载失败: {ex.Message}", FullUrl = "", IsPlaceholder = true });
        }
    }
}
