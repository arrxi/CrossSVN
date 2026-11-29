using System.Collections;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Remote Repository Browser (FR-05-03 P0):
/// Browse any remote URL & Revision without local working copy; bookmarks;
/// create folder, upload/import file, rename/move, copy/branch, delete, view log, inspect properties, break lock, checkout.
/// </summary>
public sealed class RepoBrowserWindow : Window
{
    private readonly string _initialInput;
    private string _currentUrl = string.Empty;
    private string _repoRootUrl = string.Empty;
    private readonly ObservableCollection<string> _bookmarks = [];
    private readonly ObservableCollection<SvnRepoEntry> _entries = [];
    private readonly AutoCompleteBox _urlCombo;
    private readonly TextBox _revBox;
    private readonly TextBlock _statusFooter;
    private readonly DataGrid _entryGrid;

    public RepoBrowserWindow(string pathOrUrl, string initialRevision = "HEAD")
    {
        _initialInput = pathOrUrl;
        Title = "CrossSVN - 远端版本浏览器 (Repository Browser)";
        Width = 1080;
        Height = 680;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        foreach (var u in AppRuntime.Instance.Config.Current.RecentRepositoryUrls)
            _bookmarks.Add(u);

        _urlCombo = new AutoCompleteBox
        {
            ItemsSource = _bookmarks,
            FilterMode = AutoCompleteFilterMode.Contains,
            Text = pathOrUrl,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _revBox = new TextBox { Text = initialRevision, Width = 100 };
        _statusFooter = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 10, 0)
        };

        var upDirBtn = UiKit.MakeButton("⬆ 上一级", async (_, _) => await NavigateUpAsync());
        var goBtn = UiKit.MakePrimaryButton("前往 (Go)", async (_, _) => await NavigateToUrlAsync(_urlCombo.Text ?? string.Empty));
        var bookmarkBtn = UiKit.MakeButton("★ 收藏地址", (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_currentUrl) && !_bookmarks.Contains(_currentUrl))
            {
                _bookmarks.Insert(0, _currentUrl);
                AppRuntime.Instance.Config.AddRecentRepositoryUrl(_currentUrl);
            }
        });

        // Repo-less Remote Operations Toolbar (FR-05-03)
        var mkdirBtn = UiKit.MakeButton("新建文件夹", async (_, _) => await CreateRemoteFolderAsync());
        var uploadBtn = UiKit.MakeButton("上传文件", async (_, _) => await UploadLocalFileAsync());
        var renameBtn = UiKit.MakeButton("重命名/移动", async (_, _) => await CopyOrMoveSelectedAsync(isMove: true));
        var copyBtn = UiKit.MakeButton("复制/打分支", async (_, _) => await CopyOrMoveSelectedAsync(isMove: false));
        var deleteBtn = UiKit.MakeButton("删除", async (_, _) => await DeleteSelectedAsync());
        var logBtn = UiKit.MakeButton("查看日志", (_, _) => new LogWindow(GetSelectedOrCurrentUrl()).Show(this));
        var propsBtn = UiKit.MakeButton("查看属性", async (_, _) => await ShowPropertiesAsync());
        var breakLockBtn = UiKit.MakeButton("强制破锁", async (_, _) => await BreakSelectedLockAsync());
        var checkoutHereBtn = UiKit.MakePrimaryButton("检出此目录...", (_, _) => new CheckoutWindow(GetSelectedOrCurrentUrl()).Show(this));

        var bookmarkList = new ListBox
        {
            ItemsSource = _bookmarks,
            ItemTemplate = new FuncDataTemplate<string>((url, _) =>
            {
                var tb = new TextBlock
                {
                    Text = $"🔖 {url}",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(2, 3)
                };
                if (!string.IsNullOrEmpty(url))
                    ToolTip.SetTip(tb, url);
                return tb;
            })
        };
        bookmarkList.SelectionChanged += async (_, _) =>
        {
            if (bookmarkList.SelectedItem is string chosen)
                await NavigateToUrlAsync(chosen);
        };

        _entryGrid = BuildResizableEntryGrid();

        var addressGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"),
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                upDirBtn,
                new Border { Margin = new Thickness(8, 0), Child = _urlCombo, [Grid.ColumnProperty] = 1 },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Margin = new Thickness(0, 0, 8, 0),
                    Children = { new TextBlock { Text = "Rev:", VerticalAlignment = VerticalAlignment.Center }, _revBox },
                    [Grid.ColumnProperty] = 2
                },
                new StackPanel { Margin = new Thickness(0, 0, 8, 0), Children = { goBtn }, [Grid.ColumnProperty] = 3 },
                new StackPanel { Children = { bookmarkBtn }, [Grid.ColumnProperty] = 4 }
            }
        };

        var actionToolbar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                mkdirBtn, Spacer(), uploadBtn, Spacer(), renameBtn, Spacer(), copyBtn, Spacer(),
                deleteBtn, Spacer(), logBtn, Spacer(), propsBtn, Spacer(), breakLockBtn, Spacer(), checkoutHereBtn
            }
        };

        var leftPane = UiKit.MakeSectionBorder(
            new DockPanel
            {
                Children =
                {
                    new TextBlock
                    {
                        Text = "常用仓库书签 (Bookmarks)",
                        FontWeight = FontWeight.SemiBold,
                        Margin = new Thickness(0, 0, 0, 6),
                        [DockPanel.DockProperty] = Dock.Top
                    },
                    bookmarkList
                }
            },
            padding: new Thickness(8));

        var paneSplitter = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Columns,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumn(paneSplitter, 1);

        var rightPane = UiKit.MakeSectionBorder(_entryGrid);
        Grid.SetColumn(rightPane, 2);

        var bodySplit = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(220, GridUnitType.Pixel) { MinWidth = 140 },
                new ColumnDefinition(6, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 360 }
            },
            Children =
            {
                leftPane,
                paneSplitter,
                rightPane
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new StackPanel { Children = { addressGrid, actionToolbar }, [DockPanel.DockProperty] = Dock.Top },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Margin = new Thickness(0, 8, 0, 0),
                    Children =
                    {
                        _statusFooter,
                        new StackPanel { Children = { UiKit.MakeButton("关闭", (_, _) => Close()) }, [Grid.ColumnProperty] = 1 }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                bodySplit
            }
        };

        Opened += async (_, _) => await ResolveInitialTargetAndLoadAsync();
    }

    private DataGrid BuildResizableEntryGrid()
    {
        var grid = new DataGrid
        {
            ItemsSource = _entries,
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

        grid.Columns.Add(MakeTemplateColumn(
            header: "名称",
            width: 280,
            minWidth: 90,
            comparer: new EntryComparer((a, b) =>
            {
                var dirCmp = b.IsDirectory.CompareTo(a.IsDirectory);
                return dirCmp != 0 ? dirCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            }),
            cellBuilder: e =>
            {
                var tb = new TextBlock
                {
                    Text = e.IsDirectory ? $"📁 {e.Name}" : $"📄 {e.Name}",
                    FontWeight = e.IsDirectory ? FontWeight.SemiBold : FontWeight.Normal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTip.SetTip(tb, e.Name);
                return AttachRowContextMenu(tb, grid, e);
            }));

        grid.Columns.Add(MakeTemplateColumn(
            header: "大小",
            width: 80,
            minWidth: 48,
            comparer: new EntryComparer((a, b) =>
            {
                var dirCmp = b.IsDirectory.CompareTo(a.IsDirectory);
                return dirCmp != 0 ? dirCmp : a.Size.CompareTo(b.Size);
            }),
            cellBuilder: e => AttachRowContextMenu(new TextBlock
            {
                Text = e.IsDirectory ? "-" : UiKit.FormatBytes(e.Size),
                Opacity = 0.85,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            }, grid, e)));

        grid.Columns.Add(MakeTemplateColumn(
            header: "最后版本",
            width: 96,
            minWidth: 60,
            comparer: new EntryComparer((a, b) => a.Revision.CompareTo(b.Revision)),
            cellBuilder: e => AttachRowContextMenu(new TextBlock
            {
                Text = $"r{e.Revision}",
                Foreground = UiKit.ThemeBrush("AccentRevBrush", "#1D4ED8"),
                FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            }, grid, e)));

        grid.Columns.Add(MakeTemplateColumn(
            header: "提交作者",
            width: 115,
            minWidth: 55,
            comparer: new EntryComparer((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Author, b.Author)),
            cellBuilder: e =>
            {
                var tb = new TextBlock
                {
                    Text = e.Author,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                if (!string.IsNullOrEmpty(e.Author))
                    ToolTip.SetTip(tb, e.Author);
                return AttachRowContextMenu(tb, grid, e);
            }));

        grid.Columns.Add(MakeTemplateColumn(
            header: "修改日期",
            width: 136,
            minWidth: 75,
            comparer: new EntryComparer((a, b) => Nullable.Compare(a.Date, b.Date)),
            cellBuilder: e => AttachRowContextMenu(new TextBlock
            {
                Text = e.Date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "-",
                Opacity = 0.85,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            }, grid, e)));

        grid.Columns.Add(MakeTemplateColumn(
            header: "排他锁状态",
            width: 108,
            minWidth: 60,
            comparer: new EntryComparer((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.LockOwner ?? string.Empty, b.LockOwner ?? string.Empty)),
            cellBuilder: e =>
            {
                var locked = !string.IsNullOrEmpty(e.LockOwner);
                var tb = new TextBlock
                {
                    Text = locked ? $"🔒 {e.LockOwner}" : "-",
                    Foreground = locked
                        ? UiKit.ThemeBrush("WarnTextBrush", "#B45309")
                        : UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                if (locked)
                {
                    var tip = string.IsNullOrWhiteSpace(e.LockComment)
                        ? $"锁定者: {e.LockOwner}"
                        : $"锁定者: {e.LockOwner}\n备注: {e.LockComment}";
                    ToolTip.SetTip(tb, tip);
                }
                return AttachRowContextMenu(tb, grid, e);
            }));

        grid.DoubleTapped += async (_, ev) =>
        {
            // Ignore double-clicks on column headers / resize grippers / scrollbars
            var src = ev.Source as Visual;
            if (src?.FindAncestorOfType<DataGridColumnHeader>() is not null)
                return;
            if (src?.FindAncestorOfType<DataGridRow>() is null)
                return;

            if (grid.SelectedItem is SvnRepoEntry entry)
            {
                if (entry.IsDirectory)
                    await NavigateToUrlAsync(entry.FullUrl);
                else
                    await DialogRouter.OpenOrLaunchDiffAsync(this, entry.FullUrl, "PREV", _revBox.Text?.Trim() ?? "HEAD");
            }
        };

        return grid;
    }

    private Control AttachRowContextMenu(TextBlock cellText, DataGrid grid, SvnRepoEntry entry)
    {
        var host = new Border
        {
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = cellText
        };

        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = entry.IsDirectory ? "打开此文件夹" : "对比上一版本改动 (Diff)" };
        openItem.Click += async (_, _) =>
        {
            grid.SelectedItem = entry;
            if (entry.IsDirectory)
                await NavigateToUrlAsync(entry.FullUrl);
            else
                await DialogRouter.OpenOrLaunchDiffAsync(this, entry.FullUrl, "PREV", _revBox.Text?.Trim() ?? "HEAD");
        };

        var logItem = new MenuItem { Header = "查看日志 (Show Log)..." };
        logItem.Click += (_, _) =>
        {
            grid.SelectedItem = entry;
            new LogWindow(entry.FullUrl).Show(this);
        };

        var propsItem = new MenuItem { Header = "查看属性 (Properties)..." };
        propsItem.Click += async (_, _) =>
        {
            grid.SelectedItem = entry;
            await ShowPropertiesAsync();
        };

        var copyUrlItem = new MenuItem { Header = "复制完整 URL" };
        copyUrlItem.Click += async (_, _) =>
        {
            if (Clipboard is not null)
                await Clipboard.SetTextAsync(entry.FullUrl);
        };

        var renameItem = new MenuItem { Header = "重命名 / 移动..." };
        renameItem.Click += async (_, _) =>
        {
            grid.SelectedItem = entry;
            await CopyOrMoveSelectedAsync(isMove: true);
        };

        var branchItem = new MenuItem { Header = "复制 / 打分支..." };
        branchItem.Click += async (_, _) =>
        {
            grid.SelectedItem = entry;
            await CopyOrMoveSelectedAsync(isMove: false);
        };

        var deleteItem = new MenuItem { Header = "删除..." };
        deleteItem.Click += async (_, _) =>
        {
            grid.SelectedItem = entry;
            await DeleteSelectedAsync();
        };

        menu.Items.Add(openItem);
        menu.Items.Add(logItem);
        menu.Items.Add(propsItem);
        menu.Items.Add(copyUrlItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(renameItem);
        menu.Items.Add(branchItem);
        menu.Items.Add(deleteItem);

        if (entry.IsDirectory)
        {
            menu.Items.Add(new Separator());
            var checkoutItem = new MenuItem { Header = "检出此目录 (Checkout)..." };
            checkoutItem.Click += (_, _) => new CheckoutWindow(entry.FullUrl).Show(this);
            menu.Items.Add(checkoutItem);
        }
        else if (!string.IsNullOrEmpty(entry.LockOwner))
        {
            menu.Items.Add(new Separator());
            var breakLockItem = new MenuItem { Header = "强制破锁 (Break Lock)" };
            breakLockItem.Click += async (_, _) =>
            {
                grid.SelectedItem = entry;
                await BreakSelectedLockAsync();
            };
            menu.Items.Add(breakLockItem);
        }

        host.ContextMenu = menu;
        return host;
    }

    private static DataGridTemplateColumn MakeTemplateColumn(
        string header,
        double width,
        double minWidth,
        IComparer comparer,
        Func<SvnRepoEntry, Control> cellBuilder)
    {
        return new DataGridTemplateColumn
        {
            Header = header,
            Width = new DataGridLength(width, DataGridLengthUnitType.Pixel),
            MinWidth = minWidth,
            CanUserResize = true,
            CanUserSort = true,
            CustomSortComparer = comparer,
            CellTemplate = new FuncDataTemplate<SvnRepoEntry>((e, _) => e is null ? new Panel() : cellBuilder(e))
        };
    }

    private sealed class EntryComparer(Comparison<SvnRepoEntry> comparison) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is not SvnRepoEntry a) return -1;
            if (y is not SvnRepoEntry b) return 1;
            return comparison(a, b);
        }
    }

    private async Task ResolveInitialTargetAndLoadAsync()
    {
        string targetUrl = _initialInput;
        if (Directory.Exists(_initialInput) || File.Exists(_initialInput))
        {
            var info = await AppRuntime.Instance.Svn.GetInfoAsync(_initialInput);
            if (info is not null && !string.IsNullOrEmpty(info.Url))
            {
                targetUrl = info.Url;
                _repoRootUrl = info.RepositoryRoot;
            }
        }
        await NavigateToUrlAsync(targetUrl);
    }

    private async Task NavigateToUrlAsync(string rawUrl)
    {
        var url = rawUrl.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(url)) return;

        try
        {
            _statusFooter.Text = $"正在读取远端目录: {url} ...";
            if (string.IsNullOrEmpty(_repoRootUrl))
            {
                var info = await AppRuntime.Instance.Svn.GetInfoAsync(url, _revBox.Text?.Trim());
                if (info is not null) _repoRootUrl = info.RepositoryRoot;
            }

            var list = await AppRuntime.Instance.Svn.ListRemoteAsync(url, _revBox.Text?.Trim() ?? "HEAD");
            _currentUrl = url;
            _urlCombo.Text = url;

            _entries.Clear();
            foreach (var item in list) _entries.Add(item);
            _statusFooter.Text = $"当前路径: {_currentUrl} | 共 {_entries.Count} 个条目（双击文件夹进入，双击文件对比改动）";
        }
        catch (Exception ex)
        {
            _statusFooter.Text = $"加载失败: {ex.Message}";
        }
    }

    private async Task NavigateUpAsync()
    {
        if (string.IsNullOrEmpty(_currentUrl)) return;
        if (!string.IsNullOrEmpty(_repoRootUrl) &&
            string.Equals(_currentUrl.TrimEnd('/'), _repoRootUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            return;

        var slashIdx = _currentUrl.LastIndexOf('/');
        if (slashIdx > "svn://".Length)
            await NavigateToUrlAsync(_currentUrl[..slashIdx]);
    }

    private string GetSelectedOrCurrentUrl()
        => _entryGrid.SelectedItem is SvnRepoEntry e ? e.FullUrl : _currentUrl;

    private async Task CreateRemoteFolderAsync()
    {
        var name = await UiKit.PromptTextAsync(this, "远端新建文件夹", "请输入新文件夹名称:");
        if (string.IsNullOrWhiteSpace(name)) return;
        var msg = await UiKit.PromptTextAsync(this, "提交备注", "请输入远端创建目录的提交说明:", $"Create folder {name}");
        if (msg is null) return;

        var res = await AppRuntime.Instance.Svn.MakeRemoteDirAsync($"{_currentUrl}/{Uri.EscapeDataString(name.Trim())}", msg);
        if (res.IsSuccess) await NavigateToUrlAsync(_currentUrl);
        else await UiKit.ShowInfoAsync(this, "新建文件夹失败", res.StandardError);
    }

    private async Task UploadLocalFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择要上传导入远端的文件" });
        if (files.Count == 0) return;

        var localFile = files[0].Path.LocalPath;
        var remoteTarget = $"{_currentUrl}/{Uri.EscapeDataString(Path.GetFileName(localFile))}";
        var msg = await UiKit.PromptTextAsync(this, "上传文件提交说明", $"上传至 {remoteTarget}:", $"Import {Path.GetFileName(localFile)}");
        if (msg is null) return;

        var res = await AppRuntime.Instance.Svn.ImportToRemoteAsync(localFile, remoteTarget, msg);
        if (res.IsSuccess) await NavigateToUrlAsync(_currentUrl);
        else await UiKit.ShowInfoAsync(this, "上传失败", res.StandardError);
    }

    private async Task CopyOrMoveSelectedAsync(bool isMove)
    {
        if (_entryGrid.SelectedItem is not SvnRepoEntry sel) return;
        var dest = await UiKit.PromptTextAsync(this, isMove ? "远端重命名 / 移动" : "远端复制 / 创建分支", "请输入目标完整 URL:", sel.FullUrl);
        if (string.IsNullOrWhiteSpace(dest) || dest == sel.FullUrl) return;
        var msg = await UiKit.PromptTextAsync(this, "提交备注", "请输入提交说明:", $"{(isMove ? "Move" : "Copy")} {sel.Name}");
        if (msg is null) return;

        var res = await AppRuntime.Instance.Svn.CopyOrMoveRemoteAsync(sel.FullUrl, dest.Trim(), isMove, msg, _revBox.Text?.Trim() ?? "HEAD");
        if (res.IsSuccess) await NavigateToUrlAsync(_currentUrl);
        else await UiKit.ShowInfoAsync(this, "操作失败", res.StandardError);
    }

    private async Task DeleteSelectedAsync()
    {
        if (_entryGrid.SelectedItem is not SvnRepoEntry sel) return;
        var msg = await UiKit.PromptTextAsync(this, $"确认删除远端项 {sel.Name}", "请输入删除提交备注（点击取消中止）:", $"Delete {sel.Name}");
        if (msg is null) return;

        var res = await AppRuntime.Instance.Svn.DeleteRemoteAsync([sel.FullUrl], msg);
        if (res.IsSuccess) await NavigateToUrlAsync(_currentUrl);
        else await UiKit.ShowInfoAsync(this, "删除失败", res.StandardError);
    }

    private async Task ShowPropertiesAsync()
    {
        var url = GetSelectedOrCurrentUrl();
        var props = await AppRuntime.Instance.Svn.GetPropertiesAsync(url);
        var text = props.Count == 0
            ? "该路径未设置任何自定义 SVN 属性。"
            : string.Join("\n\n", props.Select(kv => $"[{kv.Key}]\n{kv.Value}"));
        await UiKit.ShowInfoAsync(this, $"SVN 属性检视 - {url}", text);
    }

    private async Task BreakSelectedLockAsync()
    {
        if (_entryGrid.SelectedItem is not SvnRepoEntry sel || string.IsNullOrEmpty(sel.LockOwner))
        {
            await UiKit.ShowInfoAsync(this, "未锁定", "当前所选远端文件未被锁定。");
            return;
        }
        var res = await AppRuntime.Instance.Svn.BreakRemoteLockAsync(sel.FullUrl);
        if (res.IsSuccess) await NavigateToUrlAsync(_currentUrl);
        else await UiKit.ShowInfoAsync(this, "破锁失败", res.StandardError);
    }

    private static Control Spacer() => new Border { Width = 6 };
}
