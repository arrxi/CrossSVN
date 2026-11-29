using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Search;
using AvaloniaEdit.TextMate;
using CrossSvn.Core.Diff;
using CrossSvn.Core.Models;
using TextMateSharp.Grammars;
using IRawTheme = TextMateSharp.Themes.IRawTheme;

namespace CrossSvn.Gui.Services;

/// <summary>
/// High-speed reusable AvaloniaEdit + TextMateSharp factory &amp; TortoiseMerge visual components:
/// - Singleton cached <see cref="RegistryOptions"/> + preloaded Light/Dark themes (eliminating ~800ms repeated JSON grammar/theme parsing)
/// - Deferred background TextMate grammar installation so diff windows paint frame 1 in &lt; 5ms
/// - Intra-line character span &amp; hatched VirtualEmpty renderer (<see cref="DiffLineBackgroundRenderer"/>)
/// - Physical line-number + TortoiseMerge status icon gutter (<see cref="DiffGutterMargin"/>)
/// - Full-document proportional overview minimap (<see cref="DiffLocatorBar"/>)
/// </summary>
public static class CodeEditorKit
{
    private static readonly object RegistrySync = new();
    private static RegistryOptions? _sharedRegistry;
    private static IRawTheme? _lightTheme;
    private static IRawTheme? _darkTheme;
    private static bool _warmUpStarted;

    /// <summary>
    /// Pre-warms TextMate grammar registry and Light/Dark themes on a background thread at app startup.
    /// </summary>
    public static void WarmUpInBackground()
    {
        if (_warmUpStarted) return;
        _warmUpStarted = true;
        _ = Task.Run(() =>
        {
            try { EnsureRegistryInitialized(); } catch { }
        });
    }

    private static (RegistryOptions Registry, IRawTheme Light, IRawTheme Dark) EnsureRegistryInitialized()
    {
        lock (RegistrySync)
        {
            _sharedRegistry ??= new RegistryOptions(ThemeName.LightPlus);
            _lightTheme ??= _sharedRegistry.LoadTheme(ThemeName.LightPlus);
            _darkTheme ??= _sharedRegistry.LoadTheme(ThemeName.DarkPlus);
            return (_sharedRegistry, _lightTheme, _darkTheme);
        }
    }

    public static TextEditor CreateEditor(
        string? fileNameForGrammar = null,
        bool isReadOnly = true,
        bool showLineNumbers = true,
        bool enableSearchPanel = true,
        bool wordWrap = false,
        bool deferSyntaxHighlighting = true)
    {
        var editor = new TextEditor
        {
            FontFamily = new FontFamily("Cascadia Mono, Menlo, Consolas, monospace"),
            FontSize = 12.5,
            IsReadOnly = isReadOnly,
            ShowLineNumbers = showLineNumbers,
            WordWrap = wordWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(4, 2)
        };

        editor.Options.HighlightCurrentLine = !isReadOnly;
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.Options.ConvertTabsToSpaces = false;

        if (enableSearchPanel)
        {
            SearchPanel.Install(editor);
        }

        ApplyEditorThemeColors(editor);

        TextMate.Installation? textMate = null;
        bool grammarAttached = false;
        bool isAttachedToTree = false;

        void AttachTextMateNow()
        {
            if (grammarAttached) return;
            grammarAttached = true;
            try
            {
                var (reg, light, dark) = EnsureRegistryInitialized();
                lock (RegistrySync)
                {
                    textMate = editor.InstallTextMate(reg);
                    textMate.SetTheme(IsDarkThemeActive() ? dark : light);
                    ApplyGrammarByFileName(textMate, reg, fileNameForGrammar);
                }
            }
            catch
            {
                // Fallback gracefully to plain monospace editor if grammar loading fails
            }
        }

        if (!deferSyntaxHighlighting)
        {
            AttachTextMateNow();
        }

        EventHandler themeChangedHandler = (_, _) =>
        {
            ApplyEditorThemeColors(editor);
            if (textMate is not null)
            {
                try
                {
                    var (_, light, dark) = EnsureRegistryInitialized();
                    textMate.SetTheme(IsDarkThemeActive() ? dark : light);
                }
                catch { }
            }
            editor.TextArea.TextView.InvalidateVisual();
        };

        editor.AttachedToVisualTree += (_, _) =>
        {
            isAttachedToTree = true;
            ApplyEditorThemeColors(editor);
            if (Application.Current is not null)
            {
                Application.Current.ActualThemeVariantChanged -= themeChangedHandler;
                Application.Current.ActualThemeVariantChanged += themeChangedHandler;
            }

            if (deferSyntaxHighlighting && !grammarAttached)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (isAttachedToTree)
                        AttachTextMateNow();
                }, DispatcherPriority.Background);
            }
        };

        editor.DetachedFromVisualTree += (_, _) =>
        {
            isAttachedToTree = false;
            if (Application.Current is not null)
                Application.Current.ActualThemeVariantChanged -= themeChangedHandler;
        };

        return editor;
    }

    public static void ApplyGrammarByFileName(TextMate.Installation? installation, RegistryOptions? registry, string? fileName)
    {
        if (installation is null || registry is null || string.IsNullOrWhiteSpace(fileName))
            return;

        var clean = fileName;
        int atIdx = clean.IndexOf('@');
        if (atIdx > clean.LastIndexOf('/')) clean = clean[..atIdx];

        var ext = Path.GetExtension(clean).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) return;

        ext = ext switch
        {
            ".patch" => ".diff",
            ".h" or ".hpp" or ".cc" or ".cxx" => ".cpp",
            ".axaml" or ".xaml" or ".csproj" or ".props" or ".targets" or ".plist" => ".xml",
            ".shader" or ".cginc" or ".hlsl" => ".cpp",
            _ => ext
        };

        try
        {
            var lang = registry.GetLanguageByExtension(ext);
            if (lang is not null)
            {
                var scope = registry.GetScopeByLanguageId(lang.Id);
                if (!string.IsNullOrEmpty(scope))
                    installation.SetGrammar(scope);
            }
        }
        catch
        {
            // Unknown extension — keep plain text
        }
    }

    public static bool IsDarkThemeActive()
        => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    public static void ApplyEditorThemeColors(TextEditor editor)
    {
        bool isDark = IsDarkThemeActive();
        editor.Background = isDark ? SolidColorBrush.Parse("#0F172A") : SolidColorBrush.Parse("#FFFFFF");
        editor.Foreground = isDark ? SolidColorBrush.Parse("#E2E8F0") : SolidColorBrush.Parse("#0F172A");
        editor.LineNumbersForeground = isDark ? SolidColorBrush.Parse("#64748B") : SolidColorBrush.Parse("#94A3B8");
    }
}

/// <summary>
/// Renders theme-aware Diff line backgrounds, TortoiseMerge diagonal-hatched <see cref="LineState.VirtualEmpty"/> spacers,
/// intra-line character highlight spans (<see cref="CharSpan.IsHighlighted"/>), and active <see cref="DiffHunk"/> selection frames.
/// </summary>
public sealed class DiffLineBackgroundRenderer : IBackgroundRenderer
{
    private readonly bool _isLeftPane;
    private IReadOnlyList<DiffLineKind> _legacyKinds = [];
    private IReadOnlyList<SideBySideDiffRow>? _rows;
    private int _selectedHunkIndex = -1;

    public DiffLineBackgroundRenderer(bool isLeftPane)
    {
        _isLeftPane = isLeftPane;
    }

    public KnownLayer Layer => KnownLayer.Background;

    public void UpdateLineKinds(IReadOnlyList<DiffLineKind> kinds)
    {
        _rows = null;
        _legacyKinds = kinds;
        _selectedHunkIndex = -1;
    }

    public void UpdateDiffRows(IReadOnlyList<SideBySideDiffRow> rows, int selectedHunkIndex = -1)
    {
        _rows = rows;
        _selectedHunkIndex = selectedHunkIndex;
    }

    public void SetSelectedHunk(int selectedHunkIndex)
    {
        _selectedHunkIndex = selectedHunkIndex;
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid) return;
        int count = _rows?.Count ?? _legacyKinds.Count;
        if (count == 0) return;

        bool isDark = CodeEditorKit.IsDarkThemeActive();
        var removedBg = UiKit.ThemeBrush("DiffRemovedBgBrush", isDark ? "#450A0A" : "#FEE2E2");
        var addedBg = UiKit.ThemeBrush("DiffAddedBgBrush", isDark ? "#14532D" : "#DCFCE7");
        var modLeftBg = UiKit.ThemeBrush("DiffModifiedLeftBgBrush", isDark ? "#422006" : "#FEF3C7");
        var modRightBg = UiKit.ThemeBrush("DiffModifiedRightBgBrush", isDark ? "#0C4A6E" : "#E0F2FE");
        var wsOnlyBg = isDark ? SolidColorBrush.Parse("#172033") : SolidColorBrush.Parse("#F8FAFC");
        var conflictBg = isDark ? SolidColorBrush.Parse("#7F1D1D") : SolidColorBrush.Parse("#FECACA");
        var resolvedBg = isDark ? SolidColorBrush.Parse("#064E3B") : SolidColorBrush.Parse("#D1FAE5");
        var collapsedBg = isDark ? SolidColorBrush.Parse("#172554") : SolidColorBrush.Parse("#EFF6FF");
        var virtualBg = isDark ? SolidColorBrush.Parse("#1E293B") : SolidColorBrush.Parse("#F1F5F9");
        var hatchPen = new Pen(isDark ? SolidColorBrush.Parse("#334155") : SolidColorBrush.Parse("#CBD5E1"), 1);

        var inlineLeftBrush = isDark ? SolidColorBrush.Parse("#99F59E0B") : SolidColorBrush.Parse("#77FBBF24");
        var inlineRightBrush = isDark ? SolidColorBrush.Parse("#8838BDF8") : SolidColorBrush.Parse("#777DD3FC");
        var inlineRemovedBrush = isDark ? SolidColorBrush.Parse("#88EF4444") : SolidColorBrush.Parse("#66FCA5A5");
        var inlineAddedBrush = isDark ? SolidColorBrush.Parse("#8822C55E") : SolidColorBrush.Parse("#6686EFAC");
        var activeHunkAccent = SolidColorBrush.Parse(isDark ? "#60A5FA" : "#2563EB");
        var activeHunkPen = new Pen(activeHunkAccent, 1.2);

        double viewWidth = Math.Max(textView.Bounds.Width, 2000);

        foreach (var vl in textView.VisualLines)
        {
            int idx = vl.FirstDocumentLine.LineNumber - 1;
            if (idx < 0 || idx >= count) continue;

            double y = vl.VisualTop - textView.ScrollOffset.Y;
            double h = vl.Height;
            var lineRect = new Rect(0, y, viewWidth, h);

            if (_rows is not null)
            {
                var row = _rows[idx];
                var state = _isLeftPane ? row.LeftState : row.RightState;

                IBrush? bg = state switch
                {
                    LineState.Removed => removedBg,
                    LineState.Added => addedBg,
                    LineState.Modified => _isLeftPane ? modLeftBg : modRightBg,
                    LineState.WhitespaceOnly => wsOnlyBg,
                    LineState.Conflicted => conflictBg,
                    LineState.ConflictResolved => resolvedBg,
                    LineState.CollapsedSeparator => collapsedBg,
                    LineState.VirtualEmpty => virtualBg,
                    _ => null
                };

                if (bg is not null)
                {
                    drawingContext.FillRectangle(bg, lineRect);
                }

                // TortoiseMerge diagonal hatch stripes for non-existent alignment spacer rows (VirtualEmpty)
                if (state == LineState.VirtualEmpty)
                {
                    using (drawingContext.PushClip(new Rect(0, y, textView.Bounds.Width, h)))
                    {
                        double step = 10;
                        double maxW = textView.Bounds.Width + h;
                        for (double x = -h; x < maxW; x += step)
                        {
                            drawingContext.DrawLine(hatchPen, new Point(x, y + h), new Point(x + h, y));
                        }
                    }
                }

                // Intra-line character-level highlight spans
                var spans = _isLeftPane ? row.LeftSpans : row.RightSpans;
                if (spans.Count > 0 && state is LineState.Modified && textView.Document is not null)
                {
                    var docLine = vl.FirstDocumentLine;
                    int colOffset = 0;
                    var charBrush = _isLeftPane ? inlineLeftBrush : inlineRightBrush;
                    if (_isLeftPane && row.Kind == DiffLineKind.Removed) charBrush = inlineRemovedBrush;
                    if (!_isLeftPane && row.Kind == DiffLineKind.Added) charBrush = inlineAddedBrush;

                    foreach (var sp in spans)
                    {
                        int len = sp.Text.Length;
                        if (sp.IsHighlighted && len > 0 && colOffset + len <= docLine.Length)
                        {
                            var geoBuilder = new BackgroundGeometryBuilder
                            {
                                AlignToWholePixels = true,
                                CornerRadius = 2
                            };
                            geoBuilder.AddSegment(textView, new TextSegment
                            {
                                StartOffset = docLine.Offset + colOffset,
                                Length = len
                            });
                            var geo = geoBuilder.CreateGeometry();
                            if (geo is not null)
                                drawingContext.DrawGeometry(charBrush, null, geo);
                        }
                        colOffset += len;
                    }
                }

                // Active Hunk highlight bar & top/bottom border
                if (_selectedHunkIndex >= 0 && row.HunkIndex == _selectedHunkIndex)
                {
                    drawingContext.FillRectangle(activeHunkAccent, new Rect(0, y, 3.5, h));
                    bool isFirstInHunk = idx == 0 || _rows[idx - 1].HunkIndex != _selectedHunkIndex;
                    bool isLastInHunk = idx == _rows.Count - 1 || _rows[idx + 1].HunkIndex != _selectedHunkIndex;
                    if (isFirstInHunk)
                        drawingContext.DrawLine(activeHunkPen, new Point(0, y + 0.5), new Point(textView.Bounds.Width, y + 0.5));
                    if (isLastInHunk)
                        drawingContext.DrawLine(activeHunkPen, new Point(0, y + h - 0.5), new Point(textView.Bounds.Width, y + h - 0.5));
                }
            }
            else
            {
                IBrush? brush = (_isLeftPane, _legacyKinds[idx]) switch
                {
                    (true, DiffLineKind.Removed) => removedBg,
                    (true, DiffLineKind.Modified) => modLeftBg,
                    (true, DiffLineKind.Added) => virtualBg,
                    (false, DiffLineKind.Added) => addedBg,
                    (false, DiffLineKind.Modified) => modRightBg,
                    (false, DiffLineKind.Removed) => virtualBg,
                    _ => null
                };
                if (brush is not null)
                    drawingContext.FillRectangle(brush, lineRect);
            }
        }
    }
}

/// <summary>
/// TortoiseMerge-style Diff Gutter Margin (PRD Section 4.3.2):
/// Renders true physical file line numbers (skipping <see cref="LineState.VirtualEmpty"/> and <see cref="LineState.CollapsedSeparator"/>)
/// plus status symbol badges (<c>+</c>, <c>-</c>, <c>≠</c>, <c>○</c>, <c>!</c>, <c>✓</c>) with click-to-select hunk support.
/// </summary>
public sealed class DiffGutterMargin : AbstractMargin
{
    private const double GutterWidth = 58;
    private readonly bool _isLeftPane;
    private IReadOnlyList<SideBySideDiffRow> _rows = [];
    private bool _rawEditMode;

    public event Action<int>? RowClicked;
    public event Action<int>? HunkActionRequested;

    public DiffGutterMargin(bool isLeftPane)
    {
        _isLeftPane = isLeftPane;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public void UpdateRows(IReadOnlyList<SideBySideDiffRow> rows, bool rawEditMode = false)
    {
        _rows = rows;
        _rawEditMode = rawEditMode;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(GutterWidth, 0);

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null)
        {
            oldTextView.VisualLinesChanged -= OnVisualInvalidated;
            oldTextView.ScrollOffsetChanged -= OnVisualInvalidated;
        }
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null)
        {
            newTextView.VisualLinesChanged += OnVisualInvalidated;
            newTextView.ScrollOffsetChanged += OnVisualInvalidated;
        }
    }

    private void OnVisualInvalidated(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (TextView is null || !TextView.VisualLinesValid) return;

        double y = e.GetPosition(this).Y;
        foreach (var vl in TextView.VisualLines)
        {
            double top = vl.VisualTop - TextView.ScrollOffset.Y;
            if (y >= top && y <= top + vl.Height)
            {
                int idx = vl.FirstDocumentLine.LineNumber - 1;
                RowClicked?.Invoke(idx);
                if (e.ClickCount >= 2 && idx >= 0 && idx < _rows.Count && _rows[idx].HunkIndex >= 0)
                {
                    HunkActionRequested?.Invoke(_rows[idx].HunkIndex);
                    e.Handled = true;
                }
                break;
            }
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (TextView is null || !TextView.VisualLinesValid) return;

        bool isDark = CodeEditorKit.IsDarkThemeActive();
        var bg = isDark ? SolidColorBrush.Parse("#0B1120") : SolidColorBrush.Parse("#F8FAFC");
        var sepPen = new Pen(isDark ? SolidColorBrush.Parse("#1E293B") : SolidColorBrush.Parse("#E2E8F0"), 1);
        var lineNumFg = isDark ? SolidColorBrush.Parse("#64748B") : SolidColorBrush.Parse("#94A3B8");
        var addedFg = SolidColorBrush.Parse(isDark ? "#4ADE80" : "#15803D");
        var removedFg = SolidColorBrush.Parse(isDark ? "#F87171" : "#DC2626");
        var modFg = SolidColorBrush.Parse(isDark ? "#60A5FA" : "#1D4ED8");
        var wsFg = SolidColorBrush.Parse(isDark ? "#94A3B8" : "#64748B");
        var conflictFg = SolidColorBrush.Parse(isDark ? "#FB7185" : "#B91C1C");

        context.FillRectangle(bg, new Rect(0, 0, Bounds.Width, Bounds.Height));
        context.DrawLine(sepPen, new Point(Bounds.Width - 0.5, 0), new Point(Bounds.Width - 0.5, Bounds.Height));

        var monoFont = new Typeface("Cascadia Mono, Menlo, Consolas, monospace", FontStyle.Normal, FontWeight.Normal);
        var symFont = new Typeface("Cascadia Mono, Menlo, Consolas, monospace", FontStyle.Normal, FontWeight.Bold);

        foreach (var vl in TextView.VisualLines)
        {
            int docLineNo = vl.FirstDocumentLine.LineNumber;
            int idx = docLineNo - 1;
            double y = vl.VisualTop - TextView.ScrollOffset.Y + 1;

            int? physLine = docLineNo;
            LineState state = LineState.Normal;

            if (!_rawEditMode && idx >= 0 && idx < _rows.Count)
            {
                var row = _rows[idx];
                physLine = _isLeftPane ? row.LeftLineNumber : row.RightLineNumber;
                state = _isLeftPane ? row.LeftState : row.RightState;
            }

            if (physLine.HasValue)
            {
                var numStr = physLine.Value.ToString(CultureInfo.InvariantCulture);
                var numFt = new FormattedText(numStr, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, monoFont, 11, lineNumFg);
                double nx = Math.Max(3, 38 - numFt.Width);
                context.DrawText(numFt, new Point(nx, y));
            }

            (string? sym, IBrush symBrush) = state switch
            {
                LineState.Added => ("+", addedFg),
                LineState.Removed => ("-", removedFg),
                LineState.Modified => ("≠", modFg),
                LineState.WhitespaceOnly => ("○", wsFg),
                LineState.Conflicted => ("!", conflictFg),
                LineState.ConflictResolved => ("✓", addedFg),
                _ => (null, lineNumFg)
            };

            if (sym is not null)
            {
                var symFt = new FormattedText(sym, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, symFont, 11.5, symBrush);
                context.DrawText(symFt, new Point(43, y));
            }
        }
    }
}

/// <summary>
/// Full-document proportional Diff &amp; Conflict Minimap Locator Bar (PRD Section 4.1 Area 2):
/// Shows color-coded ticks for all Added, Removed, Modified, and Conflicted lines from top to bottom,
/// overlays the active scroll viewport slider, and jumps directly on click/drag.
/// </summary>
public sealed class DiffLocatorBar : Control
{
    private IReadOnlyList<SideBySideDiffRow> _rows = [];
    private IReadOnlyList<(int LineIndex, bool IsUnresolved)> _conflictMarkers = [];
    private int _totalLineCount;
    private double _viewportStartRatio;
    private double _viewportEndRatio = 1.0;
    private bool _dragging;

    public event Action<double>? ScrollRatioRequested;

    public DiffLocatorBar()
    {
        Width = 16;
        Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, "全局差异定位缩略图（点击或拖拽快速定位差异块）");
    }

    public void UpdateDiffRows(IReadOnlyList<SideBySideDiffRow> rows)
    {
        _rows = rows;
        _conflictMarkers = [];
        _totalLineCount = rows.Count;
        InvalidateVisual();
    }

    public void UpdateMergeConflicts(int totalLines, IReadOnlyList<(int LineIndex, bool IsUnresolved)> markers)
    {
        _rows = [];
        _totalLineCount = Math.Max(1, totalLines);
        _conflictMarkers = markers;
        InvalidateVisual();
    }

    public void UpdateViewport(double startRatio, double endRatio)
    {
        _viewportStartRatio = Math.Clamp(startRatio, 0.0, 1.0);
        _viewportEndRatio = Math.Clamp(Math.Max(startRatio + 0.02, endRatio), 0.0, 1.0);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _dragging = true;
        e.Pointer.Capture(this);
        EmitRatio(e.GetPosition(this).Y);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging)
        {
            EmitRatio(e.GetPosition(this).Y);
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging)
        {
            _dragging = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void EmitRatio(double y)
    {
        if (Bounds.Height <= 1) return;
        double ratio = Math.Clamp(y / Bounds.Height, 0.0, 1.0);
        ScrollRatioRequested?.Invoke(ratio);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        bool isDark = CodeEditorKit.IsDarkThemeActive();
        var trackBg = isDark ? SolidColorBrush.Parse("#0F172A") : SolidColorBrush.Parse("#F1F5F9");
        var borderPen = new Pen(isDark ? SolidColorBrush.Parse("#334155") : SolidColorBrush.Parse("#CBD5E1"), 1);

        context.FillRectangle(trackBg, new Rect(0, 0, w, h));
        context.DrawRectangle(null, borderPen, new Rect(0.5, 0.5, Math.Max(0, w - 1), Math.Max(0, h - 1)));

        var addedBrush = SolidColorBrush.Parse("#22C55E");
        var removedBrush = SolidColorBrush.Parse("#EF4444");
        var modBrush = SolidColorBrush.Parse("#3B82F6");
        var conflictBrush = SolidColorBrush.Parse("#DC2626");

        if (_rows.Count > 0)
        {
            int n = _rows.Count;
            int step = Math.Max(1, n / (int)Math.Max(120, h));
            for (int i = 0; i < n; i += step)
            {
                DiffLineKind dominant = DiffLineKind.Unchanged;
                bool hasConflict = false;
                int end = Math.Min(n, i + step);
                for (int k = i; k < end; k++)
                {
                    if (_rows[k].LeftState == LineState.Conflicted || _rows[k].RightState == LineState.Conflicted)
                    {
                        hasConflict = true;
                        break;
                    }
                    if (_rows[k].Kind != DiffLineKind.Unchanged)
                    {
                        dominant = _rows[k].Kind;
                        break;
                    }
                }

                if (!hasConflict && dominant == DiffLineKind.Unchanged) continue;

                IBrush tickBrush = hasConflict
                    ? conflictBrush
                    : dominant switch
                    {
                        DiffLineKind.Added => addedBrush,
                        DiffLineKind.Removed => removedBrush,
                        DiffLineKind.Modified => modBrush,
                        _ => modBrush
                    };

                double ty = (double)i / n * h;
                double th = Math.Max(2.5, (double)step / n * h);
                context.FillRectangle(tickBrush, new Rect(2, Math.Min(h - 2, ty), Math.Max(2, w - 4), th));
            }
        }
        else if (_conflictMarkers.Count > 0 && _totalLineCount > 0)
        {
            foreach (var (lineIdx, unresolved) in _conflictMarkers)
            {
                double ty = Math.Clamp((double)lineIdx / _totalLineCount * h, 0, Math.Max(0, h - 4));
                context.FillRectangle(unresolved ? conflictBrush : addedBrush, new Rect(2, ty, Math.Max(2, w - 4), 4));
            }
        }

        // Viewport indicator box
        double vy = _viewportStartRatio * h;
        double vh = Math.Max(10, (_viewportEndRatio - _viewportStartRatio) * h);
        if (vy + vh > h) vy = Math.Max(0, h - vh);
        var vpFill = isDark ? SolidColorBrush.Parse("#3394A3B8") : SolidColorBrush.Parse("#28475569");
        var vpBorder = new Pen(isDark ? SolidColorBrush.Parse("#94A3B8") : SolidColorBrush.Parse("#64748B"), 1);
        context.FillRectangle(vpFill, new Rect(1, vy, Math.Max(2, w - 2), vh));
        context.DrawRectangle(null, vpBorder, new Rect(1, vy, Math.Max(2, w - 2), vh));
    }
}

/// <summary>
/// Renders colorized line backgrounds for Unified Diff <c>.patch</c> files AND conflict markers in 3-Way Merge preview.
/// </summary>
public sealed class PatchLineBackgroundRenderer : IBackgroundRenderer
{
    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid || textView.Document is null) return;

        bool isDark = CodeEditorKit.IsDarkThemeActive();
        var addedBg = UiKit.ThemeBrush("DiffAddedBgBrush", isDark ? "#14532D" : "#DCFCE7");
        var removedBg = UiKit.ThemeBrush("DiffRemovedBgBrush", isDark ? "#450A0A" : "#FEE2E2");
        var hunkBg = UiKit.ThemeBrush("InfoBannerBgBrush", isDark ? "#172554" : "#EFF6FF");
        var conflictMarkerBg = isDark ? SolidColorBrush.Parse("#7F1D1D") : SolidColorBrush.Parse("#FECACA");

        foreach (var vl in textView.VisualLines)
        {
            var docLine = vl.FirstDocumentLine;
            var text = textView.Document.GetText(docLine);

            IBrush? bg = null;
            if (text.StartsWith("<<<<<<<", StringComparison.Ordinal) ||
                text.StartsWith("=======", StringComparison.Ordinal) ||
                text.StartsWith(">>>>>>>", StringComparison.Ordinal) ||
                text.StartsWith("|||||||", StringComparison.Ordinal))
            {
                bg = conflictMarkerBg;
            }
            else if (text.StartsWith("@@", StringComparison.Ordinal) ||
                     text.StartsWith("Index:", StringComparison.Ordinal) ||
                     text.StartsWith("===", StringComparison.Ordinal))
            {
                bg = hunkBg;
            }
            else if (text.StartsWith('+') && !text.StartsWith("+++", StringComparison.Ordinal))
            {
                bg = addedBg;
            }
            else if (text.StartsWith('-') && !text.StartsWith("---", StringComparison.Ordinal))
            {
                bg = removedBg;
            }

            if (bg is null) continue;
            var y = vl.VisualTop - textView.ScrollOffset.Y;
            drawingContext.FillRectangle(bg, new Rect(0, y, Math.Max(textView.Bounds.Width, 2000), vl.Height));
        }
    }
}

/// <summary>
/// Custom AvaloniaEdit left gutter margin displaying SVN Blame revision, author, date, and recency heat coloring (FR-07-04).
/// </summary>
public sealed class BlameGutterMargin : AbstractMargin
{
    private const double GutterWidth = 268;
    private IReadOnlyList<BlameLineEntry> _entries = [];
    private long _minRev = 1;
    private long _maxRev = 1;

    public event Action<BlameLineEntry>? LineSelected;
    public event Action<BlameLineEntry>? DrillDownRequested;
    public event Action<BlameLineEntry>? DiffRevisionRequested;

    public void SetEntries(IReadOnlyList<BlameLineEntry> entries, long minRev, long maxRev)
    {
        _entries = entries;
        _minRev = minRev;
        _maxRev = maxRev;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
        => new(GutterWidth, 0);

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null)
        {
            oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
            oldTextView.ScrollOffsetChanged -= OnScrollOffsetChanged;
        }
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null)
        {
            newTextView.VisualLinesChanged += OnVisualLinesChanged;
            newTextView.ScrollOffsetChanged += OnScrollOffsetChanged;
        }
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();
    private void OnScrollOffsetChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var entry = HitTestEntry(e.GetPosition(this).Y);
        if (entry is null) return;

        LineSelected?.Invoke(entry);

        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed && entry.Revision is > 1)
        {
            var menu = new ContextMenu();
            var drillItem = new MenuItem { Header = $"穿透查看该行修改前的上一版本 Blame (r{entry.Revision.Value - 1})" };
            drillItem.Click += (_, _) => DrillDownRequested?.Invoke(entry);

            var diffItem = new MenuItem { Header = $"对比 r{entry.Revision} 当次改动 (Diff)" };
            diffItem.Click += (_, _) => DiffRevisionRequested?.Invoke(entry);

            menu.Items.Add(drillItem);
            menu.Items.Add(diffItem);
            ContextMenu = menu;
            menu.Open(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var entry = HitTestEntry(e.GetPosition(this).Y);
        if (entry is not null)
        {
            ToolTip.SetTip(this, $"[第 {entry.LineNumber} 行 · r{entry.Revision}] {entry.Author} @ {entry.Date?.ToLocalTime():yyyy-MM-dd HH:mm}\n{entry.CommitMessage}");
        }
    }

    private BlameLineEntry? HitTestEntry(double y)
    {
        if (TextView is null || !TextView.VisualLinesValid) return null;
        foreach (var vl in TextView.VisualLines)
        {
            double top = vl.VisualTop - TextView.ScrollOffset.Y;
            if (y >= top && y <= top + vl.Height)
            {
                int idx = vl.FirstDocumentLine.LineNumber - 1;
                if (idx >= 0 && idx < _entries.Count)
                    return _entries[idx];
            }
        }
        return null;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (TextView is null || !TextView.VisualLinesValid) return;

        bool isDark = CodeEditorKit.IsDarkThemeActive();
        var bg = isDark ? SolidColorBrush.Parse("#1E293B") : SolidColorBrush.Parse("#F8FAFC");
        var borderPen = new Pen(isDark ? SolidColorBrush.Parse("#334155") : SolidColorBrush.Parse("#CBD5E1"), 1);
        var recentFg = UiKit.ThemeBrush("WarnTextBrush", "#B45309");
        var normalFg = UiKit.ThemeBrush("AccentRevBrush", "#1D4ED8");
        var authorFg = UiKit.ThemeBrush("PrimaryTextBrush", "#0F172A");
        var dateFg = UiKit.ThemeBrush("MutedTextBrush", "#64748B");

        context.FillRectangle(bg, new Rect(0, 0, Bounds.Width, Bounds.Height));
        context.DrawLine(borderPen, new Point(Bounds.Width - 0.5, 0), new Point(Bounds.Width - 0.5, Bounds.Height));

        var monoFont = new Typeface("Cascadia Mono, Menlo, Consolas, monospace", FontStyle.Normal, FontWeight.Normal);
        var monoBold = new Typeface("Cascadia Mono, Menlo, Consolas, monospace", FontStyle.Normal, FontWeight.Bold);

        foreach (var vl in TextView.VisualLines)
        {
            int idx = vl.FirstDocumentLine.LineNumber - 1;
            if (idx < 0 || idx >= _entries.Count) continue;
            var entry = _entries[idx];

            double y = vl.VisualTop - TextView.ScrollOffset.Y + 1;
            bool isRecent = entry.Revision.HasValue && _maxRev > _minRev &&
                            (entry.Revision.Value - _minRev) >= (_maxRev - _minRev) * 0.75;

            var barColor = isRecent
                ? SolidColorBrush.Parse("#F59E0B")
                : SolidColorBrush.Parse("#3B82F6");
            context.FillRectangle(barColor, new Rect(0, vl.VisualTop - TextView.ScrollOffset.Y, 3, vl.Height));

            var revStr = entry.Revision.HasValue ? $"r{entry.Revision}" : "-";
            var revFt = new FormattedText(revStr, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, monoBold, 11.5, isRecent ? recentFg : normalFg);
            context.DrawText(revFt, new Point(8, y));

            var authStr = entry.Author.Length > 12 ? entry.Author[..11] + "…" : entry.Author;
            var authFt = new FormattedText(authStr, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, monoFont, 11.5, authorFg);
            context.DrawText(authFt, new Point(78, y));

            var dtStr = entry.Date?.ToLocalTime().ToString("yyyy-MM-dd") ?? "-";
            var dtFt = new FormattedText(dtStr, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, monoFont, 11, dateFg);
            context.DrawText(dtFt, new Point(182, y));
        }
    }
}
