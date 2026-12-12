using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Compare Two Revisions / Branches Summary & Incremental Hotfix Package Exporter (FR-05-04 P1).
/// </summary>
public sealed class CompareRevisionsWindow : Window
{
    private readonly ObservableCollection<SvnDiffSummaryItem> _visibleItems = [];
    private List<SvnDiffSummaryItem> _allItems = [];
    private readonly TextBox _url1Box;
    private readonly TextBox _rev1Box;
    private readonly TextBox _url2Box;
    private readonly TextBox _rev2Box;
    private readonly TextBox _filterBox;
    private readonly TextBlock _summaryText;

    public CompareRevisionsWindow(string initialTarget, string? rev1 = null, string? rev2 = null, string? secondTarget = null)
    {
        Title = $"CrossSVN - 对比两个版本与热更增量包导出 (Compare Revisions) - {initialTarget}";
        Width = 980;
        Height = 660;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _url1Box = new TextBox { Text = initialTarget, Width = 360, Watermark = "源路径或分支 URL..." };
        _rev1Box = new TextBox { Text = rev1 ?? "PREV", Width = 95, Watermark = "起始版本" };
        _url2Box = new TextBox { Text = secondTarget ?? initialTarget, Width = 360, Watermark = "目标路径或分支 URL（相同则对比同一路径两版本）..." };
        _rev2Box = new TextBox { Text = rev2 ?? "HEAD", Width = 95, Watermark = "目标版本" };
        _filterBox = new TextBox { Width = 240, Watermark = "过滤文件名或后缀 (.csv/.png)..." };
        _filterBox.TextChanged += (_, _) => ApplyFilter();

        _summaryText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Medium };

        var compareBtn = UiKit.MakePrimaryButton("🔍 立即对比版本差异", async (_, _) => await RunCompareAsync());
        var exportPkgBtn = UiKit.MakeButton("📦 按原目录结构导出变更文件增量包...", async (_, _) => await ExportHotfixPackageAsync());
        var closeBtn = UiKit.MakeButton("关闭", (_, _) => Close());

        var listBox = new ListBox
        {
            ItemsSource = _visibleItems,
            ItemTemplate = new FuncDataTemplate<SvnDiffSummaryItem>((item, _) =>
            {
                if (item is null) return new Panel();
                var (fgKey, _, _) = UiKit.ActionBadgePalette(item.ItemStatus);
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("108,70,*,84"), Margin = new Thickness(4, 1) };
                grid.Children.Add(UiKit.CreateActionBadge(item.ItemStatus, item.ItemStatus.ToUpperInvariant()));

                var kindTxt = new TextBlock { Text = item.Kind, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                kindTxt[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("MutedTextBrush");
                Grid.SetColumn(kindTxt, 1);
                grid.Children.Add(kindTxt);

                var decodedPath = Uri.UnescapeDataString(item.PathOrUrl);
                var pathPanel = UiKit.CreateIconPathPanel(
                    decodedPath,
                    fgKey,
                    decodedPath,
                    string.Equals(item.Kind, "dir", StringComparison.OrdinalIgnoreCase),
                    fontSize: 12.5);
                pathPanel.Margin = new Thickness(0, 0, 8, 0);
                ToolTip.SetTip(pathPanel, decodedPath);
                Grid.SetColumn(pathPanel, 2);
                grid.Children.Add(pathPanel);

                var propTxt = new TextBlock
                {
                    Text = item.PropsModified ? "属性变更" : "-",
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12
                };
                propTxt[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                    item.PropsModified ? "AccentRevBrush" : "MutedTextBrush");
                Grid.SetColumn(propTxt, 3);
                grid.Children.Add(propTxt);

                var menu = new ContextMenu();
                var diffItem = new MenuItem { Header = "对比差异 (Diff)" };
                diffItem.Click += async (_, _) =>
                {
                    var r1 = string.Equals(item.ItemStatus, "added", StringComparison.OrdinalIgnoreCase) ? "EMPTY" : (_rev1Box.Text?.Trim() ?? "PREV");
                    var r2 = string.Equals(item.ItemStatus, "deleted", StringComparison.OrdinalIgnoreCase) ? "EMPTY" : (_rev2Box.Text?.Trim() ?? "HEAD");
                    await DialogRouter.OpenOrLaunchDiffAsync(this, item.PathOrUrl, r1, r2);
                };
                var extDiffItem = new MenuItem { Header = "🔧 用外部第三方工具对比 (External Diff)" };
                extDiffItem.Click += async (_, _) =>
                {
                    var r1 = string.Equals(item.ItemStatus, "added", StringComparison.OrdinalIgnoreCase) ? "EMPTY" : (_rev1Box.Text?.Trim() ?? "PREV");
                    var r2 = string.Equals(item.ItemStatus, "deleted", StringComparison.OrdinalIgnoreCase) ? "EMPTY" : (_rev2Box.Text?.Trim() ?? "HEAD");
                    await DialogRouter.OpenOrLaunchDiffAsync(this, item.PathOrUrl, r1, r2, forceExternal: true);
                };
                var copyPathItem = new MenuItem { Header = "复制路径" };
                copyPathItem.Click += async (_, _) =>
                {
                    if (Clipboard is not null)
                        await Clipboard.SetTextAsync(Uri.UnescapeDataString(item.PathOrUrl));
                };
                menu.Items.Add(diffItem);
                menu.Items.Add(extDiffItem);
                menu.Items.Add(new Separator());
                menu.Items.Add(copyPathItem);
                grid.ContextMenu = menu;
                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);
        listBox.DoubleTapped += async (_, _) =>
        {
            if (listBox.SelectedItem is SvnDiffSummaryItem sel)
            {
                var r1 = string.Equals(sel.ItemStatus, "added", StringComparison.OrdinalIgnoreCase) ? "EMPTY" : (_rev1Box.Text?.Trim() ?? "PREV");
                var r2 = string.Equals(sel.ItemStatus, "deleted", StringComparison.OrdinalIgnoreCase) ? "EMPTY" : (_rev2Box.Text?.Trim() ?? "HEAD");
                await DialogRouter.OpenOrLaunchDiffAsync(this, sel.PathOrUrl, r1, r2);
            }
        };

        var topCard = UiKit.MakeCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = "基准目标 A:", Width = 80, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold },
                        _url1Box,
                        new Border { Width = 8 },
                        new TextBlock { Text = "@ Rev:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) },
                        _rev1Box
                    }
                },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = "对比目标 B:", Width = 80, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold },
                        _url2Box,
                        new Border { Width = 8 },
                        new TextBlock { Text = "@ Rev:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) },
                        _rev2Box,
                        new Border { Width = 12 },
                        compareBtn,
                        new Border { Width = 12 },
                        _filterBox
                    }
                },
                new TextBlock
                {
                    Text = "提示：双击任意文件行可自动拉起对应文本 / 洋葱皮图像 / Excel 配表跨版本差异对比器。",
                    FontSize = 12,
                    Opacity = 0.75
                }
            }
        }, margin: new Thickness(0, 0, 0, 8));

        Content = new DockPanel
        {
            Margin = new Thickness(14),
            Children =
            {
                new StackPanel { Children = { topCard }, [DockPanel.DockProperty] = Dock.Top },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Margin = new Thickness(0, 10, 0, 0),
                    Children =
                    {
                        _summaryText,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { exportPkgBtn, closeBtn },
                            [Grid.ColumnProperty] = 1
                        }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                UiKit.MakeSectionBorder(listBox)
            }
        };

        Opened += async (_, _) =>
        {
            if (!string.IsNullOrEmpty(rev1) && !string.IsNullOrEmpty(rev2))
                await RunCompareAsync();
        };
    }

    private async Task RunCompareAsync()
    {
        var u1 = _url1Box.Text?.Trim() ?? string.Empty;
        var r1 = _rev1Box.Text?.Trim() ?? "PREV";
        var u2 = _url2Box.Text?.Trim();
        var r2 = _rev2Box.Text?.Trim() ?? "HEAD";
        if (string.IsNullOrEmpty(u1)) return;

        try
        {
            _summaryText.Text = "正在计算跨版本差异汇总...";
            _allItems = (await AppRuntime.Instance.Svn.CompareRevisionsSummarizeAsync(u1, r1, u2, r2)).ToList();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            _summaryText.Text = "对比失败";
            await UiKit.ShowInfoAsync(this, "版本对比失败", ex.Message);
        }
    }

    private void ApplyFilter()
    {
        var q = _filterBox.Text?.Trim() ?? string.Empty;
        _visibleItems.Clear();
        foreach (var item in _allItems)
        {
            var decoded = Uri.UnescapeDataString(item.PathOrUrl);
            if (string.IsNullOrEmpty(q) || decoded.Contains(q, StringComparison.OrdinalIgnoreCase))
                _visibleItems.Add(item);
        }

        int added = _visibleItems.Count(x => x.ItemStatus == "added");
        int modified = _visibleItems.Count(x => x.ItemStatus == "modified");
        int deleted = _visibleItems.Count(x => x.ItemStatus == "deleted");
        _summaryText.Text = $"共 {_visibleItems.Count} 项变更（新增 {added} · 修改 {modified} · 删除 {deleted}）";
    }

    private async Task ExportHotfixPackageAsync()
    {
        if (_visibleItems.Count == 0)
        {
            await UiKit.ShowInfoAsync(this, "列表为空", "请先执行版本对比再导出变更包。");
            return;
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择热更/增量包导出目标目录" });
        if (folders.Count == 0) return;

        var outDir = folders[0].Path.LocalPath;
        var baseTarget = string.IsNullOrWhiteSpace(_url2Box.Text) ? _url1Box.Text!.Trim() : _url2Box.Text.Trim();
        var targetRev = _rev2Box.Text?.Trim() ?? "HEAD";

        int count = await AppRuntime.Instance.Svn.ExportDiffSummaryPackageAsync(baseTarget, targetRev, _visibleItems.ToList(), outDir);
        await UiKit.ShowInfoAsync(this, "增量包导出完成", $"已按原始目录结构导出 {count} 个新增/修改文件至:\n{outDir}\n（如有删除项已同步生成 deleted_files.txt 清单）");
    }
}
