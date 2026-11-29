using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// TortoiseSVN-style Checkout & Sparse Checkout Dialog (FR-02-01):
/// supports WC Format 31 default, SVN 1.15 Pristines-on-demand (Format 32) compatibility warning,
/// and a dedicated modal SparseItemsPickerWindow ("Choose Items...") for arbitrary nested folders & files.
/// </summary>
public sealed class CheckoutWindow : Window
{
    private readonly AutoCompleteBox _urlBox;
    private readonly TextBox _destBox;
    private readonly TextBox _revBox;
    private readonly ComboBox _depthCombo;
    private readonly CheckBox _pristinesOnDemandCheck;
    private readonly Border _format32Warning;
    private readonly TextBlock _sparseSummaryLabel;
    private readonly Button _clearSparseBtn;
    private List<string>? _selectedSparsePaths;

    public CheckoutWindow(string? initialUrl = null, string? initialDestPath = null)
    {
        Title = "检出 (Checkout) - CrossSVN";
        Width = 640;
        Height = 380;
        MinWidth = 540;
        MinHeight = 330;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var urls = AppRuntime.Instance.Config.Current.RecentRepositoryUrls;
        _urlBox = new AutoCompleteBox
        {
            ItemsSource = urls,
            FilterMode = AutoCompleteFilterMode.Contains,
            Text = initialUrl ?? urls.FirstOrDefault() ?? "svn://",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        if (string.IsNullOrWhiteSpace(initialUrl))
        {
            Opened += async (_, _) => await TryFillUrlFromClipboardAsync();
        }

        _destBox = new TextBox
        {
            Text = initialDestPath ?? Environment.CurrentDirectory,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var browseBtn = UiKit.MakeButton("...", async (_, _) =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择本地检出目录" });
            if (folders.Count > 0)
                _destBox.Text = folders[0].Path.LocalPath;
        });
        browseBtn.MinWidth = 34;

        _revBox = new TextBox { Text = "HEAD", Width = 120 };

        _depthCombo = new ComboBox
        {
            ItemsSource = new[]
            {
                "全部递归 (Infinity)",
                "仅直接子节点 (Immediates)",
                "仅当前层文件 (Files)",
                "仅空目录骨架 (Empty)"
            },
            SelectedIndex = 0,
            Width = 220
        };

        _format32Warning = UiKit.MakeBanner(
            "兼容性提示：启用 SVN 1.15 按需基底会将本地工作副本创建为 WC Format 32，可节省约 50% 磁盘占用，但仅支持 SVN 1.14 (Format 31) 的旧版工具将无法读写此目录。",
            BannerTone.Warning);
        _format32Warning.IsVisible = false;

        _pristinesOnDemandCheck = new CheckBox
        {
            Content = "启用 SVN 1.15 按需拉取基底文件 (WC Format 32，默认保持 1.14 Format 31 兼容)",
            IsChecked = false
        };
        _pristinesOnDemandCheck.IsCheckedChanged += (_, _) =>
            _format32Warning.IsVisible = _pristinesOnDemandCheck.IsChecked == true;

        var chooseItemsBtn = UiKit.MakeButton("选择项目 (Choose Items)...", async (_, _) => await OpenSparsePickerDialogAsync());

        _sparseSummaryLabel = new TextBlock
        {
            Text = "未限制子项（将按上方检出深度执行完整检出）",
            FontSize = 11.5,
            Opacity = 0.8,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _clearSparseBtn = UiKit.MakeLinkButton("清除选择", (_, _) =>
        {
            _selectedSparsePaths = null;
            UpdateSparseSummaryUi();
        }, bold: false);
        _clearSparseBtn.IsVisible = false;

        var startBtn = UiKit.MakePrimaryButton("确定(O)", (_, _) => StartCheckout());
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());
        cancelBtn.MinWidth = 76;

        var destGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        destGrid.Children.Add(_destBox);
        browseBtn.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(browseBtn, 1);
        destGrid.Children.Add(browseBtn);

        var repoGroup = UiKit.MakeGroupBox("版本库:", new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "版本库 URL:" },
                _urlBox,
                new TextBlock { Text = "检出目录:" },
                destGrid
            }
        });

        var sparseSummaryRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                _sparseSummaryLabel,
                new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { _clearSparseBtn }, [Grid.ColumnProperty] = 1 }
            }
        };

        var depthGroup = UiKit.MakeGroupBox("检出深度与版本:", new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 0), Children = { new TextBlock { Text = "检出深度:" }, _depthCombo } },
                        new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 0), Children = { new TextBlock { Text = "版本 (Revision):" }, _revBox } },
                        new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Children = { chooseItemsBtn } }
                    }
                },
                sparseSummaryRow,
                _pristinesOnDemandCheck,
                _format32Warning
            }
        });

        var bottomButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 6,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { startBtn, cancelBtn }
        };

        var root = new DockPanel { Margin = new Thickness(10), LastChildFill = true };
        DockPanel.SetDock(bottomButtons, Dock.Bottom);
        root.Children.Add(bottomButtons);
        root.Children.Add(new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 8,
                Children = { repoGroup, depthGroup }
            }
        });
        Content = root;
    }

    private async Task OpenSparsePickerDialogAsync()
    {
        var url = _urlBox.Text?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            await UiKit.ShowInfoAsync(this, "请先填写仓库 URL", "请先输入有效的 SVN 远端仓库 URL，再点击「选择项目」。");
            return;
        }

        var rev = _revBox.Text?.Trim() ?? "HEAD";
        var picker = new SparseItemsPickerWindow(url, rev, _selectedSparsePaths);
        var result = await picker.ShowDialog<SparseSelectionResult?>(this);
        if (result is null) return; // Cancelled

        if (result.IsFullCheckout)
        {
            _selectedSparsePaths = null;
        }
        else if (result.SelectedPaths.Count == 0)
        {
            _selectedSparsePaths = [];
            _depthCombo.SelectedIndex = 3; // Empty skeleton
        }
        else
        {
            _selectedSparsePaths = result.SelectedPaths.ToList();
        }
        UpdateSparseSummaryUi();
    }

    private void UpdateSparseSummaryUi()
    {
        if (_selectedSparsePaths is null)
        {
            _sparseSummaryLabel.Text = "未限制子项（将按上方检出深度执行完整检出）";
            _clearSparseBtn.IsVisible = false;
        }
        else if (_selectedSparsePaths.Count == 0)
        {
            _sparseSummaryLabel.Text = "已选 0 项（将仅检出空目录骨架）";
            _clearSparseBtn.IsVisible = true;
        }
        else
        {
            var preview = string.Join(", ", _selectedSparsePaths.Take(4));
            if (_selectedSparsePaths.Count > 4) preview += " ...";
            _sparseSummaryLabel.Text = $"已选 {_selectedSparsePaths.Count} 项稀疏检出: {preview}";
            _clearSparseBtn.IsVisible = true;
        }
    }

    private void StartCheckout()
    {
        var url = _urlBox.Text?.Trim() ?? string.Empty;
        var dest = _destBox.Text?.Trim() ?? string.Empty;
        var rev = _revBox.Text?.Trim() ?? "HEAD";
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(dest)) return;

        var depth = _depthCombo.SelectedIndex switch
        {
            1 => SvnDepth.Immediates,
            2 => SvnDepth.Files,
            3 => SvnDepth.Empty,
            _ => SvnDepth.Infinity
        };

        bool format32 = _pristinesOnDemandCheck.IsChecked == true;
        var sparseList = _selectedSparsePaths is { Count: > 0 } ? _selectedSparsePaths : null;

        var progWin = new ProgressWindow(
            $"检出 {url}",
            dest,
            (prog, ct) => AppRuntime.Instance.Svn.CheckoutAsync(url, dest, rev, depth, format32, sparseList, prog, ct));
        UiKit.ShowStandaloneAndClose(progWin, this);
    }

    private async Task TryFillUrlFromClipboardAsync()
    {
        try
        {
            var clipboard = GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            var raw = await clipboard.GetTextAsync();
            if (string.IsNullOrWhiteSpace(raw)) return;

            var candidate = raw.Trim();
            if (candidate.Contains('\n') || candidate.Contains('\r')) return;

            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https" or "svn" or "svn+ssh" or "file")
            {
                _urlBox.Text = candidate;
            }
        }
        catch
        {
            // Ignore clipboard access failure.
        }
    }
}
