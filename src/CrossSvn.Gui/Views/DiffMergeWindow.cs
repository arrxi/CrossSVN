using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Diff;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// TortoiseMerge-grade High-Speed 5-Zone Text Diff, Block-Copy Editor, Unified Patch Viewer &amp; 3-Way Diff3 Conflict Merge Window
/// powered by AvaloniaEdit + cached background TextMateSharp (PRD Chapter 4 &amp; Chapter 5):
/// - Zone 1: Command Toolbar (View Switcher, F7/Shift+F7 Hunk Nav, Block Copy Left/Right/Both, 4-level Whitespace Mode, Context Folding, Undo/Redo, Lossless Save)
/// - Zone 2: Full-document proportional <see cref="DiffLocatorBar"/> minimap with click/drag viewport jump
/// - Zone 3: Resizable Dual-Pane / 3-Way Pane AvaloniaEdit editors with physical-line <see cref="DiffGutterMargin"/> &amp; intra-line <see cref="CharSpan"/> highlights
/// - Zone 4: 2-row <c>Line Diff Bar</c> displaying unwrapped character-level diff of the active caret row
/// - Zone 5: Status Bar displaying Encoding (`UTF-8` / `UTF-8 BOM` / `UTF-16` / `GB18030`), EOL (`CRLF`/`LF`), `Ln/Col`, Hunk/Conflict counts, and startup latency
/// </summary>
public sealed class DiffMergeWindow : Window
{
    private enum WindowMode { SideBySideDiff, ThreeWayMerge, PatchViewer }

    private sealed record UndoSnapshot(string LeftRaw, string RightRaw, int SelectedHunkIndex);
    private sealed record MergeUndoSnapshot(List<MergeChunkChoice> Choices, string PreviewText, int SelectedConflictIdx);

    private readonly WindowMode _mode;
    private readonly string? _mergeTargetFilePath;
    private bool _isLocalEditableTarget;
    private bool _isPropertyDiff;
    private string? _singlePropertyName;
    private readonly SvnConflictItem? _conflictItem;

    // Zone 1 Controls
    private readonly TextBlock _leftHeader;
    private readonly TextBlock _rightHeader;
    private TextBlock? _mergedHeaderTitleTb;
    private Border? _rightHeaderStrip;
    private Border? _mergedHeaderStrip;
    private readonly TextBlock _leftEncodingBadge;
    private readonly TextBlock _rightEncodingBadge;
    private readonly TextBlock _mergedEncodingBadge;
    private readonly CheckBox _onlyDiffCheck;
    private readonly CheckBox _collapseContextCheck;
    private readonly ComboBox _whitespaceCombo;
    private readonly CheckBox _ignoreCaseCheck;
    private readonly CheckBox _showWsGlyphsCheck;
    private readonly CheckBox _wordWrapCheck;
    private readonly CheckBox _inlineEditToggle;
    private readonly CheckBox _backupOnSaveCheck;
    private readonly Button _unifiedModeBtn;
    private readonly Button _prevHunkBtn;
    private readonly Button _nextHunkBtn;
    private readonly Button _useLeftHunkBtn;
    private readonly Button _useRightHunkBtn;
    private readonly Button _useBothHunkBtn;
    private readonly Button _undoBtn;
    private readonly Button _redoBtn;
    private readonly Button _saveWorkingBtn;

    // Zone 0 External File Change Reload Banner
    private readonly Border _externalReloadBanner;
    private FileSystemWatcher? _fileWatcher;
    private bool _suppressWatcher;

    // Zone 2 Locator Minimap
    private readonly DiffLocatorBar _locatorBar;

    // Zone 3 Mode-specific Editors (lazily instantiated ONLY for the active mode so 2-Way Diff has strictly 2 TextEditors)
    private readonly TextEditor? _leftEditor;
    private readonly TextEditor? _rightEditor;
    private readonly DiffLineBackgroundRenderer? _leftBgRenderer;
    private readonly DiffLineBackgroundRenderer? _rightBgRenderer;
    private readonly PatchLineBackgroundRenderer? _unifiedPatchRenderer;
    private readonly DiffGutterMargin? _leftGutter;
    private readonly DiffGutterMargin? _rightGutter;
    private Border? _rightPaneContainer;
    private GridSplitter? _centerSplitter;
    private Grid? _dualEditorGrid;

    private readonly TextEditor? _mergedPreviewEditor;
    private readonly TextEditor? _patchEditor;

    // Zone 4 Line Diff Bar (2 unwrapped rows with character-level highlights — zero extra TextEditor instances)
    private readonly TextBlock _lineDiffLeftText;
    private readonly TextBlock _lineDiffRightText;

    // Zone 5 Status Bar
    private readonly TextBlock _statusEncodingEol;
    private readonly TextBlock _statusCaretPos;
    private readonly TextBlock _diffStatsFooter;
    private readonly TextBlock _statusPerfBadge;

    // Diff & Undo State
    private string _leftRaw = string.Empty;
    private string _rightRaw = string.Empty;
    private TextEncodingProfile _leftProfile = TextEncodingProfile.DefaultUtf8Lf;
    private TextEncodingProfile _rightProfile = TextEncodingProfile.DefaultUtf8Lf;
    private IReadOnlyList<SideBySideDiffRow> _allRows = [];
    private List<SideBySideDiffRow> _displayedRows = [];
    private IReadOnlyList<DiffHunk> _hunks = [];
    private int _selectedHunkIndex = -1;
    private int _activeDisplayedRowIndex = -1;
    private int _visibleRowCount;
    private int _totalRowCount;
    private bool _isUnifiedDiffView;
    private bool _hasUnsavedChanges;
    private string _savedRightBaseline = string.Empty;
    private string _savedMergedBaseline = string.Empty;
    private string _baseWindowTitle = string.Empty;
    private string _baseRightHeaderTitle = string.Empty;
    private string _baseMergedHeaderTitle = "Merged — 合并输出视图（支持单块采纳与直接微调编辑）";
    private bool _suppressProgrammaticTextChange;
    private bool _forceCloseConfirmed;
    private bool _isPromptingUnsavedClose;
    private bool _syncingScroll;
    private long _lastLoadMs;
    private bool _usedFastLocal;

    private readonly Stack<UndoSnapshot> _undoStack = new();
    private readonly Stack<UndoSnapshot> _redoStack = new();

    // 3-Way Merge State
    private readonly List<MergeChunk> _mergeChunks = [];
    private readonly List<int> _conflictChunkIndices = [];
    private readonly List<int> _chunkMergedStartLines = [];
    private int _activeConflictListPos = -1;
    private string _baseRaw = string.Empty;
    private string _theirsRaw = string.Empty;
    private string _mineRaw = string.Empty;
    private TextBlock? _mergeConflictSummaryText;
    private readonly Stack<MergeUndoSnapshot> _mergeUndoStack = new();
    private readonly Stack<MergeUndoSnapshot> _mergeRedoStack = new();

    public int VisibleDiffRowCount => _visibleRowCount;
    public int TotalDiffRowCount => _totalRowCount;
    public int HunkCount => _hunks.Count;
    public long LastLoadElapsedMs => _lastLoadMs;
    public bool HasUnsavedChanges => _hasUnsavedChanges;
    public bool IsPropertyDiffMode => _isPropertyDiff;
    public string RightPaneHeaderText => _rightHeader.Text ?? string.Empty;

    public event Action? ConflictResolved;
    public event Action? WorkingFileSaved;

    private DiffMergeWindow(WindowMode mode, string? targetFilePath = null, SvnConflictItem? conflictItem = null, bool isLocalEditable = false)
    {
        _mode = mode;
        _mergeTargetFilePath = targetFilePath;
        _conflictItem = conflictItem;
        _isLocalEditableTarget = isLocalEditable;

        _baseWindowTitle = mode switch
        {
            WindowMode.ThreeWayMerge => $"CrossSVN - 三方冲突合并器 (Three-Way Merge) - {targetFilePath}",
            WindowMode.PatchViewer => $"CrossSVN - 统一补丁着色预览器 (Patch Viewer) - {targetFilePath}",
            _ => string.IsNullOrEmpty(targetFilePath)
                ? "CrossSVN - 内置双栏差异对比器 (AvaloniaEdit + TextMate Diff)"
                : $"CrossSVN - 差异对比器 - {targetFilePath}"
        };
        Title = _baseWindowTitle;
        Width = 1240;
        Height = 780;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _leftHeader = MakeThemedTextBlock(fontSize: 12.5, weight: FontWeight.SemiBold);
        _leftHeader.TextTrimming = TextTrimming.CharacterEllipsis;
        _rightHeader = MakeThemedTextBlock(fontSize: 12.5, weight: FontWeight.SemiBold);
        _rightHeader.TextTrimming = TextTrimming.CharacterEllipsis;

        _leftEncodingBadge = MakeThemedTextBlock("UTF-8 · LF", fontSize: 11, muted: true);
        _rightEncodingBadge = MakeThemedTextBlock("UTF-8 · LF", fontSize: 11, muted: true);
        _mergedEncodingBadge = MakeThemedTextBlock("UTF-8 · LF", fontSize: 11, muted: true);

        _statusEncodingEol = MakeThemedTextBlock("UTF-8 | LF", fontSize: 11.5, muted: true);
        _statusCaretPos = MakeThemedTextBlock("Ln 1, Col 1", fontSize: 11.5, muted: true);
        _diffStatsFooter = MakeThemedTextBlock("准备就绪", fontSize: 11.5);
        _statusPerfBadge = MakeThemedTextBlock(string.Empty, fontSize: 11.5, muted: true);

        _lineDiffLeftText = MakeMonospaceLineDiffBlock();
        _lineDiffRightText = MakeMonospaceLineDiffBlock();

        _locatorBar = new DiffLocatorBar();
        _locatorBar.ScrollRatioRequested += JumpToScrollRatio;

        _externalReloadBanner = BuildExternalReloadBanner();
        _externalReloadBanner.IsVisible = false;

        _onlyDiffCheck = new CheckBox { Content = "仅显示存在差异的行", IsChecked = false };
        _onlyDiffCheck.IsCheckedChanged += (_, _) =>
        {
            if (_onlyDiffCheck.IsChecked == true && _collapseContextCheck is not null)
                _collapseContextCheck.IsChecked = false;
            RecomputeDiff(preserveScroll: false);
        };

        _collapseContextCheck = new CheckBox { Content = "折叠相同上下文", IsChecked = false };
        ToolTip.SetTip(_collapseContextCheck, "折叠长段无差异代码，仅保留差异块上下各 3 行上下文（点击折叠条可展开）");
        _collapseContextCheck.IsCheckedChanged += (_, _) =>
        {
            if (_collapseContextCheck.IsChecked == true)
                _onlyDiffCheck.IsChecked = false;
            RecomputeDiff(preserveScroll: false);
        };

        _whitespaceCombo = new ComboBox
        {
            ItemsSource = new[]
            {
                "比较全部空白",
                "忽略行尾空白",
                "忽略空白数量",
                "忽略全部空白"
            },
            SelectedIndex = 0,
            MinWidth = 118,
            VerticalAlignment = VerticalAlignment.Center
        };
        _whitespaceCombo.SelectionChanged += (_, _) => RecomputeDiff(preserveScroll: true);

        _ignoreCaseCheck = new CheckBox { Content = "忽略大小写", IsChecked = false };
        _ignoreCaseCheck.IsCheckedChanged += (_, _) => RecomputeDiff(preserveScroll: true);

        _showWsGlyphsCheck = new CheckBox { Content = "显示空白符", IsChecked = false };
        _showWsGlyphsCheck.IsCheckedChanged += (_, _) => ApplyWhitespaceGlyphOptions();

        _wordWrapCheck = new CheckBox { Content = "自动换行", IsChecked = false };
        _wordWrapCheck.IsCheckedChanged += (_, _) => ApplyWordWrapOption();

        _backupOnSaveCheck = new CheckBox { Content = "保存生成.bak", IsChecked = false, IsVisible = _isLocalEditableTarget };
        ToolTip.SetTip(_backupOnSaveCheck, "保存前自动在同目录生成原文件的 .bak 备份");

        _unifiedModeBtn = UiKit.MakeButton("单栏统一视图", (_, _) => ToggleUnifiedDiffMode());
        _prevHunkBtn = UiKit.MakeButton(GuiLocalizer.L("diff.nav.prev_hunk_btn"), (_, _) => JumpRelativeHunk(-1));
        _nextHunkBtn = UiKit.MakeButton(GuiLocalizer.L("diff.nav.next_hunk_btn"), (_, _) => JumpRelativeHunk(+1));

        _useLeftHunkBtn = UiKit.MakeButton("采用左块 ➔ 右", (_, _) => ApplySelectedHunkLeftToRight());
        ToolTip.SetTip(_useLeftHunkBtn, "将当前选中左侧差异块覆盖到右侧本地工作文件 (Alt+Right)");
        _useRightHunkBtn = UiKit.MakeButton("采用右块 ➔ 左", (_, _) => ApplySelectedHunkRightToLeft());
        ToolTip.SetTip(_useRightHunkBtn, "将当前选中右侧差异块应用到左侧比较缓冲区");
        _useBothHunkBtn = UiKit.MakeButton("双侧拼接", (_, _) => ApplySelectedHunkBothSides(leftFirst: true));
        ToolTip.SetTip(_useBothHunkBtn, "同时保留当前差异块的左侧与右侧内容（左前右后）");

        _undoBtn = UiKit.MakeButton("↶ 撤销", (_, _) => PerformUndo());
        _redoBtn = UiKit.MakeButton("↷ 重做", (_, _) => PerformRedo());

        _saveWorkingBtn = UiKit.MakePrimaryButton("💾 保存修改 (Ctrl+S)", async (_, _) => await SaveLocalWorkingChangesAsync());
        _saveWorkingBtn.IsVisible = false;

        _inlineEditToggle = new CheckBox
        {
            Content = "编辑右侧本地文件",
            IsChecked = false,
            IsVisible = _isLocalEditableTarget
        };
        _inlineEditToggle.IsCheckedChanged += (_, _) => OnInlineEditToggled();

        if (mode == WindowMode.SideBySideDiff)
        {
            _leftEditor = CodeEditorKit.CreateEditor(targetFilePath, isReadOnly: true, showLineNumbers: false, enableSearchPanel: true);
            _rightEditor = CodeEditorKit.CreateEditor(targetFilePath, isReadOnly: true, showLineNumbers: false, enableSearchPanel: true);

            _leftBgRenderer = new DiffLineBackgroundRenderer(isLeftPane: true);
            _rightBgRenderer = new DiffLineBackgroundRenderer(isLeftPane: false);
            _unifiedPatchRenderer = new PatchLineBackgroundRenderer();
            _leftEditor.TextArea.TextView.BackgroundRenderers.Add(_leftBgRenderer);
            _rightEditor.TextArea.TextView.BackgroundRenderers.Add(_rightBgRenderer);

            _leftGutter = new DiffGutterMargin(isLeftPane: true);
            _rightGutter = new DiffGutterMargin(isLeftPane: false);
            _leftEditor.TextArea.LeftMargins.Insert(0, _leftGutter);
            _rightEditor.TextArea.LeftMargins.Insert(0, _rightGutter);

            _leftGutter.RowClicked += idx => OnDiffRowActivated(idx, fromLeft: true);
            _rightGutter.RowClicked += idx => OnDiffRowActivated(idx, fromLeft: false);
            _leftGutter.HunkActionRequested += hunkIdx =>
            {
                if (_isLocalEditableTarget && _inlineEditToggle.IsChecked != true)
                {
                    SelectHunk(hunkIdx, scrollIntoView: false);
                    ApplySelectedHunkLeftToRight();
                }
            };

            HookEditorCaretAndContext(_leftEditor, isLeft: true);
            HookEditorCaretAndContext(_rightEditor, isLeft: false);
            HookSynchronizedScrolling(_leftEditor, _rightEditor);

            _rightEditor.TextChanged += (_, _) =>
            {
                if (_suppressProgrammaticTextChange) return;
                if (_inlineEditToggle.IsChecked == true)
                {
                    RefreshDirtyIndicator();
                    UpdateToolbarActionStates();
                }
            };

            Content = BuildDiffLayout();
            SetupLocalFileWatcherIfNeeded();
        }
        else if (mode == WindowMode.ThreeWayMerge)
        {
            _leftEditor = CodeEditorKit.CreateEditor(targetFilePath, isReadOnly: true, showLineNumbers: false, enableSearchPanel: true);
            _rightEditor = CodeEditorKit.CreateEditor(targetFilePath, isReadOnly: true, showLineNumbers: false, enableSearchPanel: true);
            _mergedPreviewEditor = CodeEditorKit.CreateEditor(targetFilePath, isReadOnly: false, showLineNumbers: true, enableSearchPanel: true);

            _leftBgRenderer = new DiffLineBackgroundRenderer(isLeftPane: true);
            _rightBgRenderer = new DiffLineBackgroundRenderer(isLeftPane: false);
            _leftEditor.TextArea.TextView.BackgroundRenderers.Add(_leftBgRenderer);
            _rightEditor.TextArea.TextView.BackgroundRenderers.Add(_rightBgRenderer);
            _mergedPreviewEditor.TextArea.TextView.BackgroundRenderers.Add(new PatchLineBackgroundRenderer());

            _leftGutter = new DiffGutterMargin(isLeftPane: true);
            _rightGutter = new DiffGutterMargin(isLeftPane: false);
            _leftEditor.TextArea.LeftMargins.Insert(0, _leftGutter);
            _rightEditor.TextArea.LeftMargins.Insert(0, _rightGutter);

            HookSynchronizedScrolling(_leftEditor, _rightEditor);
            _mergedPreviewEditor.TextArea.Caret.PositionChanged += (_, _) =>
            {
                var c = _mergedPreviewEditor.TextArea.Caret;
                _statusCaretPos.Text = $"Ln {c.Line}, Col {c.Column}";
            };
            _mergedPreviewEditor.TextChanged += (_, _) =>
            {
                if (_suppressProgrammaticTextChange) return;
                RefreshDirtyIndicator();
            };
            _mergedPreviewEditor.TextArea.TextView.ScrollOffsetChanged += (_, _) => UpdateLocatorViewportFromEditor(_mergedPreviewEditor);

            Content = BuildThreeWayMergeLayout();
        }
        else
        {
            _patchEditor = CodeEditorKit.CreateEditor("changes.diff", isReadOnly: true, showLineNumbers: true, enableSearchPanel: true);
            _patchEditor.TextArea.TextView.BackgroundRenderers.Add(new PatchLineBackgroundRenderer());
            Content = BuildPatchViewerLayout();
        }

        UpdateToolbarActionStates();
    }

    public static DiffMergeWindow CreateForPathDiff(string pathOrUrl, string? rev1 = null, string? rev2 = null)
    {
        bool isLocalBaseVsWork = (string.IsNullOrEmpty(rev1) || string.Equals(rev1, "BASE", StringComparison.OrdinalIgnoreCase)) &&
                                 (string.IsNullOrEmpty(rev2) || string.Equals(rev2, "WORKING", StringComparison.OrdinalIgnoreCase));
        bool editable = isLocalBaseVsWork && (File.Exists(pathOrUrl) || Directory.Exists(pathOrUrl));
        var win = new DiffMergeWindow(WindowMode.SideBySideDiff, targetFilePath: pathOrUrl, isLocalEditable: editable);

        // Fast zero-process synchronous path (< 5ms) for local WC file BASE vs WORKING: ready on the very first frame!
        bool loadedSynchronously = false;
        if (isLocalBaseVsWork && File.Exists(pathOrUrl) &&
            AppRuntime.Instance.Svn.TryLoadLocalDiffFast(pathOrUrl, out var fastPair) &&
            fastPair is not null &&
            !string.Equals(fastPair.LeftText, fastPair.RightText, StringComparison.Ordinal))
        {
            win.ApplyLoadedDiffPair(fastPair, autoJumpFirstHunk: false, isLocalBaseVsWorking: isLocalBaseVsWork);
            loadedSynchronously = true;
        }

        win.Opened += async (_, _) =>
        {
            if (loadedSynchronously)
            {
                if (win._hunks.Count > 0)
                {
                    Dispatcher.UIThread.Post(() => win.SelectHunk(0, scrollIntoView: true), DispatcherPriority.Loaded);
                }
                return;
            }

            try
            {
                win._leftHeader.Text = "正在读取对比版本…";
                var detailed = await AppRuntime.Instance.Svn.LoadDiffPairDetailedAsync(pathOrUrl, rev1, rev2);
                win.ApplyLoadedDiffPair(detailed, autoJumpFirstHunk: true, isLocalBaseVsWorking: isLocalBaseVsWork);
            }
            catch (Exception ex)
            {
                win._leftHeader.Text = $"加载对比失败: {ex.Message}";
            }
        };
        return win;
    }

    public static DiffMergeWindow CreateForPatchPreview(string patchText, string titleLabel = "Unified Diff")
    {
        var win = new DiffMergeWindow(WindowMode.PatchViewer, targetFilePath: titleLabel);
        if (win._patchEditor is not null)
            win._patchEditor.Text = patchText ?? string.Empty;
        return win;
    }

    public static DiffMergeWindow CreateForTwoLocalFiles(string leftFilePath, string rightFilePath)
    {
        var sw = Stopwatch.StartNew();
        var win = new DiffMergeWindow(WindowMode.SideBySideDiff, targetFilePath: rightFilePath, isLocalEditable: File.Exists(rightFilePath));
        try
        {
            var (leftText, leftProf) = File.Exists(leftFilePath)
                ? DiffMergeEngine.ReadFileWithMetadata(leftFilePath)
                : (string.Empty, TextEncodingProfile.DefaultUtf8Lf);
            var (rightText, rightProf) = File.Exists(rightFilePath)
                ? DiffMergeEngine.ReadFileWithMetadata(rightFilePath)
                : (string.Empty, TextEncodingProfile.DefaultUtf8Lf);
            sw.Stop();

            var pair = new SvnClientService.DetailedDiffPair(
                leftText,
                rightText,
                $"{Path.GetFileName(leftFilePath)} ({leftFilePath})",
                $"{Path.GetFileName(rightFilePath)} ({rightFilePath})",
                leftProf,
                rightProf,
                sw.ElapsedMilliseconds,
                UsedFastLocalPath: true);

            win.ApplyLoadedDiffPair(pair, autoJumpFirstHunk: false, isLocalBaseVsWorking: true);
            win.Opened += (_, _) =>
            {
                if (win._hunks.Count > 0)
                    Dispatcher.UIThread.Post(() => win.SelectHunk(0, scrollIntoView: true), DispatcherPriority.Loaded);
            };
        }
        catch (Exception ex)
        {
            win._leftHeader.Text = $"加载对比失败: {ex.Message}";
        }
        return win;
    }

    public static DiffMergeWindow CreateForDirectoryUnifiedDiff(string dirPath, string? rev1 = null, string? rev2 = null)
    {
        var fullDir = Path.GetFullPath(dirPath);
        var win = new DiffMergeWindow(WindowMode.PatchViewer, targetFilePath: fullDir);
        if (win._patchEditor is not null)
            win._patchEditor.Text = "正在读取目录差异补丁 (svn diff)…";

        win.Opened += async (_, _) =>
        {
            try
            {
                var diffText = await AppRuntime.Instance.Svn.GetUnifiedDiffAsync(fullDir, rev1, rev2);
                if (win._patchEditor is not null)
                {
                    win._patchEditor.Text = string.IsNullOrWhiteSpace(diffText)
                        ? "(当前目录工作副本与基础版本一致，暂无任何本地修改差异)"
                        : diffText;
                }
            }
            catch (Exception ex)
            {
                if (win._patchEditor is not null)
                    win._patchEditor.Text = $"加载目录差异失败: {ex.Message}";
            }
        };
        return win;
    }

    public static DiffMergeWindow CreateForConflictMerge(SvnConflictItem conflict)
    {
        var win = new DiffMergeWindow(WindowMode.ThreeWayMerge, conflict.FullPath, conflict, isLocalEditable: true);
        win.Opened += async (_, _) =>
        {
            win.LoadThreeWayConflictData();
            await Task.CompletedTask;
        };
        return win;
    }

    private void ApplyLoadedDiffPair(SvnClientService.DetailedDiffPair pair, bool autoJumpFirstHunk, bool isLocalBaseVsWorking = false)
    {
        _leftRaw = pair.LeftText;
        _rightRaw = pair.RightText;
        _savedRightBaseline = pair.RightText;
        _leftProfile = pair.LeftProfile;
        _rightProfile = pair.RightProfile;
        _lastLoadMs = pair.LoadElapsedMs;
        _usedFastLocal = pair.UsedFastLocalPath;
        _isPropertyDiff = pair.IsPropertyDiff;
        _singlePropertyName = pair.SinglePropertyName;

        if (!string.IsNullOrEmpty(_mergeTargetFilePath))
        {
            _isLocalEditableTarget = isLocalBaseVsWorking &&
                                     ((!_isPropertyDiff && File.Exists(_mergeTargetFilePath)) ||
                                      (_isPropertyDiff && !string.IsNullOrEmpty(_singlePropertyName) && (File.Exists(_mergeTargetFilePath) || Directory.Exists(_mergeTargetFilePath))));
        }

        _inlineEditToggle.IsVisible = _isLocalEditableTarget;
        _inlineEditToggle.Content = _isPropertyDiff ? "编辑右侧本地属性" : "编辑右侧本地文件";
        _backupOnSaveCheck.IsVisible = _isLocalEditableTarget && !_isPropertyDiff;

        _leftHeader.Text = pair.LeftTitle;
        ToolTip.SetTip(_leftHeader, string.IsNullOrEmpty(_mergeTargetFilePath) ? pair.LeftTitle : $"{_mergeTargetFilePath}\n{pair.LeftTitle}");
        _baseRightHeaderTitle = pair.RightTitle;
        _rightHeader.Text = pair.RightTitle;
        ToolTip.SetTip(_rightHeader, string.IsNullOrEmpty(_mergeTargetFilePath) ? pair.RightTitle : $"{_mergeTargetFilePath}\n{pair.RightTitle}");

        if (_isPropertyDiff)
        {
            var propLabel = string.IsNullOrEmpty(_singlePropertyName) ? "SVN 属性" : _singlePropertyName;
            _leftEncodingBadge.Text = propLabel;
            _rightEncodingBadge.Text = propLabel;
            _statusEncodingEol.Text = $"SVN 属性 ({propLabel})";
        }
        else
        {
            _leftEncodingBadge.Text = $"{_leftProfile.DisplayName} · {_leftProfile.LineEndingLabel}";
            _rightEncodingBadge.Text = $"{_rightProfile.DisplayName} · {_rightProfile.LineEndingLabel}";
            _statusEncodingEol.Text = $"{_rightProfile.DisplayName} | {_rightProfile.LineEndingLabel}";
        }
        _mergedEncodingBadge.Text = $"{_rightProfile.DisplayName} · {_rightProfile.LineEndingLabel}";
        _statusPerfBadge.Text = _usedFastLocal ? $"⚡ {_lastLoadMs} ms 本地直读" : $"⚡ {_lastLoadMs} ms";

        _undoStack.Clear();
        _redoStack.Clear();
        RecomputeDiff(preserveScroll: false);
        RefreshDirtyIndicator();

        if (autoJumpFirstHunk && _hunks.Count > 0)
        {
            Dispatcher.UIThread.Post(() => SelectHunk(0, scrollIntoView: true), DispatcherPriority.Loaded);
        }
    }

    private static string NormalizeNewlines(string? text)
        => string.IsNullOrEmpty(text) ? string.Empty : text.Replace("\r\n", "\n").Replace('\r', '\n');

    private bool ComputeIsDirty()
    {
        if (_mode == WindowMode.SideBySideDiff)
        {
            if (!_isLocalEditableTarget) return false;
            var currentRight = (_inlineEditToggle.IsChecked == true && _rightEditor is not null)
                ? (_rightEditor.Text ?? string.Empty)
                : _rightRaw;
            return !string.Equals(NormalizeNewlines(currentRight), NormalizeNewlines(_savedRightBaseline), StringComparison.Ordinal);
        }

        if (_mode == WindowMode.ThreeWayMerge)
        {
            if (_mergedPreviewEditor is null) return false;
            return !string.Equals(
                NormalizeNewlines(_mergedPreviewEditor.Text ?? string.Empty),
                NormalizeNewlines(_savedMergedBaseline),
                StringComparison.Ordinal);
        }

        return false;
    }

    private void RefreshDirtyIndicator()
    {
        bool dirty = ComputeIsDirty();
        _hasUnsavedChanges = dirty;

        if (_mode == WindowMode.SideBySideDiff)
        {
            if (!string.IsNullOrEmpty(_baseRightHeaderTitle))
                _rightHeader.Text = dirty ? $"* {_baseRightHeaderTitle}" : _baseRightHeaderTitle;

            if (_rightHeaderStrip is not null)
                _rightHeaderStrip[!Border.BorderBrushProperty] = new DynamicResourceExtension(dirty ? "WarnTextBrush" : "CardBorderBrush");
        }
        else if (_mode == WindowMode.ThreeWayMerge)
        {
            if (_mergedHeaderTitleTb is not null)
                _mergedHeaderTitleTb.Text = dirty ? $"* {_baseMergedHeaderTitle}" : _baseMergedHeaderTitle;

            if (_mergedHeaderStrip is not null)
                _mergedHeaderStrip[!Border.BorderBrushProperty] = new DynamicResourceExtension(dirty ? "WarnTextBrush" : "CardBorderBrush");
        }

        // Preserve any `[● Repo]` badge prefix added by App.WindowOpenedEvent while toggling `* `
        var currentOrigTitle = GuiLocalizer.GetOriginalTitle(this);
        string repoBadge = string.Empty;
        if (currentOrigTitle.StartsWith("[● ", StringComparison.Ordinal))
        {
            int endIdx = currentOrigTitle.IndexOf("] ", StringComparison.Ordinal);
            if (endIdx > 2)
                repoBadge = currentOrigTitle[..(endIdx + 2)];
        }

        string cleanCore = _baseWindowTitle;
        string updatedOrigTitle = dirty ? $"{repoBadge}* {cleanCore}" : $"{repoBadge}{cleanCore}";
        if (!string.Equals(currentOrigTitle, updatedOrigTitle, StringComparison.Ordinal))
        {
            GuiLocalizer.SetOriginalTitle(this, updatedOrigTitle);
        }
    }

    public void ForceCloseWithoutPrompt()
    {
        _forceCloseConfirmed = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_forceCloseConfirmed && ComputeIsDirty())
        {
            e.Cancel = true;
            if (!_isPromptingUnsavedClose)
            {
                _ = PromptUnsavedChangesOnCloseAsync();
            }
            return;
        }

        base.OnClosing(e);
    }

    private async Task PromptUnsavedChangesOnCloseAsync()
    {
        _isPromptingUnsavedClose = true;
        try
        {
            var dlg = new UnsavedChangesPromptWindow(_mergeTargetFilePath, _isPropertyDiff ? _singlePropertyName : null);
            var decision = await dlg.ShowDialog<UnsavedChangesDecision>(this);

            if (decision == UnsavedChangesDecision.Save)
            {
                if (_mode == WindowMode.SideBySideDiff)
                {
                    await SaveLocalWorkingChangesAsync(showSuccessDialog: false);
                    _forceCloseConfirmed = true;
                    Close();
                }
                else if (_mode == WindowMode.ThreeWayMerge)
                {
                    bool resolved = await SaveAndResolveThreeWayMergeCoreAsync();
                    if (resolved)
                    {
                        _forceCloseConfirmed = true;
                        Close();
                    }
                }
            }
            else if (decision == UnsavedChangesDecision.DiscardAndExit)
            {
                _forceCloseConfirmed = true;
                Close();
            }
        }
        finally
        {
            _isPromptingUnsavedClose = false;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        bool ctrlOrCmd = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (ctrlOrCmd && e.Key == Key.G && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            var targetEditor = ResolveActiveEditorForGoToLine();
            if (targetEditor is not null)
            {
                e.Handled = true;
                _ = CodeEditorKit.ShowGoToLineDialogAsync(this, targetEditor);
                return;
            }
        }

        if (_mode == WindowMode.SideBySideDiff)
        {
            if (e.Key == Key.F7)
            {
                JumpRelativeHunk(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : +1);
                e.Handled = true;
            }
            else if (e.Key == Key.Right && e.KeyModifiers == KeyModifiers.Alt && _isLocalEditableTarget)
            {
                ApplySelectedHunkLeftToRight();
                e.Handled = true;
            }
            else if (e.Key == Key.Left && e.KeyModifiers == KeyModifiers.Alt)
            {
                ApplySelectedHunkRightToLeft();
                e.Handled = true;
            }
            else if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control) && _isLocalEditableTarget)
            {
                _ = SaveLocalWorkingChangesAsync();
                e.Handled = true;
            }
        }
        else if (_mode == WindowMode.ThreeWayMerge)
        {
            if (e.Key == Key.F8 || e.Key == Key.F7)
            {
                JumpRelativeConflict(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : +1);
                e.Handled = true;
            }
            else if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                _ = SaveAndResolveThreeWayMergeAsync();
                e.Handled = true;
            }
        }
    }

    private TextEditor? ResolveActiveEditorForGoToLine()
    {
        if (_mode == WindowMode.PatchViewer)
            return _patchEditor;

        if (_mode == WindowMode.ThreeWayMerge)
        {
            if (_leftEditor?.IsKeyboardFocusWithin == true) return _leftEditor;
            if (_rightEditor?.IsKeyboardFocusWithin == true) return _rightEditor;
            return _mergedPreviewEditor ?? _rightEditor ?? _leftEditor;
        }

        if (_leftEditor?.IsKeyboardFocusWithin == true) return _leftEditor;
        return _rightEditor ?? _leftEditor;
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            _fileWatcher?.Dispose();
            _fileWatcher = null;
        }
        catch { }
        base.OnClosed(e);
    }

    private void SetupLocalFileWatcherIfNeeded()
    {
        if (!_isLocalEditableTarget || string.IsNullOrWhiteSpace(_mergeTargetFilePath) || !File.Exists(_mergeTargetFilePath)) return;
        try
        {
            var full = Path.GetFullPath(_mergeTargetFilePath);
            var dir = Path.GetDirectoryName(full);
            var file = Path.GetFileName(full);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file) || !Directory.Exists(dir)) return;

            _fileWatcher = new FileSystemWatcher(dir, file)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };

            void OnDiskChanged(object _, FileSystemEventArgs __)
            {
                if (_suppressWatcher) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_suppressWatcher)
                        _externalReloadBanner.IsVisible = true;
                });
            }

            _fileWatcher.Changed += OnDiskChanged;
            _fileWatcher.Created += OnDiskChanged;
            _fileWatcher.Renamed += OnDiskChanged;
        }
        catch
        {
            // Ignore watcher errors on read-only/network shares
        }
    }

    private Border BuildExternalReloadBanner()
    {
        var msg = MakeThemedTextBlock("检测到右侧本地工作文件已在外部编辑器中被修改，是否重新加载并刷新差异对比？", fontSize: 12, weight: FontWeight.SemiBold);
        var reloadBtn = UiKit.MakePrimaryButton("重新加载最新文件", (_, _) =>
        {
            _externalReloadBanner.IsVisible = false;
            if (!string.IsNullOrEmpty(_mergeTargetFilePath) && File.Exists(_mergeTargetFilePath))
            {
                var (txt, prof) = DiffMergeEngine.ReadFileWithMetadata(_mergeTargetFilePath);
                _rightRaw = txt;
                _savedRightBaseline = txt;
                _rightProfile = prof;
                _rightEncodingBadge.Text = $"{_rightProfile.DisplayName} · {_rightProfile.LineEndingLabel}";
                _statusEncodingEol.Text = $"{_rightProfile.DisplayName} | {_rightProfile.LineEndingLabel}";
                if (_inlineEditToggle.IsChecked == true && _rightEditor is not null)
                {
                    SetEditorTextProgrammatically(_rightEditor, _rightRaw);
                }
                else
                {
                    RecomputeDiff(preserveScroll: true);
                }
                RefreshDirtyIndicator();
                UpdateToolbarActionStates();
            }
        });
        var dismissBtn = UiKit.MakeButton("忽略", (_, _) => _externalReloadBanner.IsVisible = false);

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                msg,
                new Border { Margin = new Thickness(8, 0, 0, 0), Child = reloadBtn, [Grid.ColumnProperty] = 1 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = dismissBtn, [Grid.ColumnProperty] = 2 }
            }
        };

        var banner = new Border
        {
            Padding = new Thickness(10, 6),
            Margin = new Thickness(0, 0, 0, 6),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Child = row
        };
        banner[!Border.BackgroundProperty] = new DynamicResourceExtension("WarnBannerBgBrush");
        banner[!Border.BorderBrushProperty] = new DynamicResourceExtension("WarnTextBrush");
        return banner;
    }

    private Control BuildPatchViewerLayout()
    {
        var copyBtn = UiKit.MakeButton("复制补丁全文到剪贴板", async (_, _) =>
        {
            if (Clipboard is not null && _patchEditor is not null)
                await Clipboard.SetTextAsync(_patchEditor.Text ?? string.Empty);
        });
        var closeBtn = UiKit.MakePrimaryButton("关闭", (_, _) => Close());

        var hintTb = MakeThemedTextBlock("支持 Ctrl+F 查找与自由选中复制（Unified Diff 语法着色）", fontSize: 12, muted: true);
        hintTb.Margin = new Thickness(0, 0, 0, 6);
        DockPanel.SetDock(hintTb, Dock.Top);

        var btnBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { copyBtn, closeBtn }
        };
        DockPanel.SetDock(btnBar, Dock.Bottom);

        return new DockPanel
        {
            Margin = new Thickness(12),
            Children =
            {
                hintTb,
                btnBar,
                UiKit.MakeSectionBorder(_patchEditor!)
            }
        };
    }

    private Control BuildDiffLayout()
    {
        var extBtn = UiKit.MakeButton("外部工具打开", async (_, _) =>
        {
            if (string.IsNullOrEmpty(_mergeTargetFilePath)) return;
            await DialogRouter.OpenOrLaunchDiffAsync(this, _mergeTargetFilePath, forceExternal: true);
        });
        var closeBtn = UiKit.MakeButton("关闭", (_, _) => Close());

        // Zone 1 Row A: Navigation, View Mode, Block Copy, Undo/Redo, Save & External
        var commandRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 4),
            Children =
            {
                WrapWithRightMargin(_unifiedModeBtn, 6),
                WrapWithRightMargin(_prevHunkBtn, 4),
                WrapWithRightMargin(_nextHunkBtn, 10),
                WrapWithRightMargin(_useLeftHunkBtn, 4),
                WrapWithRightMargin(_useRightHunkBtn, 4),
                WrapWithRightMargin(_useBothHunkBtn, 10),
                WrapWithRightMargin(_undoBtn, 4),
                WrapWithRightMargin(_redoBtn, 10),
                WrapWithRightMargin(_saveWorkingBtn, 6),
                WrapWithRightMargin(extBtn, 6),
                closeBtn
            }
        };

        // Zone 1 Row B: Comparison Rules & Display Options
        var optionsRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 6),
            Children =
            {
                WrapWithRightMargin(_whitespaceCombo, 10),
                WrapWithRightMargin(_ignoreCaseCheck, 12),
                WrapWithRightMargin(_onlyDiffCheck, 12),
                WrapWithRightMargin(_collapseContextCheck, 12),
                WrapWithRightMargin(_showWsGlyphsCheck, 12),
                WrapWithRightMargin(_wordWrapCheck, 12),
                WrapWithRightMargin(_inlineEditToggle, 12),
                _backupOnSaveCheck
            }
        };

        var leftHeaderBar = BuildPaneHeaderStrip(_leftHeader, _leftEncodingBadge);
        _rightHeaderStrip = BuildPaneHeaderStrip(_rightHeader, _rightEncodingBadge);

        var leftPane = new DockPanel
        {
            Children =
            {
                leftHeaderBar,
                _leftEditor!
            }
        };
        var leftContainer = UiKit.MakeSectionBorder(leftPane);

        var rightPane = new DockPanel
        {
            Children =
            {
                _rightHeaderStrip,
                _rightEditor!
            }
        };
        _rightPaneContainer = UiKit.MakeSectionBorder(rightPane);
        Grid.SetColumn(_rightPaneContainer, 2);

        _centerSplitter = new GridSplitter
        {
            Width = 6,
            ResizeDirection = GridResizeDirection.Columns,
            Background = Brushes.Transparent,
            [Grid.ColumnProperty] = 1
        };

        _dualEditorGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,6,*"),
            Children =
            {
                leftContainer,
                _centerSplitter,
                _rightPaneContainer
            }
        };

        // Zone 2 + Zone 3 Center Workspace
        var centerWithLocator = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,6,*"),
            Children =
            {
                _locatorBar,
                new Border { Child = _dualEditorGrid, [Grid.ColumnProperty] = 2 }
            }
        };

        // Zone 4: 2-Row Line Diff Bar
        var lineDiffCard = BuildLineDiffBar();

        // Zone 5: Status Bar
        var statusBar = BuildStatusBar();

        var topStack = new StackPanel
        {
            Children =
            {
                _externalReloadBanner,
                commandRow,
                optionsRow
            }
        };
        DockPanel.SetDock(topStack, Dock.Top);

        var bottomStack = new StackPanel
        {
            Margin = new Thickness(0, 6, 0, 0),
            Spacing = 4,
            Children =
            {
                lineDiffCard,
                statusBar
            }
        };
        DockPanel.SetDock(bottomStack, Dock.Bottom);

        return new DockPanel
        {
            Margin = new Thickness(10, 8, 10, 8),
            Children =
            {
                topStack,
                bottomStack,
                centerWithLocator
            }
        };
    }

    private static Control WrapWithRightMargin(Control c, double right)
    {
        c.Margin = new Thickness(0, 2, right, 2);
        c.VerticalAlignment = VerticalAlignment.Center;
        return c;
    }

    private static Border BuildPaneHeaderStrip(TextBlock titleTb, TextBlock encodingTb)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                titleTb,
                new Border { Margin = new Thickness(8, 0, 0, 0), Child = encodingTb, [Grid.ColumnProperty] = 1 }
            }
        };

        var strip = new Border
        {
            Padding = new Thickness(8, 4),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
        strip[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
        strip[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardBorderBrush");
        DockPanel.SetDock(strip, Dock.Top);
        return strip;
    }

    private Border BuildLineDiffBar()
    {
        var lblL = MakeThemedTextBlock("左行:", fontSize: 11, weight: FontWeight.SemiBold, muted: true);
        lblL.Width = 36;
        var lblR = MakeThemedTextBlock("右行:", fontSize: 11, weight: FontWeight.SemiBold, muted: true);
        lblR.Width = 36;

        var scrollL = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _lineDiffLeftText
        };
        Grid.SetColumn(scrollL, 1);

        var scrollR = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _lineDiffRightText
        };
        Grid.SetColumn(scrollR, 1);

        var row1 = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { lblL, scrollL } };
        var row2 = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { lblR, scrollR } };

        var stack = new StackPanel { Spacing = 2, Children = { row1, row2 } };
        return UiKit.MakeCard(stack, padding: new Thickness(8, 4));
    }

    private Border BuildStatusBar()
    {
        var sep1 = MakeThemedTextBlock("|", fontSize: 11, muted: true);
        var sep2 = MakeThemedTextBlock("|", fontSize: 11, muted: true);

        var leftInfo = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _diffStatsFooter }
        };

        var rightInfo = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _statusPerfBadge, sep1, _statusEncodingEol, sep2, _statusCaretPos }
        };
        Grid.SetColumn(rightInfo, 1);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { leftInfo, rightInfo }
        };

        var bar = new Border
        {
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        bar[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleSurfaceBrush");
        bar[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardBorderBrush");
        return bar;
    }

    private void HookEditorCaretAndContext(TextEditor editor, bool isLeft)
    {
        editor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            var c = editor.TextArea.Caret;
            int idx = c.Line - 1;
            int? physLine = c.Line;
            if (!_isUnifiedDiffView && _inlineEditToggle.IsChecked != true && idx >= 0 && idx < _displayedRows.Count)
            {
                var row = _displayedRows[idx];
                physLine = isLeft ? row.LeftLineNumber : row.RightLineNumber;
                OnDiffRowActivated(idx, fromLeft: isLeft, updateCaret: false);
            }
            _statusCaretPos.Text = physLine.HasValue ? $"Ln {physLine.Value}, Col {c.Column}" : $"虚拟对齐行, Col {c.Column}";
        };

        editor.TextArea.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(editor.TextArea).Properties.IsRightButtonPressed && _inlineEditToggle.IsChecked != true)
            {
                OpenDiffHunkContextMenu(editor, isLeft);
                e.Handled = true;
            }
        };
    }

    private void OpenDiffHunkContextMenu(TextEditor editor, bool isLeft)
    {
        int rowIdx = editor.TextArea.Caret.Line - 1;
        if (rowIdx >= 0 && rowIdx < _displayedRows.Count)
        {
            var clickedRow = _displayedRows[rowIdx];
            if (clickedRow.LeftState == LineState.CollapsedSeparator)
            {
                var expandMenu = new ContextMenu();
                var expandItem = new MenuItem { Header = $"展开已折叠的 {clickedRow.CollapsedCount} 行相同代码" };
                expandItem.Click += (_, _) => _collapseContextCheck.IsChecked = false;
                expandMenu.Items.Add(expandItem);
                expandMenu.Open(editor);
                return;
            }

            if (clickedRow.HunkIndex >= 0)
                SelectHunk(clickedRow.HunkIndex, scrollIntoView: false);
        }

        var menu = new ContextMenu();
        bool hasHunk = _selectedHunkIndex >= 0 && _selectedHunkIndex < _hunks.Count;

        if (_isLocalEditableTarget)
        {
            var itemL2R = new MenuItem
            {
                Header = "采用左侧差异块覆盖右侧本地文件 (Alt+Right)",
                IsEnabled = hasHunk
            };
            itemL2R.Click += (_, _) => ApplySelectedHunkLeftToRight();
            menu.Items.Add(itemL2R);

            var itemBothLR = new MenuItem
            {
                Header = "同时保留双侧块（左前右后）",
                IsEnabled = hasHunk
            };
            itemBothLR.Click += (_, _) => ApplySelectedHunkBothSides(leftFirst: true);
            menu.Items.Add(itemBothLR);

            var itemBothRL = new MenuItem
            {
                Header = "同时保留双侧块（右前左后）",
                IsEnabled = hasHunk
            };
            itemBothRL.Click += (_, _) => ApplySelectedHunkBothSides(leftFirst: false);
            menu.Items.Add(itemBothRL);
            menu.Items.Add(new Separator());
        }

        var copyHunkItem = new MenuItem
        {
            Header = isLeft ? "复制当前左侧差异块文本" : "复制当前右侧差异块文本",
            IsEnabled = hasHunk
        };
        copyHunkItem.Click += async (_, _) =>
        {
            if (!hasHunk || Clipboard is null) return;
            var lines = ExtractHunkSideLines(_hunks[_selectedHunkIndex], isLeft);
            await Clipboard.SetTextAsync(string.Join(Environment.NewLine, lines));
        };
        menu.Items.Add(copyHunkItem);

        FindNeighborHunksFromCaret(out int prevHunk, out int nextHunk);

        var nextItem = new MenuItem
        {
            Header = GuiLocalizer.L("diff.nav.next_hunk_menu"),
            IsEnabled = nextHunk >= 0
        };
        nextItem.Click += (_, _) => JumpRelativeHunk(+1);
        menu.Items.Add(nextItem);

        var prevItem = new MenuItem
        {
            Header = GuiLocalizer.L("diff.nav.prev_hunk_menu"),
            IsEnabled = prevHunk >= 0
        };
        prevItem.Click += (_, _) => JumpRelativeHunk(-1);
        menu.Items.Add(prevItem);

        menu.Open(editor);
    }

    private void OnDiffRowActivated(int displayedRowIdx, bool fromLeft, bool updateCaret = false)
    {
        if (displayedRowIdx < 0 || displayedRowIdx >= _displayedRows.Count) return;

        var row = _displayedRows[displayedRowIdx];
        if (row.LeftState == LineState.CollapsedSeparator && updateCaret)
        {
            _collapseContextCheck.IsChecked = false;
            return;
        }

        _activeDisplayedRowIndex = displayedRowIdx;
        UpdateLineDiffBarForRow(row);

        if (row.HunkIndex >= 0 && row.HunkIndex != _selectedHunkIndex)
        {
            _selectedHunkIndex = row.HunkIndex;
            _leftBgRenderer?.SetSelectedHunk(_selectedHunkIndex);
            _rightBgRenderer?.SetSelectedHunk(_selectedHunkIndex);
            _leftEditor?.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
            _rightEditor?.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
            UpdateDiffFooterStats();
        }
        UpdateToolbarActionStates();
    }

    private void UpdateLineDiffBarForRow(SideBySideDiffRow? row)
    {
        _lineDiffLeftText.Inlines?.Clear();
        _lineDiffRightText.Inlines?.Clear();

        if (row is null)
        {
            _lineDiffLeftText.Text = string.Empty;
            _lineDiffRightText.Text = string.Empty;
            return;
        }

        bool isDark = CodeEditorKit.IsDarkThemeActive();
        var leftHiBg = SolidColorBrush.Parse(isDark ? "#99F59E0B" : "#88FCD34D");
        var rightHiBg = SolidColorBrush.Parse(isDark ? "#8838BDF8" : "#887DD3FC");
        var remHiBg = SolidColorBrush.Parse(isDark ? "#88EF4444" : "#88FCA5A5");
        var addHiBg = SolidColorBrush.Parse(isDark ? "#8822C55E" : "#8886EFAC");

        PopulateInlineSpans(
            _lineDiffLeftText,
            row.LeftState == LineState.VirtualEmpty ? "(无对应行)" : row.LeftText,
            row.LeftSpans,
            row.Kind == DiffLineKind.Removed ? remHiBg : leftHiBg,
            row.LeftState == LineState.VirtualEmpty);

        PopulateInlineSpans(
            _lineDiffRightText,
            row.RightState == LineState.VirtualEmpty ? "(无对应行)" : row.RightText,
            row.RightSpans,
            row.Kind == DiffLineKind.Added ? addHiBg : rightHiBg,
            row.RightState == LineState.VirtualEmpty);
    }

    private static void PopulateInlineSpans(
        TextBlock target,
        string fallbackText,
        IReadOnlyList<CharSpan> spans,
        IBrush highlightBg,
        bool isVirtual)
    {
        target.Inlines ??= new InlineCollection();
        target.Inlines.Clear();

        if (isVirtual || spans.Count == 0)
        {
            var run = new Run(DisplayVisibleTabs(fallbackText));
            if (isVirtual) run.FontStyle = FontStyle.Italic;
            target.Inlines.Add(run);
            return;
        }

        foreach (var sp in spans)
        {
            if (string.IsNullOrEmpty(sp.Text)) continue;
            var run = new Run(DisplayVisibleTabs(sp.Text));
            if (sp.IsHighlighted)
            {
                run.Background = highlightBg;
                run.FontWeight = FontWeight.SemiBold;
            }
            target.Inlines.Add(run);
        }
    }

    private static string DisplayVisibleTabs(string text)
        => text.Replace("\t", "    ");

    private void ToggleUnifiedDiffMode()
    {
        if (_leftEditor is null || _rightPaneContainer is null || _centerSplitter is null || _dualEditorGrid is null)
            return;

        if (_inlineEditToggle.IsChecked == true)
            _inlineEditToggle.IsChecked = false;

        _isUnifiedDiffView = !_isUnifiedDiffView;
        _unifiedModeBtn.Content = _isUnifiedDiffView ? "双栏并排视图" : "单栏统一视图";

        if (_isUnifiedDiffView)
        {
            _dualEditorGrid.ColumnDefinitions[1].Width = new GridLength(0);
            _dualEditorGrid.ColumnDefinitions[2].Width = new GridLength(0);
            _centerSplitter.IsVisible = false;
            _rightPaneContainer.IsVisible = false;

            if (_leftBgRenderer is not null)
                _leftEditor.TextArea.TextView.BackgroundRenderers.Remove(_leftBgRenderer);
            if (_unifiedPatchRenderer is not null && !_leftEditor.TextArea.TextView.BackgroundRenderers.Contains(_unifiedPatchRenderer))
                _leftEditor.TextArea.TextView.BackgroundRenderers.Add(_unifiedPatchRenderer);
            if (_leftGutter is not null)
                _leftGutter.UpdateRows([], rawEditMode: true);
        }
        else
        {
            _dualEditorGrid.ColumnDefinitions[1].Width = new GridLength(6);
            _dualEditorGrid.ColumnDefinitions[2].Width = GridLength.Star;
            _centerSplitter.IsVisible = true;
            _rightPaneContainer.IsVisible = true;

            if (_unifiedPatchRenderer is not null)
                _leftEditor.TextArea.TextView.BackgroundRenderers.Remove(_unifiedPatchRenderer);
            if (_leftBgRenderer is not null && !_leftEditor.TextArea.TextView.BackgroundRenderers.Contains(_leftBgRenderer))
                _leftEditor.TextArea.TextView.BackgroundRenderers.Add(_leftBgRenderer);
        }

        RecomputeDiff(preserveScroll: false);
    }

    private void OnInlineEditToggled()
    {
        if (_rightEditor is null || _rightBgRenderer is null || _rightGutter is null) return;

        bool editing = _inlineEditToggle.IsChecked == true;
        if (editing && _isUnifiedDiffView)
        {
            ToggleUnifiedDiffMode();
        }

        _onlyDiffCheck.IsEnabled = !editing;
        _collapseContextCheck.IsEnabled = !editing;

        if (editing)
        {
            _onlyDiffCheck.IsChecked = false;
            _collapseContextCheck.IsChecked = false;
            _rightEditor.IsReadOnly = false;
            _rightEditor.Options.HighlightCurrentLine = true;
            // Load unpadded raw file content so saving never writes alignment spacer lines
            SetEditorTextProgrammatically(_rightEditor, _rightRaw);
            _rightBgRenderer.UpdateLineKinds([]);
            _rightGutter.UpdateRows([], rawEditMode: true);
            _rightEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
            _diffStatsFooter.Text = "自由编辑模式：正在直接编辑右侧本地工作文件（Ctrl+F 查找，Ctrl+S 保存回工作副本）";
        }
        else
        {
            _rightRaw = _rightEditor.Text ?? string.Empty;
            _rightEditor.IsReadOnly = true;
            _rightEditor.Options.HighlightCurrentLine = false;
            RecomputeDiff(preserveScroll: true);
        }

        RefreshDirtyIndicator();
        UpdateToolbarActionStates();
    }

    private void ApplyWhitespaceGlyphOptions()
    {
        bool show = _showWsGlyphsCheck.IsChecked == true;
        foreach (var ed in new[] { _leftEditor, _rightEditor, _mergedPreviewEditor })
        {
            if (ed is null) continue;
            ed.Options.ShowSpaces = show;
            ed.Options.ShowTabs = show;
            ed.Options.ShowEndOfLine = show;
        }
    }

    private void ApplyWordWrapOption()
    {
        bool wrap = _wordWrapCheck.IsChecked == true;
        if (_leftEditor is not null) _leftEditor.WordWrap = wrap;
        if (_rightEditor is not null) _rightEditor.WordWrap = wrap;
    }

    private void RecomputeDiff(bool preserveScroll = false)
    {
        if (_leftEditor is null || _rightEditor is null || _leftBgRenderer is null || _rightBgRenderer is null)
            return;

        double prevScrollY = preserveScroll ? _leftEditor.TextArea.TextView.ScrollOffset.Y : 0;

        var wsMode = _whitespaceCombo.SelectedIndex switch
        {
            1 => WhitespaceCompareMode.IgnoreTrailingWhitespace,
            2 => WhitespaceCompareMode.IgnoreWhitespaceAmount,
            3 => WhitespaceCompareMode.IgnoreAllWhitespace,
            _ => WhitespaceCompareMode.CompareAll
        };

        var opts = new DiffOptions(
            IgnoreWhitespace: wsMode == WhitespaceCompareMode.IgnoreAllWhitespace,
            IgnoreCase: _ignoreCaseCheck.IsChecked == true,
            IgnoreEol: true,
            WhitespaceMode: wsMode);

        var (allRows, hunks) = DiffMergeEngine.ComputeAlignedDiffWithHunks(_leftRaw, _rightRaw, opts);
        _allRows = allRows;
        _hunks = hunks;

        bool onlyDiff = _onlyDiffCheck.IsChecked == true;
        bool collapseCtx = _collapseContextCheck.IsChecked == true;

        if (onlyDiff)
            _displayedRows = DiffMergeEngine.FilterOrCollapseRows(allRows, collapseUnchanged: true, contextLines: 0);
        else if (collapseCtx)
            _displayedRows = DiffMergeEngine.FilterOrCollapseRows(allRows, collapseUnchanged: true, contextLines: 3);
        else
            _displayedRows = [.. allRows];

        _totalRowCount = allRows.Count;
        _visibleRowCount = _displayedRows.Count;

        if (_selectedHunkIndex >= _hunks.Count)
            _selectedHunkIndex = _hunks.Count - 1;
        if (_selectedHunkIndex < 0 && _hunks.Count > 0)
            _selectedHunkIndex = 0;

        if (_isUnifiedDiffView)
        {
            SetEditorTextProgrammatically(_leftEditor, BuildUnifiedDiffText(_displayedRows));
            _leftEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        }
        else
        {
            var leftSb = new StringBuilder(_leftRaw.Length + 64);
            var rightSb = new StringBuilder(_rightRaw.Length + 64);

            for (int i = 0; i < _displayedRows.Count; i++)
            {
                var r = _displayedRows[i];
                if (i > 0)
                {
                    leftSb.Append('\n');
                    rightSb.Append('\n');
                }
                leftSb.Append(r.LeftText);
                rightSb.Append(r.RightText);
            }

            SetEditorTextProgrammatically(_leftEditor, leftSb.ToString());
            if (_inlineEditToggle.IsChecked != true)
            {
                SetEditorTextProgrammatically(_rightEditor, rightSb.ToString());
                _rightBgRenderer.UpdateDiffRows(_displayedRows, _selectedHunkIndex);
                _rightGutter?.UpdateRows(_displayedRows, rawEditMode: false);
                _rightEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
            }

            _leftBgRenderer.UpdateDiffRows(_displayedRows, _selectedHunkIndex);
            _leftGutter?.UpdateRows(_displayedRows, rawEditMode: false);
            _leftEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        }

        _locatorBar.UpdateDiffRows(_displayedRows);

        if (_displayedRows.Count > 0)
        {
            if (_activeDisplayedRowIndex < 0 || _activeDisplayedRowIndex >= _displayedRows.Count)
                _activeDisplayedRowIndex = 0;

            int rowForBar = _activeDisplayedRowIndex;
            if (_selectedHunkIndex >= 0)
            {
                int hunkRow = _displayedRows.FindIndex(r => r.HunkIndex == _selectedHunkIndex);
                if (hunkRow >= 0) rowForBar = hunkRow;
            }
            UpdateLineDiffBarForRow(_displayedRows[rowForBar]);
        }
        else
        {
            UpdateLineDiffBarForRow(null);
        }

        UpdateDiffFooterStats();
        UpdateToolbarActionStates();

        if (preserveScroll && prevScrollY > 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var sv = _leftEditor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                if (sv is not null)
                    sv.Offset = new Vector(sv.Offset.X, prevScrollY);
            }, DispatcherPriority.Loaded);
        }
    }

    private string BuildUnifiedDiffText(IReadOnlyList<SideBySideDiffRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- {_leftHeader.Text}");
        sb.AppendLine($"+++ {_rightHeader.Text}");

        int lastHunk = -2;
        foreach (var r in rows)
        {
            if (r.LeftState == LineState.CollapsedSeparator)
            {
                sb.AppendLine($"@@ {r.LeftText} @@");
                continue;
            }

            if (r.HunkIndex >= 0 && r.HunkIndex != lastHunk && r.HunkIndex < _hunks.Count)
            {
                lastHunk = r.HunkIndex;
                var h = _hunks[r.HunkIndex];
                sb.AppendLine($"@@ -{h.LeftStartLine},{h.LeftLineCount} +{h.RightStartLine},{h.RightLineCount} @@ (差异块 #{h.Index + 1})");
            }

            switch (r.Kind)
            {
                case DiffLineKind.Unchanged:
                    sb.Append(' ').AppendLine(r.RightText);
                    break;
                case DiffLineKind.Removed:
                    sb.Append('-').AppendLine(r.LeftText);
                    break;
                case DiffLineKind.Added:
                    sb.Append('+').AppendLine(r.RightText);
                    break;
                case DiffLineKind.Modified:
                    if (r.LeftState != LineState.VirtualEmpty)
                        sb.Append('-').AppendLine(r.LeftText);
                    if (r.RightState != LineState.VirtualEmpty)
                        sb.Append('+').AppendLine(r.RightText);
                    break;
            }
        }
        return sb.ToString();
    }

    private void UpdateDiffFooterStats()
    {
        int added = _allRows.Count(r => r.Kind == DiffLineKind.Added);
        int removed = _allRows.Count(r => r.Kind == DiffLineKind.Removed);
        int modified = _allRows.Count(r => r.Kind == DiffLineKind.Modified);
        string hunkTag = _hunks.Count == 0
            ? "两份文件内容一致 (0 处差异)"
            : $"差异块 {(_selectedHunkIndex >= 0 ? _selectedHunkIndex + 1 : 1)} / {_hunks.Count}";

        _diffStatsFooter.Text = $"{hunkTag} · 新增 {added} · 删除 {removed} · 修改 {modified} | 显示 {_visibleRowCount} / {_totalRowCount} 行";
    }

    private void FindNeighborHunksFromCaret(out int prevHunkIndex, out int nextHunkIndex)
    {
        prevHunkIndex = -1;
        nextHunkIndex = -1;

        if (_hunks.Count == 0 || _displayedRows.Count == 0)
            return;

        int caretRowIdx = _activeDisplayedRowIndex;
        if (caretRowIdx < 0 || caretRowIdx >= _displayedRows.Count)
        {
            var activeEd = ResolveActiveEditorForGoToLine();
            caretRowIdx = activeEd is not null
                ? Math.Clamp(activeEd.TextArea.Caret.Line - 1, 0, _displayedRows.Count - 1)
                : 0;
        }

        int currentHunk = _displayedRows[caretRowIdx].HunkIndex;
        if (currentHunk >= 0)
        {
            if (currentHunk > 0) prevHunkIndex = currentHunk - 1;
            if (currentHunk < _hunks.Count - 1) nextHunkIndex = currentHunk + 1;
            return;
        }

        for (int i = caretRowIdx - 1; i >= 0; i--)
        {
            if (_displayedRows[i].HunkIndex >= 0)
            {
                prevHunkIndex = _displayedRows[i].HunkIndex;
                break;
            }
        }

        for (int i = caretRowIdx + 1; i < _displayedRows.Count; i++)
        {
            if (_displayedRows[i].HunkIndex >= 0)
            {
                nextHunkIndex = _displayedRows[i].HunkIndex;
                break;
            }
        }
    }

    private void UpdateToolbarActionStates()
    {
        if (_mode != WindowMode.SideBySideDiff) return;

        bool editingInline = _inlineEditToggle.IsChecked == true;
        bool hasHunk = _selectedHunkIndex >= 0 && _selectedHunkIndex < _hunks.Count;

        FindNeighborHunksFromCaret(out int prevHunk, out int nextHunk);
        _prevHunkBtn.IsEnabled = !editingInline && prevHunk >= 0;
        _nextHunkBtn.IsEnabled = !editingInline && nextHunk >= 0;

        _useLeftHunkBtn.IsVisible = _isLocalEditableTarget;
        _useBothHunkBtn.IsVisible = _isLocalEditableTarget;
        _useRightHunkBtn.IsVisible = true;

        _useLeftHunkBtn.IsEnabled = _isLocalEditableTarget && hasHunk && !editingInline;
        _useBothHunkBtn.IsEnabled = _isLocalEditableTarget && hasHunk && !editingInline;
        _useRightHunkBtn.IsEnabled = hasHunk && !editingInline;

        _undoBtn.IsEnabled = editingInline ? (_rightEditor?.CanUndo == true) : _undoStack.Count > 0;
        _redoBtn.IsEnabled = editingInline ? (_rightEditor?.CanRedo == true) : _redoStack.Count > 0;
        _saveWorkingBtn.IsVisible = _isLocalEditableTarget && (editingInline || _hasUnsavedChanges);
        _saveWorkingBtn.IsEnabled = _hasUnsavedChanges || editingInline;
    }

    private void JumpRelativeHunk(int delta)
    {
        if (_hunks.Count == 0) return;
        FindNeighborHunksFromCaret(out int prevHunk, out int nextHunk);
        int target = delta < 0 ? prevHunk : nextHunk;
        if (target < 0 || target >= _hunks.Count)
            return;
        SelectHunk(target, scrollIntoView: true);
    }

    private void SelectHunk(int hunkIndex, bool scrollIntoView)
    {
        if (hunkIndex < 0 || hunkIndex >= _hunks.Count || _leftEditor is null || _rightEditor is null)
            return;

        _selectedHunkIndex = hunkIndex;
        _leftBgRenderer?.SetSelectedHunk(_selectedHunkIndex);
        _rightBgRenderer?.SetSelectedHunk(_selectedHunkIndex);
        _leftEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        _rightEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);

        int dispIdx = _displayedRows.FindIndex(r => r.HunkIndex == hunkIndex);
        if (dispIdx >= 0)
        {
            _activeDisplayedRowIndex = dispIdx;
            UpdateLineDiffBarForRow(_displayedRows[dispIdx]);
            if (scrollIntoView)
            {
                int docLine = dispIdx + 1;
                if (_leftEditor.Document is not null && docLine <= _leftEditor.Document.LineCount)
                {
                    _leftEditor.TextArea.Caret.Line = docLine;
                    _leftEditor.TextArea.Caret.Column = 1;
                }
                _leftEditor.ScrollTo(docLine, 1);

                if (!_isUnifiedDiffView && _inlineEditToggle.IsChecked != true)
                {
                    if (_rightEditor.Document is not null && docLine <= _rightEditor.Document.LineCount)
                    {
                        _rightEditor.TextArea.Caret.Line = docLine;
                        _rightEditor.TextArea.Caret.Column = 1;
                    }
                    _rightEditor.ScrollTo(docLine, 1);
                }
            }
        }

        UpdateDiffFooterStats();
        UpdateToolbarActionStates();
    }

    private List<string> ExtractHunkSideLines(DiffHunk hunk, bool leftSide)
    {
        var result = new List<string>();
        int end = Math.Min(_allRows.Count, hunk.StartRowIndex + hunk.RowCount);
        for (int i = hunk.StartRowIndex; i < end; i++)
        {
            var r = _allRows[i];
            if (leftSide && r.LeftState != LineState.VirtualEmpty && r.LeftLineNumber.HasValue)
                result.Add(r.LeftText);
            else if (!leftSide && r.RightState != LineState.VirtualEmpty && r.RightLineNumber.HasValue)
                result.Add(r.RightText);
        }
        return result;
    }

    private void PushUndoState()
    {
        _undoStack.Push(new UndoSnapshot(_leftRaw, _rightRaw, _selectedHunkIndex));
        _redoStack.Clear();
    }

    private void ApplySelectedHunkLeftToRight()
    {
        if (!_isLocalEditableTarget || _selectedHunkIndex < 0 || _selectedHunkIndex >= _hunks.Count)
            return;

        PushUndoState();
        var hunk = _hunks[_selectedHunkIndex];
        var replacement = ExtractHunkSideLines(hunk, leftSide: true);
        _rightRaw = SplicePhysicalLines(_rightRaw, hunk.RightStartLine, hunk.RightLineCount, replacement, _rightProfile.LineEnding);
        RefreshDirtyIndicator();
        RecomputeDiff(preserveScroll: true);
    }

    private void ApplySelectedHunkRightToLeft()
    {
        if (_selectedHunkIndex < 0 || _selectedHunkIndex >= _hunks.Count)
            return;

        PushUndoState();
        var hunk = _hunks[_selectedHunkIndex];
        var replacement = ExtractHunkSideLines(hunk, leftSide: false);
        _leftRaw = SplicePhysicalLines(_leftRaw, hunk.LeftStartLine, hunk.LeftLineCount, replacement, _leftProfile.LineEnding);
        RecomputeDiff(preserveScroll: true);
    }

    private void ApplySelectedHunkBothSides(bool leftFirst)
    {
        if (!_isLocalEditableTarget || _selectedHunkIndex < 0 || _selectedHunkIndex >= _hunks.Count)
            return;

        PushUndoState();
        var hunk = _hunks[_selectedHunkIndex];
        var leftLines = ExtractHunkSideLines(hunk, leftSide: true);
        var rightLines = ExtractHunkSideLines(hunk, leftSide: false);
        var combined = leftFirst ? leftLines.Concat(rightLines).ToList() : rightLines.Concat(leftLines).ToList();
        _rightRaw = SplicePhysicalLines(_rightRaw, hunk.RightStartLine, hunk.RightLineCount, combined, _rightProfile.LineEnding);
        RefreshDirtyIndicator();
        RecomputeDiff(preserveScroll: true);
    }

    private static string SplicePhysicalLines(string rawText, int startLine1Based, int removeCount, IReadOnlyList<string> replacement, string eol)
    {
        var lines = string.IsNullOrEmpty(rawText)
            ? new List<string>()
            : rawText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

        int idx = Math.Clamp(startLine1Based - 1, 0, lines.Count);
        int safeRemove = Math.Clamp(removeCount, 0, lines.Count - idx);
        if (safeRemove > 0)
            lines.RemoveRange(idx, safeRemove);
        if (replacement.Count > 0)
            lines.InsertRange(idx, replacement);

        return string.Join(eol, lines);
    }

    private void PerformUndo()
    {
        if (_mode == WindowMode.ThreeWayMerge)
        {
            PerformMergeUndo();
            return;
        }

        if (_inlineEditToggle.IsChecked == true && _rightEditor is not null)
        {
            if (_rightEditor.CanUndo) _rightEditor.Undo();
            RefreshDirtyIndicator();
            UpdateToolbarActionStates();
            return;
        }

        if (_undoStack.Count == 0) return;
        _redoStack.Push(new UndoSnapshot(_leftRaw, _rightRaw, _selectedHunkIndex));
        var snap = _undoStack.Pop();
        _leftRaw = snap.LeftRaw;
        _rightRaw = snap.RightRaw;
        _selectedHunkIndex = snap.SelectedHunkIndex;
        RefreshDirtyIndicator();
        RecomputeDiff(preserveScroll: true);
    }

    private void PerformRedo()
    {
        if (_mode == WindowMode.ThreeWayMerge)
        {
            PerformMergeRedo();
            return;
        }

        if (_inlineEditToggle.IsChecked == true && _rightEditor is not null)
        {
            if (_rightEditor.CanRedo) _rightEditor.Redo();
            RefreshDirtyIndicator();
            UpdateToolbarActionStates();
            return;
        }

        if (_redoStack.Count == 0) return;
        _undoStack.Push(new UndoSnapshot(_leftRaw, _rightRaw, _selectedHunkIndex));
        var snap = _redoStack.Pop();
        _leftRaw = snap.LeftRaw;
        _rightRaw = snap.RightRaw;
        _selectedHunkIndex = snap.SelectedHunkIndex;
        RefreshDirtyIndicator();
        RecomputeDiff(preserveScroll: true);
    }

    private async Task SaveLocalWorkingChangesAsync(bool showSuccessDialog = true)
    {
        if (!_isLocalEditableTarget || string.IsNullOrEmpty(_mergeTargetFilePath))
            return;

        if (_inlineEditToggle.IsChecked == true && _rightEditor is not null)
            _rightRaw = _rightEditor.Text ?? string.Empty;

        if (_isPropertyDiff && !string.IsNullOrEmpty(_singlePropertyName))
        {
            if (string.IsNullOrWhiteSpace(_rightRaw))
                await AppRuntime.Instance.Svn.DeletePropertyAsync(_mergeTargetFilePath, _singlePropertyName);
            else
                await AppRuntime.Instance.Svn.SetPropertyAsync(_mergeTargetFilePath, _singlePropertyName, _rightRaw);
        }
        else
        {
            _suppressWatcher = true;
            try
            {
                await DiffMergeEngine.WriteFilePreservingProfileAsync(
                    _mergeTargetFilePath,
                    _rightRaw,
                    _rightProfile,
                    createBackup: _backupOnSaveCheck.IsChecked == true);
            }
            finally
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(250);
                    _suppressWatcher = false;
                });
            }
        }

        _savedRightBaseline = _rightRaw;
        _externalReloadBanner.IsVisible = false;
        RefreshDirtyIndicator();

        if (_inlineEditToggle.IsChecked == true)
            _inlineEditToggle.IsChecked = false;
        else
            RecomputeDiff(preserveScroll: true);

        WorkingFileSaved?.Invoke();
        if (showSuccessDialog)
        {
            var detailMsg = _isPropertyDiff
                ? $"属性 {_singlePropertyName} 的修改已保存回本地工作副本！"
                : $"右侧修改已按原编码格式（{_rightProfile.DisplayName} · {_rightProfile.LineEndingLabel}）无损写回本地工作副本！";
            await UiKit.ShowInfoAsync(this, "已保存本地修改", detailMsg);
        }
    }

    private void SetEditorTextProgrammatically(TextEditor editor, string text)
    {
        _suppressProgrammaticTextChange = true;
        try { editor.Text = text; }
        finally { _suppressProgrammaticTextChange = false; }
    }

    private void JumpToScrollRatio(double ratio)
    {
        var activeEd = _mode == WindowMode.ThreeWayMerge ? _mergedPreviewEditor : _leftEditor;
        if (activeEd?.Document is null || activeEd.Document.LineCount == 0) return;
        int targetLine = Math.Clamp((int)Math.Round(ratio * activeEd.Document.LineCount) + 1, 1, activeEd.Document.LineCount);
        activeEd.ScrollTo(targetLine, 1);
        if (_mode == WindowMode.SideBySideDiff && !_isUnifiedDiffView && _inlineEditToggle.IsChecked != true)
            _rightEditor?.ScrollTo(targetLine, 1);
    }

    private void UpdateLocatorViewportFromEditor(TextEditor editor)
    {
        var sv = editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (sv is null || sv.Extent.Height <= 1)
        {
            _locatorBar.UpdateViewport(0, 1);
            return;
        }
        double start = sv.Offset.Y / sv.Extent.Height;
        double end = (sv.Offset.Y + sv.Viewport.Height) / sv.Extent.Height;
        _locatorBar.UpdateViewport(start, end);
    }

    private void HookSynchronizedScrolling(TextEditor a, TextEditor b)
    {
        void Sync(TextEditor source, TextEditor target)
        {
            UpdateLocatorViewportFromEditor(source);
            if (_syncingScroll || _isUnifiedDiffView) return;
            _syncingScroll = true;
            try
            {
                var srcScroll = source.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                var dstScroll = target.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                if (srcScroll is not null && dstScroll is not null)
                    dstScroll.Offset = srcScroll.Offset;
            }
            finally
            {
                _syncingScroll = false;
            }
        }

        a.TextArea.TextView.ScrollOffsetChanged += (_, _) => Sync(a, b);
        b.TextArea.TextView.ScrollOffsetChanged += (_, _) => Sync(b, a);
    }

    // =========================================================================
    // TortoiseMerge 3-Way Diff3 Conflict Merge Implementation (PRD 4.3.1 & 4.4.3)
    // =========================================================================

    private Control BuildThreeWayMergeLayout()
    {
        _mergeConflictSummaryText = MakeThemedTextBlock("正在分析三方冲突块…", fontSize: 12.5, weight: FontWeight.SemiBold);

        var prevConflictBtn = UiKit.MakeButton("⬆ 上一冲突 (Shift+F8)", (_, _) => JumpRelativeConflict(-1));
        var nextConflictBtn = UiKit.MakeButton("⬇ 下一冲突 (F8)", (_, _) => JumpRelativeConflict(+1));

        var useTheirsBtn = UiKit.MakeButton("采用传入 (Theirs)", (_, _) => ApplyActiveConflictChoice(MergeChunkChoice.AcceptTheirs));
        var useMineBtn = UiKit.MakeButton("采用本地 (Mine)", (_, _) => ApplyActiveConflictChoice(MergeChunkChoice.AcceptMine));
        var useBaseBtn = UiKit.MakeButton("采用基准 (Base)", (_, _) => ApplyActiveConflictChoice(MergeChunkChoice.AcceptBase));
        var useTheirsFirstBtn = UiKit.MakeButton("先Theirs后Mine", (_, _) => ApplyActiveConflictChoice(MergeChunkChoice.AcceptBothTheirsFirst));
        var useMineFirstBtn = UiKit.MakeButton("先Mine后Theirs", (_, _) => ApplyActiveConflictChoice(MergeChunkChoice.AcceptBothMineFirst));

        var allMineBtn = UiKit.MakeButton("全部冲突采用本地", (_, _) => ApplyAllConflictsChoice(MergeChunkChoice.AcceptMine));
        var allTheirsBtn = UiKit.MakeButton("全部冲突采用传入", (_, _) => ApplyAllConflictsChoice(MergeChunkChoice.AcceptTheirs));
        var undoMergeBtn = UiKit.MakeButton("↶ 撤销", (_, _) => PerformMergeUndo());
        var redoMergeBtn = UiKit.MakeButton("↷ 重做", (_, _) => PerformMergeRedo());

        var saveResolveBtn = UiKit.MakePrimaryButton("✓ 保存并标记冲突已解决 (Ctrl+S)", async (_, _) => await SaveAndResolveThreeWayMergeAsync());
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());

        var topToolbar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 6),
            Children =
            {
                WrapWithRightMargin(prevConflictBtn, 4),
                WrapWithRightMargin(nextConflictBtn, 10),
                WrapWithRightMargin(useTheirsBtn, 4),
                WrapWithRightMargin(useMineBtn, 4),
                WrapWithRightMargin(useBaseBtn, 4),
                WrapWithRightMargin(useTheirsFirstBtn, 4),
                WrapWithRightMargin(useMineFirstBtn, 10),
                WrapWithRightMargin(allMineBtn, 4),
                WrapWithRightMargin(allTheirsBtn, 10),
                WrapWithRightMargin(undoMergeBtn, 4),
                WrapWithRightMargin(redoMergeBtn, 6)
            }
        };
        DockPanel.SetDock(topToolbar, Dock.Top);

        _leftHeader.Text = "Theirs — 远端传入版本";
        _rightHeader.Text = "Mine — 本地工作副本版本";

        var theirsPane = UiKit.MakeSectionBorder(new DockPanel
        {
            Children =
            {
                BuildPaneHeaderStrip(_leftHeader, _leftEncodingBadge),
                _leftEditor!
            }
        });
        var minePane = UiKit.MakeSectionBorder(new DockPanel
        {
            Children =
            {
                BuildPaneHeaderStrip(_rightHeader, _rightEncodingBadge),
                _rightEditor!
            }
        });
        Grid.SetColumn(minePane, 2);

        var upperTwoWayGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,6,*"),
            Children =
            {
                theirsPane,
                new GridSplitter { Width = 6, ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent, [Grid.ColumnProperty] = 1 },
                minePane
            }
        };

        _mergedHeaderTitleTb = MakeThemedTextBlock(_baseMergedHeaderTitle, fontSize: 12.5, weight: FontWeight.SemiBold);
        _mergedHeaderStrip = BuildPaneHeaderStrip(_mergedHeaderTitleTb, _mergedEncodingBadge);
        var mergedPane = UiKit.MakeSectionBorder(new DockPanel
        {
            Children =
            {
                _mergedHeaderStrip,
                _mergedPreviewEditor!
            }
        });
        Grid.SetRow(mergedPane, 2);

        var threePaneSplit = new Grid
        {
            RowDefinitions = new RowDefinitions("*,6,*"),
            Children =
            {
                upperTwoWayGrid,
                new GridSplitter { Height = 6, ResizeDirection = GridResizeDirection.Rows, Background = Brushes.Transparent, [Grid.RowProperty] = 1 },
                mergedPane
            }
        };

        var centerWithLocator = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,6,*"),
            Children =
            {
                _locatorBar,
                new Border { Child = threePaneSplit, [Grid.ColumnProperty] = 2 }
            }
        };

        var bottomBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            Margin = new Thickness(0, 8, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                _mergeConflictSummaryText,
                new Border { Margin = new Thickness(8, 0), Child = _statusCaretPos, [Grid.ColumnProperty] = 1 },
                new Border { Margin = new Thickness(4, 0), Child = cancelBtn, [Grid.ColumnProperty] = 2 },
                new Border { Margin = new Thickness(6, 0, 0, 0), Child = saveResolveBtn, [Grid.ColumnProperty] = 3 }
            }
        };
        DockPanel.SetDock(bottomBar, Dock.Bottom);

        return new DockPanel
        {
            Margin = new Thickness(10, 8, 10, 8),
            Children =
            {
                topToolbar,
                bottomBar,
                centerWithLocator
            }
        };
    }

    private void LoadThreeWayConflictData()
    {
        var sw = Stopwatch.StartNew();
        _mergeChunks.Clear();

        bool hasThreeFiles = _conflictItem is not null &&
                             !string.IsNullOrEmpty(_conflictItem.BaseFile) && File.Exists(_conflictItem.BaseFile) &&
                             !string.IsNullOrEmpty(_conflictItem.TheirsFile) && File.Exists(_conflictItem.TheirsFile) &&
                             !string.IsNullOrEmpty(_conflictItem.MineFile) && File.Exists(_conflictItem.MineFile);

        if (hasThreeFiles && _conflictItem is not null)
        {
            var (bTxt, _) = DiffMergeEngine.ReadFileWithMetadata(_conflictItem.BaseFile!);
            var (tTxt, tProf) = DiffMergeEngine.ReadFileWithMetadata(_conflictItem.TheirsFile!);
            var (mTxt, mProf) = DiffMergeEngine.ReadFileWithMetadata(_conflictItem.MineFile!);

            _baseRaw = bTxt;
            _theirsRaw = tTxt;
            _mineRaw = mTxt;
            _leftProfile = tProf;
            _rightProfile = mProf;

            var chunks = DiffMergeEngine.ComputeThreeWayMerge(_baseRaw, _theirsRaw, _mineRaw);
            _mergeChunks.AddRange(chunks);
        }
        else if (!string.IsNullOrEmpty(_mergeTargetFilePath) && File.Exists(_mergeTargetFilePath))
        {
            var (wcTxt, wcProf) = DiffMergeEngine.ReadFileWithMetadata(_mergeTargetFilePath);
            _rightProfile = wcProf;
            _leftProfile = wcProf;

            var chunks = DiffMergeEngine.ParseWorkingCopyConflictMarkers(wcTxt);
            _mergeChunks.AddRange(chunks);

            _theirsRaw = string.Join("\n", chunks.SelectMany(c => c.IsConflict ? c.TheirsLines : c.CommonOrAutoMergedLines));
            _mineRaw = string.Join("\n", chunks.SelectMany(c => c.IsConflict ? c.MineLines : c.CommonOrAutoMergedLines));
        }

        _leftEncodingBadge.Text = $"{_leftProfile.DisplayName} · {_leftProfile.LineEndingLabel}";
        _rightEncodingBadge.Text = $"{_rightProfile.DisplayName} · {_rightProfile.LineEndingLabel}";
        _mergedEncodingBadge.Text = $"{_rightProfile.DisplayName} · {_rightProfile.LineEndingLabel}";

        // Populate upper Theirs vs Mine synchronized comparison panes
        var (tmRows, _) = DiffMergeEngine.ComputeAlignedDiffWithHunks(_theirsRaw, _mineRaw);
        if (_leftEditor is not null && _rightEditor is not null)
        {
            _leftEditor.Text = string.Join("\n", tmRows.Select(r => r.LeftText));
            _rightEditor.Text = string.Join("\n", tmRows.Select(r => r.RightText));
            _leftBgRenderer?.UpdateDiffRows(tmRows);
            _rightBgRenderer?.UpdateDiffRows(tmRows);
            _leftGutter?.UpdateRows(tmRows);
            _rightGutter?.UpdateRows(tmRows);
            _leftEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
            _rightEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        }

        RebuildMergePreviewAndIndex();
        _savedMergedBaseline = _mergedPreviewEditor?.Text ?? string.Empty;
        RefreshDirtyIndicator();
        sw.Stop();
        _lastLoadMs = sw.ElapsedMilliseconds;

        if (_conflictChunkIndices.Count > 0)
        {
            _activeConflictListPos = 0;
            ScrollToActiveConflict();
        }
        UpdateMergeSummaryFooter();
    }

    private void RebuildMergePreviewAndIndex()
    {
        _conflictChunkIndices.Clear();
        _chunkMergedStartLines.Clear();

        var lines = new List<string>();
        var locatorMarkers = new List<(int LineIndex, bool IsUnresolved)>();

        for (int i = 0; i < _mergeChunks.Count; i++)
        {
            var c = _mergeChunks[i];
            int startLine0 = lines.Count;
            _chunkMergedStartLines.Add(startLine0 + 1);

            var resolvedLines = c.GetResolvedLines().ToList();
            lines.AddRange(resolvedLines);

            if (c.IsConflict)
            {
                _conflictChunkIndices.Add(i);
                locatorMarkers.Add((startLine0, c.IsUnresolvedConflict));
            }
        }

        if (_mergedPreviewEditor is not null)
        {
            SetEditorTextProgrammatically(_mergedPreviewEditor, string.Join("\n", lines));
            _mergedPreviewEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        }

        _locatorBar.UpdateMergeConflicts(Math.Max(1, lines.Count), locatorMarkers);
        RefreshDirtyIndicator();
    }

    private void PushMergeUndo()
    {
        _mergeUndoStack.Push(new MergeUndoSnapshot(
            _mergeChunks.Select(c => c.Choice).ToList(),
            _mergedPreviewEditor?.Text ?? string.Empty,
            _activeConflictListPos));
        _mergeRedoStack.Clear();
    }

    private void PerformMergeUndo()
    {
        if (_mergeUndoStack.Count == 0 || _mergedPreviewEditor is null) return;
        _mergeRedoStack.Push(new MergeUndoSnapshot(
            _mergeChunks.Select(c => c.Choice).ToList(),
            _mergedPreviewEditor.Text ?? string.Empty,
            _activeConflictListPos));

        var snap = _mergeUndoStack.Pop();
        for (int i = 0; i < Math.Min(_mergeChunks.Count, snap.Choices.Count); i++)
            _mergeChunks[i].Choice = snap.Choices[i];
        _activeConflictListPos = snap.SelectedConflictIdx;
        SetEditorTextProgrammatically(_mergedPreviewEditor, snap.PreviewText);
        RefreshDirtyIndicator();
        UpdateMergeSummaryFooter();
    }

    private void PerformMergeRedo()
    {
        if (_mergeRedoStack.Count == 0 || _mergedPreviewEditor is null) return;
        _mergeUndoStack.Push(new MergeUndoSnapshot(
            _mergeChunks.Select(c => c.Choice).ToList(),
            _mergedPreviewEditor.Text ?? string.Empty,
            _activeConflictListPos));

        var snap = _mergeRedoStack.Pop();
        for (int i = 0; i < Math.Min(_mergeChunks.Count, snap.Choices.Count); i++)
            _mergeChunks[i].Choice = snap.Choices[i];
        _activeConflictListPos = snap.SelectedConflictIdx;
        SetEditorTextProgrammatically(_mergedPreviewEditor, snap.PreviewText);
        RefreshDirtyIndicator();
        UpdateMergeSummaryFooter();
    }

    private void JumpRelativeConflict(int delta)
    {
        if (_conflictChunkIndices.Count == 0) return;
        _activeConflictListPos = _activeConflictListPos < 0
            ? 0
            : (_activeConflictListPos + delta + _conflictChunkIndices.Count) % _conflictChunkIndices.Count;
        ScrollToActiveConflict();
        UpdateMergeSummaryFooter();
    }

    private void ScrollToActiveConflict()
    {
        if (_activeConflictListPos < 0 || _activeConflictListPos >= _conflictChunkIndices.Count || _mergedPreviewEditor is null)
            return;
        int chunkIdx = _conflictChunkIndices[_activeConflictListPos];
        if (chunkIdx >= 0 && chunkIdx < _chunkMergedStartLines.Count)
        {
            int line = _chunkMergedStartLines[chunkIdx];
            _mergedPreviewEditor.ScrollTo(line, 1);
            _mergedPreviewEditor.TextArea.Caret.Line = Math.Min(line, Math.Max(1, _mergedPreviewEditor.Document.LineCount));
        }
    }

    private void ApplyActiveConflictChoice(MergeChunkChoice choice)
    {
        if (_conflictChunkIndices.Count == 0) return;
        if (_activeConflictListPos < 0) _activeConflictListPos = 0;

        PushMergeUndo();
        int chunkIdx = _conflictChunkIndices[_activeConflictListPos];
        _mergeChunks[chunkIdx].Choice = choice;
        RebuildMergePreviewAndIndex();

        // Automatically advance to the next unresolved conflict if any remain
        int nextUnresolved = _conflictChunkIndices.FindIndex(ci => _mergeChunks[ci].IsUnresolvedConflict);
        if (nextUnresolved >= 0)
            _activeConflictListPos = nextUnresolved;

        ScrollToActiveConflict();
        UpdateMergeSummaryFooter();
    }

    private void ApplyAllConflictsChoice(MergeChunkChoice choice)
    {
        if (_conflictChunkIndices.Count == 0) return;
        PushMergeUndo();
        foreach (int ci in _conflictChunkIndices)
            _mergeChunks[ci].Choice = choice;
        RebuildMergePreviewAndIndex();
        UpdateMergeSummaryFooter();
    }

    private void UpdateMergeSummaryFooter()
    {
        if (_mergeConflictSummaryText is null) return;
        int totalConflicts = _conflictChunkIndices.Count;
        int unresolved = _conflictChunkIndices.Count(ci => _mergeChunks[ci].IsUnresolvedConflict);
        string curLabel = totalConflicts > 0 ? $"当前焦点 #{Math.Max(1, _activeConflictListPos + 1)}/{totalConflicts}" : "无冲突块";

        _mergeConflictSummaryText.Text = unresolved > 0
            ? $"⚡ 剩余 {unresolved} 处未解决冲突（共 {totalConflicts} 处 · {curLabel}） | 编码: {_rightProfile.DisplayName} · {_rightProfile.LineEndingLabel}"
            : $"✓ 全部 {totalConflicts} 处冲突块均已选定决策，可微调后保存并标记为已解决 | 编码: {_rightProfile.DisplayName} · {_rightProfile.LineEndingLabel}";
    }

    private async Task<bool> SaveAndResolveThreeWayMergeCoreAsync()
    {
        if (string.IsNullOrEmpty(_mergeTargetFilePath) || _mergedPreviewEditor is null) return false;
        var mergedText = _mergedPreviewEditor.Text ?? string.Empty;
        if (mergedText.Contains("<<<<<<<", StringComparison.Ordinal))
        {
            await UiKit.ShowInfoAsync(this, "仍有未解决冲突标记", "合并输出中仍包含 <<<<<<< 冲突标记，请先使用上方采纳按钮解决冲突或手动编辑清除冲突标记后再保存。");
            return false;
        }

        await DiffMergeEngine.WriteFilePreservingProfileAsync(_mergeTargetFilePath, mergedText, _rightProfile);
        _savedMergedBaseline = mergedText;
        RefreshDirtyIndicator();
        if (_conflictItem is not null)
        {
            await AppRuntime.Instance.Svn.ResolveConflictAsync(_conflictItem, ConflictResolutionAccept.Working);
        }
        ConflictResolved?.Invoke();
        return true;
    }

    private async Task SaveAndResolveThreeWayMergeAsync()
    {
        if (await SaveAndResolveThreeWayMergeCoreAsync())
        {
            _forceCloseConfirmed = true;
            Close();
        }
    }

    private static TextBlock MakeThemedTextBlock(string text = "", double fontSize = 12, FontWeight? weight = null, bool muted = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight ?? FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(muted ? "MutedTextBrush" : "PrimaryTextBrush");
        return tb;
    }

    private static TextBlock MakeMonospaceLineDiffBlock()
    {
        var tb = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("PrimaryTextBrush");
        return tb;
    }
}
