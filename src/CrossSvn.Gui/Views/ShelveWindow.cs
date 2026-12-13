using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Dedicated TortoiseSVN-style Shelve / Checkpoint Dialog:
/// - Top: Changed files list (including unversioned files) with checkboxes, icons, and status coloring
/// - Middle: Existing shelf dropdown + editable shelf name input (create new version on existing shelf or new shelf)
/// - Bottom: Multi-line log message + Shelve (revert WC) / Checkpoint (keep WC) buttons
/// </summary>
public sealed class ShelveWindow : Window
{
    public sealed class CheckableEntry : BatchCheckableRowBase
    {
        public required SvnStatusEntry Entry { get; init; }
    }

    private readonly string _workingCopyPath;
    private readonly HashSet<string>? _preselectedFullPaths;
    private readonly ObservableCollection<CheckableEntry> _localChanges = [];
    private readonly ObservableCollection<string> _existingShelfNames = [];

    private readonly ListBox _changesList;
    private readonly TextBlock _emptyHint;
    private readonly CheckBox _selectAllCheck;
    private readonly TextBox _shelfNameBox;
    private readonly ComboBox _existingShelfCombo;
    private readonly TextBox _logMessageBox;
    private readonly Button _shelveBtn;
    private readonly Button _checkpointBtn;
    private bool _syncingSelectAll;

    public ShelveWindow(string workingCopyPath, IEnumerable<string>? preselectedPaths = null)
    {
        _workingCopyPath = Directory.Exists(workingCopyPath)
            ? Path.GetFullPath(workingCopyPath)
            : (Path.GetDirectoryName(Path.GetFullPath(workingCopyPath)) ?? Environment.CurrentDirectory);

        if (preselectedPaths is not null)
        {
            _preselectedFullPaths = preselectedPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(Path.GetFullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_preselectedFullPaths.Count == 0)
                _preselectedFullPaths = null;
        }

        Title = $"{_workingCopyPath} - 搁置 (Shelve) - CrossSVN";
        Width = 640;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _emptyHint = new TextBlock
        {
            Text = "文件列表为空",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12.5,
            IsVisible = false
        };
        _emptyHint[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedTextBrush");

        var listHeaderGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,110"),
            Margin = new Thickness(8, 4)
        };
        listHeaderGrid.Children.Add(new TextBlock { Text = "路径", FontWeight = FontWeight.SemiBold, FontSize = 12 });
        var stHeader = new TextBlock { Text = "状态", FontWeight = FontWeight.SemiBold, FontSize = 12 };
        Grid.SetColumn(stHeader, 1);
        listHeaderGrid.Children.Add(stHeader);

        var listHeaderBar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = listHeaderGrid
        };
        listHeaderBar[!Border.BackgroundProperty] = new DynamicResourceExtension("ListHeaderBgBrush");
        listHeaderBar[!Border.BorderBrushProperty] = new DynamicResourceExtension("ListHeaderBorderBrush");

        _changesList = new ListBox
        {
            ItemsSource = _localChanges,
            SelectionMode = SelectionMode.Multiple,
            ItemTemplate = new FuncDataTemplate<CheckableEntry>((row, _) =>
            {
                if (row is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110"), Margin = new Thickness(2, 0) };

                var cb = UiKit.CreateBatchCheckBox(_changesList!, row, UpdateButtonsAndSelectAllState);
                var icon = UiKit.CreateFileTypeIcon(row.Entry.FullPath, row.Entry.IsMacOsPackage || Directory.Exists(row.Entry.FullPath));
                var pathTxt = UiKit.CreateStatusPathText(
                    row.Entry.RelativePath,
                    UiKit.StatusBrushKey(row.Entry.ItemStatus),
                    fontSize: 12.5,
                    semiBold: row.Entry.ItemStatus == SvnItemStatus.Conflicted);
                ToolTip.SetTip(pathTxt, row.Entry.FullPath);

                var pathCell = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 8, 0) };
                DockPanel.SetDock(cb, Dock.Left);
                DockPanel.SetDock(icon, Dock.Left);
                pathCell.Children.Add(cb);
                pathCell.Children.Add(icon);
                pathCell.Children.Add(pathTxt);
                grid.Children.Add(pathCell);

                var badge = UiKit.CreateStatusBadge(row.Entry.ItemStatus);
                Grid.SetColumn(badge, 1);
                grid.Children.Add(badge);

                return grid;
            })
        };
        UiKit.EnableBatchCheckListBox<CheckableEntry>(_changesList, UpdateButtonsAndSelectAllState);
        ScrollViewer.SetHorizontalScrollBarVisibility(_changesList, ScrollBarVisibility.Disabled);
        _changesList.DoubleTapped += async (_, _) =>
        {
            if (_changesList.SelectedItem is CheckableEntry sel)
                await DialogRouter.OpenOrLaunchDiffAsync(this, sel.Entry.FullPath);
        };

        var listOverlay = new Grid { Children = { _changesList, _emptyHint } };
        var listDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(listHeaderBar, Dock.Top);
        listDock.Children.Add(listHeaderBar);
        listDock.Children.Add(listOverlay);
        var listFrame = UiKit.MakeSectionBorder(listDock);

        _selectAllCheck = new CheckBox
        {
            Content = "全选/全不选(A)",
            IsChecked = false,
            Margin = new Thickness(0, 6, 0, 6)
        };
        _selectAllCheck.IsCheckedChanged += (_, _) =>
        {
            if (_syncingSelectAll) return;
            bool target = _selectAllCheck.IsChecked == true;
            foreach (var row in _localChanges)
                row.IsChecked = target;
            UpdateButtonsAndSelectAllState();
        };

        _shelfNameBox = new TextBox
        {
            Watermark = "输入新搁置名称，或从右侧下拉选择已有搁置以追加新版本..."
        };
        _shelfNameBox.TextChanged += (_, _) => UpdateButtonsAndSelectAllState();

        _existingShelfCombo = new ComboBox
        {
            ItemsSource = _existingShelfNames,
            PlaceholderText = "已有搁置清单...",
            Width = 200
        };
        _existingShelfCombo.SelectionChanged += (_, _) =>
        {
            if (_existingShelfCombo.SelectedItem is string picked && !string.IsNullOrWhiteSpace(picked))
                _shelfNameBox.Text = picked;
        };

        var shelfNameRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 4, 0, 8),
            Children =
            {
                _shelfNameBox,
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = _existingShelfCombo, [Grid.ColumnProperty] = 1 }
            }
        };

        _logMessageBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 96,
            VerticalContentAlignment = VerticalAlignment.Top,
            Watermark = "可选：输入本次搁置版本的日志说明..."
        };

        _shelveBtn = UiKit.MakePrimaryButton("搁置(S)", async (_, _) => await ExecuteShelveAsync(revertWorkingCopy: true));
        _shelveBtn.MinWidth = 86;
        _checkpointBtn = UiKit.MakeButton("检查点(C)", async (_, _) => await ExecuteShelveAsync(revertWorkingCopy: false));
        _checkpointBtn.MinWidth = 86;
        ToolTip.SetTip(_checkpointBtn, "保存搁置版本快照，但保留当前工作副本中的修改不还原");

        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());
        cancelBtn.MinWidth = 78;

        var bottomButtons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            Margin = new Thickness(0, 10, 0, 0),
            Children =
            {
                _shelveBtn,
                new Border { Margin = new Thickness(8, 0, 0, 0), Child = _checkpointBtn, [Grid.ColumnProperty] = 1 },
                new Border { Child = cancelBtn, [Grid.ColumnProperty] = 3 }
            }
        };

        var bottomSection = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                _selectAllCheck,
                new TextBlock { Text = "选择现有搁置以创建新版本，或输入新名称以创建新搁置:", FontSize = 12 },
                shelfNameRow,
                new TextBlock { Text = "日志消息(L):", FontSize = 12, Margin = new Thickness(0, 0, 0, 3) },
                _logMessageBox,
                bottomButtons
            }
        };

        var root = new DockPanel { Margin = new Thickness(12), LastChildFill = true };
        DockPanel.SetDock(bottomSection, Dock.Bottom);
        root.Children.Add(bottomSection);
        root.Children.Add(listFrame);
        Content = root;

        Opened += async (_, _) => await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        try
        {
            _existingShelfNames.Clear();
            foreach (var name in AppRuntime.Instance.Svn.Shelves.ListShelfNames(_workingCopyPath))
                _existingShelfNames.Add(name);

            var entries = await AppRuntime.Instance.Svn.GetStatusAsync(_workingCopyPath, includeUnversioned: true, includeIgnored: false);
            _localChanges.Clear();

            foreach (var e in entries
                .Where(e => !e.IsSystemJunk && (e.ItemStatus != SvnItemStatus.Normal || e.PropsStatus != SvnItemStatus.None))
                .OrderBy(e => UiKit.StatusSortRank(e.ItemStatus))
                .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                bool shouldCheck = _preselectedFullPaths is not null
                    ? _preselectedFullPaths.Contains(Path.GetFullPath(e.FullPath))
                    : e.ItemStatus != SvnItemStatus.Unversioned;
                _localChanges.Add(new CheckableEntry { Entry = e, IsChecked = shouldCheck });
            }

            _emptyHint.IsVisible = _localChanges.Count == 0;
            UpdateButtonsAndSelectAllState();
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "扫描变更失败", ex.Message);
        }
    }

    private void UpdateButtonsAndSelectAllState()
    {
        int checkedCount = _localChanges.Count(r => r.IsChecked);
        bool hasName = !string.IsNullOrWhiteSpace(_shelfNameBox.Text);
        _shelveBtn.IsEnabled = checkedCount > 0 && hasName;
        _checkpointBtn.IsEnabled = checkedCount > 0 && hasName;

        _syncingSelectAll = true;
        try
        {
            _selectAllCheck.IsChecked = _localChanges.Count > 0 && checkedCount == _localChanges.Count;
        }
        finally
        {
            _syncingSelectAll = false;
        }
    }

    private async Task ExecuteShelveAsync(bool revertWorkingCopy)
    {
        var selected = _localChanges.Where(x => x.IsChecked).Select(x => x.Entry).ToList();
        if (selected.Count == 0)
        {
            await UiKit.ShowInfoAsync(this, "未勾选变更", "请至少勾选一项本地变更文件。");
            return;
        }

        var name = (_shelfNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(name))
        {
            await UiKit.ShowInfoAsync(this, "请输入名称", "请输入搁置名称或从下拉框选择已有搁置。");
            return;
        }

        try
        {
            var manifest = await AppRuntime.Instance.Svn.Shelves.CreateShelfAsync(
                _workingCopyPath,
                name,
                _logMessageBox.Text ?? string.Empty,
                selected,
                revertWorkingCopyAfterShelve: revertWorkingCopy);

            CrossSvn.Core.Ipc.ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(_workingCopyPath);

            var actionLabel = revertWorkingCopy ? "搁置" : "检查点";
            await UiKit.ShowInfoAsync(
                this,
                $"{actionLabel}成功",
                $"已保存「{manifest.Name}」({manifest.VersionDisplayLabel})，共包含 {manifest.Files.Count} 个文件。");
            Close();
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "搁置失败", ex.Message);
        }
    }
}
