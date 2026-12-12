using System.Collections.ObjectModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Shelving Snapshots & Unified Diff Patch Manager Window (FR-03-08 P2).
/// </summary>
public sealed class ShelfPatchWindow : Window
{
    public sealed class CheckableEntry : BatchCheckableRowBase
    {
        public required SvnStatusEntry Entry { get; init; }
    }

    private readonly string _workingCopyPath;
    private readonly HashSet<string>? _preselectedFullPaths;
    private readonly ObservableCollection<CheckableEntry> _localChanges = [];
    private readonly ObservableCollection<ShelfManifest> _shelves = [];
    private readonly TextBox _shelfNameBox;
    private readonly TextBox _shelfDescBox;
    private readonly CheckBox _revertAfterShelveCheck;
    private readonly TextBox _patchFileBox;
    private readonly ComboBox _stripCombo;
    private readonly TextBox _patchOutputBox;

    public ShelfPatchWindow(string workingCopyPath, bool initialApplyPatchTab = false, IEnumerable<string>? preselectedPaths = null)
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

        Title = $"CrossSVN - 搁置暂存与补丁管理 (Shelving & Patch) - {_workingCopyPath}";
        Width = 980;
        Height = 680;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _shelfNameBox = new TextBox { Width = 165, Watermark = $"wip-{DateTime.Now:MMdd-HHmm}" };
        _shelfDescBox = new TextBox { Width = 250, Watermark = "可选备注：如 切分支前暂存..." };
        _revertAfterShelveCheck = new CheckBox
        {
            Content = "搁置后自动还原工作副本为干净状态（原修改同步备份至废纸篓）",
            IsChecked = true
        };

        _patchFileBox = new TextBox { Width = 460, Watermark = "选择本地 .patch / .diff 补丁文件路径..." };
        _stripCombo = new ComboBox
        {
            ItemsSource = new[] { 0, 1, 2, 3, 4 },
            SelectedIndex = 0,
            Width = 90
        };
        _patchOutputBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace"),
            FontSize = 12,
            Watermark = "补丁干跑预演 (--dry-run) 或应用结果将在此展示..."
        };

        var tabs = new TabControl
        {
            SelectedIndex = initialApplyPatchTab ? 1 : 0,
            Items =
            {
                new TabItem { Header = "📦 搁置快照管理 (Shelve / Unshelve)", Content = BuildShelveTab() },
                new TabItem { Header = "🩹 生成与应用补丁 (Create / Apply Patch)", Content = BuildPatchTab() }
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(14),
            Children = { tabs }
        };

        Opened += async (_, _) => await ReloadAllAsync();
    }

    private Control BuildShelveTab()
    {
        var refreshBtn = UiKit.MakeButton("刷新变更", async (_, _) => await ReloadAllAsync());
        var createShelfBtn = UiKit.MakePrimaryButton("📦 立即搁置选中项 (Shelve)", async (_, _) =>
        {
            var selected = _localChanges.Where(x => x.IsChecked).Select(x => x.Entry).ToList();
            if (selected.Count == 0)
            {
                await UiKit.ShowInfoAsync(this, "未勾选变更", "请至少勾选一项本地变更文件。");
                return;
            }
            var name = string.IsNullOrWhiteSpace(_shelfNameBox.Text)
                ? $"wip-{DateTime.Now:MMdd-HHmmss}"
                : _shelfNameBox.Text.Trim();

            try
            {
                await AppRuntime.Instance.Svn.Shelves.CreateShelfAsync(
                    _workingCopyPath,
                    name,
                    _shelfDescBox.Text ?? string.Empty,
                    selected,
                    _revertAfterShelveCheck.IsChecked == true);
                _shelfNameBox.Text = string.Empty;
                _shelfDescBox.Text = string.Empty;
                await ReloadAllAsync();
                await UiKit.ShowInfoAsync(this, "搁置成功", $"已创建搁置快照「{name}」（共包含 {selected.Count} 个文件，支持文本与二进制无损恢复）。");
            }
            catch (Exception ex)
            {
                await UiKit.ShowInfoAsync(this, "搁置失败", ex.Message);
            }
        });

        ListBox? changesList = null;
        changesList = new ListBox
        {
            ItemsSource = _localChanges,
            ItemTemplate = new FuncDataTemplate<CheckableEntry>((row, _) =>
            {
                if (row is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("34,*,115"), Margin = new Thickness(2, 0) };
                var cb = UiKit.CreateBatchCheckBox(changesList!, row);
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

                var stBadge = UiKit.CreateStatusBadge(row.Entry.ItemStatus);
                Grid.SetColumn(stBadge, 2);
                grid.Children.Add(stBadge);

                var menu = new ContextMenu();
                menu.Opening += (_, _) =>
                {
                    menu.Items.Clear();
                    if (changesList?.SelectedItems is { Count: 2 } selTwo)
                    {
                        var pair = selTwo.OfType<CheckableEntry>().ToList();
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
        UiKit.EnableBatchCheckListBox<CheckableEntry>(changesList);
        ScrollViewer.SetHorizontalScrollBarVisibility(changesList, ScrollBarVisibility.Disabled);
        changesList.DoubleTapped += async (_, _) =>
        {
            if (changesList.SelectedItem is CheckableEntry sel)
                await DialogRouter.OpenOrLaunchDiffAsync(this, sel.Entry.FullPath);
        };

        var shelvesList = new ListBox
        {
            ItemsSource = _shelves,
            ItemTemplate = new FuncDataTemplate<ShelfManifest>((shelf, _) =>
            {
                if (shelf is null) return new Panel();
                var previewBtn = UiKit.MakeButton("预览 Diff", (_, _) =>
                {
                    var patch = AppRuntime.Instance.Svn.Shelves.GetShelfPatchPreview(_workingCopyPath, shelf.Name);
                    DiffMergeWindow.CreateForPatchPreview(
                        string.IsNullOrWhiteSpace(patch) ? "(仅包含二进制或新增文件快照)" : patch,
                        $"搁置快照: {shelf.Name}").Show(this);
                });
                var applyKeepBtn = UiKit.MakeButton("恢复并保留", async (_, _) => await ExecuteUnshelveAsync(shelf.Name, keep: true));
                var popBtn = UiKit.MakePrimaryButton("弹出恢复 (Pop)", async (_, _) => await ExecuteUnshelveAsync(shelf.Name, keep: false));
                var delBtn = UiKit.MakeButton("删除", async (_, _) =>
                {
                    AppRuntime.Instance.Svn.Shelves.DeleteShelf(_workingCopyPath, shelf.Name);
                    await ReloadAllAsync();
                });

                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(4, 4) };
                grid.Children.Add(new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"📌 {shelf.Name}  （{shelf.Files.Count} 个文件 · {shelf.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss}）",
                            FontWeight = FontWeight.Bold
                        },
                        new TextBlock
                        {
                            Text = string.IsNullOrEmpty(shelf.Description) ? string.Join(", ", shelf.Files.Take(4).Select(f => f.RelativePath)) : shelf.Description,
                            Opacity = 0.78,
                            FontSize = 12,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        }
                    }
                });

                var actions = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { previewBtn, applyKeepBtn, popBtn, delBtn }
                };
                Grid.SetColumn(actions, 1);
                grid.Children.Add(actions);
                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(shelvesList, ScrollBarVisibility.Disabled);

        var topForm = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = "快照名称:", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 6, 0) },
                        _shelfNameBox,
                        new Border { Width = 10 },
                        new TextBlock { Text = "备注:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                        _shelfDescBox,
                        new Border { Width = 10 },
                        createShelfBtn,
                        new Border { Width = 6 },
                        refreshBtn
                    }
                },
                _revertAfterShelveCheck
            }
        };

        var split = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto,*"),
            Children =
            {
                UiKit.MakeSectionBorder(changesList),
                new TextBlock
                {
                    Text = "已保存的搁置快照列表 (支持多快照随时切换恢复)：",
                    FontWeight = FontWeight.Bold,
                    Margin = new Thickness(0, 10, 0, 4),
                    [Grid.RowProperty] = 1
                },
                new Border
                {
                    Child = UiKit.MakeSectionBorder(shelvesList),
                    [Grid.RowProperty] = 2
                }
            }
        };

        return new DockPanel
        {
            Margin = new Thickness(8),
            Children =
            {
                new StackPanel { Children = { topForm }, [DockPanel.DockProperty] = Dock.Top },
                split
            }
        };
    }

    private Control BuildPatchTab()
    {
        var previewPatchBtn = UiKit.MakeButton("🔍 着色预览当前 Unified Diff", async (_, _) =>
        {
            var targets = _localChanges.Where(x => x.IsChecked).Select(x => x.Entry.FullPath).ToList();
            var diff = await AppRuntime.Instance.Svn.Shelves.CreateUnifiedPatchAsync(_workingCopyPath, targets);
            DiffMergeWindow.CreateForPatchPreview(string.IsNullOrWhiteSpace(diff) ? "(当前无受控文本差异)" : diff, _workingCopyPath).Show(this);
        });

        var copyPatchBtn = UiKit.MakeButton("📋 复制 .patch 到剪贴板", async (_, _) =>
        {
            var targets = _localChanges.Where(x => x.IsChecked).Select(x => x.Entry.FullPath).ToList();
            var diff = await AppRuntime.Instance.Svn.Shelves.CreateUnifiedPatchAsync(_workingCopyPath, targets);
            if (Clipboard is not null)
                await Clipboard.SetTextAsync(diff);
            await UiKit.ShowInfoAsync(this, "已复制", $"已将 {diff.Length} 字符的标准 Unified Diff 写入系统剪贴板。");
        });

        var savePatchBtn = UiKit.MakePrimaryButton("💾 导出保存 .patch 文件...", async (_, _) =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存 Unified Diff 补丁文件",
                SuggestedFileName = $"changes_{DateTime.Now:yyyyMMdd_HHmm}.patch"
            });
            if (file is null) return;
            var targets = _localChanges.Where(x => x.IsChecked).Select(x => x.Entry.FullPath).ToList();
            var diff = await AppRuntime.Instance.Svn.Shelves.CreateUnifiedPatchAsync(_workingCopyPath, targets);
            await File.WriteAllTextAsync(file.Path.LocalPath, diff, new UTF8Encoding(false));
            await UiKit.ShowInfoAsync(this, "补丁已生成", $"已保存至:\n{file.Path.LocalPath}");
        });

        var browsePatchBtn = UiKit.MakeButton("浏览选择 .patch...", async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择 .patch 或 .diff 补丁文件" });
            if (files.Count > 0)
                _patchFileBox.Text = files[0].Path.LocalPath;
        });

        var viewSelectedPatchBtn = UiKit.MakeButton("着色查看该补丁", (_, _) =>
        {
            var p = _patchFileBox.Text?.Trim();
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
            DiffMergeWindow.CreateForPatchPreview(SvnClientService.ReadTextSmartEncoding(p), p).Show(this);
        });

        var dryRunPatchBtn = UiKit.MakeButton("🧪 干跑预演 (--dry-run)", async (_, _) => await RunApplyPatchAsync(dryRun: true));
        var applyPatchBtn = UiKit.MakePrimaryButton("✅ 正式打入补丁 (Apply Patch)", async (_, _) => await RunApplyPatchAsync(dryRun: false));

        return new DockPanel
        {
            Margin = new Thickness(8),
            Children =
            {
                new StackPanel
                {
                    Spacing = 12,
                    Margin = new Thickness(0, 0, 0, 10),
                    Children =
                    {
                        UiKit.MakeCard(new StackPanel
                        {
                            Spacing = 8,
                            Children =
                            {
                                new TextBlock { Text = "1. 生成标准 Unified Diff 补丁（基于第一页勾选的本地变更文件）：", FontWeight = FontWeight.Bold },
                                new WrapPanel
                                {
                                    Orientation = Orientation.Horizontal,
                                    Children = { savePatchBtn, new Border { Width = 8 }, copyPatchBtn, new Border { Width = 8 }, previewPatchBtn }
                                }
                            }
                        }),
                        UiKit.MakeCard(new StackPanel
                        {
                            Spacing = 8,
                            Children =
                            {
                                new TextBlock { Text = "2. 可视化打补丁 (Apply Patch -> 工作副本)：", FontWeight = FontWeight.Bold },
                                new WrapPanel
                                {
                                    Orientation = Orientation.Horizontal,
                                    Children =
                                    {
                                        _patchFileBox,
                                        new Border { Width = 6 },
                                        browsePatchBtn,
                                        new Border { Width = 6 },
                                        viewSelectedPatchBtn
                                    }
                                },
                                new WrapPanel
                                {
                                    Orientation = Orientation.Horizontal,
                                    Children =
                                    {
                                        new TextBlock { Text = "剥离前缀层数 (--strip):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                                        _stripCombo,
                                        new Border { Width = 14 },
                                        dryRunPatchBtn,
                                        new Border { Width = 8 },
                                        applyPatchBtn
                                    }
                                }
                            }
                        })
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                UiKit.MakeSectionBorder(_patchOutputBox)
            }
        };
    }

    private async Task ExecuteUnshelveAsync(string shelfName, bool keep)
    {
        try
        {
            int count = await AppRuntime.Instance.Svn.Shelves.UnshelveAsync(_workingCopyPath, shelfName, keepShelfSnapshot: keep);
            await ReloadAllAsync();
            await UiKit.ShowInfoAsync(this, "恢复完成", $"已成功将搁置「{shelfName}」中的 {count} 个文件恢复至工作副本！");
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "恢复搁置失败", ex.Message);
        }
    }

    private async Task RunApplyPatchAsync(bool dryRun)
    {
        var p = _patchFileBox.Text?.Trim();
        if (string.IsNullOrEmpty(p) || !File.Exists(p))
        {
            await UiKit.ShowInfoAsync(this, "请选择补丁文件", "请先选择有效的 `.patch` 或 `.diff` 文件。");
            return;
        }

        int strip = _stripCombo.SelectedItem is int s ? s : 0;
        var res = await AppRuntime.Instance.Svn.Shelves.ApplyUnifiedPatchAsync(_workingCopyPath, p, dryRun, strip);
        _patchOutputBox.Text = $"[{(dryRun ? "Dry-run 预演" : "正式应用补丁")} 退出码={res.ExitCode}]\n" +
                               $"{res.StandardOutput}\n{res.StandardError}".Trim();
        if (!dryRun)
            await ReloadAllAsync();
    }

    private async Task ReloadAllAsync()
    {
        _shelves.Clear();
        foreach (var s in AppRuntime.Instance.Svn.Shelves.ListShelves(_workingCopyPath))
            _shelves.Add(s);

        try
        {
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
                _localChanges.Add(new CheckableEntry
                {
                    Entry = e,
                    IsChecked = shouldCheck
                });
            }
        }
        catch (Exception ex)
        {
            _patchOutputBox.Text = $"读取工作副本状态失败: {ex.Message}";
        }
    }
}
