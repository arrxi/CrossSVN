using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using CrossSvn.Core.Diff;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Built-in Cross-Platform Structured Spreadsheet Diff Viewer (FR-07-03 P1):
/// Natively compares `.xlsx`, `.csv`, and `.tsv` workbooks by Primary Key Column or Row Number,
/// with vertical UI virtualization and instant "Only show modified/added/removed rows" filtering.
/// </summary>
public sealed class TableDiffWindow : Window
{
    private IReadOnlyList<SpreadsheetSheet> _leftWorkbook = [];
    private IReadOnlyList<SpreadsheetSheet> _rightWorkbook = [];
    private TableDiffSheetResult? _currentResult;
    private bool _leftWasMissingInHistory;
    private string? _exportErrorMessage;

    private readonly ComboBox _sheetCombo;
    private readonly ComboBox _alignModeCombo;
    private readonly CheckBox _onlyDiffCheck;
    private readonly Border _noticeBannerHost;
    private readonly TextBlock _summaryText;
    private readonly StackPanel _headerRowPanel;
    private readonly ListBox _rowsList;
    private readonly ObservableCollection<TableDiffRow> _visibleRows = [];

    public static TableDiffWindow CreateForTwoLocalFiles(string leftFilePath, string rightFilePath)
    {
        return new TableDiffWindow(rightFilePath, leftRev: null, rightRev: null, explicitLeftFilePath: leftFilePath);
    }

    public TableDiffWindow(string pathOrUrl, string? leftRev = null, string? rightRev = null, string? explicitLeftFilePath = null)
    {
        Title = $"CrossSVN - 结构化配表差异对比器 (.xlsx / .csv / .tsv) - {Path.GetFileName(pathOrUrl)}";
        Width = 1120;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _sheetCombo = new ComboBox { Width = 200 };
        _sheetCombo.SelectionChanged += (_, _) => RecomputeSelectedSheet();

        _alignModeCombo = new ComboBox
        {
            ItemsSource = new[] { "智能按第 1 列主键 (ID) 对齐", "严格按物理行号顺序对齐" },
            SelectedIndex = 0,
            Width = 220
        };
        _alignModeCombo.SelectionChanged += (_, _) => RecomputeSelectedSheet();

        _onlyDiffCheck = new CheckBox { Content = "仅显示存在差异的行", IsChecked = false };
        _onlyDiffCheck.IsCheckedChanged += (_, _) => ApplyFilter();

        _noticeBannerHost = new Border { IsVisible = false, Margin = new Thickness(0, 0, 0, 8) };
        _summaryText = new TextBlock { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _headerRowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 4) };

        var headerScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _headerRowPanel
        };

        var rowsList = new ListBox
        {
            ItemsSource = _visibleRows,
            ItemTemplate = new FuncDataTemplate<TableDiffRow>((row, _) =>
            {
                if (row is null) return new Panel();
                IBrush? rowBg = row.Kind switch
                {
                    DiffLineKind.Added => UiKit.ThemeBrush("DiffAddedBgBrush", "#DCFCE7"),
                    DiffLineKind.Removed => UiKit.ThemeBrush("DiffRemovedBgBrush", "#FEE2E2"),
                    DiffLineKind.Modified => UiKit.ThemeBrush("DiffModifiedLeftBgBrush", "#FEF3C7"),
                    _ => null
                };

                var lineStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                lineStack.Children.Add(new Border
                {
                    Width = 115,
                    Padding = new Thickness(6, 2),
                    Child = new TextBlock
                    {
                        Text = row.KeyLabel,
                        Foreground = UiKit.ThemeBrush("PrimaryTextBrush", "#0F172A"),
                        FontWeight = FontWeight.Bold,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                });

                foreach (var cell in row.Cells.Take(32))
                {
                    var cellBorder = new Border
                    {
                        Width = 155,
                        Padding = new Thickness(6, 2),
                        CornerRadius = new CornerRadius(3),
                        Background = cell.IsModified && row.Kind == DiffLineKind.Modified
                            ? UiKit.ThemeBrush("DiffRemovedSpanBrush", "#FCD34D")
                            : null,
                        Child = new TextBlock
                        {
                            Text = cell.DisplayText,
                            Foreground = UiKit.ThemeBrush("PrimaryTextBrush", "#0F172A"),
                            FontWeight = cell.IsModified ? FontWeight.SemiBold : FontWeight.Normal,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        }
                    };
                    if (!string.IsNullOrEmpty(cell.DisplayText))
                        ToolTip.SetTip(cellBorder, cell.DisplayText);
                    lineStack.Children.Add(cellBorder);
                }

                return new Border
                {
                    Background = rowBg,
                    CornerRadius = new CornerRadius(4),
                    Child = lineStack
                };
            })
        };
        _rowsList = rowsList;
        ScrollViewer.SetHorizontalScrollBarVisibility(rowsList, ScrollBarVisibility.Auto);
        rowsList.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.Source is ScrollViewer sv)
                headerScroll.Offset = new Vector(sv.Offset.X, 0);
        });

        var topBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new TextBlock { Text = "工作表 (Sheet):", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 6, 0) },
                _sheetCombo,
                new Border { Width = 14 },
                new TextBlock { Text = "对齐策略:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                _alignModeCombo,
                new Border { Width = 14 },
                _onlyDiffCheck
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new StackPanel { Children = { topBar, _noticeBannerHost }, [DockPanel.DockProperty] = Dock.Top },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Margin = new Thickness(0, 10, 0, 0),
                    Children =
                    {
                        _summaryText,
                        new StackPanel { Children = { UiKit.MakeButton("关闭", (_, _) => Close()) }, [Grid.ColumnProperty] = 1 }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                UiKit.MakeSectionBorder(
                    new DockPanel
                    {
                        Children =
                        {
                            new Border
                            {
                                BorderThickness = new Thickness(0, 0, 0, 1),
                                BorderBrush = UiKit.ThemeBrush("CardBorderBrush"),
                                Child = headerScroll,
                                [DockPanel.DockProperty] = Dock.Top
                            },
                            rowsList
                        }
                    })
            }
        };

        if (!string.IsNullOrEmpty(explicitLeftFilePath))
        {
            Title = $"CrossSVN - 结构化配表差异对比器 - {Path.GetFileName(explicitLeftFilePath)} ↔ {Path.GetFileName(pathOrUrl)}";
            Opened += (_, _) => LoadTwoLocalSpreadsheets(explicitLeftFilePath, pathOrUrl);
        }
        else
        {
            Opened += async (_, _) => await LoadSpreadsheetsAsync(pathOrUrl, leftRev, rightRev);
        }
    }

    private void LoadTwoLocalSpreadsheets(string leftFile, string rightFile)
    {
        try
        {
            _noticeBannerHost.IsVisible = false;
            _leftWorkbook = File.Exists(leftFile) ? TableDiffEngine.LoadWorkbook(leftFile, Path.GetFileName(leftFile)) : [];
            _rightWorkbook = File.Exists(rightFile) ? TableDiffEngine.LoadWorkbook(rightFile, Path.GetFileName(rightFile)) : [];

            var sheetNames = _rightWorkbook.Select(s => s.Name)
                .Union(_leftWorkbook.Select(s => s.Name), StringComparer.Ordinal)
                .ToList();
            _sheetCombo.ItemsSource = sheetNames;
            if (sheetNames.Count > 0)
                _sheetCombo.SelectedIndex = 0;
            else
                _summaryText.Text = "未解析到任何有效工作表。";
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"解析工作簿失败: {ex.Message}";
        }
    }

    private async Task LoadSpreadsheetsAsync(string pathOrUrl, string? leftRev, string? rightRev)
    {
        var ext = Path.GetExtension(pathOrUrl);
        var tmpLeft = Path.Combine(Path.GetTempPath(), $"xsvn_tblL_{Guid.NewGuid():N}{ext}");
        var tmpRight = Path.Combine(Path.GetTempPath(), $"xsvn_tblR_{Guid.NewGuid():N}{ext}");

        try
        {
            _summaryText.Text = "正在导出并解析双版本工作簿，请稍候...";

            bool leftOk, rightOk;
            string? leftErr, rightErr;

            if (string.IsNullOrEmpty(leftRev) && string.IsNullOrEmpty(rightRev))
            {
                (leftOk, leftErr) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, "BASE", tmpLeft, "BASE");
                (rightOk, rightErr) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, "WORKING", tmpRight);
            }
            else
            {
                var r1 = leftRev ?? "PREV";
                var r2 = rightRev ?? "HEAD";
                var peg = string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) ? "BASE" : r2;

                (leftOk, leftErr) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, r1, tmpLeft, peg);
                (rightOk, rightErr) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, r2, tmpRight, peg);
            }

            _exportErrorMessage = leftErr ?? rightErr;
            _leftWasMissingInHistory = !leftOk && string.IsNullOrEmpty(leftErr);

            if (!string.IsNullOrEmpty(_exportErrorMessage))
            {
                _noticeBannerHost.Child = UiKit.MakeBanner($"导出历史基准版本失败: {_exportErrorMessage}", BannerTone.Warning);
                _noticeBannerHost.IsVisible = true;
            }
            else if (_leftWasMissingInHistory)
            {
                _noticeBannerHost.Child = UiKit.MakeBanner("提示：该配表在对比起点版本尚不存在（属于首次新增文件），因此表中全部数据行均标记为新增。", BannerTone.Info);
                _noticeBannerHost.IsVisible = true;
            }
            else
            {
                _noticeBannerHost.IsVisible = false;
            }

            var logicalName = Path.GetFileName(Uri.UnescapeDataString(pathOrUrl.TrimEnd('/')));
            _leftWorkbook = leftOk ? TableDiffEngine.LoadWorkbook(tmpLeft, logicalName) : [];
            _rightWorkbook = rightOk ? TableDiffEngine.LoadWorkbook(tmpRight, logicalName) : [];

            var sheetNames = _rightWorkbook.Select(s => s.Name)
                .Union(_leftWorkbook.Select(s => s.Name), StringComparer.Ordinal)
                .ToList();
            _sheetCombo.ItemsSource = sheetNames;
            if (sheetNames.Count > 0)
                _sheetCombo.SelectedIndex = 0;
            else
                _summaryText.Text = "未解析到任何有效工作表。";
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"解析工作簿失败: {ex.Message}";
        }
        finally
        {
            try { if (File.Exists(tmpLeft)) File.Delete(tmpLeft); } catch { }
            try { if (File.Exists(tmpRight)) File.Delete(tmpRight); } catch { }
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        bool ctrlOrCmd = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (ctrlOrCmd && e.Key == Key.G && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) && _visibleRows.Count > 0)
        {
            e.Handled = true;
            _ = ShowGoToRowDialogAsync();
        }
    }

    private async Task ShowGoToRowDialogAsync()
    {
        if (_visibleRows.Count == 0) return;
        int currentRow = Math.Clamp(_rowsList.SelectedIndex + 1, 1, _visibleRows.Count);
        var dlg = new GoToLineDialog(
            currentRow,
            _visibleRows.Count,
            GuiLocalizer.Format("dialog.goto_line.prompt", _visibleRows.Count),
            GuiLocalizer.L("dialog.goto_line.title"));
        var result = await dlg.ShowDialog<int?>(this);
        if (result.HasValue)
        {
            int idx = Math.Clamp(result.Value - 1, 0, _visibleRows.Count - 1);
            _rowsList.SelectedIndex = idx;
            _rowsList.ScrollIntoView(_visibleRows[idx]);
        }
    }

    private void RecomputeSelectedSheet()
    {
        if (_sheetCombo.SelectedItem is not string sheetName) return;
        var leftSheet = _leftWorkbook.FirstOrDefault(s => s.Name == sheetName)
                        ?? (_leftWorkbook.Count == 1 && _rightWorkbook.Count == 1 ? _leftWorkbook[0] : new SpreadsheetSheet(sheetName, []));
        var rightSheet = _rightWorkbook.FirstOrDefault(s => s.Name == sheetName)
                         ?? (_leftWorkbook.Count == 1 && _rightWorkbook.Count == 1 ? _rightWorkbook[0] : new SpreadsheetSheet(sheetName, []));

        int? keyCol = _alignModeCombo.SelectedIndex == 0 ? 0 : null;
        _currentResult = TableDiffEngine.CompareSheets(leftSheet, rightSheet, keyCol);

        _headerRowPanel.Children.Clear();
        _headerRowPanel.Children.Add(new Border
        {
            Width = 115,
            Padding = new Thickness(6, 4),
            Child = new TextBlock { Text = "主键 / 行号", FontWeight = FontWeight.Bold }
        });
        foreach (var h in _currentResult.Headers.Take(32))
        {
            _headerRowPanel.Children.Add(new Border
            {
                Width = 155,
                Padding = new Thickness(6, 4),
                Child = new TextBlock { Text = h, FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis }
            });
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        _visibleRows.Clear();
        if (_currentResult is null) return;

        bool onlyDiff = _onlyDiffCheck.IsChecked == true;
        foreach (var row in _currentResult.Rows)
        {
            if (onlyDiff && row.Kind == DiffLineKind.Unchanged) continue;
            _visibleRows.Add(row);
        }

        int totalDiffs = _currentResult.AddedCount + _currentResult.RemovedCount + _currentResult.ModifiedCount;
        var sheetName = _currentResult.SheetName;

        if (totalDiffs == 0 && _currentResult.Rows.Count > 0)
        {
            _summaryText.Text = $"工作表 [{sheetName}]：两版本内容 100% 完全一致（共 {_currentResult.Rows.Count} 行，当前显示 {_visibleRows.Count} 行）";
        }
        else
        {
            _summaryText.Text =
                $"工作表 [{sheetName}] 对比统计：新增 {_currentResult.AddedCount} 行  |  删除 {_currentResult.RemovedCount} 行  |  单元格修改 {_currentResult.ModifiedCount} 行  |  正在显示 {_visibleRows.Count} / {_currentResult.Rows.Count} 行";
        }
    }
}
