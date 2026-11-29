using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Revision Graph Branch Topology & Repository Commit Statistics Window (FR-05-05 P2).
/// Supports interactive 2-node selection for Diff, SVG/PNG export, Weekly/Monthly commit charts, and Author breakdown.
/// </summary>
public sealed class RevisionGraphStatsWindow : Window
{
    private readonly string _targetPathOrUrl;
    private string _repoRootUrl = string.Empty;
    private RevisionGraphModel _graphModel = new([], [], []);
    private RepositoryStatisticsReport _statsReport = new(0, 0, 0, 0, [], [], []);
    private readonly GraphCanvasControl _graphCanvas;
    private readonly StatsTrendChartControl _trendChart;
    private readonly ObservableCollection<AuthorStatEntry> _authorRows = [];
    private readonly ComboBox _limitCombo;
    private readonly TextBlock _selectionStatusText;
    private readonly TextBlock _statsSummaryBanner;
    private bool _showMonthlyChart;

    public RevisionGraphStatsWindow(string pathOrUrl)
    {
        _targetPathOrUrl = pathOrUrl;
        Title = $"CrossSVN - 分支演进图谱与研发统计 (Revision Graph & Statistics) - {pathOrUrl}";
        Width = 1080;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _limitCombo = new ComboBox
        {
            ItemsSource = new[] { "最近 150 条", "最近 400 条", "全部历史" },
            SelectedIndex = 0,
            Width = 140
        };

        _selectionStatusText = new TextBlock
        {
            Text = "提示：点击图中任意两个版本节点即可一键对比跨节点/跨分支差异。",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12.5
        };

        _graphCanvas = new GraphCanvasControl();
        _graphCanvas.SelectionChanged += () =>
        {
            var sel = _graphCanvas.SelectedRevisions;
            _selectionStatusText.Text = sel.Count switch
            {
                0 => "未选择节点（点击任意节点选中 A，再点另一节点选中 B）",
                1 => $"已选中节点 A: r{sel[0]}（请再点击另一个版本节点作为 B）",
                _ => $"已选中对比区间: r{Math.Min(sel[0], sel[1])} ↔ r{Math.Max(sel[0], sel[1])}"
            };
        };

        _trendChart = new StatsTrendChartControl { Height = 230 };
        _statsSummaryBanner = new TextBlock { FontWeight = FontWeight.Bold, FontSize = 14 };

        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "🌿 分支演进拓扑图谱 (Revision Graph)", Content = BuildGraphTab() },
                new TabItem { Header = "📊 提交趋势与团队统计 (Statistics)", Content = BuildStatsTab() }
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(14),
            Children = { tabs }
        };

        Opened += async (_, _) => await LoadHistoryAndRenderAsync();
    }

    private Control BuildGraphTab()
    {
        var reloadBtn = UiKit.MakeButton("重新扫描仓库拓扑", async (_, _) => await LoadHistoryAndRenderAsync());
        var diffSelectedBtn = UiKit.MakePrimaryButton("🔍 对比所选两节点 (Diff A ↔ B)", async (_, _) =>
        {
            var sel = _graphCanvas.SelectedRevisions;
            if (sel.Count < 2)
            {
                await UiKit.ShowInfoAsync(this, "请选择两个节点", "请在下方演进图谱中依次点击两个版本圆点（A 与 B），再点击对比。");
                return;
            }
            long r1 = Math.Min(sel[0], sel[1]);
            long r2 = Math.Max(sel[0], sel[1]);
            var target = !string.IsNullOrEmpty(_repoRootUrl) ? _repoRootUrl : _targetPathOrUrl;
            new CompareRevisionsWindow(target, r1.ToString(), r2.ToString()).Show(this);
        });

        var exportSvgBtn = UiKit.MakeButton("导出 SVG 矢量图...", async (_, _) =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出分支演进图谱 SVG",
                SuggestedFileName = "revision_graph.svg"
            });
            if (file is null) return;
            var svg = RevisionGraphEngine.ExportToSvg(_graphModel);
            await File.WriteAllTextAsync(file.Path.LocalPath, svg, new UTF8Encoding(false));
            await UiKit.ShowInfoAsync(this, "SVG 导出完成", $"已导出至:\n{file.Path.LocalPath}");
        });

        var exportPngBtn = UiKit.MakeButton("导出 PNG 图片...", async (_, _) =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出分支演进图谱 PNG",
                SuggestedFileName = "revision_graph.png"
            });
            if (file is null) return;

            int w = Math.Max(680, (int)_graphCanvas.Width);
            int h = Math.Max(260, (int)_graphCanvas.Height);
            _graphCanvas.Measure(new Size(w, h));
            _graphCanvas.Arrange(new Rect(0, 0, w, h));

            using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
            rtb.Render(_graphCanvas);
            rtb.Save(file.Path.LocalPath);
            await UiKit.ShowInfoAsync(this, "PNG 导出完成", $"已导出至:\n{file.Path.LocalPath}");
        });

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = _graphCanvas
        };

        return new DockPanel
        {
            Margin = new Thickness(8),
            Children =
            {
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 0, 0, 8),
                    Children =
                    {
                        _limitCombo,
                        new Border { Width = 8 },
                        reloadBtn,
                        new Border { Width = 12 },
                        diffSelectedBtn,
                        new Border { Width = 8 },
                        exportSvgBtn,
                        new Border { Width = 8 },
                        exportPngBtn
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                new Border
                {
                    Margin = new Thickness(0, 6, 0, 0),
                    Child = _selectionStatusText,
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                UiKit.MakeSectionBorder(scroller)
            }
        };
    }

    private Control BuildStatsTab()
    {
        var weekBtn = UiKit.MakeButton("按周统计 (Weekly)", (_, _) =>
        {
            _showMonthlyChart = false;
            _trendChart.SetData(_statsReport.ByWeek, "按周提交频次趋势 (ISO Week)");
        });
        var monthBtn = UiKit.MakeButton("按月统计 (Monthly)", (_, _) =>
        {
            _showMonthlyChart = true;
            _trendChart.SetData(_statsReport.ByMonth, "按月提交频次趋势 (YYYY-MM)");
        });

        var authorList = new ListBox
        {
            ItemsSource = _authorRows,
            ItemTemplate = new FuncDataTemplate<AuthorStatEntry>((a, _) =>
            {
                if (a is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("150,90,220,120,*"), Margin = new Thickness(6, 3) };
                grid.Children.Add(new TextBlock { Text = $"👤 {a.Author}", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });

                var cntTxt = new TextBlock { Text = $"{a.CommitCount} 次 ({a.Percentage:F1}%)", VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(cntTxt, 1);
                grid.Children.Add(cntTxt);

                var barBg = new Border
                {
                    Height = 12,
                    Width = 200,
                    CornerRadius = new CornerRadius(6),
                    Background = SolidColorBrush.Parse("#3394A3B8"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new Border
                    {
                        Height = 12,
                        Width = Math.Max(4, 2.0 * a.Percentage),
                        CornerRadius = new CornerRadius(6),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Background = UiKit.ThemeBrush("AccentRevBrush", "#2563EB")
                    }
                };
                Grid.SetColumn(barBg, 2);
                grid.Children.Add(barBg);

                var filesTxt = new TextBlock { Text = $"改动 {a.ChangedFilesCount} 项", Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(filesTxt, 3);
                grid.Children.Add(filesTxt);

                var spanTxt = new TextBlock
                {
                    Text = $"{a.FirstCommit.LocalDateTime:yyyy-MM-dd} ~ {a.LastCommit.LocalDateTime:yyyy-MM-dd}",
                    Opacity = 0.7,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(spanTxt, 4);
                grid.Children.Add(spanTxt);
                return grid;
            })
        };

        return new DockPanel
        {
            Margin = new Thickness(8),
            Children =
            {
                new StackPanel
                {
                    Spacing = 8,
                    Margin = new Thickness(0, 0, 0, 10),
                    Children =
                    {
                        new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                            Children =
                            {
                                _statsSummaryBanner,
                                new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { weekBtn }, [Grid.ColumnProperty] = 1 },
                                new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { monthBtn }, [Grid.ColumnProperty] = 2 }
                            }
                        },
                        UiKit.MakeCard(_trendChart, new Thickness(10)),
                        new TextBlock { Text = "团队成员提交贡献占比：", FontWeight = FontWeight.Bold, Margin = new Thickness(0, 4, 0, 0) }
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                UiKit.MakeSectionBorder(authorList)
            }
        };
    }

    private async Task LoadHistoryAndRenderAsync()
    {
        try
        {
            int limit = _limitCombo.SelectedIndex switch
            {
                0 => 150,
                1 => 400,
                _ => 0
            };

            var info = await AppRuntime.Instance.Svn.GetInfoAsync(_targetPathOrUrl);
            _repoRootUrl = info?.RepositoryRoot ?? _targetPathOrUrl;
            var scanUrl = !string.IsNullOrEmpty(info?.RepositoryRoot) ? info.RepositoryRoot : _targetPathOrUrl;

            var logs = await AppRuntime.Instance.Svn.GetLogAsync(scanUrl, "HEAD", "1", limit: limit, stopOnCopy: false);
            _graphModel = RevisionGraphEngine.BuildGraph(logs);
            _graphCanvas.SetModel(_graphModel);

            _statsReport = RevisionGraphEngine.ComputeStatistics(logs);
            _statsSummaryBanner.Text = $"统计区间 r{_statsReport.MinRevision} ~ r{_statsReport.MaxRevision}  |  总提交 {_statsReport.TotalCommits} 次  |  活跃作者 {_statsReport.TotalAuthors} 人";
            _trendChart.SetData(
                _showMonthlyChart ? _statsReport.ByMonth : _statsReport.ByWeek,
                _showMonthlyChart ? "按月提交频次趋势 (YYYY-MM)" : "按周提交频次趋势 (ISO Week)");

            _authorRows.Clear();
            foreach (var a in _statsReport.ByAuthor)
                _authorRows.Add(a);
        }
        catch (Exception ex)
        {
            _selectionStatusText.Text = $"加载仓库图谱数据失败: {ex.Message}";
        }
    }

    private sealed class GraphCanvasControl : Control
    {
        private const double LaneWidth = 225;
        private const double RowHeight = 52;
        private const double HeaderHeight = 48;
        private const double PadX = 36;

        private static readonly IBrush[] LaneBrushes =
        [
            SolidColorBrush.Parse("#2563EB"),
            SolidColorBrush.Parse("#16A34A"),
            SolidColorBrush.Parse("#9333EA"),
            SolidColorBrush.Parse("#EA580C"),
            SolidColorBrush.Parse("#0891B2"),
            SolidColorBrush.Parse("#DB2777"),
            SolidColorBrush.Parse("#CA8A04")
        ];

        private RevisionGraphModel _model = new([], [], []);
        private readonly List<long> _selectedRevs = [];
        public IReadOnlyList<long> SelectedRevisions => _selectedRevs;
        public event Action? SelectionChanged;

        public void SetModel(RevisionGraphModel model)
        {
            _model = model;
            _selectedRevs.Clear();
            Width = Math.Max(760, PadX * 2 + Math.Max(1, model.Lanes.Count) * LaneWidth + 240);
            Height = Math.Max(320, HeaderHeight + model.Nodes.Count * RowHeight + 40);
            InvalidateVisual();
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var pt = e.GetPosition(this);
            foreach (var node in _model.Nodes)
            {
                double nx = LaneX(node.LaneIndex);
                double ny = RowY(node.RowIndex);
                if (Math.Abs(pt.X - nx) <= 95 && Math.Abs(pt.Y - ny) <= 18)
                {
                    if (_selectedRevs.Contains(node.Revision))
                        _selectedRevs.Remove(node.Revision);
                    else
                    {
                        if (_selectedRevs.Count >= 2)
                            _selectedRevs.RemoveAt(0);
                        _selectedRevs.Add(node.Revision);
                    }
                    SelectionChanged?.Invoke();
                    InvalidateVisual();
                    break;
                }
            }
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var bg = UiKit.ThemeBrush("CardBgBrush", "#FFFFFF");
            context.FillRectangle(bg, new Rect(0, 0, Bounds.Width, Bounds.Height));

            var primaryFg = UiKit.ThemeBrush("PrimaryTextBrush", "#0F172A");
            var mutedFg = UiKit.ThemeBrush("MutedTextBrush", "#64748B");
            var guidePen = new Pen(SolidColorBrush.Parse("#3394A3B8"), 1.2, DashStyle.Dash);

            // Swimlanes
            for (int i = 0; i < _model.Lanes.Count; i++)
            {
                double x = LaneX(i);
                var brush = LaneBrushes[i % LaneBrushes.Length];
                context.DrawLine(guidePen, new Point(x, HeaderHeight - 6), new Point(x, Bounds.Height - 16));

                var pillRect = new Rect(x - 68, 10, 136, 26);
                context.DrawRectangle(brush, null, new RoundedRect(pillRect, 13));

                var ft = new FormattedText(
                    _model.Lanes[i],
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    Typeface.Default,
                    12,
                    Brushes.White);
                context.DrawText(ft, new Point(x - ft.Width / 2, 14));
            }

            // Edges
            foreach (var edge in _model.Edges)
            {
                double x1 = LaneX(edge.FromLane), y1 = RowY(edge.FromRow);
                double x2 = LaneX(edge.ToLane), y2 = RowY(edge.ToRow);
                var brush = edge.IsCrossBranchCopy ? LaneBrushes[2] : LaneBrushes[edge.ToLane % LaneBrushes.Length];
                var pen = edge.IsCrossBranchCopy
                    ? new Pen(brush, 2.2, DashStyle.Dash)
                    : new Pen(brush, 2.4);

                var geom = new StreamGeometry();
                using (var gctx = geom.Open())
                {
                    gctx.BeginFigure(new Point(x1, y1), false);
                    double midY = (y1 + y2) * 0.5;
                    gctx.CubicBezierTo(new Point(x1, midY), new Point(x2, midY), new Point(x2, y2));
                }
                context.DrawGeometry(null, pen, geom);
            }

            // Nodes
            var whitePen = new Pen(Brushes.White, 2);
            var selPen = new Pen(SolidColorBrush.Parse("#F59E0B"), 3.2);
            foreach (var n in _model.Nodes)
            {
                double x = LaneX(n.LaneIndex);
                double y = RowY(n.RowIndex);
                var brush = LaneBrushes[n.LaneIndex % LaneBrushes.Length];
                bool isSel = _selectedRevs.Contains(n.Revision);

                if (isSel)
                    context.DrawEllipse(null, selPen, new Point(x, y), 13, 13);

                double radius = n.IsBranchOrTagCreation ? 8.5 : 7.0;
                context.DrawEllipse(brush, whitePen, new Point(x, y), radius, radius);

                var titleFt = new FormattedText(
                    $"r{n.Revision} · {n.Author}",
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold),
                    12,
                    primaryFg);
                context.DrawText(titleFt, new Point(x + 14, y - 14));

                var msgFt = new FormattedText(
                    n.SummaryMessage,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    Typeface.Default,
                    11,
                    mutedFg);
                context.DrawText(msgFt, new Point(x + 14, y + 1));
            }
        }

        private static double LaneX(int lane) => PadX + lane * LaneWidth + 72;
        private static double RowY(int row) => HeaderHeight + row * RowHeight + 26;
    }

    private sealed class StatsTrendChartControl : Control
    {
        private IReadOnlyList<TimeBucketStat> _buckets = [];
        private string _title = string.Empty;

        public void SetData(IReadOnlyList<TimeBucketStat> buckets, string title)
        {
            _buckets = buckets.TakeLast(24).ToList();
            _title = title;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var primaryFg = UiKit.ThemeBrush("PrimaryTextBrush", "#0F172A");
            var mutedFg = UiKit.ThemeBrush("MutedTextBrush", "#64748B");
            var barBrush = UiKit.ThemeBrush("AccentRevBrush", "#2563EB");

            var titleFt = new FormattedText(_title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), 12.5, primaryFg);
            context.DrawText(titleFt, new Point(6, 4));

            if (_buckets.Count == 0) return;

            int maxVal = Math.Max(1, _buckets.Max(b => b.CommitCount));
            double chartTop = 34;
            double chartBottom = Math.Max(chartTop + 40, Bounds.Height - 28);
            double chartHeight = chartBottom - chartTop;
            double availW = Math.Max(200, Bounds.Width - 24);
            double slotW = availW / _buckets.Count;
            double barW = Math.Clamp(slotW * 0.58, 8, 38);

            var linePts = new List<Point>(_buckets.Count);
            for (int i = 0; i < _buckets.Count; i++)
            {
                var b = _buckets[i];
                double h = (b.CommitCount / (double)maxVal) * (chartHeight - 16);
                double cx = 12 + i * slotW + slotW * 0.5;
                double yTop = chartBottom - Math.Max(3, h);

                context.DrawRectangle(barBrush, null, new RoundedRect(new Rect(cx - barW / 2, yTop, barW, chartBottom - yTop), 4));
                linePts.Add(new Point(cx, yTop));

                var valFt = new FormattedText(b.CommitCount.ToString(), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 10.5, primaryFg);
                context.DrawText(valFt, new Point(cx - valFt.Width / 2, yTop - 15));

                if (_buckets.Count <= 14 || i % 2 == 0)
                {
                    var lblFt = new FormattedText(b.BucketLabel, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 10, mutedFg);
                    context.DrawText(lblFt, new Point(cx - lblFt.Width / 2, chartBottom + 4));
                }
            }

            if (linePts.Count >= 2)
            {
                var trendPen = new Pen(SolidColorBrush.Parse("#10B981"), 2);
                for (int i = 1; i < linePts.Count; i++)
                    context.DrawLine(trendPen, linePts[i - 1], linePts[i]);
            }
        }
    }
}
