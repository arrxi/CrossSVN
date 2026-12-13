using System.Collections.ObjectModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Dedicated TortoiseSVN-style Create Patch Dialog:
/// - Top: Added / modified / unversioned files list with checkboxes, icons, and status badges
/// - Options: Show unversioned files + Select/Deselect all
/// - Actions: Preview Unified Diff, Copy to clipboard, Save `.patch` file
/// </summary>
public sealed class CreatePatchWindow : Window
{
    public sealed class CheckableEntry : BatchCheckableRowBase
    {
        public required SvnStatusEntry Entry { get; init; }
    }

    private readonly string _workingCopyPath;
    private readonly HashSet<string>? _preselectedFullPaths;
    private readonly ObservableCollection<CheckableEntry> _entries = [];

    private readonly ListBox _listBox;
    private readonly TextBlock _emptyHint;
    private readonly CheckBox _showUnversionedCheck;
    private readonly CheckBox _selectAllCheck;
    private readonly Button _okBtn;
    private readonly Button _previewBtn;
    private readonly Button _copyBtn;
    private bool _syncingSelectAll;

    public CreatePatchWindow(string workingCopyPath, IEnumerable<string>? preselectedPaths = null)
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

        Title = $"{_workingCopyPath} - 创建补丁 (Create Patch) - CrossSVN";
        Width = 640;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _emptyHint = new TextBlock
        {
            Text = "没有可创建补丁的变更文件",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12.5,
            IsVisible = false
        };
        _emptyHint[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedTextBrush");

        var headerBar = new Border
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
        headerBar[!Border.BackgroundProperty] = new DynamicResourceExtension("ListHeaderBgBrush");
        headerBar[!Border.BorderBrushProperty] = new DynamicResourceExtension("ListHeaderBorderBrush");

        _listBox = new ListBox
        {
            ItemsSource = _entries,
            SelectionMode = SelectionMode.Multiple,
            ItemTemplate = new FuncDataTemplate<CheckableEntry>((row, _) =>
            {
                if (row is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110"), Margin = new Thickness(2, 0) };

                var cb = UiKit.CreateBatchCheckBox(_listBox!, row, UpdateButtonsAndSelectAllState);
                var icon = UiKit.CreateFileTypeIcon(row.Entry.FullPath, row.Entry.IsMacOsPackage || Directory.Exists(row.Entry.FullPath));
                var pathTxt = UiKit.CreateStatusPathText(
                    row.Entry.RelativePath,
                    UiKit.StatusBrushKey(row.Entry.ItemStatus),
                    fontSize: 12.5);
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
        UiKit.EnableBatchCheckListBox<CheckableEntry>(_listBox, UpdateButtonsAndSelectAllState);
        ScrollViewer.SetHorizontalScrollBarVisibility(_listBox, ScrollBarVisibility.Disabled);
        _listBox.DoubleTapped += async (_, _) =>
        {
            if (_listBox.SelectedItem is CheckableEntry sel)
                await DialogRouter.OpenOrLaunchDiffAsync(this, sel.Entry.FullPath);
        };

        var listDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(headerBar, Dock.Top);
        listDock.Children.Add(headerBar);
        listDock.Children.Add(new Grid { Children = { _listBox, _emptyHint } });
        var listFrame = UiKit.MakeSectionBorder(listDock);

        _showUnversionedCheck = new CheckBox
        {
            Content = "显示无版本控制的文件(U)",
            IsChecked = true
        };
        _showUnversionedCheck.IsCheckedChanged += async (_, _) => await ReloadAsync();

        _selectAllCheck = new CheckBox
        {
            Content = "全选/全不选(A)",
            IsChecked = false
        };
        _selectAllCheck.IsCheckedChanged += (_, _) =>
        {
            if (_syncingSelectAll) return;
            bool target = _selectAllCheck.IsChecked == true;
            foreach (var r in _entries)
                r.IsChecked = target;
            UpdateButtonsAndSelectAllState();
        };

        _previewBtn = UiKit.MakeButton("预览补丁", async (_, _) => await PreviewPatchAsync());
        _copyBtn = UiKit.MakeButton("复制到剪贴板", async (_, _) => await CopyPatchToClipboardAsync());
        _okBtn = UiKit.MakePrimaryButton("确定(O)", async (_, _) => await SavePatchAsync());
        _okBtn.MinWidth = 82;
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());
        cancelBtn.MinWidth = 76;

        var bottomSection = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                _showUnversionedCheck,
                _selectAllCheck,
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"),
                    Margin = new Thickness(0, 4, 0, 0),
                    Children =
                    {
                        _previewBtn,
                        new Border { Margin = new Thickness(6, 0, 0, 0), Child = _copyBtn, [Grid.ColumnProperty] = 1 },
                        new Border { Margin = new Thickness(6, 0, 0, 0), Child = _okBtn, [Grid.ColumnProperty] = 3 },
                        new Border { Margin = new Thickness(6, 0, 0, 0), Child = cancelBtn, [Grid.ColumnProperty] = 4 }
                    }
                }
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
            var statusEntries = await AppRuntime.Instance.Svn.GetStatusAsync(
                _workingCopyPath,
                includeUnversioned: _showUnversionedCheck.IsChecked == true,
                includeIgnored: false);

            _entries.Clear();
            foreach (var e in statusEntries
                .Where(e => !e.IsSystemJunk && (e.ItemStatus != SvnItemStatus.Normal || e.PropsStatus != SvnItemStatus.None))
                .OrderBy(e => UiKit.StatusSortRank(e.ItemStatus))
                .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                bool shouldCheck = _preselectedFullPaths is not null
                    ? _preselectedFullPaths.Contains(Path.GetFullPath(e.FullPath))
                    : e.ItemStatus != SvnItemStatus.Unversioned;
                _entries.Add(new CheckableEntry { Entry = e, IsChecked = shouldCheck });
            }

            _emptyHint.IsVisible = _entries.Count == 0;
            UpdateButtonsAndSelectAllState();
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "扫描变更失败", ex.Message);
        }
    }

    private void UpdateButtonsAndSelectAllState()
    {
        int checkedCount = _entries.Count(r => r.IsChecked);
        _okBtn.IsEnabled = checkedCount > 0;
        _previewBtn.IsEnabled = checkedCount > 0;
        _copyBtn.IsEnabled = checkedCount > 0;

        _syncingSelectAll = true;
        try
        {
            _selectAllCheck.IsChecked = _entries.Count > 0 && checkedCount == _entries.Count;
        }
        finally
        {
            _syncingSelectAll = false;
        }
    }

    private async Task<string> BuildSelectedPatchAsync()
    {
        var selected = _entries.Where(x => x.IsChecked).Select(x => x.Entry).ToList();
        var trackedPaths = selected.Where(e => e.ItemStatus != SvnItemStatus.Unversioned).Select(e => e.FullPath).ToList();
        var unversionedEntries = selected.Where(e => e.ItemStatus == SvnItemStatus.Unversioned && File.Exists(e.FullPath)).ToList();

        var sb = new StringBuilder();
        if (trackedPaths.Count > 0)
        {
            var diff = await AppRuntime.Instance.Svn.Shelves.CreateUnifiedPatchAsync(_workingCopyPath, trackedPaths);
            if (!string.IsNullOrEmpty(diff))
                sb.Append(diff);
        }

        // Synthesize standard SVN unified diff blocks for checked unversioned text files
        foreach (var unver in unversionedEntries)
        {
            var rel = unver.RelativePath.Replace('\\', '/');
            var content = await File.ReadAllTextAsync(unver.FullPath, Encoding.UTF8);
            var lines = content.Replace("\r\n", "\n").Split('\n');
            if (lines.Length > 0 && lines[^1] == string.Empty)
                lines = lines[..^1];

            if (sb.Length > 0 && !sb.ToString().EndsWith('\n'))
                sb.AppendLine();
            sb.AppendLine($"Index: {rel}");
            sb.AppendLine("===================================================================");
            sb.AppendLine($"--- {rel}\t(nonexistent)");
            sb.AppendLine($"+++ {rel}\t(working copy)");
            if (lines.Length > 0)
            {
                sb.AppendLine($"@@ -0,0 +1,{lines.Length} @@");
                foreach (var line in lines)
                    sb.Append('+').AppendLine(line);
            }
        }

        return sb.ToString();
    }

    private async Task PreviewPatchAsync()
    {
        var diff = await BuildSelectedPatchAsync();
        DiffMergeWindow.CreateForPatchPreview(
            string.IsNullOrWhiteSpace(diff) ? "(当前所选条目无文本差异)" : diff,
            $"补丁预览 - {_workingCopyPath}").Show(this);
    }

    private async Task CopyPatchToClipboardAsync()
    {
        var diff = await BuildSelectedPatchAsync();
        if (Clipboard is not null)
            await Clipboard.SetTextAsync(diff);
        await UiKit.ShowInfoAsync(this, "已复制", $"已将 {diff.Length} 字符的标准 Unified Diff 补丁写入剪贴板。");
    }

    private async Task SavePatchAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存补丁文件",
            DefaultExtension = "patch",
            SuggestedFileName = $"changes_{DateTime.Now:yyyyMMdd_HHmm}.patch",
            FileTypeChoices =
            [
                new FilePickerFileType("SVN 补丁文件 (*.patch;*.diff)") { Patterns = ["*.patch", "*.diff"] },
                new FilePickerFileType("所有文件 (*.*)") { Patterns = ["*.*"] }
            ]
        });
        if (file is null) return;

        var diff = await BuildSelectedPatchAsync();
        await File.WriteAllTextAsync(file.Path.LocalPath, diff, new UTF8Encoding(false));
        await UiKit.ShowInfoAsync(this, "补丁已保存", $"补丁已成功保存至：\n{file.Path.LocalPath}");
        Close();
    }
}
