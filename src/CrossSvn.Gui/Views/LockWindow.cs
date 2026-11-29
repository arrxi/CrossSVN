using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Binary Exclusive Lock Workflow Dialog (FR-06-01 P1):
/// Covers Get Lock (validating `tsvn:lockmsgminsize`), Release Lock, Steal Lock (with holder confirmation), and Break Lock.
/// </summary>
public sealed class LockWindow : Window
{
    private sealed class LockTargetRow : BatchCheckableRowBase
    {
        public required SvnStatusEntry Entry { get; init; }
    }

    private readonly string _targetPath;
    private readonly bool _isUnlockMode;
    private readonly IReadOnlyList<SvnStatusEntry>? _explicitEntries;
    private readonly ObservableCollection<LockTargetRow> _rows = [];
    private readonly TextBox _lockMessageBox;
    private readonly CheckBox _forceStealOrBreakCheck;
    private readonly TextBlock _ruleHintText;
    private readonly Button _executeBtn;
    private TsvnFolderRules _rules = new();

    public LockWindow(string targetPath, bool isUnlockMode = false, IReadOnlyList<SvnStatusEntry>? explicitEntries = null)
    {
        _targetPath = Path.GetFullPath(targetPath);
        _isUnlockMode = isUnlockMode;
        _explicitEntries = explicitEntries;

        Title = isUnlockMode
            ? $"CrossSVN - 释放 / 打破文件锁 (SVN Unlock) - {_targetPath}"
            : $"CrossSVN - 获取二进制排他锁 (SVN Get Lock) - {_targetPath}";
        Width = 800;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _lockMessageBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 85,
            Watermark = "请输入加锁原因备注（方便美术/策划同事知晓您正在编辑此资产）...",
            IsVisible = !isUnlockMode
        };
        _lockMessageBox.TextChanged += (_, _) => ValidateLockReady();

        _forceStealOrBreakCheck = new CheckBox
        {
            Content = isUnlockMode
                ? "强制打破他人持有的远端锁 (Break Lock --force)"
                : "强制抢夺他人已持有的排他锁 (Steal Lock --force，执行前需二次确认持锁人)",
            IsChecked = false
        };

        _ruleHintText = new TextBlock { FontSize = 12, Opacity = 0.8 };

        ListBox? listBox = null;
        listBox = new ListBox
        {
            ItemsSource = _rows,
            Margin = new Thickness(0, 8),
            ItemTemplate = new FuncDataTemplate<LockTargetRow>((row, _) =>
            {
                if (row is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("40,*,220"), Margin = new Thickness(4, 2) };
                var cb = UiKit.CreateBatchCheckBox(listBox!, row, ValidateLockReady);
                cb.HorizontalAlignment = HorizontalAlignment.Center;
                grid.Children.Add(cb);

                var pTxt = new TextBlock
                {
                    Text = row.Entry.RelativePath,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(pTxt, 1);
                grid.Children.Add(pTxt);

                string lockBadge;
                IBrush? lockBrush = null;
                if (!string.IsNullOrEmpty(row.Entry.RemoteLockOwner))
                {
                    lockBadge = $"🔒 远端持锁: {row.Entry.RemoteLockOwner}";
                    lockBrush = UiKit.ThemeBrush("WarnTextBrush", "#B45309");
                }
                else if (row.Entry.IsLockedLocal)
                {
                    lockBadge = $"🔐 本机已锁 ({row.Entry.LockOwner})";
                    lockBrush = UiKit.ThemeBrush("SuccessTextBrush", "#15803D");
                }
                else if (row.Entry.NeedsLock)
                {
                    lockBadge = "🛡️ needs-lock (只读未锁)";
                    lockBrush = UiKit.ThemeBrush("AccentRevBrush", "#1D4ED8");
                }
                else
                {
                    lockBadge = "可加锁";
                    lockBrush = UiKit.ThemeBrush("MutedTextBrush", "#64748B");
                }

                var ownerTxt = new TextBlock
                {
                    Text = lockBadge,
                    Foreground = lockBrush,
                    FontWeight = FontWeight.Medium,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12
                };
                Grid.SetColumn(ownerTxt, 2);
                grid.Children.Add(ownerTxt);
                return grid;
            })
        };
        UiKit.EnableBatchCheckListBox<LockTargetRow>(listBox, ValidateLockReady);
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);

        _executeBtn = UiKit.MakePrimaryButton(
            isUnlockMode ? "释放选中文件锁 (Unlock)" : "立即获取排他锁 (Get Lock)",
            async (_, _) => await ExecuteLockActionAsync());
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());

        var topStack = new StackPanel { Spacing = 8 };
        topStack.Children.Add(UiKit.MakeBanner(
            isUnlockMode
                ? "释放锁后，带有 svn:needs-lock 属性的文件将自动恢复本地只读保护位。"
                : "排他锁保护：对美术 PSD/FBX/Prefab 或 Excel 配表加锁后，其他成员更新或提交时将看到您的持锁提醒，防止二进制冲突无法合并。"));

        if (!isUnlockMode)
        {
            topStack.Children.Add(new TextBlock { Text = "加锁说明备注 (Lock Comment):", FontWeight = FontWeight.SemiBold });
            topStack.Children.Add(_lockMessageBox);
            topStack.Children.Add(_ruleHintText);
        }
        topStack.Children.Add(_forceStealOrBreakCheck);

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new StackPanel { Children = { topStack }, [DockPanel.DockProperty] = Dock.Top },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children = { cancelBtn, _executeBtn },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                UiKit.MakeSectionBorder(listBox, margin: new Thickness(0, 8, 0, 0))
            }
        };

        Opened += async (_, _) => await LoadCandidatesAsync();
    }

    private async Task LoadCandidatesAsync()
    {
        try
        {
            _rules = await AppRuntime.Instance.Svn.GetFolderRulesAsync(_targetPath);
            if (_explicitEntries is { Count: > 0 })
            {
                foreach (var entry in _explicitEntries.Where(x => File.Exists(x.FullPath)))
                {
                    var remoteInfo = await AppRuntime.Instance.Svn.GetInfoAsync(entry.FullPath, "HEAD");
                    var localInfo = await AppRuntime.Instance.Svn.GetInfoAsync(entry.FullPath);
                    _rows.Add(new LockTargetRow
                    {
                        Entry = entry with
                        {
                            IsLockedLocal = !string.IsNullOrEmpty(localInfo?.LockOwner) || entry.IsLockedLocal,
                            LockOwner = localInfo?.LockOwner ?? entry.LockOwner,
                            LockComment = localInfo?.LockComment ?? entry.LockComment,
                            RemoteLockOwner = remoteInfo?.LockOwner ?? entry.RemoteLockOwner
                        },
                        IsChecked = true
                    });
                }
            }
            else if (File.Exists(_targetPath))
            {
                var info = await AppRuntime.Instance.Svn.GetInfoAsync(_targetPath, "HEAD");
                var localInfo = await AppRuntime.Instance.Svn.GetInfoAsync(_targetPath);
                _rows.Add(new LockTargetRow
                {
                    Entry = new SvnStatusEntry
                    {
                        FullPath = _targetPath,
                        RelativePath = Path.GetFileName(_targetPath),
                        IsLockedLocal = !string.IsNullOrEmpty(localInfo?.LockOwner),
                        LockOwner = localInfo?.LockOwner,
                        LockComment = localInfo?.LockComment,
                        RemoteLockOwner = info?.LockOwner
                    },
                    IsChecked = true
                });
            }
            else
            {
                var entries = await AppRuntime.Instance.Svn.GetStatusAsync(_targetPath, includeUnversioned: false, checkRemoteRepository: true);
                // Also include normal tracked files in top directory if user opened Lock on a folder
                if (entries.Count == 0)
                {
                    foreach (var f in Directory.EnumerateFiles(_targetPath))
                    {
                        _rows.Add(new LockTargetRow
                        {
                            Entry = new SvnStatusEntry
                            {
                                FullPath = f,
                                RelativePath = Path.GetFileName(f),
                                NeedsLock = (File.GetAttributes(f) & FileAttributes.ReadOnly) != 0
                            },
                            IsChecked = true
                        });
                    }
                }
                else
                {
                    foreach (var e in entries.Where(x => File.Exists(x.FullPath)))
                    {
                        if (_isUnlockMode && !e.IsLockedLocal && string.IsNullOrEmpty(e.RemoteLockOwner))
                            continue;
                        _rows.Add(new LockTargetRow { Entry = e, IsChecked = true });
                    }
                }
            }
            ValidateLockReady();
        }
        catch (Exception ex)
        {
            await UiKit.ShowInfoAsync(this, "扫描锁状态失败", ex.Message);
        }
    }

    private void ValidateLockReady()
    {
        int selected = _rows.Count(r => r.IsChecked);
        if (_isUnlockMode)
        {
            _executeBtn.IsEnabled = selected > 0;
            return;
        }

        int len = (_lockMessageBox.Text ?? string.Empty).Trim().Length;
        int min = _rules.LockMsgMinSize;
        _ruleHintText.Text = min > 0
            ? $"当前备注字数: {len} / 仓库最低加锁备注要求 (tsvn:lockmsgminsize): {min}"
            : $"当前备注字数: {len}";
        _executeBtn.IsEnabled = selected > 0 && len >= min;
    }

    private async Task ExecuteLockActionAsync()
    {
        var selected = _rows.Where(r => r.IsChecked).Select(r => r.Entry).ToList();
        if (selected.Count == 0) return;

        bool force = _forceStealOrBreakCheck.IsChecked == true;

        // Secondary confirmation if stealing someone else's lock (FR-06-01)
        var remoteLockedByOthers = selected.Where(e => !string.IsNullOrEmpty(e.RemoteLockOwner)).ToList();
        if (!_isUnlockMode && remoteLockedByOthers.Count > 0)
        {
            if (!force)
            {
                var holders = string.Join("\n", remoteLockedByOthers.Select(x => $"• {x.RelativePath} — 持锁人: {x.RemoteLockOwner}"));
                await UiKit.ShowInfoAsync(this, "文件已被他人锁定",
                    $"以下文件当前正被其他成员持有排他锁：\n{holders}\n\n若确实需要强制接管，请勾选「强制抢夺他人已持有的排他锁 (Steal Lock)」后重试。");
                return;
            }

            var confirm = await UiKit.PromptTextAsync(
                this,
                "二次确认：强制抢锁 (Steal Lock)",
                $"即将强制抢夺 {remoteLockedByOthers[0].RemoteLockOwner} 等人持有的 {remoteLockedByOthers.Count} 个文件锁！输入 STEAL 确认继续：",
                "STEAL");
            if (!string.Equals(confirm?.Trim(), "STEAL", StringComparison.OrdinalIgnoreCase))
                return;
        }

        var paths = selected.Select(s => s.FullPath).ToList();
        var res = _isUnlockMode
            ? await AppRuntime.Instance.Svn.UnlockFilesAsync(paths, breakLock: force)
            : await AppRuntime.Instance.Svn.LockFilesAsync(paths, (_lockMessageBox.Text ?? string.Empty).Trim(), stealLock: force);

        if (res.IsSuccess)
        {
            await UiKit.ShowInfoAsync(this, _isUnlockMode ? "解锁成功" : "加锁成功",
                string.IsNullOrWhiteSpace(res.StandardOutput) ? "操作已完成。" : res.StandardOutput.Trim());
            Close();
        }
        else
        {
            await UiKit.ShowInfoAsync(this, "锁操作失败", res.StandardError);
        }
    }
}
