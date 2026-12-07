using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// TortoiseBlame-style Line-by-Line Code Annotation / Blame Viewer:
/// - Far-left revision color overview strip
/// - Left gutter (版本 | 作者) with same-revision deep-blue &amp; same-author sky-blue highlighting, hover log tooltips, and full context menu
/// - Right code area with per-revision pastel background coloring, Ctrl+F Find dialog, and Ctrl+G Go To Line dialog
/// </summary>
public sealed class BlameWindow : Window
{
    private readonly string _pathOrUrl;
    private BlameOptions _options;
    private IReadOnlyList<BlameLineEntry> _entries = [];
    private BlameLineEntry? _selectedEntry;
    private readonly bool _hasPreloadedEntries;

    private readonly TextBlock _pathHeader;
    private readonly TextBlock _statusFooter;
    private readonly TextEditor _codeEditor;
    private readonly BlameGutterMargin _blameGutter;
    private readonly BlameRevisionBackgroundRenderer _revBgRenderer;
    private readonly BlameOverviewBar _overviewBar;

    private string _lastFindQuery = string.Empty;
    private bool _lastFindMatchCase;
    private bool _lastFindSearchUp;

    public int LoadedLineCount => _entries.Count;

    public BlameWindow(string pathOrUrl, string revision = "HEAD")
        : this(pathOrUrl, new BlameOptions(StartRevision: "1", EndRevision: string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision.Trim()), preloadedEntries: null)
    {
    }

    public BlameWindow(string pathOrUrl, BlameOptions options, IReadOnlyList<BlameLineEntry>? preloadedEntries = null)
    {
        _pathOrUrl = pathOrUrl;
        _options = options;
        _hasPreloadedEntries = preloadedEntries is not null;

        UpdateWindowTitle();
        Width = 1140;
        Height = 740;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _pathHeader = new TextBlock
        {
            Text = $"{_pathOrUrl} : {_options.StartRevision}-{_options.EndRevision}",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _statusFooter = new TextBlock
        {
            FontSize = 11.5,
            Foreground = UiKit.ThemeBrush("MutedTextBrush", "#64748B"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = GuiLocalizer.L("blame.window.hint")
        };

        _codeEditor = CodeEditorKit.CreateEditor(pathOrUrl, isReadOnly: true, showLineNumbers: true, enableSearchPanel: false);
        _codeEditor.Options.HighlightCurrentLine = false;

        _blameGutter = new BlameGutterMargin();
        _codeEditor.TextArea.LeftMargins.Insert(0, _blameGutter);

        _revBgRenderer = new BlameRevisionBackgroundRenderer();
        _codeEditor.TextArea.TextView.BackgroundRenderers.Add(_revBgRenderer);

        _overviewBar = new BlameOverviewBar();
        _overviewBar.LineJumpRequested += line => CodeEditorKit.JumpToLine(_codeEditor, line);

        // Wire gutter interactions
        _blameGutter.LineSelected += entry =>
        {
            SelectBlameEntry(entry);
            if (_codeEditor.Document is not null && entry.LineNumber >= 1 && entry.LineNumber <= _codeEditor.Document.LineCount)
            {
                _codeEditor.TextArea.Caret.Line = entry.LineNumber;
                _codeEditor.TextArea.Caret.Column = 1;
            }
        };

        _blameGutter.CopyLogRequested += async entry => await CopyLogToClipboardAsync(entry);
        _blameGutter.CopyRevisionRequested += async entry => await CopyRevisionToClipboardAsync(entry);
        _blameGutter.DrillDownRequested += async entry =>
        {
            if (entry.Revision is > 1)
            {
                var prevOptions = _options with { EndRevision = (entry.Revision.Value - 1).ToString() };
                await ReloadBlameWithProgressAsync(prevOptions, preserveLine: entry.LineNumber);
            }
        };
        _blameGutter.DiffRevisionRequested += entry =>
        {
            if (entry.Revision is > 1)
            {
                DiffMergeWindow.CreateForPathDiff(
                    _pathOrUrl,
                    (entry.Revision.Value - 1).ToString(),
                    entry.Revision.Value.ToString()).Show(this);
            }
        };
        _blameGutter.ShowLogRequested += _ =>
        {
            new LogWindow(_pathOrUrl).Show(this);
        };

        _codeEditor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            int lineIdx = _codeEditor.TextArea.Caret.Line - 1;
            if (lineIdx >= 0 && lineIdx < _entries.Count)
                SelectBlameEntry(_entries[lineIdx]);
        };

        // Top menu bar matching TortoiseBlame
        var colorByRevItem = new MenuItem { Header = GuiLocalizer.L("blame.window.menu.color_by_rev_on") };
        colorByRevItem.Click += (_, _) =>
        {
            _revBgRenderer.Enabled = !_revBgRenderer.Enabled;
            colorByRevItem.Header = _revBgRenderer.Enabled
                ? GuiLocalizer.L("blame.window.menu.color_by_rev_on")
                : GuiLocalizer.L("blame.window.menu.color_by_rev_off");
            _codeEditor.TextArea.TextView.InvalidateVisual();
        };

        var fileMenu = new MenuItem
        {
            Header = GuiLocalizer.L("blame.window.menu.file"),
            Items =
            {
                MakeMenuItem(GuiLocalizer.L("blame.window.menu.reconfigure"), async () => await ReconfigureBlameAsync()),
                MakeMenuItem(GuiLocalizer.L("blame.window.menu.open_in_editor"), () => BlameOptionsWindow.OpenBlameInExternalTextEditor(_pathOrUrl, _options, _entries)),
                new Separator(),
                MakeMenuItem(GuiLocalizer.L("common.close"), () => Close())
            }
        };

        var editMenu = new MenuItem
        {
            Header = GuiLocalizer.L("blame.window.menu.edit"),
            Items =
            {
                MakeMenuItem(GuiLocalizer.L("blame.window.menu.find"), () => ShowFindDialog()),
                MakeMenuItem(GuiLocalizer.L("blame.window.menu.find_next"), () => RepeatLastFind(reverse: false)),
                MakeMenuItem(GuiLocalizer.L("blame.window.menu.goto_line"), async () => await CodeEditorKit.ShowGoToLineDialogAsync(this, _codeEditor)),
                new Separator(),
                MakeMenuItem(GuiLocalizer.L("blame.context.copy_log"), async () =>
                {
                    if (_selectedEntry is not null)
                        await CopyLogToClipboardAsync(_selectedEntry);
                }),
                MakeMenuItem(GuiLocalizer.L("blame.context.copy_rev"), async () =>
                {
                    if (_selectedEntry is not null)
                        await CopyRevisionToClipboardAsync(_selectedEntry);
                })
            }
        };

        var viewMenu = new MenuItem
        {
            Header = GuiLocalizer.L("blame.window.menu.view"),
            Items = { colorByRevItem }
        };

        var menuBar = new Menu
        {
            Items = { fileMenu, editMenu, viewMenu }
        };

        // Column header strip aligned with overview bar + blame gutter + line numbers
        var columnHeaderBar = new Border
        {
            Background = UiKit.ThemeBrush("CardBgBrush", "#F1F5F9"),
            BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#CBD5E1"),
            BorderThickness = new Thickness(0, 1, 0, 1),
            Height = 24,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new Border { Width = 14 },
                    new TextBlock
                    {
                        Text = GuiLocalizer.L("blame.window.col.revision"),
                        Width = BlameGutterMargin.RevisionColWidth,
                        Padding = new Thickness(8, 0, 8, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        FontSize = 12,
                        FontWeight = FontWeight.Medium
                    },
                    new TextBlock
                    {
                        Text = GuiLocalizer.L("blame.window.col.author"),
                        Width = BlameGutterMargin.AuthorColWidth,
                        Padding = new Thickness(4, 0, 4, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        FontSize = 12,
                        FontWeight = FontWeight.Medium
                    },
                    new TextBlock
                    {
                        Text = GuiLocalizer.L("blame.window.col.line"),
                        Padding = new Thickness(6, 0, 8, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        FontSize = 12,
                        FontWeight = FontWeight.Medium
                    }
                }
            }
        };

        var editorHost = new DockPanel
        {
            Children =
            {
                new Border { Child = _overviewBar, [DockPanel.DockProperty] = Dock.Left },
                _codeEditor
            }
        };

        Content = new DockPanel
        {
            Children =
            {
                new StackPanel
                {
                    Children =
                    {
                        menuBar,
                        new Border
                        {
                            Background = UiKit.ThemeBrush("WindowBgBrush", "#FFFFFF"),
                            Padding = new Thickness(8, 4),
                            BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#E2E8F0"),
                            BorderThickness = new Thickness(0, 1, 0, 0),
                            Child = _pathHeader
                        },
                        columnHeaderBar
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                new Border
                {
                    Background = UiKit.ThemeBrush("CardBgBrush", "#F8FAFC"),
                    BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#CBD5E1"),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Padding = new Thickness(10, 5),
                    Child = _statusFooter,
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                editorHost
            }
        };

        if (preloadedEntries is not null)
        {
            ApplyEntries(preloadedEntries);
        }

        Opened += async (_, _) =>
        {
            if (!_hasPreloadedEntries)
                await LoadBlameDirectlyAsync();
        };
    }

    private static MenuItem MakeMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private static MenuItem MakeMenuItem(string header, Func<Task> asyncAction)
    {
        var item = new MenuItem { Header = header };
        item.Click += async (_, _) => await asyncAction();
        return item;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        bool ctrlOrCmd = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);

        if (ctrlOrCmd && e.Key == Key.F)
        {
            e.Handled = true;
            ShowFindDialog();
        }
        else if (ctrlOrCmd && e.Key == Key.G)
        {
            e.Handled = true;
            _ = CodeEditorKit.ShowGoToLineDialogAsync(this, _codeEditor);
        }
        else if (e.Key == Key.F3)
        {
            e.Handled = true;
            RepeatLastFind(reverse: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        }
    }

    private void UpdateWindowTitle()
    {
        var fileName = Path.GetFileName(_pathOrUrl);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = _pathOrUrl;
        Title = GuiLocalizer.Format("blame.window.title", fileName, _options.StartRevision, _options.EndRevision);
    }

    private void SelectBlameEntry(BlameLineEntry entry)
    {
        _selectedEntry = entry;
        _blameGutter.SetSelection(entry.Revision, entry.Author);
        _revBgRenderer.SelectedRevision = entry.Revision;
        _overviewBar.SetSelection(entry.Revision);
        _codeEditor.TextArea.TextView.InvalidateVisual();

        var dateStr = entry.Date?.ToLocalTime().ToString("yyyy/M/d HH:mm:ss") ?? "-";
        var firstLineMsg = string.IsNullOrWhiteSpace(entry.CommitMessage)
            ? GuiLocalizer.L("blame.window.no_commit_msg")
            : entry.CommitMessage.Replace("\r", "").Replace("\n", " ").Trim();
        _statusFooter.Text = GuiLocalizer.Format("blame.window.status_line", entry.LineNumber, entry.Revision, entry.Author, dateStr, firstLineMsg);
    }

    private void ApplyEntries(IReadOnlyList<BlameLineEntry> entries, int? jumpToLine = null)
    {
        _entries = entries;
        UpdateWindowTitle();
        _pathHeader.Text = GuiLocalizer.Format("blame.window.path_header", _pathOrUrl, _options.StartRevision, _options.EndRevision, _entries.Count);

        var sb = new StringBuilder();
        for (int i = 0; i < _entries.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(_entries[i].Content);
        }

        _codeEditor.Text = sb.ToString();
        _blameGutter.SetEntries(_entries);
        _revBgRenderer.SetEntries(_entries);
        _overviewBar.SetEntries(_entries);
        _codeEditor.TextArea.TextView.InvalidateVisual();

        if (_entries.Count > 0)
        {
            int targetLine = jumpToLine.HasValue
                ? Math.Clamp(jumpToLine.Value, 1, _entries.Count)
                : 1;
            SelectBlameEntry(_entries[targetLine - 1]);
            if (jumpToLine.HasValue)
                CodeEditorKit.JumpToLine(_codeEditor, targetLine);
        }
    }

    private async Task LoadBlameDirectlyAsync()
    {
        try
        {
            _pathHeader.Text = GuiLocalizer.Format("blame.window.loading", _pathOrUrl, _options.StartRevision, _options.EndRevision);
            var entries = await AppRuntime.Instance.Svn.GetBlameAsync(_pathOrUrl, _options);
            ApplyEntries(entries);
        }
        catch (Exception ex)
        {
            _pathHeader.Text = GuiLocalizer.Format("blame.window.failed", ex.Message);
        }
    }

    private async Task ReloadBlameWithProgressAsync(BlameOptions newOptions, int? preserveLine = null)
    {
        var (cancelled, entries, error) = await BlameProgressWindow.RunBlameWithProgressAsync(this, _pathOrUrl, newOptions);
        if (cancelled) return;
        if (!string.IsNullOrEmpty(error))
        {
            _statusFooter.Text = GuiLocalizer.Format("blame.window.failed", error);
            return;
        }

        _options = newOptions;
        ApplyEntries(entries, jumpToLine: preserveLine);
    }

    private async Task ReconfigureBlameAsync()
    {
        var dlg = new BlameOptionsWindow(
            _pathOrUrl,
            initialEndRevision: _options.EndRevision,
            initialStartRevision: _options.StartRevision,
            returnOptionsOnly: true);

        var newOpts = await dlg.ShowDialog<BlameOptions?>(this);
        if (newOpts is null) return;

        if (newOpts.OpenInTextEditor)
        {
            var (cancelled, entries, error) = await BlameProgressWindow.RunBlameWithProgressAsync(this, _pathOrUrl, newOpts);
            if (!cancelled && string.IsNullOrEmpty(error))
                BlameOptionsWindow.OpenBlameInExternalTextEditor(_pathOrUrl, newOpts, entries);
            return;
        }

        await ReloadBlameWithProgressAsync(newOpts);
    }

    private async Task CopyLogToClipboardAsync(BlameLineEntry entry)
    {
        if (Clipboard is null) return;
        var dateStr = entry.Date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "-";
        var text = GuiLocalizer.Format("blame.window.clipboard_log_format", entry.Revision, entry.Author, dateStr, entry.CommitMessage);
        await Clipboard.SetTextAsync(text);
        _statusFooter.Text = GuiLocalizer.Format("blame.window.copied_log", entry.Revision);
    }

    private async Task CopyRevisionToClipboardAsync(BlameLineEntry entry)
    {
        if (Clipboard is null || !entry.Revision.HasValue) return;
        await Clipboard.SetTextAsync(entry.Revision.Value.ToString());
        _statusFooter.Text = GuiLocalizer.Format("blame.window.copied_rev", entry.Revision.Value);
    }

    private void ShowFindDialog()
    {
        var initial = !string.IsNullOrEmpty(_codeEditor.SelectedText) && !_codeEditor.SelectedText.Contains('\n')
            ? _codeEditor.SelectedText
            : _lastFindQuery;

        var dlg = new FindTextDialog(
            onFind: (query, matchCase, searchUp) =>
            {
                _lastFindQuery = query;
                _lastFindMatchCase = matchCase;
                _lastFindSearchUp = searchUp;
                return FindAndSelectText(query, matchCase, searchUp);
            },
            initialQuery: initial,
            initialMatchCase: _lastFindMatchCase,
            initialSearchUp: _lastFindSearchUp);

        dlg.Show(this);
    }

    private void RepeatLastFind(bool reverse)
    {
        if (string.IsNullOrEmpty(_lastFindQuery))
        {
            ShowFindDialog();
            return;
        }

        bool searchUp = reverse ? !_lastFindSearchUp : _lastFindSearchUp;
        if (!FindAndSelectText(_lastFindQuery, _lastFindMatchCase, searchUp))
        {
            _statusFooter.Text = GuiLocalizer.Format("dialog.find.not_found", _lastFindQuery);
        }
    }

    private bool FindAndSelectText(string query, bool matchCase, bool searchUp)
    {
        var text = _codeEditor.Text;
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query))
            return false;

        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int idx;

        if (searchUp)
        {
            int startPos = Math.Max(0, _codeEditor.SelectionStart - 1);
            idx = startPos > 0 ? text.LastIndexOf(query, startPos, comparison) : -1;
            if (idx < 0)
                idx = text.LastIndexOf(query, text.Length - 1, comparison);
        }
        else
        {
            int startPos = Math.Min(text.Length, _codeEditor.SelectionStart + Math.Max(1, _codeEditor.SelectionLength));
            idx = startPos < text.Length ? text.IndexOf(query, startPos, comparison) : -1;
            if (idx < 0)
                idx = text.IndexOf(query, 0, comparison);
        }

        if (idx < 0)
            return false;

        var loc = _codeEditor.Document.GetLocation(idx);
        _codeEditor.Select(idx, query.Length);
        _codeEditor.TextArea.Caret.Line = loc.Line;
        _codeEditor.TextArea.Caret.Column = loc.Column;
        _codeEditor.ScrollTo(loc.Line, loc.Column);
        return true;
    }
}
