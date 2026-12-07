using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using CrossSvn.Core.Diff;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Progressive Two-Layer Binary, Byte-Level Hex/ASCII &amp; Printable Strings Diff Viewer:
/// - Layer 1 (Instant): File size, byte delta, modification timestamp, streaming CRC32 / MD5 / SHA-256,
///   diff byte/hunk statistics, one-click switch to Text Diff, overwrite local with BASE, and external tool launch.
/// - Layer 2 (Auto-expanded for &lt;= 10 MB, on-demand for multi-GB):
///   1) Byte-level highlighted 16-byte Hex + ASCII dual-column diff with Diff-Only filter, F7/Shift+F7 jump,
///      and Little/Big-Endian Data Inspector (`Int8..Int64`, `Float32`, `Double64`, `UTF-8`).
///   2) Printable UTF-8/ASCII Strings Diff tab for quick inspection of serialized assets / Protobuf / `.bytes`.
/// </summary>
public sealed class BinaryHexDiffWindow : Window
{
    private const int BytesPerRow = 16;
    private const int PageRowCount = 64; // 1 KB slice per viewport page for instant rendering
    private const long AutoExpandMaxBytes = 10L * 1024 * 1024; // 10 MB
    private const long FullDiffScanMaxBytes = 4L * 1024 * 1024; // 4 MB for full Diff-Only & Strings Diff scan

    public sealed record HexCompareRow(
        long Offset,
        string OffsetHex,
        byte[] LeftBytes,
        int LeftCount,
        byte[] RightBytes,
        int RightCount,
        bool HasDiff,
        bool IsGapSeparator = false,
        string? GapLabel = null)
    {
        public string LeftHex => FormatHexRow(LeftBytes, 0, LeftCount);
        public string LeftAscii => FormatAsciiRow(LeftBytes, 0, LeftCount);
        public string RightHex => FormatHexRow(RightBytes, 0, RightCount);
        public string RightAscii => FormatAsciiRow(RightBytes, 0, RightCount);

        public string DisplayLine => IsGapSeparator
            ? (GapLabel ?? "···")
            : $"{(HasDiff ? "≠" : " ")} {OffsetHex}   {LeftHex,-48} |{LeftAscii,-16}|   ‖   {RightHex,-48} |{RightAscii,-16}|";

        public int FirstDiffByteInRow()
        {
            int max = Math.Max(LeftCount, RightCount);
            for (int i = 0; i < max; i++)
            {
                if (i >= LeftCount || i >= RightCount || LeftBytes[i] != RightBytes[i])
                    return i;
            }
            return 0;
        }
    }

    private sealed record StringDiffRow(string Marker, string Text, bool IsAdded, bool IsRemoved);

    private sealed record BinaryDiffStats(
        long DiffByteCount,
        int DiffHunkCount,
        long? FirstDiffOffset,
        bool Truncated);

    private readonly string _pathOrUrl;
    private readonly string? _leftRev;
    private readonly string? _rightRev;
    private readonly string? _explicitLeftFilePath;
    private readonly bool _isLocalEditable;
    private readonly CancellationTokenSource _cts = new();

    private string? _leftFilePath;
    private string? _rightFilePath;
    private string? _tempLeftToCleanup;
    private string? _tempRightToCleanup;
    private long _leftLength;
    private long _rightLength;
    private long _maxLength;
    private long _currentPageBaseOffset;
    private long _selectedByteOffset;
    private bool _stringsLoaded;
    private List<StringDiffRow> _allStringRows = [];

    // Layer 1 Summary Controls
    private readonly TextBlock _leftTitleTb;
    private readonly TextBlock _rightTitleTb;
    private readonly TextBlock _leftSizeTb;
    private readonly TextBlock _rightSizeTb;
    private readonly TextBlock _deltaSizeTb;
    private readonly TextBlock _diffSummaryTb;
    private readonly TextBlock _leftMtimeTb;
    private readonly TextBlock _rightMtimeTb;
    private readonly TextBlock _hashStatusBadge;
    private readonly TextBlock _leftCrcTb;
    private readonly TextBlock _rightCrcTb;
    private readonly TextBlock _leftMd5Tb;
    private readonly TextBlock _rightMd5Tb;
    private readonly TextBlock _leftShaTb;
    private readonly TextBlock _rightShaTb;
    private readonly Button _adoptLeftBtn;
    private readonly Button _toggleHexBtn;

    // Layer 2 Multi-Tab Hex Diff & Strings Diff Controls
    private readonly Border _hexSectionHost;
    private readonly TabControl _diffTabs;
    private readonly ListBox _hexListBox;
    private readonly CheckBox _onlyDiffRowsCheck;
    private readonly TextBox _offsetJumpBox;
    private readonly TextBlock _pageRangeInfoTb;
    private readonly ComboBox _endianCombo;
    private readonly TextBlock _inspectorLeftTb;
    private readonly TextBlock _inspectorRightTb;

    // Strings Diff Tab Controls
    private readonly TextBlock _stringsSummaryTb;
    private readonly CheckBox _onlyChangedStringsCheck;
    private readonly ListBox _stringsListBox;

    public bool IsHexExpanded => _hexSectionHost.IsVisible;
    public long MaxFileLength => _maxLength;

    public static BinaryHexDiffWindow CreateForTwoLocalFiles(string leftFilePath, string rightFilePath)
    {
        return new BinaryHexDiffWindow(rightFilePath, leftRev: null, rightRev: null, explicitLeftFilePath: leftFilePath);
    }

    public BinaryHexDiffWindow(string pathOrUrl, string? leftRev = null, string? rightRev = null, string? explicitLeftFilePath = null)
    {
        _pathOrUrl = pathOrUrl;
        _leftRev = leftRev;
        _rightRev = rightRev;
        _explicitLeftFilePath = explicitLeftFilePath;
        _isLocalEditable = string.IsNullOrEmpty(leftRev) && string.IsNullOrEmpty(rightRev) && File.Exists(pathOrUrl);

        Title = !string.IsNullOrEmpty(explicitLeftFilePath)
            ? $"CrossSVN - 二进制摘要与十六进制对比器 - {Path.GetFileName(explicitLeftFilePath)} ↔ {Path.GetFileName(pathOrUrl)}"
            : $"CrossSVN - 二进制摘要与十六进制对比器 (Binary & Hex Diff) - {Path.GetFileName(pathOrUrl)}";
        Width = 1220;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _leftTitleTb = MakeText("左侧版本 (BASE)", 12.5, FontWeight.SemiBold);
        _rightTitleTb = MakeText("右侧版本 (WORKING)", 12.5, FontWeight.SemiBold);
        _leftSizeTb = MakeText("-", 12);
        _rightSizeTb = MakeText("-", 12);
        _deltaSizeTb = MakeText("-", 12, FontWeight.SemiBold);
        _diffSummaryTb = MakeText("正在扫描字节差异…", 12, muted: true);
        _leftMtimeTb = MakeText("-", 11.5, muted: true);
        _rightMtimeTb = MakeText("-", 11.5, muted: true);
        _hashStatusBadge = MakeText("正在后台流式计算摘要…", 12.5, FontWeight.SemiBold);

        _leftCrcTb = MakeMonoText("计算中…", 11.5);
        _rightCrcTb = MakeMonoText("计算中…", 11.5);
        _leftMd5Tb = MakeMonoText("计算中…", 11.5);
        _rightMd5Tb = MakeMonoText("计算中…", 11.5);
        _leftShaTb = MakeMonoText("计算中…", 11.5);
        _rightShaTb = MakeMonoText("计算中…", 11.5);

        _adoptLeftBtn = UiKit.MakeButton("采用左侧版本覆盖本地", async (_, _) => await OverwriteLocalWithLeftAsync());
        _adoptLeftBtn.IsVisible = _isLocalEditable;

        _toggleHexBtn = UiKit.MakePrimaryButton("展开十六进制对比视图 (Hex Diff)", (_, _) => ToggleHexView());

        _offsetJumpBox = new TextBox
        {
            Watermark = "跳转偏移 (如 0x0010 或 256)",
            Width = 175,
            FontFamily = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace")
        };
        _pageRangeInfoTb = MakeText("0x00000000", 11.5, muted: true);

        _onlyDiffRowsCheck = new CheckBox
        {
            Content = "仅显示差异行",
            IsChecked = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        _onlyDiffRowsCheck.IsCheckedChanged += (_, _) =>
        {
            if (_hexSectionHost is { IsVisible: true })
                RefreshHexRows();
        };

        _endianCombo = new ComboBox
        {
            ItemsSource = new[] { "Little-Endian (小端序)", "Big-Endian (大端序)" },
            SelectedIndex = 0,
            MinWidth = 155
        };
        _endianCombo.SelectionChanged += (_, _) => RefreshDataInspector(_selectedByteOffset);

        _inspectorLeftTb = MakeMonoText("点击上方任意十六进制行以解析该偏移处的数值类型", 11.5);
        _inspectorRightTb = MakeMonoText("-", 11.5);

        _hexListBox = new ListBox
        {
            ItemTemplate = new FuncDataTemplate<HexCompareRow>((row, _) => BuildHexRowControl(row))
        };
        _hexListBox.SelectionChanged += (_, _) =>
        {
            if (_hexListBox.SelectedItem is HexCompareRow row && !row.IsGapSeparator)
            {
                _selectedByteOffset = row.Offset + (row.HasDiff ? row.FirstDiffByteInRow() : 0);
                RefreshDataInspector(_selectedByteOffset);
            }
        };

        _stringsSummaryTb = MakeText("正在提取可读字符串…", 12, muted: true);
        _onlyChangedStringsCheck = new CheckBox
        {
            Content = "仅显示变更字符串",
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        _onlyChangedStringsCheck.IsCheckedChanged += (_, _) => ApplyStringsFilter();

        _stringsListBox = new ListBox
        {
            ItemTemplate = new FuncDataTemplate<StringDiffRow>((row, _) => BuildStringDiffRowControl(row))
        };

        _diffTabs = new TabControl();
        _diffTabs.SelectionChanged += (_, _) =>
        {
            if (_diffTabs.SelectedIndex == 1 && !_stringsLoaded)
                _ = LoadStringsDiffAsync();
        };

        _hexSectionHost = BuildHexLayerSection();
        _hexSectionHost.IsVisible = false;

        Content = BuildMainLayout();

        Opened += async (_, _) => await LoadMetadataAndStartStreamingHashesAsync();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        bool ctrlOrCmd = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (ctrlOrCmd && e.Key == Key.G && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) && _hexSectionHost.IsVisible)
        {
            e.Handled = true;
            _ = ShowGoToHexLineDialogAsync();
            return;
        }

        if (e.Key == Key.F7 && _hexSectionHost.IsVisible)
        {
            _ = ScanAndJumpToDiffOffsetAsync(forward: !e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            e.Handled = true;
        }
    }

    private async Task ShowGoToHexLineDialogAsync()
    {
        long maxSize = _maxLength > 0 ? _maxLength : Math.Max(_leftLength, _rightLength);
        int totalRows = (int)Math.Clamp((maxSize + BytesPerRow - 1) / BytesPerRow, 1, int.MaxValue);
        int currentRow = (int)Math.Clamp(_currentPageBaseOffset / BytesPerRow + 1, 1, totalRows);

        var dlg = new GoToLineDialog(
            currentRow,
            totalRows,
            GuiLocalizer.Format("dialog.goto_line.prompt_hex", BytesPerRow, totalRows),
            GuiLocalizer.L("dialog.goto_line.title"));
        var result = await dlg.ShowDialog<int?>(this);
        if (result.HasValue)
        {
            long targetOffset = (long)(result.Value - 1) * BytesPerRow;
            LoadHexPageAt(targetOffset);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _cts.Cancel();
        _cts.Dispose();
        TryDeleteFile(_tempLeftToCleanup);
        TryDeleteFile(_tempRightToCleanup);
        base.OnClosed(e);
    }

    private Control BuildMainLayout()
    {
        var openAsTextBtn = UiKit.MakeButton("以文本方式对比", (_, _) => OpenAsTextDiff());
        var extBtn = UiKit.MakeButton("外部工具打开", async (_, _) =>
        {
            await DialogRouter.OpenOrLaunchDiffAsync(this, _pathOrUrl, _leftRev, _rightRev, forceExternal: true);
        });
        var closeBtn = UiKit.MakeButton("关闭", (_, _) => Close());

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto"),
            Margin = new Thickness(0, 0, 0, 8),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                _hashStatusBadge,
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = openAsTextBtn, [Grid.ColumnProperty] = 1 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = _adoptLeftBtn, [Grid.ColumnProperty] = 2 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = _toggleHexBtn, [Grid.ColumnProperty] = 3 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = extBtn, [Grid.ColumnProperty] = 4 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = closeBtn, [Grid.ColumnProperty] = 5 }
            }
        };
        DockPanel.SetDock(topBar, Dock.Top);

        // Layer 1 Compact Summary Comparison Card
        var summaryGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("96,*,16,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto")
        };

        AddSummaryRow(summaryGrid, 0, "对比目标:", _leftTitleTb, _rightTitleTb);
        AddSummaryRow(summaryGrid, 1, "文件大小:", _leftSizeTb, _rightSizeTb);
        AddSummaryRow(summaryGrid, 2, "修改时间:", _leftMtimeTb, _rightMtimeTb);
        AddSummaryRow(summaryGrid, 3, "差异概览:", _deltaSizeTb, _diffSummaryTb);
        AddSummaryRow(summaryGrid, 4, "CRC32:", _leftCrcTb, _rightCrcTb);
        AddSummaryRow(summaryGrid, 5, "MD5:", _leftMd5Tb, _rightMd5Tb);
        AddSummaryRow(summaryGrid, 6, "SHA-256:", _leftShaTb, _rightShaTb);

        var layer1Card = UiKit.MakeCard(summaryGrid, padding: new Thickness(10, 8), margin: new Thickness(0, 0, 0, 6));
        DockPanel.SetDock(layer1Card, Dock.Top);

        return new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                topBar,
                layer1Card,
                _hexSectionHost
            }
        };
    }

    private void OpenAsTextDiff()
    {
        Window textWin;
        if (!string.IsNullOrEmpty(_explicitLeftFilePath))
        {
            textWin = DiffMergeWindow.CreateForTwoLocalFiles(_explicitLeftFilePath, _pathOrUrl);
        }
        else
        {
            textWin = DiffMergeWindow.CreateForPathDiff(_pathOrUrl, _leftRev, _rightRev);
        }
        UiKit.ShowStandaloneAndClose(textWin, this);
    }

    private void AddSummaryRow(Grid g, int row, string label, Control leftCtrl, Control rightCtrl)
    {
        var lbl = MakeText(label, 11.5, FontWeight.SemiBold, muted: true);
        lbl.Margin = new Thickness(0, 1.5);
        leftCtrl.Margin = new Thickness(0, 1.5);
        rightCtrl.Margin = new Thickness(0, 1.5);
        Grid.SetRow(lbl, row);
        Grid.SetColumn(lbl, 0);

        Grid.SetRow(leftCtrl, row);
        Grid.SetColumn(leftCtrl, 1);

        Grid.SetRow(rightCtrl, row);
        Grid.SetColumn(rightCtrl, 3);

        g.Children.Add(lbl);
        g.Children.Add(leftCtrl);
        g.Children.Add(rightCtrl);
    }

    private Border BuildHexLayerSection()
    {
        var prevPageBtn = UiKit.MakeButton("◀ 上一页 (-1KB)", (_, _) =>
        {
            _onlyDiffRowsCheck.IsChecked = false;
            LoadHexPageAt(_currentPageBaseOffset - PageRowCount * BytesPerRow);
        });
        var nextPageBtn = UiKit.MakeButton("下一页 (+1KB) ▶", (_, _) =>
        {
            _onlyDiffRowsCheck.IsChecked = false;
            LoadHexPageAt(_currentPageBaseOffset + PageRowCount * BytesPerRow);
        });
        var goBtn = UiKit.MakeButton("跳转地址", (_, _) => JumpToEnteredAddress());
        var prevDiffBtn = UiKit.MakeButton("⬆ 上一差异 (Shift+F7)", async (_, _) => await ScanAndJumpToDiffOffsetAsync(forward: false));
        var nextDiffBtn = UiKit.MakeButton("⬇ 下一差异 (F7)", async (_, _) => await ScanAndJumpToDiffOffsetAsync(forward: true));

        var hexToolbar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 4, 0, 5),
            Children =
            {
                WithMargin(prevPageBtn),
                WithMargin(nextPageBtn),
                WithMargin(_offsetJumpBox),
                WithMargin(goBtn),
                WithMargin(prevDiffBtn),
                WithMargin(nextDiffBtn),
                WithMargin(_onlyDiffRowsCheck),
                WithMargin(_endianCombo),
                _pageRangeInfoTb
            }
        };
        DockPanel.SetDock(hexToolbar, Dock.Top);

        var colHeader = MakeMonoText(
            "  偏移地址    左侧十六进制 (16 Bytes)                         |ASCII           |  ‖  右侧十六进制 (16 Bytes)                         |ASCII           |",
            11.5);
        colHeader[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedTextBrush");
        colHeader.FontWeight = FontWeight.SemiBold;
        colHeader.Margin = new Thickness(6, 0, 0, 3);
        DockPanel.SetDock(colHeader, Dock.Top);

        var inspectorStack = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                MakeText("数据解释器 (Data Inspector — 选中行首个差异偏移实时解码):", 11.5, FontWeight.SemiBold, muted: true),
                _inspectorLeftTb,
                _inspectorRightTb
            }
        };
        var inspectorCard = UiKit.MakeCard(inspectorStack, padding: new Thickness(10, 5), margin: new Thickness(0, 6, 0, 0));
        DockPanel.SetDock(inspectorCard, Dock.Bottom);

        var hexTabContent = new DockPanel
        {
            Children =
            {
                hexToolbar,
                colHeader,
                inspectorCard,
                UiKit.MakeSectionBorder(_hexListBox)
            }
        };

        // Tab 2: Printable Strings Diff
        var stringsToolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 4, 0, 6),
            Children =
            {
                _stringsSummaryTb,
                new Border { Margin = new Thickness(10, 0, 0, 0), Child = _onlyChangedStringsCheck, [Grid.ColumnProperty] = 1 }
            }
        };
        DockPanel.SetDock(stringsToolbar, Dock.Top);

        var stringsTabContent = new DockPanel
        {
            Children =
            {
                stringsToolbar,
                UiKit.MakeSectionBorder(_stringsListBox)
            }
        };

        _diffTabs.Items.Add(new TabItem { Header = "十六进制字节对比 (Hex Diff)", Content = hexTabContent });
        _diffTabs.Items.Add(new TabItem { Header = "可读字符串差异 (Strings Diff)", Content = stringsTabContent });

        return new Border { Child = _diffTabs };
    }

    private static Control BuildHexRowControl(HexCompareRow? row)
    {
        if (row is null) return new Panel();

        if (row.IsGapSeparator)
        {
            var gapTb = MakeMonoText(row.GapLabel ?? "··· 跳过相同字节 ···", 11.5);
            gapTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedTextBrush");
            gapTb.HorizontalAlignment = HorizontalAlignment.Center;
            return gapTb;
        }

        var monoFont = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace");
        var tb = new TextBlock
        {
            FontFamily = monoFont,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.None
        };

        var primaryBrush = UiKit.ThemeBrush("PrimaryTextBrush", "#111827");
        var mutedBrush = UiKit.ThemeBrush("MutedTextBrush", "#4B5563");
        var leftDiffFg = UiKit.ThemeBrush("DangerTextBrush", "#B91C1C");
        var leftDiffBg = UiKit.ThemeBrush("DiffRemovedBgBrush", "#FEE2E2");
        var rightDiffFg = UiKit.ThemeBrush("SuccessTextBrush", "#15803D");
        var rightDiffBg = UiKit.ThemeBrush("DiffAddedBgBrush", "#DCFCE7");

        var inlines = tb.Inlines!;
        inlines.Add(new Run(row.HasDiff ? "≠ " : "  ")
        {
            Foreground = row.HasDiff ? leftDiffFg : mutedBrush,
            FontWeight = row.HasDiff ? FontWeight.Bold : FontWeight.Normal
        });
        inlines.Add(new Run(row.OffsetHex + "  ")
        {
            Foreground = row.HasDiff ? leftDiffFg : mutedBrush,
            FontWeight = row.HasDiff ? FontWeight.SemiBold : FontWeight.Normal
        });

        // Left 16 hex bytes with per-byte diff highlighting
        AppendHexSideRuns(inlines, row.LeftBytes, row.LeftCount, row.RightBytes, row.RightCount, primaryBrush, leftDiffFg, leftDiffBg);
        inlines.Add(new Run("|") { Foreground = mutedBrush });
        AppendAsciiSideRuns(inlines, row.LeftBytes, row.LeftCount, row.RightBytes, row.RightCount, primaryBrush, leftDiffFg, leftDiffBg);
        inlines.Add(new Run("|  ‖  ") { Foreground = mutedBrush });

        // Right 16 hex bytes with per-byte diff highlighting
        AppendHexSideRuns(inlines, row.RightBytes, row.RightCount, row.LeftBytes, row.LeftCount, primaryBrush, rightDiffFg, rightDiffBg);
        inlines.Add(new Run("|") { Foreground = mutedBrush });
        AppendAsciiSideRuns(inlines, row.RightBytes, row.RightCount, row.LeftBytes, row.LeftCount, primaryBrush, rightDiffFg, rightDiffBg);
        inlines.Add(new Run("|") { Foreground = mutedBrush });

        return tb;
    }

    private static void AppendHexSideRuns(
        InlineCollection inlines,
        byte[] selfBytes,
        int selfCount,
        byte[] otherBytes,
        int otherCount,
        IBrush normalFg,
        IBrush diffFg,
        IBrush diffBg)
    {
        var normalBuf = new StringBuilder(48);
        void FlushNormal()
        {
            if (normalBuf.Length == 0) return;
            inlines.Add(new Run(normalBuf.ToString()) { Foreground = normalFg });
            normalBuf.Clear();
        }

        for (int i = 0; i < BytesPerRow; i++)
        {
            if (i == 8) normalBuf.Append(' ');
            bool present = i < selfCount;
            bool otherPresent = i < otherCount;
            bool isDiff = present != otherPresent || (present && selfBytes[i] != otherBytes[i]);

            if (isDiff)
            {
                FlushNormal();
                string token = present ? selfBytes[i].ToString("X2", CultureInfo.InvariantCulture) : "  ";
                inlines.Add(new Run(token)
                {
                    Foreground = diffFg,
                    Background = diffBg,
                    FontWeight = FontWeight.Bold
                });
                normalBuf.Append(' ');
            }
            else
            {
                normalBuf.Append(present ? selfBytes[i].ToString("X2", CultureInfo.InvariantCulture) : "  ");
                normalBuf.Append(' ');
            }
        }
        FlushNormal();
    }

    private static void AppendAsciiSideRuns(
        InlineCollection inlines,
        byte[] selfBytes,
        int selfCount,
        byte[] otherBytes,
        int otherCount,
        IBrush normalFg,
        IBrush diffFg,
        IBrush diffBg)
    {
        var normalBuf = new StringBuilder(16);
        void FlushNormal()
        {
            if (normalBuf.Length == 0) return;
            inlines.Add(new Run(normalBuf.ToString()) { Foreground = normalFg });
            normalBuf.Clear();
        }

        for (int i = 0; i < BytesPerRow; i++)
        {
            bool present = i < selfCount;
            bool otherPresent = i < otherCount;
            bool isDiff = present != otherPresent || (present && selfBytes[i] != otherBytes[i]);
            char ch = present ? (selfBytes[i] is >= 32 and <= 126 ? (char)selfBytes[i] : '.') : ' ';

            if (isDiff)
            {
                FlushNormal();
                inlines.Add(new Run(ch.ToString())
                {
                    Foreground = diffFg,
                    Background = diffBg,
                    FontWeight = FontWeight.Bold
                });
            }
            else
            {
                normalBuf.Append(ch);
            }
        }
        FlushNormal();
    }

    private static Control BuildStringDiffRowControl(StringDiffRow? row)
    {
        if (row is null) return new Panel();

        var dock = new DockPanel { LastChildFill = true };
        if (row.IsRemoved)
            dock[!DockPanel.BackgroundProperty] = new DynamicResourceExtension("DiffRemovedBgBrush");
        else if (row.IsAdded)
            dock[!DockPanel.BackgroundProperty] = new DynamicResourceExtension("DiffAddedBgBrush");

        var markerBadge = row.IsRemoved
            ? UiKit.CreateStatusBadge("-", "DangerTextBrush", "StatusDangerBgBrush", "StatusDangerBorderBrush", 11)
            : row.IsAdded
                ? UiKit.CreateStatusBadge("+", "SuccessTextBrush", "StatusSuccessBgBrush", "StatusSuccessBorderBrush", 11)
                : UiKit.CreateStatusBadge(" ", "MutedTextBrush", "StatusMutedBgBrush", "StatusMutedBorderBrush", 11);
        markerBadge.Margin = new Thickness(2, 0, 8, 0);
        DockPanel.SetDock(markerBadge, Dock.Left);
        dock.Children.Add(markerBadge);

        var textTb = MakeMonoText(row.Text, 12);
        textTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(
            row.IsRemoved ? "DangerTextBrush" : (row.IsAdded ? "SuccessTextBrush" : "MutedTextBrush"));
        if (row.IsAdded || row.IsRemoved)
            textTb.FontWeight = FontWeight.Medium;
        ToolTip.SetTip(dock, row.Text);
        dock.Children.Add(textTb);

        return dock;
    }

    private static Control WithMargin(Control c)
    {
        c.Margin = new Thickness(0, 2, 6, 2);
        c.VerticalAlignment = VerticalAlignment.Center;
        return c;
    }

    private async Task LoadMetadataAndStartStreamingHashesAsync()
    {
        try
        {
            var fileName = Path.GetFileName(Uri.UnescapeDataString(_pathOrUrl));
            if (!string.IsNullOrEmpty(_explicitLeftFilePath))
            {
                _leftFilePath = File.Exists(_explicitLeftFilePath) ? _explicitLeftFilePath : null;
                _rightFilePath = File.Exists(_pathOrUrl) ? _pathOrUrl : null;
                _leftTitleTb.Text = $"{Path.GetFileName(_explicitLeftFilePath)} ({_explicitLeftFilePath})";
                _rightTitleTb.Text = $"{fileName} ({_pathOrUrl})";
            }
            else if (string.IsNullOrEmpty(_leftRev) && string.IsNullOrEmpty(_rightRev))
            {
                _rightFilePath = File.Exists(_pathOrUrl) ? _pathOrUrl : null;
                _rightTitleTb.Text = $"{fileName} (本地工作副本)";

                if (SvnClientService.TryResolveLocalWcPristineFilePath(_pathOrUrl, out var pristine, out var noBase))
                {
                    _leftFilePath = pristine;
                    _leftTitleTb.Text = noBase ? $"{fileName} (新增文件 - 无基底)" : $"{fileName} (BASE)";
                }
                else
                {
                    var tmpL = Path.Combine(Path.GetTempPath(), $"xsvn_binL_{Guid.NewGuid():N}.bin");
                    var (ok, _) = await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(_pathOrUrl, "BASE", tmpL, "BASE", _cts.Token);
                    if (ok)
                    {
                        _leftFilePath = tmpL;
                        _tempLeftToCleanup = tmpL;
                        _leftTitleTb.Text = $"{fileName} (BASE)";
                    }
                    else
                    {
                        TryDeleteFile(tmpL);
                        _leftTitleTb.Text = $"{fileName} (新增文件 - 无基底)";
                    }
                }
            }
            else
            {
                var r1 = _leftRev ?? "PREV";
                var r2 = _rightRev ?? "HEAD";
                var peg = string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) ? "BASE" : r2;

                var tmpL = Path.Combine(Path.GetTempPath(), $"xsvn_binL_{Guid.NewGuid():N}.bin");
                var tmpR = Path.Combine(Path.GetTempPath(), $"xsvn_binR_{Guid.NewGuid():N}.bin");

                var t1 = AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(_pathOrUrl, r1, tmpL, peg, _cts.Token);
                var t2 = (string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) && File.Exists(_pathOrUrl))
                    ? Task.FromResult((Exists: true, ErrorMessage: (string?)null))
                    : AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(_pathOrUrl, r2, tmpR, peg, _cts.Token);

                await Task.WhenAll(t1, t2);
                var (ok1, _) = await t1;
                var (ok2, _) = await t2;
                if (ok1) { _leftFilePath = tmpL; _tempLeftToCleanup = tmpL; } else TryDeleteFile(tmpL);
                if (string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) && File.Exists(_pathOrUrl))
                {
                    _rightFilePath = _pathOrUrl;
                    TryDeleteFile(tmpR);
                }
                else if (ok2)
                {
                    _rightFilePath = tmpR;
                    _tempRightToCleanup = tmpR;
                }
                else
                {
                    TryDeleteFile(tmpR);
                }

                _leftTitleTb.Text = $"{fileName} (r{r1})";
                _rightTitleTb.Text = $"{fileName} (r{r2})";
            }

            PopulateFileInfoSummary();

            var token = _cts.Token;
            var leftTask = Task.Run(() => ComputeStreamingHashes(_leftFilePath, token), token);
            var rightTask = Task.Run(() => ComputeStreamingHashes(_rightFilePath, token), token);
            var statsTask = Task.Run(() => ComputeDiffStats(_leftFilePath, _rightFilePath, _maxLength, token), token);
            await Task.WhenAll(leftTask, rightTask, statsTask);

            var lHash = await leftTask;
            var rHash = await rightTask;
            var stats = await statsTask;

            _leftCrcTb.Text = lHash.Crc32;
            _rightCrcTb.Text = rHash.Crc32;
            _leftMd5Tb.Text = lHash.Md5;
            _rightMd5Tb.Text = rHash.Md5;
            _leftShaTb.Text = lHash.Sha256;
            _rightShaTb.Text = rHash.Sha256;

            bool identical = _leftLength == _rightLength &&
                             string.Equals(lHash.Sha256, rHash.Sha256, StringComparison.OrdinalIgnoreCase) &&
                             lHash.Exists && rHash.Exists;

            if (identical)
            {
                _hashStatusBadge.Text = "✓ 二进制内容完全一致 (SHA-256 匹配)";
                _diffSummaryTb.Text = "0 字节差异（完全相同）";
            }
            else
            {
                string truncNote = stats.Truncated ? "（仅统计前 4 MB）" : string.Empty;
                string firstHex = stats.FirstDiffOffset.HasValue ? $"首处 0x{stats.FirstDiffOffset.Value:X8}" : "-";
                _diffSummaryTb.Text = $"差异字节: {stats.DiffByteCount:N0} B | 差异块: {stats.DiffHunkCount:N0} 处 | {firstHex}{truncNote}";
                _hashStatusBadge.Text = $"≠ 二进制内容存在差异（{stats.DiffByteCount:N0} 字节 / {stats.DiffHunkCount:N0} 处，{firstHex}）";
            }
            _hashStatusBadge[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(identical ? "SuccessTextBrush" : "WarnTextBrush");

            // Auto-expand Hex/Strings view for files <= 10 MB and jump directly to first difference
            if (_maxLength > 0 && _maxLength <= AutoExpandMaxBytes)
            {
                _hexSectionHost.IsVisible = true;
                _toggleHexBtn.Content = "收起十六进制对比视图";
                long initialOffset = stats.FirstDiffOffset.HasValue
                    ? (stats.FirstDiffOffset.Value / BytesPerRow) * BytesPerRow
                    : 0;
                LoadHexPageAt(initialOffset);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _hashStatusBadge.Text = $"读取二进制文件失败: {ex.Message}";
        }
    }

    private void PopulateFileInfoSummary()
    {
        var lInfo = !string.IsNullOrEmpty(_leftFilePath) && File.Exists(_leftFilePath) ? new FileInfo(_leftFilePath) : null;
        var rInfo = !string.IsNullOrEmpty(_rightFilePath) && File.Exists(_rightFilePath) ? new FileInfo(_rightFilePath) : null;

        _leftLength = lInfo?.Length ?? 0;
        _rightLength = rInfo?.Length ?? 0;
        _maxLength = Math.Max(_leftLength, _rightLength);

        _leftSizeTb.Text = lInfo is not null ? $"{FormatBytes(_leftLength)} ({_leftLength:N0} B)" : "(不存在)";
        _rightSizeTb.Text = rInfo is not null ? $"{FormatBytes(_rightLength)} ({_rightLength:N0} B)" : "(不存在)";

        long delta = _rightLength - _leftLength;
        _deltaSizeTb.Text = delta == 0 ? "0 B (大小未变)" : (delta > 0 ? $"+{FormatBytes(delta)} (+{delta:N0} B)" : $"-{FormatBytes(-delta)} ({delta:N0} B)");

        _leftMtimeTb.Text = lInfo is not null ? lInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "-";
        _rightMtimeTb.Text = rInfo is not null ? rInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "-";
    }

    private void ToggleHexView()
    {
        bool show = !_hexSectionHost.IsVisible;
        _hexSectionHost.IsVisible = show;
        _toggleHexBtn.Content = show ? "收起十六进制对比视图" : "展开十六进制对比视图 (Hex Diff)";
        if (show)
            RefreshHexRows();
    }

    private void RefreshHexRows()
    {
        if (_onlyDiffRowsCheck.IsChecked == true && _maxLength <= FullDiffScanMaxBytes)
            LoadDiffOnlyRows();
        else
            LoadHexPageAt(_currentPageBaseOffset);
    }

    private void JumpToEnteredAddress()
    {
        var raw = (_offsetJumpBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw)) return;

        long target;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out target))
                return;
        }
        else if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out target) &&
                 !long.TryParse(raw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out target))
        {
            return;
        }

        _onlyDiffRowsCheck.IsChecked = false;
        long aligned = (Math.Max(0, target) / BytesPerRow) * BytesPerRow;
        LoadHexPageAt(aligned);
    }

    private void LoadDiffOnlyRows()
    {
        int totalLen = (int)Math.Min(_maxLength, FullDiffScanMaxBytes);
        var leftBuf = ReadFileSlice(_leftFilePath, 0, totalLen, out int leftRead);
        var rightBuf = ReadFileSlice(_rightFilePath, 0, totalLen, out int rightRead);
        int maxRead = Math.Max(leftRead, rightRead);
        int totalRowCount = (maxRead + BytesPerRow - 1) / BytesPerRow;

        var diffFlags = new bool[totalRowCount];
        for (int r = 0; r < totalRowCount; r++)
        {
            int pos = r * BytesPerRow;
            int lCount = Math.Clamp(leftRead - pos, 0, BytesPerRow);
            int rCount = Math.Clamp(rightRead - pos, 0, BytesPerRow);
            diffFlags[r] = RowHasDiff(leftBuf, pos, lCount, rightBuf, pos, rCount);
        }

        var rows = new List<HexCompareRow>();
        int lastShownRow = -1;
        int diffRowCount = 0;
        const int maxRenderedRows = 1500;

        for (int r = 0; r < totalRowCount && rows.Count < maxRenderedRows; r++)
        {
            bool show = diffFlags[r] ||
                        (r > 0 && diffFlags[r - 1]) ||
                        (r + 1 < totalRowCount && diffFlags[r + 1]);
            if (!show) continue;

            if (lastShownRow >= 0 && r > lastShownRow + 1)
            {
                int skipped = r - lastShownRow - 1;
                rows.Add(new HexCompareRow(
                    r * BytesPerRow,
                    string.Empty,
                    Array.Empty<byte>(), 0,
                    Array.Empty<byte>(), 0,
                    HasDiff: false,
                    IsGapSeparator: true,
                    GapLabel: $"··· 跳过 {skipped} 行相同字节 ({skipped * BytesPerRow:N0} B) ···"));
            }

            int pos = r * BytesPerRow;
            int lCount = Math.Clamp(leftRead - pos, 0, BytesPerRow);
            int rCount = Math.Clamp(rightRead - pos, 0, BytesPerRow);
            if (diffFlags[r]) diffRowCount++;

            rows.Add(BuildHexCompareRow(pos, leftBuf, pos, lCount, rightBuf, pos, rCount, diffFlags[r]));
            lastShownRow = r;
        }

        if (rows.Count == 0)
        {
            rows.Add(new HexCompareRow(0, string.Empty, Array.Empty<byte>(), 0, Array.Empty<byte>(), 0, false, true, "✓ 未发现字节差异"));
        }

        _hexListBox.ItemsSource = rows;
        var firstSelectable = rows.FindIndex(x => !x.IsGapSeparator && x.HasDiff);
        if (firstSelectable < 0) firstSelectable = rows.FindIndex(x => !x.IsGapSeparator);
        if (firstSelectable >= 0)
        {
            _hexListBox.SelectedIndex = firstSelectable;
            _selectedByteOffset = rows[firstSelectable].Offset + rows[firstSelectable].FirstDiffByteInRow();
            RefreshDataInspector(_selectedByteOffset);
        }

        _pageRangeInfoTb.Text = $"仅差异视图: 共 {diffRowCount:N0} 处差异行 (显示 {rows.Count} 行 / 总长 0x{_maxLength:X8})";
    }

    public void LoadHexPageAt(long offset)
    {
        long maxPageStart = Math.Max(0, ((_maxLength - 1) / BytesPerRow) * BytesPerRow);
        _currentPageBaseOffset = Math.Clamp((offset / BytesPerRow) * BytesPerRow, 0, maxPageStart);

        int sliceLen = PageRowCount * BytesPerRow;
        var leftBuf = ReadFileSlice(_leftFilePath, _currentPageBaseOffset, sliceLen, out int leftRead);
        var rightBuf = ReadFileSlice(_rightFilePath, _currentPageBaseOffset, sliceLen, out int rightRead);

        int totalRows = Math.Max(1, (Math.Max(leftRead, rightRead) + BytesPerRow - 1) / BytesPerRow);
        var rows = new List<HexCompareRow>(totalRows);
        bool filterPageOnlyDiff = _onlyDiffRowsCheck.IsChecked == true;

        for (int r = 0; r < totalRows; r++)
        {
            int rowPos = r * BytesPerRow;
            int lCount = Math.Clamp(leftRead - rowPos, 0, BytesPerRow);
            int rCount = Math.Clamp(rightRead - rowPos, 0, BytesPerRow);
            if (r > 0 && lCount == 0 && rCount == 0) break;

            bool diff = RowHasDiff(leftBuf, rowPos, lCount, rightBuf, rowPos, rCount);
            if (filterPageOnlyDiff && !diff) continue;

            long rowAddr = _currentPageBaseOffset + rowPos;
            rows.Add(BuildHexCompareRow(rowAddr, leftBuf, rowPos, lCount, rightBuf, rowPos, rCount, diff));
        }

        if (rows.Count == 0 && filterPageOnlyDiff)
        {
            rows.Add(new HexCompareRow(_currentPageBaseOffset, string.Empty, Array.Empty<byte>(), 0, Array.Empty<byte>(), 0, false, true, "当前 1KB 切片无字节差异（可按 F7 跳至下一处差异）"));
        }

        _hexListBox.ItemsSource = rows;
        if (rows.Count > 0 && !rows[0].IsGapSeparator)
        {
            _hexListBox.SelectedIndex = 0;
            _selectedByteOffset = rows[0].Offset + (rows[0].HasDiff ? rows[0].FirstDiffByteInRow() : 0);
            RefreshDataInspector(_selectedByteOffset);
        }

        long endAddr = _currentPageBaseOffset + Math.Max(leftRead, rightRead);
        _pageRangeInfoTb.Text = $"当前切片: 0x{_currentPageBaseOffset:X8} .. 0x{endAddr:X8} / 总长 0x{_maxLength:X8}";
    }

    private static bool RowHasDiff(byte[] leftBuf, int lPos, int lCount, byte[] rightBuf, int rPos, int rCount)
    {
        if (lCount != rCount) return true;
        for (int b = 0; b < lCount; b++)
        {
            if (leftBuf[lPos + b] != rightBuf[rPos + b])
                return true;
        }
        return false;
    }

    private static HexCompareRow BuildHexCompareRow(long rowAddr, byte[] leftBuf, int lPos, int lCount, byte[] rightBuf, int rPos, int rCount, bool diff)
    {
        var lArr = new byte[lCount];
        if (lCount > 0) Buffer.BlockCopy(leftBuf, lPos, lArr, 0, lCount);
        var rArr = new byte[rCount];
        if (rCount > 0) Buffer.BlockCopy(rightBuf, rPos, rArr, 0, rCount);

        return new HexCompareRow(
            rowAddr,
            rowAddr.ToString("X8", CultureInfo.InvariantCulture),
            lArr,
            lCount,
            rArr,
            rCount,
            diff);
    }

    private async Task LoadStringsDiffAsync()
    {
        _stringsLoaded = true;
        _stringsSummaryTb.Text = "正在提取左右文件的可读 UTF-8/ASCII 字符串并对比…";
        try
        {
            var token = _cts.Token;
            var (leftCount, rightCount, rows, changedCount) = await Task.Run(() =>
            {
                var leftStrings = ExtractPrintableStrings(_leftFilePath, token);
                var rightStrings = ExtractPrintableStrings(_rightFilePath, token);
                var leftText = string.Join("\n", leftStrings);
                var rightText = string.Join("\n", rightStrings);
                var diffLines = DiffMergeEngine.ComputeSideBySideDiff(leftText, rightText);

                var built = new List<StringDiffRow>(diffLines.Count);
                int changes = 0;
                foreach (var dl in diffLines)
                {
                    if (dl.Kind == DiffLineKind.Unchanged)
                    {
                        built.Add(new StringDiffRow(" ", dl.RightText, false, false));
                    }
                    else if (dl.Kind == DiffLineKind.Removed)
                    {
                        built.Add(new StringDiffRow("-", dl.LeftText, false, true));
                        changes++;
                    }
                    else if (dl.Kind == DiffLineKind.Added)
                    {
                        built.Add(new StringDiffRow("+", dl.RightText, true, false));
                        changes++;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(dl.LeftText))
                        {
                            built.Add(new StringDiffRow("-", dl.LeftText, false, true));
                            changes++;
                        }
                        if (!string.IsNullOrEmpty(dl.RightText))
                        {
                            built.Add(new StringDiffRow("+", dl.RightText, true, false));
                            changes++;
                        }
                    }
                }
                return (leftStrings.Count, rightStrings.Count, built, changes);
            }, token);

            _allStringRows = rows;
            _stringsSummaryTb.Text = $"已提取可读字符串：左 {leftCount:N0} 条 / 右 {rightCount:N0} 条，共 {changedCount:N0} 处字符串变更";
            ApplyStringsFilter();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _stringsSummaryTb.Text = $"提取可读字符串失败: {ex.Message}";
        }
    }

    private void ApplyStringsFilter()
    {
        bool onlyChanged = _onlyChangedStringsCheck.IsChecked == true;
        var filtered = onlyChanged
            ? _allStringRows.Where(r => r.IsAdded || r.IsRemoved).ToList()
            : _allStringRows;
        _stringsListBox.ItemsSource = filtered;
    }

    private static List<string> ExtractPrintableStrings(string? filePath, CancellationToken ct)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return result;

        const int maxBytes = 4 * 1024 * 1024;
        const int maxStrings = 3000;
        var bytes = ReadFileSlice(filePath, 0, maxBytes, out int len);

        var sb = new StringBuilder();
        int i = 0;
        while (i < len && result.Count < maxStrings)
        {
            ct.ThrowIfCancellationRequested();
            byte b = bytes[i];
            if (b is >= 0x20 and <= 0x7E)
            {
                sb.Append((char)b);
                i++;
            }
            else if (b >= 0xC2 && b <= 0xF4 && TryDecodeUtf8Char(bytes, i, len, out char ch, out int charBytes))
            {
                sb.Append(ch);
                i += charBytes;
            }
            else
            {
                if (sb.Length >= 4)
                    result.Add(sb.ToString());
                sb.Clear();
                i++;
            }
        }
        if (sb.Length >= 4 && result.Count < maxStrings)
            result.Add(sb.ToString());

        return result;
    }

    private static bool TryDecodeUtf8Char(byte[] buf, int offset, int len, out char ch, out int byteLen)
    {
        ch = '\0';
        byteLen = 1;
        byte b0 = buf[offset];
        int needed = b0 < 0xE0 ? 2 : (b0 < 0xF0 ? 3 : 4);
        if (offset + needed > len) return false;
        for (int k = 1; k < needed; k++)
        {
            if ((buf[offset + k] & 0xC0) != 0x80) return false;
        }
        if (needed == 4) return false; // skip non-BMP surrogate pairs in simple extractor
        try
        {
            var s = Encoding.UTF8.GetString(buf, offset, needed);
            if (s.Length == 1 && !char.IsControl(s[0]) && s[0] != '\uFFFD')
            {
                ch = s[0];
                byteLen = needed;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static BinaryDiffStats ComputeDiffStats(string? leftPath, string? rightPath, long maxLen, CancellationToken ct)
    {
        long scanLimit = Math.Min(maxLen, FullDiffScanMaxBytes);
        bool truncated = maxLen > FullDiffScanMaxBytes;
        const int chunkSize = 65536;

        using var fsL = !string.IsNullOrEmpty(leftPath) && File.Exists(leftPath)
            ? new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            : null;
        using var fsR = !string.IsNullOrEmpty(rightPath) && File.Exists(rightPath)
            ? new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            : null;

        var bufL = new byte[chunkSize];
        var bufR = new byte[chunkSize];
        long pos = 0;
        long diffBytes = 0;
        int diffHunks = 0;
        long? firstDiff = null;
        bool inHunk = false;

        while (pos < scanLimit)
        {
            ct.ThrowIfCancellationRequested();
            int want = (int)Math.Min(chunkSize, scanLimit - pos);
            int nL = SeekAndRead(fsL, pos, bufL, want);
            int nR = SeekAndRead(fsR, pos, bufR, want);
            int maxN = Math.Max(nL, nR);
            if (maxN <= 0) break;

            for (int i = 0; i < maxN; i++)
            {
                bool isDiff = i >= nL || i >= nR || bufL[i] != bufR[i];
                if (isDiff)
                {
                    diffBytes++;
                    firstDiff ??= pos + i;
                    if (!inHunk)
                    {
                        diffHunks++;
                        inHunk = true;
                    }
                }
                else
                {
                    inHunk = false;
                }
            }
            pos += maxN;
        }

        return new BinaryDiffStats(diffBytes, diffHunks, firstDiff, truncated);
    }

    private async Task ScanAndJumpToDiffOffsetAsync(bool forward)
    {
        if (_maxLength == 0) return;

        long startOffset = forward
            ? ((_selectedByteOffset / BytesPerRow) + 1) * BytesPerRow
            : Math.Max(0, ((_selectedByteOffset / BytesPerRow) * BytesPerRow) - 1);

        var token = _cts.Token;
        long? found = await Task.Run(() => FindNextDiffOffset(_leftFilePath, _rightFilePath, _maxLength, startOffset, forward, token), token);
        if (found.HasValue)
        {
            _onlyDiffRowsCheck.IsChecked = false;
            long rowAligned = (found.Value / BytesPerRow) * BytesPerRow;
            LoadHexPageAt(rowAligned);
        }
    }

    private static long? FindNextDiffOffset(string? leftPath, string? rightPath, long maxLen, long startOffset, bool forward, CancellationToken ct)
    {
        const int chunkSize = 65536;
        using var fsL = !string.IsNullOrEmpty(leftPath) && File.Exists(leftPath)
            ? new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            : null;
        using var fsR = !string.IsNullOrEmpty(rightPath) && File.Exists(rightPath)
            ? new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            : null;

        var bufL = new byte[chunkSize];
        var bufR = new byte[chunkSize];

        if (forward)
        {
            long pos = Math.Clamp(startOffset, 0, maxLen);
            while (pos < maxLen)
            {
                ct.ThrowIfCancellationRequested();
                int nL = SeekAndRead(fsL, pos, bufL);
                int nR = SeekAndRead(fsR, pos, bufR);
                int maxN = Math.Max(nL, nR);
                if (maxN <= 0) break;

                for (int i = 0; i < maxN; i++)
                {
                    if (i >= nL || i >= nR || bufL[i] != bufR[i])
                        return pos + i;
                }
                pos += maxN;
            }
        }
        else
        {
            long pos = Math.Clamp(startOffset, 0, Math.Max(0, maxLen - 1));
            while (pos >= 0)
            {
                ct.ThrowIfCancellationRequested();
                long blockStart = Math.Max(0, pos - chunkSize + 1);
                int want = (int)(pos - blockStart + 1);
                int nL = SeekAndRead(fsL, blockStart, bufL, want);
                int nR = SeekAndRead(fsR, blockStart, bufR, want);

                for (int i = want - 1; i >= 0; i--)
                {
                    if (i >= nL || i >= nR || bufL[i] != bufR[i])
                        return blockStart + i;
                }
                if (blockStart == 0) break;
                pos = blockStart - 1;
            }
        }

        return null;
    }

    private void RefreshDataInspector(long offset)
    {
        bool bigEndian = _endianCombo.SelectedIndex == 1;
        var lSlice = ReadFileSlice(_leftFilePath, offset, 8, out int lRead);
        var rSlice = ReadFileSlice(_rightFilePath, offset, 8, out int rRead);

        _inspectorLeftTb.Text = $"左 [0x{offset:X8}]: " + DecodeInspectorSummary(lSlice, lRead, bigEndian);
        _inspectorRightTb.Text = $"右 [0x{offset:X8}]: " + DecodeInspectorSummary(rSlice, rRead, bigEndian);
    }

    private static string DecodeInspectorSummary(byte[] buf, int len, bool bigEndian)
    {
        if (len <= 0) return "(文件末尾 EOF)";
        var span = buf.AsSpan(0, len);

        sbyte i8 = (sbyte)span[0];
        byte u8 = span[0];
        string i16 = len >= 2 ? (bigEndian ? BinaryPrimitives.ReadInt16BigEndian(span) : BinaryPrimitives.ReadInt16LittleEndian(span)).ToString(CultureInfo.InvariantCulture) : "-";
        string u16 = len >= 2 ? (bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(span) : BinaryPrimitives.ReadUInt16LittleEndian(span)).ToString(CultureInfo.InvariantCulture) : "-";
        string i32 = len >= 4 ? (bigEndian ? BinaryPrimitives.ReadInt32BigEndian(span) : BinaryPrimitives.ReadInt32LittleEndian(span)).ToString(CultureInfo.InvariantCulture) : "-";
        string i64 = len >= 8 ? (bigEndian ? BinaryPrimitives.ReadInt64BigEndian(span) : BinaryPrimitives.ReadInt64LittleEndian(span)).ToString(CultureInfo.InvariantCulture) : "-";
        string f32 = len >= 4 ? (bigEndian ? BinaryPrimitives.ReadSingleBigEndian(span) : BinaryPrimitives.ReadSingleLittleEndian(span)).ToString("G6", CultureInfo.InvariantCulture) : "-";
        string f64 = len >= 8 ? (bigEndian ? BinaryPrimitives.ReadDoubleBigEndian(span) : BinaryPrimitives.ReadDoubleLittleEndian(span)).ToString("G8", CultureInfo.InvariantCulture) : "-";

        string utf8Char = "-";
        try
        {
            var dec = Encoding.UTF8.GetString(span[..Math.Min(4, len)]);
            if (dec.Length > 0 && !char.IsControl(dec[0]))
                utf8Char = $"'{dec[0]}'";
        }
        catch { }

        return $"Int8={i8} UInt8={u8} | Int16={i16} UInt16={u16} | Int32={i32} | Int64={i64} | Float32={f32} | Double64={f64} | UTF8={utf8Char}";
    }

    private async Task OverwriteLocalWithLeftAsync()
    {
        if (!_isLocalEditable || string.IsNullOrEmpty(_leftFilePath) || !File.Exists(_leftFilePath))
        {
            await UiKit.ShowInfoAsync(this, "无法覆盖", "左侧不存在可用的基准文件（当前可能是本地新增文件）。");
            return;
        }

        File.Copy(_leftFilePath, _pathOrUrl, overwrite: true);
        _stringsLoaded = false;
        await LoadMetadataAndStartStreamingHashesAsync();
        if (_hexSectionHost.IsVisible)
            RefreshHexRows();
        await UiKit.ShowInfoAsync(this, "已恢复为左侧版本", "已使用左侧基准版本覆盖本地二进制工作副本！");
    }

    private static byte[] ReadFileSlice(string? path, long offset, int length, out int bytesRead)
    {
        bytesRead = 0;
        var buf = new byte[length];
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || offset < 0)
            return buf;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (offset >= fs.Length) return buf;
            fs.Seek(offset, SeekOrigin.Begin);
            while (bytesRead < length)
            {
                int n = fs.Read(buf, bytesRead, length - bytesRead);
                if (n <= 0) break;
                bytesRead += n;
            }
        }
        catch { }
        return buf;
    }

    private static int SeekAndRead(FileStream? fs, long offset, byte[] buffer, int? maxCount = null)
    {
        if (fs is null || offset >= fs.Length) return 0;
        fs.Seek(offset, SeekOrigin.Begin);
        int toRead = Math.Min(maxCount ?? buffer.Length, (int)Math.Min(buffer.Length, fs.Length - offset));
        int read = 0;
        while (read < toRead)
        {
            int n = fs.Read(buffer, read, toRead - read);
            if (n <= 0) break;
            read += n;
        }
        return read;
    }

    private static string FormatHexRow(byte[] buf, int offset, int count)
    {
        var sb = new StringBuilder(50);
        for (int i = 0; i < BytesPerRow; i++)
        {
            if (i == 8) sb.Append(' ');
            if (i < count)
                sb.Append(buf[offset + i].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
            else
                sb.Append("   ");
        }
        return sb.ToString().TrimEnd();
    }

    private static string FormatAsciiRow(byte[] buf, int offset, int count)
    {
        var chars = new char[BytesPerRow];
        for (int i = 0; i < BytesPerRow; i++)
        {
            if (i < count)
            {
                byte b = buf[offset + i];
                chars[i] = b is >= 32 and <= 126 ? (char)b : '.';
            }
            else
            {
                chars[i] = ' ';
            }
        }
        return new string(chars);
    }

    private static (bool Exists, string Crc32, string Md5, string Sha256) ComputeStreamingHashes(string? path, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return (false, "-", "-", "-");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        uint crc = 0xFFFFFFFFu;
        var buf = new byte[65536];
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            md5.AppendData(buf, 0, n);
            sha.AppendData(buf, 0, n);
            for (int i = 0; i < n; i++)
                crc = Crc32Table[(crc ^ buf[i]) & 0xFF] ^ (crc >> 8);
        }

        crc ^= 0xFFFFFFFFu;
        return (
            true,
            crc.ToString("X8", CultureInfo.InvariantCulture),
            Convert.ToHexString(md5.GetHashAndReset()),
            Convert.ToHexString(sha.GetHashAndReset()));
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static TextBlock MakeText(string text, double size = 12, FontWeight? weight = null, bool muted = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight ?? FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(muted ? "MutedTextBrush" : "PrimaryTextBrush");
        return tb;
    }

    private static TextBlock MakeMonoText(string text, double size = 12)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontFamily = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("PrimaryTextBrush");
        return tb;
    }
}
