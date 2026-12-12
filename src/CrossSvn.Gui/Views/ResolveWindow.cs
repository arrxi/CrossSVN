using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Standalone Conflict Resolution Center (FR-04-01 P0):
/// Batch Resolve + 3-Way Text Merge launcher + Binary Conflict Visual Decision Card (with Trash backup) + Tree Conflict Wizard.
/// </summary>
public sealed class ResolveWindow : Window
{
    private readonly string _targetPath;
    private readonly ObservableCollection<SvnConflictItem> _conflicts = [];
    private readonly ContentControl _detailHost;
    private readonly TextBlock _headerSummary;
    private readonly ListBox _listBox;

    public ResolveWindow(string targetPath)
    {
        _targetPath = Path.GetFullPath(targetPath);
        Title = $"CrossSVN - 冲突解决中心 (SVN Resolve) - {_targetPath}";
        Width = 900;
        Height = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _headerSummary = new TextBlock { FontWeight = FontWeight.SemiBold, FontSize = 14 };
        _detailHost = new ContentControl { Margin = new Thickness(0, 10, 0, 0) };

        _listBox = new ListBox
        {
            ItemsSource = _conflicts,
            SelectionMode = SelectionMode.Multiple,
            Height = 220,
            ItemTemplate = new FuncDataTemplate<SvnConflictItem>((item, _) =>
            {
                if (item is null) return new Panel();
                var badge = item.Kind switch
                {
                    ConflictKind.Binary => "🖼️ 二进制资产冲突",
                    ConflictKind.Tree => "🌳 目录树结构冲突",
                    ConflictKind.Property => "🏷️ SVN 属性冲突",
                    _ => "📄 文本代码冲突"
                };

                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("170,*,165"), Margin = new Thickness(4, 1) };
                var badgeControl = UiKit.CreateStatusBadge(badge, "DangerTextBrush", "StatusDangerBgBrush", "StatusDangerBorderBrush");
                grid.Children.Add(badgeControl);

                var relPath = Path.GetRelativePath(_targetPath, item.FullPath);
                var pathPanel = UiKit.CreateIconPathPanel(
                    relPath,
                    "DangerTextBrush",
                    item.FullPath,
                    Directory.Exists(item.FullPath),
                    fontSize: 12.5,
                    semiBold: true);
                pathPanel.Margin = new Thickness(0, 0, 8, 0);
                ToolTip.SetTip(pathPanel, item.FullPath);
                Grid.SetColumn(pathPanel, 1);
                grid.Children.Add(pathPanel);

                var authorTxt = new TextBlock
                {
                    Text = !string.IsNullOrEmpty(item.RemoteAuthor) ? $"远端: {item.RemoteAuthor} (r{item.RemoteRevision})" : "-",
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12
                };
                authorTxt[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("MutedTextBrush");
                Grid.SetColumn(authorTxt, 2);
                grid.Children.Add(authorTxt);

                var menu = new ContextMenu();
                var diffItem = new MenuItem { Header = "对比差异 (Diff)" };
                diffItem.Click += async (_, _) => await DialogRouter.OpenOrLaunchDiffAsync(this, item.FullPath);
                menu.Items.Add(diffItem);
                if (item.Kind == ConflictKind.Text)
                {
                    var merge3WayItem = new MenuItem { Header = "打开三方合并器 (Edit Conflicts)..." };
                    merge3WayItem.Click += (_, _) =>
                    {
                        var mergeWin = DiffMergeWindow.CreateForConflictMerge(item);
                        mergeWin.ConflictResolved += async () => await ReloadConflictsAsync();
                        mergeWin.Show(this);
                    };
                    menu.Items.Add(merge3WayItem);
                }
                grid.ContextMenu = menu;
                return grid;
            })
        };

        ScrollViewer.SetHorizontalScrollBarVisibility(_listBox, ScrollBarVisibility.Disabled);
        _listBox.SelectionChanged += (_, _) => RenderSelectedInspector();

        var promptWizardBtn = UiKit.MakePrimaryButton("⚡ 弹出冲突处理选项...", async (_, _) =>
        {
            if (_listBox.SelectedItem is SvnConflictItem sel)
            {
                var dlg = new ConflictPromptWindow(sel, 1, 1);
                await dlg.ShowDialog<ConflictPromptOutcome?>(this);
                await ReloadConflictsAsync();
            }
        });
        var batchBaseBtn = UiKit.MakeButton("采用基准 (Accept Base)", async (_, _) => await ResolveSelectedAsync(ConflictResolutionAccept.Base));
        var batchMineBtn = UiKit.MakeButton("保留本地 (Reject Incoming)", async (_, _) => await ResolveSelectedAsync(ConflictResolutionAccept.MineFull));
        var batchTheirsBtn = UiKit.MakeButton("采用传入 (Accept Incoming)", async (_, _) => await ResolveSelectedAsync(ConflictResolutionAccept.TheirsFull));
        var batchTheirsConfBtn = UiKit.MakeButton("仅冲突处采用传入", async (_, _) => await ResolveSelectedAsync(ConflictResolutionAccept.TheirsConflict));
        var batchMineConfBtn = UiKit.MakeButton("仅冲突处保留本地", async (_, _) => await ResolveSelectedAsync(ConflictResolutionAccept.MineConflict));
        var batchMarkBtn = UiKit.MakeButton("标记已解决 (Mark Resolved)", async (_, _) => await ResolveSelectedAsync(ConflictResolutionAccept.Working));
        var refreshBtn = UiKit.MakeButton("重新扫描", async (_, _) => await ReloadConflictsAsync());
        var closeBtn = UiKit.MakeButton("关闭", (_, _) => Close());

        Content = new DockPanel
        {
            Margin = new Thickness(14),
            Children =
            {
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Margin = new Thickness(0, 0, 0, 8),
                    Children =
                    {
                        _headerSummary,
                        new StackPanel { Children = { refreshBtn }, [Grid.ColumnProperty] = 1 }
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children =
                    {
                        promptWizardBtn, new Border { Width = 6 },
                        batchBaseBtn, new Border { Width = 6 },
                        batchTheirsBtn, new Border { Width = 6 },
                        batchMineBtn, new Border { Width = 6 },
                        batchTheirsConfBtn, new Border { Width = 6 },
                        batchMineConfBtn, new Border { Width = 6 },
                        batchMarkBtn, new Border { Width = 10 },
                        closeBtn
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new DockPanel
                {
                    Children =
                    {
                        new StackPanel { Children = { _listBox }, [DockPanel.DockProperty] = Dock.Top },
                        _detailHost
                    }
                }
            }
        };

        Opened += async (_, _) => await ReloadConflictsAsync();
    }

    private async Task ReloadConflictsAsync()
    {
        try
        {
            var items = await AppRuntime.Instance.Svn.GetConflictsAsync(_targetPath);
            _conflicts.Clear();
            foreach (var c in items) _conflicts.Add(c);

            _headerSummary.Text = _conflicts.Count == 0
                ? "当前目录没有任何冲突项！"
                : $"共发现 {_conflicts.Count} 项待解决冲突（点选下方条目查看可视化冲突决策面板）";

            if (_conflicts.Count > 0)
                _listBox.SelectedIndex = 0;
            else
                _detailHost.Content = UiKit.MakeBanner("全部冲突已妥善解决，现在可以正常提交代码或资源。", BannerTone.Success);
        }
        catch (Exception ex)
        {
            _headerSummary.Text = $"冲突扫描失败: {ex.Message}";
        }
    }

    private void RenderSelectedInspector()
    {
        if (_listBox.SelectedItem is not SvnConflictItem item)
        {
            _detailHost.Content = null;
            return;
        }

        if (item.Kind == ConflictKind.Binary)
        {
            _detailHost.Content = BuildBinaryDecisionCard(item);
        }
        else if (item.Kind == ConflictKind.Tree)
        {
            _detailHost.Content = BuildTreeConflictCard(item);
        }
        else
        {
            var open3WayBtn = UiKit.MakePrimaryButton("打开内置三方合并器逐块解决 (Edit Conflicts)...", (_, _) =>
            {
                AppRuntime.Instance.Config.ReloadIfChangedOnDisk();
                var cfg = AppRuntime.Instance.Config.Current;
                if (cfg.PreferExternalDiffTool &&
                    !string.IsNullOrEmpty(item.BaseFile) &&
                    !string.IsNullOrEmpty(item.MineFile) &&
                    !string.IsNullOrEmpty(item.TheirsFile) &&
                    CrossSvn.Core.Configuration.ExternalDiffLauncher.TryLaunchMerge(cfg, item.FullPath, item.BaseFile, item.MineFile, item.TheirsFile))
                {
                    return;
                }

                var mergeWin = DiffMergeWindow.CreateForConflictMerge(item);
                mergeWin.ConflictResolved += async () => await ReloadConflictsAsync();
                mergeWin.Show(this);
            });

            var openExternalMergeBtn = UiKit.MakeButton("🔧 用外部三方合并工具解决 (External Merge)", async (_, _) =>
            {
                var cfg = AppRuntime.Instance.Config.Current;
                if (string.IsNullOrEmpty(item.BaseFile) || string.IsNullOrEmpty(item.MineFile) || string.IsNullOrEmpty(item.TheirsFile))
                {
                    await UiKit.ShowInfoAsync(this, "缺少冲突基准文件", "当前冲突未生成完整 Base/Mine/Theirs 三方临时文件，请使用内置三方合并器处理。");
                    return;
                }
                if (!CrossSvn.Core.Configuration.ExternalDiffLauncher.TryLaunchMerge(cfg, item.FullPath, item.BaseFile, item.MineFile, item.TheirsFile))
                {
                    await UiKit.ShowInfoAsync(this, "尚未配置外部合并工具", "请前往「控制中心 -> 偏好设置 -> 外部第三方对比与合并工具」选择 VS Code / Beyond Compare / Meld 等合并模板。");
                }
            });

            _detailHost.Content = new Border
            {
                BorderBrush = SolidColorBrush.Parse("#3B82F6"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Child = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = $"文本/属性冲突: {item.FullPath}", FontWeight = FontWeight.Bold },
                        new TextBlock
                        {
                            Text = $"远端最后修改人: {item.RemoteAuthor ?? "未知"} (r{item.RemoteRevision}) | 提交说明: {item.RemoteCommitMessage ?? "(无)"}",
                            Opacity = 0.85,
                            TextWrapping = TextWrapping.Wrap
                        },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { open3WayBtn, openExternalMergeBtn } }
                    }
                }
            };
        }
    }

    /// <summary>
    /// Binary Conflict Visual Decision Card (FR-04-01): side-by-side size, mtime, remote author/log, image preview, and safe trash backup.
    /// </summary>
    private Control BuildBinaryDecisionCard(SvnConflictItem item)
    {
        Control? localPreview = TryCreateImagePreview(item.MineFile ?? item.FullPath);
        Control? remotePreview = TryCreateImagePreview(item.TheirsFile);

        var keepMineBtn = UiKit.MakePrimaryButton("保留我的本地版本 (Mine-Full)", async (_, _) =>
        {
            await AppRuntime.Instance.Svn.ResolveConflictAsync(item, ConflictResolutionAccept.MineFull);
            await ReloadConflictsAsync();
        });

        var keepTheirsBtn = UiKit.MakeButton("采用远端他人版本 (本地修改自动备份至废纸篓)", async (_, _) =>
        {
            await AppRuntime.Instance.Svn.ResolveConflictAsync(item, ConflictResolutionAccept.TheirsFull, backupDiscardedToTrash: true);
            await ReloadConflictsAsync();
        });

        var mineCard = UiKit.MakeCard(
            new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = "【我的本地版本 (Mine)】", FontWeight = FontWeight.SemiBold, Foreground = UiKit.ThemeBrush("AccentRevBrush", "#1D4ED8") },
                    new TextBlock { Text = $"文件大小: {UiKit.FormatBytes(item.LocalFileSize)}" },
                    new TextBlock { Text = $"本地修改时间: {item.LocalModifiedTime:yyyy-MM-dd HH:mm:ss}" },
                    localPreview ?? new TextBlock { Text = "(非图像资产)", Opacity = 0.65, FontSize = 11 },
                    keepMineBtn
                }
            },
            padding: new Thickness(10),
            margin: new Thickness(0, 0, 6, 0));

        var theirsCard = UiKit.MakeCard(
            new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = "【远端冲突版本 (Theirs)】", FontWeight = FontWeight.SemiBold, Foreground = UiKit.ThemeBrush("SuccessTextBrush", "#15803D") },
                    new TextBlock { Text = $"文件大小: {(item.RemoteFileSize.HasValue ? UiKit.FormatBytes(item.RemoteFileSize.Value) : "未知")}" },
                    new TextBlock { Text = $"远端提交人: {item.RemoteAuthor ?? "未知"} (r{item.RemoteRevision})" },
                    new TextBlock { Text = $"远端备注: {item.RemoteCommitMessage ?? "(无备注)"}", TextWrapping = TextWrapping.Wrap },
                    remotePreview ?? new TextBlock { Text = "(非图像资产)", Opacity = 0.65, FontSize = 11 },
                    keepTheirsBtn
                }
            },
            padding: new Thickness(10));
        Grid.SetColumn(theirsCard, 1);

        return new Border
        {
            BorderBrush = UiKit.ThemeBrush("WarnTextBrush", "#D97706"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = $"二进制资产冲突决策卡 — {Path.GetFileName(item.FullPath)}", FontWeight = FontWeight.Bold, FontSize = 14 },
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,*"),
                        Children = { mineCard, theirsCard }
                    }
                }
            }
        };
    }

    private Control BuildTreeConflictCard(SvnConflictItem item)
    {
        var acceptWorkingBtn = UiKit.MakePrimaryButton("保留当前工作区结构并标记已解决 (Keep Working)", async (_, _) =>
        {
            await AppRuntime.Instance.Svn.ResolveConflictAsync(item, ConflictResolutionAccept.Working);
            await ReloadConflictsAsync();
        });

        return new Border
        {
            BorderBrush = SolidColorBrush.Parse("#EC4899"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "目录树结构冲突向导 (Tree Conflict)", FontWeight = FontWeight.Bold },
                    new TextBlock { Text = item.TreeConflictDescription ?? "本地文件/目录结构修改与远端重命名或删除产生树级冲突。", TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { acceptWorkingBtn } }
                }
            }
        };
    }

    private static Control? TryCreateImagePreview(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp")) return null;
        try
        {
            using var fs = File.OpenRead(path);
            var bmp = new Bitmap(fs);
            return new Image { Source = bmp, MaxHeight = 90, HorizontalAlignment = HorizontalAlignment.Left };
        }
        catch
        {
            return null;
        }
    }

    private async Task ResolveSelectedAsync(ConflictResolutionAccept accept)
    {
        var selected = _listBox.SelectedItems?.Cast<SvnConflictItem>().ToList() ?? [];
        if (selected.Count == 0 && _conflicts.Count > 0)
            selected = [_conflicts[0]];

        foreach (var item in selected)
        {
            await AppRuntime.Instance.Svn.ResolveConflictAsync(item, accept, backupDiscardedToTrash: true);
        }
        await ReloadConflictsAsync();
    }
}
