using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrossSvn.Core.Ipc;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// TortoiseSVN-style "Add to Ignore List" dialog invoked from shell context menu (`--command ignore --path ...`).
/// Supports ignoring by exact filename(s), file extension (`*.ext`), or custom glob pattern, using either
/// `svn:ignore` on the parent folder or `svn:global-ignores` inherited across subdirectories.
/// </summary>
public sealed class AddIgnoreWindow : Window
{
    private readonly IReadOnlyList<string> _targets;
    private readonly RadioButton _exactNameRadio;
    private readonly RadioButton _extWildcardRadio;
    private readonly RadioButton _customPatternRadio;
    private readonly TextBox _customPatternBox;
    private readonly RadioButton _svnIgnoreRadio;
    private readonly RadioButton _globalIgnoreRadio;
    private readonly CheckBox _recursiveCheck;
    private readonly TextBlock _statusText;
    private readonly Button _applyBtn;

    public AddIgnoreWindow(IReadOnlyList<string> rawPaths)
    {
        _targets = rawPaths
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var primary = _targets.FirstOrDefault() ?? Environment.CurrentDirectory;
        Title = $"CrossSVN - 加入忽略列表 - { primary }";
        Width = 560;
        Height = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var names = _targets.Select(Path.GetFileName).Where(static n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).ToList();
        var exts = _targets
            .Where(File.Exists)
            .Select(Path.GetExtension)
            .Where(static e => !string.IsNullOrEmpty(e))
            .Select(static e => $"*{e}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var exactPreview = names.Count <= 3
            ? string.Join(", ", names)
            : $"{string.Join(", ", names.Take(3))} 等 {names.Count} 项";
        var extPreview = exts.Count > 0 ? string.Join(", ", exts) : "*.ext";

        _exactNameRadio = new RadioButton
        {
            GroupName = "IgnoreRuleKind",
            Content = $"仅忽略选中名称: {exactPreview}",
            IsChecked = true
        };

        _extWildcardRadio = new RadioButton
        {
            GroupName = "IgnoreRuleKind",
            Content = $"按扩展名忽略同类文件: {extPreview}",
            IsEnabled = exts.Count > 0
        };

        _customPatternRadio = new RadioButton
        {
            GroupName = "IgnoreRuleKind",
            Content = "自定义通配符规则 (每行或空格分隔):"
        };

        _customPatternBox = new TextBox
        {
            Text = exts.Count > 0 ? exts[0] : (names.FirstOrDefault() ?? "*"),
            IsEnabled = false,
            Margin = new Thickness(24, 0, 0, 0)
        };
        _customPatternRadio.IsCheckedChanged += (_, _) =>
        {
            _customPatternBox.IsEnabled = _customPatternRadio.IsChecked == true;
        };

        _svnIgnoreRadio = new RadioButton
        {
            GroupName = "IgnorePropScope",
            Content = "写入所在父目录 svn:ignore（仅对当前层级生效，推荐）",
            IsChecked = true
        };

        _globalIgnoreRadio = new RadioButton
        {
            GroupName = "IgnorePropScope",
            Content = "写入 svn:global-ignores（自动向下继承到所有子目录）"
        };

        _recursiveCheck = new CheckBox
        {
            Content = "递归写入所有已受控子目录 (-R)",
            IsChecked = false
        };

        _statusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85,
            Text = $"目标目录: {Path.GetDirectoryName(primary) ?? primary}"
        };

        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());
        _applyBtn = UiKit.MakePrimaryButton("写入忽略属性", async (_, _) => await ApplyIgnoreAsync(names!, exts));

        var form = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = "请选择要加入 SVN 忽略列表的匹配方式：",
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 14
                },
                UiKit.MakeCard(new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        _exactNameRadio,
                        _extWildcardRadio,
                        _customPatternRadio,
                        _customPatternBox
                    }
                }, new Thickness(12)),
                UiKit.MakeCard(new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        _svnIgnoreRadio,
                        _globalIgnoreRadio,
                        _recursiveCheck
                    }
                }, new Thickness(12)),
                _statusText
            }
        };

        var bottom = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelBtn, _applyBtn }
        };
        DockPanel.SetDock(bottom, Dock.Bottom);

        var root = new DockPanel
        {
            Margin = new Thickness(14),
            Children = { bottom, form }
        };
        Content = root;
    }

    private async Task ApplyIgnoreAsync(IReadOnlyList<string> exactNames, IReadOnlyList<string> extPatterns)
    {
        if (_targets.Count == 0)
        {
            Close();
            return;
        }

        _applyBtn.IsEnabled = false;
        bool useGlobal = _globalIgnoreRadio.IsChecked == true;
        bool recursive = _recursiveCheck.IsChecked == true;

        try
        {
            // Group targets by parent directory (walking up to nearest versioned ancestor if parent itself is unversioned)
            var byDir = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var target in _targets)
            {
                var (propDir, relFirstSegment) = ResolveNearestVersionedParent(target);
                if (string.IsNullOrEmpty(propDir))
                {
                    _statusText.Text = $"错误：未找到有效的工作副本根目录 ({target})。";
                    _statusText.Foreground = UiKit.ThemeBrush("DangerTextBrush", "#CC0000");
                    _applyBtn.IsEnabled = true;
                    return;
                }

                if (!byDir.TryGetValue(propDir, out var patterns))
                {
                    patterns = new HashSet<string>(StringComparer.Ordinal);
                    byDir[propDir] = patterns;
                }

                if (_customPatternRadio.IsChecked == true)
                {
                    foreach (var tok in (_customPatternBox.Text ?? string.Empty)
                             .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        patterns.Add(tok);
                    }
                }
                else if (_extWildcardRadio.IsChecked == true && extPatterns.Count > 0)
                {
                    var ext = Path.GetExtension(target);
                    if (!string.IsNullOrEmpty(ext))
                        patterns.Add($"*{ext}");
                    else if (!string.IsNullOrEmpty(relFirstSegment))
                        patterns.Add(relFirstSegment);
                }
                else if (!string.IsNullOrEmpty(relFirstSegment))
                {
                    patterns.Add(relFirstSegment);
                }
            }

            foreach (var (dir, patterns) in byDir)
            {
                foreach (var pat in patterns)
                {
                    var res = await AppRuntime.Instance.Svn.AddIgnorePatternAsync(
                        dir,
                        pat,
                        recursive: recursive,
                        useGlobalIgnoresProp: useGlobal);
                    if (!res.IsSuccess)
                    {
                        _statusText.Text = $"写入忽略属性失败: {res.StandardError}";
                        _statusText.Foreground = UiKit.ThemeBrush("DangerTextBrush", "#CC0000");
                        _applyBtn.IsEnabled = true;
                        return;
                    }
                }

                ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(dir);
            }

            Close();
        }
        catch (Exception ex)
        {
            _statusText.Text = $"异常: {ex.Message}";
            _statusText.Foreground = UiKit.ThemeBrush("DangerTextBrush", "#CC0000");
            _applyBtn.IsEnabled = true;
        }
    }

    private static (string? VersionedDir, string? ChildNameToIgnore) ResolveNearestVersionedParent(string fullItemPath)
    {
        if (!CacheDaemonServer.TryResolveActualWcRoot(fullItemPath, out var wcRoot))
            return (null, null);

        var knownNodes = Core.Cache.SqliteCacheService.ScanWcDbTrackedNodesFast(wcRoot);
        var curItem = fullItemPath;
        var parent = Path.GetDirectoryName(curItem);

        while (!string.IsNullOrEmpty(parent) &&
               (string.Equals(parent, wcRoot, StringComparison.OrdinalIgnoreCase) ||
                parent.StartsWith(wcRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            if (string.Equals(parent, wcRoot, StringComparison.OrdinalIgnoreCase) ||
                knownNodes.ContainsKey(parent))
            {
                return (parent, Path.GetFileName(curItem));
            }

            curItem = parent;
            parent = Path.GetDirectoryName(curItem);
        }

        return (wcRoot, Path.GetFileName(fullItemPath));
    }
}
