using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Unified Execution Progress & Post-Action Review Dialog (FR-02-04):
/// Streams real-time actions & file paths, live transfer speed (KB/s, MB/s), highlights Conflicted items in red,
/// automatically prompts TortoiseSVN-style ConflictPromptWindow when Merge / Update / Switch hits conflicts,
/// automatically resumes multi-range `svn merge` (`E155015`) when conflicts are resolved in-place,
/// and supports double-clicking / right-clicking Conflicted rows to resolve or Updated rows to Diff.
/// </summary>
public sealed class ProgressWindow : Window
{
    private readonly ObservableCollection<SvnProgressEvent> _events = [];
    private readonly ConcurrentQueue<SvnProgressEvent> _pendingQueue = new();
    private readonly ListBox _listBox;
    private readonly TextBlock _statusHeader;
    private readonly TextBlock _speedText;
    private readonly Button _cancelBtn;
    private readonly Button _promptConflictsBtn;
    private readonly Button _resolveCenterBtn;
    private readonly Button _closeBtn;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _basePath;
    private readonly int _closeOnEnd;
    private readonly bool _autoPromptConflicts;
    private int _totalItemCount;
    private long _latestBytes;
    private double _latestRate;
    private bool _hasConflicts;
    private bool _hasErrors;

    public ProgressWindow(
        string operationTitle,
        string basePath,
        Func<IProgress<SvnProgressEvent>, CancellationToken, Task<SvnCommandResult>> runner,
        int closeOnEnd = 0,
        bool autoPromptConflicts = false)
    {
        _basePath = basePath;
        _closeOnEnd = closeOnEnd;
        _autoPromptConflicts = autoPromptConflicts;

        Title = $"CrossSVN - {operationTitle}";
        Width = 860;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _statusHeader = new TextBlock
        {
            Text = $"正在执行: {operationTitle} ...",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold
        };

        _speedText = new TextBlock
        {
            Text = "传输速率: 0.0 KB/s | 累计流量: 0 B",
            FontSize = 12,
            Opacity = 0.85,
            VerticalAlignment = VerticalAlignment.Center
        };

        var tableHeader = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 3),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("115,*"),
                Children =
                {
                    new TextBlock { Text = "操作", FontWeight = FontWeight.SemiBold, FontSize = 12 },
                    new TextBlock { Text = "路径", FontWeight = FontWeight.SemiBold, FontSize = 12, [Grid.ColumnProperty] = 1 }
                }
            }
        };
        tableHeader[!Border.BackgroundProperty] = new DynamicResourceExtension("ListHeaderBgBrush");
        tableHeader[!Border.BorderBrushProperty] = new DynamicResourceExtension("ListHeaderBorderBrush");

        _listBox = new ListBox
        {
            ItemsSource = _events,
            ItemTemplate = new FuncDataTemplate<SvnProgressEvent>((evt, _) => BuildEventRow(evt))
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_listBox, ScrollBarVisibility.Disabled);

        _listBox.DoubleTapped += async (_, _) =>
        {
            if (_listBox.SelectedItem is not SvnProgressEvent selected || string.IsNullOrEmpty(selected.Path))
                return;

            var full = ResolveFullPath(selected.Path);
            if (selected.IsConflict && (File.Exists(full) || Directory.Exists(full)))
            {
                await PromptSingleFileConflictAsync(full);
                return;
            }

            if (File.Exists(full) || Directory.Exists(full))
            {
                bool isMergeOp = operationTitle.Contains("合并", StringComparison.Ordinal) ||
                                 operationTitle.Contains("Merge", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(selected.Action, "Merged", StringComparison.OrdinalIgnoreCase);
                if (isMergeOp || Directory.Exists(full))
                    await DialogRouter.OpenOrLaunchDiffAsync(this, full);
                else
                    await DialogRouter.OpenOrLaunchDiffAsync(this, full, "PREV", "WORKING");
            }
        };

        _promptConflictsBtn = UiKit.MakePrimaryButton("⚡ 逐项处理冲突...", async (_, _) =>
        {
            await ConflictPromptWindow.PromptAllConflictsAsync(this, _basePath);
            await RefreshConflictStatusBannerAsync(operationTitle);
        });
        _promptConflictsBtn.IsVisible = false;

        _resolveCenterBtn = UiKit.MakeButton("打开冲突解决中心...", (_, _) =>
        {
            var win = new ResolveWindow(_basePath);
            win.Closed += async (_, _) => await RefreshConflictStatusBannerAsync(operationTitle);
            win.Show(this);
        });
        _resolveCenterBtn.IsVisible = false;

        _cancelBtn = UiKit.MakeButton("取消", (sender, _) =>
        {
            _cts.Cancel();
            if (sender is Button b) b.IsEnabled = false;
        });

        _closeBtn = UiKit.MakePrimaryButton("确定(O)", (_, _) => Close());
        _closeBtn.IsEnabled = false;

        var targetSubtitle = new TextBlock
        {
            Text = $"目标路径: {_basePath}（双击冲突行可直接解决冲突，双击普通文件行可对比改动）",
            FontSize = 12,
            Opacity = 0.78,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(targetSubtitle, _basePath);

        var root = new DockPanel { Margin = new Thickness(10) };
        var topPanel = new StackPanel
        {
            Spacing = 3,
            Children =
            {
                _statusHeader,
                targetSubtitle
            }
        };
        DockPanel.SetDock(topPanel, Dock.Top);

        var bottomBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                _speedText,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { _promptConflictsBtn, _resolveCenterBtn, _cancelBtn, _closeBtn },
                    [Grid.ColumnProperty] = 1
                }
            }
        };
        DockPanel.SetDock(bottomBar, Dock.Bottom);

        var tableHost = UiKit.MakeSectionBorder(
            new DockPanel
            {
                Children =
                {
                    new Panel { Children = { tableHeader }, [DockPanel.DockProperty] = Dock.Top },
                    _listBox
                }
            },
            margin: new Thickness(0, 8));

        root.Children.Add(topPanel);
        root.Children.Add(bottomBar);
        root.Children.Add(tableHost);
        Content = root;

        Opened += async (_, _) => await RunOperationAsync(operationTitle, runner);
    }

    public static ProgressWindow CreateForUpdate(IReadOnlyList<string> paths, string revision, int closeOnEnd = 0)
    {
        return new ProgressWindow(
            $"SVN 更新 ({revision})",
            paths[0],
            async (prog, ct) =>
            {
                var res = await AppRuntime.Instance.Svn.UpdateAsync(paths, revision, progress: prog, ct: ct);
                var notifyDir = Directory.Exists(paths[0]) ? paths[0] : Path.GetDirectoryName(paths[0]);
                CrossSvn.Core.Ipc.ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(notifyDir);
                return res;
            },
            closeOnEnd,
            autoPromptConflicts: true);
    }

    public static ProgressWindow CreateForAdd(IReadOnlyList<string> paths, int closeOnEnd = 0)
    {
        var primary = paths.Count > 0 ? paths[0] : Environment.CurrentDirectory;
        var workDir = Directory.Exists(primary) ? primary : (Path.GetDirectoryName(primary) ?? Environment.CurrentDirectory);
        return new ProgressWindow(
            "SVN 添加 (Add)",
            primary,
            async (prog, ct) =>
            {
                var res = await AppRuntime.Instance.Svn.AddAsync(paths, workDir, ct, prog);
                CrossSvn.Core.Ipc.ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(workDir);
                return res;
            },
            closeOnEnd,
            autoPromptConflicts: false);
    }

    public static ProgressWindow CreateForUndoAdd(IReadOnlyList<string> paths, int closeOnEnd = 0)
    {
        var primary = paths.Count > 0 ? paths[0] : Environment.CurrentDirectory;
        var workDir = Directory.Exists(primary) ? primary : (Path.GetDirectoryName(primary) ?? Environment.CurrentDirectory);
        return new ProgressWindow(
            "SVN 撤销添加 (Undo Add)",
            primary,
            async (prog, ct) =>
            {
                var res = await AppRuntime.Instance.Svn.UndoAddOnlyAddedEntriesAsync(paths, workDir, prog, ct);
                CrossSvn.Core.Ipc.ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(workDir);
                return res;
            },
            closeOnEnd,
            autoPromptConflicts: false);
    }

    private Control BuildEventRow(SvnProgressEvent? evt)
    {
        if (evt is null) return new Panel();

        var localizedAction = LocalizeActionLabel(evt.Action);
        IBrush actionBrush = evt.IsConflict || evt.IsError
            ? UiKit.ThemeBrush("DangerTextBrush", "#CC0000")
            : evt.Action is "Added" or "Merged" or "已合并" or "已增加"
                ? UiKit.ThemeBrush("SuccessTextBrush", "#15803D")
                : evt.Action is "Deleted" or "Deleting" or "已删除"
                    ? UiKit.ThemeBrush("WarnTextBrush", "#B45309")
                    : UiKit.ThemeBrush("AccentRevBrush", "#0044AA");

        var displayPath = !string.IsNullOrWhiteSpace(evt.Path) ? evt.Path : evt.RawLine;

        var rowDock = new DockPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            LastChildFill = true,
            Background = Brushes.Transparent
        };

        var actionBlock = new TextBlock
        {
            Text = localizedAction,
            Width = 112,
            Foreground = actionBrush,
            FontSize = 12,
            FontWeight = (evt.IsConflict || evt.IsError) ? FontWeight.Bold : FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0)
        };
        DockPanel.SetDock(actionBlock, Dock.Left);
        rowDock.Children.Add(actionBlock);

        var pathBlock = new TextBlock
        {
            Text = displayPath,
            FontSize = 12,
            Foreground = (evt.IsConflict || evt.IsError)
                ? UiKit.ThemeBrush("DangerTextBrush", "#CC0000")
                : (evt.Action is "Merged" or "已合并"
                    ? UiKit.ThemeBrush("SuccessTextBrush", "#15803D")
                    : UiKit.ThemeBrush("PrimaryTextBrush", "#111111")),
            FontWeight = evt.IsConflict ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(rowDock, displayPath);
        rowDock.Children.Add(pathBlock);

        if (!string.IsNullOrWhiteSpace(evt.Path))
        {
            var full = ResolveFullPath(evt.Path);
            var menu = new ContextMenu();
            if (evt.IsConflict)
            {
                var resolveItem = new MenuItem { Header = "⚡ 处理此文件冲突 (Resolve / Edit Conflict)..." };
                resolveItem.Click += async (_, _) => await PromptSingleFileConflictAsync(full);
                menu.Items.Add(resolveItem);
            }
            var diffItem = new MenuItem { Header = "对比本地改动 (Diff)" };
            diffItem.Click += async (_, _) =>
            {
                if (File.Exists(full) || Directory.Exists(full))
                    await DialogRouter.OpenOrLaunchDiffAsync(this, full, "BASE", "WORKING");
            };
            menu.Items.Add(diffItem);
            rowDock.ContextMenu = menu;
        }

        return rowDock;
    }

    private static string LocalizeActionLabel(string rawAction) => rawAction switch
    {
        "Conflicted" => "冲突",
        "Merged" => "已合并",
        "Updated" => "已更新",
        "Added" => "已增加",
        "Deleted" => "已删除",
        "Replaced" => "已替换",
        "Completed" => "完毕",
        "Error" => "错误",
        _ => rawAction
    };

    private string ResolveFullPath(string rawPath)
        => Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(_basePath, rawPath);

    private async Task PromptSingleFileConflictAsync(string fullPath)
    {
        var item = await AppRuntime.Instance.Svn.GetSingleConflictItemAsync(fullPath);
        if (item is null)
        {
            await UiKit.ShowInfoAsync(this, "冲突已解决", "该文件当前已不处于冲突状态。");
            await RefreshConflictStatusBannerAsync(Title ?? "操作");
            return;
        }

        var dlg = new ConflictPromptWindow(item, 1, 1);
        await dlg.ShowDialog<ConflictPromptOutcome?>(this);
        await RefreshConflictStatusBannerAsync(Title ?? "操作");
    }

    private async Task RefreshConflictStatusBannerAsync(string title)
    {
        try
        {
            if (!Directory.Exists(_basePath) && !File.Exists(_basePath))
                return;

            var remaining = await AppRuntime.Instance.Svn.GetConflictsAsync(_basePath);
            if (remaining.Count == 0 && _hasConflicts)
            {
                _hasConflicts = false;
                _promptConflictsBtn.IsVisible = false;
                _statusHeader.Text = $"{title} — 全部冲突均已解决！";
                _statusHeader.Foreground = UiKit.ThemeBrush("SuccessTextBrush", "#15803D");
                _events.Add(new SvnProgressEvent
                {
                    Action = "已合并",
                    Path = "所有冲突文件均已标记解决，可以正常检查并提交工作副本。",
                    RawLine = string.Empty
                });
            }
            else if (remaining.Count > 0)
            {
                _hasConflicts = true;
                _promptConflictsBtn.IsVisible = true;
                _resolveCenterBtn.IsVisible = true;
                _statusHeader.Text = $"{title} 完成！（仍有 {remaining.Count} 个文件处于冲突状态，请点击下方按钮或双击红字行处理）";
                _statusHeader.Foreground = UiKit.ThemeBrush("DangerTextBrush", "#CC0000");
            }
        }
        catch
        {
            // Ignore transient status error
        }
    }

    private void FlushPendingToUi()
    {
        bool anyUpdate = false;
        SvnProgressEvent? lastItem = null;

        while (_pendingQueue.TryDequeue(out var evt))
        {
            anyUpdate = true;
            if (evt.CumulativeBytes > _latestBytes)
                _latestBytes = evt.CumulativeBytes;
            if (evt.TransferRateBytesPerSec > 0)
                _latestRate = evt.TransferRateBytesPerSec;

            if (evt.IsBandwidthTickOnly)
                continue;

            // Filter out raw E155015 stderr lines since we handle mid-merge conflict pause cleanly
            if (evt.IsError && evt.RawLine.Contains("E155015", StringComparison.OrdinalIgnoreCase))
                continue;

            _totalItemCount++;
            if (evt.IsConflict)
            {
                _hasConflicts = true;
                _promptConflictsBtn.IsVisible = true;
                _resolveCenterBtn.IsVisible = true;
            }

            _events.Add(evt);
            lastItem = evt;

            if (evt.IsError) _hasErrors = true;
        }

        if (anyUpdate)
        {
            _speedText.Text = $"传输速率: {UiKit.FormatBytes((long)_latestRate)}/s | 累计流量: {UiKit.FormatBytes(_latestBytes)} | 变更项: {_totalItemCount}";
            if (lastItem is not null)
                _listBox.ScrollIntoView(lastItem);
        }
    }

    private async Task RunOperationAsync(
        string title,
        Func<IProgress<SvnProgressEvent>, CancellationToken, Task<SvnCommandResult>> runner)
    {
        var uiFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        uiFlushTimer.Tick += (_, _) => FlushPendingToUi();
        uiFlushTimer.Start();

        var progress = new SimpleCallbackProgress<SvnProgressEvent>(evt => _pendingQueue.Enqueue(evt));

        try
        {
            int maxContinuationPasses = 20;
            SvnCommandResult res = new(0, string.Empty, string.Empty, 0);

            for (int pass = 0; pass < maxContinuationPasses; pass++)
            {
                res = await runner(progress, _cts.Token);
                FlushPendingToUi();

                // Check if working copy actually has conflicts on disk (handles both ExitCode==0 and E155015 mid-merge pause!)
                IReadOnlyList<SvnConflictItem> wcConflicts = [];
                if ((_hasConflicts || res.IsMergeConflictPause) && (Directory.Exists(_basePath) || File.Exists(_basePath)))
                {
                    wcConflicts = await AppRuntime.Instance.Svn.GetConflictsAsync(_basePath, _cts.Token);
                    if (wcConflicts.Count > 0)
                        _hasConflicts = true;
                }

                if (_autoPromptConflicts && wcConflicts.Count > 0)
                {
                    uiFlushTimer.Stop();
                    _statusHeader.Text = $"合并/更新发现 {wcConflicts.Count} 个冲突文件，请选择冲突处理方式...";
                    _statusHeader.Foreground = UiKit.ThemeBrush("WarnTextBrush", "#B45309");

                    bool allResolved = await ConflictPromptWindow.PromptAllConflictsAsync(this, _basePath);
                    if (allResolved && res.IsMergeConflictPause && !_cts.IsCancellationRequested)
                    {
                        // User resolved all conflicts from this merge range! Automatically continue applying remaining merge revisions!
                        _hasConflicts = false;
                        _hasErrors = false;
                        _events.Add(new SvnProgressEvent
                        {
                            Action = "正在合并",
                            Path = "当前批次冲突已解决，正在继续合并后续剩余版本范围...",
                            RawLine = string.Empty
                        });
                        uiFlushTimer.Start();
                        continue;
                    }
                }

                break;
            }

            uiFlushTimer.Stop();
            FlushPendingToUi();

            // Re-check final conflict count on disk
            int finalConflicts = 0;
            if ((_hasConflicts || res.IsMergeConflictPause) && (Directory.Exists(_basePath) || File.Exists(_basePath)))
            {
                finalConflicts = (await AppRuntime.Instance.Svn.GetConflictsAsync(_basePath)).Count;
                _hasConflicts = finalConflicts > 0;
            }

            if (!res.IsSuccess && !res.IsMergeConflictPause)
            {
                _hasErrors = true;
                _statusHeader.Text = $"{title} 执行失败 (退出码 {res.ExitCode})";
                _statusHeader.Foreground = UiKit.ThemeBrush("DangerTextBrush", "#CC0000");
                if (!string.IsNullOrWhiteSpace(res.StandardError))
                {
                    _events.Add(new SvnProgressEvent
                    {
                        Action = "Error",
                        RawLine = res.StandardError,
                        IsError = true
                    });
                }
            }
            else if (_hasConflicts)
            {
                Title = $"{title} 完成!（存在冲突）";
                _promptConflictsBtn.IsVisible = true;
                _resolveCenterBtn.IsVisible = true;
                _statusHeader.Text = $"{title} 完成！（仍有 {finalConflicts} 个文件处于冲突状态，请双击红字冲突行或点击下方「逐项处理冲突」）";
                _statusHeader.Foreground = UiKit.ThemeBrush("DangerTextBrush", "#CC0000");
                _events.Add(new SvnProgressEvent
                {
                    Action = "警告!",
                    Path = "至少还有一个文件处于冲突状态。",
                    RawLine = "至少还有一个文件处于冲突状态。",
                    IsConflict = true
                });
            }
            else
            {
                // Operation succeeded (even if an initial attempt hit an auth challenge before retrying)
                _hasErrors = false;
                Title = $"{title} 完成!";
                _promptConflictsBtn.IsVisible = false;
                _statusHeader.Text = $"{title} 成功完成（共处理 {_totalItemCount} 项，耗时 {res.ElapsedMilliseconds} ms）";
                _statusHeader.Foreground = UiKit.ThemeBrush("SuccessTextBrush", "#15803D");

                if ((_closeOnEnd == 1 && !_hasErrors) ||
                    (_closeOnEnd >= 2 && !_hasErrors && !_hasConflicts))
                {
                    Close();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            uiFlushTimer.Stop();
            FlushPendingToUi();
            _statusHeader.Text = $"{title} 已由用户取消（建议需要时运行“清理 Clean up”解除残留锁）";
            _statusHeader.Foreground = UiKit.ThemeBrush("WarnTextBrush", "#B45309");
        }
        catch (Exception ex)
        {
            uiFlushTimer.Stop();
            FlushPendingToUi();
            _statusHeader.Text = $"{title} 异常: {ex.Message}";
            _statusHeader.Foreground = UiKit.ThemeBrush("DangerTextBrush", "#CC0000");
        }
        finally
        {
            uiFlushTimer.Stop();
            _cancelBtn.IsEnabled = false;
            _closeBtn.IsEnabled = true;
        }
    }

    private sealed class SimpleCallbackProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
