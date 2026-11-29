using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Built-in Line-by-Line Code Annotation / Blame Viewer powered by AvaloniaEdit + TextMate (FR-07-04 P1, 対标 TortoiseBlame):
/// Left custom Blame gutter (revision, author, date, commit-recency heat bar) + right syntax-highlighted code editor
/// with Ctrl+F search, free text selection/copy, and one-click drill-down "Blame previous revision (r{Rev-1})".
/// </summary>
public sealed class BlameWindow : Window
{
    private readonly string _pathOrUrl;
    private string _currentRevision;
    private IReadOnlyList<BlameLineEntry> _entries = [];
    private BlameLineEntry? _selectedEntry;
    private readonly TextBox _revInput;
    private readonly TextBox _commitLogFooter;
    private readonly TextBlock _headerInfo;
    private readonly TextEditor _codeEditor;
    private readonly BlameGutterMargin _blameGutter;
    private readonly Button _drillPrevBtn;

    public int LoadedLineCount => _entries.Count;

    public BlameWindow(string pathOrUrl, string revision = "HEAD")
    {
        _pathOrUrl = pathOrUrl;
        _currentRevision = revision;

        Title = $"CrossSVN - 代码逐行溯源查看器 (SVN Blame) - {Path.GetFileName(pathOrUrl)}";
        Width = 1120;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _revInput = new TextBox { Text = revision, Width = 100 };
        _headerInfo = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _commitLogFooter = new TextBox
        {
            IsReadOnly = true,
            Height = 78,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Watermark = "点选上方任意代码行或左侧溯源栏查看当次提交备注（支持 Ctrl+F 查找、自由选中复制与穿透查看上一版本）..."
        };

        _codeEditor = CodeEditorKit.CreateEditor(pathOrUrl, isReadOnly: true, showLineNumbers: true, enableSearchPanel: true);
        _blameGutter = new BlameGutterMargin();
        _codeEditor.TextArea.LeftMargins.Insert(0, _blameGutter);

        _drillPrevBtn = UiKit.MakeButton("⬆ 穿透查看当前行上一版本 Blame", async (_, _) =>
        {
            if (_selectedEntry?.Revision is > 1)
            {
                _currentRevision = (_selectedEntry.Revision.Value - 1).ToString();
                _revInput.Text = _currentRevision;
                await LoadBlameAsync();
            }
        });
        _drillPrevBtn.IsEnabled = false;

        _blameGutter.LineSelected += SelectBlameEntry;
        _blameGutter.DrillDownRequested += async entry =>
        {
            if (entry.Revision is > 1)
            {
                _currentRevision = (entry.Revision.Value - 1).ToString();
                _revInput.Text = _currentRevision;
                await LoadBlameAsync();
            }
        };
        _blameGutter.DiffRevisionRequested += entry =>
        {
            if (entry.Revision is > 1)
            {
                DiffMergeWindow.CreateForPathDiff(_pathOrUrl, (entry.Revision.Value - 1).ToString(), entry.Revision.Value.ToString()).Show(this);
            }
        };

        _codeEditor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            int lineIdx = _codeEditor.TextArea.Caret.Line - 1;
            if (lineIdx >= 0 && lineIdx < _entries.Count)
                SelectBlameEntry(_entries[lineIdx]);
        };

        var reloadBtn = UiKit.MakePrimaryButton("加载溯源", async (_, _) =>
        {
            _currentRevision = string.IsNullOrWhiteSpace(_revInput.Text) ? "HEAD" : _revInput.Text.Trim();
            await LoadBlameAsync();
        });

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"),
                    Margin = new Thickness(0, 0, 0, 8),
                    Children =
                    {
                        _headerInfo,
                        new StackPanel { Margin = new Thickness(8, 0, 0, 0), Children = { _drillPrevBtn }, [Grid.ColumnProperty] = 1 },
                        new TextBlock { Text = "截止版本:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0), [Grid.ColumnProperty] = 2 },
                        new Border { Child = _revInput, Margin = new Thickness(0, 0, 8, 0), [Grid.ColumnProperty] = 3 },
                        new StackPanel { Children = { reloadBtn }, [Grid.ColumnProperty] = 4 }
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                new StackPanel
                {
                    Spacing = 8,
                    Margin = new Thickness(0, 8, 0, 0),
                    Children =
                    {
                        _commitLogFooter,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Children = { UiKit.MakeButton("关闭", (_, _) => Close()) }
                        }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                UiKit.MakeSectionBorder(_codeEditor)
            }
        };

        Opened += async (_, _) => await LoadBlameAsync();
    }

    private void SelectBlameEntry(BlameLineEntry entry)
    {
        _selectedEntry = entry;
        _drillPrevBtn.IsEnabled = entry.Revision is > 1;
        _commitLogFooter.Text =
            $"[第 {entry.LineNumber} 行 -> r{entry.Revision}] 作者: {entry.Author} | 时间: {entry.Date?.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n" +
            $"{entry.CommitMessage}";
    }

    private async Task LoadBlameAsync()
    {
        try
        {
            _headerInfo.Text = $"正在追溯 {_pathOrUrl} @ {_currentRevision} ...";
            _entries = await AppRuntime.Instance.Svn.GetBlameAsync(_pathOrUrl, _currentRevision);

            var validRevs = _entries.Where(x => x.Revision.HasValue).Select(x => x.Revision!.Value).ToList();
            long minRev = validRevs.Count > 0 ? validRevs.Min() : 1;
            long maxRev = validRevs.Count > 0 ? validRevs.Max() : 1;

            var sb = new StringBuilder();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(_entries[i].Content);
            }

            _codeEditor.Text = sb.ToString();
            _blameGutter.SetEntries(_entries, minRev, maxRev);

            if (_entries.Count > 0)
                SelectBlameEntry(_entries[0]);

            _headerInfo.Text = $"共 {_entries.Count} 行 (r{minRev}~r{maxRev} · 琥珀色为近期改动 · 右键左侧栏穿透 · Ctrl+F 查找)";
        }
        catch (Exception ex)
        {
            _headerInfo.Text = $"Blame 失败: {ex.Message}";
        }
    }
}
