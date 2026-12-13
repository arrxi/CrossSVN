using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using CrossSvn.Core.Engine;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Dedicated TortoiseSVN-style Unshelve Dialog:
/// 1. ComboBox: select shelf by name
/// 2. ComboBox: select version of the chosen shelf (版本 1 - ..., 版本 2 - ...)
/// 3. TextBox: log message of the selected version
/// 4. File list: affected files in the selected shelf version
/// </summary>
public sealed class UnshelveWindow : Window
{
    private readonly string _workingCopyPath;
    private readonly ObservableCollection<string> _shelfNames = [];
    private readonly ObservableCollection<ShelfManifest> _versions = [];
    private readonly ObservableCollection<ShelvedFileRecord> _affectedFiles = [];

    private readonly ComboBox _nameCombo;
    private readonly ComboBox _versionCombo;
    private readonly TextBox _logBox;
    private readonly ListBox _filesList;
    private readonly Button _deleteBtn;
    private readonly Button _previewDiffBtn;
    private readonly Button _applyBtn;
    private readonly Button _popBtn;

    public UnshelveWindow(string workingCopyPath)
    {
        _workingCopyPath = Directory.Exists(workingCopyPath)
            ? Path.GetFullPath(workingCopyPath)
            : (Path.GetDirectoryName(Path.GetFullPath(workingCopyPath)) ?? Environment.CurrentDirectory);

        Title = $"{_workingCopyPath} - 取消搁置 (Unshelve) - CrossSVN";
        Width = 620;
        Height = 490;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _nameCombo = new ComboBox
        {
            ItemsSource = _shelfNames,
            PlaceholderText = "暂无已保存的搁置...",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _nameCombo.SelectionChanged += (_, _) => OnShelfNameSelected();

        _versionCombo = new ComboBox
        {
            ItemsSource = _versions,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<ShelfManifest>((m, _) =>
                new TextBlock { Text = m?.VersionDisplayLabel ?? string.Empty, VerticalAlignment = VerticalAlignment.Center })
        };
        _versionCombo.SelectionChanged += (_, _) => OnVersionSelected();

        _logBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 96,
            VerticalContentAlignment = VerticalAlignment.Top,
            Watermark = "(无日志说明)"
        };

        var filesHeader = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 4),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,110"),
                Children =
                {
                    new TextBlock { Text = "路径", FontWeight = FontWeight.SemiBold, FontSize = 12 },
                    new TextBlock { Text = "状态", FontWeight = FontWeight.SemiBold, FontSize = 12, [Grid.ColumnProperty] = 1 }
                }
            }
        };
        filesHeader[!Border.BackgroundProperty] = new DynamicResourceExtension("ListHeaderBgBrush");
        filesHeader[!Border.BorderBrushProperty] = new DynamicResourceExtension("ListHeaderBorderBrush");

        _filesList = new ListBox
        {
            ItemsSource = _affectedFiles,
            ItemTemplate = new FuncDataTemplate<ShelvedFileRecord>((rec, _) =>
            {
                if (rec is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110"), Margin = new Thickness(2, 0) };

                var fullPath = Path.Combine(_workingCopyPath, rec.RelativePath);
                var pathPanel = UiKit.CreateIconPathPanel(
                    rec.RelativePath,
                    UiKit.StatusBrushKey(rec.ItemStatus),
                    fullPath,
                    isDirectory: false,
                    fontSize: 12.5);
                pathPanel.Margin = new Thickness(2, 0, 8, 0);
                ToolTip.SetTip(pathPanel, fullPath);
                grid.Children.Add(pathPanel);

                var badge = UiKit.CreateStatusBadge(rec.ItemStatus);
                Grid.SetColumn(badge, 1);
                grid.Children.Add(badge);

                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_filesList, ScrollBarVisibility.Disabled);
        _filesList.DoubleTapped += (_, _) => PreviewSelectedShelfDiff();

        var filesDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(filesHeader, Dock.Top);
        filesDock.Children.Add(filesHeader);
        filesDock.Children.Add(_filesList);
        var filesFrame = UiKit.MakeSectionBorder(filesDock);

        _deleteBtn = UiKit.MakeButton("删除", async (_, _) => await DeleteSelectedVersionAsync());
        _deleteBtn.MinWidth = 72;
        _previewDiffBtn = UiKit.MakeButton("预览 Diff", (_, _) => PreviewSelectedShelfDiff());
        _applyBtn = UiKit.MakePrimaryButton("应用(A)", async (_, _) => await ExecuteUnshelveAsync(keepSnapshot: true));
        _applyBtn.MinWidth = 82;
        _popBtn = UiKit.MakeButton("应用并删除", async (_, _) => await ExecuteUnshelveAsync(keepSnapshot: false));
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());
        cancelBtn.MinWidth = 76;

        var topForm = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("120,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var nameLbl = new TextBlock { Text = "名称:", VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
        Grid.SetRow(nameLbl, 0); Grid.SetColumn(nameLbl, 0);
        Grid.SetRow(_nameCombo, 0); Grid.SetColumn(_nameCombo, 1);
        _nameCombo.Margin = new Thickness(0, 0, 0, 6);

        var verLbl = new TextBlock { Text = "版本(V):", VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
        Grid.SetRow(verLbl, 1); Grid.SetColumn(verLbl, 0);
        Grid.SetRow(_versionCombo, 1); Grid.SetColumn(_versionCombo, 1);

        topForm.Children.Add(nameLbl);
        topForm.Children.Add(_nameCombo);
        topForm.Children.Add(verLbl);
        topForm.Children.Add(_versionCombo);

        var logSection = new StackPanel
        {
            Spacing = 3,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new TextBlock { Text = "日志消息(L):", FontSize = 12.5 },
                _logBox,
                new TextBlock { Text = "影响的文件(F):", FontSize = 12.5, Margin = new Thickness(0, 6, 0, 0) }
            }
        };

        var bottomBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto,Auto"),
            Margin = new Thickness(0, 10, 0, 0),
            Children =
            {
                _deleteBtn,
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = _previewDiffBtn, [Grid.ColumnProperty] = 1 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = _applyBtn, [Grid.ColumnProperty] = 3 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = _popBtn, [Grid.ColumnProperty] = 4 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = cancelBtn, [Grid.ColumnProperty] = 5 }
            }
        };

        var root = new DockPanel { Margin = new Thickness(12), LastChildFill = true };
        DockPanel.SetDock(topForm, Dock.Top);
        DockPanel.SetDock(logSection, Dock.Top);
        DockPanel.SetDock(bottomBar, Dock.Bottom);
        root.Children.Add(topForm);
        root.Children.Add(logSection);
        root.Children.Add(bottomBar);
        root.Children.Add(filesFrame);
        Content = root;

        Opened += (_, _) => ReloadShelves();
    }

    private void ReloadShelves(string? preferredName = null)
    {
        _shelfNames.Clear();
        foreach (var n in AppRuntime.Instance.Svn.Shelves.ListShelfNames(_workingCopyPath))
            _shelfNames.Add(n);

        if (_shelfNames.Count == 0)
        {
            _versions.Clear();
            _affectedFiles.Clear();
            _logBox.Text = string.Empty;
            UpdateActionButtons();
            return;
        }

        int idx = preferredName is not null ? _shelfNames.IndexOf(preferredName) : 0;
        _nameCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void OnShelfNameSelected()
    {
        _versions.Clear();
        _affectedFiles.Clear();
        _logBox.Text = string.Empty;

        if (_nameCombo.SelectedItem is not string name || string.IsNullOrWhiteSpace(name))
        {
            UpdateActionButtons();
            return;
        }

        foreach (var ver in AppRuntime.Instance.Svn.Shelves.ListShelfVersions(_workingCopyPath, name))
            _versions.Add(ver);

        if (_versions.Count > 0)
            _versionCombo.SelectedIndex = _versions.Count - 1; // Select newest version by default
        UpdateActionButtons();
    }

    private void OnVersionSelected()
    {
        _affectedFiles.Clear();
        if (_versionCombo.SelectedItem is not ShelfManifest manifest)
        {
            _logBox.Text = string.Empty;
            UpdateActionButtons();
            return;
        }

        _logBox.Text = manifest.Description;
        foreach (var f in manifest.Files)
            _affectedFiles.Add(f);
        UpdateActionButtons();
    }

    private void UpdateActionButtons()
    {
        bool hasSelection = _versionCombo.SelectedItem is ShelfManifest;
        _deleteBtn.IsEnabled = hasSelection;
        _previewDiffBtn.IsEnabled = hasSelection;
        _applyBtn.IsEnabled = hasSelection;
        _popBtn.IsEnabled = hasSelection;
    }

    private void PreviewSelectedShelfDiff()
    {
        if (_versionCombo.SelectedItem is not ShelfManifest m) return;
        var patch = AppRuntime.Instance.Svn.Shelves.GetShelfPatchPreview(_workingCopyPath, m.Name, m.Version);
        DiffMergeWindow.CreateForPatchPreview(
            string.IsNullOrWhiteSpace(patch) ? "(仅包含二进制或新增文件快照)" : patch,
            $"搁置快照: {m.Name} ({m.VersionDisplayLabel})").Show(this);
    }

    private async Task ExecuteUnshelveAsync(bool keepSnapshot)
    {
        if (_versionCombo.SelectedItem is not ShelfManifest m) return;
        try
        {
            int count = await AppRuntime.Instance.Svn.Shelves.UnshelveAsync(
                _workingCopyPath,
                m.Name,
                m.Version,
                keepShelfSnapshot: keepSnapshot);
            CrossSvn.Core.Ipc.ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(_workingCopyPath);
            await UiKit.ShowInfoAsync(
                this,
                "取消搁置成功",
                $"已将「{m.Name}」({m.VersionDisplayLabel}) 的 {count} 个文件恢复至工作副本！");
            Close();
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "取消搁置失败", ex.Message);
        }
    }

    private async Task DeleteSelectedVersionAsync()
    {
        if (_versionCombo.SelectedItem is not ShelfManifest m) return;
        bool confirmed = await UiKit.ConfirmAsync(
            this,
            "删除搁置版本",
            $"确定删除搁置「{m.Name}」的 {m.VersionDisplayLabel} 吗？删除后无法恢复。");
        if (!confirmed) return;

        AppRuntime.Instance.Svn.Shelves.DeleteShelf(_workingCopyPath, m.Name, m.Version);
        ReloadShelves(preferredName: m.Name);
    }
}
