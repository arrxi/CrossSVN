using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Deep Clean up & Recovery Dialog (FR-02-03 P0):
/// Break write locks, fix timestamps, vacuum pristines, include externals, and trash unversioned/ignored items
/// with a full scrollable virtualized preview list and pinned bottom action bar.
/// </summary>
public sealed class CleanupWindow : Window
{
    private readonly string _wcPath;
    private readonly CheckBox _breakLocksCheck;
    private readonly CheckBox _vacuumPristinesCheck;
    private readonly CheckBox _includeExternalsCheck;
    private readonly CheckBox _deleteUnversionedCheck;
    private readonly CheckBox _deleteIgnoredCheck;
    private readonly CheckBox _safeTrashCheck;
    private readonly TextBlock _previewHeader;
    private readonly ObservableCollection<SvnStatusEntry> _previewItems = [];

    public CleanupWindow(string workingCopyPath)
    {
        _wcPath = Path.GetFullPath(workingCopyPath);
        Title = $"CrossSVN - 深度清理与恢复 (Clean up) - {_wcPath}";
        Width = 680;
        Height = 560;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _breakLocksCheck = new CheckBox
        {
            Content = "清理工作副本状态、恢复中断队列并解除残留写锁 (Break write locks & Fix timestamps)",
            IsChecked = true
        };
        _vacuumPristinesCheck = new CheckBox
        {
            Content = "回收无用基底缓存以释放磁盘空间 (Vacuum pristine copies)",
            IsChecked = true
        };
        _includeExternalsCheck = new CheckBox
        {
            Content = "递归包含外部引用目录 (Include externals)",
            IsChecked = true
        };
        _deleteUnversionedCheck = new CheckBox
        {
            Content = "清理所有未受控文件与文件夹 (Delete unversioned files and folders)",
            IsChecked = false
        };
        _deleteIgnoredCheck = new CheckBox
        {
            Content = "清理所有被忽略的编译产物/临时文件 (Delete ignored files and folders)",
            IsChecked = false
        };
        _safeTrashCheck = new CheckBox
        {
            Content = "安全清理：将待删未受控/忽略项移入系统废纸篓而非永久粉碎",
            IsChecked = true
        };

        _previewHeader = new TextBlock
        {
            Text = "提示：勾选清理未受控或忽略项后，点击下方「预览待清理项」可滚动查看全部待删清单。",
            FontSize = 12,
            Opacity = 0.85,
            Margin = new Thickness(8, 6, 8, 4),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var previewList = new ListBox
        {
            ItemsSource = _previewItems,
            ItemTemplate = new FuncDataTemplate<SvnStatusEntry>((entry, _) =>
            {
                if (entry is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,105"), Margin = new Thickness(4, 1) };

                var pathTxt = new TextBlock
                {
                    Text = entry.RelativePath,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTip.SetTip(grid, entry.FullPath);
                grid.Children.Add(pathTxt);

                var statusTxt = new TextBlock
                {
                    Text = entry.ItemStatus.ToString(),
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                UiKit.ApplyStatusForeground(statusTxt, entry.ItemStatus);
                Grid.SetColumn(statusTxt, 1);
                grid.Children.Add(statusTxt);

                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(previewList, ScrollBarVisibility.Disabled);

        var previewPanel = UiKit.MakeSectionBorder(
            new DockPanel
            {
                LastChildFill = true,
                Children =
                {
                    new Border
                    {
                        Child = _previewHeader,
                        [DockPanel.DockProperty] = Dock.Top
                    },
                    previewList
                }
            },
            margin: new Thickness(0, 10, 0, 10));

        var previewBtn = UiKit.MakeButton("预览待清理项", async (_, _) => await PreviewUnversionedAsync());
        var runBtn = UiKit.MakePrimaryButton("立即清理 (Clean up)", async (_, _) => await ExecuteCleanupAsync());
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());

        var targetTitle = new TextBlock
        {
            Text = $"目标工作副本: {_wcPath}",
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(targetTitle, _wcPath);

        var topOptions = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                targetTitle,
                UiKit.MakeGroupBox("清理选项:", new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        _breakLocksCheck,
                        _vacuumPristinesCheck,
                        _includeExternalsCheck,
                        new Separator { Margin = new Thickness(0, 2) },
                        _deleteUnversionedCheck,
                        _deleteIgnoredCheck,
                        _safeTrashCheck
                    }
                })
            }
        };
        DockPanel.SetDock(topOptions, Dock.Top);

        var bottomButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 6,
            Children = { previewBtn, runBtn, cancelBtn }
        };
        DockPanel.SetDock(bottomButtons, Dock.Bottom);

        Content = new DockPanel
        {
            Margin = new Thickness(10),
            LastChildFill = true,
            Children =
            {
                topOptions,
                bottomButtons,
                previewPanel
            }
        };
    }

    private async Task PreviewUnversionedAsync()
    {
        if (_deleteUnversionedCheck.IsChecked != true && _deleteIgnoredCheck.IsChecked != true)
        {
            _previewItems.Clear();
            _previewHeader.Text = "请先勾选「清理所有未受控文件」或「清理所有被忽略项」，再点击预览。";
            return;
        }

        try
        {
            _previewHeader.Text = "正在扫描待清理清单，请稍候...";
            var entries = await AppRuntime.Instance.Svn.GetStatusAsync(_wcPath, includeUnversioned: true, includeIgnored: true);
            var matched = entries.Where(e =>
                (_deleteUnversionedCheck.IsChecked == true && e.ItemStatus == SvnItemStatus.Unversioned) ||
                (_deleteIgnoredCheck.IsChecked == true && e.ItemStatus == SvnItemStatus.Ignored)).ToList();

            _previewItems.Clear();
            foreach (var item in matched)
                _previewItems.Add(item);

            _previewHeader.Text = matched.Count == 0
                ? "未发现匹配的未受控或忽略文件。"
                : $"共匹配 {matched.Count} 个待清理项目（已加载全部，可滚动查看，悬停查看完整路径）：";
        }
        catch (Exception ex)
        {
            _previewItems.Clear();
            _previewHeader.Text = $"预览失败: {ex.Message}";
        }
    }

    private async Task ExecuteCleanupAsync()
    {
        var res = await AppRuntime.Instance.Svn.CleanupAsync(
            _wcPath,
            breakLocks: _breakLocksCheck.IsChecked == true,
            vacuumPristines: _vacuumPristinesCheck.IsChecked == true,
            includeExternals: _includeExternalsCheck.IsChecked == true,
            deleteUnversioned: _deleteUnversionedCheck.IsChecked == true,
            deleteIgnored: _deleteIgnoredCheck.IsChecked == true,
            moveDeletedToTrash: _safeTrashCheck.IsChecked == true);

        if (res.IsSuccess)
        {
            await UiKit.ShowInfoAsync(this, "清理完成", $"工作副本已恢复健康状态（耗时 {res.ElapsedMilliseconds} ms）。");
            Close();
        }
        else
        {
            await UiKit.ShowInfoAsync(this, "清理失败", res.StandardError);
        }
    }
}
