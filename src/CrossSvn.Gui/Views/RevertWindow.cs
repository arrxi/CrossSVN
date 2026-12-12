using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Standalone Safe Revert Dialog (FR-03-02 P0):
/// Recursively lists modified/added/missing items (supports multi-select batch checkbox toggle) and backs up modified files to OS Trash by default.
/// </summary>
public sealed class RevertWindow : Window
{
    private sealed class RevertItemRow : BatchCheckableRowBase
    {
        public required SvnStatusEntry Entry { get; init; }
    }

    private readonly string _targetPath;
    private readonly ObservableCollection<RevertItemRow> _rows = [];
    private readonly CheckBox _safeTrashCheck;
    private readonly TextBlock _statusText;

    public RevertWindow(string targetPath)
    {
        _targetPath = Path.GetFullPath(targetPath);
        Title = $"CrossSVN - 安全还原 (SVN Revert) - {_targetPath}";
        Width = 780;
        Height = 540;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _safeTrashCheck = new CheckBox
        {
            Content = $"还原前将修改过的文件自动备份至废纸篓/安全恢复夹 ({TrashService.GetDefaultBackupTrashDir()})",
            IsChecked = AppRuntime.Instance.Config.Current.SafeRevertToTrash
        };

        _statusText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };

        var selectAllBtn = UiKit.MakeButton("全选", (_, _) => SetAllChecked(true));
        var selectNoneBtn = UiKit.MakeButton("全不选", (_, _) => SetAllChecked(false));

        ListBox? listBox = null;
        listBox = new ListBox
        {
            ItemsSource = _rows,
            Margin = new Thickness(0, 8),
            ItemTemplate = new FuncDataTemplate<RevertItemRow>((row, _) =>
            {
                if (row is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("34,*,210") };
                var cb = UiKit.CreateBatchCheckBox(listBox!, row, UpdateSummaryText);
                cb.HorizontalAlignment = HorizontalAlignment.Center;
                grid.Children.Add(cb);

                var pathPanel = UiKit.CreateIconPathPanel(
                    row.Entry.RelativePath,
                    UiKit.StatusBrushKey(row.Entry.ItemStatus),
                    row.Entry.FullPath,
                    row.Entry.IsMacOsPackage || Directory.Exists(row.Entry.FullPath),
                    fontSize: 12.5,
                    semiBold: row.Entry.ItemStatus == SvnItemStatus.Conflicted);
                pathPanel.Margin = new Thickness(0, 0, 8, 0);
                ToolTip.SetTip(pathPanel, row.Entry.FullPath);
                Grid.SetColumn(pathPanel, 1);
                grid.Children.Add(pathPanel);

                var note = row.Entry.ItemStatus == SvnItemStatus.Added
                    ? "Added (仅撤销受控,保留文件)"
                    : row.Entry.ItemStatus.ToString();
                var stBadge = UiKit.CreateStatusBadge(row.Entry.ItemStatus, note);
                Grid.SetColumn(stBadge, 2);
                grid.Children.Add(stBadge);

                var menu = new ContextMenu();
                menu.Opening += (_, _) =>
                {
                    menu.Items.Clear();
                    if (listBox?.SelectedItems is { Count: 2 } selTwo)
                    {
                        var pair = selTwo.OfType<RevertItemRow>().ToList();
                        if (pair.Count == 2 && File.Exists(pair[0].Entry.FullPath) && File.Exists(pair[1].Entry.FullPath))
                        {
                            var pairDiff = new MenuItem { Header = "对比所选两个文件" };
                            pairDiff.Click += async (_, _) => await DialogRouter.OpenOrLaunchTwoFilesDiffAsync(this, pair[0].Entry.FullPath, pair[1].Entry.FullPath);
                            menu.Items.Add(pairDiff);
                            menu.Items.Add(new Separator());
                        }
                    }
                    var diffItem = new MenuItem { Header = "对比差异 (Diff)" };
                    diffItem.Click += async (_, _) => await DialogRouter.OpenOrLaunchDiffAsync(this, row.Entry.FullPath);
                    var extDiffItem = new MenuItem { Header = "🔧 用外部第三方工具对比 (External Diff)" };
                    extDiffItem.Click += async (_, _) => await DialogRouter.OpenOrLaunchDiffAsync(this, row.Entry.FullPath, forceExternal: true);
                    menu.Items.Add(diffItem);
                    menu.Items.Add(extDiffItem);
                };
                grid.ContextMenu = menu;
                return grid;
            })
        };
        UiKit.EnableBatchCheckListBox<RevertItemRow>(listBox, UpdateSummaryText);
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);
        listBox.DoubleTapped += async (_, _) =>
        {
            if (listBox.SelectedItem is RevertItemRow sel)
                await DialogRouter.OpenOrLaunchDiffAsync(this, sel.Entry.FullPath);
        };

        var revertBtn = UiKit.MakePrimaryButton("执行还原 (Revert)", async (_, _) => await RunRevertAsync());
        var closeBtn = UiKit.MakeButton("取消", (_, _) => Close());

        Content = new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        UiKit.MakeBanner("安全保护已开启：还原操作不会静默抹除您的劳动成果，被覆写的本地改动默认备份至废纸篓恢复目录；支持多选条目后一键联动勾选/取消勾选。"),
                        new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                            Children =
                            {
                                _safeTrashCheck,
                                new StackPanel { Margin = new Thickness(8, 0, 0, 0), Children = { selectAllBtn }, [Grid.ColumnProperty] = 1 },
                                new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { selectNoneBtn }, [Grid.ColumnProperty] = 2 }
                            }
                        }
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Children =
                    {
                        _statusText,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { closeBtn, revertBtn },
                            [Grid.ColumnProperty] = 1
                        }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                UiKit.MakeSectionBorder(listBox, margin: new Thickness(0, 6))
            }
        };

        Opened += async (_, _) => await LoadCandidatesAsync();
    }

    private void SetAllChecked(bool isChecked)
    {
        foreach (var r in _rows) r.IsChecked = isChecked;
        UpdateSummaryText();
    }

    private void UpdateSummaryText()
    {
        if (_rows.Count == 0)
        {
            _statusText.Text = "当前路径干净，无需还原。";
            return;
        }
        int checkedCount = _rows.Count(r => r.IsChecked);
        _statusText.Text = $"共发现 {_rows.Count} 项可还原变更，已勾选 {checkedCount} 项";
    }

    private async Task LoadCandidatesAsync()
    {
        try
        {
            var entries = await AppRuntime.Instance.Svn.GetStatusAsync(_targetPath, includeUnversioned: false);
            _rows.Clear();
            foreach (var e in entries.Where(x => x.ItemStatus != SvnItemStatus.Normal || x.PropsStatus != SvnItemStatus.None))
            {
                _rows.Add(new RevertItemRow { Entry = e, IsChecked = true });
            }
            UpdateSummaryText();
        }
        catch (Exception ex)
        {
            _statusText.Text = $"扫描失败: {ex.Message}";
        }
    }

    private async Task RunRevertAsync()
    {
        var chosen = _rows.Where(r => r.IsChecked).Select(r => r.Entry).ToList();
        if (chosen.Count == 0) return;

        var (res, backups) = await AppRuntime.Instance.Svn.SafeRevertAsync(chosen, _safeTrashCheck.IsChecked == true);
        if (res.IsSuccess)
        {
            await UiKit.ShowInfoAsync(this, "还原成功",
                $"已成功还原 {chosen.Count} 个项目。\n安全备份文件数: {backups.Count}");
            Close();
        }
        else
        {
            await UiKit.ShowInfoAsync(this, "还原失败", res.StandardError);
        }
    }
}
