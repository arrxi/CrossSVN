using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Branch / Tag Creation (with `--pin-externals`) & Branch Switch Dialog (FR-04-02, FR-04-03 P1).
/// </summary>
public sealed class BranchSwitchWindow : Window
{
    private readonly string _wcPath;
    private string _sourceUrl = string.Empty;
    private string _repoRoot = string.Empty;

    // Branch/Tag controls
    private readonly TextBlock _fromUrlLabel;
    private readonly AutoCompleteBox _toBranchUrlBox;
    private readonly ComboBox _baseSourceCombo;
    private readonly TextBox _specificRevBox;
    private readonly CheckBox _pinExternalsCheck;
    private readonly CheckBox _switchImmediatelyCheck;
    private readonly TextBox _branchLogBox;

    // Switch controls
    private readonly AutoCompleteBox _switchTargetUrlBox;
    private readonly TextBox _switchRevBox;
    private readonly CheckBox _ignoreAncestryCheck;

    public BranchSwitchWindow(string workingCopyPath, bool initialSwitchTab = false)
    {
        _wcPath = Path.GetFullPath(workingCopyPath);
        Title = $"CrossSVN - 分支、标签与切换中心 (Branch / Tag / Switch) - {_wcPath}";
        Width = 760;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var recentUrls = AppRuntime.Instance.Config.Current.RecentRepositoryUrls;

        _fromUrlLabel = new TextBlock { FontWeight = FontWeight.SemiBold, Foreground = UiKit.ThemeBrush("AccentRevBrush") };
        _toBranchUrlBox = new AutoCompleteBox
        {
            ItemsSource = recentUrls,
            FilterMode = AutoCompleteFilterMode.Contains,
            Watermark = "目标分支或标签 URL，例如 .../branches/feature_x 或 .../tags/v1.0.0"
        };

        _baseSourceCombo = new ComboBox
        {
            ItemsSource = new[]
            {
                "远端仓库最新 HEAD 版本 (推荐，直接服务端秒建)",
                "远端指定历史版本号 (Specific Revision)",
                "当前本地工作副本状态 (Working Copy，包含本地混合改动)"
            },
            SelectedIndex = 0,
            Width = 360
        };
        _specificRevBox = new TextBox { Width = 110, Watermark = "输入版本号", IsEnabled = false };
        _baseSourceCombo.SelectionChanged += (_, _) => _specificRevBox.IsEnabled = _baseSourceCombo.SelectedIndex == 1;

        _pinExternalsCheck = new CheckBox
        {
            Content = "📌 自动固定外部引用版本 (Pin svn:externals — 打发布 Tag 强烈建议勾选，固化全部动态依赖版本号)",
            IsChecked = true
        };
        _switchImmediatelyCheck = new CheckBox
        {
            Content = "创建完成后立即将当前本地目录 Switch 切换至新分支",
            IsChecked = false
        };
        _branchLogBox = new TextBox
        {
            AcceptsReturn = true,
            Height = 85,
            Watermark = "请输入创建分支/标签的提交说明..."
        };

        _switchTargetUrlBox = new AutoCompleteBox
        {
            ItemsSource = recentUrls,
            FilterMode = AutoCompleteFilterMode.Contains,
            Watermark = "输入要切换至的目标分支或标签完整 URL..."
        };
        _switchRevBox = new TextBox { Text = "HEAD", Width = 120 };
        _ignoreAncestryCheck = new CheckBox { Content = "忽略分支血缘祖先校验 (--ignore-ancestry)" };

        var tabs = new TabControl
        {
            SelectedIndex = initialSwitchTab ? 1 : 0,
            Items =
            {
                new TabItem { Header = "创建分支 / 发布标签 (Branch / Tag)", Content = BuildBranchTab() },
                new TabItem { Header = "切换本地分支路径 (SVN Switch)", Content = BuildSwitchTab() }
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children = { tabs }
        };

        Opened += async (_, _) => await LoadWcInfoAsync();
    }

    private Control BuildBranchTab()
    {
        var createBtn = UiKit.MakePrimaryButton("创建分支 / 标签", (_, _) => RunCreateBranchOrTag());
        var browseRepoBtn = UiKit.MakeButton("打开版本浏览器查看路径...", (_, _) =>
            new RepoBrowserWindow(string.IsNullOrEmpty(_repoRoot) ? _wcPath : _repoRoot).Show(this));
        var closeBtn = UiKit.MakeButton("关闭", (_, _) => Close());

        return new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children = { browseRepoBtn, closeBtn, createBtn },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new ScrollViewer
                {
                    Content = new StackPanel
                    {
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock { Text = "源路径 URL (From WC / URL):", FontWeight = FontWeight.SemiBold },
                            UiKit.MakeCard(_fromUrlLabel, new Thickness(10, 7)),
                            new TextBlock { Text = "目标分支 / 标签 URL (To URL):", FontWeight = FontWeight.SemiBold },
                            _toBranchUrlBox,
                            new StackPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Spacing = 10,
                                Children =
                                {
                                    new TextBlock { Text = "副本基准源:", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold },
                                    _baseSourceCombo,
                                    _specificRevBox
                                }
                            },
                            _pinExternalsCheck,
                            _switchImmediatelyCheck,
                            new TextBlock { Text = "提交日志说明:", FontWeight = FontWeight.SemiBold },
                            _branchLogBox
                        }
                    }
                }
            }
        };
    }

    private Control BuildSwitchTab()
    {
        var runSwitchBtn = UiKit.MakePrimaryButton("立即切换分支 (Switch)", (_, _) =>
        {
            var url = _switchTargetUrlBox.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(url)) return;
            var rev = _switchRevBox.Text?.Trim() ?? "HEAD";
            bool ignoreAnc = _ignoreAncestryCheck.IsChecked == true;

            var progWin = new ProgressWindow(
                $"切换分支至 {url}",
                _wcPath,
                (prog, ct) => AppRuntime.Instance.Svn.SwitchAsync(_wcPath, url, rev, ignoreAnc, prog, ct),
                autoPromptConflicts: true);
            UiKit.ShowStandaloneAndClose(progWin, this);
        });

        return new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { UiKit.MakeButton("关闭", (_, _) => Close()), runSwitchBtn },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        UiKit.MakeBanner("SVN Switch 会将本地工作副本（或单独某个子目录）平滑热切换至目标分支 URL，仅增量传输有差异的文件。"),
                        new TextBlock { Text = $"本地工作副本路径: {_wcPath}", FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = "切换至远端目标 URL:", FontWeight = FontWeight.SemiBold },
                        _switchTargetUrlBox,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 12,
                            Children =
                            {
                                new TextBlock { Text = "目标 Revision:", VerticalAlignment = VerticalAlignment.Center },
                                _switchRevBox,
                                _ignoreAncestryCheck
                            }
                        }
                    }
                }
            }
        };
    }

    private async Task LoadWcInfoAsync()
    {
        var info = await AppRuntime.Instance.Svn.GetInfoAsync(_wcPath);
        if (info is not null)
        {
            _sourceUrl = info.Url;
            _repoRoot = info.RepositoryRoot;
            _fromUrlLabel.Text = _sourceUrl;

            // Pre-suggest `/branches/` sibling URL if source contains `/trunk`
            if (_sourceUrl.Contains("/trunk", StringComparison.OrdinalIgnoreCase))
            {
                _toBranchUrlBox.Text = _sourceUrl.Replace("/trunk", $"/branches/feature_{DateTime.Now:MMdd}", StringComparison.OrdinalIgnoreCase);
                _switchTargetUrlBox.Text = _sourceUrl.Replace("/trunk", "/branches/", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                _toBranchUrlBox.Text = $"{_repoRoot.TrimEnd('/')}/branches/new_branch";
                _switchTargetUrlBox.Text = _sourceUrl;
            }
        }
        else
        {
            _fromUrlLabel.Text = "未检测到有效受控目录";
        }
    }

    private void RunCreateBranchOrTag()
    {
        var toUrl = _toBranchUrlBox.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(toUrl)) return;

        var msg = (_branchLogBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(msg))
            msg = $"Create branch/tag {toUrl}";

        string source = _baseSourceCombo.SelectedIndex == 2 ? _wcPath : _sourceUrl;
        string? rev = _baseSourceCombo.SelectedIndex switch
        {
            0 => "HEAD",
            1 => _specificRevBox.Text?.Trim(),
            _ => null
        };

        bool pinExt = _pinExternalsCheck.IsChecked == true;
        string? switchAfter = _switchImmediatelyCheck.IsChecked == true ? _wcPath : null;

        AppRuntime.Instance.Config.AddRecentRepositoryUrl(toUrl);
        var progWin = new ProgressWindow(
            $"创建分支/标签 -> {toUrl}",
            _wcPath,
            (prog, ct) => AppRuntime.Instance.Svn.CreateBranchOrTagAsync(source, toUrl, msg, rev, pinExt, switchAfter, prog, ct));
        UiKit.ShowStandaloneAndClose(progWin, this);
    }
}
