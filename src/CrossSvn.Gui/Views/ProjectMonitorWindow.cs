using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

public sealed record MonitorCommitAlert(
    string TargetName,
    string UrlOrPath,
    long OldRevision,
    long NewRevision,
    string Author,
    string Message,
    DateTimeOffset DetectedAt);

/// <summary>
/// Background Repository Polling Service & OS Notification Dispatcher (FR-07-06 P2).
/// </summary>
public sealed class ProjectMonitorService
{
    public static ProjectMonitorService Instance { get; } = new();

    private DispatcherTimer? _timer;
    public ObservableCollection<MonitorCommitAlert> RecentAlerts { get; } = [];
    public event Action? PollCompleted;

    private ProjectMonitorService() { }

    public void StartOrUpdateTimer()
    {
        _timer?.Stop();
        int mins = Math.Clamp(AppRuntime.Instance.Config.Current.MonitorPollMinutes, 1, 120);
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(mins)
        };
        _timer.Tick += async (_, _) => await PollAllTargetsOnceAsync(notifyDesktop: true);
        if (AppRuntime.Instance.Config.Current.EnableTrayMonitor)
            _timer.Start();
    }

    public async Task<int> PollAllTargetsOnceAsync(bool notifyDesktop = true)
    {
        var targets = AppRuntime.Instance.Config.Current.WatchedTargets.Where(t => t.Enabled).ToList();
        int newCommitsFound = 0;

        foreach (var target in targets)
        {
            try
            {
                var info = await AppRuntime.Instance.Svn.GetInfoAsync(target.UrlOrPath, "HEAD");
                if (info is null) continue;

                long headRev = info.LastChangedRev ?? info.Revision;
                target.LastCheckedAt = DateTimeOffset.Now;

                if (target.LastKnownRevision <= 0)
                {
                    target.LastKnownRevision = headRev;
                    continue;
                }

                if (headRev > target.LastKnownRevision)
                {
                    long oldRev = target.LastKnownRevision;
                    target.LastKnownRevision = headRev;
                    newCommitsFound++;

                    var logs = await AppRuntime.Instance.Svn.GetLogAsync(target.UrlOrPath, headRev.ToString(), headRev.ToString(), limit: 1);
                    var topLog = logs.FirstOrDefault();
                    var alert = new MonitorCommitAlert(
                        TargetName: target.Name,
                        UrlOrPath: info.Url,
                        OldRevision: oldRev,
                        NewRevision: headRev,
                        Author: topLog?.Author ?? info.LastChangedAuthor ?? "-",
                        Message: (topLog?.Message ?? "").Replace("\r", "").Replace("\n", " "),
                        DetectedAt: DateTimeOffset.Now);

                    Dispatcher.UIThread.Post(() =>
                    {
                        RecentAlerts.Insert(0, alert);
                        if (RecentAlerts.Count > 100)
                            RecentAlerts.RemoveAt(RecentAlerts.Count - 1);
                        if (notifyDesktop)
                            ShowToastNotification(alert);
                    });
                }
            }
            catch
            {
                // Ignore transient offline errors during background polling
            }
        }

        AppRuntime.Instance.Config.Save();
        PollCompleted?.Invoke();
        return newCommitsFound;
    }

    private static void ShowToastNotification(MonitorCommitAlert alert)
    {
        // Trigger native OS notification on macOS / Linux if available
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var safeTitle = $"CrossSVN: {alert.TargetName} 新提交 r{alert.NewRevision}".Replace("\"", "'");
                var safeBody = $"{alert.Author}: {alert.Message}".Replace("\"", "'");
                Process.Start(new ProcessStartInfo("osascript")
                {
                    ArgumentList = { "-e", $"display notification \"{safeBody}\" with title \"{safeTitle}\"" },
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                Process.Start(new ProcessStartInfo("notify-send")
                {
                    ArgumentList = { $"CrossSVN 新提交 r{alert.NewRevision} ({alert.TargetName})", $"{alert.Author}: {alert.Message}" },
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
        }
        catch
        {
        }

        // Also show clickable cross-platform floating banner toast in bottom-right corner (click -> open Diff!)
        var toast = new Window
        {
            Title = $"CrossSVN 新提交提醒 - {alert.TargetName}",
            Width = 380,
            Height = 135,
            SystemDecorations = SystemDecorations.BorderOnly,
            Topmost = true,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };

        var screen = toast.Screens.Primary;
        if (screen is not null)
        {
            var area = screen.WorkingArea;
            toast.Position = new PixelPoint(area.Right - 400, area.Bottom - 165);
        }

        var viewDiffBtn = UiKit.MakePrimaryButton($"查看 r{alert.NewRevision} 改动 Diff", (_, _) =>
        {
            new CompareRevisionsWindow(alert.UrlOrPath, alert.OldRevision.ToString(), alert.NewRevision.ToString()).Show();
            toast.Close();
        });
        var dismissBtn = UiKit.MakeButton("忽略", (_, _) => toast.Close());

        toast.Content = UiKit.MakeCard(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = $"🔔 [{alert.TargetName}] 检测到新提交 r{alert.NewRevision} ({alert.Author})", FontWeight = FontWeight.Bold },
                new TextBlock { Text = string.IsNullOrEmpty(alert.Message) ? "(无提交备注)" : alert.Message, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 6, Children = { dismissBtn, viewDiffBtn } }
            }
        }, new Thickness(12));

        toast.Show();
        var autoClose = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        autoClose.Tick += (_, _) =>
        {
            autoClose.Stop();
            toast.Close();
        };
        autoClose.Start();
    }
}

/// <summary>
/// Project Monitor Management & Live Feed Window (FR-07-06 P2).
/// </summary>
public sealed class ProjectMonitorWindow : Window
{
    private readonly ObservableCollection<WatchedRepoTarget> _targets = [];
    private readonly TextBlock _statusLabel;

    public ProjectMonitorWindow()
    {
        Title = "CrossSVN - 菜单栏/系统托盘仓库监控器 (Project Monitor)";
        Width = 940;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        ReloadTargets();

        var cfg = AppRuntime.Instance.Config.Current;
        var enableTrayCheck = new CheckBox
        {
            Content = "启用后台定时轮询与系统托盘常驻图标（关闭窗口后继续在托盘监控）",
            IsChecked = cfg.EnableTrayMonitor
        };

        var pollCombo = new ComboBox
        {
            ItemsSource = new[] { 1, 5, 15, 30 },
            SelectedItem = new[] { 1, 5, 15, 30 }.Contains(cfg.MonitorPollMinutes) ? cfg.MonitorPollMinutes : 5,
            Width = 90
        };

        _statusLabel = new TextBlock { Text = "准备就绪", VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };

        void SaveMonitorConfig()
        {
            cfg.EnableTrayMonitor = enableTrayCheck.IsChecked == true;
            if (pollCombo.SelectedItem is int m) cfg.MonitorPollMinutes = m;
            AppRuntime.Instance.Config.Save();
            ProjectMonitorService.Instance.StartOrUpdateTimer();
            App.RefreshTrayIconState();
        }

        enableTrayCheck.IsCheckedChanged += (_, _) => SaveMonitorConfig();
        pollCombo.SelectionChanged += (_, _) => SaveMonitorConfig();

        var importWcBtn = UiKit.MakeButton("从已注册工作副本导入", async (_, _) =>
        {
            int added = 0;
            foreach (var wc in cfg.WorkingCopies)
            {
                var key = !string.IsNullOrEmpty(wc.RepositoryUrl) ? wc.RepositoryUrl : wc.Path;
                if (cfg.WatchedTargets.Any(x => string.Equals(x.UrlOrPath, key, StringComparison.OrdinalIgnoreCase)))
                    continue;
                cfg.WatchedTargets.Add(new WatchedRepoTarget { Name = wc.Alias, UrlOrPath = key, Enabled = true });
                added++;
            }
            AppRuntime.Instance.Config.Save();
            ReloadTargets();
            await UiKit.ShowInfoAsync(this, "导入完成", $"已新增 {added} 个仓库监控目标。");
        });

        var addUrlBtn = UiKit.MakeButton("+ 添加监控 URL / 目录...", async (_, _) =>
        {
            var url = await UiKit.PromptTextAsync(this, "添加仓库监控目标", "输入要轮询监控的 SVN 分支 URL 或本地工作副本路径：");
            if (string.IsNullOrWhiteSpace(url)) return;
            var name = Path.GetFileName(url.Trim().TrimEnd('/', '\\'));
            cfg.WatchedTargets.Add(new WatchedRepoTarget
            {
                Name = string.IsNullOrEmpty(name) ? "Repo" : name,
                UrlOrPath = url.Trim(),
                Enabled = true
            });
            AppRuntime.Instance.Config.Save();
            ReloadTargets();
        });

        var pollNowBtn = UiKit.MakePrimaryButton("📡 立即轮询检查新提交", async (_, _) =>
        {
            _statusLabel.Text = "正在轮询检查远端最新版本号...";
            int found = await ProjectMonitorService.Instance.PollAllTargetsOnceAsync(notifyDesktop: true);
            ReloadTargets();
            _statusLabel.Text = $"上次检查: {DateTime.Now:HH:mm:ss}（发现 {found} 个仓库有新提交）";
        });

        var targetList = new ListBox
        {
            ItemsSource = _targets,
            ItemTemplate = new FuncDataTemplate<WatchedRepoTarget>((t, _) =>
            {
                if (t is null) return new Panel();
                var delBtn = UiKit.MakeButton("移除", (_, _) =>
                {
                    cfg.WatchedTargets.Remove(t);
                    AppRuntime.Instance.Config.Save();
                    ReloadTargets();
                });

                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("180,*,150,Auto"), Margin = new Thickness(4, 3) };
                grid.Children.Add(new TextBlock { Text = $"📡 {t.Name}", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });

                var uTxt = new TextBlock { Text = t.UrlOrPath, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(uTxt, 1);
                grid.Children.Add(uTxt);

                var revTxt = new TextBlock
                {
                    Text = t.LastKnownRevision > 0 ? $"最新基线: r{t.LastKnownRevision}" : "待首次轮询",
                    Foreground = UiKit.ThemeBrush("AccentRevBrush", "#2563EB"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(revTxt, 2);
                grid.Children.Add(revTxt);

                Grid.SetColumn(delBtn, 3);
                grid.Children.Add(delBtn);
                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(targetList, ScrollBarVisibility.Disabled);

        var alertsList = new ListBox
        {
            ItemsSource = ProjectMonitorService.Instance.RecentAlerts,
            ItemTemplate = new FuncDataTemplate<MonitorCommitAlert>((a, _) =>
            {
                if (a is null) return new Panel();
                var diffBtn = UiKit.MakeButton("查看 Diff", (_, _) =>
                    new CompareRevisionsWindow(a.UrlOrPath, a.OldRevision.ToString(), a.NewRevision.ToString()).Show(this));

                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("150,110,*,Auto"), Margin = new Thickness(4, 3) };
                grid.Children.Add(new TextBlock { Text = $"[{a.DetectedAt:HH:mm:ss}] {a.TargetName}", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });

                var rTxt = new TextBlock { Text = $"r{a.OldRevision} → r{a.NewRevision}", Foreground = UiKit.ThemeBrush("SuccessTextBrush", "#15803D"), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(rTxt, 1);
                grid.Children.Add(rTxt);

                var mTxt = new TextBlock { Text = $"{a.Author}: {a.Message}", TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(mTxt, 2);
                grid.Children.Add(mTxt);

                Grid.SetColumn(diffBtn, 3);
                grid.Children.Add(diffBtn);
                return grid;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(alertsList, ScrollBarVisibility.Disabled);

        var split = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto,*"),
            Children =
            {
                UiKit.MakeSectionBorder(targetList),
                new TextBlock
                {
                    Text = "最近检测到的远端新提交动态（点击「查看 Diff」直接检视改动）：",
                    FontWeight = FontWeight.Bold,
                    Margin = new Thickness(0, 10, 0, 4),
                    [Grid.RowProperty] = 1
                },
                new Border
                {
                    Child = UiKit.MakeSectionBorder(alertsList),
                    [Grid.RowProperty] = 2
                }
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(14),
            Children =
            {
                new StackPanel
                {
                    Spacing = 8,
                    Margin = new Thickness(0, 0, 0, 10),
                    Children =
                    {
                        new WrapPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Children =
                            {
                                enableTrayCheck,
                                new Border { Width = 16 },
                                new TextBlock { Text = "轮询间隔(分钟):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                                pollCombo
                            }
                        },
                        new WrapPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Children =
                            {
                                pollNowBtn,
                                new Border { Width = 8 },
                                addUrlBtn,
                                new Border { Width = 8 },
                                importWcBtn,
                                new Border { Width = 14 },
                                _statusLabel
                            }
                        }
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                split
            }
        };
    }

    private void ReloadTargets()
    {
        _targets.Clear();
        foreach (var t in AppRuntime.Instance.Config.Current.WatchedTargets)
            _targets.Add(t);
    }
}
