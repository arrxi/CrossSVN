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
/// SVN Inspector & Structured Property Form Editor (PRD Section 3 & FR-06-02 P1):
/// 1. SVN Metadata Overview (replaces Windows Explorer Property Sheet tab on macOS/Linux)
/// 2. Visual `svn:externals` Data Table + One-Click Pin Revisions
/// 3. Standard `svn:*` Switches & Dropdowns (`needs-lock`, `executable`, `eol-style`, `keywords`, `ignore`)
/// 4. Team `tsvn:*` / `tsvn:autoprops` & `bugtraq:*` Form + Raw Property Key-Value Editor
/// </summary>
public sealed class PropertyInspectorWindow : Window
{
    public sealed class RawPropRow
    {
        public required string Key { get; init; }
        public required string Value { get; init; }
    }

    private readonly string _targetPath;
    private SvnInfo? _svnInfo;
    private Dictionary<string, string> _props = new(StringComparer.OrdinalIgnoreCase);

    private readonly TextBlock _metadataSummary;
    private readonly ObservableCollection<SvnExternalItem> _externals = [];
    private readonly ObservableCollection<RawPropRow> _rawProps = [];

    // Standard svn:* controls
    private readonly CheckBox _needsLockCheck;
    private readonly CheckBox _executableCheck;
    private readonly ComboBox _eolStyleCombo;
    private readonly CheckBox _kwIdCheck;
    private readonly CheckBox _kwRevCheck;
    private readonly CheckBox _kwAuthorCheck;
    private readonly CheckBox _kwDateCheck;
    private readonly TextBox _ignoreBox;
    private readonly CheckBox _recursiveApplyCheck;

    // Team tsvn:* & bugtraq:* controls
    private readonly TextBox _logMinSizeBox;
    private readonly TextBox _lockMinSizeBox;
    private readonly TextBox _logTemplateBox;
    private readonly TextBox _autoPropsBox;
    private readonly TextBox _bugtraqUrlBox;
    private readonly TextBox _bugtraqMsgBox;
    private readonly CheckBox _bugtraqWarnCheck;

    public PropertyInspectorWindow(string targetPath)
    {
        _targetPath = Path.GetFullPath(targetPath);
        Title = $"CrossSVN - 属性与元数据检视器 (SVN Inspector & Properties) - {_targetPath}";
        Width = 900;
        Height = 650;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _metadataSummary = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 22 };

        _needsLockCheck = new CheckBox { Content = "svn:needs-lock — 强制排他锁保护（未加锁时本地文件自动设为只读，美术/配表资产必选）" };
        _executableCheck = new CheckBox { Content = "svn:executable — 赋予脚本跨平台可执行权限位 (+x)" };
        _eolStyleCombo = new ComboBox
        {
            ItemsSource = new[] { "(不指定)", "native", "LF", "CRLF", "CR" },
            SelectedIndex = 0,
            Width = 180
        };
        _kwIdCheck = new CheckBox { Content = "Id" };
        _kwRevCheck = new CheckBox { Content = "Revision" };
        _kwAuthorCheck = new CheckBox { Content = "Author" };
        _kwDateCheck = new CheckBox { Content = "Date" };
        _ignoreBox = new TextBox { AcceptsReturn = true, Height = 100, Watermark = "每行一个忽略通配符，如 *.tmp / Library / Temp" };
        _recursiveApplyCheck = new CheckBox { Content = "递归应用到所有子目录及子文件 (-R)" };

        _logMinSizeBox = new TextBox { Width = 100, Watermark = "如 10" };
        _lockMinSizeBox = new TextBox { Width = 100, Watermark = "如 5" };
        _logTemplateBox = new TextBox { AcceptsReturn = true, Height = 65, Watermark = "提交日志默认填充模板 (tsvn:logtemplate)..." };
        _autoPropsBox = new TextBox { AcceptsReturn = true, Height = 85, Watermark = "例如:\n*.png = svn:needs-lock=*\n*.xlsx = svn:needs-lock=*" };
        _bugtraqUrlBox = new TextBox { Watermark = "工单跳转链接模板，例如 https://jira.company.com/browse/%BUGID%" };
        _bugtraqMsgBox = new TextBox { Width = 260, Watermark = "例如 Issue: %BUGID%" };
        _bugtraqWarnCheck = new CheckBox { Content = "未填工单号时弹窗预警 (bugtraq:warnifnoissue)" };

        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "元数据检视 (SVN Inspector)", Content = BuildMetadataTab() },
                new TabItem { Header = "外部引用表格 (svn:externals)", Content = BuildExternalsTab() },
                new TabItem { Header = "标准属性开关 (svn:*)", Content = BuildStandardPropsTab() },
                new TabItem { Header = "团队规范与自动加锁 (tsvn:* / bugtraq:*)", Content = BuildTeamRulesTab() }
            }
        };

        var closeBtn = UiKit.MakeButton("关闭窗口", (_, _) => Close());

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children = { closeBtn },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                tabs
            }
        };

        Opened += async (_, _) => await ReloadAllAsync();
    }

    private Control BuildMetadataTab()
    {
        var rawList = new ListBox
        {
            ItemsSource = _rawProps,
            Height = 200,
            ItemTemplate = new FuncDataTemplate<RawPropRow>((r, _) =>
            {
                if (r is null) return new Panel();
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*"), Margin = new Thickness(4, 2) };
                g.Children.Add(new TextBlock { Text = r.Key, FontWeight = FontWeight.Bold, Foreground = UiKit.ThemeBrush("AccentRevBrush") });
                var valTxt = new TextBlock { Text = r.Value.Replace("\r", "").Replace("\n", " ⏎ "), TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(valTxt, 1);
                g.Children.Add(valTxt);
                return g;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(rawList, ScrollBarVisibility.Disabled);

        var addCustomBtn = UiKit.MakeButton("+ 新增/编辑自定义键值属性...", async (_, _) =>
        {
            var key = await UiKit.PromptTextAsync(this, "设置 SVN 属性", "属性名称 (如 custom:tag):");
            if (string.IsNullOrWhiteSpace(key)) return;
            var val = await UiKit.PromptTextAsync(this, "设置 SVN 属性值", $"输入 {key} 的值:", _props.GetValueOrDefault(key.Trim()) ?? "");
            if (val is null) return;
            await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, key.Trim(), val, _recursiveApplyCheck.IsChecked == true);
            await ReloadAllAsync();
        });

        var delCustomBtn = UiKit.MakeButton("删除所选属性", async (_, _) =>
        {
            if (rawList.SelectedItem is not RawPropRow sel) return;
            await AppRuntime.Instance.Svn.DeletePropertyAsync(_targetPath, sel.Key, _recursiveApplyCheck.IsChecked == true);
            await ReloadAllAsync();
        });

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(10),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "Subversion 工作副本与节点元数据（对标系统文件属性 Subversion 页签）", FontWeight = FontWeight.Bold, FontSize = 14 },
                    UiKit.MakeCard(_metadataSummary, new Thickness(14)),
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                        Children =
                        {
                            new TextBlock { Text = "当前节点挂载的全部 SVN 属性键值对：", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                            new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { addCustomBtn }, [Grid.ColumnProperty] = 1 },
                            new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { delCustomBtn }, [Grid.ColumnProperty] = 2 }
                        }
                    },
                    UiKit.MakeSectionBorder(rawList)
                }
            }
        };
    }

    private Control BuildExternalsTab()
    {
        var extList = new ListBox
        {
            ItemsSource = _externals,
            ItemTemplate = new FuncDataTemplate<SvnExternalItem>((item, _) =>
            {
                if (item is null) return new Panel();
                var subBox = new TextBox { Text = item.LocalSubPath, Watermark = "本地子目录 (如 CommonLib)", Width = 170 };
                subBox.TextChanged += (_, _) => item.LocalSubPath = subBox.Text ?? "";

                var urlBox = new TextBox { Text = item.RemoteUrl, Watermark = "远端仓库 URL (支持 ^/ 相对路径)" };
                urlBox.TextChanged += (_, _) => item.RemoteUrl = urlBox.Text ?? "";

                var revBox = new TextBox { Text = item.PinnedRevision, Watermark = "固定Rev", Width = 90 };
                revBox.TextChanged += (_, _) => item.PinnedRevision = revBox.Text ?? "";

                var pegBox = new TextBox { Text = item.PegRevision, Watermark = "PegRev", Width = 90 };
                pegBox.TextChanged += (_, _) => item.PegRevision = pegBox.Text ?? "";

                var rmBtn = UiKit.MakeButton("移除", (_, _) => _externals.Remove(item));

                var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("180,*,100,100,Auto"), Margin = new Thickness(2, 3) };
                rowGrid.Children.Add(subBox);
                urlBox.Margin = new Thickness(6, 0);
                Grid.SetColumn(urlBox, 1);
                rowGrid.Children.Add(urlBox);

                revBox.Margin = new Thickness(0, 0, 6, 0);
                Grid.SetColumn(revBox, 2);
                rowGrid.Children.Add(revBox);

                pegBox.Margin = new Thickness(0, 0, 6, 0);
                Grid.SetColumn(pegBox, 3);
                rowGrid.Children.Add(pegBox);

                Grid.SetColumn(rmBtn, 4);
                rowGrid.Children.Add(rmBtn);
                return rowGrid;
            })
        };

        var addRowBtn = UiKit.MakeButton("+ 新增外部引用行", (_, _) =>
            _externals.Add(new SvnExternalItem { LocalSubPath = "Libs/SubModule", RemoteUrl = "^/trunk/Common" }));

        var pinAllBtn = UiKit.MakeButton("📌 自动查询并固化全部外部引用为当前 HEAD 版本", async (_, _) =>
        {
            foreach (var ext in _externals.ToList())
            {
                if (!string.IsNullOrWhiteSpace(ext.RemoteUrl) && !ext.RemoteUrl.StartsWith('^'))
                {
                    var info = await AppRuntime.Instance.Svn.GetInfoAsync(ext.RemoteUrl, "HEAD");
                    if (info?.Revision > 0)
                        ext.PinnedRevision = info.Revision.ToString();
                }
            }
            var snap = _externals.ToList();
            _externals.Clear();
            foreach (var s in snap) _externals.Add(s);
        });

        var saveExtBtn = UiKit.MakePrimaryButton("保存 svn:externals 表格", async (_, _) =>
        {
            var serialized = SvnExternalItem.SerializeAll(_externals);
            var res = string.IsNullOrWhiteSpace(serialized)
                ? await AppRuntime.Instance.Svn.DeletePropertyAsync(_targetPath, "svn:externals", false)
                : await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, "svn:externals", serialized + "\n", false);

            if (res.IsSuccess)
            {
                await ReloadAllAsync();
                await UiKit.ShowInfoAsync(this, "保存成功", "svn:externals 属性已更新（执行 SVN Update 后拉取生效，记得提交目录属性修改）。");
            }
            else
            {
                await UiKit.ShowInfoAsync(this, "保存失败", res.StandardError);
            }
        });

        return new DockPanel
        {
            Margin = new Thickness(10),
            Children =
            {
                new StackPanel
                {
                    Spacing = 8,
                    Margin = new Thickness(0, 0, 0, 8),
                    Children =
                    {
                        UiKit.MakeBanner("可视化管理 svn:externals：表格列依次为「本地挂载子目录 | 远端 URL | 固定 Revision (-r) | Peg Revision (@)」。"),
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { addRowBtn, pinAllBtn, saveExtBtn } }
                    },
                    [DockPanel.DockProperty] = Dock.Top
                },
                UiKit.MakeSectionBorder(extList)
            }
        };
    }

    private Control BuildStandardPropsTab()
    {
        var saveStdBtn = UiKit.MakePrimaryButton("应用标准 SVN 属性修改", async (_, _) =>
        {
            bool rec = _recursiveApplyCheck.IsChecked == true;
            bool isFile = File.Exists(_targetPath);

            if (isFile || rec)
            {
                if (_needsLockCheck.IsChecked == true)
                    await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, "svn:needs-lock", "*", rec);
                else if (_props.ContainsKey("svn:needs-lock"))
                    await AppRuntime.Instance.Svn.DeletePropertyAsync(_targetPath, "svn:needs-lock", rec);

                if (_executableCheck.IsChecked == true)
                    await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, "svn:executable", "*", rec);
                else if (_props.ContainsKey("svn:executable"))
                    await AppRuntime.Instance.Svn.DeletePropertyAsync(_targetPath, "svn:executable", rec);

                if (_eolStyleCombo.SelectedIndex > 0 && _eolStyleCombo.SelectedItem is string eol)
                    await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, "svn:eol-style", eol, rec);

                var kws = new List<string>();
                if (_kwIdCheck.IsChecked == true) kws.Add("Id");
                if (_kwRevCheck.IsChecked == true) kws.Add("Revision");
                if (_kwAuthorCheck.IsChecked == true) kws.Add("Author");
                if (_kwDateCheck.IsChecked == true) kws.Add("Date");
                if (kws.Count > 0)
                    await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, "svn:keywords", string.Join(" ", kws), rec);
            }

            if (Directory.Exists(_targetPath))
            {
                var igText = (_ignoreBox.Text ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(igText))
                    await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, "svn:ignore", igText + "\n", rec);
            }

            await ReloadAllAsync();
            await UiKit.ShowInfoAsync(this, "属性已更新", "标准 SVN 属性表单已写入本地工作副本。");
        });

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(12),
                Spacing = 12,
                Children =
                {
                    _needsLockCheck,
                    _executableCheck,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock { Text = "换行符规范 (svn:eol-style):", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold },
                            _eolStyleCombo
                        }
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock { Text = "关键字自动展开 (svn:keywords):", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold },
                            _kwIdCheck, _kwRevCheck, _kwAuthorCheck, _kwDateCheck
                        }
                    },
                    new TextBlock { Text = "目录忽略通配符列表 (svn:ignore):", FontWeight = FontWeight.SemiBold },
                    _ignoreBox,
                    _recursiveApplyCheck,
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { saveStdBtn } }
                }
            }
        };
    }

    private Control BuildTeamRulesTab()
    {
        var fillGamePresetBtn = UiKit.MakeButton("⚡ 一键填入游戏美术/配表资产自动加锁模板 (tsvn:autoprops)", (_, _) =>
        {
            _autoPropsBox.Text =
                "*.png = svn:needs-lock=*\n" +
                "*.psd = svn:needs-lock=*\n" +
                "*.fbx = svn:needs-lock=*\n" +
                "*.prefab = svn:needs-lock=*\n" +
                "*.uasset = svn:needs-lock=*\n" +
                "*.xlsx = svn:needs-lock=*\n" +
                "*.sh = svn:eol-style=LF;svn:executable=*";
        });

        var saveTeamBtn = UiKit.MakePrimaryButton("保存团队规范与工单联动属性", async (_, _) =>
        {
            if (!Directory.Exists(_targetPath))
            {
                await UiKit.ShowInfoAsync(this, "提示", "tsvn:* 与 bugtraq:* 团队规范属性需设置在文件夹上。");
                return;
            }

            async Task SetOrIgnore(string k, string? v)
            {
                if (!string.IsNullOrWhiteSpace(v))
                    await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, k, v.Trim(), false);
            }

            await SetOrIgnore("tsvn:logminsize", _logMinSizeBox.Text);
            await SetOrIgnore("tsvn:lockmsgminsize", _lockMinSizeBox.Text);
            await SetOrIgnore("tsvn:logtemplate", _logTemplateBox.Text);
            await SetOrIgnore("tsvn:autoprops", _autoPropsBox.Text);
            await SetOrIgnore("bugtraq:url", _bugtraqUrlBox.Text);
            await SetOrIgnore("bugtraq:message", _bugtraqMsgBox.Text);
            await AppRuntime.Instance.Svn.SetPropertyAsync(_targetPath, "bugtraq:warnifnoissue", _bugtraqWarnCheck.IsChecked == true ? "true" : "false", false);

            await ReloadAllAsync();
            await UiKit.ShowInfoAsync(this, "团队规范已保存", "tsvn:* 与 bugtraq:* 属性已写入目录（Windows TortoiseSVN 与 macOS CrossSVN 成员均可自动识别）。");
        });

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(12),
                Spacing = 10,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 16,
                        Children =
                        {
                            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = "最小提交字数 (tsvn:logminsize):", VerticalAlignment = VerticalAlignment.Center }, _logMinSizeBox } },
                            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = "最小加锁字数 (tsvn:lockmsgminsize):", VerticalAlignment = VerticalAlignment.Center }, _lockMinSizeBox } }
                        }
                    },
                    new TextBlock { Text = "默认提交日志模板 (tsvn:logtemplate):", FontWeight = FontWeight.SemiBold },
                    _logTemplateBox,
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            new TextBlock { Text = "新建资产自动附加属性规则 (tsvn:autoprops):", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                            new StackPanel { Children = { fillGamePresetBtn }, [Grid.ColumnProperty] = 1 }
                        }
                    },
                    _autoPropsBox,
                    new Separator(),
                    new TextBlock { Text = "工单系统联动 (bugtraq:* 100% 兼容 Jira / 禅道 / GitLab / 飞书项目):", FontWeight = FontWeight.SemiBold },
                    _bugtraqUrlBox,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { _bugtraqMsgBox, _bugtraqWarnCheck } },
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { saveTeamBtn } }
                }
            }
        };
    }

    private async Task ReloadAllAsync()
    {
        _svnInfo = await AppRuntime.Instance.Svn.GetInfoAsync(_targetPath);
        _props = await AppRuntime.Instance.Svn.GetPropertiesAsync(_targetPath);

        if (_svnInfo is not null)
        {
            _metadataSummary.Text =
                $"本地路径: {_svnInfo.Path} ({_svnInfo.NodeKind})\n" +
                $"远端 URL: {_svnInfo.Url}\n" +
                $"仓库根地址: {_svnInfo.RepositoryRoot} (UUID: {_svnInfo.RepositoryUuid})\n" +
                $"工作副本根目录: {_svnInfo.WorkingCopyRoot ?? "-"} | 粘滞深度 (Depth): {_svnInfo.Depth}\n" +
                $"当前基准版本: r{_svnInfo.Revision} | 最后修改: r{_svnInfo.LastChangedRev} by {_svnInfo.LastChangedAuthor} ({_svnInfo.LastChangedDate?.ToLocalTime():yyyy-MM-dd HH:mm:ss})\n" +
                $"排他锁状态: {(string.IsNullOrEmpty(_svnInfo.LockOwner) ? "未锁定" : $"已由 {_svnInfo.LockOwner} 锁定 — {_svnInfo.LockComment}")}";
        }
        else
        {
            _metadataSummary.Text = $"当前路径尚未纳入 SVN 版本控制: {_targetPath}";
        }

        _rawProps.Clear();
        foreach (var (k, v) in _props.OrderBy(x => x.Key))
            _rawProps.Add(new RawPropRow { Key = k, Value = v });

        _externals.Clear();
        foreach (var ext in SvnExternalItem.ParseAll(_props.GetValueOrDefault("svn:externals")))
            _externals.Add(ext);

        _needsLockCheck.IsChecked = _props.ContainsKey("svn:needs-lock");
        _executableCheck.IsChecked = _props.ContainsKey("svn:executable");
        var eol = _props.GetValueOrDefault("svn:eol-style");
        _eolStyleCombo.SelectedItem = !string.IsNullOrEmpty(eol) ? eol : "(不指定)";

        var kw = _props.GetValueOrDefault("svn:keywords") ?? string.Empty;
        _kwIdCheck.IsChecked = kw.Contains("Id", StringComparison.OrdinalIgnoreCase);
        _kwRevCheck.IsChecked = kw.Contains("Rev", StringComparison.OrdinalIgnoreCase);
        _kwAuthorCheck.IsChecked = kw.Contains("Author", StringComparison.OrdinalIgnoreCase);
        _kwDateCheck.IsChecked = kw.Contains("Date", StringComparison.OrdinalIgnoreCase);

        _ignoreBox.Text = _props.GetValueOrDefault("svn:ignore") ?? string.Empty;
        _logMinSizeBox.Text = _props.GetValueOrDefault("tsvn:logminsize") ?? string.Empty;
        _lockMinSizeBox.Text = _props.GetValueOrDefault("tsvn:lockmsgminsize") ?? string.Empty;
        _logTemplateBox.Text = _props.GetValueOrDefault("tsvn:logtemplate") ?? string.Empty;
        _autoPropsBox.Text = _props.GetValueOrDefault("tsvn:autoprops") ?? string.Empty;
        _bugtraqUrlBox.Text = _props.GetValueOrDefault("bugtraq:url") ?? string.Empty;
        _bugtraqMsgBox.Text = _props.GetValueOrDefault("bugtraq:message") ?? string.Empty;
        _bugtraqWarnCheck.IsChecked = string.Equals(_props.GetValueOrDefault("bugtraq:warnifnoissue"), "true", StringComparison.OrdinalIgnoreCase);
    }
}
