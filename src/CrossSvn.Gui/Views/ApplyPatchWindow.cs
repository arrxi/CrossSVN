using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrossSvn.Core.Engine;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Dedicated Apply Patch Dialog:
/// - Select or drag-and-drop a `.patch` / `.diff` file
/// - Live-parses affected files &amp; +N/-M line stats from the patch
/// - Supports `--strip` (`-p`) level, Dry-Run conflict preview, colorized Unified Diff preview, and Apply Patch
/// </summary>
public sealed class ApplyPatchWindow : Window
{
    private sealed record PatchFileSummary(string RelativePath, int AddedLines, int RemovedLines, bool IsNewFile, bool IsDeletedFile);

    private readonly string _workingCopyPath;
    private readonly ObservableCollection<PatchFileSummary> _patchFiles = [];

    private readonly TextBox _patchFileBox;
    private readonly ComboBox _stripCombo;
    private readonly TextBlock _summaryHeaderTb;
    private readonly ListBox _patchFilesList;
    private readonly TextBox _outputLogBox;
    private readonly Button _dryRunBtn;
    private readonly Button _previewPatchBtn;
    private readonly Button _applyBtn;

    public ApplyPatchWindow(string workingCopyPath, string? initialPatchFile = null)
    {
        _workingCopyPath = Directory.Exists(workingCopyPath)
            ? Path.GetFullPath(workingCopyPath)
            : (Path.GetDirectoryName(Path.GetFullPath(workingCopyPath)) ?? Environment.CurrentDirectory);

        Title = $"{_workingCopyPath} - 应用补丁 (Apply Patch) - CrossSVN";
        Width = 780;
        Height = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _patchFileBox = new TextBox
        {
            Text = initialPatchFile ?? string.Empty,
            Watermark = "选择或拖入 .patch / .diff 补丁文件..."
        };
        _patchFileBox.TextChanged += (_, _) => ParseSelectedPatchFile();

        var browseBtn = UiKit.MakeButton("浏览...", async (_, _) =>
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 .patch / .diff 补丁文件",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("SVN 补丁文件 (*.patch;*.diff)") { Patterns = ["*.patch", "*.diff"] },
                    new FilePickerFileType("所有文件 (*.*)") { Patterns = ["*.*"] }
                ]
            });
            if (picked.Count > 0)
                _patchFileBox.Text = picked[0].Path.LocalPath;
        });

        _stripCombo = new ComboBox
        {
            ItemsSource = new[] { 0, 1, 2, 3, 4 },
            SelectedIndex = 0,
            Width = 64
        };

        var filePickerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"),
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new TextBlock { Text = "补丁文件:", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 8, 0) },
                new Border { Child = _patchFileBox, [Grid.ColumnProperty] = 1 },
                new Border { Margin = new Thickness(6, 0, 12, 0), Child = browseBtn, [Grid.ColumnProperty] = 2 },
                new TextBlock { Text = "剥离层级 (-p):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), [Grid.ColumnProperty] = 3 },
                new Border { Child = _stripCombo, [Grid.ColumnProperty] = 4 }
            }
        };

        _summaryHeaderTb = new TextBlock
        {
            Text = "补丁涉及的文件清单（支持将 .patch 文件直接拖入本窗口）：",
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 4)
        };

        var filesHeaderBar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 4),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,110,90"),
                Children =
                {
                    new TextBlock { Text = "目标路径", FontWeight = FontWeight.SemiBold, FontSize = 12 },
                    new TextBlock { Text = "变动行数", FontWeight = FontWeight.SemiBold, FontSize = 12, [Grid.ColumnProperty] = 1 },
                    new TextBlock { Text = "类型", FontWeight = FontWeight.SemiBold, FontSize = 12, [Grid.ColumnProperty] = 2 }
                }
            }
        };
        filesHeaderBar[!Border.BackgroundProperty] = new DynamicResourceExtension("ListHeaderBgBrush");
        filesHeaderBar[!Border.BorderBrushProperty] = new DynamicResourceExtension("ListHeaderBorderBrush");

        _patchFilesList = new ListBox
        {
            ItemsSource = _patchFiles,
            ItemTemplate = new FuncDataTemplate<PatchFileSummary>((item, _) =>
            {
                if (item is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110,90"), Margin = new Thickness(2, 0) };

                string action = item.IsNewFile ? "A" : (item.IsDeletedFile ? "D" : "M");
                var (fgKey, _, _) = UiKit.ActionBadgePalette(action);
                var pathPanel = UiKit.CreateIconPathPanel(item.RelativePath, fgKey, item.RelativePath, isDirectory: false, fontSize: 12.5);
                pathPanel.Margin = new Thickness(2, 0, 8, 0);
                ToolTip.SetTip(pathPanel, item.RelativePath);
                grid.Children.Add(pathPanel);

                var statsTb = new TextBlock
                {
                    Text = $"+{item.AddedLines} / -{item.RemovedLines}",
                    FontFamily = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace"),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                statsTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedTextBrush");
                Grid.SetColumn(statsTb, 1);
                grid.Children.Add(statsTb);

                var label = item.IsNewFile ? "Added" : (item.IsDeletedFile ? "Deleted" : "Modified");
                var badge = UiKit.CreateActionBadge(action, label);
                Grid.SetColumn(badge, 2);
                grid.Children.Add(badge);

                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_patchFilesList, ScrollBarVisibility.Disabled);
        _patchFilesList.DoubleTapped += (_, _) => PreviewPatchContent();

        var filesDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(filesHeaderBar, Dock.Top);
        filesDock.Children.Add(filesHeaderBar);
        filesDock.Children.Add(_patchFilesList);

        _outputLogBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace"),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Top,
            Watermark = "点击「干跑预演 (Dry-Run)」可先安全检测补丁冲突，确认无误后再点击「应用补丁」..."
        };

        var splitGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto,160"),
            Children =
            {
                UiKit.MakeSectionBorder(filesDock),
                new TextBlock
                {
                    Text = "预演 / 执行日志:",
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 12,
                    Margin = new Thickness(0, 8, 0, 4),
                    [Grid.RowProperty] = 1
                },
                new Border
                {
                    Child = UiKit.MakeSectionBorder(_outputLogBox),
                    [Grid.RowProperty] = 2
                }
            }
        };

        _dryRunBtn = UiKit.MakeButton("🧪 干跑预演 (Dry-Run)", async (_, _) => await RunApplyPatchAsync(dryRun: true));
        _previewPatchBtn = UiKit.MakeButton("🔍 着色预览补丁", (_, _) => PreviewPatchContent());
        _applyBtn = UiKit.MakePrimaryButton("应用补丁(A)", async (_, _) => await RunApplyPatchAsync(dryRun: false));
        _applyBtn.MinWidth = 96;
        var closeBtn = UiKit.MakeButton("关闭", (_, _) => Close());
        closeBtn.MinWidth = 76;

        var bottomBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"),
            Margin = new Thickness(0, 10, 0, 0),
            Children =
            {
                _dryRunBtn,
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = _previewPatchBtn, [Grid.ColumnProperty] = 1 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = _applyBtn, [Grid.ColumnProperty] = 3 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = closeBtn, [Grid.ColumnProperty] = 4 }
            }
        };

        var root = new DockPanel { Margin = new Thickness(12), LastChildFill = true };
        DockPanel.SetDock(filePickerGrid, Dock.Top);
        DockPanel.SetDock(_summaryHeaderTb, Dock.Top);
        DockPanel.SetDock(bottomBar, Dock.Bottom);
        root.Children.Add(filePickerGrid);
        root.Children.Add(_summaryHeaderTb);
        root.Children.Add(bottomBar);
        root.Children.Add(splitGrid);
        Content = root;

        // Allow dragging a .patch / .diff file directly onto the window
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var first = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
            if (!string.IsNullOrEmpty(first))
                _patchFileBox.Text = first;
            e.Handled = true;
        });

        ParseSelectedPatchFile();
    }

    private void ParseSelectedPatchFile()
    {
        _patchFiles.Clear();
        var path = (_patchFileBox.Text ?? string.Empty).Trim();
        bool exists = !string.IsNullOrEmpty(path) && File.Exists(path);
        _dryRunBtn.IsEnabled = exists;
        _previewPatchBtn.IsEnabled = exists;
        _applyBtn.IsEnabled = exists;

        if (!exists)
        {
            _summaryHeaderTb.Text = "补丁涉及的文件清单（支持将 .patch 文件直接拖入本窗口）：";
            return;
        }

        try
        {
            var text = SvnClientService.ReadTextSmartEncoding(path);
            var parsed = ParsePatchSummaries(text);
            foreach (var p in parsed)
                _patchFiles.Add(p);

            int totalAdd = parsed.Sum(x => x.AddedLines);
            int totalDel = parsed.Sum(x => x.RemovedLines);
            _summaryHeaderTb.Text = $"补丁涉及 {parsed.Count} 个文件（共 +{totalAdd} / -{totalDel} 行，双击可打开着色预览）：";
        }
        catch (Exception ex)
        {
            _summaryHeaderTb.Text = $"解析补丁文件失败: {ex.Message}";
        }
    }

    private static List<PatchFileSummary> ParsePatchSummaries(string patchText)
    {
        var result = new List<PatchFileSummary>();
        string? curPath = null;
        int added = 0, removed = 0;
        bool isNew = false, isDel = false;

        void Flush()
        {
            if (curPath is not null)
                result.Add(new PatchFileSummary(curPath, added, removed, isNew, isDel));
            curPath = null;
            added = 0;
            removed = 0;
            isNew = false;
            isDel = false;
        }

        foreach (var rawLine in patchText.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.StartsWith("Index: ", StringComparison.Ordinal))
            {
                Flush();
                curPath = rawLine["Index: ".Length..].Trim();
            }
            else if (rawLine.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (rawLine.Contains("(nonexistent)", StringComparison.OrdinalIgnoreCase) || rawLine.Contains("/dev/null", StringComparison.OrdinalIgnoreCase))
                    isNew = true;
                if (curPath is null)
                {
                    var p = rawLine[4..].Split('\t')[0].Trim();
                    if (!p.Equals("/dev/null", StringComparison.OrdinalIgnoreCase))
                        curPath = p;
                }
            }
            else if (rawLine.StartsWith("+++ ", StringComparison.Ordinal))
            {
                if (rawLine.Contains("(nonexistent)", StringComparison.OrdinalIgnoreCase) || rawLine.Contains("/dev/null", StringComparison.OrdinalIgnoreCase))
                    isDel = true;
                if (curPath is null)
                {
                    var p = rawLine[4..].Split('\t')[0].Trim();
                    if (!p.Equals("/dev/null", StringComparison.OrdinalIgnoreCase))
                        curPath = p;
                }
            }
            else if (curPath is not null)
            {
                if (rawLine.StartsWith('+') && !rawLine.StartsWith("+++", StringComparison.Ordinal))
                    added++;
                else if (rawLine.StartsWith('-') && !rawLine.StartsWith("---", StringComparison.Ordinal))
                    removed++;
            }
        }
        Flush();
        return result;
    }

    private void PreviewPatchContent()
    {
        var path = (_patchFileBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        var text = SvnClientService.ReadTextSmartEncoding(path);
        DiffMergeWindow.CreateForPatchPreview(
            string.IsNullOrWhiteSpace(text) ? "(补丁文件为空)" : text,
            $"补丁预览: {Path.GetFileName(path)}").Show(this);
    }

    private async Task RunApplyPatchAsync(bool dryRun)
    {
        var patchFile = (_patchFileBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(patchFile) || !File.Exists(patchFile))
        {
            await UiKit.ShowInfoAsync(this, "未选择补丁", "请先选择一个有效的 .patch / .diff 文件。");
            return;
        }

        int strip = _stripCombo.SelectedItem is int s ? s : 0;
        _outputLogBox.Text = dryRun ? "正在执行 --dry-run 预演检测..." : "正在应用补丁...";
        var res = await AppRuntime.Instance.Svn.Shelves.ApplyUnifiedPatchAsync(_workingCopyPath, patchFile, dryRun: dryRun, stripCount: strip);

        var output = string.IsNullOrWhiteSpace(res.StandardOutput) ? res.StandardError : res.StandardOutput;
        if (!string.IsNullOrWhiteSpace(res.StandardError) && !string.IsNullOrWhiteSpace(res.StandardOutput))
            output = $"{res.StandardOutput}\n{res.StandardError}";

        _outputLogBox.Text = dryRun
            ? $"[Dry-Run 预演结果] {(res.IsSuccess ? "✓ 可安全应用" : "⚠️ 存在冲突或路径不匹配")}\n{output}"
            : $"[应用结果] {(res.IsSuccess ? "✓ 补丁已成功应用" : "✗ 应用失败或存在部分冲突")}\n{output}";

        if (!dryRun && res.IsSuccess)
        {
            CrossSvn.Core.Ipc.ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(_workingCopyPath);
            await UiKit.ShowInfoAsync(this, "补丁应用成功", "补丁已成功应用到当前工作副本！");
        }
    }
}
