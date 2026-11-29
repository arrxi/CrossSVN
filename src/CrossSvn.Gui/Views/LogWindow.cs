using System.Collections;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Full-featured Show Log Analyzer (FR-05-01 & FR-05-02 P0):
/// Classic 3-pane layout, SQLite local cache with explicit boundary banner (`Next 100` / `Fetch All`),
/// instant search/regex/author filter, TortoiseSVN-style affected vs unrelated changed paths distinction
/// with copy-history lineage tracking and `仅显示影响的路径` filter (unchecked by default),
/// Revert changes from revision, and discrete multi-revision file export.
/// </summary>
public sealed class LogWindow : Window
{
    public sealed record ChangedPathRow(
        long Revision,
        SvnChangedPath Item,
        bool IsRelated);

    private readonly string _targetPathOrUrl;
    private string _repoKey = string.Empty;
    private string _repoRootUrl = string.Empty;
    private string _targetRepoRelPath = string.Empty;
    private readonly Dictionary<long, string> _targetPathByRevision = [];
    private List<ChangedPathRow> _allCurrentRevisionPaths = [];

    private readonly ObservableCollection<SvnLogEntry> _revisions = [];
    private readonly ObservableCollection<ChangedPathRow> _visibleChangedPaths = [];

    private readonly TextBlock _cacheBannerText;
    private readonly TextBox _searchBox;
    private readonly TextBox _authorBox;
    private readonly CheckBox _regexCheck;
    private readonly CheckBox _stopOnCopyCheck;
    private readonly CheckBox _onlyAffectedPathsCheck;
    private readonly TextBlock _changedPathsHeaderText;
    private readonly TextBox _messageDetailBox;
    private readonly ListBox _revListBox;
    private readonly DataGrid _pathsGrid;

    public LogWindow(string pathOrUrl)
    {
        _targetPathOrUrl = pathOrUrl;
        Title = $"CrossSVN - 查看版本日志 (Show Log) - {pathOrUrl}";
        Width = 1040;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _cacheBannerText = new TextBlock
        {
            Text = "正在初始化本地 SQLite 日志缓存...",
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.Medium,
            FontSize = 12.5
        };
        _cacheBannerText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("InfoBannerFgBrush");

        var fetchNextBtn = UiKit.MakeButton("加载下 100 条", async (_, _) => await FetchMoreFromServerAsync(100));
        var fetchAllBtn = UiKit.MakeButton("拉取全部历史", async (_, _) => await FetchMoreFromServerAsync(0));
        var refreshHeadBtn = UiKit.MakePrimaryButton("同步最新提交", async (_, _) => await RefreshLatestLogsAsync());

        _searchBox = new TextBox { Width = 250, Watermark = "搜索备注、路径、版本号或单号..." };
        _searchBox.TextChanged += (_, _) => QueryLocalSqliteCache();

        _authorBox = new TextBox { Width = 140, Watermark = "按作者过滤..." };
        _authorBox.TextChanged += (_, _) => QueryLocalSqliteCache();

        _regexCheck = new CheckBox { Content = "正则匹配", IsChecked = false };
        _regexCheck.IsCheckedChanged += (_, _) => QueryLocalSqliteCache();

        _stopOnCopyCheck = new CheckBox { Content = "在分支复制点停止 (--stop-on-copy)", IsChecked = false };
        _stopOnCopyCheck.IsCheckedChanged += async (_, _) =>
        {
            QueryLocalSqliteCache();
            if (!string.IsNullOrEmpty(_repoKey))
                await RefreshLatestLogsAsync();
        };

        // Unchecked by default per TortoiseSVN & user requirement ("仅显示影响的路径"，默认不选中)
        _onlyAffectedPathsCheck = new CheckBox
        {
            Content = "仅显示影响的路径",
            IsChecked = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        _onlyAffectedPathsCheck.IsCheckedChanged += (_, _) => RefreshChangedPathsView();

        _changedPathsHeaderText = new TextBlock
        {
            Text = "提交文件列表",
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        // Top Pane: Revisions Virtualized List
        _revListBox = new ListBox
        {
            ItemsSource = _revisions,
            SelectionMode = SelectionMode.Multiple,
            ItemTemplate = new FuncDataTemplate<SvnLogEntry>((entry, _) =>
            {
                if (entry is null) return new Panel();
                var singleLineMsg = entry.Message.Replace("\r", "").Replace("\n", " ");
                var grid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("85,130,165,*"),
                    Margin = new Thickness(4, 2)
                };
                grid.Children.Add(new TextBlock { Text = $"r{entry.Revision}", FontWeight = FontWeight.Bold, Foreground = UiKit.ThemeBrush("AccentRevBrush", "#1D4ED8") });
                var authorTxt = new TextBlock { Text = entry.Author, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(authorTxt, 1);
                grid.Children.Add(authorTxt);

                var dateTxt = new TextBlock { Text = entry.Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), Opacity = 0.8 };
                Grid.SetColumn(dateTxt, 2);
                grid.Children.Add(dateTxt);

                var msgTxt = new TextBlock { Text = singleLineMsg, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(msgTxt, 3);
                grid.Children.Add(msgTxt);

                var menu = new ContextMenu();
                var revertRevItem = new MenuItem { Header = $"回滚 r{entry.Revision} 的改动 (Revert changes from this revision)" };
                revertRevItem.Click += async (_, _) => await RevertSelectedRevisionsAsync();

                var unifiedDiffItem = new MenuItem { Header = $"查看 r{entry.Revision} 整次提交着色补丁 (Unified Diff)" };
                unifiedDiffItem.Click += async (_, _) =>
                {
                    var diffText = await AppRuntime.Instance.Svn.GetUnifiedDiffAsync(_targetPathOrUrl, entry.Revision.ToString());
                    DiffMergeWindow.CreateForPatchPreview(
                        string.IsNullOrEmpty(diffText) ? "(无文本差异)" : diffText,
                        $"r{entry.Revision} Unified Diff").Show(this);
                };

                var editLogPropItem = new MenuItem { Header = $"修改 r{entry.Revision} 历史提交备注 (svn:log)..." };
                editLogPropItem.Click += async (_, _) =>
                {
                    var updated = await UiKit.PromptTextAsync(this, $"编辑 r{entry.Revision} 提交备注", "输入新提交说明（需服务端开启 pre-revprop-change 钩子）：", entry.Message);
                    if (updated is null) return;
                    var res = await AppRuntime.Instance.Svn.EditRevisionPropertyAsync(_repoRootUrl, entry.Revision, "svn:log", updated);
                    if (res.IsSuccess) await RefreshLatestLogsAsync();
                    else await UiKit.ShowInfoAsync(this, "修改历史属性失败", res.StandardError);
                };

                var exportRevsItem = new MenuItem { Header = "合并导出所选(含离散)版本变更文件树..." };
                exportRevsItem.Click += async (_, _) => await ExportSelectedRevisionsChangedFilesAsync();

                menu.Items.Add(revertRevItem);
                menu.Items.Add(unifiedDiffItem);
                menu.Items.Add(editLogPropItem);
                menu.Items.Add(exportRevsItem);
                grid.ContextMenu = menu;

                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_revListBox, ScrollBarVisibility.Disabled);
        _revListBox.SelectionChanged += (_, _) => OnRevisionSelected();

        // Middle Pane: Full Commit Message
        _messageDetailBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Watermark = "点选上方版本记录查看完整提交备注..."
        };

        // Bottom Pane: Changed Paths in Selected Revision (distinguishing Related vs Unrelated + resizable columns)
        _pathsGrid = BuildChangedPathsGrid();

        var pathsTopToolbar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 3),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children =
                {
                    _changedPathsHeaderText,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Margin = new Thickness(12, 0, 0, 0),
                        Children = { _onlyAffectedPathsCheck },
                        [Grid.ColumnProperty] = 1
                    }
                }
            }
        };
        pathsTopToolbar[!Border.BackgroundProperty] = new DynamicResourceExtension("ListHeaderBgBrush");
        pathsTopToolbar[!Border.BorderBrushProperty] = new DynamicResourceExtension("ListHeaderBorderBrush");

        // Bottom Action Bar
        var graphStatsBtn = UiKit.MakeButton("🌿 分支演进图谱与统计...", (_, _) => new RevisionGraphStatsWindow(_targetPathOrUrl).Show(this));
        var compareTwoBtn = UiKit.MakeButton("🔍 对比所选两版本...", async (_, _) =>
        {
            var sel = _revListBox.SelectedItems?.Cast<SvnLogEntry>().Select(r => r.Revision).OrderBy(r => r).ToList() ?? [];
            if (sel.Count < 2)
            {
                await UiKit.ShowInfoAsync(this, "请多选两个版本", "请按住 Ctrl / Cmd 在上方列表选中两个版本，即可对比期间全部增删改清单并导出增量包！");
                return;
            }
            var target = !string.IsNullOrEmpty(_repoRootUrl) ? _repoRootUrl : _targetPathOrUrl;
            new CompareRevisionsWindow(target, sel.First().ToString(), sel.Last().ToString()).Show(this);
        });
        var revertBtn = UiKit.MakeButton("回滚所选版本改动", async (_, _) => await RevertSelectedRevisionsAsync());
        var exportBtn = UiKit.MakeButton("导出所选版本变更包...", async (_, _) => await ExportSelectedRevisionsChangedFilesAsync());
        var closeBtn = UiKit.MakeButton("关闭", (_, _) => Close());

        var cacheBannerBorder = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6),
            Margin = new Thickness(0, 0, 0, 8),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
                Children =
                {
                    _cacheBannerText,
                    new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { fetchNextBtn }, [Grid.ColumnProperty] = 1 },
                    new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { fetchAllBtn }, [Grid.ColumnProperty] = 2 },
                    new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { refreshHeadBtn }, [Grid.ColumnProperty] = 3 }
                }
            }
        };
        cacheBannerBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("InfoBannerBgBrush");
        cacheBannerBorder[!Border.BorderBrushProperty] = new DynamicResourceExtension("InfoBannerBorderBrush");

        var filterBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                _searchBox,
                new Border { Width = 8 },
                _authorBox,
                new Border { Width = 10 },
                _regexCheck,
                new Border { Width = 14 },
                _stopOnCopyCheck
            }
        };

        var topRevPane = UiKit.MakeSectionBorder(_revListBox);
        var splitter1 = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Rows,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(splitter1, 1);

        var msgBorder = UiKit.MakeSectionBorder(_messageDetailBox);
        Grid.SetRow(msgBorder, 2);

        var splitter2 = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Rows,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(splitter2, 3);

        var pathsBorder = UiKit.MakeSectionBorder(
            new DockPanel
            {
                Children =
                {
                    new Panel { Children = { pathsTopToolbar }, [DockPanel.DockProperty] = Dock.Top },
                    _pathsGrid
                }
            });
        Grid.SetRow(pathsBorder, 4);

        var threePaneGrid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(2.0, GridUnitType.Star) { MinHeight = 90 },
                new RowDefinition(5, GridUnitType.Pixel),
                new RowDefinition(0.95, GridUnitType.Star) { MinHeight = 55 },
                new RowDefinition(5, GridUnitType.Pixel),
                new RowDefinition(1.85, GridUnitType.Star) { MinHeight = 110 }
            },
            Children =
            {
                topRevPane,
                splitter1,
                msgBorder,
                splitter2,
                pathsBorder
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                new StackPanel { Children = { cacheBannerBorder, filterBar }, [DockPanel.DockProperty] = Dock.Top },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children = { graphStatsBtn, compareTwoBtn, revertBtn, exportBtn, closeBtn },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                threePaneGrid
            }
        };

        Opened += async (_, _) => await InitializeAndLoadAsync();
    }

    private DataGrid BuildChangedPathsGrid()
    {
        var grid = new DataGrid
        {
            ItemsSource = _visibleChangedPaths,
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
            header: "动作",
            width: 72,
            minWidth: 52,
            comparer: new PathRowComparer((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Item.Action, b.Item.Action)),
            cellBuilder: row =>
            {
                IBrush fg = !row.IsRelated
                    ? UiKit.ThemeBrush("MutedTextBrush", "#64748B")
                    : row.Item.Action switch
                    {
                        "A" => UiKit.ThemeBrush("SuccessTextBrush", "#15803D"),
                        "D" => UiKit.ThemeBrush("DangerTextBrush", "#DC2626"),
                        "R" => UiKit.ThemeBrush("WarnTextBrush", "#B45309"),
                        _ => UiKit.ThemeBrush("AccentRevBrush", "#1D4ED8")
                    };

                var tb = new TextBlock
                {
                    Text = row.Item.Action,
                    Foreground = fg,
                    FontWeight = row.IsRelated ? FontWeight.Bold : FontWeight.Normal,
                    Opacity = row.IsRelated ? 1.0 : 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                return AttachChangedPathContextMenu(tb, grid, row);
            }));

        grid.Columns.Add(MakePathColumn(
            header: "相关性",
            width: 88,
            minWidth: 62,
            comparer: new PathRowComparer((a, b) => b.IsRelated.CompareTo(a.IsRelated)),
            cellBuilder: row =>
            {
                var tb = new TextBlock
                {
                    Text = row.IsRelated ? "● 相关" : "○ 不相关",
                    Foreground = row.IsRelated
                        ? UiKit.ThemeBrush("SuccessTextBrush", "#15803D")
                        : UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
                    FontWeight = row.IsRelated ? FontWeight.SemiBold : FontWeight.Normal,
                    Opacity = row.IsRelated ? 1.0 : 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTip.SetTip(tb, row.IsRelated
                    ? "受影响路径：与当前查看的文件(夹)直接相关"
                    : "同版本其他路径：同一提交中修改但不在当前查看路径范围内");
                return AttachChangedPathContextMenu(tb, grid, row);
            }));

        grid.Columns.Add(MakePathColumn(
            header: "路径",
            width: 560,
            minWidth: 140,
            comparer: new PathRowComparer((a, b) =>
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
                    Opacity = row.IsRelated ? 1.0 : 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTip.SetTip(tb, row.Item.Path);
                return AttachChangedPathContextMenu(tb, grid, row);
            }));

        grid.Columns.Add(MakePathColumn(
            header: "复制来源 / 类型",
            width: 240,
            minWidth: 80,
            comparer: new PathRowComparer((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Item.CopyFromPath ?? a.Item.Kind, b.Item.CopyFromPath ?? b.Item.Kind)),
            cellBuilder: row =>
            {
                var copyInfo = row.Item.CopyFromPath is not null
                    ? $"自 {row.Item.CopyFromPath}@r{row.Item.CopyFromRevision}"
                    : row.Item.Kind;
                var tb = new TextBlock
                {
                    Text = copyInfo,
                    Foreground = UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
                    Opacity = row.IsRelated ? 0.9 : 0.55,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                if (row.Item.CopyFromPath is not null)
                    ToolTip.SetTip(tb, copyInfo);
                return AttachChangedPathContextMenu(tb, grid, row);
            }));

        grid.DoubleTapped += async (_, ev) =>
        {
            var src = ev.Source as Visual;
            if (src?.FindAncestorOfType<DataGridColumnHeader>() is not null)
                return;
            if (src?.FindAncestorOfType<DataGridRow>() is null)
                return;

            if (grid.SelectedItem is ChangedPathRow row)
                await OpenChangedPathDiffAsync(row);
        };

        return grid;
    }

    private Control AttachChangedPathContextMenu(TextBlock cellText, DataGrid grid, ChangedPathRow row)
    {
        var host = new Border
        {
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = cellText
        };

        var menu = new ContextMenu();
        var diffFileItem = new MenuItem { Header = "对比此版本改动 (Diff with previous)" };
        diffFileItem.Click += async (_, _) =>
        {
            grid.SelectedItem = row;
            await OpenChangedPathDiffAsync(row);
        };

        var extDiffFileItem = new MenuItem { Header = "🔧 用外部第三方工具对比 (External Diff)" };
        extDiffFileItem.Click += async (_, _) =>
        {
            grid.SelectedItem = row;
            await OpenChangedPathDiffAsync(row, forceExternal: true);
        };

        var blameFileItem = new MenuItem { Header = "代码逐行溯源查看器 (SVN Blame)..." };
        blameFileItem.Click += (_, _) =>
        {
            grid.SelectedItem = row;
            if (!string.IsNullOrEmpty(_repoRootUrl))
            {
                var fullUrl = $"{_repoRootUrl.TrimEnd('/')}/{row.Item.Path.TrimStart('/')}";
                new BlameWindow(fullUrl, row.Revision.ToString()).Show(this);
            }
        };

        var restoreFileItem = new MenuItem { Header = "仅将该文件恢复至此版本 (自动备份当前文件至废纸篓)" };
        restoreFileItem.Click += async (_, _) =>
        {
            grid.SelectedItem = row;
            await RestoreSingleFileAsync(row);
        };

        var copyPathItem = new MenuItem { Header = "复制仓库相对路径" };
        copyPathItem.Click += async (_, _) =>
        {
            if (Clipboard is not null)
                await Clipboard.SetTextAsync(row.Item.Path);
        };

        menu.Items.Add(diffFileItem);
        menu.Items.Add(extDiffFileItem);
        menu.Items.Add(blameFileItem);
        menu.Items.Add(restoreFileItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(copyPathItem);
        host.ContextMenu = menu;
        return host;
    }

    private static DataGridTemplateColumn MakePathColumn(
        string header,
        double width,
        double minWidth,
        IComparer comparer,
        Func<ChangedPathRow, Control> cellBuilder)
    {
        return new DataGridTemplateColumn
        {
            Header = header,
            Width = new DataGridLength(width, DataGridLengthUnitType.Pixel),
            MinWidth = minWidth,
            CanUserResize = true,
            CanUserSort = true,
            CustomSortComparer = comparer,
            CellTemplate = new FuncDataTemplate<ChangedPathRow>((r, _) => r is null ? new Panel() : cellBuilder(r))
        };
    }

    private sealed class PathRowComparer(Comparison<ChangedPathRow> comparison) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is not ChangedPathRow a) return -1;
            if (y is not ChangedPathRow b) return 1;
            return comparison(a, b);
        }
    }

    private async Task InitializeAndLoadAsync()
    {
        var info = await AppRuntime.Instance.Svn.GetInfoAsync(_targetPathOrUrl);
        _repoRootUrl = info?.RepositoryRoot ?? _targetPathOrUrl;
        _repoKey = !string.IsNullOrEmpty(info?.Url) ? info.Url : _targetPathOrUrl;
        _targetRepoRelPath = ResolveTargetRepoRelativePath(info);

        QueryLocalSqliteCache();
        await RefreshLatestLogsAsync();
    }

    private async Task RefreshLatestLogsAsync()
    {
        try
        {
            var fetched = await AppRuntime.Instance.Svn.GetLogAsync(
                _targetPathOrUrl,
                startRev: "HEAD",
                endRev: "1",
                limit: 100,
                stopOnCopy: _stopOnCopyCheck.IsChecked == true);

            AppRuntime.Instance.Cache.UpsertLogs(_repoKey, fetched);
            QueryLocalSqliteCache();
        }
        catch (Exception ex)
        {
            _cacheBannerText.Text = $"远端拉取失败（当前处于离线缓存阅读模式）: {ex.Message}";
        }
    }

    private async Task FetchMoreFromServerAsync(int batchLimit)
    {
        try
        {
            var summary = AppRuntime.Instance.Cache.GetLogCacheSummary(_repoKey);
            if (summary.MinRevision == 1)
            {
                _cacheBannerText.Text = $"{summary.DisplayBanner}（已完整拉取至仓库初始版本 r1）";
                return;
            }
            if (_stopOnCopyCheck.IsChecked == true && summary.MinRevision.HasValue)
            {
                var allCached = AppRuntime.Instance.Cache.QueryCachedLogs(_repoKey, null, null, false);
                var stopRev = FindCopyBoundaryRevision(allCached);
                if (stopRev.HasValue && summary.MinRevision.Value <= stopRev.Value)
                {
                    _cacheBannerText.Text = $"{summary.DisplayBanner}（已在分支复制点 r{stopRev.Value} 停止）";
                    return;
                }
            }

            var nextStart = summary.MinRevision is > 1 ? summary.MinRevision.Value.ToString() : "HEAD";
            var effectiveLimit = (batchLimit > 0 && summary.MinRevision is > 1) ? batchLimit + 1 : batchLimit;

            var fetched = await AppRuntime.Instance.Svn.GetLogAsync(
                _targetPathOrUrl,
                startRev: nextStart,
                endRev: "1",
                limit: effectiveLimit,
                stopOnCopy: _stopOnCopyCheck.IsChecked == true);

            AppRuntime.Instance.Cache.UpsertLogs(_repoKey, fetched);
            QueryLocalSqliteCache();
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "拉取更多历史失败", ex.Message);
        }
    }

    private void QueryLocalSqliteCache()
    {
        if (string.IsNullOrEmpty(_repoKey)) return;
        var summary = AppRuntime.Instance.Cache.GetLogCacheSummary(_repoKey);
        _cacheBannerText.Text = summary.DisplayBanner;

        // Build full historical copy/rename path lineage across all cached revisions for accurate related-path tracking
        var allLogs = AppRuntime.Instance.Cache.QueryCachedLogs(_repoKey, null, null, false);
        RebuildHistoricalTargetPaths(allLogs);

        var results = AppRuntime.Instance.Cache.QueryCachedLogs(
            _repoKey,
            searchQuery: _searchBox.Text?.Trim(),
            authorFilter: _authorBox.Text?.Trim(),
            useRegex: _regexCheck.IsChecked == true);

        long? stopRev = _stopOnCopyCheck.IsChecked == true ? FindCopyBoundaryRevision(allLogs) : null;

        _revisions.Clear();
        foreach (var r in results)
        {
            if (stopRev.HasValue && r.Revision < stopRev.Value)
                continue;
            _revisions.Add(r);
        }
        if (_revisions.Count > 0)
            _revListBox.SelectedIndex = 0;
        else
            OnRevisionSelected();
    }

    private long? FindCopyBoundaryRevision(IReadOnlyList<SvnLogEntry> allLogsNewestFirst)
    {
        if (string.IsNullOrEmpty(_targetRepoRelPath) || _targetRepoRelPath == "/")
            return null;

        foreach (var entry in allLogsNewestFirst.OrderByDescending(e => e.Revision))
        {
            foreach (var cp in entry.ChangedPaths)
            {
                if (string.IsNullOrEmpty(cp.CopyFromPath)) continue;
                var normPath = NormalizeRepoPath(cp.Path);
                if (string.Equals(normPath, _targetRepoRelPath, StringComparison.Ordinal) ||
                    IsAncestorPath(normPath, _targetRepoRelPath))
                {
                    return entry.Revision;
                }
            }
        }
        return null;
    }

    private void RebuildHistoricalTargetPaths(IReadOnlyList<SvnLogEntry> allLogsNewestFirst)
    {
        _targetPathByRevision.Clear();
        if (string.IsNullOrEmpty(_targetRepoRelPath)) return;

        var currentTarget = _targetRepoRelPath;
        foreach (var entry in allLogsNewestFirst.OrderByDescending(e => e.Revision))
        {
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

    private void OnRevisionSelected()
    {
        var selectedRevs = _revListBox.SelectedItems?.Cast<SvnLogEntry>().OrderByDescending(r => r.Revision).ToList() ?? [];
        if (selectedRevs.Count == 0 && _revListBox.SelectedItem is SvnLogEntry single)
            selectedRevs.Add(single);

        if (selectedRevs.Count == 0)
        {
            _messageDetailBox.Text = string.Empty;
            _allCurrentRevisionPaths = [];
            RefreshChangedPathsView();
            return;
        }

        if (selectedRevs.Count == 1)
        {
            var selected = selectedRevs[0];
            _messageDetailBox.Text = $"[r{selected.Revision}] {selected.Author} @ {selected.Date.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n\n{selected.Message}";
        }
        else
        {
            _messageDetailBox.Text = string.Join(
                "\n\n────────────────────────────────────────\n\n",
                selectedRevs.Select(s => $"[r{s.Revision}] {s.Author} @ {s.Date.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n{s.Message}"));
        }

        var rows = new List<ChangedPathRow>();
        foreach (var rev in selectedRevs)
        {
            var effectiveTarget = _targetPathByRevision.GetValueOrDefault(rev.Revision, _targetRepoRelPath);
            foreach (var cp in rev.ChangedPaths)
            {
                bool related = IsChangedPathRelated(cp, effectiveTarget);
                rows.Add(new ChangedPathRow(rev.Revision, cp, related));
            }
        }

        // Order related (affected) paths first, then unrelated paths, preserving alphabetical order within each group
        _allCurrentRevisionPaths = rows
            .OrderByDescending(r => r.IsRelated)
            .ThenBy(r => r.Item.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        RefreshChangedPathsView();
    }

    private void RefreshChangedPathsView()
    {
        _visibleChangedPaths.Clear();
        bool onlyAffected = _onlyAffectedPathsCheck.IsChecked == true;

        int relatedCount = _allCurrentRevisionPaths.Count(r => r.IsRelated);
        int unrelatedCount = _allCurrentRevisionPaths.Count - relatedCount;

        foreach (var row in _allCurrentRevisionPaths)
        {
            if (onlyAffected && !row.IsRelated)
                continue;
            _visibleChangedPaths.Add(row);
        }

        if (_allCurrentRevisionPaths.Count == 0)
        {
            _changedPathsHeaderText.Text = "提交文件列表";
        }
        else if (onlyAffected)
        {
            _changedPathsHeaderText.Text = $"提交文件列表（仅显示影响的路径：{relatedCount} / 共 {_allCurrentRevisionPaths.Count} 项）";
        }
        else if (unrelatedCount > 0)
        {
            _changedPathsHeaderText.Text = $"提交文件列表（共 {_allCurrentRevisionPaths.Count} 项：相关 {relatedCount} 项，不相关 {unrelatedCount} 项）";
        }
        else
        {
            _changedPathsHeaderText.Text = $"提交文件列表（共 {_allCurrentRevisionPaths.Count} 项，全部相关）";
        }
    }

    public static bool IsChangedPathRelated(SvnChangedPath cp, string effectiveTarget)
    {
        if (string.IsNullOrEmpty(effectiveTarget) || effectiveTarget == "/")
            return true;

        var p = NormalizeRepoPath(cp.Path);
        if (string.Equals(p, effectiveTarget, StringComparison.Ordinal))
            return true;

        // Descendant inside target folder
        if (IsAncestorPath(effectiveTarget, p))
            return true;

        // Parent/ancestor directory itself was copied, added, deleted, or replaced as a whole
        if (IsAncestorPath(p, effectiveTarget) && cp.Action is "A" or "D" or "R")
            return true;

        return false;
    }

    private static string ResolveTargetRepoRelativePath(SvnInfo? info)
    {
        if (info is null) return string.Empty;

        if (!string.IsNullOrWhiteSpace(info.RelativeUrl))
        {
            var rel = info.RelativeUrl.Trim();
            if (rel.StartsWith('^')) rel = rel[1..];
            return NormalizeRepoPath(Uri.UnescapeDataString(rel));
        }

        if (!string.IsNullOrWhiteSpace(info.Url) &&
            !string.IsNullOrWhiteSpace(info.RepositoryRoot) &&
            info.Url.StartsWith(info.RepositoryRoot, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = Uri.UnescapeDataString(info.Url[info.RepositoryRoot.Length..]);
            return NormalizeRepoPath(suffix);
        }

        return string.Empty;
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

    private async Task OpenChangedPathDiffAsync(ChangedPathRow row, bool forceExternal = false)
    {
        if (string.IsNullOrEmpty(_repoRootUrl)) return;
        var cp = row.Item;
        var fullUrl = $"{_repoRootUrl.TrimEnd('/')}/{cp.Path.TrimStart('/')}";
        var prevRev = cp.Action == "A" && string.IsNullOrEmpty(cp.CopyFromPath)
            ? "EMPTY"
            : (row.Revision - 1).ToString();
        await DialogRouter.OpenOrLaunchDiffAsync(this, fullUrl, prevRev, row.Revision.ToString(), forceExternal);
    }

    private async Task RestoreSingleFileAsync(ChangedPathRow row)
    {
        var cp = row.Item;
        string? candidate = null;

        if (File.Exists(_targetPathOrUrl) &&
            string.Equals(Path.GetFileName(_targetPathOrUrl), Path.GetFileName(cp.Path), StringComparison.OrdinalIgnoreCase))
        {
            candidate = _targetPathOrUrl;
        }
        else
        {
            var searchRoot = Directory.Exists(_targetPathOrUrl)
                ? _targetPathOrUrl
                : (File.Exists(_targetPathOrUrl) ? Path.GetDirectoryName(_targetPathOrUrl) : null);

            if (!string.IsNullOrEmpty(searchRoot) && Directory.Exists(searchRoot))
            {
                var fileName = Path.GetFileName(cp.Path);
                candidate = Directory.EnumerateFiles(searchRoot, fileName, SearchOption.AllDirectories).FirstOrDefault();
            }
        }

        if (candidate is null)
        {
            await UiKit.ShowInfoAsync(this, "未找到对应本地文件", $"当前工作副本下未定位到 {Path.GetFileName(cp.Path)}。");
            return;
        }

        var res = await AppRuntime.Instance.Svn.RestoreFileToRevisionAsync(candidate, row.Revision, backupCurrentToTrash: true);
        if (res.IsSuccess)
            await UiKit.ShowInfoAsync(this, "恢复成功", $"已将 {Path.GetFileName(cp.Path)} 恢复至 r{row.Revision}（原本地内容已安全备份至废纸篓）。");
    }

    private async Task RevertSelectedRevisionsAsync()
    {
        if (!Directory.Exists(_targetPathOrUrl) && !File.Exists(_targetPathOrUrl))
        {
            await UiKit.ShowInfoAsync(this, "需要本地工作副本", "回滚改动需要在本地受控工作副本上触发。");
            return;
        }

        var revs = _revListBox.SelectedItems?.Cast<SvnLogEntry>().Select(r => r.Revision).ToList() ?? [];
        if (revs.Count == 0) return;

        var wcDir = Directory.Exists(_targetPathOrUrl) ? _targetPathOrUrl : Path.GetDirectoryName(_targetPathOrUrl)!;
        var progWin = new ProgressWindow(
            $"反向合并回滚版本 ({string.Join(", ", revs.Select(r => $"r{r}"))})",
            wcDir,
            (prog, ct) => AppRuntime.Instance.Svn.RevertChangesFromRevisionsAsync(wcDir, revs, prog, ct));
        progWin.Show(this);
    }

    private async Task ExportSelectedRevisionsChangedFilesAsync()
    {
        var selected = _revListBox.SelectedItems?.Cast<SvnLogEntry>().ToList() ?? [];
        if (selected.Count == 0) return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择增量变更包导出目录" });
        if (folders.Count == 0) return;

        var outDir = folders[0].Path.LocalPath;
        int count = await AppRuntime.Instance.Svn.ExportChangedFilesFromRevisionsAsync(_repoRootUrl, selected, outDir);
        await UiKit.ShowInfoAsync(this, "导出完成", $"已按原目录结构成功合并导出 {count} 个变更文件至:\n{outDir}");
    }
}
